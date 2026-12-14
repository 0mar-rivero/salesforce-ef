using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.Salesforce.Tests;

/// <summary>Binary content streamed down (OpenBlobAsync) and up (CreateWithBlobAsync, multipart).</summary>
public class BlobStreamingTests
{
    private readonly List<(HttpMethod Method, string Path, string? ContentType, string? Body)> _requests = [];
    private int _tokens;
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.OK);

    private ServiceProvider BuildServices()
        => new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
                {
                    _tokens++;
                    return Json(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""");
                }

                _requests.Add((request.Method, request.RequestUri.AbsolutePath, request.Content?.Headers.ContentType?.MediaType,
                    request.Content == null ? null : await request.Content.ReadAsStringAsync()));
                return _respond(request);
            })))
            .BuildServiceProvider();

    [Fact]
    public async Task Blobs_are_streamed_from_the_field_resource()
    {
        var content = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        await using var services = BuildServices();

        await using var stream = await services.GetRequiredService<ISalesforceClient>().OpenBlobAsync("ContentVersion", "068A", "VersionData");
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.Equal(content, copy.ToArray());
        Assert.Equal("/services/data/v67.0/sobjects/ContentVersion/068A/VersionData", _requests.Single().Path);
        Assert.False(stream.CanSeek);
        Assert.Equal(content.Length, stream.Length);
    }

    [Fact]
    public async Task Records_with_blobs_are_created_with_a_multipart_request()
    {
        _respond = _ => Json(HttpStatusCode.Created, """{"id":"068NEW","success":true,"errors":[]}""");
        await using var services = BuildServices();

        var upload = new MemoryStream(Encoding.UTF8.GetBytes("file body"));
        var id = await services.GetRequiredService<ISalesforceClient>().CreateWithBlobAsync(
            "ContentVersion", new Dictionary<string, object?> { ["Title"] = "Q3", ["PathOnClient"] = "q3.txt" },
            "VersionData", upload, "q3.txt");

        Assert.Equal("068NEW", id);
        Assert.True(upload.CanRead); // still the caller's
        await Assert.ThrowsAsync<ArgumentNullException>(() => services.GetRequiredService<ISalesforceClient>()
            .CreateWithBlobAsync(null!, new Dictionary<string, object?>(), "VersionData", upload, "q3.txt"));
        var request = _requests.Single();
        Assert.Equal("/services/data/v67.0/sobjects/ContentVersion/", request.Path);
        Assert.Equal("multipart/form-data", request.ContentType);
        Assert.Contains("name=entity_content", request.Body);
        Assert.Contains("""{"Title":"Q3","PathOnClient":"q3.txt"}""", request.Body);
        Assert.Contains("name=VersionData; filename=q3.txt", request.Body);
        Assert.Contains("file body", request.Body);
    }

    [Fact]
    public async Task A_record_s_blob_is_replaced_with_a_multipart_PATCH()
    {
        _respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        await using var services = BuildServices();

        await services.GetRequiredService<ISalesforceClient>().UpdateWithBlobAsync(
            "Attachment", "00PA", new Dictionary<string, object?> { ["Name"] = "v2.txt" }, "Body", new MemoryStream(Encoding.UTF8.GetBytes("second")), "v2.txt");

        var request = _requests.Single();
        Assert.Equal((HttpMethod.Patch, "/services/data/v67.0/sobjects/Attachment/00PA", "multipart/form-data"), (request.Method, request.Path, request.ContentType));
        Assert.Contains("name=entity_attachment", request.Body);
        Assert.Contains("""{"Name":"v2.txt"}""", request.Body);
        Assert.Contains("name=Body; filename=v2.txt", request.Body);
        Assert.Contains("second", request.Body);
    }

    [Fact]
    public async Task A_streamed_upload_is_not_resent_after_a_401()
    {
        _respond = _ => Json(HttpStatusCode.Unauthorized, """[{"message":"Session expired or invalid","errorCode":"INVALID_SESSION_ID"}]""");
        await using var services = BuildServices();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => services.GetRequiredService<ISalesforceClient>()
            .CreateWithBlobAsync("ContentVersion", new Dictionary<string, object?>(), "VersionData", new MemoryStream([1, 2, 3]), "a.bin"));

        Assert.Equal("INVALID_SESSION_ID", exception.ErrorCode);
        Assert.Single(_requests);
        Assert.Equal(1, _tokens);

        // The rejected token isn't reused: the next request gets a new one.
        _respond = _ => Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
        await services.GetRequiredService<ISalesforceClient>().ExecuteSoqlAsync("SELECT Id FROM Account");
        Assert.Equal(2, _tokens);
    }

    [Fact]
    public async Task Streamed_uploads_have_their_own_timeout()
    {
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://acme.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
                c.Resilience.AttemptTimeout = TimeSpan.FromMilliseconds(100);
                c.Resilience.TotalTimeout = TimeSpan.FromMilliseconds(150);
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new SlowHandler()))
            .BuildServiceProvider();
        var client = services.GetRequiredService<ISalesforceClient>();

        Assert.Equal("068NEW", await client.CreateWithBlobAsync("ContentVersion", new Dictionary<string, object?>(), "VersionData", new MemoryStream([1]), "a.bin"));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ExecuteSoqlAsync("SELECT Id FROM Account"));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>
    /// Answers uploads after 300 ms (slower than the attempt timeout, within the upload timeout) and other requests after
    /// 5 s (far beyond the timeouts, so a busy machine's late timer can't let them through), honoring cancellation.
    /// </summary>
    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://acme.my.salesforce.com"}""");
            }

            await Task.Delay(request.Method == HttpMethod.Post ? 300 : 5_000, cancellationToken);
            return request.Method == HttpMethod.Post
                ? Json(HttpStatusCode.Created, """{"id":"068NEW","success":true,"errors":[]}""")
                : Json(HttpStatusCode.OK, """{"totalSize":0,"done":true,"records":[]}""");
        }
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
