using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Sussman.EntityFrameworkCore.Salesforce.Diagnostics.Internal;

public class SalesforceLoggingDefinitions : LoggingDefinitions
{
    public EventDefinitionBase? LogExecutedQuery;
    public EventDefinitionBase? LogExecutedNextRecords;
    public EventDefinitionBase? LogExecutedSave;
    public EventDefinitionBase? LogSaveSpansMultipleRequests;
}
