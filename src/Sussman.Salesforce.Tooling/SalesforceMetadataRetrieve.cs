using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Sussman.Salesforce.Tooling;

/// <summary>
/// A metadata component to retrieve: its Metadata API type and name, e.g. <c>("ApexClass", "OrderService")</c>,
/// <c>("CustomObject", "Account")</c> or <c>("CustomField", "Account.Region__c")</c>. <c>*</c> as the name retrieves
/// every component of the type (for most types).
/// </summary>
public sealed record SalesforceMetadataComponent(string Type, string Name);

/// <summary>How <see cref="ISalesforceToolingClient.RetrieveMetadataAsync"/> waits for the retrieve.</summary>
public sealed record SalesforceRetrieveOptions
{
    /// <summary>How long to wait between status checks at first (it backs off, up to 10 times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the retrieve before giving up.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>A retrieved file, e.g. <c>classes/OrderService.cls</c> and its <c>classes/OrderService.cls-meta.xml</c>.</summary>
/// <param name="Path">Its path in the retrieved package, e.g. <c>objects/Account.object</c> (as in a project's source).</param>
/// <param name="Type">The component's type, e.g. <c>ApexClass</c>; <c>null</c> for a file Salesforce doesn't list (a <c>-meta.xml</c>).</param>
/// <param name="FullName">The component's name, e.g. <c>OrderService</c>; <c>null</c> when <paramref name="Type"/> is.</param>
/// <param name="Content">The file's bytes.</param>
public sealed record SalesforceRetrievedFile(string Path, string? Type, string? FullName, byte[] Content)
{
    /// <summary>The file's content as text (UTF-8): source and XML files are.</summary>
    public string Text => Encoding.UTF8.GetString(Content);
}

/// <summary>A finished retrieve.</summary>
/// <param name="Id">The retrieve's Id.</param>
/// <param name="Files">The files retrieved, with the package's <c>package.xml</c>.</param>
/// <param name="Problems">Components that weren't retrieved, with Salesforce's reason (e.g. one that doesn't exist).</param>
public sealed record SalesforceRetrieveResult(string Id, IReadOnlyList<SalesforceRetrievedFile> Files, IReadOnlyList<string> Problems)
{
    /// <summary>The retrieved file at <paramref name="path"/> (e.g. <c>classes/OrderService.cls</c>), or <c>null</c>.</summary>
    public SalesforceRetrievedFile? this[string path] => Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
}

public sealed partial class SalesforceToolingClient
{
    private static readonly XNamespace Metadata = "http://soap.sforce.com/2006/04/metadata";

    /// <summary>The API version of the Metadata API's SOAP endpoint (the connection's, by default from its base address).</summary>
    internal string? ApiVersion { get; init; }

    public async Task<SalesforceRetrieveResult> RetrieveMetadataAsync(
        IReadOnlyList<SalesforceMetadataComponent> components, SalesforceRetrieveOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Count == 0)
        {
            throw new ArgumentException("Name at least one component to retrieve.", nameof(components));
        }

        foreach (var component in components)
        {
            if (component == null || string.IsNullOrWhiteSpace(component.Type) || string.IsNullOrWhiteSpace(component.Name))
            {
                throw new ArgumentException("Each component needs a type and a name (e.g. new(\"ApexClass\", \"OrderService\")).", nameof(components));
            }
        }

