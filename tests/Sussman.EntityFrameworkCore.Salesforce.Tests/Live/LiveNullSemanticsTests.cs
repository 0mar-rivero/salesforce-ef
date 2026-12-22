using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// Read-only checks of how Salesforce evaluates conditions over null fields (User's NumberOfFailedLogins, Latitude,
/// LastLoginDate, SuAccessExpirationDate and Department, which are null for some users in most orgs), and that the
/// provider's translations of negated conditions return the rows LINQ to objects does.
/// </summary>
[Trait("Category", "Live")]
public class LiveNullSemanticsTests(ITestOutputHelper output)
{
    private enum Kind { Number, Date, DateTime, Text }

    private sealed record Probe(string Field, Kind Kind, string Literal, IComparable? Value);

    private static async Task<List<JsonElement>> ReadAsync(ISalesforceClient client, string soql)
    {
        var result = await client.ExecuteSoqlAsync(soql);
        Assert.True(result.Done, "The org has more users than one page of a query: the checks read them all at once.");
        return [..result.Records];
    }

    private static async Task<int> CountAsync(ISalesforceClient client, string where)
        => (await client.ExecuteSoqlAsync($"SELECT COUNT() FROM User WHERE {where}")).TotalSize;

    private static IComparable? Read(JsonElement record, string field, Kind kind)
        => record.GetProperty(field) is { ValueKind: not JsonValueKind.Null } value
            ? kind switch
            {
                Kind.Number => value.GetDecimal(),
                Kind.Date => DateOnly.Parse(value.GetString()!, CultureInfo.InvariantCulture),
                Kind.DateTime => DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture),
                _ => value.GetString()
            }
            : null;

    [LiveFact]
    public async Task Ranges_of_null_numbers_and_dates_are_unknown_and_text_ranges_put_nulls_first()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var users = await ReadAsync(client, "SELECT Id, NumberOfFailedLogins, Latitude, LastLoginDate, SuAccessExpirationDate, Department FROM User");

        // A value in the middle of each field's values, so both sides of a comparison have rows.
        Probe Middle(string field, Kind kind)
        {
            var values = users.Select(u => Read(u, field, kind)).OfType<IComparable>().Order().ToList();
            var value = values.Count == 0 ? kind switch
            {
                Kind.Number => 0m,
                Kind.Date => new DateOnly(2020, 1, 1),
                Kind.DateTime => new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                _ => "M"
            } : values[values.Count / 2] switch
            {
                // Literals are sent to the second. A second earlier: when this is the API user's LastLoginDate, a sign-in of
                // another test between the queries moves it later, but not across the value.
                DateTimeOffset d => new DateTimeOffset(d.Ticks - d.Ticks % TimeSpan.TicksPerSecond, d.Offset).AddSeconds(-1),
                var middle => middle
            };
            var literal = value switch
            {
                decimal d => d.ToString(CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                _ => "'" + ((string)value).Replace("'", "\\'") + "'"
            };

            // Text compared with a constant after the first letter: Salesforce's collation isn't ordinal.
            return kind == Kind.Text ? new Probe(field, kind, "'M'", "M") : new Probe(field, kind, literal, value);
        }

        var probes = new[]
        {
            Middle("NumberOfFailedLogins", Kind.Number), Middle("Latitude", Kind.Number), Middle("LastLoginDate", Kind.DateTime),
            Middle("SuAccessExpirationDate", Kind.Date), Middle("Department", Kind.Text)
        };

        foreach (var probe in probes)
        {
            var (f, v) = (probe.Field, probe.Literal);
            var nulls = users.Count(u => Read(u, f, probe.Kind) == null);
            var nonNull = users.Select(u => Read(u, f, probe.Kind)).OfType<IComparable>().ToList();
            int Above() => nonNull.Count(x => Compare(x, probe.Value!) > 0);
            int Below() => nonNull.Count(x => Compare(x, probe.Value!) < 0);
            int AtMost() => nonNull.Count - Above();
            var text = probe.Kind == Kind.Text;
            output.WriteLine($"{f} {v}: {nulls} null of {users.Count}");

            // (condition, whether the null rows match, how many non-null rows match)
            var conditions = new (string Condition, bool Nulls, int? NonNull)[]
            {
                ($"{f} > {v}", false, text ? null : Above()),
                ($"{f} < {v}", text, text ? null : Below()),
                ($"NOT ({f} > {v})", text, text ? null : AtMost()),
                ($"NOT ({f} < {v})", false, text ? null : nonNull.Count - Below()),
                ($"NOT ({f} > {v} AND Id != null)", text, null),
                ($"NOT ({f} > {v} OR Id = null)", text, null),
                ($"{f} > {v} OR Id != null", true, nonNull.Count),
                ($"NOT ({f} > {v} OR Id != null)", false, 0),
                ($"(NOT ({f} > {v})) AND Id != null", text, null),

                // The provider's negation of F > v: every row F > v doesn't have.
                ($"{f} <= {v} OR {f} = null", true, text ? null : AtMost()),
                ($"NOT ({f} <= {v} OR {f} = null)", false, text ? null : Above()),

                // Equality is two-valued.
                ($"{f} = {v}", false, null),
                ($"{f} != {v}", true, null),
                ($"NOT ({f} = {v})", true, null),
                ($"NOT ({f} != {v})", false, null)
            };

            foreach (var (condition, nullsMatch, nonNullCount) in conditions)
            {
                var nullCount = await CountAsync(client, $"{f} = null AND ({condition})");
                var nonNullActual = await CountAsync(client, $"{f} != null AND ({condition})");
                output.WriteLine($"  {condition}: {nullCount} null, {nonNullActual} non-null");
                Assert.True(nullCount == (nullsMatch ? nulls : 0), $"{condition}: {nullCount} of the {nulls} null rows");
                if (nonNullCount is { } expected)
                {
                    Assert.True(nonNullActual == expected, $"{condition}: {nonNullActual} non-null rows, expected {expected}");
                }
            }
        }

        // Date literals, LIKE and date functions: whether the null rows match.
        var noLogin = users.Count(u => Read(u, "LastLoginDate", Kind.DateTime) == null);
        var noDepartment = users.Count(u => Read(u, "Department", Kind.Text) == null);
        foreach (var (condition, nullsMatch) in new[]
                 {
                     // = with a date literal is a range: unknown for a null, while != has the nulls.
                     ("LastLoginDate = LAST_N_DAYS:30", false), ("LastLoginDate != LAST_N_DAYS:30", true),
                     ("NOT (LastLoginDate = LAST_N_DAYS:30)", false), ("NOT (LastLoginDate != LAST_N_DAYS:30)", false),
                     ("NOT (LastLoginDate > LAST_N_DAYS:30)", false),
                     ("NOT (Department LIKE 'S%')", true),
                     ("NOT (CALENDAR_YEAR(LastLoginDate) > 2020)", false),
                     ("CALENDAR_YEAR(LastLoginDate) <= 2020 OR LastLoginDate = null", true)
                 })
        {
            var field = condition.Contains("Department") ? "Department" : "LastLoginDate";
            var nullCount = await CountAsync(client, $"{field} = null AND ({condition})");
            output.WriteLine($"  {condition}: {nullCount} null, {await CountAsync(client, $"{field} != null AND ({condition})")} non-null");
            Assert.True(nullCount == (nullsMatch ? field == "Department" ? noDepartment : noLogin : 0), $"{condition}: {nullCount} null rows");
        }

        // HAVING: a group whose MAX is null (no user of the profile logged in) is unknown under NOT too.
        async Task<int> Groups(string having)
            => (await ReadAsync(client, $"SELECT ProfileId FROM User GROUP BY ProfileId HAVING {having}")).Count;

        const string Since = "2020-01-01T00:00:00Z";
        var (nullMax, atMost) = (await Groups("MAX(LastLoginDate) = null"), await Groups($"MAX(LastLoginDate) <= {Since}"));
        output.WriteLine($"  HAVING MAX(LastLoginDate): {nullMax} groups null, {atMost} <= {Since}");
        Assert.Equal(atMost, await Groups($"NOT (MAX(LastLoginDate) > {Since})"));
        Assert.Equal(atMost + nullMax, await Groups($"MAX(LastLoginDate) <= {Since} OR MAX(LastLoginDate) = null"));
    }

    private static int Compare(IComparable left, object right) => left.CompareTo(right);

    [LiveFact]
    public async Task Negated_conditions_return_the_rows_LINQ_does()
    {
        await using var context = new UserContext(new DbContextOptionsBuilder<UserContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        // The rows read plainly, with no filter, and each manager's NumberOfFailedLogins.
        var users = await context.Users.AsNoTracking()
            .Select(u => new { User = u, ManagerFailed = (int?)u.Manager!.NumberOfFailedLogins })
            .ToListAsync();
        var profiles = await context.Profiles.AsNoTracking().Select(p => p.Id).ToListAsync();
        var rows = users.Select(u => u.User).ToList();
        var managerFailed = users.ToDictionary(u => u.User.Id, u => u.ManagerFailed);

        var failed = Middle(rows.Select(u => u.NumberOfFailedLogins).OfType<int>()) ?? 0;
        // Between values, and to the second (as literals are sent). The login is a second earlier: when it's the API user's, a
        // sign-in of another test between the queries moves it later, but not across the value.
        var latitude = Math.Floor(Middle(rows.Select(u => u.Latitude).OfType<double>()) ?? 0) + 0.5;
        var login = Middle(rows.Select(u => u.LastLoginDate).OfType<DateTimeOffset>()) is { } middleLogin
            ? new DateTimeOffset(middleLogin.Ticks - middleLogin.Ticks % TimeSpan.TicksPerSecond, middleLogin.Offset).AddSeconds(-1)
            : DateTimeOffset.UnixEpoch;
        var expiry = Middle(rows.Select(u => u.SuAccessExpirationDate).OfType<DateOnly>()) ?? new DateOnly(2020, 1, 1);
        output.WriteLine($"{rows.Count} users, {rows.Count(u => u.NumberOfFailedLogins == null)} without NumberOfFailedLogins, "
                         + $"{rows.Count(u => u.Latitude == null)} without Latitude, {rows.Count(u => u.LastLoginDate == null)} without LastLoginDate, "
                         + $"{rows.Count(u => u.SuAccessExpirationDate == null)} without SuAccessExpirationDate, {rows.Count(u => u.ManagerId == null)} without a manager");

        async Task Check(string name, Expression<Func<LiveNullUser, bool>> predicate, Func<LiveNullUser, bool>? linq = null)
        {
            var actual = (await context.Users.AsNoTracking().Where(predicate).Select(u => u.Id).ToListAsync()).Order().ToList();
            var expected = rows.Where(linq ?? predicate.Compile()).Select(u => u.Id).Order().ToList();
            output.WriteLine($"{name}: {actual.Count} rows, LINQ {expected.Count}");
            Assert.Equal(expected, actual);
        }

        // 1. NOT
        await Check("!(NumberOfFailedLogins > n)", u => !(u.NumberOfFailedLogins > failed));
        await Check("!(Latitude > x)", u => !(u.Latitude > latitude));
        await Check("!(LastLoginDate > d)", u => !(u.LastLoginDate > login));
        await Check("!(SuAccessExpirationDate < d)", u => !(u.SuAccessExpirationDate < expiry));
        await Check("!(Department > 'M')", u => !(string.Compare(u.Department, "M") > 0));
        await Check("Department < 'M'", u => string.Compare(u.Department, "M") < 0);

        // A variable that's null: the range is false, its negation true.
        int? none = null;
        string? noName = null;
        await Check("NumberOfFailedLogins > null", u => u.NumberOfFailedLogins > none);
        await Check("!(NumberOfFailedLogins > null)", u => !(u.NumberOfFailedLogins > none));
        await Check("Department > null || LastName <= null", u => string.Compare(u.Department, noName) > 0 || string.Compare(u.LastName, noName) <= 0);
        await Check("Department >= null", u => string.Compare(u.Department, noName) >= 0);
        await Check("!(n > x && IsActive)", u => !(u.NumberOfFailedLogins > failed && u.IsActive));
        await Check("!(d > x || Department == null)", u => !(u.LastLoginDate > login || u.Department == null));
        await Check("!(Manager.NumberOfFailedLogins > n)", u => !(u.Manager!.NumberOfFailedLogins > failed), u => !(managerFailed[u.Id] > failed));

        // 2. ?:
        await Check("LastLoginDate > d ? IsActive : !IsActive", u => u.LastLoginDate > login ? u.IsActive : !u.IsActive);
        await Check("Latitude > x ? Department == null : Department != null", u => u.Latitude > latitude ? u.Department == null : u.Department != null);

        // 3. Conditions compared
        await Check("(n > x) == (d > y)", u => (u.NumberOfFailedLogins > failed) == (u.LastLoginDate > login));
        await Check("(d > x) != IsActive", u => (u.SuAccessExpirationDate > expiry) != u.IsActive);

        // 4. All of a child relationship
        foreach (var (name, predicate) in new (string, Expression<Func<LiveNullUser, bool>>)[]
                 {
                     ("LastLoginDate > d", u => u.LastLoginDate > login),
                     ("NumberOfFailedLogins <= n", u => u.NumberOfFailedLogins <= failed),
                     ("Latitude > x", u => u.Latitude > latitude)
                 })
        {
            var compiled = predicate.Compile();
            var actual = (await context.Profiles.AsNoTracking().Where(p => p.Users.AsQueryable().All(predicate)).Select(p => p.Id).ToListAsync()).Order().ToList();
            var expected = profiles.Where(p => rows.Where(u => u.ProfileId == p).All(compiled)).Order().ToList();
            output.WriteLine($"Profiles where all users {name}: {actual.Count}, LINQ {expected.Count}");
            Assert.Equal(expected, actual);
        }

        // 5. All of a query
        foreach (var (name, filter, predicate) in new (string, Expression<Func<LiveNullUser, bool>>, Expression<Func<LiveNullUser, bool>>)[]
                 {
                     ("all Latitude > x", u => true, u => u.Latitude > latitude - 1000),
                     ("active: all LastLoginDate > epoch", u => u.IsActive, u => u.LastLoginDate > DateTimeOffset.UnixEpoch),
                     ("all NumberOfFailedLogins >= 0", u => true, u => u.NumberOfFailedLogins >= 0)
                 })
        {
            var actual = await context.Users.Where(filter).AllAsync(predicate);
            var expected = rows.Where(filter.Compile()).All(predicate.Compile());
            output.WriteLine($"{name}: {actual}, LINQ {expected}");
            Assert.Equal(expected, actual);
        }
    }

    private static T? Middle<T>(IEnumerable<T> values) where T : struct
        => values.Order().ToList() is { Count: > 0 } sorted ? sorted[sorted.Count / 2] : null;

    private class UserContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveNullUser> Users => Set<LiveNullUser>();
        public DbSet<LiveNullProfile> Profiles => Set<LiveNullProfile>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveNullProfile>().ToSalesforceObject("Profile");
            modelBuilder.Entity<LiveNullUser>(b =>
            {
                b.ToSalesforceObject("User");
                b.HasOne<LiveNullProfile>().WithMany(p => p.Users).HasForeignKey(u => u.ProfileId);
                b.HasOne(u => u.Manager).WithMany().HasForeignKey(u => u.ManagerId);
            });
        }
    }

    public class LiveNullProfile
    {
        public string Id { get; set; } = null!;
        public List<LiveNullUser> Users { get; set; } = [];
    }

    public class LiveNullUser
    {
        public string Id { get; set; } = null!;
        public string? ProfileId { get; set; }
        public string? ManagerId { get; set; }
        public LiveNullUser? Manager { get; set; }
        public bool IsActive { get; set; }
        public int? NumberOfFailedLogins { get; set; }
        public double? Latitude { get; set; }
        public DateTimeOffset? LastLoginDate { get; set; }
        public DateOnly? SuAccessExpirationDate { get; set; }
        public string? Department { get; set; }
        public string? LastName { get; set; }
    }
}
