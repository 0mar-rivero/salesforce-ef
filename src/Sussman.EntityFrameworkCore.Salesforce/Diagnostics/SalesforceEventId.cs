using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

// ReSharper disable once CheckNamespace
namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// Event IDs for events logged by the Salesforce provider, for use with <c>ConfigureWarnings</c> or log filtering.
/// </summary>
public static class SalesforceEventId
{
    private enum Id
    {
        ExecutedQuery = CoreEventId.ProviderBaseId,
        ExecutedNextRecords,
        ExecutedSave,
        SaveSpansMultipleRequests
    }

    private static readonly string CommandPrefix = DbLoggerCategory.Database.Command.Name + ".";
    private static readonly string UpdatePrefix = DbLoggerCategory.Update.Name + ".";

    /// <summary>A SOQL query was executed (Information). Literal values are shown only with sensitive data logging.</summary>
    public static readonly EventId ExecutedQuery = new((int)Id.ExecutedQuery, CommandPrefix + Id.ExecutedQuery);

    /// <summary>The next page of a query's results was fetched (Debug).</summary>
    public static readonly EventId ExecutedNextRecords = new((int)Id.ExecutedNextRecords, CommandPrefix + Id.ExecutedNextRecords);

    /// <summary>A Composite API request saving changes was executed (Information).</summary>
    public static readonly EventId ExecutedSave = new((int)Id.ExecutedSave, CommandPrefix + Id.ExecutedSave);

    /// <summary>
    /// SaveChanges needed more than one Composite API request, so the save is atomic per request only (Warning).
    /// </summary>
    public static readonly EventId SaveSpansMultipleRequests = new((int)Id.SaveSpansMultipleRequests, UpdatePrefix + Id.SaveSpansMultipleRequests);
}