        options ??= new SalesforceRetrieveOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));
        var tokens = Tokens ?? throw new InvalidOperationException(
            "Retrieving metadata goes through the Metadata API's SOAP endpoint, which needs the connection's tokens: register the client with services.AddSalesforce().AddToolingClient(), or set Tokens.");
        var version = ApiVersion ?? VersionFromBaseAddress()
                      ?? throw new InvalidOperationException("The API version isn't known: set the connection's ApiVersion (e.g. \"67.0\").");
        var path = $"/services/Soap/m/{version}";

        // One package of the components by type, its paths as in a project's source (singlePackage).
        var package = new XElement(Metadata + "unpackaged",
            components.GroupBy(c => c.Type, StringComparer.Ordinal).Select(type => new XElement(Metadata + "types",
                type.Select(c => c.Name).Distinct(StringComparer.Ordinal).Select(name => new XElement(Metadata + "members", name)),
                new XElement(Metadata + "name", type.Key))),
            new XElement(Metadata + "version", version));
        var started = await SalesforceSoap.CallAsync(_httpClient, tokens, UserContext, path, Metadata,
            new XElement(Metadata + "retrieve", new XElement(Metadata + "retrieveRequest",
                new XElement(Metadata + "apiVersion", version),
                new XElement(Metadata + "singlePackage", "true"),
                package)),
            cancellationToken, namespaces: [new XAttribute(XNamespace.Xmlns + "met", Metadata.NamespaceName)]).ConfigureAwait(false);
        var id = started.Element(Metadata + "result")?.Element(Metadata + "id")?.Value
                 ?? throw new SalesforceException("Salesforce didn't return the retrieve's Id.");

        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        var wait = options.PollInterval;
        var failedChecks = 0;
        try
        {
            while (true)
            {
                XElement? status = null;
                try
                {
                    status = (await SalesforceOperationTimeoutException.CheckAsync($"retrieve {id}", id, () => SalesforceSoap.CallAsync(_httpClient, tokens, UserContext, path, Metadata,
                            new XElement(Metadata + "checkRetrieveStatus", new XElement(Metadata + "asyncProcessId", id), new XElement(Metadata + "includeZip", "true")),
                            cancellationToken, namespaces: [new XAttribute(XNamespace.Xmlns + "met", Metadata.NamespaceName)])).ConfigureAwait(false))
                        .Element(Metadata + "result") ?? throw new SalesforceException($"Salesforce returned no status for retrieve {id}.");
                    failedChecks = 0;
                }
                catch (Exception e) when (IsTransient(e, cancellationToken) && ++failedChecks < 3)
                {
                    // A status check is a read (a SOAP POST, so the pipeline doesn't retry it): checked again at the next poll.
                }

                if (status != null)
                {
                    var state = status.Element(Metadata + "status")?.Value;
                    if (state == "Succeeded")
                    {
                        try
                        {
                            return Retrieved(id, status);
                        }
                        catch (Exception e) when (e is FormatException or InvalidDataException)
                        {
                            throw new SalesforceException($"The files of retrieve {id} couldn't be read: {e.Message}", e);
                        }
                    }

                    // Failed, or done in any other state (canceled): not a retrieve of nothing.
                    if (state == "Failed" || status.Element(Metadata + "done")?.Value == "true")
                    {
                        throw new SalesforceException(
                            $"Retrieve {id} {(state == "Failed" ? "failed" : $"ended as {state ?? "unknown"}")}: {SalesforceMessages.Sentence(status.Element(Metadata + "errorMessage")?.Value ?? "Salesforce gave no reason")}");
                    }
                }

                // Waits until the deadline at most, and gives up only once it has passed.
                var left = deadline - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    throw new SalesforceOperationTimeoutException(
                        $"Retrieve {id} didn't finish in {options.Timeout} (it keeps running in Salesforce).", id);
                }

                await Task.Delay(wait < left ? wait : left, cancellationToken).ConfigureAwait(false);
                wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, options.PollInterval.Ticks * 10));
            }
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException($"Waiting for retrieve {id} was cancelled (it keeps running in Salesforce).", e, cancellationToken);
        }
    }

    // A failure of the request, not an answer: a network error, an attempt timing out, a server error that isn't a SOAP fault.
    private static bool IsTransient(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        SalesforceApiException api => (int?)api.StatusCode >= 500 && SalesforceSoap.Fault(api.RawBody) == null,
        HttpRequestException or TimeoutException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false
    };

    private static SalesforceRetrieveResult Retrieved(string id, XElement status)
    {
        // Salesforce lists each component's file (type and name); a -meta.xml beside it isn't listed.
        var listed = status.Elements(Metadata + "fileProperties")
            .Select(p => (Path: p.Element(Metadata + "fileName")?.Value, Type: p.Element(Metadata + "type")?.Value, Name: p.Element(Metadata + "fullName")?.Value))
            .Where(p => p.Path != null)
            .GroupBy(p => p.Path!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // A message without a problem says nothing; one without a file is the problem alone.
        var problems = status.Elements(Metadata + "messages")
            .Select(m => (File: m.Element(Metadata + "fileName")?.Value, Problem: m.Element(Metadata + "problem")?.Value))
            .Where(m => !string.IsNullOrWhiteSpace(m.Problem))
            .Select(m => string.IsNullOrWhiteSpace(m.File) ? m.Problem! : $"{m.File}: {m.Problem}")
            .ToList();

        var files = new List<SalesforceRetrievedFile>();
        if (status.Element(Metadata + "zipFile")?.Value is { Length: > 0 } zip)
        {
            using var archive = new ZipArchive(new MemoryStream(Convert.FromBase64String(zip)), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var content = new MemoryStream();
                using (var stream = entry.Open())
                {
                    stream.CopyTo(content);
                }

                var known = listed.TryGetValue(entry.FullName, out var file);
                files.Add(new SalesforceRetrievedFile(entry.FullName, known ? file.Type : null, known ? file.Name : null, content.ToArray()));
            }
        }

        return new SalesforceRetrieveResult(id, files, problems);
    }

    private string? VersionFromBaseAddress()
    {
        // .../services/data/v67.0/
        var segment = _httpClient.BaseAddress?.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return segment is { Length: > 1 } && segment[0] == 'v' && decimal.TryParse(segment[1..], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
            ? segment[1..]
            : null;
    }
}
