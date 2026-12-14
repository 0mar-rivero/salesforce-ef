using System.Globalization;
using System.Text.Json;

namespace Sussman.Salesforce.Rest;

/// <summary>A record the API user viewed recently (see <see cref="SalesforceRecentlyViewedExtensions.GetRecentlyViewedAsync"/>).</summary>
/// <param name="Id">The record's Id.</param>
/// <param name="Name">Its name, as Salesforce shows it.</param>
/// <param name="ObjectName">Its object, e.g. <c>Account</c>.</param>
/// <param name="LastViewedDate">When the user last viewed it.</param>
public sealed record SalesforceRecentlyViewed(string Id, string? Name, string ObjectName, DateTimeOffset LastViewedDate);

/// <summary>The API user's recently viewed records (the <c>RecentlyViewed</c> object, as Salesforce's recent items).</summary>
public static class SalesforceRecentlyViewedExtensions
{
    /// <summary>
    /// The records the API user viewed most recently, last viewed first: of <paramref name="objectName"/>, or of any object,
    /// up to <paramref name="limit"/> (Salesforce keeps about 200 per object). Records are "viewed" when a user opens them,
    /// or a query marks them (<c>FOR VIEW</c>).
    /// </summary>
    public static async Task<IReadOnlyList<SalesforceRecentlyViewed>> GetRecentlyViewedAsync(
        this ISalesforceClient client, string? objectName = null, int limit = 25, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 2000);
        if (objectName != null && (objectName.Length == 0 || !objectName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException($"'{objectName}' isn't an object's API name.", nameof(objectName));
        }

        var soql = RecentlyViewedQuery(objectName, limit);
        var result = await client.ExecuteSoqlAsync(soql, cancellationToken).ConfigureAwait(false);
        return result.Records
            .Where(r => Text(r, "Id") != null && Text(r, "LastViewedDate") != null)
            .Select(r => new SalesforceRecentlyViewed(
                Text(r, "Id")!,
                Text(r, "Name"),
                Text(r, "Type") ?? objectName ?? "",
                DateTimeOffset.Parse(Text(r, "LastViewedDate")!.Replace("+0000", "Z", StringComparison.Ordinal), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)))
            .ToList();
    }

    /// <summary>The query <see cref="GetRecentlyViewedAsync"/> runs (an in-memory org answers it too).</summary>
    internal static string RecentlyViewedQuery(string? objectName, int limit)
        => "SELECT Id, Name, Type, LastViewedDate FROM RecentlyViewed WHERE LastViewedDate != null"
           + (objectName != null ? $" AND Type = '{objectName}'" : "")
           + $" ORDER BY LastViewedDate DESC LIMIT {limit.ToString(CultureInfo.InvariantCulture)}";

    private static string? Text(JsonElement record, string name)
        => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
