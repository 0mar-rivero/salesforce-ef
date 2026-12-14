using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Rest;

/// <summary>A list view of an object (see <see cref="ISalesforceClient.GetListViewsAsync"/>).</summary>
/// <param name="Id">Its Id (<c>00B...</c>).</param>
/// <param name="DeveloperName">Its API name, e.g. <c>MyAccounts</c>.</param>
/// <param name="Label">Its name as users see it, e.g. "My Accounts".</param>
/// <param name="SoqlCompatible">Whether its definition is a SOQL query (Salesforce describes it as one); a few, e.g. on some standard objects, aren't.</param>
public sealed record SalesforceListView(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("developerName")] string DeveloperName,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("soqlCompatible")] bool SoqlCompatible = true);

/// <summary>A list view's definition (see <see cref="ISalesforceClient.DescribeListViewAsync"/>).</summary>
/// <param name="Id">The list view's Id.</param>
/// <param name="Query">
/// The SOQL query it runs, e.g. <c>SELECT Name, ... FROM Account USING SCOPE mine WHERE CreatedDate = THIS_WEEK ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST</c>.
/// </param>
/// <param name="Columns">Its columns, in order.</param>
/// <param name="Scope">Whose records it shows, e.g. <c>mine</c> or <c>everything</c>.</param>
public sealed record SalesforceListViewDescription(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("columns")] IReadOnlyList<SalesforceListViewColumn> Columns,
    [property: JsonPropertyName("scope")] string? Scope = null);

/// <summary>A column of a list view.</summary>
/// <param name="FieldNameOrPath">The field it shows, e.g. <c>Name</c> or <c>Owner.Alias</c>.</param>
/// <param name="Label">Its header.</param>
/// <param name="Hidden">Whether it's only queried (e.g. <c>Id</c>), not shown.</param>
/// <param name="Sortable">Whether users can sort by it.</param>
public sealed record SalesforceListViewColumn(
    [property: JsonPropertyName("fieldNameOrPath")] string FieldNameOrPath,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("hidden")] bool Hidden = false,
    [property: JsonPropertyName("sortable")] bool Sortable = false);
