using System.Net;
using System.Text;
using BenchmarkDotNet.Attributes;
using Sussman.Salesforce.Bulk;

namespace Sussman.Salesforce.Benchmarks;

/// <summary>Reading a Bulk API query job's CSV results (one page, served from memory).</summary>
[MemoryDiagnoser]
public class BulkQueryBenchmarks
{
    private byte[] _csv = null!;
    private SalesforceBulkClient _bulk = null!;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var csv = new StringBuilder("\"Id\",\"Name\",\"Description\",\"Account.Name\"\n");
        for (var i = 0; i < Rows; i++)
        {
            csv.Append($"\"003{i:D15}\",\"Contact {i}\",\"Line one, \"\"quoted\"\"\nline two\",\"Acme\"\n");
        }

        _csv = Encoding.UTF8.GetBytes(csv.ToString());
        _bulk = new SalesforceBulkClient(new HttpClient(new Handler(this)) { BaseAddress = new Uri("https://example.my.salesforce.com/services/data/v67.0/") });
    }

    [Benchmark]
    public async Task<int> Read_query_results()
    {
        var count = 0;
        await foreach (var row in _bulk.QueryAsync("SELECT Id, Name, Description, Account.Name FROM Contact",
                           new SalesforceBulkQueryOptions { PollInterval = TimeSpan.FromMilliseconds(1), PageSize = Rows }))
        {
            count++;
        }

        return count;
    }

    private sealed class Handler(BulkQueryBenchmarks owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = request.Method == HttpMethod.Post
                ? Json("""{"id":"750Q","state":"UploadComplete"}""")
                : path.EndsWith("/results", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(owner._csv) }
                    : Json("""{"id":"750Q","state":"JobComplete"}""");
            if (path.EndsWith("/results", StringComparison.Ordinal))
            {
                response.Headers.Add("Sforce-Locator", "null");
            }

            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
