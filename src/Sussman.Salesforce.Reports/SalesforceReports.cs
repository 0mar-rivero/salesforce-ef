using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce.Reports;

/// <summary>A report of the org (<c>analytics/reports</c>).</summary>
public sealed record SalesforceReportSummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string? Url = null);

/// <summary>A filter of a report run, e.g. <c>new("ACCOUNT.NAME", "startsWith", "Acme")</c>.</summary>
/// <param name="Column">The column's API name (<c>ACCOUNT.NAME</c>, <c>INDUSTRY</c>, <c>Account.Region__c</c>).</param>
/// <param name="Operator">
/// <c>equals</c>, <c>notEqual</c>, <c>lessThan</c>, <c>greaterThan</c>, <c>lessOrEqual</c>, <c>greaterOrEqual</c>,
/// <c>contains</c>, <c>notContain</c>, <c>startsWith</c>, <c>includes</c>, <c>excludes</c>, <c>within</c>.
/// </param>
/// <param name="Value">The value, as Salesforce reads it (comma-separated for several).</param>
public sealed record SalesforceReportFilter(
    [property: JsonPropertyName("column")] string Column,
    [property: JsonPropertyName("operator")] string Operator,
    [property: JsonPropertyName("value")] string Value);

/// <summary>How to run a report.</summary>
public sealed record SalesforceReportRunOptions
{
    /// <summary>Return the detail rows (up to 2,000), not only the groupings and aggregates.</summary>
    public bool IncludeDetails { get; init; } = true;

    /// <summary>Filters added to the report's own, for this run.</summary>
    public IReadOnlyList<SalesforceReportFilter> Filters { get; init; } = [];

    /// <summary>How the filters combine, e.g. <c>1 AND (2 OR 3)</c> (counting the report's own filters first).</summary>
    public string? BooleanFilter { get; init; }

    /// <summary>
    /// Run as an asynchronous instance and wait for it: for reports that take long (the synchronous run times out after
    /// a few minutes); the result is kept by Salesforce for 24 hours.
    /// </summary>
    public bool Asynchronous { get; init; }

    /// <summary>The first wait between checks of an asynchronous run (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for an asynchronous run.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>A column of a report's detail rows.</summary>
/// <param name="Name">Its API name, e.g. <c>ACCOUNT.NAME</c>.</param>
/// <param name="Label">Its label, e.g. <c>Account Name</c>.</param>
/// <param name="DataType"><c>string</c>, <c>picklist</c>, <c>currency</c>, <c>double</c>, <c>int</c>, <c>date</c>, <c>datetime</c>, <c>boolean</c>, ...</param>
/// <param name="Field">The field it shows, e.g. <c>Account.Name</c> (when it's a field).</param>
/// <param name="IsLookup">Whether it shows a record's name, with the record's Id as the cells' value.</param>
public sealed record SalesforceReportColumn(string Name, string? Label, string? DataType, string? Field, bool IsLookup = false);

/// <summary>A cell of a report: what's shown, and the value.</summary>
public sealed record SalesforceReportCell(string? Label, JsonElement Value)
{
    /// <summary>
    /// The value as <typeparamref name="T"/>: numbers, dates, booleans and text, currency amounts (their <c>amount</c>),
    /// and lookups (their Id) — default for an empty cell.
    /// </summary>
    public T? As<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>()
        => (T?)SalesforceReportValues.Convert(Value, typeof(T));
}

/// <summary>A detail row: a cell per column, in the columns' order.</summary>
public sealed record SalesforceReportRow(IReadOnlyList<SalesforceReportCell> Cells);

/// <summary>A group of a summary or matrix report (e.g. one industry), with its subgroups.</summary>
public sealed record SalesforceReportGrouping
{
    public required string Key { get; init; }

    public string? Label { get; init; }

    public JsonElement Value { get; init; }

    public IReadOnlyList<SalesforceReportCell> Aggregates { get; init; } = [];

    public IReadOnlyList<SalesforceReportRow> Rows { get; init; } = [];

