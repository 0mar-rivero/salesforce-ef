using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceOperatorTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceOperatorTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        Returns();
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => Result(records));

    private static SalesforceQueryResult Result(string[] records, int? totalSize = null)
        => JsonSerializer.Deserialize<SalesforceQueryResult>(
            $$"""{"totalSize":{{totalSize ?? records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!;

    private SalesContext CreateContext() => new(new DbContextOptionsBuilder<SalesContext>().UseSalesforce(_client).Options);

    #region Aggregates

    [Fact]
    public async Task Sum_Min_Max_Average_use_aggregate_functions()
    {
        await using var context = CreateContext();

        Returns("""{"attributes":{"type":"AggregateResult"},"a0":1500.5}""");
        Assert.Equal(1500.5m, await context.Opportunities.Where(o => o.IsWon).SumAsync(o => o.Amount));
        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity WHERE (IsWon = TRUE)", _executedSoql[^1]);

        Returns("""{"a0":"2024-01-15"}""");
        Assert.Equal(new DateOnly(2024, 1, 15), await context.Opportunities.MinAsync(o => o.CloseDate));
        Assert.Equal("SELECT MIN(CloseDate) a0 FROM Opportunity", _executedSoql[^1]);

        Returns("""{"a0":42.0}""");
        Assert.Equal(42, context.Opportunities.Max(o => o.Probability));

        Returns("""{"a0":12.5}""");
        Assert.Equal(12.5, context.Opportunities.Average(o => o.Probability));
        Assert.Equal("SELECT AVG(Probability) a0 FROM Opportunity", _executedSoql[^1]);
    }

    [Fact]
    public async Task Aggregates_of_no_rows_follow_LINQ_semantics()
    {
        Returns("""{"a0":null}""");
        await using var context = CreateContext();

        Assert.Equal(0m, await context.Opportunities.SumAsync(o => o.Amount));
        Assert.Null(await context.Opportunities.MaxAsync(o => (int?)o.Probability));
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Opportunities.MaxAsync(o => o.Probability));
    }

    [Fact]
    public void Aggregate_of_a_projection_uses_the_projected_field()
    {
        Returns("""{"a0":7}""");
        using var context = CreateContext();

        Assert.Equal(7m, context.Opportunities.Select(o => o.Amount).Sum());
        Assert.Equal("SELECT SUM(Amount) a0 FROM Opportunity", _executedSoql.Single());
    }

    [Fact]
    public async Task GroupBy_selects_keys_and_aggregates()
    {
        Returns(
            """{"g0":"Prospecting","a1":3,"a2":1000.0,"a3":"2024-03-01"}""",
            """{"g0":"Closed Won","a1":1,"a2":250.5,"a3":null}""");
        await using var context = CreateContext();

        var rows = await context.Opportunities
            .GroupBy(o => o.StageName)
            .Select(g => new { Stage = g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount), Latest = g.Max(o => o.CloseDate) })
            .ToListAsync();

        Assert.Equal(
            "SELECT StageName g0, COUNT(Id) a1, SUM(Amount) a2, MAX(CloseDate) a3 FROM Opportunity GROUP BY StageName",
            _executedSoql.Single());
        Assert.Equal(("Prospecting", 3, 1000m, new DateOnly(2024, 3, 1)), (rows[0].Stage, rows[0].Count, rows[0].Total, rows[0].Latest));
        Assert.Equal(("Closed Won", 1, 250.5m), (rows[1].Stage, rows[1].Count, rows[1].Total));
    }

    [Fact]
    public void GroupBy_supports_composite_keys_having_and_ordering_by_aggregates()
    {
        using var context = CreateContext();

        var query = context.Opportunities
            .Where(o => o.Amount > 0)
            .GroupBy(o => new { o.StageName, o.IsWon })
            .Select(g => new { g.Key.StageName, g.Key.IsWon, Count = g.Count() })
            .Where(x => x.Count > 10)
            .OrderByDescending(x => x.Count)
            .Take(5);

        Assert.Equal(
            "SELECT StageName g0, IsWon g1, COUNT(Id) a2 FROM Opportunity WHERE (Amount > 0) GROUP BY StageName, IsWon "
            + "HAVING (COUNT(Id) > 10) ORDER BY COUNT(Id) DESC LIMIT :p",
            query.ToQueryString());
    }

    [Fact]
    public void GroupBy_by_date_part()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT CALENDAR_YEAR(CreatedDate) g0, SUM(Amount) a1 FROM Opportunity GROUP BY CALENDAR_YEAR(CreatedDate)",
            context.Opportunities.GroupBy(o => o.CreatedDate.Year).Select(g => new { Year = g.Key, Total = g.Sum(o => o.Amount) }).ToQueryString());
    }

    [Fact]
    public void Whole_groups_are_grouped_on_the_client()
    {
        using var context = CreateContext();

        // The rows, grouped as they're read (see SalesforceClientOperationTests).
        Assert.DoesNotContain("GROUP BY", context.Opportunities.GroupBy(o => o.StageName).ToQueryString());
        // Groups filtered before a Select of them that isn't of aggregates: neither SOQL's nor the client's.
        Assert.Throws<InvalidOperationException>(() => context.Opportunities.GroupBy(o => o.StageName).Where(g => g.Count() > 1).ToList());
    }

    #endregion

    #region Distinct

    [Fact]
    public async Task Distinct_projection_becomes_GROUP_BY()
    {
        Returns("""{"g0":"Prospecting"}""", """{"g0":"Closed Won"}""");
        await using var context = CreateContext();

        var stages = await context.Opportunities.Where(o => o.Amount > 0).Select(o => o.StageName).Distinct().ToListAsync();

        Assert.Equal("SELECT StageName g0 FROM Opportunity WHERE (Amount > 0) GROUP BY StageName", _executedSoql.Single());
        Assert.Equal(["Prospecting", "Closed Won"], stages);
    }

    [Fact]
    public void Distinct_on_several_fields_can_be_ordered()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT StageName g0, IsWon g1 FROM Opportunity GROUP BY StageName, IsWon ORDER BY StageName ASC",
            context.Opportunities.Select(o => new { o.StageName, o.IsWon }).Distinct().OrderBy(x => x.StageName).ToQueryString());
    }

    [Fact]
    public void Distinct_of_values_computed_on_the_client_fails_rather_than_returning_duplicates()
    {
        using var context = CreateContext();

        // GROUP BY Name would return "Acme" and "Apple" as two rows, both "A" after Substring.
        Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Select(o => o.Name!.Substring(0, 1)).Distinct().ToList());
    }

    [Fact]
    public void Equals_with_an_explicit_cast_compares_the_cast_value()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (Probability = 5)",
            context.Opportunities.Where(o => ((long)o.Probability).Equals(5L)).ToQueryString());
    }

    [Fact]
    public void Distinct_entities_are_already_distinct()
    {
        using var context = CreateContext();

        Assert.Equal(context.Opportunities.ToQueryString(), context.Opportunities.Distinct().ToQueryString());
    }

    [Fact]
    public async Task Counting_distinct_values_and_groups_uses_the_number_of_groups()
    {
        // An aggregate query's totalSize is its number of groups.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result(["""{"g0":"A"}""", """{"g0":"B"}"""], totalSize: 2));
        await using var context = CreateContext();

        Assert.Equal(2, await context.Opportunities.Select(o => o.StageName).Distinct().CountAsync());
        Assert.Equal(2, context.Opportunities.GroupBy(o => o.StageName).Count());
        Assert.True(context.Opportunities.GroupBy(o => o.StageName).Select(g => new { g.Key, N = g.Count() }).Where(x => x.N > 5).Any());

        Assert.Equal("SELECT StageName g0 FROM Opportunity GROUP BY StageName", _executedSoql[0]);
        Assert.Equal("SELECT StageName g0 FROM Opportunity GROUP BY StageName", _executedSoql[1]);
        Assert.Equal("SELECT StageName g0, COUNT(Id) a1 FROM Opportunity GROUP BY StageName HAVING (COUNT(Id) > 5)", _executedSoql[2]);
    }

    [Fact]
    public async Task ConvertCurrency_converts_in_projections()
    {
        Returns("""{"Amount":100,"cc0":92.5}""");
        await using var context = CreateContext();

        var row = await context.Opportunities
            .Select(o => new { o.Amount, Converted = EF.Functions.ConvertCurrency(o.Amount) })
            .SingleAsync();

        Assert.Equal("SELECT Amount, convertCurrency(Amount) cc0 FROM Opportunity LIMIT 2", _executedSoql.Single());
        Assert.Equal((100m, 92.5m), (row.Amount, row.Converted));
    }

    [Fact]
    public void ConvertCurrency_cannot_filter()
    {
        using var context = CreateContext();

        Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Where(o => EF.Functions.ConvertCurrency(o.Amount) > 100).ToList());
    }

    #endregion

    #region Composition after Select

    [Fact]
    public async Task Where_and_OrderBy_after_Select_map_back_to_fields()
    {
        Returns("""{"Name":"Big deal","Amount":10}""");
        await using var context = CreateContext();

        var rows = await context.Opportunities
            .Select(o => new { Title = o.Name, Value = o.Amount })
            .Where(x => x.Value > 5)
            .OrderBy(x => x.Title)
            .ToListAsync();

        Assert.Equal("SELECT Amount, Name FROM Opportunity WHERE (Amount > 5) ORDER BY Name ASC", _executedSoql.Single());
        Assert.Equal("Big deal", rows.Single().Title);
    }

    #endregion

    #region Dates

    [Fact]
    public void Date_parts_use_date_functions()
    {
        using var context = CreateContext();
        var day = new DateTime(2024, 1, 15, 13, 0, 0, DateTimeKind.Utc);

        Assert.EndsWith("WHERE ((CALENDAR_YEAR(CreatedDate) = 2024) AND (CALENDAR_MONTH(CreatedDate) >= 6))",
            context.Opportunities.Where(o => o.CreatedDate.Year == 2024 && o.CreatedDate.Month >= 6).ToQueryString());

        // The datetime parameter is rendered as a date for DAY_ONLY.
        context.Opportunities.Where(o => o.CreatedDate.Date == day).ToList();
        Assert.EndsWith("WHERE (DAY_ONLY(CreatedDate) = 2024-01-15)", _executedSoql.Single());

        Assert.EndsWith("WHERE (DAY_IN_MONTH(CloseDate) = 1)",
            context.Opportunities.Where(o => o.CloseDate.Day == 1).ToQueryString());
    }

    [Fact]
    public async Task Grouping_by_date_reads_DAY_ONLY_as_DateTime()
    {
        Returns("""{"g0":"2024-01-15","a1":3}""");
        await using var context = CreateContext();

        var row = await context.Opportunities
            .GroupBy(o => o.CreatedDate.Date)
            .Select(g => new { Day = g.Key, Count = g.Count() })
            .SingleAsync();

        Assert.Equal((new DateTime(2024, 1, 15), 3), (row.Day, row.Count));
    }

    [Fact]
    public void Date_parts_can_use_the_user_s_time_zone()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (HOUR_IN_DAY(convertTimezone(CreatedDate)) >= 9)",
            context.Opportunities.Where(o => EF.Functions.ConvertTimezone(o.CreatedDate).Hour >= 9).ToQueryString());

        Assert.Equal(
            "SELECT DAY_ONLY(convertTimezone(CreatedDate)) g0, COUNT(Id) a1 FROM Opportunity GROUP BY DAY_ONLY(convertTimezone(CreatedDate))",
            context.Opportunities
                .GroupBy(o => EF.Functions.ConvertTimezone(o.CreatedDate).Date)
                .Select(g => new { Day = g.Key, Count = g.Count() })
                .ToQueryString());

        // SOQL only allows convertTimezone() inside a date function.
        Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Where(o => EF.Functions.ConvertTimezone(o.CreatedDate) > DateTime.UtcNow).ToList());
    }

    [Fact]
    public void Date_literals_are_supported()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE ((CloseDate = THIS_QUARTER) AND (CreatedDate > LAST_N_DAYS:30))",
            context.Opportunities
                .Where(o => o.CloseDate == DateOnly.FromDateTime(EF.Functions.DateLiteral("THIS_QUARTER"))
                            && o.CreatedDate > EF.Functions.DateLiteral("LAST_N_DAYS:30"))
                .ToQueryString());
    }

    [Fact]
    public void Invalid_date_literals_are_rejected()
    {
        using var context = CreateContext();
        var literal = "TODAY OR Name != null";

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Where(o => o.CreatedDate == EF.Functions.DateLiteral(literal)).ToList());

        Assert.Contains("not a valid SOQL date literal", exception.Message);
        Assert.Empty(_executedSoql);
    }

    #endregion

    [Fact]
    public async Task IncludeDeleted_uses_queryAll()
    {
        _client.ExecuteSoqlIncludingDeletedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result(["""{"Id":"006","Name":"Gone","Amount":1,"IsWon":false,"StageName":null,"Probability":0,"CloseDate":"2024-01-01","CreatedDate":"2024-01-01T00:00:00.000+0000","IsDeleted":true}"""]));
        await using var context = CreateContext();

        var deleted = await context.Opportunities.IncludeDeleted().Where(o => o.IsDeleted).ToListAsync();

        Assert.True(deleted.Single().IsDeleted);
        Assert.Empty(_executedSoql);
        await _client.Received(1).ExecuteSoqlIncludingDeletedAsync(Arg.Is<string>(s => s.EndsWith("WHERE (IsDeleted = TRUE)")), Arg.Any<CancellationToken>());
    }

    #region Long IN lists

    [Fact]
    public async Task Long_Contains_lists_are_split_into_several_queries()
    {
        var ids = Enumerable.Range(0, 1200).Select(i => $"006{i:D15}").ToList();
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Result([$$"""{"Name":"{{call.Arg<string>().Length}}"}"""]));
        await using var context = CreateContext();

        var names = await context.Opportunities.Where(o => o.Name != null && ids.Contains(o.Id)).Select(o => o.Name).ToListAsync();

        Assert.True(_executedSoql.Count > 1);
        Assert.Equal(_executedSoql.Count, names.Count);
        Assert.All(_executedSoql, soql => Assert.True(Uri.EscapeDataString(soql).Length <= 15_000));
        Assert.All(_executedSoql, soql => Assert.StartsWith("SELECT Name FROM Opportunity WHERE ((Name != null) AND Id IN (", soql));

        // Every id is queried exactly once.
        var queried = _executedSoql.SelectMany(s => System.Text.RegularExpressions.Regex.Matches(s, "'(006\\d{15})'").Select(m => m.Groups[1].Value)).ToList();
        Assert.Equal(ids.Order(), queried.Order());
    }

    [Fact]
    public async Task Counts_over_long_lists_are_summed()
    {
        var ids = Enumerable.Range(0, 1200).Select(i => $"006{i:D15}").ToList();
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result([], totalSize: 7));
        await using var context = CreateContext();

        var count = await context.Opportunities.CountAsync(o => ids.Contains(o.Id));

        Assert.Equal(7 * _executedSoql.Count, count);
        Assert.True(_executedSoql.Count > 1);
    }

    [Fact]
    public void Long_lists_that_cannot_be_split_fail_clearly()
    {
        var ids = Enumerable.Range(0, 1200).Select(i => $"006{i:D15}").ToList();
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Opportunities.Where(o => ids.Contains(o.Id)).OrderBy(o => o.Name).ToList());

        Assert.Contains("OrderBy", exception.Message);
        Assert.Empty(_executedSoql);
    }

    #endregion

    #region Synchronous calls

    [Fact]
    public void Synchronous_calls_do_not_deadlock_under_a_synchronization_context()
    {
        // Continuations that capture the context are never run, like a blocked UI thread.
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(10);
                return Result(["""{"Id":"006","Name":"A","Amount":1,"IsWon":false,"StageName":null,"Probability":0,"CloseDate":"2024-01-01","CreatedDate":"2024-01-01T00:00:00.000+0000","IsDeleted":false}"""]);
            });
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(10);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 204, default))
                    .ToList();
            });

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());
            try
            {
                using var context = CreateContext();
                var opportunity = context.Opportunities.ToList().Single();
                opportunity.Name = "B";
                context.SaveChanges();
            }
            catch (Exception e)
            {
                failure = e;
            }
        });

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Synchronous ToList/SaveChanges deadlocked.");
        Assert.Null(failure);
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }
    }

    #endregion

    private class SalesContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public bool IsWon { get; set; }
        public string? StageName { get; set; }
        public int Probability { get; set; }
        public DateOnly CloseDate { get; set; }
        public DateTime CreatedDate { get; set; }
        public bool IsDeleted { get; set; }
    }
}
