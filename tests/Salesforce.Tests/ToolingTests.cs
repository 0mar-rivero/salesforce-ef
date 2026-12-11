using System.Net;
using System.Text;
using Salesforce.Tooling;

namespace Salesforce.Tests;

/// <summary>The Tooling API client and its setup helpers, over a stub handler.</summary>
public class ToolingTests
{
    private const string BaseAddress = "https://example.my.salesforce.com/services/data/v67.0/";

    private readonly List<(HttpMethod Method, string Url, string? Body)> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => Json("{}");

    private SalesforceToolingClient CreateClient()
        => new(new HttpClient(new StubHandler(async request =>
        {
            _requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Content == null ? null : await request.Content.ReadAsStringAsync()));
            return _respond(request);
        })) { BaseAddress = new Uri(BaseAddress) });

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Query(HttpRequestMessage request) => Uri.UnescapeDataString(request.RequestUri!.Query);

    [Fact]
    public async Task Tooling_queries_follow_every_page()
    {
        _respond = request => request.RequestUri!.AbsolutePath.EndsWith("/01g-2000")
            ? Json("""{"done":true,"records":[{"Id":"2"}]}""")
            : Json("""{"done":false,"nextRecordsUrl":"/services/data/v67.0/tooling/query/01g-2000","records":[{"Id":"1"}]}""");

        var records = await CreateClient().QueryAsync("SELECT Id FROM ApexClass");

        Assert.Equal(["1", "2"], records.Select(r => r.GetProperty("Id").GetString()));
        Assert.Equal("/services/data/v67.0/tooling/query?q=SELECT%20Id%20FROM%20ApexClass", _requests[0].Url);
    }

    [Fact]
    public async Task Records_are_created_updated_and_deleted_under_tooling_sobjects()
    {
        _respond = request => request.Method == HttpMethod.Post ? Json("""{"id":"01p1","success":true}""") : new HttpResponseMessage(HttpStatusCode.NoContent);
        var tooling = CreateClient();

        var id = await tooling.CreateAsync("ApexClass", new { Name = "Echo", Body = "public class Echo {}" });
        await tooling.UpdateAsync("ApexClass", id, new { Body = "public class Echo { }" });
        await tooling.DeleteAsync("ApexClass", id);

        Assert.Equal("01p1", id);
        Assert.Equal([(HttpMethod.Post, "/services/data/v67.0/tooling/sobjects/ApexClass/"), (HttpMethod.Patch, "/services/data/v67.0/tooling/sobjects/ApexClass/01p1"),
            (HttpMethod.Delete, "/services/data/v67.0/tooling/sobjects/ApexClass/01p1")], _requests.Select(r => (r.Method, r.Url)));
        Assert.Equal("""{"Name":"Echo","Body":"public class Echo {}"}""", _requests[0].Body);
    }

    [Fact]
    public async Task Anonymous_Apex_reports_compile_problems()
    {
        _respond = _ => Json("""{"line":1,"column":13,"compiled":false,"success":false,"compileProblem":"Illegal assignment from String to Integer"}""");

        var result = await CreateClient().ExecuteAnonymousAsync("Integer i = 'x';");

        Assert.False(result.Compiled);
        Assert.Equal("Illegal assignment from String to Integer", result.CompileProblem);
        Assert.Equal("/services/data/v67.0/tooling/executeAnonymous/?anonymousBody=Integer%20i%20%3D%20%27x%27%3B", _requests.Single().Url);
    }

    [Fact]
    public async Task Change_Data_Capture_is_enabled_once_and_disabled()
    {
        var enabled = false;
        _respond = request => request.Method == HttpMethod.Get
            ? Json(enabled ? """{"done":true,"records":[{"Id":"0v8A"}]}""" : """{"done":true,"records":[]}""")
            : Json("""{"id":"0v8A"}""");
        var tooling = CreateClient();

        await tooling.EnableChangeDataCaptureAsync("Invoice__c");
        enabled = true;
        await tooling.EnableChangeDataCaptureAsync("Invoice__c");
        await tooling.DisableChangeDataCaptureAsync("Invoice__c");

        Assert.Contains("SelectedEntity = 'Invoice__ChangeEvent'", Uri.UnescapeDataString(_requests[0].Url));
        var create = _requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Equal("/services/data/v67.0/tooling/sobjects/PlatformEventChannelMember/", create.Url);
        Assert.Equal("""{"FullName":"ChangeEvents_Invoice__ChangeEvent","Metadata":{"eventChannel":"ChangeEvents","selectedEntity":"Invoice__ChangeEvent"}}""", create.Body);
        Assert.Equal("/services/data/v67.0/tooling/sobjects/PlatformEventChannelMember/0v8A", _requests.Single(r => r.Method == HttpMethod.Delete).Url);
        Assert.Equal("AccountChangeEvent", SalesforceToolingExtensions.ChangeEventName("Account"));
    }

    [Fact]
    public async Task Custom_fields_are_created_with_their_metadata()
    {
        _respond = _ => Json("""{"id":"00N1"}""");

        var id = await CreateClient().CreateCustomFieldAsync(
            new SalesforceCustomField("Account", "Key__c", "Key") { Length = 40, ExternalId = true, Unique = true });

        Assert.Equal("00N1", id);
        Assert.Equal("""{"FullName":"Account.Key__c","Metadata":{"label":"Key","type":"Text","length":40,"externalId":true,"unique":true}}""", _requests.Single().Body);
        await Assert.ThrowsAsync<ArgumentException>(() => CreateClient().CreateCustomFieldAsync(new SalesforceCustomField("Account", "Name", "Name")));
    }

    [Fact]
    public async Task Field_access_is_granted_through_a_permission_set_assigned_to_the_API_user()
    {
        _respond = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/services/oauth2/userinfo") => Json("""{"user_id":"005U"}"""),
            ("GET", _) when Query(request).Contains("FROM PermissionSet ") => Json("""{"records":[]}"""),
            ("GET", _) => Json("""{"records":[]}"""),
            ("POST", var path) when path.EndsWith("/PermissionSet") => Json("""{"id":"0PS1"}"""),
            _ => Json("""{"id":"x"}""")
        };
        var tooling = CreateClient();

        await tooling.GrantFieldAccessAsync("Live_Tests", "Account", "Key__c", edit: false);
        await tooling.AssignPermissionSetAsync("Live_Tests");

        var posts = _requests.Where(r => r.Method == HttpMethod.Post).ToList();
        Assert.Contains(posts, p => p.Url.EndsWith("/sobjects/PermissionSet") && p.Body == """{"Name":"Live_Tests","Label":"Live Tests"}""");
        Assert.Contains(posts, p => p.Url.EndsWith("/sobjects/FieldPermissions")
                                    && p.Body == """{"PermissionsRead":true,"PermissionsEdit":false,"ParentId":"0PS1","SobjectType":"Account","Field":"Account.Key__c"}""");
        Assert.Contains(posts, p => p.Url.EndsWith("/sobjects/PermissionSetAssignment") && p.Body == """{"PermissionSetId":"0PS1","AssigneeId":"005U"}""");
    }

    [Fact]
    public async Task Data_requests_stay_under_the_data_API()
    {
        var tooling = CreateClient();

        await Assert.ThrowsAsync<ArgumentException>(() => tooling.SendDataAsync(HttpMethod.Get, "../../oauth2/token"));
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.SendDataAsync(HttpMethod.Get, "/services/apexrest/x"));
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.SendDataAsync(HttpMethod.Get, "https://evil.example.com/"));
        Assert.Empty(_requests);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await respond(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
