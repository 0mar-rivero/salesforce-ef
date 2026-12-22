#pragma warning disable EF1001 // the tools' reporter and connection string resolver
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Configuration;
using Sussman.EntityFrameworkCore.Salesforce.Design;
using Sussman.EntityFrameworkCore.Salesforce.Design.Internal;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>dotnet ef dbcontext scaffold through the provider's reverse-engineer scaffolder.</summary>
public class SalesforceDotnetEfScaffoldingTests
{
    // The JWT bearer flow: no secret to read from the environment, which tests share.
    private const string Connection = "DomainUrl=https://acme.my.salesforce.com;ClientId=key;Username=u@acme.com;PrivateKeyFile=key.pem";

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly IDisposable _owner = Substitute.For<IDisposable>();
    private readonly IOperationReporter _reporter = Substitute.For<IOperationReporter>();
    private readonly IDesignTimeConnectionStringResolver _resolver = Substitute.For<IDesignTimeConnectionStringResolver>();
    private SalesforceConfig? _config;

    public SalesforceDotnetEfScaffoldingTests()
    {
        _client.DescribeAsync("Account", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "Account",
            Fields = [
                new() { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                new() { Name = "Name", Type = "string", Nillable = false },
                new() { Name = "BillingAddress", Type = "address", Createable = false, Updateable = false },
                new() { Name = "BillingCity", Type = "string", CompoundFieldName = "BillingAddress" }
            ]
        });
        _client.DescribeAsync("Contact", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
        {
            Name = "Contact",
            Fields = [new() { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false }]
        });
        _client.DescribeAsync("Nope", Arg.Any<CancellationToken>()).Returns<SalesforceObjectDescription>(_ =>
            throw new SalesforceApiException(System.Net.HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "The requested resource does not exist")], null));
        _resolver.ResolveConnectionString(Arg.Any<string>()).Returns(call => call.Arg<string>() == "Name=ConnectionStrings:Salesforce" ? Connection : call.Arg<string>());
    }

    private SalesforceReverseEngineerScaffolder Scaffolder() => new(config =>
    {
        _config = config;
        return (_client, _owner);
    }, _reporter, _resolver);

    private static ScaffoldedModel Scaffold(
        SalesforceReverseEngineerScaffolder scaffolder, string connection = Connection, string[]? tables = null, string[]? schemas = null,
        string? contextDir = null, string? contextNamespace = null, bool dataAnnotations = false, bool noPluralize = false, bool databaseNames = false)
        => scaffolder.ScaffoldModel(connection, new DatabaseModelFactoryOptions(tables ?? ["Account"], schemas ?? []),
            new ModelReverseEngineerOptions { NoPluralize = noPluralize, UseDatabaseNames = databaseNames },
            new ModelCodeGenerationOptions
            {
                ContextName = "CrmContext", ModelNamespace = "Crm.Models", ContextDir = contextDir, ContextNamespace = contextNamespace,
                UseDataAnnotations = dataAnnotations
            });

    [Fact]
    public void The_type_the_package_names_to_the_EF_Core_tools_registers_the_scaffolder()
    {
        // The package's build targets name it as text, in the attribute the EF Core tools read (they load it with
        // Type.GetType, and create it): a rename the targets don't follow would only fail in "dotnet ef".
        var targets = System.Xml.Linq.XDocument.Load(TargetsPath()).Descendants("AssemblyAttribute").Single();
        var type = Type.GetType(targets.Element("_Parameter1")!.Value, throwOnError: true)!;

        var services = new ServiceCollection().AddSingleton(_reporter).AddSingleton(_resolver);
        ((IDesignTimeServices)Activator.CreateInstance(type)!).ConfigureDesignTimeServices(services);

        Assert.IsType<SalesforceReverseEngineerScaffolder>(services.BuildServiceProvider().GetRequiredService<IReverseEngineerScaffolder>());
        Assert.Equal(typeof(SalesforceCompositeGraphUsage).Assembly.GetName().Name, targets.Element("_Parameter2")!.Value);

        static string TargetsPath()
        {
            const string relative = "src/Sussman.EntityFrameworkCore.Salesforce.Design/build/Sussman.EntityFrameworkCore.Salesforce.Design.targets";

            // From the build output: CI's deterministic builds replace the sources' paths.
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, relative)))
                {
                    return Path.Combine(directory.FullName, relative);
                }
            }

            throw new FileNotFoundException(relative);
        }
    }

    [Fact]
    public void The_tables_are_the_objects_and_the_connection_string_the_org()
    {
        var model = Scaffold(Scaffolder(), Connection + ";ApiVersion=62.0;FlatAddresses=true", contextDir: "Data", contextNamespace: "Crm.Data");

        Assert.Equal(Path.Combine("Data", "CrmContext.cs"), model.ContextFile!.Path);
        Assert.Contains("namespace Crm.Data;", model.ContextFile.Code);
        Assert.Contains("using Crm.Models;", model.ContextFile.Code);
        Assert.Equal(["Account.cs"], model.AdditionalFiles.Select(f => f.Path));
        Assert.Contains("namespace Crm.Models;", model.AdditionalFiles[0].Code);
        Assert.Contains("public string? BillingCity", model.AdditionalFiles[0].Code);
        Assert.Equal("https://acme.my.salesforce.com", _config!.DomainUrl);
        Assert.Equal("62.0", _config.ApiVersion);
        Assert.Equal(SalesforceAuthenticationFlow.JwtBearer, _config.Authentication!.Flow);
        _owner.Received(1).Dispose();
    }

    [Fact]
    public void The_tools_options_choose_attributes_API_names_and_singular_sets()
    {
        var model = Scaffold(Scaffolder(), dataAnnotations: true, noPluralize: true, databaseNames: true);

        Assert.Contains("public DbSet<Account> Account => Set<Account>();", model.ContextFile!.Code);
        Assert.Contains("using System.ComponentModel.DataAnnotations;", model.AdditionalFiles.Single(f => f.Path == "Account.cs").Code);
    }

    [Fact]
    public void Named_connection_strings_are_resolved()
    {
        Scaffold(Scaffolder(), "Name=ConnectionStrings:Salesforce");

        Assert.Equal("https://acme.my.salesforce.com", _config!.DomainUrl);
    }

    [Theory]
    [InlineData("DomainUrl=https://a.my.salesforce.com;ClientId=k;ClientSecret=s", "SALESFORCE_CLIENT_SECRET")]
    [InlineData(Connection + ";AllCustom=1", "AllCustom=1 in the connection string must be true or false")]
    [InlineData("DomainUrl=https://a.my.salesforce.com;ClientId=k;Username=u", "needs PrivateKeyFile")]
    [InlineData("DomainUrl=https://a.my.salesforce.com;Username=u;PrivateKeyFile=k", "needs ClientId")]
    [InlineData("ClientId=k;Username=u;PrivateKeyFile=k", "needs DomainUrl")]
    public void Connection_string_mistakes_are_tool_errors(string connection, string message)
    {
        var exception = Assert.Throws<OperationException>(() => Scaffold(Scaffolder(), connection));

        Assert.Contains(message, exception.Message);
    }

    [Fact]
    public void Unsupported_options_and_failures_are_tool_errors()
    {
        Assert.Contains("--table", Assert.Throws<OperationException>(() => Scaffold(Scaffolder(), tables: [])).Message);
        Assert.Contains("no schemas", Assert.Throws<OperationException>(() => Scaffold(Scaffolder(), schemas: ["dbo"])).Message);

        // A failure in Salesforce: its message, without a stack trace, and the client still disposed.
        var failure = Assert.Throws<OperationException>(() => Scaffold(Scaffolder(), tables: ["Nope"]));
        Assert.Contains("The requested resource does not exist", failure.Message);
        _owner.Received(1).Dispose();
    }

    [Fact]
    public void Saving_holds_every_folder_when_a_file_is_kept_and_reports_stale_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-dotnet-ef-" + Guid.NewGuid().ToString("N"));
        try
        {
            var scaffolder = Scaffolder();
            var both = Scaffold(scaffolder, tables: ["Account", "Contact"], contextDir: "Data");
            var saved = scaffolder.Save(both, directory, overwriteFiles: false);
            Assert.Equal(Path.Combine(directory, "Data", "CrmContext.cs"), saved.ContextFile);

            // An edited entity: the context (in its own folder) isn't rewritten either.
            File.AppendAllText(Path.Combine(directory, "Account.cs"), "// mine\n");
            var contextBefore = File.ReadAllText(saved.ContextFile);
            var changed = new ScaffoldedModel { ContextFile = new Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile(both.ContextFile!.Path, SalesforceScaffoldedFiles.Stamp(both.ContextFile.Code + "// v2\n")) };
            foreach (var file in both.AdditionalFiles)
            {
                changed.AdditionalFiles.Add(file);
            }

            var exception = Assert.Throws<OperationException>(() => scaffolder.Save(changed, directory, overwriteFiles: false));
            Assert.Contains("Account.cs", exception.Message);
            Assert.Equal(contextBefore, File.ReadAllText(saved.ContextFile));

            // Contact no longer scaffolded: a warning.
            var accountOnly = Scaffold(scaffolder, tables: ["Account"], contextDir: "Data");
            scaffolder.Save(accountOnly, directory, overwriteFiles: true);
            _reporter.Received().WriteWarning(Arg.Is<string>(m => m.Contains("Contact.cs") && m.Contains("delete it")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Merge_in_the_connection_string_merges_the_new_code_into_edited_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-dotnet-ef-" + Guid.NewGuid().ToString("N"));
        try
        {
            var scaffolder = Scaffolder();
            scaffolder.Save(Scaffold(scaffolder), directory, overwriteFiles: false);
            var accountPath = Path.Combine(directory, "Account.cs");
            File.WriteAllText(accountPath, File.ReadAllText(accountPath).Replace("    public string? Name { get; set; }", "    public string? Name { get; set; }\n\n    public string Display => Name ?? \"(none)\";"));

            // The org gained a field.
            _client.DescribeAsync("Account", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription
            {
                Name = "Account",
                Fields = [
                    new() { Name = "Id", Type = "id", Nillable = false, Createable = false, Updateable = false },
                    new() { Name = "Name", Type = "string", Nillable = false },
                    new() { Name = "Phone", Type = "phone" },
                    new() { Name = "BillingAddress", Type = "address", Createable = false, Updateable = false },
                    new() { Name = "BillingCity", Type = "string", CompoundFieldName = "BillingAddress" }
                ]
            });
            scaffolder.Save(Scaffold(scaffolder, Connection + ";Merge=true"), directory, overwriteFiles: false);

            var account = File.ReadAllText(accountPath);
            Assert.Contains("public string Display => Name ?? \"(none)\";", account);
            Assert.Contains("public string? Phone { get; set; }", account);
            _reporter.Received().WriteInformation(Arg.Is<string>(m => m.Contains("Merged") && m.Contains("Account.Phone")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
