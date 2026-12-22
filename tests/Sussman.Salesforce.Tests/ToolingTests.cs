using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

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

    [Fact]
    public async Task Text_responses_come_back_as_JSON_strings()
    {
        // A debug log's body is text/plain.
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("10:00:00.0 (1)|USER_DEBUG|[1]|DEBUG|marker", Encoding.UTF8, "text/plain") };

        var body = await CreateClient().ReadDebugLogAsync("07L000000000001AAA");

        Assert.Equal("10:00:00.0 (1)|USER_DEBUG|[1]|DEBUG|marker", body);
        Assert.Equal("/services/data/v67.0/tooling/sobjects/ApexLog/07L000000000001AAA/Body", _requests.Single().Url);

        // Without a content type: text that isn't JSON too.
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("12:00|USER_DEBUG|x")) };
        Assert.Equal("12:00|USER_DEBUG|x", await CreateClient().ReadDebugLogAsync("07L000000000001AAA"));
    }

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

    [ReflectionFact]
    public async Task An_app_s_own_types_in_a_record_are_serialized_after_many_requests()
    {
        // See SalesforceClientTests.An_app_s_own_types_are_serialized_after_many_requests.
        _respond = request => request.Method == HttpMethod.Post ? Json("""{"id":"00N1","success":true}""") : new HttpResponseMessage(HttpStatusCode.NoContent);
        var tooling = CreateClient();

        for (var i = 0; i < 40; i++)
        {
            var record = new Dictionary<string, object?> { ["FullName"] = "Account.F__c", ["Metadata"] = new { label = "F" + i } };
            await tooling.CreateAsync("CustomField", record);
            await tooling.UpdateAsync("CustomField", "00N1", record);
            await tooling.SendDataAsync(HttpMethod.Post, "sobjects/PermissionSet", new List<Dictionary<string, object?>> { record });
        }

        const string sent = """{"FullName":"Account.F__c","Metadata":{"label":"F39"}}""";
        Assert.Equal([sent, sent, $"[{sent}]"], _requests.TakeLast(3).Select(r => r.Body));
    }

    [Fact]
    public async Task Records_are_created_updated_and_deleted_under_tooling_sobjects()
    {
        _respond = request => request.Method == HttpMethod.Post ? Json("""{"id":"01p1","success":true}""") : new HttpResponseMessage(HttpStatusCode.NoContent);
        var tooling = CreateClient();

        var id = await tooling.CreateAsync("ApexClass", new Dictionary<string, object?> { ["Name"] = "Echo", ["Body"] = "public class Echo {}" });
        await tooling.UpdateAsync("ApexClass", id, new Dictionary<string, object?> { ["Body"] = "public class Echo { }" });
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
        Assert.Equal((1, 13), (result.Line, result.Column));

        // What the JSON leaves out keeps its default.
        _respond = _ => Json("""{"compiled":true,"success":true}""");
        Assert.Equal(new SalesforceAnonymousApexResult { Compiled = true, IsSuccess = true, Line = -1, Column = -1 }, await CreateClient().ExecuteAnonymousAsync("Integer i = 1;"));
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
    public async Task Anonymous_Apex_is_never_retried_while_other_gets_are()
    {
        var calls = 0;
        await using var services = new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new Sussman.Salesforce.Configuration.SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
                c.Resilience = c.Resilience with { RetryDelay = TimeSpan.FromMilliseconds(1) };
            })
            .AddToolingClient().Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(request => Task.FromResult(
                request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                    ? Json("""{"access_token":"t","instance_url":"https://example.my.salesforce.com"}""")
                    : Interlocked.Increment(ref calls) > 0 ? Json("[]", HttpStatusCode.ServiceUnavailable) : null!))))
            .BuildServiceProvider();
        var tooling = services.GetRequiredService<ISalesforceToolingClient>();

        await Assert.ThrowsAsync<SalesforceApiException>(() => tooling.ExecuteAnonymousAsync("insert new Account(Name = 'x');"));
        Assert.Equal(1, calls);

        calls = 0;
        await Assert.ThrowsAsync<SalesforceApiException>(() => tooling.QueryAsync("SELECT Id FROM ApexClass"));
        Assert.True(calls > 1);
    }

    [Fact]
    public async Task The_user_Id_comes_from_the_tokens_identity_URL()
    {
        var tokens = Substitute.For<Sussman.Salesforce.Authentication.ISalesforceTokenProvider>();
        tokens.GetTokenAsync(default, default, default).ReturnsForAnyArgs(
            new Sussman.Salesforce.Authentication.SalesforceToken { AccessToken = "t", Id = "https://login.salesforce.com/id/00DORG0000000001/005USER000000001" });
        var tooling = new SalesforceToolingClient(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("no request expected")))
            { BaseAddress = new Uri(BaseAddress) }) { Tokens = tokens };

        Assert.Equal("005USER000000001", await tooling.GetUserIdAsync());
    }

    [Fact]
    public async Task Namespaced_fields_are_found_by_namespace_and_name()
    {
        _respond = _ => Json("""{"done":true,"records":[]}""");

        await CreateClient().FindCustomFieldAsync("Account", "acme__Erp_Key__c");
        await CreateClient().FindCustomFieldAsync("Account", "Erp_Key__c");

        var queries = _requests.Select(r => Uri.UnescapeDataString(r.Url)).Where(u => u.Contains("FROM CustomField")).ToList();
        Assert.Contains("DeveloperName = 'Erp_Key'", queries[0]);
        Assert.Contains("NamespacePrefix = 'acme'", queries[0]);
        Assert.Contains("NamespacePrefix = null", queries[1]);
    }

    [Fact]
    public async Task Setup_queries_read_every_page_and_types_ignore_case()
    {
        // The assignment is on the second page: nothing to create.
        _respond = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/services/oauth2/userinfo") => Json("""{"user_id":"005U"}"""),
            ("GET", var path) when path.EndsWith("/query/01g-2000") => Json("""{"done":true,"records":[{"Id":"0Pa1"}]}"""),
            ("GET", _) when Query(request).Contains("PermissionSetAssignment") => Json("""{"done":false,"nextRecordsUrl":"/services/data/v67.0/query/01g-2000","records":[]}"""),
            ("GET", _) => Json("""{"done":true,"records":[{"Id":"0PS1"}]}"""),
            _ => Json("""{"id":"x"}""")
        };

        await CreateClient().AssignPermissionSetAsync("Live_Tests");
        Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);

        _requests.Clear();
        await CreateClient().CreateCustomFieldAsync(new SalesforceCustomField("Account", "Key__c", "Key", "text"));
        Assert.Contains("\"length\":255", _requests.Single().Body);
    }

    [Fact]
    public async Task Metadata_is_deployed_as_a_zip_and_waited_for()
    {
        var polls = 0;
        string? multipart = null;
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"id":"0Af1","deployResult":{"status":"Pending"}}""", HttpStatusCode.Created)
            : Json(polls++ == 0
                ? """{"id":"0Af1","deployResult":{"status":"InProgress"}}"""
                : """{"id":"0Af1","deployResult":{"status":"Failed","details":{"componentFailures":[{"componentType":"CustomObject","fullName":"Order_Shipped__e","problem":"Invalid eventType"}]}}}""");
        var tooling = CreateClient();

        var result = await tooling.DeployMetadataAsync(new Dictionary<string, string>
        {
            ["package.xml"] = "<Package/>",
            ["objects/Order_Shipped__e.object"] = "<CustomObject/>"
        }, new SalesforceDeployOptions { PollInterval = TimeSpan.FromMilliseconds(1), CheckOnly = true });
        multipart = _requests[0].Body;

        Assert.False(result.IsSuccess);
        Assert.Equal(("CustomObject", "Order_Shipped__e", "Invalid eventType"), (result.Failures.Single().ComponentType, result.Failures.Single().FullName, result.Failures.Single().Problem));
        Assert.Equal("/services/data/v67.0/metadata/deployRequest", _requests[0].Url);
        Assert.Contains("\"checkOnly\":true", multipart);
        Assert.Contains("application/zip", multipart);
        Assert.Equal("/services/data/v67.0/metadata/deployRequest/0Af1?includeDetails=true", _requests[1].Url);
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.DeployMetadataAsync(new Dictionary<string, string> { ["x.object"] = "" }));
    }

    [Fact]
    public async Task Failed_Apex_tests_say_why_a_deployment_failed()
    {
        _respond = request => request.Method == HttpMethod.Post
            ? Json("""{"id":"0Af2"}""", HttpStatusCode.Created)
            : Json("""
                {"deployResult":{"status":"Failed","errorMessage":null,"details":{"componentFailures":[],
                  "runTestResult":{"failures":[{"name":"OrderTests","methodName":"ships","message":"System.AssertException: Assertion Failed"}],
                                   "codeCoverageWarnings":[{"name":"OrderService","message":"Test coverage of selected Apex Class is 40%, at least 75% test coverage is required"}]}}}}
                """);

        var result = await CreateClient().DeployMetadataAsync(new Dictionary<string, string> { ["package.xml"] = "<Package/>" },
            new SalesforceDeployOptions { TestLevel = "RunLocalTests", PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal(["ApexTest OrderTests.ships: System.AssertException: Assertion Failed", "CodeCoverage OrderService: Test coverage of selected Apex Class is 40%, at least 75% test coverage is required"],
            result.Failures.Select(f => $"{f.ComponentType} {f.FullName}: {f.Problem}"));
    }

    [Fact]
    public async Task Deployments_reject_bad_polling_and_report_odd_statuses()
    {
        var files = new Dictionary<string, string> { ["package.xml"] = "<Package/>" };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => CreateClient().DeployMetadataAsync(files, new SalesforceDeployOptions { PollInterval = TimeSpan.Zero }));
        Assert.Empty(_requests);

        _respond = request => request.Method == HttpMethod.Post ? Json("""{"id":"0Af3"}""", HttpStatusCode.Created) : Json("""{"id":"0Af3","deployResult":{}}""");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateClient().DeployMetadataAsync(files));
        Assert.Contains("0Af3", exception.Message);
    }

