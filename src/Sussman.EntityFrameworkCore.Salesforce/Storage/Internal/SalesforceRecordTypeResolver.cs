using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Looks up the Ids of record types (by object and developer name) for inserts into entities mapped with
/// <c>HasSalesforceRecordType</c>. One query per object, cached for the context.
/// </summary>
public sealed class SalesforceRecordTypeResolver(ISalesforceClient client)
{
    private readonly Dictionary<string, Dictionary<string, string>> _byObject = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Id of the entity type's record type, or <c>null</c> if it isn't mapped to one.</summary>
    public async Task<string?> FindIdAsync(IEntityType entityType, bool async, CancellationToken cancellationToken)
    {
        if (entityType.GetSalesforceRecordType() is not { } developerName)
        {
            return null;
        }

        var objectName = entityType.GetSalesforceObjectName();
        if (!_byObject.TryGetValue(objectName, out var ids))
        {
            var soql = "SELECT Id, DeveloperName FROM RecordType WHERE SobjectType = "
                       + SalesforceQuerySqlGenerator.FormatLiteral(objectName) + " AND IsActive = TRUE";
            var result = await SalesforceCalls.RunAsync(
                client, async, ct => client.ExecuteSoqlAsync(soql, ct), (c, ct) => c.ExecuteSoql(soql, ct), cancellationToken)
                .ConfigureAwait(false);

            // Record types are few (a handful per object): one page.
            ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in result.Records)
            {
                if (SalesforceValueReader.ReadValue(record.GetProperty("DeveloperName"), typeof(string)) is string name
                    && SalesforceValueReader.ReadValue(record.GetProperty("Id"), typeof(string)) is string id)
                {
                    ids.TryAdd(name, id);
                }
            }

            _byObject[objectName] = ids;
        }

        return ids.TryGetValue(developerName, out var recordTypeId)
            ? recordTypeId
            : throw new InvalidOperationException(
                $"'{entityType.DisplayName()}' is mapped to the record type '{developerName}', but '{objectName}' has no active "
                + "record type with that developer name. Check HasSalesforceRecordType(...) and that the record type is active.");
    }
}
