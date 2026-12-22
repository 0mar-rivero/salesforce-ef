using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Design;

const string Usage = """
    Usage: salesforce-ef scaffold --objects <Account,Contact,...> [options]
           salesforce-ef scaffold --all-custom [--objects <...>] [options]

    Generates entity classes and a DbContext from the org's metadata. Regenerating replaces the files that are still
    as generated. If one was edited, it is listed and nothing is written: pass --merge, --force or --keep-edited.

    Options:
      --objects <names>        Comma-separated API names of the objects to scaffold. Patterns match the org's objects
                               (* any characters, ? one: "Billing_*__c"); a leading ! excludes ("!*__Share").
      --all-custom             Also scaffold every custom object (__c) of the org, except custom settings.
      --flat-addresses         Map compound addresses as their fields (BillingStreet, ...) instead of an Address type.
      --address-type <name>    Name of the generated address type (default: Address).
      --data-annotations       Map names and generated values with attributes on the classes where possible.
      --api-names              Name classes and properties after the API names (Due_Date__c) instead of C# names.
      --no-pluralize           Name the context's sets after their classes (Account), not in the plural.
      --output <dir>           Output directory (default: current directory).
      --namespace <name>       Namespace of the generated code (default: SalesforceModels).
      --context <name>         DbContext class name (default: SalesforceContext).
      --enums                  Generate enums for picklists ([Flags] for multi-select).
      --record-types           Generate a derived class for each record type.
      --no-concurrency         Don't use LastModifiedDate as a concurrency token.
      --force                  Also overwrite files that were edited, or that weren't generated.
      --merge                  Merge the new code into edited files: add new types, members and their configuration,
                               keep the files' own code (members no longer generated are listed, not removed).
      --keep-edited            Write the other files when some are kept (the code may not compile until merged).
      --domain <url>           My Domain URL, e.g. https://acme.my.salesforce.com
      --client-id <id>         Connected app consumer key.
      --username <user>        Use the JWT bearer flow as this user (with --private-key-file).
      --private-key-file <p>   PEM private key for the JWT bearer flow.
      --api-version <v>        API version (default: 67.0).

    Connection settings can also come from environment variables, which is the only way to pass the client secret:
      SALESFORCE_DOMAIN_URL, SALESFORCE_CLIENT_ID, SALESFORCE_CLIENT_SECRET (client credentials flow),
      SALESFORCE_JWT_USERNAME, SALESFORCE_JWT_PRIVATE_KEY_FILE (JWT bearer flow), SALESFORCE_API_VERSION.
    """;

if (args is not ["scaffold", .. var rest])
{
    Console.WriteLine(Usage);
    return args is [] or ["--help" or "-h"] ? 0 : 1;
}

var flags = new HashSet<string>(StringComparer.Ordinal);
var values = new Dictionary<string, string>(StringComparer.Ordinal);
string[] flagNames = ["--enums", "--record-types", "--no-concurrency", "--force", "--all-custom", "--flat-addresses", "--keep-edited", "--merge", "--data-annotations", "--api-names", "--no-pluralize"];
string[] valueNames = ["--address-type", "--objects", "--output", "--namespace", "--context", "--domain", "--client-id", "--username", "--private-key-file", "--api-version"];
for (var i = 0; i < rest.Length; i++)
{
    if (flagNames.Contains(rest[i]))
    {
        flags.Add(rest[i]);
    }
    else if (valueNames.Contains(rest[i]) && i + 1 < rest.Length)
    {
        values[rest[i]] = rest[++i];
    }
    else if (rest[i] is "--help" or "-h")
    {
        Console.WriteLine(Usage);
        return 0;
    }
    else
    {
        Console.Error.WriteLine($"Unknown or incomplete option '{rest[i]}'.");
        Console.Error.WriteLine(Usage);
        return 1;
    }
}

string? Setting(string option, string variable)
    => values.GetValueOrDefault(option) ?? (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null);

var objects = values.GetValueOrDefault("--objects")?
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
var domain = Setting("--domain", "SALESFORCE_DOMAIN_URL");
var clientId = Setting("--client-id", "SALESFORCE_CLIENT_ID");
var username = Setting("--username", "SALESFORCE_JWT_USERNAME");
var privateKeyFile = Setting("--private-key-file", "SALESFORCE_JWT_PRIVATE_KEY_FILE");
var clientSecret = Environment.GetEnvironmentVariable("SALESFORCE_CLIENT_SECRET");

var missing = new List<string>();
if (objects.Length == 0 && !flags.Contains("--all-custom")) missing.Add("--objects (or --all-custom)");
if (domain == null) missing.Add("--domain (or SALESFORCE_DOMAIN_URL)");
if (clientId == null) missing.Add("--client-id (or SALESFORCE_CLIENT_ID)");
if (username == null && clientSecret == null) missing.Add("SALESFORCE_CLIENT_SECRET, or --username and --private-key-file");
if (username != null && privateKeyFile == null) missing.Add("--private-key-file (or SALESFORCE_JWT_PRIVATE_KEY_FILE)");
if (missing.Count > 0)
{
    Console.Error.WriteLine("Missing: " + string.Join(", ", missing) + ".");
    return 1;
}

