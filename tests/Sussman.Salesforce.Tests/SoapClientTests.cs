using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Soap;

namespace Sussman.Salesforce.Tests;

/// <summary>The SOAP API client: its envelopes, sign-in and results (in the shapes Salesforce returns, verified against an org).</summary>
public class SoapClientTests
{
    private const string Partner = "urn:partner.soap.sforce.com";
    private readonly List<(string Path, string Body)> _requests = [];
    private readonly Queue<Func<string, HttpResponseMessage>> _responses = new();
    private int _tokens;

    private ServiceProvider BuildServices(string apiVersion = "67.0")
        => new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.ApiVersion = apiVersion;
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .AddSoapClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)))
            .BuildServiceProvider();

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
        {
            _tokens++;
            return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"access_token":"token-{{_tokens}}","instance_url":"https://example.my.salesforce.com"}""", Encoding.UTF8, "application/json") };
        }

        var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        _requests.Add((request.RequestUri.AbsolutePath, body));
        return _responses.Dequeue()(body);
    }

    private void Returns(string body, HttpStatusCode status = HttpStatusCode.OK)
        => _responses.Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent($"""<?xml version="1.0" encoding="UTF-8"?><soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns="{Partner}" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:sf="urn:sobject.partner.soap.sforce.com"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>""", Encoding.UTF8, "text/xml")
        });

    private static ISalesforceSoapClient Client(ServiceProvider services) => services.CreateScope().ServiceProvider.GetRequiredService<ISalesforceSoapClient>();

    [Fact]
    public async Task Leads_are_converted_with_the_session_in_the_SOAP_header()
    {
        Returns("<queryResponse><result><records xsi:type=\"sf:sObject\"><sf:type>LeadStatus</sf:type><sf:Id xsi:nil=\"true\"/><sf:ApiName>Closed - Converted</sf:ApiName></records><size>1</size></result></queryResponse>");
        Returns("""
            <convertLeadResponse><result><accountId>001A</accountId><contactId>003A</contactId><leadId>00Q000000000001AAA</leadId><opportunityId xsi:nil="true"/><success>true</success></result>
            <result><accountId xsi:nil="true"/><contactId xsi:nil="true"/><errors><message>This lead was already converted.</message><statusCode>CANNOT_UPDATE_CONVERTED_LEAD</statusCode></errors><leadId>00Q000000000002AAA</leadId><opportunityId xsi:nil="true"/><success>false</success></result></convertLeadResponse>
            """);
        await using var services = BuildServices();

        var results = await Client(services).ConvertLeadsAsync(
        [
            new SalesforceLeadConvert("00Q000000000001AAA") { CreateOpportunity = false },
            new SalesforceLeadConvert("00Q000000000002AAA") { ConvertedStatus = "Qualified", AccountId = "001000000000001AAA" }
        ]);

        Assert.Equal("/services/Soap/u/67.0", _requests[0].Path);
        var convert = XDocument.Parse(_requests[1].Body);
        Assert.Equal("token-1", convert.Descendants(XName.Get("sessionId", Partner)).Single().Value);
        var leads = convert.Descendants(XName.Get("leadConverts", Partner)).ToList();
        Assert.Equal(("Closed - Converted", "true"), (leads[0].Element(XName.Get("convertedStatus", Partner))!.Value, leads[0].Element(XName.Get("doNotCreateOpportunity", Partner))!.Value));
        Assert.Equal(("Qualified", "001000000000001AAA"), (leads[1].Element(XName.Get("convertedStatus", Partner))!.Value, leads[1].Element(XName.Get("accountId", Partner))!.Value));
        Assert.Equal((true, "001A", "003A", null), (results[0].IsSuccess, results[0].AccountId, results[0].ContactId, results[0].OpportunityId));
        Assert.Equal((false, "CANNOT_UPDATE_CONVERTED_LEAD"), (results[1].IsSuccess, results[1].Errors.Single().ErrorCode));
    }

    [Fact]
    public async Task Merges_restores_and_duplicate_checks_read_their_results()
    {
        Returns("<mergeResponse><result><id>001000000000001AAA</id><mergedRecordIds>001000000000002AAA</mergedRecordIds><success>true</success><updatedRelatedIds>003A</updatedRelatedIds></result></mergeResponse>");
        Returns("<undeleteResponse><result><id>001000000000002AAA</id><success>true</success></result><result><errors><message>Entity is not in the recycle bin</message><statusCode>UNDELETE_FAILED</statusCode></errors><id>001000000000003AAA</id><success>false</success></result></undeleteResponse>");
        Returns("""
            <findDuplicatesResponse><result><duplicateResults><allowSave>true</allowSave><duplicateRule>Standard_Account_Duplicate_Rule</duplicateRule><duplicateRuleEntityType>Account</duplicateRuleEntityType><errorMessage xsi:nil="true"/>
              <matchResults><entityType>Account</entityType><matchEngine>FuzzyMatchEngine</matchEngine><matchRecords><additionalInformation/><matchConfidence>87.5</matchConfidence><record xsi:type="sf:sObject"><sf:type>Account</sf:type><sf:Id>001000000000001AAA</sf:Id><sf:Id>001000000000001AAA</sf:Id></record></matchRecords><rule>Standard_Account_Match_Rule_v1_0</rule><size>1</size><success>true</success></matchResults>
            </duplicateResults><success>true</success></result></findDuplicatesResponse>
            """);
        await using var services = BuildServices();
        var client = Client(services);

        var merged = (await client.MergeAsync([new SalesforceMerge("Account", "001000000000001AAA", ["001000000000002AAA"])]))[0];
        var restored = await client.UndeleteAsync(["001000000000002AAA", "001000000000003AAA"], allOrNone: true);
        var duplicates = (await client.FindDuplicatesAsync("Account", [new Dictionary<string, object?> { ["Name"] = "Acme & Co", ["NumberOfEmployees"] = 12, ["Website"] = null }]))[0];

        Assert.True(merged.IsSuccess);
        Assert.Equal(["001000000000002AAA"], merged.MergedIds);
        Assert.Equal(["003A"], merged.UpdatedRelatedIds);
        var merge = XDocument.Parse(_requests[0].Body).Descendants(XName.Get("request", Partner)).Single();
        Assert.Equal("Account", merge.Descendants(XName.Get("type", "urn:sobject.partner.soap.sforce.com")).Single().Value);
        Assert.Equal([true, false], restored.Select(r => r.IsSuccess));
        Assert.Equal("true", XDocument.Parse(_requests[1].Body).Descendants(XName.Get("allOrNone", Partner)).Single().Value);
        var check = XDocument.Parse(_requests[2].Body).Descendants(XName.Get("sObjects", Partner)).Single();
        Assert.Equal(("Acme & Co", "12", 0), (check.Element(XName.Get("Name", "urn:sobject.partner.soap.sforce.com"))!.Value,
            check.Element(XName.Get("NumberOfEmployees", "urn:sobject.partner.soap.sforce.com"))!.Value, check.Elements(XName.Get("Website", "urn:sobject.partner.soap.sforce.com")).Count()));
        var match = Assert.Single(duplicates.Matches);
        Assert.Equal(("001000000000001AAA", "Standard_Account_Match_Rule_v1_0", 87.5), (match.Id, match.MatchingRule, match.Confidence));
        Assert.True(duplicates.Rules.Single().AllowSave);
    }

    [Fact]
    public async Task A_rejected_session_is_refreshed_once_and_faults_throw_their_code()
    {
        const string invalidSession = "<soapenv:Fault><faultcode>sf:INVALID_SESSION_ID</faultcode><faultstring>INVALID_SESSION_ID: Invalid Session ID found in SessionHeader: Illegal Session</faultstring><detail><sf:UnexpectedErrorFault><sf:exceptionCode>INVALID_SESSION_ID</sf:exceptionCode><sf:exceptionMessage>Invalid Session ID found in SessionHeader: Illegal Session</sf:exceptionMessage></sf:UnexpectedErrorFault></detail></soapenv:Fault>";
        Returns(invalidSession, HttpStatusCode.InternalServerError);
        Returns("<undeleteResponse><result><id>001000000000002AAA</id><success>true</success></result></undeleteResponse>");
        Returns("<soapenv:Fault><faultcode>sf:REQUEST_LIMIT_EXCEEDED</faultcode><faultstring>REQUEST_LIMIT_EXCEEDED: Total Requests Limit exceeded.</faultstring></soapenv:Fault>", HttpStatusCode.InternalServerError);
        await using var services = BuildServices();
        var client = Client(services);

        Assert.True((await client.UndeleteAsync(["001000000000002AAA"]))[0].IsSuccess);
        var limit = await Assert.ThrowsAsync<SalesforceApiException>(() => client.UndeleteAsync(["001000000000002AAA"]));

        Assert.Equal(2, _tokens);
        Assert.Contains("token-2", _requests[1].Body);

        // All or none by default, as the REST calls.
        Assert.Equal("true", XDocument.Parse(_requests[1].Body).Descendants(XName.Get("allOrNone", Partner)).Single().Value);
        Assert.Equal("REQUEST_LIMIT_EXCEEDED", limit.ErrorCode);
    }

    [Fact]
    public async Task The_default_converted_status_is_sent_by_its_API_name_not_its_label()
    {
        // Verified against an org: convertLead refuses a status's label when it differs from its API name
        // (INVALID_STATUS: "invalid convertedStatus: <label>"), and takes the API name.
        Returns("<queryResponse><result><records xsi:type=\"sf:sObject\"><sf:type>LeadStatus</sf:type><sf:Id xsi:nil=\"true\"/><sf:ApiName>Qualified_Converted</sf:ApiName></records><size>1</size></result></queryResponse>");
        Returns("<convertLeadResponse><result><accountId>001A</accountId><contactId>003A</contactId><leadId>00Q000000000001AAA</leadId><opportunityId xsi:nil=\"true\"/><success>true</success></result></convertLeadResponse>");
        await using var services = BuildServices();

        await Client(services).ConvertLeadsAsync([new SalesforceLeadConvert("00Q000000000001AAA")]);

        Assert.Contains("SELECT ApiName FROM LeadStatus WHERE IsConverted = true ORDER BY SortOrder LIMIT 1", _requests[0].Body);
        Assert.Equal("Qualified_Converted", XDocument.Parse(_requests[1].Body).Descendants(XName.Get("convertedStatus", Partner)).Single().Value);
    }

    [Fact]
    public async Task Before_API_version_36_the_default_converted_status_is_its_label()
    {
        // LeadStatus has no ApiName before 36.0 (an org answers INVALID_FIELD at 35.0): the label is read instead.
        Returns("<queryResponse><result><records xsi:type=\"sf:sObject\"><sf:type>LeadStatus</sf:type><sf:Id xsi:nil=\"true\"/><sf:MasterLabel>Closed - Converted</sf:MasterLabel></records><size>1</size></result></queryResponse>");
        Returns("<convertLeadResponse><result><accountId>001A</accountId><contactId>003A</contactId><leadId>00Q000000000001AAA</leadId><opportunityId xsi:nil=\"true\"/><success>true</success></result></convertLeadResponse>");
        await using var services = BuildServices("35.0");

        await Client(services).ConvertLeadsAsync([new SalesforceLeadConvert("00Q000000000001AAA")]);

        Assert.Equal("/services/Soap/u/35.0", _requests[0].Path);
        Assert.Contains("SELECT MasterLabel FROM LeadStatus WHERE IsConverted = true", _requests[0].Body);
        Assert.Equal("Closed - Converted", XDocument.Parse(_requests[1].Body).Descendants(XName.Get("convertedStatus", Partner)).Single().Value);
    }

    [Fact]
    public async Task Without_a_converted_status_only_the_leads_needing_one_fail()
    {
        Returns("<queryResponse><result><size>0</size></result></queryResponse>");
        Returns("<convertLeadResponse><result><accountId>001A</accountId><contactId>003A</contactId><leadId>00Q000000000002AAA</leadId><opportunityId xsi:nil=\"true\"/><success>true</success></result></convertLeadResponse>");
        await using var services = BuildServices();

        var results = await Client(services).ConvertLeadsAsync(
            [new SalesforceLeadConvert("00Q000000000001AAA"), new SalesforceLeadConvert("00Q000000000002AAA") { ConvertedStatus = "Qualified" }]);

        Assert.Equal(("INVALID_STATUS", true), (results[0].Errors.Single().ErrorCode, results[1].IsSuccess));
        Assert.Single(XDocument.Parse(_requests[1].Body).Descendants(XName.Get("leadConverts", Partner)));
    }

    [Fact]
    public async Task Binary_values_are_sent_as_base64()
    {
        Returns("<findDuplicatesResponse><result><success>true</success></result></findDuplicatesResponse>");
        await using var services = BuildServices();

        await Client(services).FindDuplicatesAsync("Document", [new Dictionary<string, object?> { ["Body"] = new byte[] { 1, 2, 3 } }]);

        Assert.Contains(">AQID<", _requests[0].Body);
    }

    [Fact]
    public async Task Bad_inputs_fail_before_anything_is_sent()
    {
        await using var services = BuildServices();
        var client = Client(services);

        await Assert.ThrowsAsync<ArgumentException>(() => client.UndeleteAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.UndeleteAsync(["001' or"]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.MergeAsync([new SalesforceMerge("Account", "001000000000001AAA", ["001000000000002AAA", "001000000000003AAA", "001000000000004AAA"])]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.FindDuplicatesByIdsAsync(Enumerable.Repeat("001000000000001AAA", 51).ToList()));
        Assert.Empty(_requests);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
