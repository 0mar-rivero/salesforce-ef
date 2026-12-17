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
/// Checks of the field facts the model carries from the describe: fields Salesforce can't group by, filter on or sort by
/// are described as such, refused by the org, scaffolded with <c>IsSalesforceGroupable(false)</c>,
/// <c>IsSalesforceFilterable(false)</c> and <c>IsSalesforceSortable(false)</c>, and refused by the provider before a query is
/// sent. Read-only, but for an account one test creates and deletes.
/// </summary>
[Trait("Category", "Live")]
public class LiveFieldMetadataTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Fields_the_describe_says_can_t_be_grouped_are_refused_by_the_org()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var opportunity = await client.DescribeAsync("Opportunity");

        // A number with decimals, a currency, a percent and a date/time; a date and a picklist group.
        foreach (var name in new[] { "TotalOpportunityQuantity", "Amount", "Probability", "CreatedDate" })
        {
            Assert.False(opportunity.FindField(name)!.Groupable, name);
            var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync($"SELECT {name} FROM Opportunity GROUP BY {name}"));
            output.WriteLine($"GROUP BY {name} => {error.ErrorCode}: {error.Message}");
            Assert.Equal("MALFORMED_QUERY", error.ErrorCode);
            Assert.Contains($"field '{name}' can not be grouped in a query call", error.Message);
        }

        Assert.True(opportunity.FindField("CloseDate")!.Groupable);
        Assert.True(opportunity.FindField("StageName")!.Groupable);
        _ = await client.ExecuteSoqlAsync("SELECT CALENDAR_YEAR(CreatedDate) y, COUNT(Id) c FROM Opportunity GROUP BY CALENDAR_YEAR(CreatedDate)");
    }

    [LiveFact]
    public async Task Fields_the_describe_says_can_t_be_filtered_or_sorted_are_refused_by_the_org()
    {
        using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var account = await client.DescribeAsync("Account");
        var opportunity = await client.DescribeAsync("Opportunity");
        var @case = await client.DescribeAsync("Case");

        // Long text areas and a computed checkbox: neither; Case.Comments sorts but doesn't filter; ordinary fields both.
        Assert.False(account.FindField("Description")!.Filterable);
        Assert.False(account.FindField("Description")!.Sortable);
        Assert.False(opportunity.FindField("HasOpenActivity")!.Filterable);
        Assert.False(opportunity.FindField("HasOpenActivity")!.Sortable);
        Assert.True(opportunity.FindField("HasOpenActivity")!.Groupable);
        Assert.False(@case.FindField("Comments")!.Filterable);
        Assert.True(@case.FindField("Comments")!.Sortable);
        Assert.True(account.FindField("Name")!.Filterable);
        Assert.True(account.FindField("Name")!.Sortable);

        async Task Refused(string soql, string errorCode, string message)
        {
            var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync(soql));
            output.WriteLine($"{soql} => {error.ErrorCode}: {error.Message}");
            Assert.Equal(errorCode, error.ErrorCode);
            Assert.Contains(message, error.Message);
        }

        // Whatever the data: a top-level WHERE, HAVING (of a field that groups), ORDER BY, a parent's field, a semi-join.
        await Refused("SELECT Id FROM Account WHERE Description != null", "INVALID_FIELD", "field 'Description' can not be filtered in a query call");
        await Refused("SELECT Id FROM Account WHERE Description LIKE 'a%'", "INVALID_FIELD", "field 'Description' can not be filtered in a query call");
        await Refused("SELECT Id FROM Opportunity WHERE HasOpenActivity = true", "INVALID_FIELD", "field 'HasOpenActivity' can not be filtered in a query call");
        await Refused("SELECT HasOpenActivity, COUNT(Id) FROM Opportunity GROUP BY HasOpenActivity HAVING HasOpenActivity = true",
            "INVALID_FIELD", "field 'HasOpenActivity' can not be filtered in a query call");
        await Refused("SELECT Id FROM Case WHERE Comments = 'x'", "INVALID_FIELD", "field 'Comments' can not be filtered in a query call");
        await Refused("SELECT Id FROM Account ORDER BY Description", "MALFORMED_QUERY", "field 'Description' can not be sorted in a query call");
        await Refused("SELECT Id FROM Opportunity ORDER BY HasOpenActivity", "MALFORMED_QUERY", "field 'HasOpenActivity' can not be sorted in a query call");
        await Refused("SELECT Id FROM Contact WHERE Account.Description = 'x'", "INVALID_FIELD", "field 'Description' can not be filtered in a query call");
        await Refused("SELECT Id FROM Contact ORDER BY Account.Description", "MALFORMED_QUERY", "field 'Description' can not be sorted in a query call");
        await Refused("SELECT Id FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE Description = 'x')",
            "INVALID_FIELD", "field 'Description' can not be filtered in a query call");
        _ = await client.ExecuteSoqlAsync("SELECT Id FROM Case ORDER BY Comments LIMIT 1");
        _ = await client.ExecuteSoqlAsync("SELECT HasOpenActivity, COUNT(Id) FROM Opportunity GROUP BY HasOpenActivity");

        // A date function of a date/time that can't be filtered fails as the field does (ActivityFieldHistory's CreatedDate,
        // a big object's); DISTANCE of a location, whose compound field can't be filtered, filters.
        var history = await client.DescribeAsync("ActivityFieldHistory");
        Assert.False(history.FindField("CreatedDate")!.Filterable);
        await Refused("SELECT Id FROM ActivityFieldHistory WHERE CALENDAR_YEAR(CreatedDate) = 2024", "INVALID_FIELD", "field 'CreatedDate' can not be filtered in a query call");
        await Refused("SELECT Id FROM ActivityFieldHistory WHERE DAY_ONLY(CreatedDate) = 2024-01-01", "INVALID_FIELD", "field 'CreatedDate' can not be filtered in a query call");
        if (account.Fields.FirstOrDefault(f => f.Type == "location" && !f.Filterable) is { } location)
        {
            _ = await client.ExecuteSoqlAsync($"SELECT Id FROM Account WHERE DISTANCE({location.Name}, GEOLOCATION(1, 2), 'km') < 5");
        }

        // A child subquery's only once there are parent records: the provider refuses them whatever the data.
        var name = LiveSettings.RecordPrefix + "filter-sort-" + Guid.NewGuid().ToString("N")[..8];
        var created = await client.CreateRecordsAsync([new SalesforceNewRecord("Account", new Dictionary<string, object?> { ["Name"] = name })]);
        var accountId = Assert.Single(created).Id!;
        try
        {
            var children = $"SELECT Id, (SELECT Id FROM Contacts WHERE Description = 'x') FROM Account WHERE Name = '{name}'";
            var ordered = $"SELECT Id, (SELECT Id FROM Contacts ORDER BY Description) FROM Account WHERE Name = '{name}'";
            await Refused(children, "INVALID_FIELD", "field 'Description' can not be filtered in a query call");
            await Refused(ordered, "MALFORMED_QUERY", "field 'Description' can not be sorted in a query call");
            Assert.Equal(0, (await client.ExecuteSoqlAsync(children.Replace(name, name + "-none", StringComparison.Ordinal))).TotalSize);
            Assert.Equal(0, (await client.ExecuteSoqlAsync(ordered.Replace(name, name + "-none", StringComparison.Ordinal))).TotalSize);
        }
        finally
        {
            await client.DeleteRecordsAsync([accountId]);
        }
    }

    [LiveFact]
    public async Task The_scaffolded_model_marks_fields_that_can_t_be_filtered_or_sorted_and_the_provider_refuses_them_before_sending()
    {
        using var services = LiveSettings.CreateServices();
        var files = await new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffolder(services.GetRequiredService<ISalesforceClient>())
            .ScaffoldAsync(new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffoldingOptions
            {
                Objects = ["Account", "Case"],
                Namespace = "Live.FilterSort",
                ContextName = "FilterSortContext",
                UseDataAnnotations = true
            });
        var account = files.Single(f => f.FileName == "Account.cs").Content;
        Assert.Matches(@"\[SalesforceFilterable\(false\)\]\s+\[SalesforceSortable\(false\)\]\s+public string\? Description \{", account);
        var @case = files.Single(f => f.FileName == "Case.cs").Content;
        Assert.Matches(@"\[SalesforceFilterable\(false\)\]\s+public string\? Comments \{", @case);

        var contextType = SalesforceScaffolderTests.Compile(files).GetType("Live.FilterSort.FilterSortContext")!;
        var optionsBuilder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType))!;
        var sent = new List<string>();
        optionsBuilder.UseSalesforce(LiveSettings.CreateConfig()).LogTo(m => { sent.Add(m); output.WriteLine(m); }, LogLevel.Information);
        await using var context = (DbContext)Activator.CreateInstance(contextType, optionsBuilder.Options)!;

        var validation = await context.Database.ValidateSalesforceModelAsync();
        Assert.True(validation.Issues.Count == 0, validation.ToString());

        // Where(a => a.Description != null), OrderBy(a => a.Description), refused; Case's OrderBy(c => c.Comments) is sent.
        IQueryable<object> Query(string set, string method, string member, bool notNull)
        {
            var source = (IQueryable<object>)contextType.GetProperty(set)!.GetValue(context)!;
            var parameter = System.Linq.Expressions.Expression.Parameter(source.ElementType, "e");
            System.Linq.Expressions.Expression body = System.Linq.Expressions.Expression.Property(parameter, member);
            if (notNull)
            {
                body = System.Linq.Expressions.Expression.NotEqual(body, System.Linq.Expressions.Expression.Constant(null, typeof(string)));
            }

            var lambda = System.Linq.Expressions.Expression.Lambda(body, parameter);
            return (IQueryable<object>)source.Provider.CreateQuery(System.Linq.Expressions.Expression.Call(typeof(Queryable), method,
                method == nameof(Queryable.Where) ? [source.ElementType] : [source.ElementType, typeof(string)], source.Expression, lambda));
        }

        sent.Clear();
        var where = Assert.Throws<InvalidOperationException>(() => Query("Accounts", nameof(Queryable.Where), "Description", notNull: true).Take(1).ToList());
        output.WriteLine(where.Message);
        Assert.Contains("Salesforce can't filter on the field 'Description'", where.Message);
        var orderBy = Assert.Throws<InvalidOperationException>(() => Query("Accounts", nameof(Queryable.OrderBy), "Description", notNull: false).Take(1).ToList());
        Assert.Contains("Salesforce can't sort by the field 'Description'", orderBy.Message);
        Assert.DoesNotContain(sent, m => m.Contains("Description", StringComparison.Ordinal) && m.Contains("WHERE", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, m => m.Contains("ORDER BY Description", StringComparison.Ordinal));

        _ = Query("Cases", nameof(Queryable.OrderBy), "Comments", notNull: false).Take(1).ToList();
        Assert.Contains(sent, m => m.Contains("ORDER BY Comments", StringComparison.Ordinal));
    }

    [LiveFact]
    public async Task The_scaffolded_model_marks_them_and_the_provider_refuses_their_GROUP_BY_before_sending()
    {
        using var services = LiveSettings.CreateServices();
        var files = await new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffolder(services.GetRequiredService<ISalesforceClient>())
            .ScaffoldAsync(new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffoldingOptions
            {
                Objects = ["Opportunity"],
                Namespace = "Live.Groupable",
                ContextName = "GroupableContext"
            });
        var code = files.Single(f => f.FileName == "GroupableContext.cs").Content;
        Assert.Contains("b.Property(e => e.TotalOpportunityQuantity).IsSalesforceGroupable(false);", code);
        Assert.DoesNotContain("e.StageName).IsSalesforceGroupable", code);

        var contextType = SalesforceScaffolderTests.Compile(files).GetType("Live.Groupable.GroupableContext")!;
        var optionsBuilder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType))!;
        var sent = new List<string>();
        optionsBuilder.UseSalesforce(LiveSettings.CreateConfig()).LogTo(m => { sent.Add(m); output.WriteLine(m); }, LogLevel.Information);
        await using var context = (DbContext)Activator.CreateInstance(contextType, optionsBuilder.Options)!;

        var validation = await context.Database.ValidateSalesforceModelAsync();
        Assert.True(validation.Issues.Count == 0, validation.ToString());

        var opportunities = (IQueryable<object>)contextType.GetProperty("Opportunities")!.GetValue(context)!;
        var quantity = System.Linq.Expressions.Expression.Parameter(opportunities.ElementType, "o");
        var selector = System.Linq.Expressions.Expression.Lambda(System.Linq.Expressions.Expression.Property(quantity, "TotalOpportunityQuantity"), quantity);
        var distinct = opportunities.Provider.CreateQuery(System.Linq.Expressions.Expression.Call(typeof(Queryable), nameof(Queryable.Distinct), [selector.ReturnType],
            System.Linq.Expressions.Expression.Call(typeof(Queryable), nameof(Queryable.Select), [opportunities.ElementType, selector.ReturnType], opportunities.Expression, selector)));

        sent.Clear();
        var exception = Assert.Throws<InvalidOperationException>(() => distinct.Cast<object>().ToList());
        output.WriteLine(exception.Message);
        Assert.Contains("Salesforce can't group by the field 'TotalOpportunityQuantity'", exception.Message);
        Assert.DoesNotContain(sent, m => m.Contains("GROUP BY", StringComparison.Ordinal));
    }
}
