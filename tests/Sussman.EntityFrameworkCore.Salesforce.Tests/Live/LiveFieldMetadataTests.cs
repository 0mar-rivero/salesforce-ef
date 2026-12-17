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
/// Read-only checks of the field facts the model carries from the describe: fields Salesforce can't group by are
/// described as such, refused by the org, scaffolded with <c>IsSalesforceGroupable(false)</c> and refused by the provider
/// before a query is sent.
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
