using System.Globalization;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>
/// How Salesforce would run a query (<c>query?explain=</c>): its candidate plans, cheapest first. Use it to see whether
/// a filter is selective (an index) or scans the object, e.g. before it times out on a large object.
/// </summary>
public sealed record SalesforceQueryExplanation(
    [property: JsonPropertyName("sourceQuery")] string? SourceQuery,
    IReadOnlyList<SalesforceQueryPlan>? Plans)
{
    /// <summary>The plans, cheapest first (none if Salesforce returned none).</summary>
    [JsonPropertyName("plans")]
    public IReadOnlyList<SalesforceQueryPlan> Plans { get; init; } = Plans ?? [];

    /// <summary>The plan Salesforce would choose: the cheapest.</summary>
    public SalesforceQueryPlan? Chosen => Plans.Count == 0 ? null : Plans[0];

    /// <summary>
    /// Whether the chosen plan uses an index (or another selective operation) rather than scanning the object, with a
    /// relative cost under 1 (above it, Salesforce considers the query non-selective).
    /// </summary>
    public bool IsSelective => Chosen is { LeadingOperationType: not "TableScan", RelativeCost: < 1 };

    public override string ToString()
        => string.Join(Environment.NewLine, Plans.Select((p, i) => (i == 0 ? "* " : "  ") + p));
}

/// <summary>One way to run a query, as Salesforce explains it.</summary>
public sealed record SalesforceQueryPlan
{
    [JsonPropertyName("leadingOperationType")]
    public required string LeadingOperationType { get; init; }

    [JsonPropertyName("relativeCost")]
    public double RelativeCost { get; init; }

    [JsonPropertyName("cardinality")]
    public long Cardinality { get; init; }

    [JsonPropertyName("sobjectCardinality")]
    public long ObjectCardinality { get; init; }

    [JsonPropertyName("sobjectType")]
    public string? ObjectName { get; init; }

    [JsonPropertyName("fields")]
    public IReadOnlyList<string>? Fields { get; init; }

    [JsonPropertyName("notes")]
    public IReadOnlyList<SalesforceQueryPlanNote>? Notes { get; init; }

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture,
            $"{LeadingOperationType}{(Fields is { Count: > 0 } ? $" ({string.Join(", ", Fields)})" : "")} on {ObjectName}: cost {RelativeCost:0.###}, "
            + $"~{Cardinality} of {ObjectCardinality} records")
           + string.Concat((Notes ?? []).Select(n => $"; {n}"));
}

/// <summary>Why Salesforce didn't use a filter or index (e.g. "Not considering filter for optimization because unindexed").</summary>
public sealed record SalesforceQueryPlanNote(
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("fields")] IReadOnlyList<string>? Fields,
    [property: JsonPropertyName("tableEnumOrId")] string? ObjectName)
{
    public override string ToString() => $"{Description} ({ObjectName}: {string.Join(", ", Fields ?? [])})";
}
