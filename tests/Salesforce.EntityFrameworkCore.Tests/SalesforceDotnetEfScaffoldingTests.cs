using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Scaffolding;
using NSubstitute;
using Salesforce.Configuration;
using Salesforce.EntityFrameworkCore.Design;
using Salesforce.Rest;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>dotnet ef dbcontext scaffold through the provider's reverse-engineer scaffolder.</summary>
public class SalesforceDotnetEfScaffoldingTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private SalesforceConfig? _config;

    public SalesforceDotnetEfScaffoldingTests()
    {
        _client.DescribeAsync("Account", Arg.Any<CancellationToken>()).Returns(new SalesforceObjectDescription("Account",
        [
            new("Id", "id", Nillable: false, Createable: false, Updateable: false),
            new("Name", "string", Nillable: false),
            new("BillingAddress", "address", Createable: false, Updateable: false),
            new("BillingCity", "string", CompoundFieldName: "BillingAddress")
        ]));
    }

    private SalesforceReverseEngineerScaffolder Scaffolder() => new(config =>
    {
        _config = config;
        return _client;
    });

    private static ScaffoldedModel Scaffold(SalesforceReverseEngineerScaffolder scaffolder, string connection = "DomainUrl=https://acme.my.salesforce.com;ClientId=key",
        string[]? tables = null, string[]? schemas = null, string? contextDir = null)
        => scaffolder.ScaffoldModel(connection, new DatabaseModelFactoryOptions(tables ?? ["Account"], schemas ?? []), new ModelReverseEngineerOptions(),
            new ModelCodeGenerationOptions { ContextName = "CrmContext", ModelNamespace = "Crm.Models", ContextDir = contextDir });

    [Fact]
    public void The_tables_are_the_objects_and_the_connection_string_the_org()
    {
        var model = Scaffold(Scaffolder(), "DomainUrl=https://acme.my.salesforce.com;ClientId=key;ApiVersion=62.0;FlatAddresses=true", contextDir: "Data");

        Assert.Equal(Path.Combine("Data", "CrmContext.cs"), model.ContextFile!.Path);
        Assert.Contains("namespace Crm.Models;", model.ContextFile.Code);
        Assert.Equal(["Account.cs"], model.AdditionalFiles.Select(f => f.Path));
        Assert.Contains("public string? BillingCity", model.AdditionalFiles[0].Code);
        Assert.Equal("https://acme.my.salesforce.com", _config!.DomainUrl);
        Assert.Equal("62.0", _config.ApiVersion);
        Assert.Equal(AuthenticationFlowType.ClientCredentials, _config.Authentication!.Flow);
    }

    [Theory]
    [InlineData("DomainUrl=https://a.my.salesforce.com;ClientId=k;ClientSecret=s", new[] { "Account" }, new string[0], "SALESFORCE_CLIENT_SECRET")]
    [InlineData("DomainUrl=https://a.my.salesforce.com;ClientId=k", new string[0], new string[0], "--table")]
    [InlineData("DomainUrl=https://a.my.salesforce.com;ClientId=k", new[] { "Account" }, new[] { "dbo" }, "no schemas")]
    [InlineData("ClientId=k", new[] { "Account" }, new string[0], "DomainUrl")]
    public void Mistakes_are_tool_errors(string connection, string[] tables, string[] schemas, string message)
    {
        var exception = Assert.Throws<OperationException>(() => Scaffold(Scaffolder(), connection, tables, schemas));

        Assert.Contains(message, exception.Message);
    }

    [Fact]
    public void Saving_keeps_edited_files_unless_forced()
    {
        var directory = Path.Combine(Path.GetTempPath(), "efcore-dotnet-ef-" + Guid.NewGuid().ToString("N"));
        try
        {
            var scaffolder = Scaffolder();
            var model = Scaffold(scaffolder, contextDir: "Data");
            var saved = scaffolder.Save(model, directory, overwriteFiles: false);
            Assert.Equal(Path.Combine(directory, "Data", "CrmContext.cs"), saved.ContextFile);
            Assert.True(File.Exists(Path.Combine(directory, "Account.cs")));

            File.AppendAllText(Path.Combine(directory, "Account.cs"), "// mine\n");
            var exception = Assert.Throws<OperationException>(() => scaffolder.Save(model, directory, overwriteFiles: false));
            Assert.Contains("Account.cs", exception.Message);

            scaffolder.Save(model, directory, overwriteFiles: true);
            Assert.DoesNotContain("// mine", File.ReadAllText(Path.Combine(directory, "Account.cs")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
