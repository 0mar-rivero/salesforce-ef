using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// A child relationship read twice with different filters or in opposite orders (Salesforce follows a relationship once
/// per query): one subquery, each read filtering its rows again on the client or taking them from the last, in both
/// in-memory evaluators (the in-memory org and the specification tests' evaluator).
/// </summary>
public class SalesforceMergedChildReadsTests
{
    public static TheoryData<string> Evaluators => ["org", "spec"];

    private static readonly DateOnly Cutoff = new(1985, 1, 1);

    // Acme: Doe (1980, do not call, score 3), Moe (no birthdate, score 7), Roe (1990, requested 2024-05-01 10:00:00);
    // Beta: none; Gamma: Solo (1970, do not call).
    private static CrmContext CreateContext(string evaluator)
    {
        if (evaluator == "org")
        {
            var org = new InMemorySalesforceOrg();
            foreach (var account in SpecData.Accounts)
            {
                org.Add("Account", new Dictionary<string, object?> { ["Id"] = account.Id, ["Name"] = account.Name });
            }

            foreach (var contact in SpecData.Contacts)
            {
                org.Add("Contact", new Dictionary<string, object?>
                {
                    ["Id"] = contact.Id, ["LastName"] = contact.LastName, ["AccountId"] = contact.AccountId, ["DoNotCall"] = contact.DoNotCall,
                    ["Birthdate"] = contact.Birthdate?.ToString("yyyy-MM-dd"), ["Score__c"] = contact.Score__c,
                    ["LastCURequestDate"] = contact.LastCURequestDate?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+0000'"),
                });
            }

            return new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(org).Options);
        }

