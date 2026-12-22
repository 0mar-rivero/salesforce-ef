// The EF Core tools hand design-time services their reporter and connection string resolver (internal EF Core APIs).
#pragma warning disable EF1001
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Design.Internal;

/// <summary>
/// Makes <c>dotnet ef dbcontext scaffold</c> scaffold from a Salesforce org (with the provider assembly
/// <c>Sussman.EntityFrameworkCore.Salesforce</c>, from the <c>Sussman.EntityFrameworkCore.Salesforce</c> package), through <see cref="SalesforceScaffolder"/>. The
/// package adds <c>[assembly: DesignTimeServicesReference(...)]</c> to the project referencing it (build/*.targets), which
/// is where the EF Core tools look.
/// </summary>
public sealed class SalesforceDotnetEfDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection serviceCollection)
        => serviceCollection.AddSingleton<IReverseEngineerScaffolder, SalesforceReverseEngineerScaffolder>();
}

/// <summary>
/// <c>dotnet ef dbcontext scaffold "DomainUrl=https://acme.my.salesforce.com;ClientId=..." Sussman.EntityFrameworkCore.Salesforce
/// --table Account --table "Invoice*__c" -o Models -c CrmContext</c>: the objects are the <c>--table</c> values (patterns and
/// <c>!</c> exclusions as for <c>salesforce-ef</c>).
/// </summary>
/// <remarks>
/// Connection string keys: <c>DomainUrl</c> and <c>ClientId</c>, and <c>Username</c> and <c>PrivateKeyFile</c> for the JWT
/// bearer flow; the client credentials flow's secret is read from <c>SALESFORCE_CLIENT_SECRET</c>, never from the
/// connection string. Options: <c>ApiVersion</c>, <c>AllCustom</c>, <c>Enums</c>, <c>RecordTypes</c>,
/// <c>FlatAddresses</c>, <c>ConcurrencyTokens</c>, <c>Merge</c> (<c>true</c>/<c>false</c>). Regenerating keeps edited
/// files (see <see cref="SalesforceScaffoldedFiles"/>), unless <c>--force</c>; with <c>Merge=true</c>, the new code is merged
/// into them.
/// </remarks>
public sealed class SalesforceReverseEngineerScaffolder : IReverseEngineerScaffolder
{
    private readonly Func<SalesforceConfig, (ISalesforceClient Client, IDisposable Owner)> _createClient;
    private readonly IOperationReporter? _reporter;
    private readonly IDesignTimeConnectionStringResolver? _connectionStrings;

    // Merge=true in the connection string: the new code is merged into edited files when they're saved.
    private bool _merge;

    /// <summary>For the EF Core tools: connection strings by name (<c>Name=ConnectionStrings:Salesforce</c>) and messages.</summary>
    public SalesforceReverseEngineerScaffolder(IOperationReporter reporter, IDesignTimeConnectionStringResolver connectionStrings)
        : this(CreateClient, reporter, connectionStrings)
    {
    }

    internal SalesforceReverseEngineerScaffolder(
        Func<SalesforceConfig, (ISalesforceClient Client, IDisposable Owner)> createClient,
        IOperationReporter? reporter = null,
        IDesignTimeConnectionStringResolver? connectionStrings = null)
    {
        _createClient = createClient;
        _reporter = reporter;
        _connectionStrings = connectionStrings;
    }

