using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>The result of an invocable action (a Flow, an <c>@InvocableMethod</c>, a standard action) for one input.</summary>
public sealed record SalesforceActionResult(
    [property: JsonPropertyName("actionName")] string? ActionName,
    [property: JsonPropertyName("isSuccess")] bool IsSuccess,
    [property: JsonPropertyName("errors")] IReadOnlyList<SalesforceActionError>? Errors,
    [property: JsonPropertyName("outputValues")] IReadOnlyDictionary<string, JsonElement>? OutputValues)
{
    /// <summary>An output value (a Flow's output variable, an action's result field) read as <typeparamref name="T"/>; default if absent.</summary>
    public T? GetOutput<T>(string name)
        => OutputValues != null && OutputValues.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.Deserialize<T>(WebJson)
            : default;

    // Case-insensitive, as Apex-defined types and records are usually cased differently from C# properties.
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
}

/// <summary>Why an invocable action failed for one input.</summary>
public sealed record SalesforceActionError(
    [property: JsonPropertyName("statusCode")] string? StatusCode,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields = null);

/// <summary>Running Flows and Apex invocable methods.</summary>
public static class SalesforceActionExtensions
{
    /// <summary>
    /// Runs an autolaunched Flow once per input (its input variables by name; up to 200 inputs), e.g.
    /// <c>InvokeFlowAsync("Approve_Order", [new Dictionary&lt;string, object?&gt; { ["orderId"] = id }])</c>.
    /// Its output variables are in each result's <see cref="SalesforceActionResult.OutputValues"/>.
    /// </summary>
    public static Task<IReadOnlyList<SalesforceActionResult>> InvokeFlowAsync(
        this ISalesforceClient client,
        string flowApiName,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowApiName);
        return client.InvokeActionAsync("custom/flow/" + flowApiName, inputs, cancellationToken);
    }

    /// <summary>Runs an Apex class's <c>@InvocableMethod</c> once per input (up to 200 inputs).</summary>
    public static Task<IReadOnlyList<SalesforceActionResult>> InvokeApexActionAsync(
        this ISalesforceClient client,
        string className,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(className);
        return client.InvokeActionAsync("custom/apex/" + className, inputs, cancellationToken);
    }
}
