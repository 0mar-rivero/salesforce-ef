using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore.TestUtilities;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Salesforce's range comparisons (<c>&lt;</c>, <c>&gt;</c>, ...) of a null number, date or date/time are unknown, and so
/// is their NOT, where in LINQ <c>!(c.Rank &gt; 5)</c> is true for a null rank. Every translation that negates a
/// condition (<c>!</c>, a boolean <c>?:</c>, conditions compared, <c>All</c>) must keep those rows; text ranges (a null
/// sorts first) and equality need nothing. The in-memory org evaluates conditions as Salesforce does, so each result is
/// compared with LINQ to objects over the same rows.
/// </summary>
public class SalesforceNullRangeNegationTests
{
    private static readonly DateOnly Day = new(2024, 6, 1);
    private static readonly DateTimeOffset Moment = new(2024, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly Account[] AccountRows =
    [
        new() { Id = "001A", Name = "Acme", AnnualRevenue = 10, Founded = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        new() { Id = "001B", Name = "Beta", AnnualRevenue = null, Founded = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        new() { Id = "001C", Name = "Core", AnnualRevenue = 1, Founded = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
        new() { Id = "001D", Name = "Dune", AnnualRevenue = 20, Founded = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) }
    ];

    // Each of Rank, Birthdate, LastActivity and Department is above, below and null in some row.
    private static readonly Contact[] ContactRows =
    [
        new() { Id = "003A", LastName = "Ann", AccountId = "001A", Rank = 10, Birthdate = Day.AddDays(1), LastActivity = Moment.AddHours(1), Department = "Sales", DoNotCall = true },
        new() { Id = "003B", LastName = "Bob", AccountId = "001A", Rank = 1, Birthdate = null, LastActivity = Moment.AddHours(-1), Department = "Accounts", DoNotCall = false },
        new() { Id = "003C", LastName = "Cid", AccountId = "001B", Rank = null, Birthdate = Day.AddDays(-1), LastActivity = null, Department = null, DoNotCall = true },
        new() { Id = "003D", LastName = "Dee", AccountId = "001C", Rank = null, Birthdate = null, LastActivity = Moment.AddHours(2), Department = "Support", DoNotCall = false },
        new() { Id = "003E", LastName = "Eve", AccountId = null, Rank = 7, Birthdate = Day.AddDays(2), LastActivity = null, Department = null, DoNotCall = false },
        new() { Id = "003F", LastName = "Fay", AccountId = "001D", Rank = 3, Birthdate = Day.AddDays(-2), LastActivity = Moment.AddHours(-2), Department = "Marketing", DoNotCall = true }
    ];

    private readonly InMemorySalesforceOrg _org = new(new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc));
    private readonly List<string> _log = [];

    public SalesforceNullRangeNegationTests()
    {
        foreach (var a in AccountRows)
        {
            _org.Add("Account", new Dictionary<string, object?> { ["Id"] = a.Id, ["Name"] = a.Name, ["AnnualRevenue"] = a.AnnualRevenue, ["Founded__c"] = a.Founded.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") });
        }

        foreach (var c in ContactRows)
        {
            _org.Add("Contact", new Dictionary<string, object?>
            {
                ["Id"] = c.Id, ["LastName"] = c.LastName, ["AccountId"] = c.AccountId, ["Rank__c"] = c.Rank,
                ["Birthdate"] = c.Birthdate?.ToString("yyyy-MM-dd"), ["LastActivity__c"] = c.LastActivity?.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["Department"] = c.Department, ["DoNotCall"] = c.DoNotCall, ["Score__c"] = c.Score
            });
        }

    }

    static SalesforceNullRangeNegationTests()
    {
        foreach (var c in ContactRows)
        {
            c.Account = AccountRows.SingleOrDefault(a => a.Id == c.AccountId);
            c.Account?.Contacts.Add(c);
        }
    }

    /// <summary>The in-memory org (<c>UseSalesforceInMemory</c>), or the specification suites' evaluator over the same rows.</summary>
    public static TheoryData<string> Evaluators => ["org", "spec"];

    private NullContext CreateContext(string evaluator = "org")
        => new(evaluator == "org"
            ? new DbContextOptionsBuilder<NullContext>().UseSalesforceInMemory(_org).LogTo(_log.Add, LogLevel.Information).Options
            : new DbContextOptionsBuilder<NullContext>()
                .UseSalesforce(Substitute.For<ISalesforceClient>())
                .ReplaceService<ISalesforceQueryExecutor, SpecExecutor>()
                .Options);

    private sealed class SpecExecutor() : InMemorySoqlExecutor(new SpecData());

    private sealed class SpecData : ISetSource
    {
        public IQueryable<TEntity> Set<TEntity>()
            where TEntity : class
            => (typeof(TEntity) == typeof(Account) ? AccountRows.Cast<TEntity>()
                : typeof(TEntity) == typeof(Contact) ? ContactRows.Cast<TEntity>()
                : Array.Empty<TEntity>()).AsQueryable();
    }

    /// <summary>The query's SOQL ends with <paramref name="where"/>, and it returns the contacts LINQ to objects does.</summary>
    /// <remarks>Evaluated by both in-memory evaluators (the specification suites' doesn't evaluate date literals).</remarks>
    private async Task AssertContacts(
        Expression<Func<Contact, bool>> predicate, string where, Func<Contact, bool>? linq = null, bool allowEmpty = false, bool orgOnly = false)
    {
        var expected = ContactRows.Where(linq ?? predicate.Compile()).Select(c => c.LastName).Order().ToList();
        if (!allowEmpty)
        {
            Assert.NotEmpty(expected);
        }

        foreach (var evaluator in orgOnly ? ["org"] : new[] { "org", "spec" })
        {
            await using var context = CreateContext(evaluator);
            var query = context.Contacts.Where(predicate);
            Assert.EndsWith(where, query.ToQueryString());
            Assert.Equal(expected, (await query.Select(c => c.LastName).ToListAsync()).Order().ToList());
        }
    }

    [Fact]
    public async Task Negated_ranges_of_nullable_numbers_dates_and_date_times_keep_the_nulls()
    {
        await AssertContacts(c => !(c.Rank > 5), "WHERE ((Rank__c <= 5) OR (Rank__c = null))");
        await AssertContacts(c => !(c.Rank <= 5), "WHERE ((Rank__c > 5) OR (Rank__c = null))");
        await AssertContacts(c => !(c.Birthdate >= Day), "WHERE ((Birthdate < 2024-06-01) OR (Birthdate = null))");
        await AssertContacts(c => !(c.LastActivity < Moment), "WHERE ((LastActivity__c >= 2024-06-01T12:00:00Z) OR (LastActivity__c = null))");

        // Negated twice: the range itself.
        await AssertContacts(c => !!(c.Rank > 5), "WHERE (Rank__c > 5)");
        await AssertContacts(c => !(c.Rank < 5 || c.Rank == null), "WHERE (Rank__c >= 5)");
    }

    [Fact]
    public async Task Negated_text_ranges_and_equality_are_unchanged()
    {
        // Salesforce sorts a null text first, as string.Compare does, and = / != are never unknown.
        await AssertContacts(c => !(string.Compare(c.Department, "M") > 0), "WHERE (NOT (Department > 'M'))");
        await AssertContacts(c => !(string.Compare(c.Department, "M") < 0), "WHERE (NOT (Department < 'M'))");
        await AssertContacts(c => !(c.Rank == 7), "WHERE (NOT (Rank__c = 7))");
        await AssertContacts(c => !(c.Rank != 7), "WHERE (NOT (Rank__c != 7))");
    }

    [Fact]
    public async Task Negated_AND_and_OR_over_nullable_ranges_negate_each_condition()
    {
        // NOT (Rank > 5 AND DoNotCall = TRUE) would leave out Cid (no rank, DoNotCall): unknown AND true is unknown.
        await AssertContacts(c => !(c.Rank > 5 && c.DoNotCall),
            "WHERE (((Rank__c <= 5) OR (Rank__c = null)) OR (DoNotCall = FALSE))");
        await AssertContacts(c => !(c.Birthdate > Day || c.Department == "Sales"),
            "WHERE (((Birthdate <= 2024-06-01) OR (Birthdate = null)) AND (NOT (Department = 'Sales')))");
        await AssertContacts(c => !(c.Rank > 5 && (c.LastActivity > Moment || !(c.Birthdate < Day))),
            "WHERE (((Rank__c <= 5) OR (Rank__c = null)) OR (((LastActivity__c <= 2024-06-01T12:00:00Z) OR (LastActivity__c = null)) AND (Birthdate < 2024-06-01)))");
    }

    [Fact]
    public async Task Negated_ranges_of_a_parent_s_field_keep_records_without_the_parent()
    {
        // Eve has no account and Beta no revenue: both are !(> 5) in LINQ.
        await AssertContacts(c => !(c.Account!.AnnualRevenue > 5),
            "WHERE ((Account.AnnualRevenue <= 5) OR (Account.AnnualRevenue = null))",
            c => !(c.Account?.AnnualRevenue > 5));
    }

    [Fact]
    public async Task Negated_date_functions_keep_the_records_without_a_date()
    {
        // Eve has no account.
        await AssertContacts(c => !(c.Account!.Founded.Year > 2023),
            "WHERE ((CALENDAR_YEAR(Account.Founded__c) <= 2023) OR (Account.Founded__c = null))",
            c => !(c.Account?.Founded.Year > 2023));
    }

    [Fact]
    public async Task Negated_equality_with_a_date_literal_keeps_the_nulls()
    {
        // = LAST_N_DAYS:1 is a range in Salesforce: NOT of it is unknown for a null, while != has the nulls.
        await AssertContacts(c => !(c.Birthdate == DateOnly.FromDateTime(EF.Functions.DateLiteral("LAST_N_DAYS:1"))),
            "WHERE (Birthdate != LAST_N_DAYS:1)",
            c => !(c.Birthdate >= Day.AddDays(-1) && c.Birthdate < Day.AddDays(1)), orgOnly: true);
        await AssertContacts(c => !(c.Birthdate != DateOnly.FromDateTime(EF.Functions.DateLiteral("LAST_N_DAYS:1"))),
            "WHERE (Birthdate = LAST_N_DAYS:1)",
            c => c.Birthdate >= Day.AddDays(-1) && c.Birthdate < Day.AddDays(1), orgOnly: true);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Negated_ranges_of_aggregates_keep_the_groups_without_values(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        var query = context.Contacts.GroupBy(c => c.AccountId).Where(g => !(g.Max(c => c.Rank) > 5)).Select(g => g.Key);
        Assert.Contains("HAVING ((MAX(Rank__c) <= 5) OR (MAX(Rank__c) = null))", query.ToQueryString());
        Assert.Equal(
            ContactRows.GroupBy(c => c.AccountId).Where(g => !(g.Max(c => c.Rank) > 5)).Select(g => g.Key).Order(),
            (await query.ToListAsync()).Order());
    }

    /// <summary>
    /// The groups' keys a HAVING over <c>SUM(Rank__c)</c> keeps: the groups of 001B and 001C have only null ranks, whose
    /// Sum is 0 in LINQ and null in Salesforce.
    /// </summary>
    private async Task AssertGroups(string evaluator, Expression<Func<IGrouping<string?, Contact>, bool>> predicate, string? having)
    {
        await using var context = CreateContext(evaluator);
        var query = context.Contacts.GroupBy(c => c.AccountId).Where(predicate).Select(g => g.Key);
        var soql = query.ToQueryString();
        Assert.True(having == null ? !soql.Contains("HAVING") : soql.Contains($"HAVING {having}"), soql);
        Assert.Equal(
            ContactRows.GroupBy(c => c.AccountId).Where(predicate.Compile()).Select(g => g.Key).Order(),
            (await query.ToListAsync()).Order());
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Sums_of_groups_of_nulls_are_compared_as_0(string evaluator)
    {
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) < 5, "((SUM(Rank__c) < 5) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) > 5, "(SUM(Rank__c) > 5)");
        await AssertGroups(evaluator, g => 5 > g.Sum(c => c.Rank), "((SUM(Rank__c) < 5) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) >= -1, "((SUM(Rank__c) >= -1) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) == 0, "((SUM(Rank__c) = 0) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) == 3, "(SUM(Rank__c) = 3)");
        // Salesforce's != has the null groups (checked in an org): left out for 0, which their Sum is.
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) != 0, "((SUM(Rank__c) != 0) AND (SUM(Rank__c) != null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) != 3, "(SUM(Rank__c) != 3)");
        // LINQ's Sum is never null: no group (HAVING can't test Id, as a constant condition is written elsewhere), or all.
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) == null, "COUNT(Id) < 0");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) == 0 || g.Sum(c => c.Rank) == null, "((SUM(Rank__c) = 0) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => g.Sum(c => c.Rank) != null, null);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Constant_group_filters_are_written_over_an_aggregate(string evaluator)
    {
        // (x ?? 0) == null is false when translated; a HAVING with Id is MALFORMED_QUERY (checked in an org).
        await AssertGroups(evaluator, g => (g.Sum(c => c.Rank) ?? 0) == null, "COUNT(Id) < 0");
        await AssertGroups(evaluator, g => (g.Sum(c => c.Rank) ?? 0) != null, null);
        await AssertGroups(evaluator, g => (g.Sum(c => c.Rank) ?? 0) == null || g.Count() > 1, "(COUNT(Id) > 1)");
        await AssertGroups(evaluator, g => !((g.Max(c => c.Rank) ?? 0) == null) && g.Count() > 1, "(COUNT(Id) > 1)");
    }

    [Fact]
    public async Task Ranges_of_aggregates_with_a_null_variable_are_decided_before_the_HAVING_is_sent()
    {
        var executed = new List<string>();
        var client = Substitute.For<ISalesforceClient>();
        client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            executed.Add(call.Arg<string>());
            return new SalesforceQueryResult(0, true, null, []);
        });
        await using var context = new NullContext(new DbContextOptionsBuilder<NullContext>().UseSalesforce(client).Options);
        int? none = null;
        var flag = false;
        // MAX(Rank__c) > null is refused by Salesforce (INVALID_QUERY_FILTER_OPERATOR), and false in LINQ.
        await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Max(c => c.Rank) > none).Select(g => g.Key).ToListAsync();
        await context.Contacts.GroupBy(c => c.AccountId).Where(g => !(g.Max(c => c.Rank) > none)).Select(g => g.Key).ToListAsync();
        await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Max(c => c.Rank) > none || g.Count() > 1).Select(g => g.Key).ToListAsync();
        await context.Contacts.GroupBy(c => c.AccountId).Where(g => flag && g.Count() > 1).Select(g => g.Key).ToListAsync();
        await context.Contacts.GroupBy(c => c.AccountId).Where(g => flag || g.Count() > 1).Select(g => g.Key).ToListAsync();

