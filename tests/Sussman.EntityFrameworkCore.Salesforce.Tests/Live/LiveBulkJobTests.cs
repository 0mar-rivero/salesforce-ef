using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Rest;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// What <c>RunBulkJobAsync</c> relies on to say whether a job's records were processed: only a closed job is, closing it again
/// changes nothing, and the form of its unprocessed records.
/// </summary>
[Trait("Category", "Live")]
public class LiveBulkJobTests(ITestOutputHelper output)
{
    private sealed class JobClient(HttpClient http)
    {
        public async Task<(HttpStatusCode Status, string Body, string? ContentType)> SendAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, "jobs/ingest/" + path) { Content = content };
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Content.Headers.ContentType?.ToString());
        }

        public Task<(HttpStatusCode Status, string Body, string? ContentType)> SetStateAsync(string id, string state)
            => SendAsync(HttpMethod.Patch, id + "/", JsonContent.Create(new { state }));

        public async Task<string> StateAsync(string id)
            => JsonDocument.Parse((await SendAsync(HttpMethod.Get, id + "/")).Body).RootElement.GetProperty("state").GetString()!;

        /// <summary>An insert job with one account uploaded, not closed.</summary>
        public async Task<string> UploadAsync(string name)
        {
            var created = await SendAsync(HttpMethod.Post, "", JsonContent.Create(new { @object = "Account", operation = "insert", contentType = "CSV", lineEnding = "LF" }));
            Assert.Equal(HttpStatusCode.OK, created.Status);
            var id = JsonDocument.Parse(created.Body).RootElement.GetProperty("id").GetString()!;
            var upload = await SendAsync(HttpMethod.Put, id + "/batches", new StringContent($"\"Name\",\"description\"\n\"{name}\",\"x\"\n", Encoding.UTF8, "text/csv"));
            Assert.Equal(HttpStatusCode.Created, upload.Status);
            return id;
        }
    }

    [LiveFact]
    public async Task Only_a_closed_job_is_processed_and_closing_it_again_changes_nothing()
    {
        var run = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];
        var config = LiveSettings.CreateConfig();
        await using var services = new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient()
            .AddApiClient<JobClient>((http, _) => new JobClient(http)).Services
            .BuildServiceProvider();
        var client = services.GetRequiredService<ISalesforceClient>();
        var jobs = services.GetRequiredService<JobClient>();

        async Task<List<string>> IdsAsync()
            => (await client.ExecuteSoqlAsync($"SELECT Id FROM Account WHERE Name LIKE '{run}%'")).Records.Select(r => r.GetProperty("Id").GetString()!).ToList();

        try
        {
            // Uploaded and never closed: nothing is processed, nor after aborting it.
            var open = await jobs.UploadAsync(run + "-open");
            await Task.Delay(TimeSpan.FromSeconds(20));
            Assert.Equal("Open", await jobs.StateAsync(open));
            Assert.Empty(await IdsAsync());
            var aborted = await jobs.SetStateAsync(open, "Aborted");
            output.WriteLine($"abort: {aborted.Status}, {await jobs.StateAsync(open)}");
            Assert.Equal("Aborted", await jobs.StateAsync(open));
            await Task.Delay(TimeSpan.FromSeconds(10));
            Assert.Empty(await IdsAsync());

            // Closed twice.
            var closed = await jobs.UploadAsync(run + "-closed");
            Assert.Equal(HttpStatusCode.OK, (await jobs.SetStateAsync(closed, "UploadComplete")).Status);
            var again = await jobs.SetStateAsync(closed, "UploadComplete");
            output.WriteLine($"closed again: {(int)again.Status} {again.Body}");

            var state = "";
            for (var i = 0; i < 60 && state is not ("JobComplete" or "Failed" or "Aborted"); i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                state = await jobs.StateAsync(closed);
            }

            Assert.Equal("JobComplete", state);
            var afterwards = await jobs.SetStateAsync(closed, "UploadComplete");
            output.WriteLine($"closed when complete: {(int)afterwards.Status} {afterwards.Body}");
            foreach (var kind in new[] { "successfulResults", "failedResults", "unprocessedrecords" })
            {
                var results = await jobs.SendAsync(HttpMethod.Get, $"{closed}/{kind}/");
                output.WriteLine($"{kind}: {(int)results.Status} {results.ContentType} {JsonSerializer.Serialize(results.Body)}");
                Assert.StartsWith("text/csv", results.ContentType);
            }

            // The submitted columns, and no rows.
            Assert.Equal("\"Name\",\"description\"\n", (await jobs.SendAsync(HttpMethod.Get, closed + "/unprocessedrecords/")).Body);
            Assert.Single(await IdsAsync());
        }
        finally
        {
            foreach (var id in await IdsAsync())
            {
                await client.DeleteAsync("Account", id);
            }
        }

        Assert.Empty(await IdsAsync());
    }
}
