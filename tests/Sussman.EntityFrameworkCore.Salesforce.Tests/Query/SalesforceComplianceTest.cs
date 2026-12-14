using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Sussman.EntityFrameworkCore.Salesforce.Query;

public class SalesforceComplianceTest : ComplianceTestBase
{
    protected override Assembly TargetAssembly => typeof(NorthwindWhereQuerySalesforceTest).Assembly;
}
