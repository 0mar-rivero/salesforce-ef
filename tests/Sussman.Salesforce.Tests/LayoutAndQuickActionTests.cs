using System.Net;
using System.Text;
using System.Text.Json;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Page layouts and quick actions over a stub handler, with responses shaped as an org returns them (trimmed).</summary>
public class LayoutAndQuickActionTests
{
    private const string BaseAddress = "https://example.my.salesforce.com/services/data/v67.0/";
    private const string AccountId = "001000000000001AAA";

    private readonly List<(HttpMethod Method, string Url, string? Body)> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => Json("{}");

    private SalesforceClient CreateClient()
        => new(new HttpClient(new StubHandler(async request =>
        {
            _requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Content == null ? null : await request.Content.ReadAsStringAsync()));
            return _respond(request);
        })) { BaseAddress = new Uri(BaseAddress) });

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // A page layout's sections; each component also carries its field's full describe ("details"), left out here.
    private const string Layout = """
        {"buttonLayoutSection":{"detailButtons":[]},"feedView":null,"highlightsPanelLayoutSection":null,"id":"00h000000000002AAA",
         "detailLayoutSections":[
          {"collapsed":false,"columns":2,"heading":"Account Information","layoutSectionId":"01B000000000001AAA","parentLayoutId":"00h000000000002AAA","rows":2,"tabOrder":"TopToBottom","useCollapsibleSection":false,"useHeading":false,
           "layoutRows":[{"layoutItems":[
             {"editableForNew":false,"editableForUpdate":false,"label":"Account Owner","layoutComponents":[{"details":{"name":"OwnerId"},"displayLines":1,"tabOrder":1,"type":"Field","value":"OwnerId"}],"placeholder":false,"required":false,"uiBehavior":"Edit"},
             {"editableForNew":true,"editableForUpdate":true,"label":"Account Name","layoutComponents":[{"displayLines":1,"tabOrder":2,"type":"Field","value":"Name"}],"placeholder":false,"required":true,"uiBehavior":"Required"}]},
            {"layoutItems":[
             {"editableForNew":true,"editableForUpdate":true,"label":"Billing Address","layoutComponents":[{"components":[{"type":"Field","value":"BillingStreet"},{"type":"Field","value":"BillingCity"}],"type":"Field","value":"BillingAddress"}],"placeholder":false,"required":false,"uiBehavior":"Edit"},
             {"editableForNew":false,"editableForUpdate":false,"label":"","layoutComponents":[],"placeholder":true,"required":false,"uiBehavior":null}]}]},
          {"collapsed":false,"columns":2,"heading":"System Information","rows":1,"tabOrder":"TopToBottom","useHeading":false,
           "layoutRows":[{"layoutItems":[
             {"editableForNew":false,"editableForUpdate":false,"label":"Created By","layoutComponents":[{"type":"Field","value":"CreatedById"},{"type":"Separator","value":", "},{"type":"Field","value":"CreatedDate"}],"placeholder":false,"required":false,"uiBehavior":"Readonly"},
             {"editableForNew":false,"editableForUpdate":false,"label":"","layoutComponents":[{"type":"CustomLink","value":"Billing"}],"placeholder":false,"required":false,"uiBehavior":"Edit"}]}]}],
         "editLayoutSections":[
          {"collapsed":false,"columns":1,"heading":"Account Information","rows":1,"tabOrder":"TopToBottom","useHeading":true,
           "layoutRows":[{"layoutItems":[{"editableForNew":true,"editableForUpdate":true,"label":"Account Name","layoutComponents":[{"type":"Field","value":"Name"}],"placeholder":false,"required":true,"uiBehavior":"Required"}]}]}],
         "multirowEditLayoutSections":[],"offlineLinks":[],"quickActionList":{"quickActionListItems":[]},"relatedContent":null,"relatedLists":[],"saveOptions":[]}
        """;

    [Fact]
    public async Task A_layout_is_read_for_a_record_type_as_its_sections_and_fields()
    {
        _respond = _ => Json(Layout);

        var layout = await CreateClient().DescribeLayoutAsync("Account", "012000000000000AAA");

        Assert.Equal("/services/data/v67.0/sobjects/Account/describe/layouts/012000000000000AAA", _requests.Single().Url);
        Assert.Equal("00h000000000002AAA", layout.Id);
        Assert.Equal(["Account Information", "System Information"], layout.DetailSections.Select(s => s.Heading));
        var information = layout.DetailSections[0];
        Assert.Equal(2, information.Columns);
        Assert.Equal(
        [
            new SalesforceLayoutItem("Account Owner", ["OwnerId"], false, true),
            new SalesforceLayoutItem("Account Name", ["Name"], true, false),
            new SalesforceLayoutItem("Billing Address", ["BillingAddress"], false, false)
        ], information.Items, LayoutItemComparer.Instance);
        // Separators and custom links aren't fields.
        Assert.Equal(new SalesforceLayoutItem("Created By", ["CreatedById", "CreatedDate"], false, true), layout.DetailSections[1].Items.Single(), LayoutItemComparer.Instance);
        Assert.Equal(["Name"], layout.EditSections.Single().Items.Single().FieldNames);
    }

    [Fact]
    public async Task Without_a_record_type_the_default_record_types_layout_is_read()
    {
        _respond = _ => Json($$$"""
            {"layouts":[{"id":"00h000000000001AAA","detailLayoutSections":[],"editLayoutSections":[]},{{{Layout}}}],
             "recordTypeMappings":[
              {"active":true,"available":true,"defaultRecordTypeMapping":false,"developerName":"Master","layoutId":"00h000000000001AAA","master":true,"name":"Master","picklistsForRecordType":[],"recordTypeId":"012000000000000AAA","urls":{"layout":"/services/data/v67.0/sobjects/Account/describe/layouts/012000000000000AAA"}},
              {"active":true,"available":true,"defaultRecordTypeMapping":true,"developerName":"Partner","layoutId":"00h000000000002AAA","master":false,"name":"Partner","picklistsForRecordType":[],"recordTypeId":"012000000000001AAA","urls":{}}],
             "recordTypeSelectorRequired":[false]}
            """);

        var layout = await CreateClient().DescribeLayoutAsync("Account");

        Assert.Equal("/services/data/v67.0/sobjects/Account/describe/layouts/", _requests.Single().Url);
        Assert.Equal("00h000000000002AAA", layout.Id);
    }

    [Fact]
    public async Task An_objects_quick_actions_are_listed()
    {
        _respond = _ => Json("""
            [{"actionEnumOrId":"09D000000000001AAA","label":"Log a Call","name":"LogACall","type":"LogACall",
              "urls":{"defaultValues":"/services/data/v67.0/quickActions/LogACall/defaultValues","quickAction":"/services/data/v67.0/quickActions/LogACall","describe":"/services/data/v67.0/quickActions/LogACall/describe","defaultValuesTemplate":"/services/data/v67.0/quickActions/LogACall/defaultValues/{ID}"}},
             {"actionEnumOrId":"FeedItem.TextPost","label":"Post","name":"FeedItem.TextPost","type":"Post","urls":{}},
             {"actionEnumOrId":"Account.runtime_appointmentbooking__Flow","label":"Schedule Appointment","name":"Account.runtime_appointmentbooking__Flow","type":"Flow",
              "urls":{"quickAction":"/services/data/v67.0/sobjects/Account/quickActions/runtime_appointmentbooking__Flow","describe":"/services/data/v67.0/sobjects/Account/quickActions/runtime_appointmentbooking__Flow/describe"}}]
            """);

        var actions = await CreateClient().GetQuickActionsAsync("Account");

        Assert.Equal("/services/data/v67.0/sobjects/Account/quickActions", _requests.Single().Url);
        // The Chatter publisher's actions, listed without resources, have none (verified against an org): left out.
        Assert.Equal(
        [
            new SalesforceQuickAction("LogACall", "Log a Call", "LogACall"),
            new SalesforceQuickAction("Account.runtime_appointmentbooking__Flow", "Schedule Appointment", "Flow")
        ], actions);
    }

    [Fact]
    public async Task A_quick_action_is_described_with_its_forms_fields()
    {
        _respond = _ => Json("""
            {"accessLevelRequired":null,"actionEnumOrId":"09D000000000002AAA","contextSobjectType":null,
             "defaultValues":[{"defaultValue":"Not Started","field":"Status"}],"label":"New Task","name":"NewTask","parameters":null,
             "targetParentField":null,"targetRecordTypeId":null,"targetSobjectType":"Task","type":"Create",
             "layout":{"collapsed":false,"columns":2,"heading":null,"layoutSectionId":null,"parentLayoutId":"0EH000000000001AAA","rows":2,"tabOrder":"LeftToRight","useCollapsibleSection":false,"useHeading":false,
              "layoutRows":[
               {"layoutItems":[{"editableForNew":true,"editableForUpdate":false,"label":"Subject","layoutComponents":[{"displayLines":1,"tabOrder":1,"type":"Field","value":"Subject"}],"placeholder":false,"required":false,"uiBehavior":null},
                               {"editableForNew":false,"editableForUpdate":false,"label":"","layoutComponents":[],"placeholder":false,"required":false,"uiBehavior":null}]},
               {"layoutItems":[{"editableForNew":true,"editableForUpdate":false,"label":"Status","layoutComponents":[{"type":"Field","value":"Status"}],"placeholder":false,"required":true,"uiBehavior":null}]}]}}
            """);

        var action = await CreateClient().DescribeQuickActionAsync("NewTask");

        // A global action isn't found under an object's path (verified against an org).
        Assert.Equal("/services/data/v67.0/quickActions/NewTask/describe", _requests.Single().Url);
        Assert.Equal(("NewTask", "New Task", "Create", "Task", null, null), (action.Name, action.Label, action.Type, action.TargetObjectName, action.ContextObjectName, action.TargetParentField));
        Assert.Equal(
        [
            new SalesforceLayoutItem("Subject", ["Subject"], false, false),
            new SalesforceLayoutItem("Status", ["Status"], true, false)
        ], action.Fields, LayoutItemComparer.Instance);
    }

    [Fact]
    public async Task An_objects_quick_action_is_addressed_under_its_object_and_its_defaults_read_for_a_record()
    {
        _respond = _ => Json("""
            {"attributes":{"type":"Contact","url":"/services/data/v67.0/sobjects/Contact/003000000000001AAA"},"LastName":"Doe","Title":null,"AccountId":"001000000000001AAA","Id":"003000000000001AAA"}
            """);

        var defaults = await CreateClient().GetQuickActionDefaultsAsync("Contact._LightningRelatedContact", "003000000000001AAA");

        Assert.Equal("/services/data/v67.0/sobjects/Contact/quickActions/_LightningRelatedContact/defaultValues/003000000000001AAA", _requests.Single().Url);
        Assert.Equal(["LastName", "Title", "AccountId", "Id"], defaults.Keys);
        Assert.Equal("Doe", defaults["LastName"].GetString());
        Assert.Equal(JsonValueKind.Null, defaults["Title"].ValueKind);
    }

    [Fact]
    public async Task A_quick_action_runs_on_a_context_record()
    {
        _respond = _ => Json("""
            {"id":"00T000000000001AAA","feedItemIds":["0D5000000000001AAA"],"success":true,"successMessage":"Call logged.","created":true,"contextId":"001000000000001AAA","errors":[]}
            """, HttpStatusCode.Created);

        var result = await CreateClient().InvokeQuickActionAsync(
            "LogACall", AccountId, new Dictionary<string, object?> { ["Subject"] = "Call", ["Description"] = null });

        var request = _requests.Single();
        Assert.Equal((HttpMethod.Post, "/services/data/v67.0/quickActions/LogACall"), (request.Method, request.Url));
        Assert.Equal($$$"""{"contextId":"{{{AccountId}}}","record":{"Subject":"Call","Description":null}}""", request.Body);
        Assert.Equal(("00T000000000001AAA", true, true, "Call logged."), (result.Id, result.IsSuccess, result.Created, result.SuccessMessage));
        Assert.Equal(["0D5000000000001AAA"], result.FeedItemIds);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task A_global_quick_action_runs_without_a_context_record_and_a_refused_one_throws()
    {
        _respond = _ => Json("""{"id":"00T000000000002AAA","success":true,"successMessage":"Task created.","created":true,"errors":[]}""", HttpStatusCode.Created);
        var client = CreateClient();

        var result = await client.InvokeQuickActionAsync("NewTask", null, new Dictionary<string, object?> { ["Subject"] = "Follow up" });

        Assert.Equal("""{"record":{"Subject":"Follow up"}}""", _requests.Single().Body);
        Assert.Equal("00T000000000002AAA", result.Id);
        Assert.Empty(result.FeedItemIds);

        _respond = _ => Json("""[{"message":"invalid cross reference id","errorCode":"INVALID_CROSS_REFERENCE_KEY","fields":[]}]""", HttpStatusCode.BadRequest);
        var error = await Assert.ThrowsAsync<SalesforceApiException>(() => client.InvokeQuickActionAsync(
            "NewTask", AccountId, new Dictionary<string, object?> { ["OwnerId"] = "005000000000000AAA" }));
        Assert.Equal("INVALID_CROSS_REFERENCE_KEY", error.ErrorCode);
    }

    [Fact]
    public async Task Bad_names_and_ids_fail_before_any_request()
    {
        var client = CreateClient();

        Assert.Contains("isn't a quick action's name", (await Assert.ThrowsAsync<ArgumentException>(() => client.DescribeQuickActionAsync("Account.New/Task"))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => client.DescribeQuickActionAsync("a.b.c"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetQuickActionDefaultsAsync(".NewTask", null));
        Assert.Contains("isn't a Salesforce Id", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetQuickActionDefaultsAsync("LogACall", "001' OR 1"))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeQuickActionAsync("LogACall", "short", new Dictionary<string, object?>()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => client.InvokeQuickActionAsync("LogACall", AccountId, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DescribeLayoutAsync("Account", "012"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetQuickActionsAsync(" "));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Chatter_publisher_actions_fail_clearly_as_the_REST_API_has_no_resource_for_them()
    {
        var client = CreateClient();

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => client.DescribeQuickActionAsync("FeedItem.TextPost"));
        Assert.Contains("standard/chatterPost", error.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetQuickActionDefaultsAsync("FeedItem.PollPost", AccountId));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.InvokeQuickActionAsync("FeedItem.LinkPost", AccountId, new Dictionary<string, object?>()));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task An_objects_action_runs_only_on_a_record_but_its_defaults_are_read_without_one()
    {
        _respond = _ => Json("""{"attributes":{"type":"Contact"},"LastName":null,"Id":null}""");
        var client = CreateClient();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeQuickActionAsync(
            "Contact._LightningRelatedContact", null, new Dictionary<string, object?> { ["Title"] = "CEO" }));
        Assert.Equal("contextId", error.ParamName);
        Assert.Empty(_requests);

        // As an org answers without a record (verified).
        var defaults = await client.GetQuickActionDefaultsAsync("Contact._LightningRelatedContact");
        Assert.Equal("/services/data/v67.0/sobjects/Contact/quickActions/_LightningRelatedContact/defaultValues", _requests.Single().Url);
        Assert.Equal(["LastName", "Id"], defaults.Keys);
    }

    // Records holding lists compare them by reference.
    private sealed class LayoutItemComparer : IEqualityComparer<SalesforceLayoutItem>
    {
        public static readonly LayoutItemComparer Instance = new();

        public bool Equals(SalesforceLayoutItem? x, SalesforceLayoutItem? y)
            => x is not null && y is not null
               && (x.Label, x.Required, x.ReadOnly) == (y.Label, y.Required, y.ReadOnly) && x.FieldNames.SequenceEqual(y.FieldNames);

        public int GetHashCode(SalesforceLayoutItem obj) => HashCode.Combine(obj.Label, obj.Required, obj.ReadOnly);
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
