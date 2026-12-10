using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Salesforce.EntityFrameworkCore.Diagnostics.Internal;

public class SalesforceLoggingDefinitions : LoggingDefinitions
{
    public EventDefinitionBase? LogExecutedQuery;
    public EventDefinitionBase? LogExecutedNextRecords;
    public EventDefinitionBase? LogExecutedSave;
    public EventDefinitionBase? LogSaveSpansMultipleRequests;
}
