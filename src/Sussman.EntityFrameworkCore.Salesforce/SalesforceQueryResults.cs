using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>The results of several queries run together (<c>context.QueryBatchAsync(...)</c>, <c>context.SearchAsync(...)</c>): one list per query, in order.</summary>
public sealed class SalesforceQueryResults
{
    private readonly IReadOnlyList<IReadOnlyList<object>> _results;
    private readonly IReadOnlyList<Type> _elementTypes;

    internal SalesforceQueryResults(IReadOnlyList<IReadOnlyList<object>> results, IReadOnlyList<Type> elementTypes)
    {
        _results = results;
        _elementTypes = elementTypes;
    }

    /// <summary>The results of the query at <paramref name="index"/>.</summary>
    public IReadOnlyList<object> this[int index] => _results[index];

    /// <summary>The number of queries.</summary>
    public int Count => _results.Count;

    /// <summary>
    /// The results of the query whose elements are <typeparamref name="T"/> (or, if none, the first whose elements are
    /// assignable to it, e.g. a base type of a record type hierarchy).
    /// </summary>
    public IReadOnlyList<T> Of<T>()
    {
        var index = _elementTypes.ToList().IndexOf(typeof(T));
        if (index < 0)
        {
            index = _elementTypes.ToList().FindIndex(t => typeof(T).IsAssignableFrom(t));
        }

        return index >= 0
            ? _results[index].Cast<T>().ToList()
            : throw new InvalidOperationException($"None of the queries returns '{typeof(T).Name}'.");
    }
}
