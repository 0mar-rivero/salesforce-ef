using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Salesforce.EntityFrameworkCore.Query;

public class SalesforceComplianceTest : ComplianceTestBase
{
    protected override Assembly TargetAssembly => typeof(NorthwindWhereQuerySalesforceTest).Assembly;
}