var output = Path.GetFullPath(values.GetValueOrDefault("--output") ?? ".");
var options = new SalesforceScaffoldingOptions
{
    Objects = objects,
    Namespace = values.GetValueOrDefault("--namespace") ?? "SalesforceModels",
    ContextName = values.GetValueOrDefault("--context") ?? "SalesforceContext",
    PicklistsAsEnums = flags.Contains("--enums"),
    RecordTypes = flags.Contains("--record-types"),
    ConcurrencyTokens = !flags.Contains("--no-concurrency"),
    AllCustomObjects = flags.Contains("--all-custom"),
    FlattenAddresses = flags.Contains("--flat-addresses"),
    AddressTypeName = values.GetValueOrDefault("--address-type") ?? "Address",
    UseDataAnnotations = flags.Contains("--data-annotations"),
    UseApiNames = flags.Contains("--api-names"),
    PluralizeSets = !flags.Contains("--no-pluralize")
};

var services = new ServiceCollection();
services.AddSalesforceClient(config =>
{
    config.DomainUrl = domain!;
    if (Setting("--api-version", "SALESFORCE_API_VERSION") is { } apiVersion)
    {
        config.ApiVersion = apiVersion;
    }

    config.Authentication = username != null
        ? new SalesforceAuthenticationConfig
        {
            Flow = SalesforceAuthenticationFlow.JwtBearer, ClientId = clientId, Username = username, PrivateKeyFile = privateKeyFile
        }
        : new SalesforceAuthenticationConfig
        {
            Flow = SalesforceAuthenticationFlow.ClientCredentials, ClientId = clientId, ClientSecret = clientSecret
        };
});

await using var provider = services.BuildServiceProvider();

IReadOnlyList<SalesforceScaffoldedFile> files;
try
{
    files = await new SalesforceScaffolder(provider.GetRequiredService<ISalesforceClient>()).ScaffoldAsync(options);
}
catch (Exception e) when (e is not OutOfMemoryException)
{
    // Bad URLs, unreadable keys, network errors, timeouts...: a message, not a stack trace.
    Console.Error.WriteLine($"Scaffolding failed ({e.GetType().Name}): {e.Message}");
    return 1;
}

IReadOnlyList<ScaffoldedFileResult> results;
try
{
    results = await SalesforceScaffoldedFiles.WriteWithDetailsAsync(
        files, output, flags.Contains("--force"), flags.Contains("--keep-edited"), flags.Contains("--merge"), CancellationToken.None);
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Writing the files failed ({e.GetType().Name}): {e.Message}");
    return 1;
}

foreach (var (path, outcome, added, notRegenerated) in results)
{
    Console.WriteLine(outcome switch
    {
        ScaffoldedFileOutcome.Merged => $"Merged {path}: added {string.Join(", ", added)}",
        ScaffoldedFileOutcome.Written => $"Wrote {path}",
        ScaffoldedFileOutcome.Unchanged => $"Unchanged {path}",
        ScaffoldedFileOutcome.SkippedEdited => flags.Contains("--merge")
            ? $"Kept {path}: edited since it was generated, and doesn't parse to merge into (--force overwrites it)"
            : $"Kept {path}: edited since it was generated (--merge merges the new code into it, --force overwrites it)",
        ScaffoldedFileOutcome.SkippedNotGenerated => $"Kept {path}: not generated by salesforce-ef (--force overwrites it)",
        ScaffoldedFileOutcome.NotWritten => $"Not written {path}: other files were kept",
        _ => $"Stale {path}: generated earlier, not by this run (delete it if its object is gone)"
    });
    if (notRegenerated.Count > 0 && outcome is ScaffoldedFileOutcome.Merged or ScaffoldedFileOutcome.Unchanged)
    {
        Console.WriteLine($"  Not in the new code, kept (remove them if their fields are gone): {string.Join(", ", notRegenerated)}");
    }
}

var skipped = results.Count(r => r.Outcome is ScaffoldedFileOutcome.SkippedEdited or ScaffoldedFileOutcome.SkippedNotGenerated);
if (skipped > 0)
{
    Console.Error.WriteLine(flags.Contains("--keep-edited")
        ? $"{skipped} file(s) kept as they are; the generated code may not compile until they're merged or regenerated with --force."
        : flags.Contains("--merge")
            ? $"{skipped} file(s) couldn't be merged (they don't parse, or weren't generated), so nothing was written: --force overwrites them, --keep-edited writes the other files."
            : $"{skipped} file(s) would be overwritten, so nothing was written: --merge merges the new code into them, --force overwrites them, --keep-edited writes the other files.");
}

Console.WriteLine($"""

    Register the context with:
      services.AddSalesforce().AddRestClient();
      services.AddDbContext<{options.ContextName}>(o => o.UseSalesforce());
    Customize the model in a partial class's OnModelCreatingPartial, so regenerating doesn't overwrite your changes.
    """);
return skipped > 0 ? 2 : 0;
