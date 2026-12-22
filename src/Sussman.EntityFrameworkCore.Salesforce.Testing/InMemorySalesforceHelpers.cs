using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sussman.Salesforce;
using Sussman.Salesforce.Soap;

namespace Sussman.EntityFrameworkCore.Salesforce.Testing;

/// <summary>
/// The SOAP API's record operations in memory, as Salesforce runs them: lead conversion (an account, a contact and an
/// opportunity, the lead marked converted), merges (the duplicates' related records moved to the master, the duplicates
/// deleted), restores from the Recycle Bin, and the duplicate rules set with <see cref="InMemorySalesforceOrg.AddDuplicateRule"/>.
/// </summary>
internal sealed partial class InMemorySalesforceClient
{
    private static readonly HashSet<string> Mergeable = new(StringComparer.OrdinalIgnoreCase) { "Lead", "Contact", "Account", "Case" };

    public Task<IReadOnlyList<SalesforceLeadConvertResult>> ConvertLeadsAsync(IReadOnlyList<SalesforceLeadConvert> leads, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckLeads(leads);
        lock (Org.Lock)
        {
            return Task.FromResult<IReadOnlyList<SalesforceLeadConvertResult>>(leads.Select(ConvertLead).ToList());
        }
    }

    public Task<IReadOnlyList<SalesforceMergeResult>> MergeAsync(IReadOnlyList<SalesforceMerge> merges, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckMerges(merges);
        lock (Org.Lock)
        {
            return Task.FromResult<IReadOnlyList<SalesforceMergeResult>>(merges.Select(Merge).ToList());
        }
    }