    public IReadOnlyList<SalesforceReportGrouping> Groupings { get; init; } = [];
}

/// <summary>A matrix report's cell: its aggregates (by <see cref="SalesforceReportResult.AggregateNames"/>) and detail rows.</summary>
public sealed record SalesforceReportMatrixCell(IReadOnlyList<SalesforceReportCell> Aggregates, IReadOnlyList<SalesforceReportRow> Rows);

/// <summary>A report's format.</summary>
public enum SalesforceReportFormat
{
    /// <summary>Rows, no groups.</summary>
    Tabular,

    /// <summary>Rows grouped down.</summary>
    Summary,

    /// <summary>Groups down and across, with a cell for each pair.</summary>
    Matrix
}

/// <summary>A report's grouping: a column to group by.</summary>
/// <param name="Name">The column's API name, e.g. <c>INDUSTRY</c>.</param>
public sealed record SalesforceReportGroupingSpec([property: JsonPropertyName("name")] string Name)
{
    /// <summary><c>Asc</c> or <c>Desc</c>.</summary>
    [JsonPropertyName("sortOrder")]
    public string SortOrder { get; init; } = "Asc";

    /// <summary>For a date column: <c>Day</c>, <c>Week</c>, <c>Month</c>, <c>Quarter</c>, <c>Year</c>, ...; <c>None</c> otherwise.</summary>
    [JsonPropertyName("dateGranularity")]
    public string DateGranularity { get; init; } = "None";
}

/// <summary>
/// A new report's metadata for <see cref="ISalesforceReportsClient.CreateReportAsync(SalesforceReportMetadata, CancellationToken)"/>: what isn't set is left to
/// Salesforce's defaults. It's written for the API, not read back (describe a report for its metadata).
/// </summary>
/// <param name="Name">The report's name.</param>
/// <param name="ReportType">The report type's API name, e.g. <c>AccountList</c> or <c>Opportunity</c>.</param>
public sealed record SalesforceReportMetadata(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonIgnore] string ReportType)
{
    [JsonIgnore]
    public SalesforceReportFormat Format { get; init; } = SalesforceReportFormat.Tabular;

    // The API's shapes of Format and ReportType.
    [JsonInclude, JsonPropertyName("reportFormat")]
    internal string ReportFormatName => Format.ToString().ToUpperInvariant();

    [JsonInclude, JsonPropertyName("reportType")]
    internal IReadOnlyDictionary<string, string> ReportTypeReference => new Dictionary<string, string> { ["type"] = ReportType };

