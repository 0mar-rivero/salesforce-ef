using Microsoft.Extensions.DependencyInjection;
using Salesforce.Client;
using Salesforce.Client.Configuration;
using Salesforce.EntityFrameworkCore.Design;

const string Usage = """
    Usage: salesforce-ef scaffold --objects <Account,Contact,...> [options]

    Generates entity classes and a DbContext from the org's metadata.

    Options:
      --objects <names>        Comma-separated API names of the objects to scaffold (required).
      --output <dir>           Output directory (default: current directory).
      --namespace <name>       Namespace of the generated code (default: SalesforceModels).
      --context <name>         DbContext class name (default: SalesforceContext).
      --enums                  Generate enums for picklists ([Flags] for multi-select).
      --record-types           Generate a derived class for each record type.
      --no-concurrency         Don't use LastModifiedDate as a concurrency token.
      --force                  Overwrite existing files.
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
string[] flagNames = ["--enums", "--record-types", "--no-concurrency", "--force"];
string[] valueNames = ["--objects", "--output", "--namespace", "--context", "--domain", "--client-id", "--username", "--private-key-file", "--api-version"];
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
if (objects.Length == 0) missing.Add("--objects");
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
    ConcurrencyTokens = !flags.Contains("--no-concurrency")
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
            Flow = AuthenticationFlowType.JwtBearer, ClientId = clientId, Username = username, PrivateKeyFile = privateKeyFile
        }
        : new SalesforceAuthenticationConfig
        {
            Flow = AuthenticationFlowType.ClientCredentials, ClientId = clientId, ClientSecret = clientSecret
        };
});

await using var provider = services.BuildServiceProvider();

IReadOnlyList<ScaffoldedFile> files;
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

var existing = files.Select(f => Path.Combine(output, f.FileName)).Where(File.Exists).ToList();
if (existing.Count > 0 && !flags.Contains("--force"))
{
    Console.Error.WriteLine("These files exist; use --force to overwrite them:" + Environment.NewLine
                            + string.Join(Environment.NewLine, existing.Select(p => "  " + p)));
    return 1;
}

Directory.CreateDirectory(output);
foreach (var file in files)
{
    await File.WriteAllTextAsync(Path.Combine(output, file.FileName), file.Content);
    Console.WriteLine($"Wrote {Path.Combine(output, file.FileName)}");
}

Console.WriteLine($"""

    Register the context with:
      services.AddSalesforceClient();
      services.AddDbContext<{options.ContextName}>(o => o.UseSalesforce());
    Customize the model in a partial class's OnModelCreatingPartial, so regenerating doesn't overwrite your changes.
    """);
return 0;