        Assert.Equal(
        [
            "SELECT AccountId g0, MAX(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING COUNT(Id) < 0",
            "SELECT AccountId g0, MAX(Rank__c) a1 FROM Contact GROUP BY AccountId",
            "SELECT AccountId g0, MAX(Rank__c) a1, COUNT(Id) a2 FROM Contact GROUP BY AccountId HAVING (COUNT(Id) > 1)",
            "SELECT AccountId g0 FROM Contact GROUP BY AccountId HAVING COUNT(Id) < 0",
            "SELECT AccountId g0, COUNT(Id) a1 FROM Contact GROUP BY AccountId HAVING (COUNT(Id) > 1)"
        ], executed);
    }

    [Fact]
    public async Task Sums_compared_with_currency_literals_match_the_groups_of_nulls_when_0_does()
    {
        await using var context = CreateContext();
        Assert.Contains("HAVING ((SUM(AnnualRevenue) < USD5) OR (SUM(AnnualRevenue) = null))",
            context.Accounts.GroupBy(a => a.Name).Where(g => g.Sum(a => a.AnnualRevenue) < EF.Functions.Currency("USD", 5)).Select(g => g.Key).ToQueryString());
        Assert.Contains("HAVING (SUM(AnnualRevenue) > USD5)",
            context.Accounts.GroupBy(a => a.Name).Where(g => g.Sum(a => a.AnnualRevenue) > EF.Functions.Currency("USD", 5)).Select(g => g.Key).ToQueryString());
        Assert.Contains("HAVING ((SUM(AnnualRevenue) <= USD5) OR (SUM(AnnualRevenue) = null))",
            context.Accounts.GroupBy(a => a.Name).Where(g => !(g.Sum(a => a.AnnualRevenue) > EF.Functions.Currency("USD", 5))).Select(g => g.Key).ToQueryString());
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Descending_orderings_of_values_that_can_be_null_put_the_nulls_last(string evaluator)
    {
        // Salesforce sorts nulls first both ways by default (checked in an org), LINQ last descending.
        await using var context = CreateContext(evaluator);
        Assert.EndsWith("ORDER BY Rank__c DESC NULLS LAST", context.Contacts.OrderByDescending(c => c.Rank).ToQueryString());
        Assert.EndsWith("ORDER BY Rank__c ASC", context.Contacts.OrderBy(c => c.Rank).ToQueryString());
        Assert.EndsWith("ORDER BY Id DESC", context.Contacts.OrderByDescending(c => c.Id).ToQueryString());
        Assert.EndsWith("ORDER BY Score__c DESC", context.Contacts.OrderByDescending(c => c.Score).ToQueryString());
        // A non-nullable string can still read a null (its annotation isn't enforced).
        Assert.EndsWith("ORDER BY LastName DESC NULLS LAST", context.Contacts.OrderByDescending(c => c.LastName).ToQueryString());
        Assert.EndsWith("ORDER BY Account.Name DESC NULLS LAST", context.Contacts.OrderByDescending(c => c.Account!.Name).ToQueryString());
        Assert.EndsWith("ORDER BY COUNT(Id) DESC", context.Contacts.GroupBy(c => c.AccountId).OrderByDescending(g => g.Count()).Select(g => g.Key).ToQueryString());
        Assert.EndsWith("ORDER BY MAX(Rank__c) DESC NULLS LAST",
            context.Contacts.GroupBy(c => c.AccountId).OrderByDescending(g => g.Max(c => c.Rank)).Select(g => g.Key).ToQueryString());
        Assert.Contains("(SELECT LastName FROM Contacts ORDER BY Rank__c DESC NULLS LAST)",
            context.Accounts.Select(a => a.Contacts.OrderByDescending(c => c.Rank).Select(c => c.LastName).ToList()).ToQueryString());

        Assert.Equal(ContactRows.OrderByDescending(c => c.Rank).ThenBy(c => c.LastName).Select(c => c.LastName),
            await context.Contacts.OrderByDescending(c => c.Rank).ThenBy(c => c.LastName).Select(c => c.LastName).ToListAsync());
        Assert.Equal(ContactRows.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Last().LastName,
            (await context.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).LastAsync()).LastName);
    }

    [Fact]
    public async Task Rollup_keys_are_null_in_the_subtotal_rows()
    {
        await using var context = CreateContext();

        // Salesforce sorts the subtotal rows with the nulls (checked in an org), so descending they're last.
        var ordered = context.Contacts.GroupBy(c => EF.Functions.Rollup(c.Score)).OrderByDescending(g => g.Key)
            .Select(g => new { g.Key, Subtotal = EF.Functions.Grouping(g.Key) });
        Assert.EndsWith("GROUP BY ROLLUP(Score__c) ORDER BY Score__c DESC NULLS LAST", ordered.ToQueryString());
        var rows = await ordered.ToListAsync();
        Assert.Equal(ContactRows.Select(c => c.Score).Distinct().Select(_ => false).Append(true), rows.Select(r => r.Subtotal));

        // A negated range keeps the subtotal row, whose key (0 for a non-nullable key, as LINQ reads it) is null.
        var negated = context.Contacts.GroupBy(c => EF.Functions.Rollup(c.Score)).Where(g => !(g.Key > 3)).Select(g => new { g.Key, Count = g.Count() });
        Assert.Contains("HAVING ((Score__c <= 3) OR (Score__c = null))", negated.ToQueryString());
        Assert.Contains(ContactRows.Length, (await negated.ToListAsync()).Select(r => r.Count));
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Groups_ordered_by_a_sum_put_the_groups_of_nulls_where_0_is(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        var ascending = context.Contacts.GroupBy(c => c.AccountId).Select(g => new { g.Key, Sum = g.Sum(c => c.Rank) }).OrderBy(g => g.Sum).ThenBy(g => g.Key);
        var descending = context.Contacts.GroupBy(c => c.AccountId).OrderByDescending(g => g.Sum(c => c.Rank)).ThenBy(g => g.Key).Select(g => g.Key);
        // Not paged: ordered by the sums on the client (a null SUM as 0), over the rows read in the following orderings.
        Assert.EndsWith("GROUP BY AccountId ORDER BY AccountId ASC", ascending.ToQueryString());
        Assert.Equal("SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId ORDER BY AccountId ASC", descending.ToQueryString());
        // Paged: sent as written.
        Assert.Contains("ORDER BY SUM(Rank__c) DESC NULLS LAST, AccountId ASC LIMIT", descending.Take(2).ToQueryString());

        var groups = ContactRows.GroupBy(c => c.AccountId);
        Assert.Equal(groups.OrderBy(g => g.Sum(c => c.Rank)).ThenBy(g => g.Key).Select(g => g.Key), (await ascending.ToListAsync()).Select(g => g.Key));
        Assert.Equal(groups.OrderByDescending(g => g.Sum(c => c.Rank)).ThenBy(g => g.Key).Select(g => g.Key), await descending.ToListAsync());
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Negated_comparisons_of_sums_turn_the_comparison_around(string evaluator)
    {
        await AssertGroups(evaluator, g => !(g.Sum(c => c.Rank) < 5), "(SUM(Rank__c) >= 5)");
        await AssertGroups(evaluator, g => !(g.Sum(c => c.Rank) > 5), "((SUM(Rank__c) <= 5) OR (SUM(Rank__c) = null))");
        await AssertGroups(evaluator, g => !(g.Sum(c => c.Rank) == 0), "((SUM(Rank__c) != 0) AND (SUM(Rank__c) != null))");
        await AssertGroups(evaluator, g => !(g.Sum(c => c.Rank) > 5 && g.Count() > 1),
            "(((SUM(Rank__c) <= 5) OR (SUM(Rank__c) = null)) OR (NOT (COUNT(Id) > 1)))");
        await AssertGroups(evaluator, g => g.Count() > 1 ? g.Sum(c => c.Rank) > 5 : g.Sum(c => c.Rank) < 1,
            "(((COUNT(Id) > 1) AND (SUM(Rank__c) > 5)) OR ((NOT (COUNT(Id) > 1)) AND ((SUM(Rank__c) < 1) OR (SUM(Rank__c) = null))))");
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Sums_compared_with_variables_match_the_groups_of_nulls_when_0_does(string evaluator)
    {
        foreach (var max in new int?[] { 5, 0, -1, null })
        {
            await using var context = CreateContext(evaluator);
            Assert.Equal(
                ContactRows.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) < max).Select(g => g.Key).Order(),
                (await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) < max).Select(g => g.Key).ToListAsync()).Order());
            Assert.Equal(
                ContactRows.GroupBy(c => c.AccountId).Where(g => !(g.Sum(c => c.Rank) <= max)).Select(g => g.Key).Order(),
                (await context.Contacts.GroupBy(c => c.AccountId).Where(g => !(g.Sum(c => c.Rank) <= max)).Select(g => g.Key).ToListAsync()).Order());
            Assert.Equal(
                ContactRows.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) != max).Select(g => g.Key).Order(),
                (await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) != max).Select(g => g.Key).ToListAsync()).Order());
        }
    }

    [Fact]
    public async Task Sums_compared_with_variables_are_sent_with_the_null_groups_when_0_matches()
    {
        var executed = new List<string>();
        var client = Substitute.For<ISalesforceClient>();
        client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            executed.Add(call.Arg<string>());
            return new SalesforceQueryResult(0, true, null, []);
        });
        await using var context = new NullContext(new DbContextOptionsBuilder<NullContext>().UseSalesforce(client).Options);
        foreach (var max in new int?[] { 5, -1, null })
        {
            await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) < max).Select(g => g.Key).ToListAsync();
        }

        foreach (var max in new int?[] { 5, 0, null })
        {
            await context.Contacts.GroupBy(c => c.AccountId).Where(g => g.Sum(c => c.Rank) != max).Select(g => g.Key).ToListAsync();
        }

        Assert.Equal(
        [
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING ((SUM(Rank__c) < 5) OR (SUM(Rank__c) = null))",
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING (SUM(Rank__c) < -1)",
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING COUNT(Id) < 0",
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING (SUM(Rank__c) != 5)",
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId HAVING ((SUM(Rank__c) != 0) AND (SUM(Rank__c) != null))",
            "SELECT AccountId g0, SUM(Rank__c) a1 FROM Contact GROUP BY AccountId"
        ], executed);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Projected_sums_of_groups_of_nulls_are_0(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        var sums = await context.Contacts.GroupBy(c => c.AccountId).Select(g => new { g.Key, Sum = g.Sum(c => c.Rank), Max = g.Max(c => c.Rank) }).ToListAsync();
        Assert.Equal(
            ContactRows.GroupBy(c => c.AccountId).Select(g => (g.Key, g.Sum(c => c.Rank), g.Max(c => c.Rank))).OrderBy(g => g.Key),
            sums.Select(g => (g.Key, g.Sum, g.Max)).OrderBy(g => g.Key));
        Assert.Equal(0, sums.Single(g => g.Key == "001B").Sum);
    }

    [Fact]
    public async Task Boolean_conditionals_over_nullable_ranges_keep_the_nulls_in_the_else_branch()
    {
        await AssertContacts(c => c.Rank > 5 ? c.DoNotCall : !c.DoNotCall,
            "WHERE (((Rank__c > 5) AND (DoNotCall = TRUE)) OR (((Rank__c <= 5) OR (Rank__c = null)) AND (DoNotCall = FALSE)))");
        await AssertContacts(c => c.LastActivity > Moment ? c.Department == "Sales" : c.Department != "Sales",
            "WHERE (((LastActivity__c > 2024-06-01T12:00:00Z) AND (Department = 'Sales')) OR (((LastActivity__c <= 2024-06-01T12:00:00Z) OR (LastActivity__c = null)) AND (Department != 'Sales')))");
    }

    [Fact]
    public async Task Compared_conditions_over_nullable_ranges_match_both_false_with_nulls()
    {
        await AssertContacts(c => (c.Rank > 5) == (c.Birthdate > Day),
            "WHERE (((Rank__c > 5) AND (Birthdate > 2024-06-01)) OR (((Rank__c <= 5) OR (Rank__c = null)) AND ((Birthdate <= 2024-06-01) OR (Birthdate = null))))");
        await AssertContacts(c => (c.Rank > 5) != (c.LastActivity > Moment),
            "WHERE (((Rank__c > 5) AND ((LastActivity__c <= 2024-06-01T12:00:00Z) OR (LastActivity__c = null))) OR (((Rank__c <= 5) OR (Rank__c = null)) AND (LastActivity__c > 2024-06-01T12:00:00Z)))");
        await AssertContacts(c => (string.Compare(c.Department, "M") > 0) == c.DoNotCall,
            "WHERE (((Department > 'M') AND (DoNotCall = TRUE)) OR ((NOT (Department > 'M')) AND (DoNotCall = FALSE)))");
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task All_of_a_child_relationship_counts_children_with_a_null_as_not_matching(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        foreach (var (predicate, subqueryWhere) in new (Expression<Func<Contact, bool>>, string)[]
                 {
                     (c => c.Rank > 2, "((Rank__c <= 2) OR (Rank__c = null))"),
                     (c => c.Birthdate < Day.AddDays(5), "((Birthdate >= 2024-06-06) OR (Birthdate = null))"),
                     (c => c.LastActivity > Moment.AddHours(-3), "((LastActivity__c <= 2024-06-01T09:00:00Z) OR (LastActivity__c = null))"),
                     (c => string.Compare(c.Department, "A") > 0, "(NOT (Department > 'A'))")
                 })
        {
            var compiled = predicate.Compile();
            var query = context.Accounts.Where(a => a.Contacts.AsQueryable().All(predicate));
            Assert.EndsWith($"WHERE Id NOT IN (SELECT AccountId FROM Contact WHERE {subqueryWhere})", query.ToQueryString());
            Assert.Equal(
                AccountRows.Where(a => a.Contacts.All(compiled)).Select(a => a.Name).Order(),
                (await query.Select(a => a.Name).ToListAsync()).Order());
        }
    }

    [Fact]
    public async Task A_member_of_a_conditional_s_null_branch_compares_as_a_null()
    {
        // A member of a null (((DateOnly?)null).Value.Year) compares as C# lifts a comparison of a null: == and ranges false,
        // != and negations true (it failed translation). c.Birthdate.Value.Year is CALENDAR_YEAR(Birthdate).
        await AssertContacts(
            c => (c.Department == null ? (DateOnly?)null : c.Birthdate).Value.Year == 2024,
            "WHERE ((NOT (Department = null)) AND (CALENDAR_YEAR(Birthdate) = 2024))",
            c => c.Department != null && c.Birthdate?.Year == 2024);
        await AssertContacts(
            c => !((c.Department == null ? (DateOnly?)null : c.Birthdate).Value.Year == 2024),
            "WHERE (NOT ((NOT (Department = null)) AND (CALENDAR_YEAR(Birthdate) = 2024)))",
            c => !(c.Department != null && c.Birthdate?.Year == 2024));
        await AssertContacts(
            c => (c.Department == null ? (DateOnly?)null : c.Birthdate).Value.Year != 2024,
            "WHERE ((Department = null) OR ((NOT (Department = null)) AND (CALENDAR_YEAR(Birthdate) != 2024)))",
            c => c.Department == null || c.Birthdate?.Year != 2024);

        // A branch evaluated now: the member of its null, and arithmetic of that, compare as a null too.
        var day = new DateOnly(2024, 6, 1);
        await AssertContacts(
            c => (c.Department == null ? (DateOnly?)null : day).Value.Year + 1 > 2024,
            "WHERE ((NOT (Department = null)) AND :day)",
            c => c.Department != null);
        await AssertContacts(
            c => !((c.Department == null ? (DateOnly?)null : day).Value.Year + 1 > 2024),
            "WHERE (NOT ((NOT (Department = null)) AND :day))",
            c => c.Department == null);
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task All_of_a_child_relationship_in_a_projection_counts_children_with_a_null_as_not_matching(string evaluator)
    {
        await using var context = CreateContext(evaluator);
        foreach (var (predicate, subqueryWhere) in new (Expression<Func<Contact, bool>>, string)[]
                 {
                     (c => c.Rank > 2, "((Rank__c <= 2) OR (Rank__c = null))"),
                     (c => c.Department != "Sales", "(NOT (Department != 'Sales'))")
                 })
        {
            // !a.Contacts.Any(c => !pred): the children that don't match, read by a child subquery.
            var compiled = predicate.Compile();
            var query = context.Accounts.Select(a => new { a.Name, All = a.Contacts.AsQueryable().All(predicate) });
            Assert.Equal($"SELECT Name, (SELECT Id FROM Contacts WHERE {subqueryWhere}) FROM Account", query.ToQueryString());
            Assert.Equal(
                AccountRows.Select(a => new { a.Name, All = a.Contacts.All(compiled) }).OrderBy(a => a.Name),
                (await query.ToListAsync()).OrderBy(a => a.Name));
        }
    }

    [Theory]
    [MemberData(nameof(Evaluators))]
    public async Task Merged_child_reads_filter_negated_ranges_as_Salesforce_does(string evaluator)
    {
        await using var context = CreateContext(evaluator);

        // One subquery of the children, each count applying its filter again on the client.
        var query = context.Accounts.Select(a => new { a.Name, All = a.Contacts.Count(), Low = a.Contacts.Count(c => !(c.Rank > 5)) });
        Assert.StartsWith("SELECT Name, (SELECT Rank__c FROM Contacts) FROM Account", query.ToQueryString());
        Assert.Equal(
            AccountRows.Select(a => new { a.Name, All = a.Contacts.Count, Low = a.Contacts.Count(c => !(c.Rank > 5)) }).OrderBy(a => a.Name),
            (await query.ToListAsync()).OrderBy(a => a.Name));
    }

    [Fact]
    public async Task All_of_a_query_counts_rows_with_a_null_as_not_matching()
    {
        await using var context = CreateContext();

        // Old: SELECT COUNT() FROM Contact WHERE (NOT (Rank__c > 0)) was 0 (the nulls are unknown), so All was true.
        Assert.False(await context.Contacts.AllAsync(c => c.Rank > 0));
        Assert.Contains(_log, l => l.Contains("SELECT COUNT() FROM Contact WHERE ((Rank__c <= 0) OR (Rank__c = null))"));
        await using var spec = CreateContext("spec");
        Assert.False(await spec.Contacts.AllAsync(c => c.Rank > 0));
        Assert.False(await spec.Contacts.Where(c => c.DoNotCall).AllAsync(c => c.LastActivity > Moment.AddHours(-3)));
        Assert.True(await spec.Contacts.Where(c => c.Rank != null && c.LastActivity != null).AllAsync(c => c.LastActivity > Moment.AddHours(-3)));
        Assert.False(await context.Contacts.Where(c => c.DoNotCall).AllAsync(c => c.LastActivity > Moment.AddHours(-3)));
        Assert.False(await context.Contacts.Where(c => c.Rank != null).AllAsync(c => c.Birthdate < Day.AddDays(5)));
        Assert.True(await context.Contacts.Where(c => c.Rank != null && c.LastActivity != null).AllAsync(c => c.LastActivity > Moment.AddHours(-3)));
    }

    [Fact]
    public void Negated_distances_fail_saying_what_to_write()
    {
        using var context = CreateContext();
        var error = Assert.Throws<InvalidOperationException>(
            () => context.Stores.Where(s => !(EF.Functions.Distance(s.Location, 1.5, 2.5, SalesforceDistanceUnit.Kilometers) < 10)).ToList());
        Assert.Contains("NOT (DISTANCE(...) < d)", error.Message);
        Assert.Contains("EF.Functions.Distance(...) > d", error.Message);
        error = Assert.Throws<InvalidOperationException>(
            () => context.Stores.Where(s => !(EF.Functions.Distance(s.Location, 1.5, 2.5, SalesforceDistanceUnit.Kilometers) > 10)).ToList());
        Assert.Contains("NOT (DISTANCE(...) > d)", error.Message);
        Assert.Contains("EF.Functions.Distance(...) < d", error.Message);
    }

    [Fact]
    public async Task Required_fields_need_no_null_check()
    {
        await using var context = CreateContext();
        Assert.EndsWith("WHERE (NOT (Score__c > 5))", context.Contacts.Where(c => !(c.Score > 5)).ToQueryString());
    }

    [Fact]
    public void Ranges_of_picklists_fail_saying_to_list_the_values()
    {
        // Salesforce compares picklist values as text ('High' < 'Mid'), not in the enum's order, and not consistently
        // for nulls.
        using var context = CreateContext();
        var error = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.Level > Level.Mid).ToList());
        Assert.Contains("picklist", error.Message);
        Assert.Contains("Contains", error.Message);
        Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => Level.Low <= c.Level).ToList());
        Assert.EndsWith("WHERE Level IN ('High')", context.Contacts.Where(c => new Level?[] { Level.High }.Contains(c.Level)).ToQueryString());
    }

    [Fact]
    public void Text_ranges_of_string_picklists_fail_saying_to_compare_for_equality()
    {
        // Checked in an org: StartDay < 'M' counts the null rows but StartDay = null AND StartDay < 'M' none, and
        // NOT (CountryCode > 'M') counts rows that are > 'M'.
        using var context = CreateContext();
        var error = Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => string.Compare(c.LeadSource, "M") < 0).ToList());
        Assert.Contains("picklist 'LeadSource'", error.Message);
        Assert.Contains("equality", error.Message);
        Assert.Contains(".Contains(x.LeadSource)", error.Message);
        Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => c.LeadSource!.CompareTo("M") >= 0).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Contacts.Where(c => 0 > string.Compare(c.LeadSource, "M")).ToList());

        // Equality, IN and ordering are unaffected, as are unmarked strings.
        Assert.EndsWith("WHERE (LeadSource = 'Web')", context.Contacts.Where(c => c.LeadSource == "Web").ToQueryString());
        Assert.EndsWith("WHERE LeadSource IN ('Web', 'Phone')",
            context.Contacts.Where(c => new[] { "Web", "Phone" }.Contains(c.LeadSource)).ToQueryString());
        Assert.EndsWith("ORDER BY LeadSource ASC", context.Contacts.OrderBy(c => c.LeadSource).ToQueryString());
        Assert.EndsWith("WHERE (Department < 'M')", context.Contacts.Where(c => string.Compare(c.Department, "M") < 0).ToQueryString());
    }

    [Fact]
    public void The_picklist_marker_on_a_property_not_stored_as_text_fails()
    {
        using var context = new MarkedNumberContext(new DbContextOptionsBuilder<MarkedNumberContext>().UseSalesforceInMemory(_org).Options);
        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("'Contact.Rank'", error.Message);
        Assert.Contains("IsSalesforcePicklist()", error.Message);
    }

    [Fact]
    public void A_marked_complex_member_s_range_names_its_path_and_a_marked_enum_is_allowed()
    {
        using var context = new MarkedAddressContext(new DbContextOptionsBuilder<MarkedAddressContext>().UseSalesforceInMemory(_org).Options);
        var error = Assert.Throws<InvalidOperationException>(
            () => context.Places.Where(p => string.Compare(p.BillingAddress.CountryCode, "M") > 0).ToList());
        Assert.Contains("picklist 'BillingCountryCode'", error.Message);
        Assert.Contains(".Contains(x.BillingAddress.CountryCode)", error.Message);

        // The marker on an enum is redundant (its ranges are refused anyway), not an error.
        Assert.EndsWith("WHERE (Level = 'High')", context.Places.Where(p => p.Level == Level.High).ToQueryString());
    }

    private class MarkedAddressContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Place> Places => Set<Place>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Place>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(p => p.Level).IsSalesforcePicklist();
                b.ComplexProperty(p => p.BillingAddress, c =>
                {
                    c.HasSalesforceFieldPrefix("Billing");
                    c.Property(a => a.CountryCode).IsSalesforcePicklist();
                });
            });
    }

    private class Place
    {
        public string Id { get; set; } = null!;
        public Level? Level { get; set; }
        public PlaceAddress BillingAddress { get; set; } = new();
    }

    private class PlaceAddress
    {
        public string? City { get; set; }
        public string? CountryCode { get; set; }
    }

    private class MarkedNumberContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(c => c.Rank).IsSalesforcePicklist();
                b.Ignore(c => c.Account);
            });
    }

    [Fact]
    public async Task Ranges_with_a_variable_that_is_null_are_false_and_their_negation_true()
    {
        foreach (var min in new int?[] { null, 5 })
        {
            await AssertContacts(c => !(c.Rank > min), "WHERE ((NOT (Rank__c > :min)) OR (Rank__c = null))", allowEmpty: true);
            await AssertContacts(c => c.Rank > min, "WHERE (Rank__c > :min)", allowEmpty: true);
            await AssertContacts(c => !(c.Score > min), "WHERE (NOT (Score__c > :min))", allowEmpty: true);
            await AssertContacts(c => !!(c.Rank > min), "WHERE (Rank__c > :min)", allowEmpty: true);
            await AssertContacts(c => c.Rank > min ? c.DoNotCall : !c.DoNotCall,
                "WHERE (((Rank__c > :min) AND (DoNotCall = TRUE)) OR (((NOT (Rank__c > :min)) OR (Rank__c = null)) AND (DoNotCall = FALSE)))", allowEmpty: true);
        }

        foreach (var name in new string?[] { null, "M" })
        {
            await AssertContacts(c => string.Compare(c.Department, name) > 0, "WHERE (Department > :name)", allowEmpty: true);
            await AssertContacts(c => string.Compare(c.Department, name) >= 0, "WHERE (Department >= :name)", allowEmpty: true);
            await AssertContacts(c => string.Compare(c.Department, name) < 0, "WHERE (Department < :name)", allowEmpty: true);
            await AssertContacts(c => string.Compare(c.Department, name) <= 0, "WHERE (Department <= :name)", allowEmpty: true);
            await AssertContacts(c => !(string.Compare(c.Department, name) > 0), "WHERE (NOT (Department > :name))", allowEmpty: true);
        }
    }

    [Fact]
    public async Task Ranges_with_a_null_value_are_sent_as_LINQ_evaluates_them()
    {
        // Salesforce isn't sent Rank__c > null: the range is false (for text, a null sorts first).
        var executed = new List<string>();
        var client = Substitute.For<ISalesforceClient>();
        client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            executed.Add(call.Arg<string>());
            return new SalesforceQueryResult(0, true, null, []);
        });
        await using var context = new NullContext(new DbContextOptionsBuilder<NullContext>().UseSalesforce(client).Options);
        int? min = null;
        string? name = null;
        await context.Contacts.Where(c => c.Rank > min).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => !(c.Rank > min)).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => !(c.Score > min)).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => string.Compare(c.Department, name) > 0 || string.Compare(c.LastName, name) <= 0).Select(c => c.LastName).ToListAsync();
        await context.Contacts.Where(c => string.Compare(c.Department, name) >= 0 && string.Compare(c.LastName, name) < 0).Select(c => c.LastName).ToListAsync();
        Assert.Equal(
        [
            "SELECT LastName FROM Contact WHERE (Id = null)",
            "SELECT LastName FROM Contact WHERE ((NOT (Id = null)) OR (Rank__c = null))",
            "SELECT LastName FROM Contact WHERE (NOT (Id = null))",
            "SELECT LastName FROM Contact WHERE ((Department != null) OR (LastName = null))",
            "SELECT LastName FROM Contact WHERE ((Id != null) AND (Id = null))"
        ], executed);
    }

    [Fact]
    public async Task Text_ranges_negated_twice_keep_their_null_rule()
    {
        // NOT (Department > 'M' OR Department = null) isn't Department <= 'M', which a null department satisfies.
        await AssertContacts(c => !(string.Compare(c.Department, "M") > 0 || c.Department == null),
            "WHERE (NOT ((Department > 'M') OR (Department = null)))");
    }

    [Fact]
    public void Negated_ranges_with_a_subquery_fail_saying_so()
    {
        // !(a && b) is !a || !b, which would put the subquery under OR.
        using var context = CreateContext();
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => !(a.AnnualRevenue > 5 && a.Contacts.Any())).ToList());
        Assert.Contains("inside OR", error.Message);
    }

    [Fact]
    public async Task Ranges_of_enums_stored_as_numbers_translate()
    {
        _org.Add("Contact", new Dictionary<string, object?> { ["Id"] = "003G", ["LastName"] = "Gil", ["Tier__c"] = 2 });
        _org.Add("Contact", new Dictionary<string, object?> { ["Id"] = "003H", ["LastName"] = "Hal", ["Tier__c"] = 0 });
        await using var context = CreateContext();
        var query = context.Contacts.Where(c => !(c.Tier > Level.Mid));
        Assert.EndsWith("WHERE ((Tier__c <= 1) OR (Tier__c = null))", query.ToQueryString());
        Assert.Equal(["Ann", "Bob", "Cid", "Dee", "Eve", "Fay", "Hal"], (await query.Select(c => c.LastName).ToListAsync()).Order());
    }

    public enum Level { Low, Mid, High }

    private class NullContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
        public DbSet<Store> Stores => Set<Store>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Founded).HasSalesforceFieldName("Founded__c");
            });
            modelBuilder.Entity<Contact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(c => c.Rank).HasSalesforceFieldName("Rank__c");
                b.Property(c => c.Score).HasSalesforceFieldName("Score__c");
                b.Property(c => c.LastActivity).HasSalesforceFieldName("LastActivity__c");
                b.Property(c => c.Tier).HasSalesforceFieldName("Tier__c").HasConversion<int?>();
                b.Property(c => c.LeadSource).IsSalesforcePicklist();
                b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            });
            modelBuilder.Entity<Store>(b =>
            {
                b.ToSalesforceObject("Store__c");
                b.ComplexProperty(s => s.Location).HasSalesforceGeolocation("Location__c");
            });
        }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public DateTime Founded { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string LastName { get; set; } = null!;
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public int? Rank { get; set; }
        public int Score { get; set; }
        public DateOnly? Birthdate { get; set; }
        public DateTimeOffset? LastActivity { get; set; }
        public string? Department { get; set; }
        public bool DoNotCall { get; set; }
        public Level? Level { get; set; }
        public Level? Tier { get; set; }
        public string? LeadSource { get; set; }
    }

    private class Store
    {
        public string Id { get; set; } = null!;
        public SalesforceGeolocation Location { get; set; } = null!;
    }
}
