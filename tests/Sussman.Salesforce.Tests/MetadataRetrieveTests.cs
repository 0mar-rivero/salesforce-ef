using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

/// <summary>Metadata retrieve: the Metadata API's SOAP retrieve, polled, its zip read into files (in the shapes Salesforce returns).</summary>
public class MetadataRetrieveTests
{
    private const string Metadata = "http://soap.sforce.com/2006/04/metadata";
    private readonly List<(string Path, string Body)> _requests = [];
    private readonly Queue<string> _responses = new();
    private int _tokens;
    private bool _failNext;

    private ServiceProvider BuildServices()
        => new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.ApiVersion = "66.0";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
            })
            .AddToolingClient()
            .Services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler(Respond)))
            .BuildServiceProvider();

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath == "/services/oauth2/token")
        {
            _tokens++;
            return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"access_token":"token-{{_tokens}}","instance_url":"https://example.my.salesforce.com"}""", Encoding.UTF8, "application/json") };
        }

        _requests.Add((request.RequestUri.AbsolutePath, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
        if (_requests.Count > 1 && _failNext)
        {
            _failNext = false;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Service Unavailable", Encoding.UTF8, "text/plain") };
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"""<?xml version="1.0" encoding="UTF-8"?><soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns="{Metadata}"><soapenv:Body>{_responses.Dequeue()}</soapenv:Body></soapenv:Envelope>""", Encoding.UTF8, "text/xml")
        };
    }

    private static ISalesforceToolingClient Client(ServiceProvider services) => services.CreateScope().ServiceProvider.GetRequiredService<ISalesforceToolingClient>();

    private static string Zip(params (string Path, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }

        return Convert.ToBase64String(stream.ToArray());
    }

    [Fact]
    public async Task Components_are_retrieved_as_files_once_the_retrieve_is_done()
    {
        _responses.Enqueue("<retrieveResponse><result><done>false</done><id>09S000000000001AAA</id><state>Queued</state></result></retrieveResponse>");
        _responses.Enqueue("<checkRetrieveStatusResponse><result><done>false</done><id>09S000000000001AAA</id><status>InProgress</status><success>false</success></result></checkRetrieveStatusResponse>");
        _responses.Enqueue($"""
            <checkRetrieveStatusResponse><result><done>true</done>
            <fileProperties><fileName>classes/OrderService.cls</fileName><fullName>OrderService</fullName><type>ApexClass</type></fileProperties>
            <fileProperties><fileName>package.xml</fileName><fullName>package.xml</fullName><type>Package</type></fileProperties>
            <id>09S000000000001AAA</id>
            <messages><fileName>package.xml</fileName><problem>Entity of type 'ApexClass' named 'Missing' cannot be found</problem></messages>
            <status>Succeeded</status><success>true</success>
            <zipFile>{Zip(("classes/OrderService.cls", "public class OrderService {}"), ("classes/OrderService.cls-meta.xml", "<ApexClass/>"), ("package.xml", "<Package/>"))}</zipFile>
            </result></checkRetrieveStatusResponse>
            """);
        await using var services = BuildServices();

        var result = await Client(services).RetrieveMetadataAsync(
            [new("ApexClass", "OrderService"), new("ApexClass", "Missing"), new("CustomObject", "Account")],
            new SalesforceRetrieveOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        // The Metadata API's SOAP endpoint at the connection's version, the token in its session header, the components by type.
        Assert.All(_requests, r => Assert.Equal("/services/Soap/m/66.0", r.Path));
        var retrieve = XDocument.Parse(_requests[0].Body);
        XNamespace m = Metadata;
        Assert.Equal("token-1", retrieve.Descendants(m + "sessionId").Single().Value);
        Assert.Equal(["ApexClass: OrderService, Missing", "CustomObject: Account"],
            retrieve.Descendants(m + "types").Select(t => $"{t.Element(m + "name")!.Value}: {string.Join(", ", t.Elements(m + "members").Select(e => e.Value))}"));
        Assert.Equal("true", retrieve.Descendants(m + "singlePackage").Single().Value);
        Assert.Equal("09S000000000001AAA", XDocument.Parse(_requests[1].Body).Descendants(m + "asyncProcessId").Single().Value);
        Assert.Equal(3, _requests.Count);

        Assert.Equal("09S000000000001AAA", result.Id);
        Assert.Equal(("ApexClass", "OrderService", "public class OrderService {}"), (result["classes/OrderService.cls"]!.Type, result["classes/OrderService.cls"]!.FullName, result["classes/OrderService.cls"]!.Text));
        Assert.Null(result["classes/OrderService.cls-meta.xml"]!.Type);
        Assert.Equal(3, result.Files.Count);
        Assert.Equal(["package.xml: Entity of type 'ApexClass' named 'Missing' cannot be found"], result.Problems);
    }

    [Fact]
    public async Task A_failed_status_check_is_checked_again_and_a_canceled_retrieve_isn_t_a_success()
    {
        _responses.Enqueue("<retrieveResponse><result><done>false</done><id>09S000000000003AAA</id></result></retrieveResponse>");
        _failNext = true;   // the first check: a 503 (not a fault)
        _responses.Enqueue($"<checkRetrieveStatusResponse><result><done>true</done><id>09S000000000003AAA</id><messages><fileName>package.xml</fileName></messages><status>Succeeded</status><success>true</success><zipFile>{Zip(("package.xml", "<Package/>"))}</zipFile></result></checkRetrieveStatusResponse>");
        _responses.Enqueue("<retrieveResponse><result><done>false</done><id>09S000000000004AAA</id></result></retrieveResponse>");
        _responses.Enqueue("<checkRetrieveStatusResponse><result><done>true</done><id>09S000000000004AAA</id><status>Canceled</status><success>false</success></result></checkRetrieveStatusResponse>");
        await using var services = BuildServices();
        var tooling = Client(services);
        var fast = new SalesforceRetrieveOptions { PollInterval = TimeSpan.FromMilliseconds(1) };

        var result = await tooling.RetrieveMetadataAsync([new("ApexClass", "A")], fast);
        var canceled = await Assert.ThrowsAsync<InvalidOperationException>(() => tooling.RetrieveMetadataAsync([new("ApexClass", "A")], fast));

        // A message without a problem isn't one.
        Assert.Equal((1, 0), (result.Files.Count, result.Problems.Count));
        Assert.Contains("ended as Canceled", canceled.Message);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => tooling.RetrieveMetadataAsync([new("ApexClass", "A")], new SalesforceRetrieveOptions { PollInterval = TimeSpan.Zero }));
    }

    [Fact]
    public async Task A_failed_retrieve_throws_its_reason_and_bad_input_is_refused()
    {
        _responses.Enqueue("<retrieveResponse><result><done>false</done><id>09S000000000002AAA</id></result></retrieveResponse>");
        _responses.Enqueue("<checkRetrieveStatusResponse><result><done>true</done><errorMessage>INVALID_CROSS_REFERENCE_KEY: no such package</errorMessage><id>09S000000000002AAA</id><status>Failed</status><success>false</success></result></checkRetrieveStatusResponse>");
        await using var services = BuildServices();
        var tooling = Client(services);

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => tooling.RetrieveMetadataAsync([new("ApexClass", "*")]));

        Assert.Contains("no such package", failed.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.RetrieveMetadataAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => tooling.RetrieveMetadataAsync([new("ApexClass", " ")]));

        // A client without the connection's tokens says how to get them.
        var bare = new SalesforceToolingClient(new HttpClient { BaseAddress = new Uri("https://example.my.salesforce.com/services/data/v67.0/") });
        Assert.Contains("AddToolingClient", (await Assert.ThrowsAsync<InvalidOperationException>(() => bare.RetrieveMetadataAsync([new("ApexClass", "A")]))).Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
