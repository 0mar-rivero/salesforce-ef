using System.Reflection;

namespace Sussman.Salesforce.Tooling;

/// <summary>
/// The Apex helpers some features need, for what Salesforce's REST API doesn't have: lead conversion and record merges
/// (<c>SussmanRecordService</c>, an Apex REST resource at <c>/services/apexrest/sussman/v1/</c>).
/// </summary>
public static class SalesforceHelpers
{
    /// <summary>The Apex classes deployed, with their test (Salesforce requires its coverage in production orgs).</summary>
    public static IReadOnlyList<string> ApexClasses { get; } = ["SussmanRecordService", "SussmanRecordServiceTest"];

    /// <summary>
    /// Deploys (or updates) the helpers to the org, as the connection's user (who needs "Author Apex", or "Modify All
    /// Data"), running only their own test: <c>await tooling.DeploySussmanHelpersAsync()</c>, once per org (e.g. from a
    /// setup step). Returns the deployment's outcome (its failures, such as a failing test, included).
    /// </summary>
    /// <remarks>
    /// In production, deploy through your release process instead (the classes' source is in <see cref="Source"/>).
    /// </remarks>
    public static Task<SalesforceDeployResult> DeploySussmanHelpersAsync(
        this ISalesforceToolingClient tooling, SalesforceDeployOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        options ??= new SalesforceDeployOptions();
        if (options.TestLevel is null or "RunSpecifiedTests")
        {
            // The helper's test, besides any others asked for.
            options = options with { TestLevel = "RunSpecifiedTests", RunTests = (options.RunTests ?? []).Append(ApexClasses[1]).Distinct().ToList() };
        }

        var members = string.Concat(ApexClasses.Select(c => $"<members>{c}</members>"));
        var files = new Dictionary<string, string>
        {
            ["package.xml"] = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <Package xmlns="http://soap.sforce.com/2006/04/metadata">
                    <types>{members}<name>ApexClass</name></types>
                    <version>{ApiVersion}</version>
                </Package>
                """
        };
        foreach (var name in ApexClasses)
        {
            files[$"classes/{name}.cls"] = Source(name);
            files[$"classes/{name}.cls-meta.xml"] = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ApexClass xmlns="http://soap.sforce.com/2006/04/metadata">
                    <apiVersion>{ApiVersion}</apiVersion>
                    <status>Active</status>
                </ApexClass>
                """;
        }

        return tooling.DeployMetadataAsync(files, options, cancellationToken);
    }

    /// <summary>The Apex source of one of <see cref="ApexClasses"/>.</summary>
    public static string Source(string apexClass)
    {
        using var stream = typeof(SalesforceHelpers).Assembly.GetManifestResourceStream($"Sussman.Salesforce.Tooling.Helpers.{apexClass}.cls")
                           ?? throw new ArgumentException($"'{apexClass}' isn't one of the helpers' classes ({string.Join(", ", ApexClasses)}).", nameof(apexClass));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private const string ApiVersion = "62.0";
}
