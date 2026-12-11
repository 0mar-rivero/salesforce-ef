using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Salesforce.Tooling;

/// <summary>Options of a Metadata API deployment.</summary>
public sealed record SalesforceDeployOptions
{
    /// <summary>Validate only: nothing is saved.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>Undo everything if a component fails (required in production).</summary>
    public bool RollbackOnError { get; init; } = true;

    /// <summary>Which tests run: <c>NoTestRun</c>, <c>RunLocalTests</c>, ... (null: Salesforce's default).</summary>
    public string? TestLevel { get; init; }

    /// <summary>The first wait between checks of the deployment (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the deployment before giving up (it keeps running in Salesforce).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>The outcome of a Metadata API deployment.</summary>
public sealed record SalesforceDeployResult(string Id, string Status, IReadOnlyList<SalesforceDeployFailure> Failures)
{
    public bool Success => Status == "Succeeded";
}

/// <summary>A component that failed to deploy.</summary>
public sealed record SalesforceDeployFailure(
    [property: JsonPropertyName("componentType")] string? ComponentType,
    [property: JsonPropertyName("fullName")] string? FullName,
    [property: JsonPropertyName("problem")] string? Problem);

/// <summary>Metadata API deployments (<c>metadata/deployRequest</c>), for what the Tooling API can't create (objects, Platform Events).</summary>
public static class SalesforceMetadataDeployExtensions
{
    /// <summary>
    /// Deploys metadata in source (Metadata API) format and waits for it: <paramref name="files"/> maps paths
    /// (<c>package.xml</c>, <c>objects/Order_Shipped__e.object</c>, ...) to their XML. Returns the outcome, with the
    /// components that failed; a deployment that can't start throws.
    /// </summary>
    public static async Task<SalesforceDeployResult> DeployMetadataAsync(
        this ISalesforceToolingClient tooling,
        IReadOnlyDictionary<string, string> files,
        SalesforceDeployOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        ArgumentNullException.ThrowIfNull(files);
        if (!files.Keys.Any(k => string.Equals(k, "package.xml", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("A deployment needs a package.xml listing its components.", nameof(files));
        }

        options ??= new SalesforceDeployOptions();
        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                await using var entry = zip.CreateEntry(path.Replace('\\', '/'), CompressionLevel.Optimal).Open();
                await entry.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
            }
        }

        var deployOptions = new Dictionary<string, object?>
        {
            ["singlePackage"] = true,
            ["checkOnly"] = options.CheckOnly,
            ["rollbackOnError"] = options.RollbackOnError
        };
        if (options.TestLevel != null)
        {
            deployOptions["testLevel"] = options.TestLevel;
        }

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(JsonSerializer.Serialize(new { deployOptions }), Encoding.UTF8, "application/json"), "json");
        var file = new ByteArrayContent(zipStream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "deploy.zip");

        var started = await tooling.SendDataAsync(HttpMethod.Post, "metadata/deployRequest", content, cancellationToken).ConfigureAwait(false);
        var id = started?.GetProperty("id").GetString() ?? throw new InvalidOperationException("Salesforce didn't return the deployment's Id.");

        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        var delay = options.PollInterval;
        while (true)
        {
            var status = await tooling.SendDataAsync(HttpMethod.Get, $"metadata/deployRequest/{Uri.EscapeDataString(id)}?includeDetails=true", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var result = status?.GetProperty("deployResult") ?? throw new InvalidOperationException($"Received an empty status for deployment {id}.");
            var state = result.GetProperty("status").GetString() ?? "";
            if (state is "Succeeded" or "SucceededPartial" or "Failed" or "Canceled")
            {
                var failures = result.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                               && details.TryGetProperty("componentFailures", out var componentFailures) && componentFailures.ValueKind == JsonValueKind.Array
                    ? componentFailures.Deserialize<List<SalesforceDeployFailure>>() ?? []
                    : [];
                if (failures.Count == 0 && state != "Succeeded" && result.TryGetProperty("errorMessage", out var error) && error.GetString() is { } message)
                {
                    failures.Add(new SalesforceDeployFailure(null, null, message));
                }

                return new SalesforceDeployResult(id, state, failures);
            }

            if (DateTimeOffset.UtcNow + delay > deadline)
            {
                throw new TimeoutException($"Deployment {id} didn't finish within {options.Timeout}. It keeps running; check it in Setup > Deployment Status.");
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.PollInterval.Ticks * 10));
        }
    }
}
