using System.Net.Http.Json;

namespace Salesforce.Client;

public interface ISalesforceClient
{
    Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default);
    Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default);
}

public class SalesforceClient(HttpClient httpClient) : ISalesforceClient
{
    private readonly HttpClient _httpClient = httpClient;

    public async Task<SalesforceQueryResult> ExecuteSoqlAsync(string soql, CancellationToken cancellationToken = default)
    {
        // Note: The base URL and API version should ideally be configurable.
        return await _httpClient.GetFromJsonAsync<SalesforceQueryResult>(
            $"query?q={Uri.EscapeDataString(soql)}", 
            cancellationToken) ?? throw new InvalidOperationException("Received null response from Salesforce.");
    }

    public async Task<SalesforceQueryResult> GetNextRecordsAsync(string nextRecordsUrl, CancellationToken cancellationToken = default)
    {
        return await _httpClient.GetFromJsonAsync<SalesforceQueryResult>(
            nextRecordsUrl, 
            cancellationToken) ?? throw new InvalidOperationException("Received null response from Salesforce.");
    }
}
