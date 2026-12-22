using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.GraphQL;

/// <summary>
/// The Salesforce GraphQL API (<c>/services/data/vXX.X/graphql</c>): records of several objects, with their parents,
/// children, filters, ordering, cursors and aggregates, in one request, as the calling user sees them (field-level
/// security and sharing apply). Record queries go under <c>uiapi { query { ... } }</c>, aggregates under
/// <c>uiapi { aggregate { ... } }</c>. Requests are POSTs, so they aren't retried on transient failures.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceGraphQLClient
{
    /// <summary>
    /// Runs a GraphQL query (or mutation) with its variables (an object or dictionary serialized as JSON). Errors (a
    /// field that doesn't exist, invalid syntax) throw a <see cref="SalesforceGraphQLException"/>.
    /// </summary>
    Task<SalesforceGraphQLResponse> ExecuteAsync(
        string query, object? variables = null, string? operationName = null, CancellationToken cancellationToken = default);
}

/// <summary>A GraphQL response: its <c>data</c>.</summary>
public sealed class SalesforceGraphQLResponse(JsonElement data)
{
    /// <summary>The response's <c>data</c>, as Salesforce returned it.</summary>
    public JsonElement Data { get; } = data;

    /// <summary>
    /// The records of an object from <c>uiapi.query.{objectName}</c> (or an aggregate query's groups, from
    /// <c>uiapi.aggregate.{objectName}</c>), flattened: each node's fields as plain values
    /// (<c>{ "Name": { "value": "Acme" } }</c> becomes <c>{ "Name": "Acme" }</c>), parents as objects, children as arrays
    /// of records, e.g. <c>response.Records("Account")[0].GetProperty("Name").GetString()</c>. A child connection's
    /// count and cursor stay in <see cref="Data"/>.
    /// </summary>
    public IReadOnlyList<JsonElement> Records(string objectName, string? alias = null)
        => Connection(objectName, alias) is { } connection && connection.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array
            ? edges.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.Object)
                .Select(e => SalesforceGraphQLRecords.Flatten(e.GetProperty("node")))
                .ToList()
            : [];

    /// <summary>An object's <c>totalCount</c> (when the query selects it), or null.</summary>
    public long? TotalCount(string objectName, string? alias = null)
        => Connection(objectName, alias) is { } connection && connection.TryGetProperty("totalCount", out var total) && total.TryGetInt64(out var count)
            ? count
            : null;

    /// <summary>The cursor to pass as <c>after:</c> for the next page of an object's records, or null on the last page.</summary>
    public string? NextCursor(string objectName, string? alias = null)
        => Connection(objectName, alias) is { } connection && connection.TryGetProperty("pageInfo", out var page)
           && page.TryGetProperty("hasNextPage", out var hasNext) && hasNext.ValueKind == JsonValueKind.True
           && page.TryGetProperty("endCursor", out var cursor) && cursor.ValueKind == JsonValueKind.String
            ? cursor.GetString()
            : null;

    private JsonElement? Connection(string objectName, string? alias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        if (Data.ValueKind != JsonValueKind.Object || !Data.TryGetProperty("uiapi", out var uiapi) || uiapi.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var root in (string[])["query", "aggregate"])
        {
            if (uiapi.TryGetProperty(root, out var query) && query.ValueKind == JsonValueKind.Object
                && query.TryGetProperty(alias ?? objectName, out var connection) && connection.ValueKind == JsonValueKind.Object)
            {
                return connection;
            }
        }

        return null;
    }
}

/// <summary>Where in the query's text an error is (from 1).</summary>
public sealed record SalesforceGraphQLLocation(int Line, int Column);

/// <summary>An error of a GraphQL query (<c>errors</c>), e.g. a field the object doesn't have.</summary>
public sealed record SalesforceGraphQLError(string Message, string? ErrorType, IReadOnlyList<SalesforceGraphQLLocation> Locations)
{
    public override string ToString()
        => $"{ErrorType ?? "Error"}: {Message}" + (Locations.Count > 0 ? $" (line {Locations[0].Line}, column {Locations[0].Column})" : "");
}

/// <summary>A GraphQL query that Salesforce answered with errors; <see cref="ResponseData"/> holds what it returned anyway.</summary>
public sealed class SalesforceGraphQLException(IReadOnlyList<SalesforceGraphQLError> errors, JsonElement data)
    : SalesforceException("The Salesforce GraphQL query failed: " + string.Join("; ", errors))
{
    public IReadOnlyList<SalesforceGraphQLError> Errors { get; } = errors;

    /// <summary>The response's <c>data</c> (partial or empty).</summary>
    public JsonElement ResponseData { get; } = data;
}

