using System.IO.Compression;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce.Tests;

/// <summary>An app's own client on the Salesforce pipeline (AddApiClient), with the public request options.</summary>
public class CustomApiClientTests
{
    private readonly List<string?> _tokens = [];
    private int _issued;

    /// <summary>An app's client of another Salesforce API, uploading a stream that can be read once.</summary>
    private sealed class UploadClient(HttpClient http)
    {
        public async Task<HttpStatusCode> UploadAsync(bool notReplayable)
        {
            // Not seekable, as a network stream: it can be read once.
            var compressed = new MemoryStream();
            await using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                await deflate.WriteAsync("content"u8.ToArray());
            }

            compressed.Position = 0;
            using var request = new HttpRequestMessage(HttpMethod.Put, "connect/upload")
            {
                Content = new StreamContent(new DeflateStream(compressed, CompressionMode.Decompress))
            };
            if (notReplayable)
            {
                request.Options.Set(SalesforceRequestOptions.NotReplayable, true);
            }

            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }
    }

    private ServiceProvider BuildServices()
    {
        var salesforce = new ServiceCollection().AddSalesforce(c =>
        {
            c.DomainUrl = "https://acme.my.salesforce.com";
            c.Authentication = new SalesforceAuthenticationConfig { ClientId = "key", ClientSecret = "secret" };
        });
        salesforce.AddApiClient((http, _) => new UploadClient(http));
        return salesforce.Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async request =>
            {
                if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"access_token":"t{{++_issued}}","instance_url":"https://acme.my.salesforce.com"}""")
                    };
                }

                // Sends the content, as the network would. The first token has been revoked.
                await request.Content!.CopyToAsync(Stream.Null);
                var token = request.Headers.Authorization!.Parameter;
                _tokens.Add(token);
                return new HttpResponseMessage(token == "t1" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
            })))
            .BuildServiceProvider();
    }

    [Fact]
    public async Task A_stream_marked_not_replayable_is_not_sent_again_after_a_401()
    {
        await using var services = BuildServices();
        var client = services.GetRequiredService<UploadClient>();

        Assert.Equal(HttpStatusCode.Unauthorized, await client.UploadAsync(notReplayable: true));

        // The rejected token was dropped: sending the upload again, with a new stream, works.
        Assert.Equal(HttpStatusCode.OK, await client.UploadAsync(notReplayable: true));
        Assert.Equal(["t1", "t2"], _tokens);
    }

    [Fact]
    public async Task A_stream_that_is_not_marked_fails_when_it_is_sent_again_after_a_401()
    {
        await using var services = BuildServices();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<UploadClient>().UploadAsync(notReplayable: false));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
