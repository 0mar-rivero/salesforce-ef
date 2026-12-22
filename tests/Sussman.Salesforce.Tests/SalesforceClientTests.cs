using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

public class SalesforceClientTests
{
    private const string BaseAddress = "https://example.my.salesforce.com/services/data/v67.0/";

    private static (SalesforceClient Client, StubHandler Handler) CreateClient(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
    {
        var handler = new StubHandler(responses);
        return (new SalesforceClient(new HttpClient(handler) { BaseAddress = new Uri(BaseAddress) }), handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task ExecuteSoql_escapes_the_query_and_parses_records()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK,
            """{"totalSize":1,"done":true,"records":[{"Id":"001","Name":"A&B"}]}"""));

        var result = await client.ExecuteSoqlAsync("SELECT Id FROM Account WHERE Name = 'A&B'");

        Assert.Equal(
            BaseAddress + "query?q=SELECT%20Id%20FROM%20Account%20WHERE%20Name%20%3D%20%27A%26B%27",
            handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal("A&B", result.Records.Single().GetProperty("Name").GetString());
    }

    [Fact]
    public async Task GetNextRecords_uses_the_server_relative_url()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """{"totalSize":2,"done":true,"records":[]}"""));

        await client.GetNextRecordsAsync("/services/data/v67.0/query/01gXX-2000");

        Assert.Equal("https://example.my.salesforce.com/services/data/v67.0/query/01gXX-2000",
            handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Errors_are_mapped_to_SalesforceApiException()
    {
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.BadRequest,
            """[{"message":"No such column 'Foo' on entity 'Account'","errorCode":"INVALID_FIELD"}]"""));

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Foo FROM Account"));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal("INVALID_FIELD", exception.ErrorCode);
        Assert.Contains("No such column 'Foo'", exception.Message);
    }

    [Fact]
    public async Task Non_json_errors_keep_the_raw_body()
    {
        var (client, _) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>Bad gateway</html>")
        });

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Empty(exception.Errors);
        Assert.Contains("Bad gateway", exception.Message);
    }

    [Fact]
    public async Task Create_posts_fields_and_returns_the_id()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.Created, """{"id":"001NEW","success":true,"errors":[]}"""));

        var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["NumberOfEmployees"] = 5 });

        var request = handler.Requests.Single();
        Assert.Equal("001NEW", id);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(BaseAddress + "sobjects/Account/", request.RequestUri!.AbsoluteUri);
        Assert.Equal("""{"Name":"Acme","NumberOfEmployees":5}""", handler.Bodies.Single());
    }

    [Fact]
    public async Task Update_patches_the_record()
    {
        var (client, handler) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.UpdateAsync("Account", "001", new Dictionary<string, object?> { ["Name"] = null });

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal(BaseAddress + "sobjects/Account/001", request.RequestUri!.AbsoluteUri);
        Assert.Equal("""{"Name":null}""", handler.Bodies.Single());
    }

    [Fact]
    public async Task Delete_deletes_the_record()
    {
        var (client, handler) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.DeleteAsync("Account", "001");

        Assert.Equal(HttpMethod.Delete, handler.Requests.Single().Method);
        Assert.Equal(BaseAddress + "sobjects/Account/001", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, """{"id":"01tNEW","success":true,"created":true,"errors":[]}""", true)]
    [InlineData(HttpStatusCode.OK, """{"id":"01tOLD","success":true,"created":false,"errors":[]}""", false)]
    public async Task Upsert_patches_by_external_Id(HttpStatusCode status, string json, bool created)
    {
        var (client, handler) = CreateClient(_ => Json(status, json));

        var result = await client.UpsertAsync("Product2", "Sku__c", "ABC 1", new Dictionary<string, object?> { ["Name"] = "Widget" });

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal(BaseAddress + "sobjects/Product2/Sku__c/ABC%201", request.RequestUri!.AbsoluteUri);
        Assert.Equal("""{"Name":"Widget"}""", handler.Bodies.Single());
        Assert.Equal(created, result.Created);
        Assert.StartsWith("01t", result.Id);
    }

    [Fact]
    public async Task UpdateRecords_patches_a_collection()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            [{"id":"001A","success":true,"errors":[]},
             {"id":"001B","success":false,"errors":[{"statusCode":"FIELD_INTEGRITY_EXCEPTION","message":"bad","fields":["Name"]}]}]
            """));

        var results = await client.UpdateRecordsAsync(
        [
            new SalesforceRecord("Account", "001A", new Dictionary<string, object?> { ["Name"] = "A" }),
            new SalesforceRecord("Account", "001B", new Dictionary<string, object?> { ["Name"] = null })
        ]);

        Assert.Equal(HttpMethod.Patch, handler.Requests.Single().Method);
        Assert.Equal(BaseAddress + "composite/sobjects", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal(
            """{"allOrNone":true,"records":[{"attributes":{"type":"Account"},"id":"001A","Name":"A"},{"attributes":{"type":"Account"},"id":"001B","Name":null}]}""",
            handler.Bodies.Single());

        Assert.True(results[0].IsSuccess);
        // sObject Collections report "statusCode"; it's exposed as the error code like elsewhere.
        Assert.Equal("FIELD_INTEGRITY_EXCEPTION", results[1].Errors.Single().ErrorCode);
        Assert.Equal(["Name"], results[1].Errors.Single().Fields);
    }

    [Fact]
    public async Task CreateRecords_creates_a_collection()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK,
            """[{"id":"001A","success":true,"errors":[]},{"success":false,"errors":[{"statusCode":"REQUIRED_FIELD_MISSING","message":"Name","fields":["Name"]}]}]"""));

        var results = await client.CreateRecordsAsync(
        [
            new SalesforceNewRecord("Account", new Dictionary<string, object?> { ["Name"] = "A" }),
            new SalesforceNewRecord("Contact", new Dictionary<string, object?> { ["LastName"] = "B" })
        ]);

        Assert.Equal(HttpMethod.Post, handler.Requests.Single().Method);
        Assert.Equal(BaseAddress + "composite/sobjects", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal(
            """{"allOrNone":true,"records":[{"attributes":{"type":"Account"},"Name":"A"},{"attributes":{"type":"Contact"},"LastName":"B"}]}""",
            handler.Bodies.Single());
        Assert.Equal("001A", results[0].Id);
        Assert.Equal("REQUIRED_FIELD_MISSING", results[1].Errors.Single().ErrorCode);
    }

    [Fact]
    public async Task RetrieveRecords_reads_fields_of_several_records()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK,
            """[{"attributes":{"type":"Account"},"Id":"001A","LastModifiedDate":"2024-01-01T00:00:00.000+0000"},null]"""));

        var records = await client.RetrieveRecordsAsync("Account", ["001A", "001B"], ["Id", "LastModifiedDate"]);

        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.Equal(BaseAddress + "composite/sobjects/Account?ids=001A,001B&fields=Id,LastModifiedDate",
            handler.Requests.Single().RequestUri!.OriginalString.Replace("%2C", ","));
        Assert.Equal("001A", records[0].GetProperty("Id").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, records[1].ValueKind);
    }

    [Fact]
    public async Task DeleteRecords_deletes_a_collection()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK,
            """[{"id":"001A","success":true,"errors":[]},{"id":"001B","success":false,"errors":[{"statusCode":"ALL_OR_NONE_OPERATION_ROLLED_BACK","message":"rolled back"}]}]"""));

        var results = await client.DeleteRecordsAsync(["001A", "001B"], allOrNone: false);

        Assert.Equal(HttpMethod.Delete, handler.Requests.Single().Method);
        Assert.Equal(BaseAddress + "composite/sobjects?ids=001A,001B&allOrNone=false", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.True(results[1].WasRolledBack);
    }

    [Fact]
    public async Task Collections_reject_more_than_200_records()
    {
        var (client, _) = CreateClient(_ => throw new InvalidOperationException("Should not be sent"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.DeleteRecordsAsync(Enumerable.Range(0, 201).Select(i => i.ToString()).ToList()));
    }

    [Fact]
    public async Task Describe_parses_fields_and_child_relationships()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            {"name":"Account","label":"Account","fields":[
              {"name":"Name","type":"string","nillable":false,"createable":true,"updateable":true,"externalId":false,"idLookup":true,"relationshipName":null,"referenceTo":[]},
              {"name":"OwnerId","type":"reference","nillable":false,"createable":true,"updateable":true,"externalId":false,"idLookup":false,"relationshipName":"Owner","referenceTo":["User"]}],
             "childRelationships":[{"relationshipName":"Contacts","childSObject":"Contact","field":"AccountId","cascadeDelete":false}]}
            """));

        var description = await client.DescribeAsync("Account");

        Assert.Equal(BaseAddress + "sobjects/Account/describe", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.True(description.FindField("name")!.IdLookup);
        Assert.Equal("Owner", description.FindField("OwnerId")!.RelationshipName);
        Assert.Equal(["User"], description.FindField("OwnerId")!.ReferenceTo);
        Assert.Equal("Contacts", description.ChildRelationships!.Single().RelationshipName);
    }

    [Fact]
    public async Task Describing_an_object_the_org_lacks_names_it()
    {
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.NotFound, """[{"errorCode":"NOT_FOUND","message":"The requested resource does not exist"}]"""));

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.DescribeAsync("Invoice__c"));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Equal("NOT_FOUND", exception.ErrorCode);
        Assert.Contains("The org has no object 'Invoice__c', or the API user can't see it", exception.Message);
    }

    [Fact]
    public async Task Graph_request_wraps_subrequests_in_one_graph()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            {"graphs":[{"graphId":"graph0","isSuccessful":false,"graphResponse":{"compositeResponse":[
              {"body":[{"errorCode":"PROCESSING_HALTED","message":"rolled back"}],"httpStatusCode":400,"referenceId":"op0"},
              {"body":[{"errorCode":"REQUIRED_FIELD_MISSING","message":"Name"}],"httpStatusCode":400,"referenceId":"op1"}]}}]}
            """));

        var result = await client.ExecuteGraphAsync(
        [
            new SalesforceCompositeSubrequest("POST", "sobjects/Account", "op0", new Dictionary<string, object?> { ["Name"] = "A" }),
            new SalesforceCompositeSubrequest("POST", "sobjects/Contact", "op1", new Dictionary<string, object?> { ["AccountId"] = "@{op0.id}" })
        ]);

        Assert.Equal(BaseAddress + "composite/graph", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal(
            """{"graphs":[{"graphId":"graph0","compositeRequest":[{"method":"POST","url":"/services/data/v67.0/sobjects/Account","referenceId":"op0","body":{"Name":"A"}},{"method":"POST","url":"/services/data/v67.0/sobjects/Contact","referenceId":"op1","body":{"AccountId":"@{op0.id}"}}]}]}""",
            handler.Bodies.Single());
        Assert.False(result.IsSuccess);
        Assert.True(result.Responses[0].WasRolledBack);
        Assert.Equal("REQUIRED_FIELD_MISSING", result.Responses[1].Errors.Single().ErrorCode);
    }

    [Fact]
    public async Task Path_segments_are_escaped()
    {
        var (client, handler) = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.DeleteAsync("Account", "../limits");

        Assert.Equal(BaseAddress + "sobjects/Account/..%2Flimits", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Expired_token_is_refreshed_and_the_request_retried()
    {
        var tokensIssued = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
            {
                tokensIssued++;
                return Json(HttpStatusCode.OK,
                    $$"""{"access_token":"token-{{tokensIssued}}","instance_url":"https://example.my.salesforce.com","id":"id","token_type":"Bearer","issued_at":"0","signature":"sig"}""");
            }

            return request.Headers.Authorization?.Parameter == "token-1"
                ? Json(HttpStatusCode.Unauthorized, """[{"message":"Session expired or invalid","errorCode":"INVALID_SESSION_ID"}]""")
                : Json(HttpStatusCode.Created, """{"id":"001NEW","success":true,"errors":[]}""");
        });

        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        var client = services.GetRequiredService<ISalesforceClient>();

        // A POST is used so the retry has to resend the request body.
        var id = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = "Acme" });

        Assert.Equal("001NEW", id);
        Assert.Equal(2, tokensIssued);
        Assert.Equal(["""{"Name":"Acme"}""", """{"Name":"Acme"}"""],
            handler.Requests.Zip(handler.Bodies).Where(r => r.First.RequestUri!.AbsolutePath.EndsWith("/sobjects/Account/")).Select(r => r.Second));
    }

    [Fact]
    public async Task Token_errors_are_reported()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest,
            """{"error":"invalid_client","error_description":"invalid client credentials"}"""));

        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "wrong" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
        Assert.Equal("invalid_client", exception.ErrorCode);
        Assert.Contains("invalid client credentials", exception.Message);
        Assert.Contains("Check the connected app's consumer key and secret", exception.Message);
    }

    [Fact]
    public async Task An_unreachable_domain_names_DomainUrl()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."));

        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://typo.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account"));

        Assert.Contains("Couldn't reach Salesforce at https://typo.my.salesforce.com/ to sign in (No such host is known.)", exception.Message);
        Assert.Contains("Check DomainUrl", exception.Message);
        Assert.Equal(HttpRequestError.NameResolutionError, exception.HttpRequestError);
    }

    [Theory]
    [InlineData("REQUEST_LIMIT_EXCEEDED", "API request allocation for the last 24 hours is used up")]
    [InlineData("REQUEST_LIMIT_EXCEEDED", "Too many long-running requests", "ConcurrentPerOrgLongTxn Limit exceeded.")]
    [InlineData("API_DISABLED_FOR_ORG", "API Enabled permission")]
    [InlineData("INVALID_FIELD", "field-level security")]
    [InlineData("SOMETHING_ELSE", null)]
    public void Common_errors_say_what_to_check(string code, string? hint, string message = "Salesforce's message.")
    {
        var exception = new SalesforceApiException(HttpStatusCode.Forbidden, [new SalesforceError(code, message)], null);

        Assert.StartsWith($"Salesforce API request failed with status 403 (Forbidden). {code}: {message}", exception.Message);
        if (hint == null)
        {
            Assert.EndsWith(message, exception.Message);
        }
        else
        {
            Assert.Contains(hint, exception.Message);
        }
    }

    [Fact]
    public void An_error_ends_its_sentence_before_what_to_check()
    {
        var exception = new SalesforceApiException(HttpStatusCode.BadRequest, [new SalesforceError("INVALID_FIELD", "No such column 'X'", ["X"])], null);

        Assert.Contains("INVALID_FIELD: No such column 'X' (fields: X). Check that the field exists", exception.Message);
    }

    private static ServiceProvider BuildServices(HttpMessageHandler handler, ILoggerProvider? loggerProvider = null)
    {
        var services = new ServiceCollection();
        if (loggerProvider != null)
        {
            services.AddLogging(b => b.AddProvider(loggerProvider));
        }

        return services
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.RetryDelay = TimeSpan.FromMilliseconds(1);
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();
    }

    private static HttpResponseMessage? TokenResponse(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath == "/services/oauth2/token"
            ? Json(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://example.my.salesforce.com","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""")
            : null;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Composite_requests_of_queries_are_retried_and_others_are_not(bool async)
    {
        var bodies = new List<string>();
        string? Fail(HttpRequestMessage request)
        {
            using var body = new MemoryStream();
            request.Content!.CopyTo(body, null, default);
            bodies.Add(Encoding.UTF8.GetString(body.ToArray()));
            return bodies.Count switch { 1 => "status", 2 => "network", _ => null };
        }

        var handler = new SyncStubHandler(request => TokenResponse(request) ?? Fail(request) switch
        {
            "status" => Json(HttpStatusCode.ServiceUnavailable, """[{"errorCode":"SERVER_UNAVAILABLE","message":"try later"}]"""),
            "network" => throw new HttpRequestException("Connection reset"),
            _ => Json(HttpStatusCode.OK, """{"compositeResponse":[{"body":{"totalSize":0,"done":true,"records":[]},"httpHeaders":{},"httpStatusCode":200,"referenceId":"q0"}]}""")
        });
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();
        Task<IReadOnlyList<SalesforceCompositeSubresponse>> Send(params SalesforceCompositeSubrequest[] subrequests)
            => async
                ? client.ExecuteCompositeAsync(subrequests, allOrNone: false)
                : Task.FromResult(((ISalesforceSyncClient)client).ExecuteComposite(subrequests, allOrNone: false));

        var query = new SalesforceCompositeSubrequest("GET", "query?q=SELECT+Id+FROM+Account", "q0");
        Assert.True(Assert.Single(await Send(query, query with { Url = "queryAll?q=SELECT+Id+FROM+Account", ReferenceId = "q1" })).IsSuccess);
        Assert.Equal(3, bodies.Count);
        Assert.Single(bodies.Distinct()); // sent whole each time

        // With a write, never sent twice.
        bodies.Clear();
        await Assert.ThrowsAsync<SalesforceApiException>(() => Send(query, new SalesforceCompositeSubrequest("DELETE", "sobjects/Account/001", "r1")));
        Assert.Single(bodies);
    }

    [Fact]
    public async Task A_Composite_request_of_queries_has_the_time_of_each()
    {
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.MaxRetryAttempts = 0;
                c.Resilience.AttemptTimeout = c.Resilience.TotalTimeout = TimeSpan.FromSeconds(1);
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new DelayedHandler(TimeSpan.FromSeconds(1.5))))
            .BuildServiceProvider();
        var client = services.GetRequiredService<ISalesforceClient>();
        var queries = Enumerable.Range(0, 5).Select(i => new SalesforceCompositeSubrequest("GET", "query?q=SELECT+Id+FROM+Account", "q" + i)).ToList();

        // 5 queries: 5 seconds; one, and a request that isn't only queries: 1 second.
        Assert.Empty(await client.ExecuteCompositeAsync(queries, allOrNone: false));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ExecuteCompositeAsync([queries[0]], allOrNone: false));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ExecuteCompositeAsync([.. queries.Take(4), new("DELETE", "sobjects/Account/001", "r")], allOrNone: false));
    }

    private sealed class DelayedHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            await Task.Delay(delay, cancellationToken);
            return Json(HttpStatusCode.OK, """{"compositeResponse":[]}""");
        }
    }

    private sealed class SyncStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    [Fact]
    public async Task Composite_request_has_versioned_urls_headers_and_allOrNone()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            {"compositeResponse":[
              {"body":{"id":"001NEW","success":true,"errors":[]},"httpHeaders":{},"httpStatusCode":201,"referenceId":"r0"},
              {"body":null,"httpHeaders":{},"httpStatusCode":204,"referenceId":"r1"}]}
            """));

        var results = await client.ExecuteCompositeAsync(
        [
            new SalesforceCompositeSubrequest("POST", "sobjects/Account", "r0", new Dictionary<string, object?> { ["Name"] = "Acme" }),
            new SalesforceCompositeSubrequest("delete", "sobjects/Account/001", "r1",
                Headers: new Dictionary<string, string> { ["If-Unmodified-Since"] = "Mon, 15 Jan 2024 10:30:00 GMT" })
        ]);

        Assert.Equal(BaseAddress + "composite", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, handler.Requests.Single().Method);
        Assert.Equal(
            """{"allOrNone":true,"compositeRequest":[{"method":"POST","url":"/services/data/v67.0/sobjects/Account","referenceId":"r0","body":{"Name":"Acme"}},{"method":"DELETE","url":"/services/data/v67.0/sobjects/Account/001","referenceId":"r1","httpHeaders":{"If-Unmodified-Since":"Mon, 15 Jan 2024 10:30:00 GMT"}}]}""",
            handler.Bodies.Single());

        Assert.Equal(2, results.Count);
        Assert.True(results[0].IsSuccess);
        Assert.Equal("001NEW", results[0].Body.GetProperty("id").GetString());
        Assert.Equal(204, results[1].HttpStatusCode);
    }

    [Fact]
    public async Task Composite_failures_expose_errors_and_rollbacks()
    {
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.OK, """
            {"compositeResponse":[
              {"body":[{"errorCode":"PROCESSING_HALTED","message":"The transaction was rolled back since another operation in the same transaction failed."}],"httpStatusCode":400,"referenceId":"r0"},
              {"body":[{"errorCode":"REQUIRED_FIELD_MISSING","message":"Required fields are missing: [Name]","fields":["Name"]}],"httpStatusCode":400,"referenceId":"r1"}]}
            """));

        var results = await client.ExecuteCompositeAsync(
        [
            new SalesforceCompositeSubrequest("POST", "sobjects/Account", "r0", new Dictionary<string, object?> { ["Name"] = "A" }),
            new SalesforceCompositeSubrequest("POST", "sobjects/Account", "r1", new Dictionary<string, object?>())
        ]);

        Assert.True(results[0].WasRolledBack);
        Assert.False(results[1].WasRolledBack);
        Assert.Equal("REQUIRED_FIELD_MISSING", results[1].Errors.Single().ErrorCode);
        Assert.Equal(["Name"], results[1].Errors.Single().Fields);
    }

    [Fact]
    public async Task Composite_rejects_more_than_25_subrequests()
    {
        var (client, _) = CreateClient(_ => throw new InvalidOperationException("Should not be sent"));

        var subrequests = Enumerable.Range(0, 26)
            .Select(i => new SalesforceCompositeSubrequest("DELETE", $"sobjects/Account/{i}", $"r{i}"))
            .ToList();

        await Assert.ThrowsAsync<ArgumentException>(() => client.ExecuteCompositeAsync(subrequests));
    }

    [Fact]
    public async Task Transient_failures_are_retried_for_queries()
    {
        var queryAttempts = 0;
        var handler = new StubHandler(request => TokenResponse(request) ?? (++queryAttempts < 3
            ? Json(HttpStatusCode.ServiceUnavailable, """[{"errorCode":"SERVER_UNAVAILABLE","message":"try later"}]""")
            : Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""")));

        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        await client.ExecuteSoqlAsync("SELECT Id FROM Account");

        Assert.Equal(3, queryAttempts);
    }

    [Fact]
    public async Task Writes_are_never_retried()
    {
        var writeAttempts = 0;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            writeAttempts++;
            return Json(HttpStatusCode.ServiceUnavailable, """[{"errorCode":"SERVER_UNAVAILABLE","message":"try later"}]""");
        });

        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() =>
            client.ExecuteCompositeAsync([new SalesforceCompositeSubrequest("POST", "sobjects/Account", "r0", new Dictionary<string, object?> { ["Name"] = "A" })]));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        Assert.Equal(1, writeAttempts);
    }

    [Fact]
    public async Task A_query_is_explained_without_running_it()
    {
        string? uri = null;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            uri = request.RequestUri!.PathAndQuery;
            // As Salesforce answers (verified against an org): plans cheapest first.
            return Json(HttpStatusCode.OK, """
                {"plans":[
                  {"cardinality":1,"fields":["CreatedDate"],"leadingOperationType":"Index","notes":[],"relativeCost":0.4,"sobjectCardinality":120,"sobjectType":"Contact"},
                  {"cardinality":1,"fields":[],"leadingOperationType":"TableScan","notes":[{"description":"Not considering filter for optimization because unindexed","fields":["IsDeleted"],"tableEnumOrId":"Contact"}],"relativeCost":0.65,"sobjectCardinality":120,"sobjectType":"Contact"}],
                 "sourceQuery":"SELECT Id FROM Contact WHERE CreatedDate = TODAY"}
                """);
        });
        await using var services = BuildServices(handler);

        var plan = await services.GetRequiredService<ISalesforceClient>().ExplainSoqlAsync("SELECT Id FROM Contact WHERE CreatedDate = TODAY");

        Assert.Equal("/services/data/v67.0/query?explain=SELECT%20Id%20FROM%20Contact%20WHERE%20CreatedDate%20%3D%20TODAY", uri);
        Assert.Equal(("Index", 0.4, "CreatedDate"), (plan.Chosen!.LeadingOperationType, plan.Chosen.RelativeCost, plan.Chosen.Fields![0]));
        Assert.True(plan.IsSelective);
        Assert.Contains("unindexed", plan.Plans[1].Notes![0].Description);
        Assert.StartsWith("* Index (CreatedDate) on Contact: cost 0.4, ~1 of 120 records", plan.ToString());
    }

    [Fact]
    public async Task Updated_and_deleted_records_are_read_for_a_window()
    {
        var uris = new List<string>();
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            uris.Add(request.RequestUri!.PathAndQuery);
            // As Salesforce answers (verified against an org): timestamps with +0000.
            return Json(HttpStatusCode.OK, request.RequestUri.AbsolutePath.Contains("/updated/")
                ? """{"ids":["001A","001B"],"latestDateCovered":"2026-12-13T20:37:00.000+0000"}"""
                : """{"deletedRecords":[{"deletedDate":"2026-12-14T03:56:12.000+0000","id":"001C"}],"earliestDateAvailable":"2026-12-07T01:09:00.000+0000","latestDateCovered":"2026-12-13T20:37:00.000+0000"}""");
        });
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();
        var start = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.FromHours(2));
        var end = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

        var updated = await client.GetUpdatedAsync("Account", start, end);
        var deleted = await client.GetDeletedAsync("Account", start, end);

        Assert.Equal("/services/data/v67.0/sobjects/Account/updated/?start=2026-12-13T08%3A00%3A00Z&end=2026-12-14T08%3A00%3A00Z", uris[0]);
        Assert.Contains("/sobjects/Account/deleted/", uris[1]);
        Assert.Equal(["001A", "001B"], updated.Ids);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 20, 37, 0, TimeSpan.Zero), updated.LatestDateCovered);
        Assert.Equal(("001C", new DateTimeOffset(2026, 12, 14, 3, 56, 12, TimeSpan.Zero)), (deleted.Records[0].Id, deleted.Records[0].DeletedDate));
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 1, 9, 0, TimeSpan.Zero), deleted.EarliestDateAvailable);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetUpdatedAsync("Account", end, start));
    }

    [Fact]
    public async Task Suggestions_are_read_for_what_a_user_types()
    {
        string? uri = null;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            uri = request.RequestUri!.PathAndQuery;
            // As Salesforce answers (verified against an org).
            return Json(HttpStatusCode.OK, """
                {"autoSuggestResults":[{"attributes":{"type":"Account","url":"/services/data/v67.0/sobjects/Account/001A"},"Id":"001A","Name":"Zebulon Inc"}],
                 "hasMoreResults":true,"meta":{"nameFields":[{"entityApiName":"Account","fieldApiName":"Name"}],"secondaryFields":[]}}
                """);
        });
        await using var services = BuildServices(handler);

        var suggestions = await services.GetRequiredService<ISalesforceClient>().SuggestAsync("Account", "zeb ul", limit: 3);

        Assert.Equal("/services/data/v67.0/search/suggestions?q=zeb%20ul&sobject=Account&limit=3", uri);
        Assert.Equal(["001A"], suggestions.Ids);
        Assert.Equal("Zebulon Inc", suggestions.Records[0].GetProperty("Name").GetString());
        Assert.True(suggestions.HasMoreResults);
    }

    [Fact]
    public async Task Picklist_values_are_read_for_a_record_type()
    {
        string? uri = null;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            uri = request.RequestUri!.PathAndQuery;
            // As the UI API answers (verified against an org).
            return Json(HttpStatusCode.OK, """
                {"eTag":"e","picklistFieldValues":{
                  "Industry":{"controllerValues":{},"defaultValue":{"attributes":null,"label":"Banking","validFor":[],"value":"Banking"},"eTag":"1","url":"u",
                    "values":[{"attributes":null,"label":"Agriculture","validFor":[],"value":"Agriculture"},{"attributes":null,"label":"Banking","validFor":[],"value":"Banking"}]},
                  "BillingStateCode":{"controllerValues":{"AU":0,"US":1},"defaultValue":null,"eTag":"2","url":"u",
                    "values":[{"attributes":null,"label":"Victoria","validFor":[0],"value":"VIC"},{"attributes":null,"label":"Texas","validFor":[1],"value":"TX"},{"attributes":null,"label":"Georgia","validFor":[1],"value":"GA"}]}}}
                """);
        });
        await using var services = BuildServices(handler);

        var picklists = await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", "012A");

        Assert.Equal("/services/data/v67.0/ui-api/object-info/Account/picklist-values/012A", uri);
        var industry = picklists["industry"];
        Assert.Equal(["Agriculture", "Banking"], industry.Values.Select(v => v.Value));
        Assert.Equal(("Banking", false), (industry.DefaultValue, industry.IsDependent));
        Assert.Equal(industry.Values, industry.ValuesFor("anything"));

        var states = picklists["BillingStateCode"];
        Assert.True(states.IsDependent);
        Assert.Equal(["TX", "GA"], states.ValuesFor("US").Select(v => v.Value));
        Assert.Equal(["VIC"], states.ValuesFor("au").Select(v => v.Value));
        Assert.Empty(states.ValuesFor("FR"));
        Assert.Empty(states.ValuesFor(null));
        Assert.Equal(("Texas", "Texas"), (states.LabelOf("TX"), states.LabelOf("tx")));

        // Two reads of an unchanged picklist are equal.
        var again = await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", "012A");
        Assert.Equal(states, again["BillingStateCode"]);
        Assert.NotEqual(states, industry);
        await Assert.ThrowsAsync<ArgumentException>(() => services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", ""));

        await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account");
        Assert.EndsWith("/picklist-values/012000000000000AAA", uri);
    }

    [Fact]
    public async Task Files_are_uploaded_to_a_record_and_listed()
    {
        var requests = new List<string>();
        string? multipart = null;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            var path = request.RequestUri!.PathAndQuery;
            requests.Add($"{request.Method} {Uri.UnescapeDataString(path)}");
            if (request.Method == HttpMethod.Post)
            {
                multipart = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(HttpStatusCode.Created, """{"id":"068A00000000001AAA","success":true,"errors":[]}""");
            }

            return path.Contains("composite/sobjects", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, """[{"attributes":{"type":"ContentVersion"},"Id":"068A00000000001AAA","ContentDocumentId":"069A00000000001AAA","Title":"report","FileExtension":"pdf","ContentSize":3,"CreatedDate":"2026-12-14T10:00:00.000+0000"}]""")
                : Json(HttpStatusCode.OK, """
                    {"totalSize":1,"done":true,"records":[{"attributes":{"type":"ContentDocumentLink"},"ContentDocumentId":"069A00000000001AAA",
                     "ContentDocument":{"attributes":{"type":"ContentDocument"},"Title":"report","FileExtension":"pdf","ContentSize":3,
                     "LatestPublishedVersionId":"068A00000000001AAA","CreatedDate":"2026-12-14T10:00:00.000+0000"}}]}
                    """);
        });
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        var file = await client.AddFileAsync("001A00000000001AAA", "report.pdf", new MemoryStream([1, 2, 3]));
        var files = await client.GetFilesAsync("001A00000000001AAA");

        Assert.StartsWith("POST /services/data/v67.0/sobjects/ContentVersion", requests[0]);
        Assert.Contains("\"FirstPublishLocationId\":\"001A00000000001AAA\"", multipart);
        Assert.Contains("\"PathOnClient\":\"report.pdf\"", multipart);
        Assert.Equal(new SalesforceFile
        {
            ContentDocumentId = "069A00000000001AAA",
            LatestVersionId = "068A00000000001AAA",
            Title = "report",
            FileExtension = "pdf",
            ContentSize = 3,
            CreatedDate = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)
        }, file);
        Assert.Contains("FROM ContentDocumentLink WHERE LinkedEntityId = '001A00000000001AAA'", requests[^1]);
        Assert.Equal([file], files);

        // Ids only (they go into SOQL).
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetFilesAsync("001' OR Id != '"));
    }

    [Fact]
    public async Task List_views_are_listed_and_described()
    {
        var paths = new List<string>();
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            var path = request.RequestUri!.PathAndQuery;
            paths.Add(path);
            // As Salesforce answers (verified against an org).
            return path switch
            {
                "/services/data/v67.0/sobjects/Account/listviews" => Json(HttpStatusCode.OK, """
                    {"done":false,"nextRecordsUrl":"/services/data/v67.0/sobjects/Account/listviews?offset=1","size":2,
                     "listviews":[{"describeUrl":"d","developerName":"MyAccounts","id":"00B000000000001AAA","label":"My Accounts","resultsUrl":"r","soqlCompatible":true,"url":"u"}]}
                    """),
                "/services/data/v67.0/sobjects/Account/listviews?offset=1" => Json(HttpStatusCode.OK, """
                    {"done":true,"nextRecordsUrl":null,"size":2,
                     "listviews":[{"developerName":"Kanban","id":"00B000000000002AAA","label":"Kanban","soqlCompatible":false}]}
                    """),
                _ => Json(HttpStatusCode.OK, """
                    {"columns":[{"fieldNameOrPath":"Name","hidden":false,"label":"Account Name","sortable":true},{"fieldNameOrPath":"Id","hidden":true,"label":"Account ID","sortable":false}],
                     "id":"00B000000000001AAA","orderBy":[],"query":"SELECT Name, Id FROM Account USING SCOPE mine ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST",
                     "scope":"mine","sobjectType":"Account","whereCondition":{"conditions":[],"conjunction":"and"}}
                    """)
            };
        });
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        var views = await client.GetListViewsAsync("Account");
        var description = await client.DescribeListViewAsync("Account", views[0].Id);

        Assert.Equal([("MyAccounts", "My Accounts", true), ("Kanban", "Kanban", false)], views.Select(v => (v.DeveloperName, v.Label, v.SoqlCompatible)));
        Assert.Equal("/services/data/v67.0/sobjects/Account/listviews/00B000000000001AAA/describe", paths[^1]);
        Assert.StartsWith("SELECT Name, Id FROM Account USING SCOPE mine", description.Query);
        Assert.Equal(("mine", "Account Name", true), (description.Scope, description.Columns[0].Label, description.Columns[1].Hidden));
    }

    [Fact]
    public async Task List_view_paging_stops_at_a_page_pointing_to_itself()
    {
        var requests = 0;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            requests++;
            return Json(HttpStatusCode.OK, """
                {"done":false,"nextRecordsUrl":"/services/data/v67.0/sobjects/Account/listviews?offset=1",
                 "listviews":[{"developerName":"MyAccounts","id":"00B000000000001AAA","label":"My Accounts","soqlCompatible":true}]}
                """);
        });
        await using var services = BuildServices(handler);

        var views = await services.GetRequiredService<ISalesforceClient>().GetListViewsAsync("Account");

        Assert.Equal(2, requests);
        Assert.Equal(2, views.Count);
    }

    [Fact]
    public async Task Approvals_are_submitted_and_processes_listed()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            if (request.Method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, """
                    {"approvals":{"Opportunity":[{"description":"Big discounts","id":"04a000000000001AAA","name":"Discounts","object":"Opportunity","sortOrder":1}]}}
                    """);
            }

            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.OK, """
                [{"actorIds":["005000000000001AAA"],"entityId":"006000000000001AAA","errors":null,"instanceId":"04g000000000001AAA",
                  "instanceStatus":"Pending","newWorkitemIds":["04i000000000001AAA"],"success":true}]
                """);
        });
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        var processes = await client.GetApprovalProcessesAsync();
        var result = Assert.Single(await client.ProcessApprovalsAsync([new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Submit, ContextId = "006000000000001AAA", Comments = "Please" }]));

        Assert.Equal(("Discounts", 1), (processes["opportunity"][0].Name, processes["Opportunity"][0].SortOrder));
        Assert.Equal("""{"requests":[{"actionType":"Submit","contextId":"006000000000001AAA","comments":"Please"}]}""", body);

        await client.ProcessApprovalsAsync([new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Submit, ContextId = "006000000000001AAA", NextApproverIds = ["005000000000001AAA"] }]);
        Assert.Contains("""["005000000000001AAA"]""", body);
        Assert.Equal((true, "Pending", "04i000000000001AAA"), (result.IsSuccess, result.InstanceStatus, result.NewWorkitemIds.Single()));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task A_refused_approval_names_its_error()
    {
        var handler = new StubHandler(request => TokenResponse(request) ?? Json(HttpStatusCode.OK, """
            [{"actorIds":null,"entityId":"006000000000001AAA","errors":[{"statusCode":"INVALID_OPERATION","message":"Not yours","fields":[]}],
              "instanceId":null,"instanceStatus":null,"newWorkitemIds":null,"success":false}]
            """));
        await using var services = BuildServices(handler);
        var client = services.GetRequiredService<ISalesforceClient>();

        var result = Assert.Single(await client.ProcessApprovalsAsync([new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Approve, ContextId = "04i000000000001AAA" }]));

        Assert.False(result.IsSuccess);
        Assert.Equal(("INVALID_OPERATION", "Not yours"), (result.Errors[0].ErrorCode, result.Errors[0].Message));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ProcessApprovalsAsync([null!]));
    }

    [Fact]
    public async Task Record_counts_and_recently_viewed_records_are_read()
    {
        var (client, handler) = CreateClient(
            // As Salesforce answers (verified against an org).
            _ => Json(HttpStatusCode.OK, """{"sObjects":[{"count":3,"name":"Account"},{"count":0,"name":"Lead"}]}"""),
            _ => Json(HttpStatusCode.OK, """
                {"totalSize":1,"done":true,"records":[{"attributes":{"type":"RecentlyViewed"},"Id":"001000000000001AAA","Name":"Acme","Type":"Account","LastViewedDate":"2026-12-10T01:32:05.000+0000"}]}
                """));

        var counts = await client.GetRecordCountsAsync(["Account", "Lead"]);
        var recent = await client.GetRecentlyViewedAsync("Account", limit: 5);

        Assert.Equal("https://example.my.salesforce.com/services/data/v67.0/limits/recordCount?sObjects=Account,Lead", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal((3L, 0L), (counts["Account"], counts["lead"]));
        Assert.Equal("SELECT Id, Name, Type, LastViewedDate FROM RecentlyViewed WHERE LastViewedDate != null AND Type = 'Account' ORDER BY LastViewedDate DESC LIMIT 5",
            Uri.UnescapeDataString(handler.Requests[1].RequestUri!.Query["?q=".Length..]));
        Assert.Equal(new SalesforceRecentlyViewed("001000000000001AAA", "Acme", "Account", new DateTimeOffset(2026, 12, 10, 1, 32, 5, TimeSpan.Zero)), recent.Single());
    }

    [Fact]
    public async Task Api_usage_is_tracked_and_warned_about_once()
    {
        var used = 4400;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            var response = Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
            response.Headers.Add("Sforce-Limit-Info", $"api-usage={used}/5000");
            used += 300;
            return response;
        });
        var logs = new ListLoggerProvider();

        await using var services = BuildServices(handler, logs);
        var client = services.GetRequiredService<ISalesforceClient>();
        var limits = services.GetRequiredService<SalesforceApiLimits>();

        await client.ExecuteSoqlAsync("SELECT Id FROM Account"); // 4400/5000 = 88%
        Assert.Equal(4400, limits.Used);
        Assert.Equal(5000, limits.Max);
        Assert.Empty(logs.Messages.Where(m => m.Contains("API usage")));

        await client.ExecuteSoqlAsync("SELECT Id FROM Account"); // 94%: crosses 90%
        await client.ExecuteSoqlAsync("SELECT Id FROM Account"); // 100%: already warned

        Assert.Equal(5000, limits.Used);
        Assert.Single(logs.Messages.Where(m => m.Contains("API usage")));
    }

    [Fact]
    public async Task Past_the_API_usage_limit_requests_are_refused_until_the_free_limits_resource_says_otherwise()
    {
        var used = 950;
        var sent = new List<string>();
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            sent.Add(request.RequestUri!.PathAndQuery);
            if (request.RequestUri.AbsolutePath.EndsWith("/limits"))
            {
                return Json(HttpStatusCode.OK, "{\"DailyApiRequests\":{\"Max\":1000,\"Remaining\":" + (1000 - used) + "}}");
            }

            var response = Json(HttpStatusCode.OK, """{"totalSize":0,"done":false,"nextRecordsUrl":"/services/data/v67.0/query/01g-2000","records":[]}""");
            response.Headers.Add("Sforce-Limit-Info", $"api-usage={used}/1000");
            return response;
        });
        var logs = new ListLoggerProvider();
        await using var services = new ServiceCollection()
            .AddLogging(b => b.AddProvider(logs))
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.ApiUsageLimit = 0.9;
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();
        var client = services.GetRequiredService<ISalesforceClient>();
        var limits = services.GetRequiredService<SalesforceApiLimits>();

        await client.ExecuteSoqlAsync("SELECT Id FROM Account");            // reports 95%
        Assert.Single(sent);

        // Past 90%: refused, without a request; logged once.
        var refused = await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
        await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
        Assert.Equal((SalesforceErrorCodes.ApiBudgetExceeded, null, false, 1), (refused.ErrorCode, refused.StatusCode, refused.IsTransient, sent.Count));
        Assert.Contains("950 of 1000 requests", refused.Message);
        Assert.Contains("Resilience:ApiUsageLimit", refused.Message);
        Assert.Single(logs.Messages, m => m.Contains("aren't sent"));

        // What goes on with work already started isn't refused: a query's next page, the limits resource, a Bulk job's polls.
        await client.GetNextRecordsAsync("/services/data/v67.0/query/01g-2000");
        await client.GetLimitsAsync();
        Assert.Equal(3, sent.Count);

        // Once the reading is older than the recheck interval, usage is read from the (free) limits resource: still over, still refused.
        limits.Update(950, 1000, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
        Assert.EndsWith("/limits", sent[^1]);
        Assert.Equal(4, sent.Count);

        // A recheck was just made, so the next isn't due yet; with it due, and usage below the limit, requests go on.
        await Assert.ThrowsAsync<SalesforceApiException>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
        Assert.Equal(4, sent.Count);
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SalesforceConfig>>().Value.Resilience.ApiUsageRecheckInterval = TimeSpan.Zero;
        used = 800;
        await client.ExecuteSoqlAsync("SELECT Id FROM Account");
        await client.ExecuteSoqlAsync("SELECT Id FROM Account");
        Assert.Equal(["/limits", "query", "query"], sent[^3..].Select(p => p.Contains("/limits") ? "/limits" : "query"));
        Assert.Single(logs.Messages, m => m.Contains("sent again"));
    }

    [Theory]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/limits", true)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/limits/recordCount?sObjects=Account", true)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/query/01gXX-2000", true)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/jobs/ingest/750XX/batches", true)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/jobs/query/750XX/results", true)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/query?q=SELECT+Id+FROM+Account", false)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/jobs/ingest/", false)]
    [InlineData("https://example.my.salesforce.com/services/data/v67.0/jobs/query/", false)]
    [InlineData("https://example.my.salesforce.com/services/apexrest/Orders/limits", false)]
    public async Task Only_work_already_started_goes_past_the_API_budget(string url, bool sent)
    {
        var requests = 0;
        var handler = new StubHandler(request =>
        {
            if (TokenResponse(request) is { } token)
            {
                return token;
            }

            requests++;
            return Json(HttpStatusCode.OK, "{}");
        });
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.ApiUsageLimit = 0.9;
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();
        services.GetRequiredService<SalesforceApiLimits>().Update(990, 1000, DateTimeOffset.UtcNow);
        var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(Sussman.Salesforce.SalesforceBuilder.HttpClientName<ISalesforceClient>());

        // A save's read-back goes on within ContinueOperation, whatever its URL.
        using (SalesforceApiLimits.ContinueOperation())
        {
            (await http.GetAsync("https://example.my.salesforce.com/services/data/v67.0/composite/sobjects/Account?ids=001&fields=Name")).Dispose();
        }

        Assert.Equal(1, requests);
        requests = 0;

        var send = () => http.GetAsync(url);
        if (sent)
        {
            (await send()).Dispose();
            Assert.Equal(1, requests);
        }
        else
        {
            Assert.Equal("API_BUDGET_EXCEEDED", (await Assert.ThrowsAsync<SalesforceApiException>(send)).ErrorCode);
            Assert.Equal(0, requests);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]
    public async Task An_API_usage_limit_outside_0_to_1_is_invalid(double limit)
    {
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.ApiUsageLimit = limit;
            }).Services
            .BuildServiceProvider();

        Assert.Contains("ApiUsageLimit", Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SalesforceConfig>>().Value).Message);
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ListLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class ListLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed record Order(string Id, decimal Amount);

    [Fact]
    public async Task The_global_describe_lists_the_orgs_objects()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            {"encoding":"UTF-8","maxBatchSize":200,"sobjects":[
              {"name":"Account","label":"Account","custom":false,"customSetting":false,"queryable":true,"deprecatedAndHidden":false},
              {"name":"Settings__c","label":"Settings","custom":true,"customSetting":true,"queryable":true,"deprecatedAndHidden":false},
              {"name":"Old__c","custom":true,"queryable":false,"deprecatedAndHidden":true}]}
            """));

        var objects = await client.DescribeGlobalAsync();

        Assert.Equal(BaseAddress + "sobjects", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.Equal(new SalesforceObjectSummary { Name = "Account", Label = "Account" }, objects[0]);
        Assert.True(objects[1] is { Custom: true, CustomSetting: true, Queryable: true });
        Assert.True(objects[2] is { Queryable: false, DeprecatedAndHidden: true });
    }

    [Fact]
    public async Task Describes_keep_the_defaults_of_what_Salesforce_leaves_out()
    {
        // The source-generated metadata sets every init property of a new object, those the JSON doesn't have too.
        var (client, _) = CreateClient(
            _ => Json(HttpStatusCode.OK, """{"name":"Account","fields":[{"name":"Name","type":"string","label":"Account Name"}],"recordTypeInfos":[{"developerName":"Direct","recordTypeId":"012A"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"sobjects":[{"name":"Account"}]}"""),
            _ => Json(HttpStatusCode.OK, """{"name":"Empty"}"""));

        var account = await client.DescribeAsync("Account");
        Assert.Equal(new SalesforceFieldDescription { Name = "Name", Type = "string", Label = "Account Name" }, Assert.Single(account.Fields));
        Assert.Equal(new SalesforceRecordTypeInfo { DeveloperName = "Direct", RecordTypeId = "012A" }, Assert.Single(account.RecordTypeInfos!));
        Assert.True(account.Fields[0] is { Nillable: true, Createable: true, Updateable: true, Groupable: true, Filterable: true, Sortable: true });
        Assert.Equal(new SalesforceObjectSummary { Name = "Account" }, Assert.Single(await client.DescribeGlobalAsync()));
        Assert.Empty((await client.DescribeAsync("Empty")).Fields);
    }

    private sealed record OrderResult(string OrderId, string Status);

    [Fact]
    public async Task Failed_inputs_are_results_even_when_every_input_failed()
    {
        // Salesforce answers 400 when no input succeeded, with each input's result.
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.BadRequest, """
            [{"actionName":"F","errors":[{"statusCode":"INVALID_INPUT","message":"The flow doesn't have a variable with the name \"x\"","fields":[]}],"isSuccess":false,"outputValues":null}]
            """), _ => Json(HttpStatusCode.BadRequest, """[{"errorCode":"NOT_FOUND","message":"No flow named F"}]"""));

        var result = Assert.Single(await client.InvokeFlowAsync("F", [new Dictionary<string, object?> { ["x"] = 1 }]));
        Assert.False(result.IsSuccess);
        Assert.Equal("INVALID_INPUT", result.Errors.Single().ErrorCode);

        // Other errors still throw.
        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.InvokeFlowAsync("F", [new Dictionary<string, object?>()]));
        Assert.Equal("NOT_FOUND", exception.ErrorCode);
    }

    [Fact]
    public async Task An_action_that_ran_has_an_empty_error_list()
    {
        // Salesforce sends errors: null for an input that succeeded.
        var (client, _) = CreateClient(_ => Json(HttpStatusCode.OK, """[{"actionName":"F","errors":null,"isSuccess":true,"outputValues":{"total":3}}]"""));

        var result = Assert.Single(await client.InvokeFlowAsync("F", [new Dictionary<string, object?>()]));

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Errors);
        Assert.Equal(("F", 3), (result.ActionName, result.GetOutput<int>("total")));
    }

    [ReflectionFact]
    public void Outputs_bind_to_DTOs_whatever_their_case()
    {
        var outputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"result":{"orderId":"801A","status":"Approved"}}""");
        var result = new SalesforceActionResult("F", true, [], outputs);

        Assert.Equal(new OrderResult("801A", "Approved"), result.GetOutput<OrderResult>("result"));
    }

    [ReflectionFact]
    public async Task An_app_s_own_types_are_serialized_by_reflection_where_it_s_enabled()
    {
        // Anonymous objects and DTOs as bodies, as JIT apps write them (the docs' examples).
        var (client, handler) = CreateClient(
            _ => Json(HttpStatusCode.OK, """{"compositeResponse":[{"referenceId":"a","httpStatusCode":201,"body":{"id":"001A"}}]}"""),
            _ => Json(HttpStatusCode.OK, "{}"));

        await client.ExecuteCompositeAsync([new SalesforceCompositeSubrequest("POST", "sobjects/Account", "a", new { Name = "Acme", NumberOfEmployees = 12 })]);
        await client.CallApexAsync(HttpMethod.Post, "orders", new { accountId = "001A", amount = 12.5m });

        Assert.Contains("\"body\":{\"Name\":\"Acme\",\"NumberOfEmployees\":12}", handler.Bodies[0]);
        Assert.Equal("""{"accountId":"001A","amount":12.5}""", handler.Bodies[1]);
    }

    [ReflectionFact]
    public async Task An_app_s_own_types_are_serialized_after_many_requests()
    {
        // After about ten small bodies, System.Text.Json writes the next ones with the source-generated code, if there's any,
        // which knows only the context's types (see SalesforceJson.Options, which turns it off for every client).
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """{"compositeResponse":[]}"""));

        for (var i = 0; i < 40; i++)
        {
            await client.ExecuteCompositeAsync([new SalesforceCompositeSubrequest("POST", "sobjects/Account", "a", new { Name = "Acme " + i })]);
        }

        Assert.Contains("\"body\":{\"Name\":\"Acme 39\"}", handler.Bodies[39]);
    }

    [ReflectionFact]
    public async Task An_app_s_own_types_are_read_after_many_requests()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """{"id":"42","amount":12.5}"""));

        for (var i = 0; i < 40; i++)
        {
            Assert.Equal(new Order("42", 12.5m), await client.CallApexAsync<Order>(HttpMethod.Post, "orders", new Dictionary<string, object?> { ["order"] = new { number = i } }));
        }

        Assert.Equal("""{"order":{"number":39}}""", handler.Bodies[39]);
    }

    [Fact]
    public async Task Apex_REST_takes_content_as_given_and_reads_JSON_elements()
    {
        // As a trimmed or Native AOT app calls it: its own JSON (serialized with its metadata) in, JSON elements out.
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """{"id":"42","amount":12.5}"""));

        var order = await client.CallApexAsync<JsonElement>(HttpMethod.Post, "orders", new StringContent("""{"amount":12.5}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(("42", 12.5m), (order.GetProperty("id").GetString(), order.GetProperty("amount").GetDecimal()));
        Assert.Equal("""{"amount":12.5}""", handler.Bodies[0]);
    }

    [ReflectionFact]
    public async Task Apex_REST_calls_go_to_services_apexrest_with_a_JSON_body()
    {
        var (client, handler) = CreateClient(
            // camelCase, as Apex serializes (and as the body is sent).
            _ => Json(HttpStatusCode.OK, """{"id":"42","amount":12.5}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => Json(HttpStatusCode.NotFound, """[{"errorCode":"NOT_FOUND","message":"Could not find a match for URL"}]"""));

        var order = await client.CallApexAsync<Order>(HttpMethod.Post, "orders/v1?mode=a.b", new { amount = 12.5m });
        await client.CallApexAsync(HttpMethod.Delete, "/orders/42");
        var missing = await Assert.ThrowsAsync<SalesforceApiException>(() => client.CallApexAsync<Order>(HttpMethod.Get, "nope"));

        Assert.Equal(new Order("42", 12.5m), order);
        Assert.Equal("https://example.my.salesforce.com/services/apexrest/orders/v1?mode=a.b", handler.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal("""{"amount":12.5}""", handler.Bodies[0]);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal("https://example.my.salesforce.com/services/apexrest/orders/42", handler.Requests[1].RequestUri!.AbsoluteUri);
        Assert.Equal("NOT_FOUND", missing.ErrorCode);

        // Only Apex REST: no way out of /services/apexrest/.
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallApexAsync(HttpMethod.Get, "../data/v67.0/sobjects"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallApexAsync(HttpMethod.Get, "https://evil.example.com/x"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallApexAsync(HttpMethod.Get, @"..\data\v67.0\sobjects"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallApexAsync(HttpMethod.Get, "%2e%2e/data/v67.0/sobjects"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CallApexAsync(HttpMethod.Get, "orders/%2E%2E/%2E%2E/data"));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Invocable_actions_run_once_per_input_and_report_each_result()
    {
        var (client, handler) = CreateClient(_ => Json(HttpStatusCode.OK, """
            [{"actionName":"Approve_Order","isSuccess":true,"errors":null,"outputValues":{"approved":true,"note":"ok","Flow__InterviewStatus":"Finished"}},
             {"actionName":"Approve_Order","isSuccess":false,"errors":[{"statusCode":"FLOW_ELEMENT_ERROR","message":"Order not found","fields":[]}],"outputValues":null}]
            """));

        var results = await client.InvokeFlowAsync("Approve_Order",
        [
            new Dictionary<string, object?> { ["orderId"] = "801A" },
            new Dictionary<string, object?> { ["orderId"] = "801B" }
        ]);

        Assert.Equal(BaseAddress + "actions/custom/flow/Approve_Order", handler.Requests.Single().RequestUri!.AbsoluteUri);
        Assert.Equal("""{"inputs":[{"orderId":"801A"},{"orderId":"801B"}]}""", handler.Bodies.Single());
        Assert.True(results[0].GetOutput<bool>("approved"));
        Assert.Equal("ok", results[0].GetOutput<string>("note"));
        Assert.Null(results[0].GetOutput<string>("missing"));
        Assert.False(results[1].IsSuccess);
        Assert.Equal("Order not found", results[1].Errors!.Single().Message);

        await client.InvokeApexActionAsync("OrderActions", [new Dictionary<string, object?>()]);
        Assert.Equal(BaseAddress + "actions/custom/apex/OrderActions", handler.Requests[1].RequestUri!.AbsoluteUri);
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeActionAsync("chatterPost", [new Dictionary<string, object?>()]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeActionAsync("../sobjects/Account", [new Dictionary<string, object?>()]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeActionAsync("custom/flow/..", [new Dictionary<string, object?>()]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeActionAsync("custom/flow/a%2fb", [new Dictionary<string, object?>()]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.InvokeFlowAsync("F", []));
    }

    private sealed class StubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _calls;

        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken));

            var response = responses[Math.Min(_calls++, responses.Length - 1)](request);
            response.RequestMessage = request;
            return response;
        }
    }
}