    public ScaffoldedModel ScaffoldModel(
        string connectionString,
        DatabaseModelFactoryOptions databaseOptions,
        ModelReverseEngineerOptions modelOptions,
        ModelCodeGenerationOptions codeOptions)
    {
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(modelOptions);
        ArgumentNullException.ThrowIfNull(codeOptions);

        var resolved = _connectionStrings?.ResolveConnectionString(connectionString) ?? connectionString;
        DbConnectionStringBuilder settings;
        try
        {
            settings = new DbConnectionStringBuilder { ConnectionString = resolved };
        }
        catch (ArgumentException e)
        {
            throw new OperationException($"The connection string isn't valid ({e.Message}): use DomainUrl=...;ClientId=...", e);
        }

        string? Setting(string key) => settings.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text : null;
        bool Flag(string key, bool fallback)
            => Setting(key) is not { } text ? fallback
                : bool.TryParse(text, out var value) ? value
                : throw new OperationException($"{key}={text} in the connection string must be true or false.");

        if (Setting("ClientSecret") != null)
        {
            throw new OperationException("Don't put the client secret in the connection string (it ends up in shell history): set SALESFORCE_CLIENT_SECRET.");
        }

        if (databaseOptions.Schemas.Any())
        {
            throw new OperationException("Salesforce has no schemas: name the objects with --table (patterns allowed).");
        }

        var allCustom = Flag("AllCustom", false);
        _merge = Flag("Merge", false);
        var objects = databaseOptions.Tables.ToList();
        if (objects.Count == 0 && !allCustom)
        {
            throw new OperationException("Name the objects to scaffold with --table (e.g. --table Account --table \"Invoice*__c\"), or add AllCustom=true to the connection string.");
        }

        var clientId = Setting("ClientId") ?? throw new OperationException("The connection string needs ClientId (the connected app's consumer key).");
        var username = Setting("Username");
        SalesforceAuthenticationConfig authentication;
        if (username != null)
        {
            authentication = new SalesforceAuthenticationConfig
            {
                Flow = SalesforceAuthenticationFlow.JwtBearer, ClientId = clientId, Username = username,
                PrivateKeyFile = Setting("PrivateKeyFile") ?? throw new OperationException("The JWT bearer flow (Username=...) needs PrivateKeyFile in the connection string.")
            };
        }
        else
        {
            authentication = new SalesforceAuthenticationConfig
            {
                Flow = SalesforceAuthenticationFlow.ClientCredentials, ClientId = clientId,
                ClientSecret = Environment.GetEnvironmentVariable("SALESFORCE_CLIENT_SECRET") is { Length: > 0 } secret
                    ? secret
                    : throw new OperationException("Set SALESFORCE_CLIENT_SECRET to the connected app's consumer secret (or use the JWT bearer flow: Username=...;PrivateKeyFile=...).")
            };
        }

        var config = new SalesforceConfig
        {
            DomainUrl = Setting("DomainUrl") ?? throw new OperationException("The connection string needs DomainUrl (your My Domain URL)."),
            Authentication = authentication
        };
        if (Setting("ApiVersion") is { } apiVersion)
        {
            config.ApiVersion = apiVersion;
        }

        var contextName = codeOptions.ContextName ?? "SalesforceContext";
        var modelNamespace = codeOptions.ModelNamespace ?? codeOptions.RootNamespace ?? "SalesforceModels";
        var options = new SalesforceScaffoldingOptions
        {
            Objects = objects,
            AllCustomObjects = allCustom,
            Namespace = modelNamespace,
            ContextNamespace = codeOptions.ContextNamespace is { Length: > 0 } contextNamespace && contextNamespace != modelNamespace ? contextNamespace : null,
            ContextName = contextName,

            // --data-annotations, --use-database-names (the API names), --no-pluralize.
            UseDataAnnotations = codeOptions.UseDataAnnotations,
            UseApiNames = modelOptions.UseDatabaseNames,
            PluralizeSets = !modelOptions.NoPluralize,
            PicklistsAsEnums = Flag("Enums", false),
            RecordTypes = Flag("RecordTypes", false),
            FlattenAddresses = Flag("FlatAddresses", false),
            ConcurrencyTokens = Flag("ConcurrencyTokens", true)
        };

        var (client, owner) = _createClient(config);
        IReadOnlyList<SalesforceScaffoldedFile> files;
        try
        {
            files = new SalesforceScaffolder(client).ScaffoldAsync(options).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not (OperationException or OutOfMemoryException))
        {
            // Authentication, network, unknown objects...: a message, not a stack trace.
            throw new OperationException($"Scaffolding from {config.DomainUrl} failed ({e.GetType().Name}): {e.Message}", e);
        }
        finally
        {
            owner.Dispose();
        }

        // The context in its own directory (--context-dir), the entities in the output directory.
        var contextFile = files.Single(f => f.FileName == contextName + ".cs");
        var model = new ScaffoldedModel
        {
            ContextFile = new Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile(
                Path.Combine(codeOptions.ContextDir ?? "", contextFile.FileName), contextFile.Content)
        };
        foreach (var file in files.Where(f => f != contextFile))
        {
            model.AdditionalFiles.Add(new Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile(file.FileName, file.Content));
        }

        return model;
    }

