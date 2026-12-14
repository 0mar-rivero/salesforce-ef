using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Query;

public class NorthwindWhereQuerySalesforceTest : NorthwindWhereQueryTestBase<NorthwindQuerySalesforceFixture<NoopModelCustomizer>>
{
    public NorthwindWhereQuerySalesforceTest(
        NorthwindQuerySalesforceFixture<NoopModelCustomizer> fixture,
        ITestOutputHelper testOutputHelper)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(testOutputHelper);
    }
    public override async Task Where_simple(bool async)
    {
        await base.Where_simple(async);
    }
}
