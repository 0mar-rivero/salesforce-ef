using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sussman.EntityFrameworkCore.Salesforce.Testing;

/// <summary>
/// The Sussman Apex helper (SussmanRecordService) in memory, as Salesforce runs it: lead conversion (an account, a
/// contact and an opportunity, the lead marked converted) and merges (the duplicates' related records moved to the
/// master, the duplicates deleted).
/// </summary>
internal sealed partial class InMemorySalesforceClient
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private JsonNode Helper(string path, JsonElement body)
    {
        lock (Org.Lock)
        {
            return path == "sussman/v1/merge" ? Merge(body) : new JsonArray(body.EnumerateArray().Select(ConvertLead).ToArray());
        }
    }

    private JsonNode ConvertLead(JsonElement request)
    {
        var leadId = Text(request, "leadId");
        var snapshot = Org.Snapshot();
        try
        {
            var lead = Existing(leadId, "Lead");
            if (lead["IsConverted"]?.GetValue<bool>() == true)
            {
                return Failure(leadId, "CANNOT_UPDATE_CONVERTED_LEAD", "cannot reference converted lead");
            }

            var name = lead["Company"]?.GetValue<string>() is { Length: > 0 } company
                ? company
                : $"{lead["FirstName"]?.GetValue<string>()} {lead["LastName"]?.GetValue<string>()}".Trim();
            // As Salesforce: an existing contact needs its account, and must be on it.
            if (Text(request, "contactId") is { } givenContact
                && (Text(request, "accountId") is not { } givenAccount || Existing(givenContact, "Contact")["AccountId"]?.GetValue<string>() != Existing(givenAccount, "Account").Id))
            {
                return Failure(leadId, "INVALID_CROSS_REFERENCE_KEY", "a contact to convert into needs its account (accountId), and must be on it");
            }

            var accountId = Text(request, "accountId") is { } existingAccount
                ? Existing(existingAccount, "Account").Id
                : Org.Insert("Account", Fields(("Name", name), ("OwnerId", Text(request, "ownerId") ?? lead["OwnerId"]?.GetValue<string>()))).Id;
            var contactId = Text(request, "contactId") is { } existingContact
                ? Existing(existingContact, "Contact").Id
                : Org.Insert("Contact", Fields(
                    ("FirstName", lead["FirstName"]?.GetValue<string>()), ("LastName", lead["LastName"]?.GetValue<string>()),
                    ("Email", lead["Email"]?.GetValue<string>()), ("Phone", lead["Phone"]?.GetValue<string>()), ("Title", lead["Title"]?.GetValue<string>()),
                    ("AccountId", accountId))).Id;
            string? opportunityId = null;
            if (!request.TryGetProperty("createOpportunity", out var create) || create.ValueKind != JsonValueKind.False)
            {
                opportunityId = Org.Insert("Opportunity", Fields(
                    ("Name", Text(request, "opportunityName") ?? name), ("AccountId", accountId), ("StageName", "Prospecting"),
                    ("CloseDate", DateTime.UtcNow.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Id;
            }

            Org.Update("Lead", lead.Id, Fields(
                ("IsConverted", true), ("Status", Text(request, "convertedStatus") ?? "Closed - Converted"),
                ("ConvertedAccountId", accountId), ("ConvertedContactId", contactId), ("ConvertedOpportunityId", opportunityId),
                ("ConvertedDate", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))), null);
            return new JsonObject
            {
                ["success"] = true, ["leadId"] = leadId, ["accountId"] = accountId, ["contactId"] = contactId, ["opportunityId"] = opportunityId,
                ["errors"] = new JsonArray()
            };
        }
        catch (InMemorySaveException e)
        {
            // Each lead on its own (allOrNone false): this one's changes undone.
            Org.Restore(snapshot);
            return Failure(leadId, e.ErrorCode, e.Message);
        }
    }

    private JsonNode Merge(JsonElement request)
    {
        var masterId = Text(request, "masterId");
        var duplicateIds = request.GetProperty("duplicateIds").EnumerateArray().Select(d => d.GetString()!).ToList();
        var snapshot = Org.Snapshot();
        try
        {
            var master = Org.FindRecord(masterId ?? "") is { IsDeleted: false } found
                ? found
                : throw new InMemorySaveException(400, "INVALID_CROSS_REFERENCE_KEY", "invalid cross reference id");
            if (master.ObjectName is not ("Lead" or "Contact" or "Account" or "Case"))
            {
                throw new InMemorySaveException(400, "INVALID_TYPE", $"{master.ObjectName} records can't be merged: only leads, contacts, accounts and cases");
            }

            var duplicates = duplicateIds.Select(id => Existing(id, master.ObjectName)).ToList();
            if (duplicates.Any(d => d.Id == master.Id))
            {
                throw new InMemorySaveException(400, "INVALID_ID_FIELD", "the master record can't be one of its duplicates");
            }

            // Related records (any field holding a duplicate's Id) move to the master, then the duplicates are deleted.
            var ids = duplicates.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            var updated = new List<string>();
            foreach (var record in Org.AllRecords().Where(r => !ids.Contains(r.Id)).ToList())
            {
                var moved = record.Fields
                    .Where(f => f.Key != "Id" && f.Value is JsonValue value && value.GetValueKind() == JsonValueKind.String && ids.Contains(value.GetValue<string>()))
                    .Select(f => f.Key)
                    .ToList();
                if (moved.Count > 0)
                {
                    Org.Update(record.ObjectName, record.Id, moved.ToDictionary(f => f, _ => (JsonNode?)JsonValue.Create(master.Id)), null);
                    updated.Add(record.Id);
                }
            }

            foreach (var duplicate in duplicates)
            {
                Org.Delete(duplicate.Id, null);
            }

            return new JsonObject
            {
                ["success"] = true, ["masterId"] = master.Id, ["mergedIds"] = new JsonArray(duplicates.Select(d => (JsonNode?)d.Id).ToArray()),
                ["updatedRelatedIds"] = new JsonArray(updated.Select(u => (JsonNode?)u).ToArray()), ["errors"] = new JsonArray()
            };
        }
        catch (InMemorySaveException e)
        {
            Org.Restore(snapshot);
            return new JsonObject
            {
                ["success"] = false, ["masterId"] = masterId, ["mergedIds"] = new JsonArray(), ["updatedRelatedIds"] = new JsonArray(),
                ["errors"] = new JsonArray(Error(e.ErrorCode, e.Message))
            };
        }
    }

    private InMemorySalesforceOrg.Record Existing(string? id, string objectName)
        => id != null && Org.FindRecord(id) is { IsDeleted: false } record && string.Equals(record.ObjectName, objectName, StringComparison.OrdinalIgnoreCase)
            ? record
            : throw new InMemorySaveException(400, "INVALID_CROSS_REFERENCE_KEY", $"invalid cross reference id: no {objectName} '{id}'");

    private static Dictionary<string, JsonNode?> Fields(params (string Name, object? Value)[] fields)
        => fields.Where(f => f.Value != null).ToDictionary(f => f.Name, f => (JsonNode?)JsonValue.Create(f.Value), StringComparer.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static JsonObject Failure(string? leadId, string code, string message)
        => new() { ["success"] = false, ["leadId"] = leadId, ["errors"] = new JsonArray(Error(code, message)) };

    private static JsonObject Error(string code, string message)
        => new() { ["statusCode"] = code, ["message"] = message, ["fields"] = new JsonArray() };
}