    public SavedModelFiles Save(ScaffoldedModel scaffoldedModel, string outputDir, bool overwriteFiles)
    {
        ArgumentNullException.ThrowIfNull(scaffoldedModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);

        // One pass over every file (the context's folder included): one kept file holds back all of them.
        var directory = Path.GetFullPath(outputDir);
        var files = new[] { scaffoldedModel.ContextFile! }.Concat(scaffoldedModel.AdditionalFiles)
            .Select(f => new SalesforceScaffoldedFile(f.Path, f.Code))
            .ToList();
        IReadOnlyList<ScaffoldedFileResult> results;
        try
        {
            results = SalesforceScaffoldedFiles.WriteWithDetailsAsync(files, directory, overwriteFiles, writePartially: false, _merge, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new OperationException($"Writing the files failed ({e.GetType().Name}): {e.Message}", e);
        }

        foreach (var result in results.Where(r => r.Outcome == ScaffoldedFileOutcome.Merged))
        {
            _reporter?.WriteInformation($"Merged {result.Path}: added {string.Join(", ", result.Added)}.");
        }

        foreach (var result in results.Where(r => r.NotRegenerated.Count > 0 && r.Outcome is ScaffoldedFileOutcome.Merged or ScaffoldedFileOutcome.Unchanged))
        {
            _reporter?.WriteWarning($"{result.Path} has members the new code doesn't (kept; remove them if their fields are gone): {string.Join(", ", result.NotRegenerated)}.");
        }

        foreach (var (path, _, _, _) in results.Where(r => r.Outcome == ScaffoldedFileOutcome.Stale))
        {
            _reporter?.WriteWarning($"{path} was generated for this context earlier but not by this run (its object isn't scaffolded any more, or the context moved): delete it if it's not needed.");
        }

        var kept = results.Where(r => r.Outcome is ScaffoldedFileOutcome.SkippedEdited or ScaffoldedFileOutcome.SkippedNotGenerated).ToList();
        if (kept.Count > 0)
        {
            throw new OperationException(
                "Nothing was written: these files were edited since they were generated, or weren't generated, and regenerating only "
                + "part of the model may not compile. "
                + (_merge
                    ? "They couldn't be merged (they don't parse, or weren't generated): use --force to overwrite them:"
                    : "Add Merge=true to the connection string to merge the new code into them, or use --force to overwrite them:")
                + Environment.NewLine
                + string.Join(Environment.NewLine, kept.Select(k => "  " + k.Path)));
        }

        return new SavedModelFiles(
            Path.Combine(directory, scaffoldedModel.ContextFile!.Path),
            scaffoldedModel.AdditionalFiles.Select(f => Path.Combine(directory, f.Path)).ToList());
    }

    /// <summary>A client of its own service provider, disposed (with its HTTP handlers) once scaffolding is done.</summary>
    private static (ISalesforceClient, IDisposable) CreateClient(SalesforceConfig config)
    {
        var services = new ServiceCollection();
        services.AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient();
        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        return (scope.ServiceProvider.GetRequiredService<ISalesforceClient>(), new Owner(scope, provider));
    }

    private sealed class Owner(IServiceScope scope, ServiceProvider provider) : IDisposable
    {
        public void Dispose()
        {
            scope.Dispose();
            provider.Dispose();
        }
    }
}