    /// <summary>
    /// The detail rows' columns, e.g. <c>ACCOUNT.NAME</c>. Left out, the report type's default columns, which mustn't
    /// include the columns grouped by: for a grouped report, give them (an empty list for none).
    /// </summary>
    [JsonPropertyName("detailColumns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DetailColumns { get; init; }

    [JsonPropertyName("groupingsDown"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SalesforceReportGroupingSpec>? GroupingsDown { get; init; }

    /// <summary>A matrix report's columns.</summary>
    [JsonPropertyName("groupingsAcross"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SalesforceReportGroupingSpec>? GroupingsAcross { get; init; }

    /// <summary>The aggregates, e.g. <c>RowCount</c>, <c>s!AMOUNT</c> (sum), <c>a!AMOUNT</c> (average).</summary>
    [JsonPropertyName("aggregates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Aggregates { get; init; }

    [JsonPropertyName("reportFilters"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SalesforceReportFilter>? Filters { get; init; }

    /// <summary>How the filters combine, e.g. <c>1 AND (2 OR 3)</c>.</summary>
    [JsonPropertyName("reportBooleanFilter"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BooleanFilter { get; init; }

    /// <summary>The folder to save it in (the user's private reports by default).</summary>
    [JsonPropertyName("folderId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FolderId { get; init; }

    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

/// <summary>The result of a report run.</summary>
public sealed class SalesforceReportResult
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    internal SalesforceReportResult(JsonElement body)
    {
        Raw = body;
        // A dashboard component's result may leave parts out.
        var metadata = Get(body, "reportMetadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : EmptyObject;
        var extended = Get(body, "reportExtendedMetadata", out var e) && e.ValueKind == JsonValueKind.Object ? e : EmptyObject;
        ReportId = Text(metadata, "id") ?? "";
        Name = Text(metadata, "name");

        var columnInfo = Get(extended, "detailColumnInfo", out var info) && info.ValueKind == JsonValueKind.Object ? info : default;
        Columns = (Get(metadata, "detailColumns", out var detail) && detail.ValueKind == JsonValueKind.Array ? detail.EnumerateArray() : default)
            .Select(c => c.GetString()!)
            .Select(c => columnInfo.ValueKind == JsonValueKind.Object && Get(columnInfo, c, out var column)
                ? new SalesforceReportColumn(c, Text(column, "label"), Text(column, "dataType"), Text(column, "entityColumnName"),
                    Get(column, "isLookup", out var lookup) && lookup.ValueKind == JsonValueKind.True)
                : new SalesforceReportColumn(c, null, null, null))
            .ToList();
        AggregateNames = (Get(metadata, "aggregates", out var aggregates) && aggregates.ValueKind == JsonValueKind.Array ? aggregates.EnumerateArray() : default)
            .Select(a => a.GetString()!).ToList();

        var factMap = Get(body, "factMap", out var facts) ? facts : default;
        HasExceededRowLimit = Get(body, "hasExceededTabularRowLimit", out var exceeded) && exceeded.ValueKind == JsonValueKind.True;
        AllRows = Get(body, "allData", out var all) && all.ValueKind == JsonValueKind.True;

        // Grand totals and rows are under T!T; a summary report's groups under 0!T, 1!T, ... (and 0_0!T for subgroups).
        Aggregates = Cells(factMap, "T!T", "aggregates");
        Groupings = Get(body, "groupingsDown", out var down) && Get(down, "groupings", out var groups)
            ? Groups(groups, factMap, key => key + "!T")
            : [];
        GroupingsAcross = Get(body, "groupingsAcross", out var across) && Get(across, "groupings", out var columns)
            ? Groups(columns, factMap, key => "T!" + key)
            : [];
        _factMap = factMap;

        if (GroupingsAcross.Count > 0)
        {
            // A matrix report's rows are only at its crossings (0!0, 0!1, ...): each group's are those of its crossings.
            var acrossLeaves = Leaves(GroupingsAcross).Select(g => g.Key).ToList();
            var downLeaves = Groupings.Count == 0 ? ["T"] : Leaves(Groupings).Select(g => g.Key).ToList();
            Groupings = WithRows(Groupings, key => acrossLeaves.SelectMany(a => ReadRows(factMap, key + "!" + a)));
            GroupingsAcross = WithRows(GroupingsAcross, key => downLeaves.SelectMany(d => ReadRows(factMap, d + "!" + key)));
            Rows = downLeaves.SelectMany(d => acrossLeaves.SelectMany(a => ReadRows(factMap, d + "!" + a))).ToList();
        }
        else
        {
            // A summary report's rows are under its innermost groups.
            Rows = Groupings.Count == 0 ? ReadRows(factMap, "T!T") : Leaves(Groupings).SelectMany(g => g.Rows).ToList();
        }
    }

    /// <summary>The groups with their rows: an innermost group's from <paramref name="rows"/>, an outer one's from its groups.</summary>
    private static List<SalesforceReportGrouping> WithRows(IEnumerable<SalesforceReportGrouping> groups, Func<string, IEnumerable<SalesforceReportRow>> rows)
        => groups.Select(g =>
        {
            if (g.Groupings.Count == 0)
            {
                return g with { Rows = rows(g.Key).ToList() };
            }

            var inner = WithRows(g.Groupings, rows);
            return g with { Groupings = inner, Rows = inner.SelectMany(i => i.Rows).ToList() };
        }).ToList();

    public string ReportId { get; }

    public string? Name { get; }

    /// <summary>The detail rows' columns.</summary>
    public IReadOnlyList<SalesforceReportColumn> Columns { get; }

    /// <summary>The aggregates' API names (<c>RowCount</c>, <c>s!SALES</c>, ...), in the order of their values.</summary>
    public IReadOnlyList<string> AggregateNames { get; }

    /// <summary>
    /// The detail rows (with <see cref="SalesforceReportRunOptions.IncludeDetails"/>; up to 2,000): a summary report's are
    /// its innermost groups' rows, in the groups' order.
    /// </summary>
    public IReadOnlyList<SalesforceReportRow> Rows { get; }

    /// <summary>The grand totals, by <see cref="AggregateNames"/>.</summary>
    public IReadOnlyList<SalesforceReportCell> Aggregates { get; }

    /// <summary>A summary or matrix report's groups down, with their aggregates and rows.</summary>
    public IReadOnlyList<SalesforceReportGrouping> Groupings { get; }

    /// <summary>A matrix report's groups across (its columns), with their totals.</summary>
    public IReadOnlyList<SalesforceReportGrouping> GroupingsAcross { get; }

    private readonly JsonElement _factMap;

    /// <summary>
    /// A matrix report's cell: the aggregates (and rows) of a group down and a group across, e.g. Energy accounts of type
    /// Prospect. A null group stands for the total, so <c>Cell(energy, null)</c> is Energy's row total and
    /// <c>Cell(null, null)</c> the grand total.
    /// </summary>
    public SalesforceReportMatrixCell Cell(SalesforceReportGrouping? down, SalesforceReportGrouping? across)
    {
        // Each from its own axis of this result: both are groupings, so they're easily swapped.
        if (down != null && !All(Groupings).Contains(down))
        {
            throw new ArgumentException($"The group '{down.Label}' isn't one of this report's groups down (Groupings).", nameof(down));
        }

        if (across != null && !All(GroupingsAcross).Contains(across))
        {
            throw new ArgumentException($"The group '{across.Label}' isn't one of this report's groups across (GroupingsAcross).", nameof(across));
        }

        var key = (down?.Key ?? "T") + "!" + (across?.Key ?? "T");
        if (!Get(_factMap, key, out _))
        {
            throw new KeyNotFoundException(
                $"The report's results have no cell '{key}'" + (GroupingsAcross.Count == 0 ? ": it isn't a matrix report (no groups across)." : "."));
        }

        return new SalesforceReportMatrixCell(Cells(_factMap, key, "aggregates"), ReadRows(_factMap, key));
    }

    private static IEnumerable<SalesforceReportGrouping> All(IEnumerable<SalesforceReportGrouping> groups)
        => groups.SelectMany(g => All(g.Groupings).Prepend(g));

    /// <summary>More detail rows matched than a run returns (2,000): narrow the filters, or use a SOQL or Bulk API query.</summary>
    public bool HasExceededRowLimit { get; }

    /// <summary>Whether every matching row was returned.</summary>
    public bool AllRows { get; }

    /// <summary>The run's JSON, for what isn't exposed above.</summary>
    public JsonElement Raw { get; }

    /// <summary>A column's cell in each row, by API name, field or label.</summary>
    public int ColumnIndex(string column)
    {
        var index = Columns.ToList().FindIndex(c => Matches(c, column));
        return index >= 0 ? index : throw new KeyNotFoundException($"The report has no column '{column}'. Its columns: {string.Join(", ", Columns.Select(c => c.Name))}.");
    }

    /// <summary>
    /// The detail rows as <typeparamref name="T"/>: each property gets the cell of the column it names with
    /// <see cref="SalesforceReportColumnAttribute"/>, or whose API name, field or label matches its name (ignoring case,
    /// spaces and punctuation: <c>AccountName</c> for <c>Account Name</c>). Properties without a column are left alone.
    /// A lookup column (a record's name, e.g. <c>Account Name</c>) gives a <see cref="string"/> property the name shown;
    /// its cells' <see cref="SalesforceReportCell.Value"/> is the record's Id.
    /// </summary>
    public IReadOnlyList<T> RowsAs<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>()
        where T : new()
    {
        var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .Select(p => (Property: p, Index: Columns.ToList().FindIndex(c =>
                p.GetCustomAttribute<SalesforceReportColumnAttribute>() is { } attribute ? Matches(c, attribute.Name) : Matches(c, p.Name))))
            .Where(p => p.Index >= 0)
            .ToList();

        return Rows.Select(row =>
        {
            var item = new T();
            foreach (var (property, index) in properties)
            {
                if (index >= row.Cells.Count)
                {
                    continue;
                }

                var cell = row.Cells[index];
                try
                {
                    property.SetValue(item, Columns[index].IsLookup && property.PropertyType == typeof(string)
                        ? cell.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : cell.Label
                        : SalesforceReportValues.Convert(cell.Value, property.PropertyType));
                }
                catch (Exception e) when (e is FormatException or InvalidOperationException or JsonException or OverflowException or ArgumentException
                                              or InvalidCastException or NotSupportedException)
                {
                    throw new InvalidOperationException(
                        $"The report's '{Columns[index].Name}' value '{cell.Label}' can't be read as {property.PropertyType.Name} ({typeof(T).Name}.{property.Name}).", e);
                }
            }

            return item;
        }).ToList();
    }

    private static bool Matches(SalesforceReportColumn column, string name)
        => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)
           || string.Equals(column.Field, name, StringComparison.OrdinalIgnoreCase)
           || Normalize(column.Label) == Normalize(name) && Normalize(name).Length > 0
           || Normalize(column.Field) == Normalize(name) && Normalize(name).Length > 0
           || Normalize(column.Name) == Normalize(name) && Normalize(name).Length > 0;

    private static string Normalize(string? name) => new((name ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>A property of an object; false for anything else (a part a result leaves null).</summary>
    private static bool Get(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    private static string? Text(JsonElement element, string name)
        => Get(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<SalesforceReportCell> Cells(JsonElement factMap, string key, string property)
        => factMap.ValueKind == JsonValueKind.Object && Get(factMap, key, out var fact) && Get(fact, property, out var cells)
           && cells.ValueKind == JsonValueKind.Array
            ? cells.EnumerateArray().Select(Cell).ToList()
            : [];

    private static List<SalesforceReportRow> ReadRows(JsonElement factMap, string key)
        => factMap.ValueKind == JsonValueKind.Object && Get(factMap, key, out var fact) && Get(fact, "rows", out var rows)
           && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray()
                .Select(r => new SalesforceReportRow(Get(r, "dataCells", out var cells) && cells.ValueKind == JsonValueKind.Array ? cells.EnumerateArray().Select(Cell).ToList() : []))
                .ToList()
            : [];

    /// <param name="factKey">A group's key in the fact map: <c>0!T</c> for a group down, <c>T!0</c> for one across.</param>
    private static List<SalesforceReportGrouping> Groups(JsonElement groupings, JsonElement factMap, Func<string, string> factKey)
        => groupings.ValueKind == JsonValueKind.Array
            ? groupings.EnumerateArray().Select(g =>
            {
                var key = Text(g, "key") ?? "";
                return new SalesforceReportGrouping
                {
                    Key = key,
                    Label = Text(g, "label"),
                    Value = Get(g, "value", out var value) ? value.Clone() : default,
                    Aggregates = Cells(factMap, factKey(key), "aggregates"),
                    Rows = ReadRows(factMap, factKey(key)),
                    Groupings = Get(g, "groupings", out var sub) ? Groups(sub, factMap, factKey) : []
                };
            }).ToList()
            : [];

    private static IEnumerable<SalesforceReportGrouping> Leaves(IEnumerable<SalesforceReportGrouping> groupings)
        => groupings.SelectMany(g => g.Groupings.Count == 0 ? [g] : Leaves(g.Groupings));

    private static SalesforceReportCell Cell(JsonElement cell)
        => new(Text(cell, "label"), Get(cell, "value", out var value) ? value.Clone() : default);
}

/// <summary>Maps a property of a row class to a report column (<see cref="SalesforceReportResult.RowsAs{T}"/>).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SalesforceReportColumnAttribute(string name) : Attribute
{
    /// <summary>The column's API name, field or label.</summary>
    public string Name { get; } = name;
}

/// <summary>Report cell values as .NET values.</summary>
internal static class SalesforceReportValues
{
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "A value type's default instance needs no constructor kept.")]
    public static object? Convert(JsonElement value, Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        object? Empty() => type.IsValueType && Nullable.GetUnderlyingType(type) == null ? Activator.CreateInstance(type) : null;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return Empty();
        }

        // Text is as written ("-" included); for other types, a blank or "-" is no value.
        if (target != typeof(string) && value.ValueKind == JsonValueKind.String && value.GetString() is "" or "-")
        {
            return Empty();
        }

        // Currency: {"amount": 12.5, "currency": "USD"}; lookups: their Id as the value.
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("amount", out var amount))
        {
            return Convert(amount, type);
        }

        if (target == typeof(string))
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (target == typeof(DateOnly))
            {
                return DateOnly.Parse(text[..Math.Min(10, text.Length)], CultureInfo.InvariantCulture);
            }

            if (target == typeof(DateTime))
            {
                return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;
            }

            if (target == typeof(DateTimeOffset))
            {
                return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            }

            if (target.IsEnum)
            {
                return Enum.Parse(target, text.Replace(" ", "").Replace("-", ""), ignoreCase: true);
            }

            if (target == typeof(bool))
            {
                return bool.Parse(text);
            }

            return System.Convert.ChangeType(text, target, CultureInfo.InvariantCulture);
        }

        // Other types (the app's own) from the clients' metadata, or by reflection where it's enabled.
        return value.Deserialize(SalesforceReportsClient.Read.GetTypeInfo(target));
    }
}

/// <summary>
/// The Reports and Dashboards API (<c>analytics/</c>): list, describe, create and run reports. Results have up to 2,000
/// detail rows; for more, query the data with SOQL or the Bulk API.
/// </summary>
/// <remarks>Implemented by this library. Minor versions may add members; mock it rather than implementing it.</remarks>
public interface ISalesforceReportsClient
{
    /// <summary>The reports the user recently viewed (the API's list).</summary>
    Task<IReadOnlyList<SalesforceReportSummary>> GetReportsAsync(CancellationToken cancellationToken = default);

    /// <summary>A report's metadata (columns, filters, groupings, report type), as JSON.</summary>
    Task<JsonElement> DescribeReportAsync(string reportId, CancellationToken cancellationToken = default);

    /// <summary>Runs a report (with <paramref name="options"/>' filters) and returns its rows, groupings and aggregates.</summary>
    Task<SalesforceReportResult> RunReportAsync(string reportId, SalesforceReportRunOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Creates a report and returns its Id.</summary>
    Task<string> CreateReportAsync(SalesforceReportMetadata reportMetadata, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a report from its <c>reportMetadata</c> as JSON (<c>name</c>, <c>reportFormat</c>, <c>reportType</c>,
    /// <c>detailColumns</c>, <c>groupingsDown</c>, <c>aggregates</c>, <c>reportFilters</c>, ...), sent as given, and returns
    /// its Id. What <see cref="DescribeReportAsync"/> returns can be passed whole: its <c>reportMetadata</c> is sent.
    /// </summary>
    Task<string> CreateReportAsync(JsonElement reportMetadata, CancellationToken cancellationToken = default);

    /// <summary>Deletes a report.</summary>
    Task DeleteReportAsync(string reportId, CancellationToken cancellationToken = default);

    /// <summary>The dashboards the user recently viewed (the API's list).</summary>
    Task<IReadOnlyList<SalesforceDashboardSummary>> GetDashboardsAsync(CancellationToken cancellationToken = default);

    /// <summary>A dashboard's metadata (components, layout, filters, running user), as JSON.</summary>
    Task<JsonElement> DescribeDashboardAsync(string dashboardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// A dashboard's components with their latest data (each a report result, or why it has none), as of its last
    /// refresh.
    /// </summary>
    Task<SalesforceDashboardResult> GetDashboardAsync(string dashboardId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes a dashboard (its components' reports run again) and, unless <paramref name="options"/> say not to
    /// wait, returns its data once every component finished refreshing.
    /// </summary>
    Task<SalesforceDashboardResult> RefreshDashboardAsync(
        string dashboardId, SalesforceDashboardRefreshOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Creates an empty dashboard in a dashboard folder and returns its Id.</summary>
    Task<string> CreateDashboardAsync(string name, string folderId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves changes to a dashboard: its name, description, or components (replacing the ones it has, laid out on a grid)
    /// and returns its metadata (without data: refresh it for that).
    /// </summary>
    Task<SalesforceDashboardResult> UpdateDashboardAsync(string dashboardId, SalesforceDashboardUpdate update, CancellationToken cancellationToken = default);

    /// <summary>Deletes a dashboard.</summary>
    Task DeleteDashboardAsync(string dashboardId, CancellationToken cancellationToken = default);
}

/// <summary><see cref="ISalesforceReportsClient"/> over the REST API's analytics resources.</summary>
public sealed partial class SalesforceReportsClient(HttpClient httpClient) : ISalesforceReportsClient
{
    /// <summary>The user requests act for (see <see cref="ISalesforceUserContext"/>); <c>null</c> for the configured user.</summary>
    public ISalesforceUserContext? UserContext { get; init; }

    // Source-generated metadata (trimmed and Native AOT apps); bodies as written (Analytics names are camelCase already).
    private static readonly JsonSerializerOptions AsWritten = SalesforceJson.Options(ReportsJsonContext.Default);
    internal static readonly JsonSerializerOptions Read = SalesforceJson.Options(ReportsJsonContext.Default, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [JsonSerializable(typeof(List<SalesforceReportSummary>))]
    [JsonSerializable(typeof(List<SalesforceDashboardSummary>))]
    [JsonSerializable(typeof(SalesforceReportMetadata))]
    [JsonSerializable(typeof(SalesforceReportFilter))]
    [JsonSerializable(typeof(IReadOnlyList<SalesforceReportFilter>))]
    [JsonSerializable(typeof(SalesforceReportGroupingSpec))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
    [JsonSerializable(typeof(Dictionary<string, int>))]
    [JsonSerializable(typeof(List<Dictionary<string, int>>))]
    [JsonSerializable(typeof(List<Dictionary<string, string>>))]
    [JsonSerializable(typeof(List<Dictionary<string, object?>>))]
    private sealed partial class ReportsJsonContext : JsonSerializerContext;

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool noRetry = false)
    {
        var result = await SendOrEmptyAsync(method, path, body, cancellationToken, noRetry).ConfigureAwait(false);
        return method == HttpMethod.Delete || method == HttpMethod.Get && path is "analytics/reports" or "analytics/dashboards"
                                           || result.ValueKind == JsonValueKind.Object
            ? result
            : throw new SalesforceException(
                $"Salesforce's response to {method} {path} was {(result.ValueKind == JsonValueKind.Undefined ? "empty" : "not a JSON object")}.");
    }

    private async Task<JsonElement> SendOrEmptyAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken, bool noRetry)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, AsWritten.GetTypeInfo(body.GetType()));
        }

        if (noRetry)
        {
            request.Options.Set(SalesforceRequestOptions.NoRetry, true);
        }

        using var response = await SalesforceHttp.SendAsync(httpClient, request, UserContext, sync: false, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        return SalesforceHttp.ParseJson(response, text);
    }

    public async Task<IReadOnlyList<SalesforceReportSummary>> GetReportsAsync(CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Get, "analytics/reports", null, cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.Array } list
            ? list.Deserialize(AsWritten.Info<List<SalesforceReportSummary>>()) ?? []
            : [];

    public Task<JsonElement> DescribeReportAsync(string reportId, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, $"analytics/reports/{SalesforceHttp.EscapeSegment(reportId)}/describe", null, cancellationToken);

    public async Task<SalesforceReportResult> RunReportAsync(string reportId, SalesforceReportRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SalesforceReportRunOptions();
        ArgumentNullException.ThrowIfNull(options.Filters, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
        var id = SalesforceHttp.EscapeSegment(reportId);
        var details = options.IncludeDetails ? "true" : "false";

        // Filters for this run: the report's metadata with them added.
        object? body = null;
        if (options.Filters.Count > 0 || options.BooleanFilter != null)
        {
            var describe = await DescribeReportAsync(reportId, cancellationToken).ConfigureAwait(false);
            var described = Metadata(describe)
                            ?? throw new SalesforceException($"Salesforce's description of report {reportId} has no reportMetadata.");
            var metadata = JsonSerializer.Deserialize(described.GetRawText(), AsWritten.Info<Dictionary<string, object?>>())!;
            var filters = described.TryGetProperty("reportFilters", out var existing) && existing.ValueKind == JsonValueKind.Array
                ? existing.EnumerateArray().Select(f => (object)f.Clone()).ToList()
                : [];
            var own = filters.Count;
            filters.AddRange(options.Filters);
            metadata["reportFilters"] = filters;
            if (options.BooleanFilter != null)
            {
                metadata["reportBooleanFilter"] = options.BooleanFilter;
            }
            else if (described.TryGetProperty("reportBooleanFilter", out var logic)
                     && logic.ValueKind == JsonValueKind.String && logic.GetString() is { Length: > 0 } existingLogic && options.Filters.Count > 0)
            {
                // The report's own logic, and this run's filters too.
                metadata["reportBooleanFilter"] = $"({existingLogic}) AND "
                                                  + string.Join(" AND ", Enumerable.Range(own + 1, options.Filters.Count));
            }

            body = new Dictionary<string, object?> { ["reportMetadata"] = metadata };
        }

        if (!options.Asynchronous)
        {
            // Running a report changes nothing, but a run is expensive: a POST (with filters) isn't resent, a GET may be.
            var run = await SendAsync(body == null ? HttpMethod.Get : HttpMethod.Post, $"analytics/reports/{id}?includeDetails={details}", body, cancellationToken)
                .ConfigureAwait(false);
            return new SalesforceReportResult(run);
        }

        var instance = await SendAsync(HttpMethod.Post, $"analytics/reports/{id}/instances?includeDetails={details}", body, cancellationToken, noRetry: true)
            .ConfigureAwait(false);
        var instanceId = instance.TryGetProperty("id", out var created) && created.ValueKind == JsonValueKind.String && created.GetString() is { Length: > 0 } newId
            ? newId
            : throw new SalesforceException($"Salesforce didn't return the Id of the asynchronous run of report {reportId}.");
        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        var delay = options.PollInterval;
        while (true)
        {
            var status = await SalesforceOperationTimeoutException.CheckAsync($"the asynchronous run {instanceId} of report {reportId}", instanceId,
                    () => SendAsync(HttpMethod.Get, $"analytics/reports/{id}/instances/{SalesforceHttp.EscapeSegment(instanceId)}", null, cancellationToken))
                .ConfigureAwait(false);
            var state = status.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (state == "Success")
            {
                return new SalesforceReportResult(status);
            }

            if (state == "Error")
            {
                throw new SalesforceException(
                    $"The asynchronous run {instanceId} of report {reportId} failed"
                    + (attributes.TryGetProperty("errorMessage", out var error) && error.GetString() is { } message ? $": {message}" : "."));
            }

            // The whole timeout is used: a last check at the deadline.
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new SalesforceOperationTimeoutException(
                    $"The asynchronous run {instanceId} of report {reportId} didn't finish within {options.Timeout}. It goes on in Salesforce.", instanceId);
            }

            await Task.Delay(delay < remaining ? delay : remaining, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.PollInterval.Ticks * 10));
        }
    }

    public Task<string> CreateReportAsync(SalesforceReportMetadata reportMetadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reportMetadata);
        return CreateReportCoreAsync(reportMetadata, cancellationToken);
    }

    public Task<string> CreateReportAsync(JsonElement reportMetadata, CancellationToken cancellationToken = default)
    {
        if (reportMetadata.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"A report's metadata is a JSON object, not {reportMetadata.ValueKind}.", nameof(reportMetadata));

        // A whole describe result: the metadata is one of its properties, next to the extended and report type metadata.
        return CreateReportCoreAsync(
            reportMetadata.TryGetProperty("reportMetadata", out var described) && described.ValueKind == JsonValueKind.Object ? described : reportMetadata,
            cancellationToken);
    }

    private async Task<string> CreateReportCoreAsync(object reportMetadata, CancellationToken cancellationToken)
    {
        var created = await SendAsync(HttpMethod.Post, "analytics/reports", new Dictionary<string, object> { ["reportMetadata"] = reportMetadata }, cancellationToken)
            .ConfigureAwait(false);
        return Metadata(created) is { } metadata && metadata.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()!
            : throw new SalesforceException("Salesforce didn't return the new report's Id.");
    }

    private static JsonElement? Metadata(JsonElement report)
        => report.TryGetProperty("reportMetadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object ? metadata : null;

    public async Task DeleteReportAsync(string reportId, CancellationToken cancellationToken = default)
        => await SendAsync(HttpMethod.Delete, $"analytics/reports/{SalesforceHttp.EscapeSegment(reportId)}", null, cancellationToken).ConfigureAwait(false);
}