/// <summary>Flattens the GraphQL UI API's record shape.</summary>
public static class SalesforceGraphQLRecords
{
    /// <summary>
    /// A record node as plain JSON: fields' <c>value</c>s, parents flattened as objects, child connections
    /// (<c>edges</c>) as arrays of records; <c>Id</c> as is.
    /// </summary>
    public static JsonElement Flatten(JsonElement node)
    {
        var flat = FlattenNode(node);
        return JsonSerializer.SerializeToElement(flat, SalesforceJson.Write.Info<JsonNode?>());
    }

    private static JsonNode? FlattenNode(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return JsonNode.Parse(node.GetRawText());
        }

        var record = new JsonObject();
        foreach (var property in node.EnumerateObject())
        {
            var value = property.Value;
            record[property.Name] = value.ValueKind switch
            {
                JsonValueKind.Object when value.TryGetProperty("value", out var fieldValue) => JsonNode.Parse(fieldValue.GetRawText()),
                JsonValueKind.Object when value.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array
                    => new JsonArray(edges.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("node", out _))
                        .Select(e => FlattenNode(e.GetProperty("node")))
                        .ToArray()),
                JsonValueKind.Object => FlattenNode(value),
                _ => JsonNode.Parse(value.GetRawText())
            };
        }

        return record;
    }
}

/// <summary><see cref="ISalesforceGraphQLClient"/> over the GraphQL endpoint of the connection.</summary>
public sealed partial class SalesforceGraphQLClient(HttpClient httpClient) : ISalesforceGraphQLClient
{
    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    public async Task<SalesforceGraphQLResponse> ExecuteAsync(
        string query, object? variables = null, string? operationName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var body = new Dictionary<string, object?> { ["query"] = query };
        if (variables != null)
        {
            body["variables"] = variables;
        }

        if (operationName != null)
        {
            body["operationName"] = operationName;
        }

        // Variables as written: GraphQL names are case-sensitive ($Name), so no camelCase.
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = JsonContent.Create(body, AsWritten.Info<Dictionary<string, object?>>()) };
        using var response = await SalesforceHttp.SendAsync(httpClient, request, UserContext, sync: false, cancellationToken).ConfigureAwait(false);
        var result = await SalesforceHttp.ReadJsonAsync<GraphQLResult>(response, sync: false, Read, cancellationToken).ConfigureAwait(false)
                     ?? throw new SalesforceException("Received an empty GraphQL response from Salesforce.");

        if (result.Errors is { Count: > 0 } errors)
        {
            // Salesforce HTML-escapes the messages (&#39;).
            throw new SalesforceGraphQLException(errors.Select(e => new SalesforceGraphQLError(
                    WebUtility.HtmlDecode(e.Message ?? "Unknown error"),
                    e.Extensions is { ValueKind: JsonValueKind.Object } extensions && extensions.TryGetProperty("ErrorType", out var type)
                                                                                  && type.ValueKind == JsonValueKind.String ? type.GetString() : null,
                    (e.Locations ?? []).Select(l => new SalesforceGraphQLLocation(l.Line, l.Column)).ToList())).ToList(),
                result.Data);
        }

        return new SalesforceGraphQLResponse(result.Data);
    }

    // Source-generated metadata (trimmed and Native AOT apps); variables as written.
    private static readonly JsonSerializerOptions AsWritten = SalesforceJson.Options(GraphQLJsonContext.Default);
    private static readonly JsonSerializerOptions Read = SalesforceJson.Options(GraphQLJsonContext.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [JsonSerializable(typeof(GraphQLResult))]
    private sealed partial class GraphQLJsonContext : JsonSerializerContext;

    private sealed record GraphQLResult(
        [property: JsonPropertyName("data")] JsonElement Data,
        [property: JsonPropertyName("errors")] IReadOnlyList<GraphQLError>? Errors);

    private sealed record GraphQLError(
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("extensions")] JsonElement? Extensions,
        [property: JsonPropertyName("locations")] IReadOnlyList<GraphQLLocation>? Locations);

    private sealed record GraphQLLocation([property: JsonPropertyName("line")] int Line, [property: JsonPropertyName("column")] int Column);
}