        return new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(Substitute.For<ISalesforceClient>())
            .ReplaceService<ISalesforceQueryExecutor, SpecExecutor>()
            .Options);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Children_counted_all_and_filtered_are_one_subquery_of_all(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            All = a.Contacts.Count(),
            Callable = a.Contacts.Count(c => !c.DoNotCall),
            Younger = a.Contacts.Count(c => c.Birthdate > Cutoff),
            Unknown = a.Contacts.Count(c => c.Birthdate == null),
        });

        Assert.Equal(
            "SELECT (SELECT DoNotCall, Birthdate FROM Contacts) FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal([(3, 2, 1, 1), (0, 0, 0, 0), (1, 0, 0, 0)], (await query.ToListAsync()).Select(r => (r.All, r.Callable, r.Younger, r.Unknown)));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Children_read_with_different_filters_are_one_subquery_of_any_of_them(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        var from = new DateOnly(1985, 1, 1);
        var to = new DateOnly(1975, 1, 1);

        // The same filter but for the variables' values, too.
        var query = context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            Younger = a.Contacts.Where(c => c.Birthdate > from).Select(c => c.LastName).ToList(),
            Older = a.Contacts.Where(c => c.Birthdate < to).Select(c => c.LastName).ToList(),
            Scored = a.Contacts.Count(c => c.Score__c >= 5),
        });

        Assert.Equal(
            "SELECT (SELECT LastName, Birthdate, Score__c FROM Contacts WHERE (((Birthdate > :from) OR (Birthdate < :to)) OR (Score__c >= 5))) "
            + "FROM Account ORDER BY Name ASC",
            query.ToQueryString());
        Assert.Equal(
            [("Roe", "", 1), ("", "", 0), ("", "Solo", 0)],
            (await query.ToListAsync()).Select(r => (string.Join(",", r.Younger), string.Join(",", r.Older), r.Scored)));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_filtered_read_s_window_applies_after_its_filter(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.Where(a => a.Name == "Acme").Select(a => new
        {
            Names = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).Take(1).ToList(),
            FirstBorn = a.Contacts.Where(c => c.Birthdate != null).OrderBy(c => c.LastName).Skip(1).Select(c => c.LastName).FirstOrDefault(),
            FirstScored = a.Contacts.Where(c => c.Score__c != null).OrderBy(c => c.LastName).Select(c => c.LastName).Take(2).ToList(),
        });

        // No LIMIT: Take(1) of all children isn't Take(1) of those with a birthdate.
        Assert.Equal(
            "SELECT (SELECT LastName, Birthdate, Score__c FROM Contacts ORDER BY LastName ASC) FROM Account WHERE (Name = 'Acme')",
            query.ToQueryString());
        var row = await query.SingleAsync();
        Assert.Equal(["Doe"], row.Names);
        Assert.Equal("Roe", row.FirstBorn);
        Assert.Equal(["Doe", "Moe"], row.FirstScored);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Children_read_in_opposite_orders_are_one_subquery_read_from_both_ends(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            First = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            Last = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).LastOrDefault(),
            Descending = a.Contacts.OrderByDescending(c => c.LastName).Select(c => c.LastName).Take(2).ToList(),
            SecondYoungest = a.Contacts.OrderBy(c => c.Birthdate).ThenByDescending(c => c.LastName).Select(c => c.LastName).ElementAtOrDefault(1),
            SecondOldest = a.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName).ElementAtOrDefault(1),
        });

        // Ordered by LastName and by Birthdate: two orders of the same children, refused.
        Assert.Contains(
            "only once in a query",
            Assert.Throws<InvalidOperationException>(() => query.ToQueryString()).Message);

        var byName = context.Accounts.OrderBy(a => a.Name).Select(a => new
        {
            First = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            Last = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).LastOrDefault(),
            Descending = a.Contacts.OrderByDescending(c => c.LastName).Select(c => c.LastName).Take(2).ToList(),
        });
        Assert.Equal("SELECT (SELECT LastName FROM Contacts ORDER BY LastName ASC) FROM Account ORDER BY Name ASC", byName.ToQueryString());
        Assert.Equal(
            [("Doe", "Roe", "Roe,Moe"), (null, null, ""), ("Solo", "Solo", "Solo")],
            (await byName.ToListAsync()).Select(r => (r.First, r.Last, string.Join(",", r.Descending))));

        // Nulls sort first ascending, and descending orderings are sent with NULLS LAST, so the reversed rows are the descending ones.
        var byBirthdate = context.Accounts.Where(a => a.Name == "Acme").Select(a => new
        {
            Ascending = a.Contacts.OrderBy(c => c.Birthdate).ThenByDescending(c => c.LastName).Select(c => c.LastName).ToList(),
            Descending = a.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName).ToList(),
        });
        Assert.Equal(
            "SELECT (SELECT LastName FROM Contacts ORDER BY Birthdate ASC, LastName DESC NULLS LAST) FROM Account WHERE (Name = 'Acme')",
            byBirthdate.ToQueryString());
        var rows = await byBirthdate.SingleAsync();
        Assert.Equal(["Moe", "Doe", "Roe"], rows.Ascending);
        Assert.Equal(["Roe", "Doe", "Moe"], rows.Descending);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Children_read_in_other_orders_of_numbers_and_dates_are_sorted_on_the_client(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.Where(a => a.Name == "Acme").Select(a => new
        {
            ByScore = a.Contacts.OrderBy(c => c.Score__c).Select(c => c.LastName).ToList(),
            ByScoreDescending = a.Contacts.OrderByDescending(c => c.Score__c).Select(c => c.LastName).ToList(),
            Youngest = a.Contacts.OrderByDescending(c => c.Birthdate).Select(c => c.LastName).FirstOrDefault(),
            LastRequested = a.Contacts.OrderBy(c => c.LastCURequestDate).Select(c => c.LastName).LastOrDefault(),
            SecondByBirthdate = a.Contacts.Where(c => c.Score__c != null).OrderBy(c => c.Birthdate).Select(c => c.LastName).Skip(1).FirstOrDefault(),
        });

        // One subquery of every child, in the first read's order, which the others sort on the client (nulls first ascending,
        // last descending, as their own subqueries are sent).
        Assert.Equal(
            "SELECT (SELECT LastName, Score__c, Birthdate, LastCURequestDate FROM Contacts ORDER BY Score__c ASC) FROM Account WHERE (Name = 'Acme')",
            query.ToQueryString());
        var row = await query.SingleAsync();
        Assert.Equal(["Roe", "Doe", "Moe"], row.ByScore);
        Assert.Equal(["Moe", "Doe", "Roe"], row.ByScoreDescending);
        Assert.Equal(("Roe", "Roe", "Doe"), (row.Youngest, row.LastRequested, row.SecondByBirthdate));

        // Text needs CompareTextOnClient() (Salesforce sorts it by the org's collation).
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => new
        {
            ByScore = a.Contacts.OrderBy(c => c.Score__c).Select(c => c.LastName).ToList(),
            ByName = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ToList(),
        }).ToQueryString());
        Assert.Contains("Here the ordering by LastName isn't", error.Message);

        // A fractional number may be a currency field, sorted by converted amounts in multi-currency orgs.
        error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => new
        {
            ByScore = a.Contacts.OrderBy(c => c.Score__c).Select(c => c.LastName).ToList(),
            ByRating = a.Contacts.OrderBy(c => c.Rating).Select(c => c.LastName).ToList(),
        }).ToQueryString());
        Assert.Contains("Here the ordering by Rating__c isn't", error.Message);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Filters_and_opposite_orders_merge_together(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        var query = context.Accounts.Include(a => a.Contacts).Where(a => a.Name == "Acme").Select(a => new
        {
            Account = a,
            Youngest = a.Contacts.Where(c => c.Birthdate != null).OrderByDescending(c => c.Birthdate).Select(c => c.LastName).FirstOrDefault(),
            Oldest = a.Contacts.OrderBy(c => c.Birthdate).Where(c => c.Birthdate != null).Select(c => c.LastName).FirstOrDefault(),
            Requested = a.Contacts.Count(c => c.LastCURequestDate >= new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc)),
        });

        Assert.Equal(
            "SELECT Id, Name, (SELECT Id, AccountId, Birthdate, DoNotCall, LastCURequestDate, LastName, Rating__c, Score__c FROM Contacts ORDER BY Birthdate DESC NULLS LAST) "
            + "FROM Account WHERE (Name = 'Acme')",
            query.ToQueryString());
        var row = await query.SingleAsync();
        Assert.Equal(3, row.Account.Contacts.Count);
        Assert.Equal(("Roe", "Doe", 1), (row.Youngest, row.Oldest, row.Requested));
    }

    [Fact]
    public void Date_times_are_compared_as_sent_to_the_second()
    {
        using var context = CreateContext("org");

        // The query has the literal 2024-05-01T10:00:00Z (SOQL's has no fractions of a second), so Salesforce has Roe's
        // request at 10:00:00 too, and so does the client.
        var since = new DateTime(2024, 5, 1, 10, 0, 0, 300, DateTimeKind.Utc);
        var query = context.Accounts.Where(a => a.Name == "Acme").Select(a => new
        {
            All = a.Contacts.Count(),
            Since = a.Contacts.Count(c => c.LastCURequestDate >= since),
            After = a.Contacts.Count(c => c.LastCURequestDate > since),
        });

        Assert.Equal(new { All = 3, Since = 1, After = 0 }, query.Single());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("number")]
    [InlineData("parent")]
    [InlineData("like")]
    public void Filters_the_client_can_t_evaluate_as_Salesforce_does_are_refused(string filter)
    {
        using var context = CreateContext("org");

        IQueryable<int> query = filter switch
        {
            // Salesforce compares text case-insensitively, in its own collation.
            "text" => context.Accounts.Select(a => a.Contacts.Count() + a.Contacts.Count(c => c.LastName == "Doe")),
            // A fractional number may be a currency field: compared after currency conversion in multi-currency orgs.
            "number" => context.Accounts.Select(a => a.Contacts.Count() + a.Contacts.Count(c => c.Rating > 1.5m)),
            "parent" => context.Accounts.Select(a => a.Contacts.Count() + a.Contacts.Count(c => c.Account!.Name == null)),
            _ => context.Accounts.Select(a => a.Contacts.Count() + a.Contacts.Count(c => c.LastName!.StartsWith("D"))),
        };

        var error = Assert.Throws<InvalidOperationException>(() => query.ToQueryString());
        Assert.Contains("can follow the child relationship 'Contacts' of Account only once in a query", error.Message);
        Assert.Contains("only checks for null or compares checkboxes, whole numbers, dates or date/times", error.Message);
    }

    [Fact]
    public async Task A_null_check_of_any_field_is_evaluated_on_the_client()
    {
        await using var context = CreateContext("org");

        var query = context.Accounts.OrderBy(a => a.Name).Select(a => new { All = a.Contacts.Count(), Named = a.Contacts.Count(c => c.LastName != null && c.Rating == null) });

        Assert.Equal("SELECT (SELECT LastName, Rating__c FROM Contacts) FROM Account ORDER BY Name ASC", query.ToQueryString());
        Assert.Equal([(3, 3), (0, 0), (1, 1)], (await query.ToListAsync()).Select(r => (r.All, r.Named)));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task A_null_in_an_IN_list_matches_a_null_field(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        // As checked in an org for whole numbers, dates and date/times: NumberOfFailedLogins IN (null, -1) has the users
        // with no value.
        var query = context.Accounts.Where(a => a.Name == "Acme").Select(a => new
        {
            All = a.Contacts.Count(),
            Scores = a.Contacts.Count(c => new int?[] { null, 7 }.Contains(c.Score__c)),
            Others = a.Contacts.Count(c => !new int?[] { null, 7 }.Contains(c.Score__c)),
        });

        Assert.Equal(new { All = 3, Scores = 2, Others = 1 }, await query.SingleAsync());
    }

    [Fact]
    public async Task A_filtered_field_mapped_to_a_non_nullable_type_may_be_null()
    {
        var org = new InMemorySalesforceOrg();
        org.Add("Account", new Dictionary<string, object?> { ["Id"] = "001A", ["Name"] = "Acme" });
        org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = "001A", ["Rank__c"] = 2 });
        org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Moe", ["AccountId"] = "001A" });
        await using var context = new RankContext(new DbContextOptionsBuilder<RankContext>().UseSalesforceInMemory(org).Options);

        // Rank__c is only filtered on, never materialized: it threw "Salesforce returned null for field" for Moe.
        var query = context.Accounts.Select(a => new { All = a.Contacts.Count(), Ranked = a.Contacts.Count(c => c.Rank > 1) });

        Assert.Equal("SELECT (SELECT Rank__c FROM Contacts) FROM Account", query.ToQueryString());
        Assert.Equal(new { All = 2, Ranked = 1 }, await query.SingleAsync());
    }

    [Fact]
    public void A_refused_merge_names_the_condition_the_client_can_t_evaluate()
    {
        using var context = CreateContext("org");

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => new
        {
            All = a.Contacts.Count(),
            Unknown = a.Contacts.Count(c => c.Birthdate == null),
            Does = a.Contacts.Count(c => c.Birthdate == null || c.LastName == "Doe"),
            Flags = a.Contacts.Count(c => new[] { true }.Contains(c.DoNotCall)),
        }).ToQueryString());

        Assert.Contains("Here the condition (LastName = 'Doe') isn't.", error.Message);

        // A checkbox is never null, so a null in its IN list couldn't be checked in an org: not merged.
        var flags = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => new { All = a.Contacts.Count(), Flags = a.Contacts.Count(c => new[] { true }.Contains(c.DoNotCall)) })
            .ToQueryString());
        Assert.Contains("Here the condition DoNotCall IN (TRUE) isn't.", flags.Message);
    }

    [Fact]
    public void Range_comparisons_of_null_are_unknown_as_in_Salesforce()
    {
        // As checked in an org: neither Birthdate > x nor NOT (Birthdate > x) holds for a null Birthdate, while
        // Birthdate != x does, and NOT (Birthdate = x).
        var field = new Query.Expressions.Internal.SoqlField("Birthdate", typeof(DateOnly), null);
        var value = new Query.Expressions.Internal.SoqlValue(System.Linq.Expressions.Expression.Constant(Cutoff), null);
        Query.Expressions.Internal.SoqlNode Greater() => new Query.Expressions.Internal.SoqlBinary(">", field, value);
        Query.Expressions.Internal.SoqlNode Equal() => new Query.Expressions.Internal.SoqlBinary("=", field, value);
        var always = new Query.Expressions.Internal.SoqlBool(true);
        var never = new Query.Expressions.Internal.SoqlBool(false);
        var nullRow = new Microsoft.EntityFrameworkCore.Storage.ValueBuffer([null]);
        var laterRow = new Microsoft.EntityFrameworkCore.Storage.ValueBuffer([new DateOnly(1990, 1, 1)]);

        bool Keeps(Query.Expressions.Internal.SoqlNode condition, Microsoft.EntityFrameworkCore.Storage.ValueBuffer row)
        {
            Assert.True(SoqlClientFilter.CanEvaluate(condition));
            return new SoqlClientFilter(condition).Bind([field]).Filter([row], new Dictionary<string, object?>())!.Count == 1;
        }

        Assert.False(Keeps(Greater(), nullRow));
        Assert.False(Keeps(new Query.Expressions.Internal.SoqlNot(Greater()), nullRow));
        Assert.True(Keeps(new Query.Expressions.Internal.SoqlBinary("!=", field, value), nullRow));
        Assert.True(Keeps(new Query.Expressions.Internal.SoqlNot(Equal()), nullRow));
        Assert.False(Keeps(new Query.Expressions.Internal.SoqlNot(new Query.Expressions.Internal.SoqlBinary("AND", Greater(), always)), nullRow));
        Assert.True(Keeps(new Query.Expressions.Internal.SoqlNot(new Query.Expressions.Internal.SoqlBinary("AND", Greater(), never)), nullRow));
        Assert.False(Keeps(new Query.Expressions.Internal.SoqlNot(new Query.Expressions.Internal.SoqlBinary("OR", Greater(), never)), nullRow));
        Assert.True(Keeps(new Query.Expressions.Internal.SoqlBinary("OR", Greater(), always), nullRow));
        Assert.True(Keeps(Greater(), laterRow));
        Assert.False(Keeps(new Query.Expressions.Internal.SoqlNot(Greater()), laterRow));
    }

    private sealed class SpecExecutor() : InMemorySoqlExecutor(new SpecData());

    private sealed class SpecData : ISetSource
    {
        public static readonly Account[] Accounts =
        [
            new() { Id = "001000000000001AAA", Name = "Acme" },
            new() { Id = "001000000000002AAA", Name = "Beta" },
            new() { Id = "001000000000003AAA", Name = "Gamma" },
        ];

        public static readonly Contact[] Contacts =
        [
            new() { Id = "003000000000001AAA", LastName = "Doe", AccountId = Accounts[0].Id, DoNotCall = true, Birthdate = new DateOnly(1980, 1, 2), Score__c = 3 },
            new() { Id = "003000000000002AAA", LastName = "Moe", AccountId = Accounts[0].Id, Score__c = 7 },
            new()
            {
                Id = "003000000000003AAA", LastName = "Roe", AccountId = Accounts[0].Id, Birthdate = new DateOnly(1990, 3, 4),
                LastCURequestDate = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc)
            },
            new() { Id = "003000000000004AAA", LastName = "Solo", AccountId = Accounts[2].Id, DoNotCall = true, Birthdate = new DateOnly(1970, 5, 6) },
        ];

        public IQueryable<TEntity> Set<TEntity>()
            where TEntity : class
            => (typeof(TEntity) == typeof(Account) ? Accounts.Cast<TEntity>() : Contacts.Cast<TEntity>()).AsQueryable();
    }

    private class RankContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<RankAccount> Accounts => Set<RankAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RankAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<RankContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(c => c.Rank).HasSalesforceFieldName("Rank__c");
            });
        }
    }

    private class RankAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<RankContact> Contacts { get; set; } = [];
    }

    private class RankContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public int Rank { get; set; }
        public string? AccountId { get; set; }
        public RankAccount? Account { get; set; }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().Property(c => c.Rating).HasSalesforceFieldName("Rating__c");
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public bool DoNotCall { get; set; }
        public DateOnly? Birthdate { get; set; }
        public DateTime? LastCURequestDate { get; set; }
        public int? Score__c { get; set; }
        public decimal? Rating { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }
}
