using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Xunit;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Query;

public class NorthwindGroupByQuerySalesforceTest : NorthwindGroupByQueryTestBase<NorthwindQuerySalesforceFixture<NoopModelCustomizer>>
{
    public NorthwindGroupByQuerySalesforceTest(
        NorthwindQuerySalesforceFixture<NoopModelCustomizer> fixture,
        ITestOutputHelper testOutputHelper)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(testOutputHelper);
    }

    // EF Core's relational providers can't return groups after Where or OrderBy of them; this provider groups the rows on
    // the client (as for a final GroupBy) and filters and orders the groups there.
    public override Task GroupBy_Where_with_grouping_result(bool async)
        => AssertQuery(
            async,
            ss => from c in ss.Set<Customer>()
                  group c by c.City into e
                  where e.Key.StartsWith("S")
                  select e,
            elementSorter: e => e.Key,
            elementAsserter: (e, a) => AssertGrouping(e, a));

    // Text keys are ordered on the client as Salesforce orders text (SalesforceCollation), not by the current culture.
    public override Task GroupBy_OrderBy_with_grouping_result(bool async)
        => AssertQuery(
            async,
            ss => from c in ss.Set<Customer>()
                  group c by c.City into e
                  orderby e.Key
                  select e,
            ss => ss.Set<Customer>().GroupBy(c => c.City).OrderBy(e => e.Key, SalesforceCollation.Comparer),
            elementAsserter: (e, a) => AssertGrouping(e, a),
            assertOrder: true);

    // Distinct of groups changes nothing (each has its own key), so it's dropped: relational providers refuse it.
    public override Task GroupBy_Distinct(bool async)
        => AssertQuery(
            async,
            ss => from g in ss.Set<Order>().GroupBy(o => o.CustomerID).Distinct()
                  select g.Key);

    // The page of groups is taken on the client (text keys ordered as Salesforce orders text), Distinct of it dropped.
    public override Task GroupBy_with_orderby_take_skip_distinct_followed_by_group_key_projection(bool async)
        => AssertQuery(
            async,
            ss => from g in ss.Set<Order>().GroupBy(o => o.CustomerID).OrderBy(g => g.Key).Take(5).Skip(3).Distinct()
                  select g.Key,
            ss => from g in ss.Set<Order>().GroupBy(o => o.CustomerID).OrderBy(g => g.Key, SalesforceCollation.Comparer).Take(5).Skip(3)
                  select g.Key,
            assertOrder: true);
}
