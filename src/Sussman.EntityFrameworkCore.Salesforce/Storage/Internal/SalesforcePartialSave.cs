using Microsoft.EntityFrameworkCore.Update;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// While active (<c>SaveChangesPartialAsync</c>), a save keeps going past records Salesforce refuses: requests are sent
/// with <c>allOrNone: false</c>, and each refused record (with what it depended on) is recorded here instead of failing
/// the save.
/// </summary>
internal static class SalesforcePartialSave
{
    private static readonly AsyncLocal<List<(IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)>?> Failures = new();

    public static List<(IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)>? Current => Failures.Value;

    public static IDisposable Begin(out List<(IUpdateEntry Entry, IReadOnlyList<Sussman.Salesforce.SalesforceError> Errors, bool Conflict)> failures)
    {
        var previous = Failures.Value;
        Failures.Value = failures = [];
        return new Restore(previous);
    }

    private sealed class Restore(List<(IUpdateEntry, IReadOnlyList<Sussman.Salesforce.SalesforceError>, bool)>? previous) : IDisposable
    {
        public void Dispose() => Failures.Value = previous;
    }
}
