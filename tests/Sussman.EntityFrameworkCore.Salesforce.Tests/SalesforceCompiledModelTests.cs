using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Design.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Tests.CompiledModel;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// A compiled model (what <c>dotnet ef dbcontext optimize</c> generates) of a model using the provider's features:
/// generated, compiled, and used for queries and saves.
/// </summary>
public class SalesforceCompiledModelTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];

    public SalesforceCompiledModelTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var soql = call.Arg<string>();
                _executedSoql.Add(soql);
                var records = soql.Contains("FROM RecordType")
                    ? """[{"attributes":{"type":"RecordType"},"Id":"012E","DeveloperName":"Enterprise"}]"""
                    : soql.Contains("FROM Account")
                    ? """
                      [{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","Interests__c":"Golf;Tennis","Channels__c":"Email","Type":"Customer - Direct","Rating":"Hot",
                        "BillingCity":"Paris","BillingStreet":null,"RecordType":{"DeveloperName":"Enterprise"},"Tier__c":"Gold"}]
                      """
                    : """[{"attributes":{"type":"Task"},"Id":"00TA","Subject":"Call","WhatId":"001E","What":{"attributes":{"type":"Account"},"Id":"001E","Name":"Big","Interests__c":null,"Channels__c":null,"Type":null,"Rating":null,"BillingCity":null,"BillingStreet":null,"Tier__c":null}}]""";
                return JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":{{records}}}""")!;
            });
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(requests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)requests.Select(r => new SalesforceCompositeSubresponse(r.ReferenceId,
                        r.Method switch { "POST" => 201, "GET" => 200, _ => 204 },
                        JsonDocument.Parse(r.Method switch
                        {
                            "POST" => """{"id":"001NEW","success":true,"errors":[]}""",
                            "GET" => """{"attributes":{"type":"Account"},"LastModifiedDate":"2024-02-01T08:00:00.000+0000"}""",
                            _ => "null"
                        }).RootElement.Clone()))
                    .ToList();
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_compiled_model_generates_compiles_and_runs(bool forNativeAot)
    {
        // Generate, as the EF Core tools do with the provider's design-time services.
        IReadOnlyCollection<ScaffoldedFile> files;
        await using (var context = new CompiledContext(new DbContextOptionsBuilder<CompiledContext>().UseSalesforce(_client).Options))
        {
            var services = new ServiceCollection().AddEntityFrameworkDesignTimeServices().AddDbContextDesignTimeServices(context);
            new SalesforceDesignTimeServices().ConfigureDesignTimeServices(services);
            await using var provider = services.BuildServiceProvider();
            var options = new CompiledModelCodeGenerationOptions
            {
                ContextType = typeof(CompiledContext),
                ModelNamespace = "Generated",
                Language = "C#",
                UseNullableReferenceTypes = true,
                ForNativeAot = forNativeAot
            };
            files = provider.GetRequiredService<ICompiledModelCodeGeneratorSelector>().Select(options)
                .GenerateModel(context.GetService<IDesignTimeModel>().Model, options);
        }

        var loadContext = new AssemblyLoadContext("CompiledModel", isCollectible: true);
        var model = (IModel)Compile(files, loadContext).GetType("Generated.CompiledContextModel")!
            .GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        await using var compiled = new CompiledContext(new DbContextOptionsBuilder<CompiledContext>().UseModel(model).UseSalesforce(_client).Options);

        var accounts = await compiled.Accounts.Where(a => a.Interests.Contains("Golf") && a.BillingAddress.City == "Paris").ToListAsync();
        var account = Assert.IsType<EnterpriseAccount>(Assert.Single(accounts));
        Assert.Equal(["Golf", "Tennis"], account.Interests);
        Assert.Equal(Channels.Email, account.Channels);
        Assert.Equal(AccountType.CustomerDirect, account.Type);
        Assert.Equal("Paris", account.BillingAddress.City);
        Assert.Equal("Gold", account.Tier);
        Assert.Equal("Hot", account.Rating);

        // [SalesforcePicklist] is carried by the compiled model: text ranges are still refused.
        Assert.True(model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.Rating))!.IsSalesforcePicklist());
        // And its values, which order it on the client.
        Assert.Equal(["Hot", "Warm", "Cold"], model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.Rating))!.GetSalesforcePicklistValues());
        Assert.Contains("picklist 'Rating'",
            Assert.Throws<InvalidOperationException>(() => compiled.Accounts.Where(a => string.Compare(a.Rating, "M") < 0).ToQueryString()).Message);
        // So is LastModifiedDate's IsSalesforceGroupable(false), set by convention: its GROUP BY is refused.
        Assert.False(model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.LastModifiedDate))!.IsSalesforceGroupable());
        Assert.Contains("can't group by the field 'LastModifiedDate'",
            Assert.Throws<InvalidOperationException>(() => compiled.Accounts.Select(a => a.LastModifiedDate).Distinct().ToQueryString()).Message);
        // And [SalesforceFilterable(false)], [SalesforceSortable(false)]: its conditions and orderings are refused.
        Assert.False(model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.Description))!.IsSalesforceFilterable());
        Assert.False(model.FindEntityType(typeof(Account))!.FindProperty(nameof(Account.Description))!.IsSalesforceSortable());
        Assert.Contains("can't filter on the field 'Description'",
            Assert.Throws<InvalidOperationException>(() => compiled.Accounts.Where(a => a.Description == "x").ToQueryString()).Message);
        Assert.Contains("can't sort by the field 'Description'",
            Assert.Throws<InvalidOperationException>(() => compiled.Accounts.OrderBy(a => a.Description).ToQueryString()).Message);

        var task = await compiled.Tasks.Include(t => t.What).SingleAsync();
        Assert.Same(account, task.What.Value); // identity resolution: the record already tracked

        // Saves: changes inside a multi-select collection, and an insert of a record type.
        account.Interests = [.. account.Interests, "Chess"];
        account.Channels |= Channels.Phone;
        compiled.Add(new EnterpriseAccount { Name = "New", Tier = "Silver", BillingAddress = new Address { City = "Lyon" } });
        await compiled.SaveChangesAsync();

        var requests = _saves.Single();
        var update = Assert.IsType<Dictionary<string, object?>>(requests.Single(r => r.Method == "PATCH").Body);
        Assert.Equal("Golf;Tennis;Chess", update["Interests__c"]);
        Assert.Equal("Email;Phone", update["Channels__c"]);
        var insert = Assert.IsType<Dictionary<string, object?>>(requests.Single(r => r.Method == "POST").Body);
        Assert.Equal("Silver", insert["Tier__c"]);
        Assert.Equal("Lyon", insert["BillingCity"]);
        Assert.Equal("012E", insert["RecordTypeId"]);

        Assert.Contains("Interests__c INCLUDES ('Golf')", _executedSoql[0]);
        Assert.Contains("BillingCity = 'Paris'", _executedSoql[0]);
        Assert.Contains("TYPEOF What WHEN Account THEN", _executedSoql[1]);
        loadContext.Unload();
    }

    private static Assembly Compile(IReadOnlyCollection<ScaffoldedFile> files, AssemblyLoadContext loadContext)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Concat([
                typeof(DbContext).Assembly.Location, typeof(SalesforceModelExtensions).Assembly.Location,
                typeof(ISalesforceClient).Assembly.Location, typeof(CompiledContext).Assembly.Location
            ])
            .Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));

        var compilation = CSharpCompilation.Create(
            "CompiledModel" + Guid.NewGuid().ToString("N"),
            files.Select(f => CSharpSyntaxTree.ParseText(f.Code, path: f.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Take(20)));

        stream.Position = 0;
        return loadContext.LoadFromStream(stream);
    }
}
