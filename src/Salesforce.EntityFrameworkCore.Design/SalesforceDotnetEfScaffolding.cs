using System.Data.Common;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.Extensions.DependencyInjection;
using Salesforce.Configuration;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Design;

/// <summary>
/// Makes <c>dotnet ef dbcontext scaffold</c> scaffold from a Salesforce org (with the provider assembly
/// <c>Salesforce.EntityFrameworkCore</c>, from the <c>Sussman.EntityFrameworkCore.Salesforce</c> package), through <see cref="SalesforceScaffolder"/>. The
/// package adds <c>[assembly: DesignTimeServicesReference(...)]</c> to the project referencing it (build/*.targets), which
/// is where the EF Core tools look.
/// </summary>
public sealed class SalesforceDotnetEfDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection serviceCollection)
        => serviceCollection.AddSingleton<IReverseEngineerScaffolder, SalesforceReverseEngineerScaffolder>();
}

/// <summary>
/// <c>dotnet ef dbcontext scaffold "DomainUrl=https://acme.my.salesforce.com;ClientId=..." Salesforce.EntityFrameworkCore
/// --table Account --table "Invoice*__c" -o Models -c CrmContext</c>: the objects are the <c>--table</c> values (patterns and
/// <c>!</c> exclusions as for <c>salesforce-ef</c>).
/// </summary>
/// <remarks>
/// Connection string keys: <c>DomainUrl</c> and <c>ClientId</c>, and <c>Username</c> and <c>PrivateKeyFile</c> for the JWT
/// bearer flow; the client credentials flow's secret is read from <c>SALESFORCE_CLIENT_SECRET</c>, never from the
/// connection string. Options: <c>ApiVersion</c>, <c>AllCustom</c>, <c>Enums</c>, <c>RecordTypes</c>,
/// <c>FlatAddresses</c>, <c>ConcurrencyTokens</c> (<c>true</c>/<c>false</c>). Regenerating keeps edited files (see
/// <see cref="SalesforceScaffoldedFiles"/>), unless <c>--force</c>.
/// </remarks>
public sealed class SalesforceReverseEngineerScaffolder : IReverseEngineerScaffolder
{
    private readonly Func<SalesforceConfig, ISalesforceClient> _createClient;

    public SalesforceReverseEngineerScaffolder()
        : this(CreateClient)
    {
    }

    internal SalesforceReverseEngineerScaffolder(Func<SalesforceConfig, ISalesforceClient> createClient) => _createClient = createClient;

    public ScaffoldedModel ScaffoldModel(
        string connectionString,
        DatabaseModelFactoryOptions databaseOptions,
        ModelReverseEngineerOptions modelOptions,
        ModelCodeGenerationOptions codeOptions)
    {
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(codeOptions);
        var settings = new DbConnectionStringBuilder { ConnectionString = connectionString };
        string? Setting(string key) => settings.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } text ? text : null;
        bool Flag(string key, bool fallback) => Setting(key) is { } text ? bool.Parse(text) : fallback;

        if (Setting("ClientSecret") != null)
        {
            throw new OperationException("Don't put the client secret in the connection string (it ends up in shell history): set SALESFORCE_CLIENT_SECRET.");
        }

        if (databaseOptions.Schemas.Any())
        {
            throw new OperationException("Salesforce has no schemas: name the objects with --table (patterns allowed).");
        }

        var allCustom = Flag("AllCustom", false);
        var objects = databaseOptions.Tables.ToList();
        if (objects.Count == 0 && !allCustom)
        {
            throw new OperationException("Name the objects to scaffold with --table (e.g. --table Account --table \"Invoice*__c\"), or add AllCustom=true to the connection string.");
        }

        var username = Setting("Username");
        var config = new SalesforceConfig
        {
            DomainUrl = Setting("DomainUrl") ?? throw new OperationException("The connection string needs DomainUrl (your My Domain URL)."),
            Authentication = username != null
                ? new SalesforceAuthenticationConfig
                {
                    Flow = AuthenticationFlowType.JwtBearer, ClientId = Setting("ClientId"), Username = username, PrivateKeyFile = Setting("PrivateKeyFile")
                }
                : new SalesforceAuthenticationConfig
                {
                    Flow = AuthenticationFlowType.ClientCredentials, ClientId = Setting("ClientId"),
                    ClientSecret = Environment.GetEnvironmentVariable("SALESFORCE_CLIENT_SECRET")
                }
        };
        if (Setting("ApiVersion") is { } apiVersion)
        {
            config.ApiVersion = apiVersion;
        }

        var contextName = codeOptions.ContextName ?? "SalesforceContext";
        var options = new SalesforceScaffoldingOptions
        {
            Objects = objects,
            AllCustomObjects = allCustom,
            Namespace = codeOptions.ModelNamespace ?? codeOptions.RootNamespace ?? "SalesforceModels",
            ContextName = contextName,
            PicklistsAsEnums = Flag("Enums", false),
            RecordTypes = Flag("RecordTypes", false),
            FlattenAddresses = Flag("FlatAddresses", false),
            ConcurrencyTokens = Flag("ConcurrencyTokens", true)
        };

        var client = _createClient(config);
        try
        {
            var files = new SalesforceScaffolder(client).ScaffoldAsync(options).GetAwaiter().GetResult();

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
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    public SavedModelFiles Save(ScaffoldedModel scaffoldedModel, string outputDir, bool overwriteFiles)
    {
        ArgumentNullException.ThrowIfNull(scaffoldedModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);

        // Files by directory (the context may have its own), written like salesforce-ef does: edited files are kept.
        var all = new[] { scaffoldedModel.ContextFile! }.Concat(scaffoldedModel.AdditionalFiles).ToList();
        var results = new List<(string Path, ScaffoldedFileOutcome Outcome)>();
        foreach (var directory in all.GroupBy(f => Path.GetDirectoryName(f.Path) ?? ""))
        {
            results.AddRange(SalesforceScaffoldedFiles.WriteAsync(
                    directory.Select(f => new ScaffoldedFile(Path.GetFileName(f.Path), f.Code)).ToList(),
                    Path.GetFullPath(Path.Combine(outputDir, directory.Key)),
                    force: overwriteFiles)
                .GetAwaiter().GetResult());
        }

        var kept = results.Where(r => r.Outcome is ScaffoldedFileOutcome.SkippedEdited or ScaffoldedFileOutcome.SkippedNotGenerated).ToList();
        if (kept.Count > 0)
        {
            throw new OperationException(
                "Nothing was written: these files were edited since they were generated, or weren't generated, and regenerating only "
                + "part of the model may not compile. Use --force to overwrite them:" + Environment.NewLine
                + string.Join(Environment.NewLine, kept.Select(k => "  " + k.Path)));
        }

        var contextPath = Path.GetFullPath(Path.Combine(outputDir, scaffoldedModel.ContextFile!.Path));
        return new SavedModelFiles(contextPath, scaffoldedModel.AdditionalFiles.Select(f => Path.GetFullPath(Path.Combine(outputDir, f.Path))).ToList());
    }

    private static ISalesforceClient CreateClient(SalesforceConfig config)
    {
        var services = new ServiceCollection();
        services.AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient();

        // The provider is disposed with the scope that owns the client: design-time, one scaffold per process.
        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ISalesforceClient>();
    }
}