#pragma warning disable SFEXP001 // Managed subscriptions are experimental.
    [Fact]
    public async Task Managed_event_subscriptions_are_found_and_created()
    {
        _respond = request => request.Method == HttpMethod.Get ? Json("""{"done":true,"records":[]}""") : Json("""{"id":"18x1"}""");
        var tooling = CreateClient();

        Assert.Null(await tooling.FindManagedEventSubscriptionAsync("Order_Sync"));
        Assert.Equal("18x1", await tooling.CreateManagedEventSubscriptionAsync("Order_Sync", "/event/Order_Shipped__e", fromEarliest: true));

        Assert.Contains("FROM ManagedEventSubscription WHERE DeveloperName = 'Order_Sync'", Uri.UnescapeDataString(_requests[0].Url));
        Assert.Equal("/services/data/v67.0/tooling/sobjects/ManagedEventSubscription/", _requests[1].Url);
        Assert.Equal("""{"FullName":"Order_Sync","Metadata":{"label":"Order Sync","topicName":"/event/Order_Shipped__e","defaultReplay":"EARLIEST","errorRecoveryReplay":"EARLIEST","state":"RUN"}}""", _requests[1].Body);
    }
#pragma warning restore SFEXP001

    [Fact]
    public async Task Data_requests_stay_under_the_data_API()
    {
        var tooling = CreateClient();
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.SendDataAsync(HttpMethod.Get, @"sobjects\..\..\..\apexrest\x"));
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.SendDataAsync(HttpMethod.Get, "sobjects/%2e%2e/%2e%2e/%2e%2e/apexrest/x"));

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
