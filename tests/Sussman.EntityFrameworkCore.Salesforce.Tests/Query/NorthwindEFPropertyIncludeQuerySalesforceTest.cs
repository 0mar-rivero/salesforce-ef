using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Query;

public class NorthwindEFPropertyIncludeQuerySalesforceTest : NorthwindEFPropertyIncludeQueryTestBase<NorthwindQuerySalesforceFixture<NoopModelCustomizer>>
{
    public NorthwindEFPropertyIncludeQuerySalesforceTest(
        NorthwindQuerySalesforceFixture<NoopModelCustomizer> fixture,
        ITestOutputHelper testOutputHelper)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(testOutputHelper);
    }
}
