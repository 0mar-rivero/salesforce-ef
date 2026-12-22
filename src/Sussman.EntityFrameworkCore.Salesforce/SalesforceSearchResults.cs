using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>The results of <c>context.SearchAsync(...)</c>: one list per query, in order.</summary>
public sealed class SalesforceSearchResults : SalesforceQueryResults
{
    internal SalesforceSearchResults(IReadOnlyList<IReadOnlyList<object>> results, IReadOnlyList<Type> elementTypes)
        : base(results, elementTypes)
    {
    }
}