    public Task<IReadOnlyList<SalesforceUndeleteResult>> UndeleteAsync(IReadOnlyList<string> ids, bool allOrNone = false, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckIds(ids, SalesforceSoapClient.MaxRecords);
        lock (Org.Lock)
        {
            var snapshot = Org.Snapshot();
            var results = new List<SalesforceUndeleteResult>();
            foreach (var id in ids)
            {
                try
                {
                    Org.Undelete(id);
                    results.Add(new SalesforceUndeleteResult(id, true, []));
                }
                catch (InMemorySaveException e)
                {
                    results.Add(new SalesforceUndeleteResult(id, false, [new SalesforceError(e.ErrorCode, e.Message)]));
                }
            }

            if (allOrNone && results.Any(r => !r.IsSuccess))
            {
                // As Salesforce: none restored; the others report why they weren't.
                Org.Restore(snapshot);
                results = results.Select(r => r.IsSuccess
                    ? r with { IsSuccess = false, Errors = [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "Record rolled back because not all records were valid and the request was using AllOrNone header")] }
                    : r).ToList();
            }

            return Task.FromResult<IReadOnlyList<SalesforceUndeleteResult>>(results);
        }
    }

    public Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesAsync(
        string objectName, IReadOnlyList<IReadOnlyDictionary<string, object?>> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        SalesforceSoapInputs.CheckCount(records, SalesforceSoapClient.MaxDuplicateChecks, nameof(records));
        lock (Org.Lock)
        {
            return Task.FromResult<IReadOnlyList<SalesforceDuplicateResult>>(records
                .Select(r => Duplicates(objectName, new Dictionary<string, object?>(r, StringComparer.OrdinalIgnoreCase), null))
                .ToList());
        }
    }

    public Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesByIdsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckIds(ids, SalesforceSoapClient.MaxDuplicateChecks);
        lock (Org.Lock)
        {
            return Task.FromResult<IReadOnlyList<SalesforceDuplicateResult>>(ids.Select(id => Org.FindRecord(id) is { IsDeleted: false } record
                    ? Duplicates(record.ObjectName, record.Snapshot(), record.Id)
                    : new SalesforceDuplicateResult(false, [], [new SalesforceError("INVALID_ID_FIELD", $"invalid record id: {id}")]))
                .ToList());
        }
    }

    private SalesforceDuplicateResult Duplicates(string objectName, IReadOnlyDictionary<string, object?> candidate, string? candidateId)
    {
        var existing = Org.RecordsOf(objectName, includeDeleted: false).Where(r => r.Id != candidateId).ToList();
        var rules = Org.DuplicateRules(objectName).Select(rule => new SalesforceDuplicateRule(
            rule.Name, objectName, rule.AllowSave, null,
            // A field a record doesn't have reads as null, as the rule's documentation says.
            existing.Where(r => rule.Matches(new NullForMissing(candidate), new NullForMissing(r.Snapshot()))).Select(r => new SalesforceDuplicateMatch(r.Id, r.ObjectName, rule.Name, null)).ToList()));
        return new SalesforceDuplicateResult(true, rules.ToList(), []);
    }

    private SalesforceLeadConvertResult ConvertLead(SalesforceLeadConvert request)
    {
        var snapshot = Org.Snapshot();
        try
        {
            var lead = Existing(request.LeadId, "Lead");
            if (lead["IsConverted"]?.GetValue<bool>() == true)
            {
                return Failure("CANNOT_UPDATE_CONVERTED_LEAD", "This lead was already converted.");
            }

            // As Salesforce: an existing contact needs its account, and must be on it.
            if (request.ContactId is { } givenContact
                && (request.AccountId is not { } givenAccount || Existing(givenContact, "Contact")["AccountId"]?.GetValue<string>() != Existing(givenAccount, "Account").Id))
            {
                return Failure("INVALID_CROSS_REFERENCE_KEY", "a contact to convert into needs its account (AccountId), and must be on it");
            }

            var name = lead["Company"]?.GetValue<string>() is { Length: > 0 } company
                ? company
                : $"{lead["FirstName"]?.GetValue<string>()} {lead["LastName"]?.GetValue<string>()}".Trim();
            var accountId = request.AccountId is { } existingAccount
                ? Existing(existingAccount, "Account").Id
                : Org.Insert("Account", Fields(("Name", name), ("OwnerId", request.OwnerId ?? lead["OwnerId"]?.GetValue<string>()))).Id;
            var contactId = request.ContactId is { } existingContact
                ? Existing(existingContact, "Contact").Id
                : Org.Insert("Contact", Fields(
                    ("FirstName", lead["FirstName"]?.GetValue<string>()), ("LastName", lead["LastName"]?.GetValue<string>()),
                    ("Email", lead["Email"]?.GetValue<string>()), ("Phone", lead["Phone"]?.GetValue<string>()), ("Title", lead["Title"]?.GetValue<string>()),
                    ("AccountId", accountId))).Id;
            var opportunityId = request.CreateOpportunity
                ? Org.Insert("Opportunity", Fields(
                    ("Name", request.OpportunityName ?? name), ("AccountId", accountId), ("StageName", "Prospecting"),
                    ("CloseDate", DateTime.UtcNow.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Id
                : null;

            Org.Update("Lead", lead.Id, Fields(
                ("IsConverted", true), ("Status", request.ConvertedStatus ?? "Closed - Converted"),
                ("ConvertedAccountId", accountId), ("ConvertedContactId", contactId), ("ConvertedOpportunityId", opportunityId),
                ("ConvertedDate", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))), null);
            return new SalesforceLeadConvertResult
            {
                LeadId = lead.Id,
                IsSuccess = true,
                AccountId = accountId,
                ContactId = contactId,
                OpportunityId = opportunityId,
                Errors = []
            };
        }
        catch (InMemorySaveException e)
        {
            // Each lead on its own: this one's changes undone.
            Org.Restore(snapshot);
            return Failure(e.ErrorCode, e.Message);
        }

        SalesforceLeadConvertResult Failure(string code, string message)
            => new() { LeadId = request.LeadId, IsSuccess = false, Errors = [new SalesforceError(code, message)] };
    }

    private SalesforceMergeResult Merge(SalesforceMerge request)
    {
        var snapshot = Org.Snapshot();
        try
        {
            if (!Mergeable.Contains(request.ObjectName))
            {
                throw new InMemorySaveException(400, "INVALID_TYPE", $"{request.ObjectName} records can't be merged: only leads, contacts, accounts and cases");
            }

            var master = Existing(request.MasterId, request.ObjectName);
            if (request.DuplicateIds.Contains(master.Id))
            {
                throw new InMemorySaveException(400, "INVALID_ID_FIELD", $"The master record id {master.Id} appears in the merge id list");
            }

            var duplicates = request.DuplicateIds.Select(id => Existing(id, request.ObjectName)).ToList();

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

            return new SalesforceMergeResult(master.Id, true, duplicates.Select(d => d.Id).ToList(), updated, []);
        }
        catch (InMemorySaveException e)
        {
            Org.Restore(snapshot);
            return new SalesforceMergeResult(request.MasterId, false, [], [], [new SalesforceError(e.ErrorCode, e.Message)]);
        }
    }

    private InMemorySalesforceOrg.Record Existing(string? id, string objectName)
        => id != null && Org.FindRecord(id) is { IsDeleted: false } record && string.Equals(record.ObjectName, objectName, StringComparison.OrdinalIgnoreCase)
            ? record
            : throw new InMemorySaveException(400, "INVALID_CROSS_REFERENCE_KEY", $"invalid cross reference id: no {objectName} '{id}'");

    private static Dictionary<string, JsonNode?> Fields(params (string Name, object? Value)[] fields)
        => fields.Where(f => f.Value != null).ToDictionary(f => f.Name, f => (JsonNode?)JsonValue.Create(f.Value), StringComparer.OrdinalIgnoreCase);
}
