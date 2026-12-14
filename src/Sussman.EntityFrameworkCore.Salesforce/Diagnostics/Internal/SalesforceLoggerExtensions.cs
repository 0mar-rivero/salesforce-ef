using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;

/// <summary>
/// Logging for the Salesforce provider, following EF Core's event-definition pattern so that events respect
/// <c>LogTo</c>, <c>ConfigureWarnings</c>, diagnostic listeners and sensitive data logging.
/// </summary>
public static class SalesforceLoggerExtensions
{
    public static void ExecutedQuery(
        this IDiagnosticsLogger<DbLoggerCategory.Database.Command> diagnostics,
        string soql,
        TimeSpan elapsed)
    {
        var definition = GetDefinitions(diagnostics).LogExecutedQuery ??= new EventDefinition<string, string>(
            diagnostics.Options,
            SalesforceEventId.ExecutedQuery,
            LogLevel.Information,
            "SalesforceEventId.ExecutedQuery",
            level => LoggerMessage.Define<string, string>(
                level, SalesforceEventId.ExecutedQuery, "Executed SOQL query ({elapsed}ms):{soql}"));

        Log(diagnostics, (EventDefinition<string, string>)definition, FormatElapsed(elapsed), Environment.NewLine + soql);
    }

    public static void ExecutedNextRecords(
        this IDiagnosticsLogger<DbLoggerCategory.Database.Command> diagnostics,
        int recordCount,
        TimeSpan elapsed)
    {
        var definition = GetDefinitions(diagnostics).LogExecutedNextRecords ??= new EventDefinition<int, string>(
            diagnostics.Options,
            SalesforceEventId.ExecutedNextRecords,
            LogLevel.Debug,
            "SalesforceEventId.ExecutedNextRecords",
            level => LoggerMessage.Define<int, string>(
                level, SalesforceEventId.ExecutedNextRecords, "Fetched the next {recordCount} record(s) of a SOQL query ({elapsed}ms)."));

        Log(diagnostics, (EventDefinition<int, string>)definition, recordCount, FormatElapsed(elapsed));
    }

    public static void ExecutedSave(
        this IDiagnosticsLogger<DbLoggerCategory.Database.Command> diagnostics,
        IReadOnlyList<string> operations,
        TimeSpan elapsed)
    {
        var definition = GetDefinitions(diagnostics).LogExecutedSave ??= new EventDefinition<int, string, string>(
            diagnostics.Options,
            SalesforceEventId.ExecutedSave,
            LogLevel.Information,
            "SalesforceEventId.ExecutedSave",
            level => LoggerMessage.Define<int, string, string>(
                level, SalesforceEventId.ExecutedSave, "Executed Salesforce composite request with {operationCount} operation(s) ({elapsed}ms):{operations}"));

        var typed = (EventDefinition<int, string, string>)definition;
        var formattedOperations = string.Concat(operations.Select(o => Environment.NewLine + "  " + o));

        if (diagnostics.ShouldLog(typed))
        {
            typed.Log(diagnostics, operations.Count, FormatElapsed(elapsed), formattedOperations);
        }

        if (diagnostics.NeedsEventData(typed, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            diagnostics.DispatchEventData(
                typed,
                new EventData(typed, (d, _) => ((EventDefinition<int, string, string>)d).GenerateMessage(
                    operations.Count, FormatElapsed(elapsed), formattedOperations)),
                diagnosticSourceEnabled,
                simpleLogEnabled);
        }
    }

    public static void SaveSpansMultipleRequests(
        this IDiagnosticsLogger<DbLoggerCategory.Update> diagnostics,
        int changeCount,
        int requestCount)
    {
        var definition = GetDefinitions(diagnostics).LogSaveSpansMultipleRequests ??= new EventDefinition<int, int>(
            diagnostics.Options,
            SalesforceEventId.SaveSpansMultipleRequests,
            LogLevel.Warning,
            "SalesforceEventId.SaveSpansMultipleRequests",
            level => LoggerMessage.Define<int, int>(
                level,
                SalesforceEventId.SaveSpansMultipleRequests,
                "SaveChanges is saving {changeCount} changes in {requestCount} Salesforce composite requests. Each request is "
                + "all-or-nothing, but if a later request fails, changes saved by earlier requests are not rolled back."));

        Log(diagnostics, (EventDefinition<int, int>)definition, changeCount, requestCount);
    }

    private static void Log<TCategory, T1, T2>(
        IDiagnosticsLogger<TCategory> diagnostics,
        EventDefinition<T1, T2> definition,
        T1 arg1,
        T2 arg2)
        where TCategory : LoggerCategory<TCategory>, new()
    {
        if (diagnostics.ShouldLog(definition))
        {
            definition.Log(diagnostics, arg1, arg2);
        }

        if (diagnostics.NeedsEventData(definition, out var diagnosticSourceEnabled, out var simpleLogEnabled))
        {
            diagnostics.DispatchEventData(
                definition,
                new EventData(definition, (d, _) => ((EventDefinition<T1, T2>)d).GenerateMessage(arg1, arg2)),
                diagnosticSourceEnabled,
                simpleLogEnabled);
        }
    }

    private static SalesforceLoggingDefinitions GetDefinitions(IDiagnosticsLogger diagnostics)
        => (SalesforceLoggingDefinitions)diagnostics.Definitions;

    private static string FormatElapsed(TimeSpan elapsed)
        => elapsed.TotalMilliseconds.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
}
