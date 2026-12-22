using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sussman.Salesforce.Tooling;

/// <summary>Options of a Metadata API deployment.</summary>
public sealed record SalesforceDeployOptions
{
    /// <summary>Validate only: nothing is saved.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>Undo everything if a component fails (required in production).</summary>
    public bool RollbackOnError { get; init; } = true;

    /// <summary>Which tests run: <c>NoTestRun</c>, <c>RunLocalTests</c>, <c>RunSpecifiedTests</c>, ... (null: Salesforce's default).</summary>
    public string? TestLevel { get; init; }

    /// <summary>The test classes to run with <c>RunSpecifiedTests</c>.</summary>
    public IReadOnlyList<string>? RunTests { get; init; }

    /// <summary>The first wait between checks of the deployment (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the deployment before giving up (it keeps running in Salesforce).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>The outcome of a Metadata API deployment.</summary>
public sealed record SalesforceDeployResult(string Id, string Status, IReadOnlyList<SalesforceDeployFailure> Failures)
{
    public bool IsSuccess => Status == "Succeeded";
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
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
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

        if (options.RunTests is { Count: > 0 } runTests)
        {
            deployOptions["runTests"] = runTests.ToList();
        }

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["deployOptions"] = deployOptions }, SalesforceToolingClient.AsWritten.Info<Dictionary<string, object?>>()),
            Encoding.UTF8, "application/json"), "json");
        var file = new ByteArrayContent(zipStream.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "deploy.zip");

        var started = await tooling.SendDataAsync(HttpMethod.Post, "metadata/deployRequest", content, cancellationToken).ConfigureAwait(false);
        var id = started is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("id", out var idElement) && idElement.GetString() is { } startedId
            ? startedId
            : throw new SalesforceException("Salesforce didn't return the deployment's Id.");

        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        var delay = options.PollInterval;
        while (true)
        {
            var status = await SalesforceOperationTimeoutException.CheckAsync($"deployment {id}", id, () => tooling.SendDataAsync(
                HttpMethod.Get, $"metadata/deployRequest/{Uri.EscapeDataString(id)}?includeDetails=true", cancellationToken: cancellationToken)).ConfigureAwait(false);
            if (status is not { ValueKind: JsonValueKind.Object } statusBody || !statusBody.TryGetProperty("deployResult", out var result)
                || !result.TryGetProperty("status", out var stateElement))
            {
                throw new SalesforceException($"Received a status for deployment {id} without deployResult.status.");
            }

            var state = stateElement.GetString() ?? "";
            if (state is "Succeeded" or "SucceededPartial" or "Failed" or "Canceled")
            {
                var failures = result.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                               && details.TryGetProperty("componentFailures", out var componentFailures) && componentFailures.ValueKind == JsonValueKind.Array
                    ? componentFailures.Deserialize(SalesforceToolingClient.AsWritten.Info<List<SalesforceDeployFailure>>()) ?? []
                    : [];
                // Apex test failures and coverage warnings (with a test level) fail a deployment too.
                if (result.TryGetProperty("details", out var testDetails) && testDetails.ValueKind == JsonValueKind.Object
                    && testDetails.TryGetProperty("runTestResult", out var tests) && tests.ValueKind == JsonValueKind.Object)
                {
                    if (tests.TryGetProperty("failures", out var testFailures) && testFailures.ValueKind == JsonValueKind.Array)
                    {
                        failures.AddRange(testFailures.EnumerateArray().Select(f => new SalesforceDeployFailure(
                            "ApexTest", $"{Text(f, "name")}.{Text(f, "methodName")}", Text(f, "message"))));
                    }

                    if (tests.TryGetProperty("codeCoverageWarnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array)
                    {
                        failures.AddRange(warnings.EnumerateArray().Select(w => new SalesforceDeployFailure("CodeCoverage", Text(w, "name"), Text(w, "message"))));
                    }
                }

                if (failures.Count == 0 && state != "Succeeded" && result.TryGetProperty("errorMessage", out var error) && error.GetString() is { } message)
                {
                    failures.Add(new SalesforceDeployFailure(null, null, message));
                }

                return new SalesforceDeployResult(id, state, failures);
            }

            // Waits until the deadline at most, and gives up only once it has passed.
            var left = deadline - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                throw new SalesforceOperationTimeoutException(
                    $"Deployment {id} didn't finish within {options.Timeout}. It keeps running; check it in Setup > Deployment Status.", id);
            }

            await Task.Delay(delay < left ? delay : left, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, options.PollInterval.Ticks * 10));
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
