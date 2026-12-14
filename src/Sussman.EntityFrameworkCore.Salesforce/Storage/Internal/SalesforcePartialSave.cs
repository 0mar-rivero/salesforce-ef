using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Update;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// While active (<c>SaveChangesPartialAsync</c>), the context's save keeps going past records Salesforce refuses:
/// requests are sent with <c>allOrNone: false</c>, and each refused record (with what it depended on) is recorded here
/// instead of failing the save. Only for that context: other contexts saved meanwhile (e.g. from an interceptor) save as usual.
/// </summary>
internal static class SalesforcePartialSave
{
    private static readonly AsyncLocal<Scope?> Current = new();

    public static List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)>? For(DbContext context)
        => Current.Value is { } scope && ReferenceEquals(scope.Context, context) ? scope.Failures : null;

    public static IDisposable Begin(DbContext context, out List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> failures)
    {
        var previous = Current.Value;
        var scope = new Scope(context, []);
        Current.Value = scope;
        failures = scope.Failures;
        return new Restore(previous);
    }

    private sealed record Scope(DbContext Context, List<(IUpdateEntry Entry, IReadOnlyList<SalesforceError> Errors, bool Conflict)> Failures);

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
