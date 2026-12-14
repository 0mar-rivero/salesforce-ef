using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.Soap;

/// <summary>
/// The Salesforce SOAP API's record operations that the REST API doesn't have, as the connection's user: lead conversion,
/// merges, restoring from the Recycle Bin and duplicate rules. Register it with <c>services.AddSalesforce().AddSoapClient()</c>;
/// it uses the connection's sign-in (the SOAP API takes the same OAuth token), HTTP pipeline and API version. Each call
/// returns one result per input, in order: inputs Salesforce refuses don't throw (check their <c>IsSuccess</c>); a failure
/// of the request itself (sign-in, limits) does.
/// </summary>
public interface ISalesforceSoapClient
{
    /// <summary>Converts up to 200 leads into accounts, contacts and (by default) opportunities (<c>convertLead</c>).</summary>
    Task<IReadOnlyList<SalesforceLeadConvertResult>> ConvertLeadsAsync(IReadOnlyList<SalesforceLeadConvert> leads, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs up to 200 merges (<c>merge</c>), each of up to two duplicates into its master: the duplicates are deleted, and
    /// their related records move to the master. Each merge applies entirely or not at all.
    /// </summary>
    Task<IReadOnlyList<SalesforceMergeResult>> MergeAsync(IReadOnlyList<SalesforceMerge> merges, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores up to 200 records from the Recycle Bin (<c>undelete</c>), with what was deleted with them. With
    /// <paramref name="allOrNone"/>, one that can't be restored keeps all of them deleted.
    /// </summary>
    Task<IReadOnlyList<SalesforceUndeleteResult>> UndeleteAsync(IReadOnlyList<string> ids, bool allOrNone = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the org's active duplicate rules on up to 50 records of <paramref name="objectName"/> given by their fields
    /// (<c>findDuplicates</c>), e.g. before inserting them: the existing records they match, without saving anything.
    /// </summary>
    Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesAsync(
        string objectName, IReadOnlyList<IReadOnlyDictionary<string, object?>> records, CancellationToken cancellationToken = default);

    /// <summary>Runs the org's active duplicate rules on up to 50 existing records (<c>findDuplicatesByIds</c>).</summary>
    Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesByIdsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
}

/// <summary>The SOAP API client (the partner endpoint, <c>/services/Soap/u/{version}</c>).</summary>
public sealed class SalesforceSoapClient(HttpClient httpClient, ISalesforceTokenProvider tokens, string apiVersion) : ISalesforceSoapClient
{
    /// <summary>The most records one call converts, merges or restores.</summary>
    public const int MaxRecords = 200;

    /// <summary>The most records one duplicate check takes.</summary>
    public const int MaxDuplicateChecks = 50;

    /// <summary>The most duplicates one merge takes (with its master: three records).</summary>
    public const int MaxMergeDuplicates = 2;

    private static readonly XNamespace Envelope = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Partner = "urn:partner.soap.sforce.com";
    private static readonly XNamespace SObject = "urn:sobject.partner.soap.sforce.com";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    public async Task<IReadOnlyList<SalesforceLeadConvertResult>> ConvertLeadsAsync(IReadOnlyList<SalesforceLeadConvert> leads, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckLeads(leads);

        // The org's first converted status, read once, for leads that don't name one.
        string? defaultStatus = null;
        if (leads.Any(l => l.ConvertedStatus == null))
        {
            var query = await CallAsync(new XElement(Partner + "query",
                    new XElement(Partner + "queryString", "SELECT MasterLabel FROM LeadStatus WHERE IsConverted = true ORDER BY SortOrder LIMIT 1")),
                cancellationToken).ConfigureAwait(false);
            defaultStatus = query.Descendants(SObject + "MasterLabel").FirstOrDefault()?.Value;
        }

        // Without one (the org has no converted status), those leads fail on their own; the others are sent.
        var unconvertible = defaultStatus == null ? leads.Where(l => l.ConvertedStatus == null).ToHashSet() : [];
        var sent = leads.Where(l => !unconvertible.Contains(l)).ToList();
        if (sent.Count == 0)
        {
            return leads.Select(NoStatus).ToList();
        }

        var body = new XElement(Partner + "convertLead", sent.Select(lead => new XElement(Partner + "leadConverts",
            Optional("accountId", lead.AccountId),
            Optional("contactId", lead.ContactId),
            new XElement(Partner + "convertedStatus", lead.ConvertedStatus ?? defaultStatus),
            new XElement(Partner + "doNotCreateOpportunity", XmlConvert.ToString(!lead.CreateOpportunity)),
            new XElement(Partner + "leadId", lead.LeadId),
            Optional("opportunityName", lead.OpportunityName),
            new XElement(Partner + "overwriteLeadSource", XmlConvert.ToString(lead.OverwriteLeadSource)),
            Optional("ownerId", lead.OwnerId),
            new XElement(Partner + "sendNotificationEmail", XmlConvert.ToString(lead.SendNotificationEmail)))));
        var results = Results(await CallAsync(body, cancellationToken).ConfigureAwait(false), sent.Count);
        var converted = results.Select((r, i) => new SalesforceLeadConvertResult(
            Text(r, "leadId") ?? sent[i].LeadId, IsSuccess(r), Text(r, "accountId"), Text(r, "contactId"), Text(r, "opportunityId"), Errors(r))).ToList();

        // In the leads' order, with those that couldn't be sent.
        using var next = converted.GetEnumerator();
        return leads.Select(lead => unconvertible.Contains(lead) ? NoStatus(lead) : next.MoveNext() ? next.Current : throw new InvalidOperationException()).ToList();

        static SalesforceLeadConvertResult NoStatus(SalesforceLeadConvert lead)
            => new(lead.LeadId, false, null, null, null,
                [new SalesforceError("INVALID_STATUS", "The org has no converted lead status (Setup > Lead Status): name one with ConvertedStatus.")]);
    }

    public async Task<IReadOnlyList<SalesforceMergeResult>> MergeAsync(IReadOnlyList<SalesforceMerge> merges, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckMerges(merges);

        var body = new XElement(Partner + "merge", merges.Select(merge => new XElement(Partner + "request",
            new XElement(Partner + "masterRecord", new XElement(SObject + "type", merge.ObjectName), new XElement(SObject + "Id", merge.MasterId)),
            merge.DuplicateIds.Select(id => new XElement(Partner + "recordToMergeIds", id)))));
        var results = Results(await CallAsync(body, cancellationToken).ConfigureAwait(false), merges.Count);
        return results.Select((r, i) => new SalesforceMergeResult(
            Text(r, "id") ?? merges[i].MasterId, IsSuccess(r), Texts(r, "mergedRecordIds"), Texts(r, "updatedRelatedIds"), Errors(r))).ToList();
    }

    public async Task<IReadOnlyList<SalesforceUndeleteResult>> UndeleteAsync(IReadOnlyList<string> ids, bool allOrNone = false, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckIds(ids, MaxRecords);
        var body = new XElement(Partner + "undelete", ids.Select(id => new XElement(Partner + "ids", id)));
        var header = allOrNone ? new XElement(Partner + "AllOrNoneHeader", new XElement(Partner + "allOrNone", "true")) : null;
        var results = Results(await CallAsync(body, cancellationToken, header).ConfigureAwait(false), ids.Count);
        return results.Select((r, i) => new SalesforceUndeleteResult(Text(r, "id") ?? ids[i], IsSuccess(r), Errors(r))).ToList();
    }

    public async Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesAsync(
        string objectName, IReadOnlyList<IReadOnlyDictionary<string, object?>> records, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        SalesforceSoapInputs.CheckCount(records, MaxDuplicateChecks, nameof(records));
        var body = new XElement(Partner + "findDuplicates", records.Select(record =>
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            return new XElement(Partner + "sObjects",
                new XElement(SObject + "type", objectName),
                record.Where(f => f.Value != null && f.Key != "Id").Select(f => new XElement(SObject + XmlConvert.EncodeLocalName(f.Key), Format(f.Value!))));
        }));
        return Duplicates(Results(await CallAsync(body, cancellationToken).ConfigureAwait(false), records.Count));
    }

    public async Task<IReadOnlyList<SalesforceDuplicateResult>> FindDuplicatesByIdsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        SalesforceSoapInputs.CheckIds(ids, MaxDuplicateChecks);
        var body = new XElement(Partner + "findDuplicatesByIds", ids.Select(id => new XElement(Partner + "ids", id)));
        return Duplicates(Results(await CallAsync(body, cancellationToken).ConfigureAwait(false), ids.Count));
    }

    /// <summary>
    /// Sends one call with the user's token in its SessionHeader (the SOAP API doesn't read the Authorization header), once
    /// more with a fresh token if Salesforce rejects it; returns the response's Body element.
    /// </summary>
    private async Task<XElement> CallAsync(XElement call, CancellationToken cancellationToken, XElement? header = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetTokenAsync(UserContext, forceRefresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            var envelope = new XDocument(new XElement(Envelope + "Envelope",
                new XAttribute(XNamespace.Xmlns + "soapenv", Envelope.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "urn", Partner.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "sf", SObject.NamespaceName),
                new XElement(Envelope + "Header", new XElement(Partner + "SessionHeader", new XElement(Partner + "sessionId", token.AccessToken)), header),
                new XElement(Envelope + "Body", call)));

            // A POST: never retried by the pipeline (a lost response may have converted or merged already).
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/services/Soap/u/{apiVersion}")
            {
                Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
            };
            request.Headers.Add("SOAPAction", "\"\"");
            try
            {
                using var response = await SalesforceHttp.SendAsync(httpClient, request, UserContext, sync: false, cancellationToken).ConfigureAwait(false);
                var document = XDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                return document.Root?.Element(Envelope + "Body")?.Elements().FirstOrDefault()
                       ?? throw new InvalidOperationException("Salesforce returned a SOAP response without a body.");
            }
            catch (SalesforceApiException e) when (Fault(e) is { } fault)
            {
                if (fault.ErrorCode == "INVALID_SESSION_ID" && attempt == 0)
                {
                    continue;
                }

                throw new SalesforceApiException(e.StatusCode, [fault], e.RawBody);
            }
        }
    }

    /// <summary>A SOAP fault's code and message (<c>exceptionCode</c>, or the fault code without its prefix), or null.</summary>
    private static SalesforceError? Fault(SalesforceApiException exception)
    {
        if (exception.RawBody is not { } body || !body.Contains("Fault", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var fault = XDocument.Parse(body).Descendants(Envelope + "Fault").FirstOrDefault();
            if (fault == null)
            {
                return null;
            }

            // By local name: a fault's elements are unqualified, but whatever the envelope declares, they're found.
            string? Value(string name) => fault.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
            var code = Value("exceptionCode") ?? Value("faultcode")?.Split(':').Last();
            var message = Value("exceptionMessage") ?? Value("faultstring");
            return new SalesforceError(code, message);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static List<XElement> Results(XElement response, int expected)
    {
        var results = response.Elements(Partner + "result").ToList();
        return results.Count == expected
            ? results
            : throw new InvalidOperationException($"Salesforce returned {results.Count} results for {expected} inputs.");
    }

    private static List<SalesforceDuplicateResult> Duplicates(List<XElement> results)
        => results.Select(r => new SalesforceDuplicateResult(
            IsSuccess(r),
            r.Elements(Partner + "duplicateResults").Select(rule => new SalesforceDuplicateRule(
                Text(rule, "duplicateRule") ?? "",
                Text(rule, "duplicateRuleEntityType"),
                Text(rule, "allowSave") == "true",
                Text(rule, "errorMessage"),
                rule.Elements(Partner + "matchResults").SelectMany(match => match.Elements(Partner + "matchRecords").Select(record => new SalesforceDuplicateMatch(
                    record.Element(Partner + "record")?.Elements(SObject + "Id").Select(e => e.Value).FirstOrDefault(v => v.Length > 0) ?? "",
                    Text(match, "entityType"),
                    Text(match, "rule"),
                    double.TryParse(Text(record, "matchConfidence"), NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) ? confidence : null)))
                    .Where(m => m.Id.Length > 0)
                    .ToList()))
                .ToList(),
            Errors(r)))
            .ToList();

    private static bool IsSuccess(XElement result) => Text(result, "success") == "true";

    private static string? Text(XElement element, string name)
        => element.Element(Partner + name) is { } child && child.Attribute(Xsi + "nil")?.Value != "true" && child.Value.Length > 0 ? child.Value : null;

    private static List<string> Texts(XElement element, string name) => element.Elements(Partner + name).Select(e => e.Value).Where(v => v.Length > 0).ToList();

    private static List<SalesforceError> Errors(XElement result)
        => result.Elements(Partner + "errors")
            .Select(e => new SalesforceError(Text(e, "statusCode"), Text(e, "message"), Texts(e, "fields") is { Count: > 0 } fields ? fields : null))
            .ToList();

    private static XElement? Optional(string name, string? value) => value == null ? null : new XElement(Partner + name, value);

    /// <summary>A field's value as the SOAP API takes it.</summary>
    private static string Format(object value) => value switch
    {
        string text => text,
        bool flag => XmlConvert.ToString(flag),
        byte[] bytes => Convert.ToBase64String(bytes),
        DateTime dateTime => XmlConvert.ToString(dateTime.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : dateTime.ToUniversalTime(), XmlDateTimeSerializationMode.Utc),
        DateTimeOffset offset => XmlConvert.ToString(offset.UtcDateTime, XmlDateTimeSerializationMode.Utc),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}

/// <summary>The SOAP API's limits on its inputs, checked before anything is sent (and by the in-memory org, as Salesforce would).</summary>
internal static class SalesforceSoapInputs
{
    public static void CheckLeads(IReadOnlyList<SalesforceLeadConvert> leads)
    {
        CheckCount(leads, SalesforceSoapClient.MaxRecords, nameof(leads));
        foreach (var lead in leads)
        {
            ArgumentNullException.ThrowIfNull(lead, nameof(leads));
            CheckId(lead.LeadId, nameof(leads));
        }
    }

    public static void CheckMerges(IReadOnlyList<SalesforceMerge> merges)
    {
        CheckCount(merges, SalesforceSoapClient.MaxRecords, nameof(merges));
        foreach (var merge in merges)
        {
            ArgumentNullException.ThrowIfNull(merge, nameof(merges));
            ArgumentException.ThrowIfNullOrWhiteSpace(merge.ObjectName, nameof(merges));
            CheckId(merge.MasterId, nameof(merges));
            ArgumentNullException.ThrowIfNull(merge.DuplicateIds, nameof(merges));
            if (merge.DuplicateIds.Count is 0 or > SalesforceSoapClient.MaxMergeDuplicates)
            {
                throw new ArgumentException($"A merge takes 1 to {SalesforceSoapClient.MaxMergeDuplicates} duplicates, but {merge.DuplicateIds.Count} were given.", nameof(merges));
            }

            foreach (var id in merge.DuplicateIds)
            {
                CheckId(id, nameof(merges));
            }
        }
    }

    public static void CheckCount<T>(IReadOnlyList<T> items, int max, string parameter)
    {
        ArgumentNullException.ThrowIfNull(items, parameter);
        if (items.Count is 0 || items.Count > max)
        {
            throw new ArgumentException($"A call takes between 1 and {max} records, but {items.Count} were given.", parameter);
        }
    }

    public static void CheckIds(IReadOnlyList<string> ids, int max)
    {
        CheckCount(ids, max, nameof(ids));
        foreach (var id in ids)
        {
            CheckId(id, nameof(ids));
        }
    }

    public static void CheckId(string? id, string parameter)
    {
        if (id is not { Length: 15 or 18 } || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{id}' isn't a Salesforce record Id (15 or 18 letters and digits).", parameter);
        }
    }
}
