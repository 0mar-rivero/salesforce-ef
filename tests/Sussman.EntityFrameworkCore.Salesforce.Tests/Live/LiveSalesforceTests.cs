using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Reports;
using Sussman.Salesforce.Tooling;
using Sussman.Salesforce.GraphQL;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// Settings for tests against a real Salesforce org. See docs/testing.md ("Live tests") for setup.
/// </summary>
public static class LiveSettings
{
    public const string EnabledVariable = "SALESFORCE_LIVE_TESTS";
    public const string DomainUrlVariable = "SALESFORCE_DOMAIN_URL";
    public const string ClientIdVariable = "SALESFORCE_CLIENT_ID";
    public const string ClientSecretVariable = "SALESFORCE_CLIENT_SECRET";
    public const string ApiVersionVariable = "SALESFORCE_API_VERSION";
    public const string JwtUsernameVariable = "SALESFORCE_JWT_USERNAME";
    public const string JwtPrivateKeyFileVariable = "SALESFORCE_JWT_PRIVATE_KEY_FILE";
    public const string ExternalIdFieldVariable = "SALESFORCE_LIVE_EXTERNAL_ID_FIELD";
    public const string OrgSetupVariable = "SALESFORCE_LIVE_ORG_SETUP";

    /// <summary>
    /// Whether tests may change the org's setup (create fields and a permission set, deploy Apex and an approval
    /// process, turn debug logs on, toggle Change Data Capture): yes unless <c>SALESFORCE_LIVE_ORG_SETUP=0</c>.
    /// </summary>
    public static bool OrgSetupEnabled => Enabled && Environment.GetEnvironmentVariable(OrgSetupVariable) != "0";

    /// <summary>
    /// The Account text field marked External ID for the upsert tests: <c>EfLiveExternalId__c</c>, which the tests create
    /// (with access through the <c>EfCore_Live_Tests</c> permission set) if it doesn't exist, or another one.
    /// </summary>
    public static string ExternalIdField => Environment.GetEnvironmentVariable(ExternalIdFieldVariable) is { Length: > 0 } name ? name : "EfLiveExternalId__c";

    /// <summary>The permission set through which the live tests grant the API user access to the fields they create.</summary>
    public const string PermissionSet = "EfCore_Live_Tests";

    /// <summary>A service provider with the REST, Tooling and Reports clients for the live org.</summary>
    public static Microsoft.Extensions.DependencyInjection.ServiceProvider CreateServices()
    {
        var config = CreateConfig();
        return new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient()
            .AddToolingClient()
            .AddGraphQLClient()
            .AddReportsClient().Services
            .BuildServiceProvider();
    }

    /// <summary>Records created by live tests are named with this prefix, so leftovers are easy to find.</summary>
    public const string RecordPrefix = "efcore-live-";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnabledVariable) == "1";

    public static SalesforceConfig CreateConfig()
    {
        var config = new SalesforceConfig
        {
            DomainUrl = Required(DomainUrlVariable),
            Authentication = new SalesforceAuthenticationConfig
            {
                Flow = SalesforceAuthenticationFlow.ClientCredentials,
                ClientId = Required(ClientIdVariable),
                ClientSecret = Required(ClientSecretVariable)
            }
        };

        if (Environment.GetEnvironmentVariable(ApiVersionVariable) is { Length: > 0 } apiVersion)
        {
            config.ApiVersion = apiVersion;
        }

        return config;
    }

    public static bool JwtEnabled
        => Enabled
           && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(JwtUsernameVariable))
           && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(JwtPrivateKeyFileVariable));

    /// <summary>The same org, authenticated with the JWT bearer flow instead of client credentials.</summary>
    public static SalesforceConfig CreateJwtConfig()
    {
        var config = CreateConfig();
        config.Authentication = new SalesforceAuthenticationConfig
        {
            Flow = SalesforceAuthenticationFlow.JwtBearer,
            ClientId = Required(ClientIdVariable),
            Username = Required(JwtUsernameVariable),
            PrivateKeyFile = Required(JwtPrivateKeyFileVariable)
        };
        return config;
    }

    private static string Required(string variable)
        => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Live tests are enabled but the environment variable '{variable}' is not set.");
}

/// <summary>A test that runs only when <c>SALESFORCE_LIVE_TESTS=1</c>.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveSettings.Enabled)
        {
            Skip = $"Live Salesforce test. Set {LiveSettings.EnabledVariable}=1 and the connection variables to run it.";
        }
    }
}

/// <summary>A live test that also needs the JWT bearer variables.</summary>
public sealed class LiveJwtFactAttribute : FactAttribute
{
    public LiveJwtFactAttribute()
    {
        if (!LiveSettings.JwtEnabled)
        {
            Skip = $"Live JWT test. Set {LiveSettings.EnabledVariable}=1, {LiveSettings.JwtUsernameVariable} and {LiveSettings.JwtPrivateKeyFileVariable} to run it.";
        }
    }
}

/// <summary>A live test that changes the org's setup (skipped with <c>SALESFORCE_LIVE_ORG_SETUP=0</c>).</summary>
public sealed class LiveOrgSetupFactAttribute : FactAttribute
{
    public LiveOrgSetupFactAttribute()
    {
        if (!LiveSettings.OrgSetupEnabled)
        {
            Skip = LiveSettings.Enabled
                ? $"Changes the org's setup; {LiveSettings.OrgSetupVariable}=0 skips it."
                : $"Live Salesforce test. Set {LiveSettings.EnabledVariable}=1 and the connection variables to run it.";
        }
    }
}

/// <summary>
/// End-to-end tests against a real org, using the standard Account object. Each test cleans up the records it
/// creates; records are named with <see cref="LiveSettings.RecordPrefix"/>.
/// </summary>
[Trait("Category", "Live")]
public class LiveSalesforceTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly List<string> _createdIds = [];

    /// <summary>Records of other objects, deleted before the accounts (which delete their contacts and opportunities).</summary>
    private readonly List<(string Object, string Id)> _createdRecords = [];
    private readonly string _runName = LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..12];

    private LiveContext CreateContext()
        => new(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

#if NET11_0_OR_GREATER
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await CleanupAsync();
#else
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => CleanupAsync();
#endif

    private async Task CleanupAsync()
    {
        if (_createdIds.Count == 0 && _createdRecords.Count == 0)
        {
            return;
        }

        await using var context = CreateContext();
        var client = context.GetInfrastructure().GetRequiredService<ISalesforceClient>();

        foreach (var (objectName, id) in _createdRecords.Concat(_createdIds.Select(id => ("Account", id))))
        {
            try
            {
                await client.DeleteAsync(objectName, id);
            }
            catch (SalesforceApiException e) when (e.ErrorCode is "ENTITY_IS_DELETED" or "NOT_FOUND")
            {
            }
            catch (Exception e)
            {
                output.WriteLine($"Cleanup of {objectName} {id} failed: {e.Message}");
            }
        }
    }

    private async Task<LiveAccount> CreateAccountAsync(string suffix)
    {
        await using var context = CreateContext();
        var account = new LiveAccount { Name = $"{_runName}-{suffix}", Description = "created by live tests" };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);
        return account;
    }

    [LiveFact]
    public async Task Authenticates_and_queries()
    {
        await using var context = CreateContext();

        var count = await context.Accounts.CountAsync();
        var accounts = await context.Accounts.OrderBy(a => a.Name).Take(5).ToListAsync();

        Assert.True(count >= accounts.Count);
        Assert.All(accounts, a => Assert.StartsWith("001", a.Id));

        var limits = context.GetInfrastructure().GetRequiredService<SalesforceApiLimits>();
        Assert.NotNull(limits.Used);
        output.WriteLine($"API usage: {limits.Used}/{limits.Max}");
    }

    [LiveFact]
    public async Task Search_finds_records_and_composes_with_LINQ()
    {
        // Users are in the search index already (a record just created may not be yet).
        await using var context = new SearchContext(new DbContextOptionsBuilder<SearchContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var user = await context.Users.Where(u => u.IsActive && u.LastName != null).OrderBy(u => u.LastName).FirstAsync();

        var found = await context.Users
            .Search(SalesforceSearch.Escape(user.LastName!), SalesforceSearchScope.NameFields)
            .Where(u => u.IsActive)
            .OrderBy(u => u.LastName)
            .Take(50)
            .Select(u => u.Id)
            .ToListAsync();

        Assert.Contains(user.Id, found);

        // Two objects in one request.
        var terms = SalesforceSearch.Escape(user.LastName!);
        var results = await context.SearchAsync(
            context.Users.Search(terms, SalesforceSearchScope.NameFields).Where(u => u.IsActive),
            context.Accounts.Search(terms, SalesforceSearchScope.NameFields).Take(5));
        Assert.Contains(results.Of<LiveUser>(), u => u.Id == user.Id);

        // With the terms marked in the name (Salesforce highlights name fields).
        await using var named = new HighlightContext(new DbContextOptionsBuilder<HighlightContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);
        var highlighted = await named.Users.Search(terms, SalesforceSearchScope.NameFields)
            .Where(u => u.Id == user.Id)
            .Select(u => new { u.Name, Highlighted = EF.Functions.Highlight(u.Name) })
            .SingleAsync();
        Assert.Contains("<mark>", highlighted.Highlighted);
        Assert.Equal(highlighted.Name, System.Net.WebUtility.HtmlDecode(highlighted.Highlighted!.Replace("<mark>", "").Replace("</mark>", "")));
    }

    private class HighlightContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<NamedUser> Users => Set<NamedUser>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<NamedUser>().ToSalesforceObject("User");
    }

    private class NamedUser
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    [LiveFact]
    public async Task Several_queries_run_as_one_Composite_request()
    {
        var account = await CreateAccountAsync("batch");
        await using var context = new SearchContext(new DbContextOptionsBuilder<SearchContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);

        // More than the 5 queries one Composite request takes.
        var results = await context.QueryBatchAsync(
        [
            context.Accounts.Where(a => a.Id == account.Id),
            context.Users.Where(u => u.IsActive).OrderBy(u => u.LastName).Take(3),
            .. Enumerable.Range(0, 5).Select(i => context.Accounts.Where(a => a.Name == $"no such account {i} {_runName}"))
        ]);

        Assert.Equal(account.Name, Assert.IsType<LiveAccount>(Assert.Single(results[0])).Name);
        Assert.InRange(results.Of<LiveUser>().Count, 1, 3);
        Assert.All(Enumerable.Range(2, 5), i => Assert.Empty(results[i]));
    }

    [LiveFact]
    public async Task Flows_and_Apex_REST_are_called()
    {
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        // A read-only Flow that Developer Edition orgs include: looks a case up by its number.
        var results = await client.InvokeFlowAsync("SvcCopilotTmpl__GetCaseByCaseNumber",
            [new Dictionary<string, object?> { ["caseNumber"] = "no such case" }]);
        var result = Assert.Single(results);
        Assert.True(result.IsSuccess, string.Join("; ", result.Errors?.Select(e => e.Message) ?? []));
        Assert.Equal("Finished", result.GetOutput<string>("Flow__InterviewStatus"));
        Assert.Null(result.GetOutput<System.Text.Json.JsonElement?>("caseRecord"));

        // An input the Flow rejects is a failed result, not an exception (Salesforce answers 400 when every input failed).
        var failed = Assert.Single(await client.InvokeFlowAsync("SvcCopilotTmpl__GetCaseByCaseNumber",
            [new Dictionary<string, object?> { ["noSuchInput"] = "x" }]));
        Assert.False(failed.IsSuccess);
        Assert.Equal("INVALID_INPUT", failed.Errors.Single().ErrorCode);

        // Apex REST: an unmapped URL is Salesforce's NOT_FOUND, not a 404 page of another path.
        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => client.CallApexAsync(HttpMethod.Get, "efcore-live/" + _runName));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Equal("NOT_FOUND", exception.ErrorCode);
    }

    [LiveFact]
    public async Task Scaffolded_model_with_addresses_matches_the_org_and_queries()
    {
        await using var connection = CreateContext();
        var files = await new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffolder(connection.Database.GetSalesforceClient())
            .ScaffoldAsync(new Sussman.EntityFrameworkCore.Salesforce.Design.SalesforceScaffoldingOptions
            {
                // Billing, shipping, mailing, other and a lead's address; patterns expanded from the org.
                Objects = ["Account", "Contact", "Lea?", "!Lead*Share"],
                Namespace = "Live.Scaffolded",
                ContextName = "ScaffoldedContext"
            });
        Assert.Contains(files, f => f.FileName == "Address.cs");
        Assert.Contains(files, f => f.FileName == "Lead.cs");

        var assembly = SalesforceScaffolderTests.Compile(files);
        var contextType = assembly.GetType("Live.Scaffolded.ScaffoldedContext")!;
        var optionsBuilder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType))!;
        optionsBuilder.UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information);
        await using var context = (DbContext)Activator.CreateInstance(contextType, optionsBuilder.Options)!;

        var validation = await context.Database.ValidateSalesforceModelAsync();
        Assert.True(validation.Issues.Count == 0, validation.ToString());

        // The address members are read as their component fields.
        var contacts = (IQueryable<object>)contextType.GetProperty("Contacts")!.GetValue(context)!;
        Assert.Contains("MailingCity", contacts.ToQueryString());
        _ = await contacts.Take(5).ToListAsync();
    }

    [LiveFact]
    public async Task Health_check_reads_the_org_limits()
    {
        var config = LiveSettings.CreateConfig();
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            }).Services
            .AddHealthChecks().AddSalesforce().Services
            .BuildServiceProvider();

        var report = await services.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>().CheckHealthAsync();

        var entry = report.Entries["salesforce"];
        output.WriteLine($"{entry.Status}: {entry.Description}");
        Assert.NotEqual(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy, entry.Status);
        Assert.True((long)entry.Data["DailyApiRequests.Max"] > 0);
    }

    [LiveFact]
    public async Task Inserts_reads_updates_and_deletes()
    {
        var created = await CreateAccountAsync("crud");

        Assert.StartsWith("001", created.Id);
        // Store-generated fields are read back within the same composite request.
        Assert.NotEqual(default, created.CreatedDate);
        Assert.NotEqual(default, created.LastModifiedDate);

        await using (var context = CreateContext())
        {
            var ids = new[] { created.Id };
            var found = await context.Accounts.SingleAsync(a => ids.Contains(a.Id) && a.Name!.StartsWith(_runName));
            Assert.Equal(created.Name, found.Name);

            found.Description = "updated by live tests";
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.True(found.LastModifiedDate >= created.LastModifiedDate);
        }

        await using (var context = CreateContext())
        {
            var found = await context.Accounts.FindAsync(created.Id);
            Assert.Equal("updated by live tests", found!.Description);

            context.Accounts.Remove(found);
            await context.SaveChangesAsync();
        }

        await using (var context = CreateContext())
        {
            Assert.False(await context.Accounts.AnyAsync(a => a.Id == created.Id));
        }
    }

    [LiveFact]
    public async Task Concurrent_update_is_detected()
    {
        var created = await CreateAccountAsync("concurrency");

        await using var first = CreateContext();
        await using var second = CreateContext();
        var mine = await first.Accounts.SingleAsync(a => a.Id == created.Id);
        var theirs = await second.Accounts.SingleAsync(a => a.Id == created.Id);

        // If-Unmodified-Since has one-second precision.
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        theirs.Description = "their change";
        await second.SaveChangesAsync();

        mine.Description = "my change";
        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
        output.WriteLine(exception.Message);
    }

    [LiveFact]
    public async Task Failed_save_rolls_back_every_change()
    {
        await using (var context = CreateContext())
        {
            context.Accounts.Add(new LiveAccount { Name = $"{_runName}-valid" });
            context.Accounts.Add(new LiveAccount { Name = null }); // Name is required on Account

            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Contains("REQUIRED_FIELD_MISSING", exception.Message);
        }

        await using (var context = CreateContext())
        {
            var leftovers = await context.Accounts.Where(a => a.Name!.StartsWith(_runName)).ToListAsync();
            _createdIds.AddRange(leftovers.Select(a => a.Id));
            Assert.Empty(leftovers);
        }
    }

    [LiveFact]
    public async Task Relationships_round_trip()
    {
        await using (var context = CreateContext())
        {
            // One composite request: the contacts reference the new account.
            var account = new LiveAccount { Name = $"{_runName}-parent" };
            context.Contacts.Add(new LiveContact { LastName = $"{_runName}-a", Account = account });
            context.Contacts.Add(new LiveContact { LastName = $"{_runName}-b", Account = account });
            Assert.Equal(3, await context.SaveChangesAsync());
            _createdIds.Add(account.Id);
            Assert.All(account.Contacts, c => Assert.Equal(account.Id, c.AccountId));
        }

        await using (var context = CreateContext())
        {
            var account = await context.Accounts
                .Include(a => a.Contacts.OrderBy(c => c.LastName))
                .SingleAsync(a => a.Name == _runName + "-parent");
            Assert.Equal([$"{_runName}-a", $"{_runName}-b"], account.Contacts.Select(c => c.LastName));

            var contact = await context.Contacts.Include(c => c.Account).FirstAsync(c => c.LastName == _runName + "-a");
            Assert.Same(account, contact.Account);

            Assert.True(await context.Accounts.AnyAsync(a => a.Id == account.Id && a.Contacts.Any(c => c.LastName == _runName + "-b")));

            var perAccount = await context.Contacts
                .Where(c => c.Account!.Name == _runName + "-parent")
                .GroupBy(c => c.AccountId)
                .Select(g => new { AccountId = g.Key, Count = g.Count() })
                .SingleAsync();
            Assert.Equal(2, perAccount.Count);
        }
    }

    [LiveFact]
    public async Task Model_matches_the_org()
    {
        await using var context = CreateContext();

        var result = await context.Database.ValidateSalesforceModelAsync();

        output.WriteLine(result.ToString());
        result.ThrowIfInvalid();
    }

    [LiveOrgSetupFact]
    public async Task Bulk_API_upserts_by_external_Id()
    {
        await EnsureExternalIdFieldAsync();
        await using var context = new UpsertContext(new DbContextOptionsBuilder<UpsertContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);
        var key = Guid.NewGuid().ToString("N")[..12];
        var first = Enumerable.Range(0, 3).Select(i => new LiveUpsertAccount { Code = $"{key}-{i}", Name = $"{_runName}-upsert-{i}" }).ToList();

        try
        {
            Assert.Equal(3, await context.Accounts.BulkUpsertAsync(first));
            _createdIds.AddRange(first.Select(a => a.Id));

            // The same external Ids again, plus a new one: two updates and an insert.
            var second = new[]
            {
                new LiveUpsertAccount { Code = $"{key}-0", Name = $"{_runName}-upsert-0b" },
                new LiveUpsertAccount { Code = $"{key}-1", Name = $"{_runName}-upsert-1b" },
                new LiveUpsertAccount { Code = $"{key}-3", Name = $"{_runName}-upsert-3" }
            };
            Assert.Equal(3, await context.Accounts.BulkUpsertAsync(second));
            _createdIds.Add(second[2].Id);

            Assert.Equal(first[0].Id, second[0].Id);
            Assert.Equal(first[1].Id, second[1].Id);
            var names = await context.Accounts.AsNoTracking().Where(a => a.Code!.StartsWith(key)).ToDictionaryAsync(a => a.Code!, a => a.Name);
            Assert.Equal(4, names.Count);
            Assert.Equal($"{_runName}-upsert-0b", names[$"{key}-0"]);
            Assert.Equal($"{_runName}-upsert-2", names[$"{key}-2"]);
        }
        finally
        {
            await context.Accounts.Where(a => a.Code!.StartsWith(key)).ExecuteDeleteAsync();
        }
    }

    [LiveOrgSetupFact]
    public async Task Geolocations_are_saved_and_queried_by_distance()
    {
        await using (var services = LiveSettings.CreateServices())
        {
            var tooling = services.GetRequiredService<ISalesforceToolingClient>();
            if (await tooling.FindCustomFieldAsync("Account", "EfLiveLocation__c") == null)
            {
                output.WriteLine("Creating Account.EfLiveLocation__c (Geolocation) for the geolocation test.");
                await tooling.CreateCustomFieldAsync(new Sussman.Salesforce.Tooling.SalesforceCustomField("Account", "EfLiveLocation__c", "EF Live Location", "Location")
                {
                    Scale = 6,
                    Description = "Used by the Salesforce EF Core provider's live tests.",
                    Metadata = new Dictionary<string, object?> { ["displayLocationInDecimal"] = true }
                });
            }

            await tooling.GrantFieldAccessAsync(LiveSettings.PermissionSet, "Account", "EfLiveLocation__c");
            await tooling.AssignPermissionSetAsync(LiveSettings.PermissionSet);
        }

        await using var context = new GeoContext(new DbContextOptionsBuilder<GeoContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);
        var paris = new LiveGeoAccount { Name = $"{_runName}-geo-paris", EfLiveLocation = new SalesforceGeolocation(48.8566, 2.3522) };
        var lyon = new LiveGeoAccount { Name = $"{_runName}-geo-lyon", EfLiveLocation = new SalesforceGeolocation(45.764, 4.8357) };
        context.Accounts.AddRange(paris, lyon);
        await context.SaveChangesAsync();
        _createdIds.AddRange([paris.Id, lyon.Id]);

        // From London: Paris is about 344 km away, Lyon about 750 km.
        var (latitude, longitude) = (51.5072, -0.1276);
        var nearest = await context.Accounts.AsNoTracking()
            .Where(a => a.Name!.StartsWith(_runName + "-geo-"))
            .OrderBy(a => EF.Functions.Distance(a.EfLiveLocation, latitude, longitude, SalesforceDistanceUnit.Kilometers))
            .Select(a => new { a.Name, a.EfLiveLocation, Km = EF.Functions.Distance(a.EfLiveLocation, latitude, longitude, SalesforceDistanceUnit.Kilometers) })
            .ToListAsync();
        Assert.Equal([paris.Name, lyon.Name], nearest.Select(n => n.Name));
        Assert.InRange(nearest[0].Km!.Value, 330, 360);
        Assert.Equal(48.8566, nearest[0].EfLiveLocation.Latitude);

        var within500 = await context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-geo-")
                                                          && EF.Functions.Distance(a.EfLiveLocation, latitude, longitude, SalesforceDistanceUnit.Miles) < 310)
            .Select(a => a.Name).ToListAsync();
        Assert.Equal([paris.Name], within500);
    }

    private class GeoContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveGeoAccount> Accounts => Set<LiveGeoAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<LiveGeoAccount>().ToSalesforceObject("Account");
    }

    private class LiveGeoAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public SalesforceGeolocation EfLiveLocation { get; set; } = new();
    }

    [LiveFact]
    public async Task Validation_finds_standard_picklists_mapped_to_unmarked_strings()
    {
        await using var context = new PicklistContext(new DbContextOptionsBuilder<PicklistContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);

        var result = await context.Database.ValidateSalesforceModelAsync();
        output.WriteLine(result.ToString());

        // Industry and Lead.Status are picklists mapped to unmarked strings; Rating is marked; Name isn't a picklist.
        Assert.False(result.HasErrors, result.ToString());
        Assert.Contains(result.Issues, i => i is { Severity: SalesforceModelIssueSeverity.Warning, EntityType: "LivePicklistAccount", Member: "Industry" }
                                            && i.Message.Contains("picklist mapped to a string"));
        Assert.Contains(result.Issues, i => i is { Severity: SalesforceModelIssueSeverity.Warning, EntityType: "LivePicklistLead", Member: "Status" }
                                            && i.Message.Contains("IsSalesforcePicklist()"));
        Assert.DoesNotContain(result.Issues, i => i.Member is "Rating" or "Name");

        // The marked one's text ranges are refused; equality is sent as usual.
        Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => string.Compare(a.Rating, "M") < 0).ToQueryString());
        _ = await context.Accounts.Where(a => a.Rating == "Hot").Take(1).ToListAsync();
    }

    private class PicklistContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LivePicklistAccount> Accounts => Set<LivePicklistAccount>();
        public DbSet<LivePicklistLead> Leads => Set<LivePicklistLead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LivePicklistAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Rating).IsSalesforcePicklist();
            });
            modelBuilder.Entity<LivePicklistLead>().ToSalesforceObject("Lead");
        }
    }

    private class LivePicklistAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public string? Rating { get; set; }
    }

    private class LivePicklistLead
    {
        public string Id { get; set; } = null!;
        public string? Status { get; set; }
    }

    private class UpsertContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveUpsertAccount> Accounts => Set<LiveUpsertAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<LiveUpsertAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Code).HasSalesforceFieldName(LiveSettings.ExternalIdField!).IsSalesforceExternalId();
            });
    }

    private class LiveUpsertAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Code { get; set; }
    }

    /// <summary>Creates the external Id field the upsert tests use, if needed, and makes it visible to the API user.</summary>
    private async Task EnsureExternalIdFieldAsync()
    {
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>();
        var field = LiveSettings.ExternalIdField;
        if (await tooling.FindCustomFieldAsync("Account", field) == null)
        {
            output.WriteLine($"Creating Account.{field} (External ID) for the upsert tests.");
            await tooling.CreateCustomFieldAsync(new Sussman.Salesforce.Tooling.SalesforceCustomField("Account", field, "EF Live External Id")
            {
                Length = 40, ExternalId = true, Unique = true, Description = "Used by the Salesforce EF Core provider's live tests."
            });
        }

        await tooling.GrantFieldAccessAsync(LiveSettings.PermissionSet, "Account", field);
        await tooling.AssignPermissionSetAsync(LiveSettings.PermissionSet);
    }

    /// <summary>Deploys the EfLive_Event__e Platform Event the event tests use, if it isn't in the org yet.</summary>
    private async Task EnsureLiveEventAsync()
    {
        await using (var setup = LiveSettings.CreateServices())
        {
            var tooling = setup.GetRequiredService<ISalesforceToolingClient>();
            if ((await tooling.QueryAsync("SELECT DurableId FROM EntityDefinition WHERE QualifiedApiName = 'EfLive_Event__e'")).Count == 0)
            {
                output.WriteLine("Deploying the EfLive_Event__e Platform Event.");
                var deployment = await tooling.DeployMetadataAsync(new Dictionary<string, string>
                {
                    ["package.xml"] = """
                        <?xml version="1.0" encoding="UTF-8"?>
                        <Package xmlns="http://soap.sforce.com/2006/04/metadata">
                            <types><members>EfLive_Event__e</members><name>CustomObject</name></types>
                            <version>67.0</version>
                        </Package>
                        """,
                    ["objects/EfLive_Event__e.object"] = """
                        <?xml version="1.0" encoding="UTF-8"?>
                        <CustomObject xmlns="http://soap.sforce.com/2006/04/metadata">
                            <deploymentStatus>Deployed</deploymentStatus>
                            <eventType>HighVolume</eventType>
                            <label>EF Live Event</label>
                            <pluralLabel>EF Live Events</pluralLabel>
                            <publishBehavior>PublishImmediately</publishBehavior>
                            <description>Used by the Salesforce EF Core provider's live tests.</description>
                            <fields><fullName>Message__c</fullName><label>Message</label><type>Text</type><length>255</length></fields>
                            <fields><fullName>Amount__c</fullName><label>Amount</label><type>Number</type><precision>18</precision><scale>2</scale></fields>
                            <fields><fullName>Due__c</fullName><label>Due</label><type>Date</type></fields>
                            <fields><fullName>At__c</fullName><label>At</label><type>DateTime</type></fields>
                        </CustomObject>
                        """
                });
                Assert.True(deployment.IsSuccess, string.Join("; ", deployment.Failures.Select(f => $"{f.FullName}: {f.Problem}")));
            }
        }
    }

    [LiveOrgSetupFact]
    public async Task Platform_Events_are_published_and_received_as_entities()
    {
        await EnsureLiveEventAsync();

        var config = LiveSettings.CreateConfig();
        await using var services = new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient()
            .AddPubSubClient().Services
            .AddDbContext<EventContext>(o => o.UseSalesforce())
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EventContext>();

        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var received = new System.Collections.Concurrent.ConcurrentQueue<LiveEvent>();
        var subscribed = new TaskCompletionSource();
        var subscription = Task.Run(async () =>
        {
            await using var stream = context.Events.SubscribeAsync(cancellationToken: stop.Token).GetAsyncEnumerator(stop.Token);
            var next = stream.MoveNextAsync();
            subscribed.SetResult();
            while (await next)
            {
                received.Enqueue(stream.Current.Entity);
                next = stream.MoveNextAsync();
            }
        });
        await subscribed.Task;
        await Task.Delay(TimeSpan.FromSeconds(5)); // the subscription starts at the latest event

        // Through the Pub/Sub API, and through SaveChanges (the REST API), from a context of its own.
        var at = new DateTime(2026, 12, 11, 10, 30, 0, DateTimeKind.Utc);
        var results = await context.Events.PublishAsync([new LiveEvent { Message = _runName + "-pubsub", Amount = 12.5m, Due = new DateOnly(2026, 12, 24), At = at }]);
        Assert.True(results.Single().IsSuccess, results.Single().Error);
        await using (var writes = new EventContext(new DbContextOptionsBuilder<EventContext>().UseSalesforce(LiveSettings.CreateConfig()).Options))
        {
            writes.Events.Add(new LiveEvent { Message = _runName + "-rest", Amount = 3m });
            await writes.SaveChangesAsync();
        }

        List<LiveEvent> mine;
        while ((mine = received.Where(e => e.Message?.StartsWith(_runName) == true).ToList()).Count < 2 && !subscription.IsCompleted)
        {
            await Task.Delay(500);
        }

        await stop.CancelAsync();
        try
        {
            await subscription;
        }
        catch (OperationCanceledException)
        {
        }

        var viaPubSub = Assert.Single(mine, e => e.Message == _runName + "-pubsub");
        Assert.Equal(12.5m, viaPubSub.Amount);
        Assert.Equal(new DateOnly(2026, 12, 24), viaPubSub.Due);
        Assert.Equal(at, viaPubSub.At);
        Assert.Equal(3m, Assert.Single(mine, e => e.Message == _runName + "-rest").Amount);
    }

    /// <summary>A managed subscription per framework: the frameworks' test runs go in parallel, and it has one subscriber at a time.</summary>
    private static readonly string ManagedSubscription = "EfLive_Managed_" + Environment.Version.Major;

#pragma warning disable SFEXP001 // Managed subscriptions are experimental.
    [LiveOrgSetupFact]
    public async Task Managed_subscriptions_resume_where_they_left_off()
    {
        // The Platform Event and a managed subscription on it.
        await EnsureLiveEventAsync();
        await using (var setup = LiveSettings.CreateServices())
        {
            var tooling = setup.GetRequiredService<ISalesforceToolingClient>();
            if (await tooling.FindManagedEventSubscriptionAsync(ManagedSubscription) == null)
            {
                await tooling.CreateManagedEventSubscriptionAsync(ManagedSubscription, "/event/EfLive_Event__e");

                // A new subscription takes a moment to become available to the Pub/Sub API.
                await Task.Delay(TimeSpan.FromSeconds(60));
            }
        }

        var config = LiveSettings.CreateConfig();
        await using var services = new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddPubSubClient().Services
            .AddDbContext<EventContext>(o => o.UseSalesforce(LiveSettings.CreateConfig()))
            .BuildServiceProvider();

        // Reads until an event with the message arrives (other runs' events may come first), then asks for the next one
        // for a moment, as a consumer that processed it would (that commits it), and stops.
        async Task<List<string?>> ReadUntilAsync(string message)
        {
            await using var scope = services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<EventContext>();
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var seen = new List<string?>();
            try
            {
                await foreach (var e in context.Events.SubscribeManagedAsync(ManagedSubscription, new SalesforceManagedSubscribeOptions { MaxReconnectAttempts = 8 }, stop.Token))
                {
                    seen.Add(e.Entity.Message);
                    if (e.Entity.Message == message)
                    {
                        stop.CancelAfter(TimeSpan.FromSeconds(3));
                    }
                }
            }
            catch (OperationCanceledException) when (seen.Contains(message))
            {
            }

            return seen;
        }

        async Task PublishAsync(string message)
        {
            await using var scope = services.CreateAsyncScope();
            var results = await scope.ServiceProvider.GetRequiredService<EventContext>().Events.PublishAsync([new LiveEvent { Message = message }]);
            Assert.True(results.Single().IsSuccess, results.Single().Error);
        }

        // Catch up first, so earlier runs' events don't matter; then receive one event live.
        var first = _runName + "-managed-1";
        var reading = Task.Run(() => ReadUntilAsync(first));
        await Task.Delay(TimeSpan.FromSeconds(5));
        await PublishAsync(first);
        Assert.Contains(first, await reading);

        // Published while nobody listens: the next subscription resumes after the committed position and gets it.
        var second = _runName + "-managed-2";
        await PublishAsync(second);
        var resumed = await ReadUntilAsync(second);
        output.WriteLine($"Resumed with: {string.Join(", ", resumed)}");
        Assert.Contains(second, resumed);
    }
#pragma warning restore SFEXP001

    private class EventContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveEvent> Events => Set<LiveEvent>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<LiveEvent>(b =>
            {
                b.ToSalesforceObject("EfLive_Event__e");
                b.Property(e => e.Message).HasSalesforceFieldName("Message__c");
                b.Property(e => e.Amount).HasSalesforceFieldName("Amount__c");
                b.Property(e => e.Due).HasSalesforceFieldName("Due__c");
                b.Property(e => e.At).HasSalesforceFieldName("At__c");
            });
    }

    private class LiveEvent
    {
        public string? Id { get; set; }
        public string? Message { get; set; }
        public decimal? Amount { get; set; }
        public DateOnly? Due { get; set; }
        public DateTime? At { get; set; }
    }

    [LiveOrgSetupFact]
    public async Task Tooling_API_sets_up_the_org()
    {
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>();
        var client = services.GetRequiredService<ISalesforceClient>();

        // Anonymous Apex reports compile problems instead of throwing.
        Assert.True((await tooling.ExecuteAnonymousAsync("Integer i = 1 + 1;")).IsSuccess);
        Assert.Contains("Illegal assignment", (await tooling.ExecuteAnonymousAsync("Integer i = 'x';")).CompileProblem);

        // Change Data Capture, turned on and back off (Contact, left as it was found).
        var wasEnabled = await tooling.IsChangeDataCaptureEnabledAsync("Contact");
        try
        {
            await tooling.EnableChangeDataCaptureAsync("Contact");
            Assert.True(await tooling.IsChangeDataCaptureEnabledAsync("Contact"));
        }
        finally
        {
            if (!wasEnabled)
            {
                await tooling.DisableChangeDataCaptureAsync("Contact");
            }
        }

        Assert.Equal(wasEnabled, await tooling.IsChangeDataCaptureEnabledAsync("Contact"));

        // An Apex REST class, deployed, called and removed.
        const string className = "EfCoreLiveEcho";
        foreach (var leftover in await tooling.QueryAsync($"SELECT Id FROM ApexClass WHERE Name = '{className}'"))
        {
            await tooling.DeleteAsync("ApexClass", leftover.GetProperty("Id").GetString()!);
        }

        var classId = await tooling.CreateAsync("ApexClass", new Dictionary<string, object?>
        {
            ["Name"] = className,
            ["Body"] = "@RestResource(urlMapping='/efcorelive/*') global with sharing class EfCoreLiveEcho { "
                       + "@HttpPost global static String echo(String name) { return 'Hello ' + name; } }"
        });
        try
        {
            Assert.Equal("Hello EF", await client.CallApexAsync<string>(HttpMethod.Post, "efcorelive/echo", new { name = "EF" }));
        }
        finally
        {
            await tooling.DeleteAsync("ApexClass", classId);
        }
    }

    /// <remarks>
    /// Enables Change Data Capture for Account if it isn't (through the Tooling API), unless org setup is turned off: then
    /// it must be enabled already.
    /// </remarks>
    [LiveFact]
    public async Task Change_Data_Capture_streams_typed_changes()
    {
        var config = LiveSettings.CreateConfig();
        await using var services = new ServiceCollection()
            .AddSalesforce(c =>
            {
                c.DomainUrl = config.DomainUrl;
                c.ApiVersion = config.ApiVersion;
                c.Authentication = config.Authentication;
            })
            .AddRestClient()
            .AddPubSubClient().Services
            .AddDbContext<LiveContext>(o => o.UseSalesforce())
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<LiveContext>();
        if (LiveSettings.OrgSetupEnabled)
        {
            await using var setup = LiveSettings.CreateServices();
            if (await setup.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>().EnableChangeDataCaptureAsync("Account"))
            {
                // Just enabled: give Salesforce time to start publishing the object's changes.
                output.WriteLine("Enabled Change Data Capture for Account; waiting for it to take effect.");
                await Task.Delay(TimeSpan.FromSeconds(60));
            }
        }

        // Every change is buffered (other activity in the org may show up too) and filtered once the Id is known.
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var received = new System.Collections.Concurrent.ConcurrentQueue<SalesforceEntityChange<LiveAccount>>();
        var subscribed = new TaskCompletionSource();
        var subscription = Task.Run(async () =>
        {
            await using var stream = context.Accounts.SubscribeChangesAsync(cancellationToken: stop.Token).GetAsyncEnumerator(stop.Token);
            var next = stream.MoveNextAsync();
            subscribed.SetResult();
            while (await next)
            {
                received.Enqueue(stream.Current);
                next = stream.MoveNextAsync();
            }
        });

        await subscribed.Task;
        await Task.Delay(TimeSpan.FromSeconds(5)); // the subscription starts at the latest event

        // A context of its own: the subscription's context is in use on the other thread.
        await using var writes = CreateContext();
        var account = new LiveAccount { Name = $"{_runName}-cdc", Description = "created by live tests" };
        writes.Accounts.Add(account);
        await writes.SaveChangesAsync();
        _createdIds.Add(account.Id);
        account.Description = null;
        await writes.SaveChangesAsync();
        writes.Accounts.Remove(account);
        await writes.SaveChangesAsync();

        List<SalesforceEntityChange<LiveAccount>> changes;
        while ((changes = received.Where(c => c.RecordIds.Contains(account.Id)).ToList()).Count < 3 && !subscription.IsCompleted)
        {
            await Task.Delay(500);
        }

        await stop.CancelAsync();
        try
        {
            await subscription;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Equal([SalesforceChangeType.Create, SalesforceChangeType.Update, SalesforceChangeType.Delete], changes.Select(c => c.ChangeType));
        Assert.Equal($"{_runName}-cdc", changes[0].Entity.Name);
        Assert.Contains("Description", changes[1].ChangedProperties);
        Assert.Null(changes[1].Entity.Description);
        Assert.All(changes, c => Assert.Equal(account.Id, c.Entity.Id));
    }

    private sealed class ReportRow
    {
        public string? AccountName { get; set; }

        [SalesforceReportColumn("Employees")]
        public int? Staff { get; set; }
    }

    [LiveFact]
    public async Task Reports_are_created_run_with_filters_and_read_as_rows()
    {
        await using var context = CreateContext();
        var accounts = Enumerable.Range(1, 3).Select(i => new LiveAccount { Name = $"{_runName}-report-{i}" }).ToList();
        context.Accounts.AddRange(accounts);
        await context.SaveChangesAsync();
        _createdIds.AddRange(accounts.Select(a => a.Id));

        // A number field the entity doesn't map, for the rows' conversion.
        await using var services = LiveSettings.CreateServices();
        await services.GetRequiredService<ISalesforceClient>().UpdateRecordsAsync(
            accounts.Select((a, i) => new SalesforceRecord("Account", a.Id, new Dictionary<string, object?> { ["NumberOfEmployees"] = (i + 1) * 10 })).ToList(),
            true);
        var reports = services.GetRequiredService<ISalesforceReportsClient>();
        var reportId = await reports.CreateReportAsync(System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            name = _runName,
            reportFormat = "TABULAR",
            reportType = new { type = "AccountList" },
            detailColumns = new[] { "ACCOUNT.NAME", "EMPLOYEES" },
            reportFilters = new[] { new { column = "ACCOUNT.NAME", @operator = "startsWith", value = LiveSettings.RecordPrefix } }
        }));
        try
        {
            // Narrowed to this run's records, synchronously and as an asynchronous instance.
            var filter = new SalesforceReportFilter("ACCOUNT.NAME", "startsWith", _runName + "-report-");
            // The rows and their employee counts (a second write) both shown.
            static bool Complete(SalesforceReportResult r) => r.Rows.Count == 3 && r.RowsAs<ReportRow>().All(x => x.Staff != null);
            var result = await RunUntilAsync(() => reports.RunReportAsync(reportId, new SalesforceReportRunOptions { Filters = [filter] }), Complete);
            var rows = result.RowsAs<ReportRow>().OrderBy(r => r.AccountName).ToList();
            Assert.Equal(accounts.Select(a => a.Name), rows.Select(r => r.AccountName));
            Assert.Equal([10, 20, 30], rows.Select(r => r.Staff));
            Assert.Equal(3, result.Aggregates[result.AggregateNames.ToList().IndexOf("RowCount")].As<int>());

            var later = await RunUntilAsync(() => reports.RunReportAsync(reportId, new SalesforceReportRunOptions { Filters = [filter], Asynchronous = true }), Complete);
            Assert.Equal(3, later.Rows.Count);
            var described = await reports.DescribeReportAsync(reportId);
            Assert.Equal(_runName, described.GetProperty("reportMetadata").GetProperty("name").GetString());
        }
        finally
        {
            await reports.DeleteReportAsync(reportId);
        }
    }

    [LiveFact]
    public async Task Polymorphic_parents_fields_are_projected_through_TYPEOF()
    {
        var account = await CreateAccountAsync("typeof");
        await using (var services = LiveSettings.CreateServices())
        {
            // Deleted with its Account.
            await services.GetRequiredService<ISalesforceClient>().CreateAsync("Task",
                new Dictionary<string, object?> { ["Subject"] = _runName + "-typeof", ["WhatId"] = account.Id });
        }

        await using var context = new PolymorphicContext(new DbContextOptionsBuilder<PolymorphicContext>()
            .UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);
        var row = await context.Tasks.Where(t => t.WhatId == account.Id)
            .Select(t => new { t.Subject, Account = (t.What.Value as PolyAccount)!.Name, Deal = (t.What.Value as PolyOpportunity)!.Name, Won = ((PolyOpportunity)t.What.Value!).IsWon })
            .SingleAsync();

        Assert.Equal((_runName + "-typeof", account.Name, (string?)null, false), (row.Subject, row.Account, row.Deal, row.Won));
    }

    private class PolymorphicContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<PolyTask> Tasks => Set<PolyTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PolyTask>().ToSalesforceObject("Task");
            modelBuilder.Entity<PolyAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<PolyOpportunity>().ToSalesforceObject("Opportunity");
        }
    }

    [SalesforcePolymorphic(typeof(PolyAccount), typeof(PolyOpportunity))]
    public readonly struct PolyWhat
    {
        public object? Value { get; }
        public PolyWhat(PolyAccount value) => Value = value;
        public PolyWhat(PolyOpportunity value) => Value = value;
    }

    public class PolyTask
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? WhatId { get; set; }
        public PolyWhat What { get; set; }
    }

    public class PolyAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    public class PolyOpportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public bool IsWon { get; set; }
    }

    /// <summary>
    /// Runs a report until it shows the records just written, for about 20 seconds (the last run may take longer):
    /// Salesforce's report engine can lag behind a write by a few seconds. Fails saying so if it never does.
    /// </summary>
    private static async Task<T> RunUntilAsync<T>(Func<Task<T>> run, Func<T, bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var result = await run();
            if (ready(result))
            {
                return result;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The report didn't show the records just written within 20 seconds (the report engine lags behind writes).");
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    [LiveFact]
    public async Task Matrix_reports_from_typed_metadata_read_their_cells()
    {
        await using var context = CreateContext();
        var accounts = new[] { ("Energy", "Prospect"), ("Energy", "Customer - Direct"), ("Media", "Prospect") }
            .Select((a, i) => (Account: new LiveAccount { Name = $"{_runName}-matrix-{i}" }, Industry: a.Item1, Type: a.Item2)).ToList();
        context.Accounts.AddRange(accounts.Select(a => a.Account));
        await context.SaveChangesAsync();
        _createdIds.AddRange(accounts.Select(a => a.Account.Id));

        await using var services = LiveSettings.CreateServices();
        await services.GetRequiredService<ISalesforceClient>().UpdateRecordsAsync(
            accounts.Select(a => new SalesforceRecord("Account", a.Account.Id,
                new Dictionary<string, object?> { ["Industry"] = a.Industry, ["Type"] = a.Type })).ToList(),
            true);
        var reports = services.GetRequiredService<ISalesforceReportsClient>();
        var reportId = await reports.CreateReportAsync(new SalesforceReportMetadata(_runName, "AccountList")
        {
            Format = SalesforceReportFormat.Matrix,
            DetailColumns = ["ACCOUNT.NAME"],
            GroupingsDown = [new("INDUSTRY")],
            GroupingsAcross = [new("TYPE")],
            Aggregates = ["RowCount"],
            Filters = [new("ACCOUNT.NAME", "startsWith", _runName + "-matrix-")]
        });
        try
        {
            // All three accounts' industry and type (an update after the insert) shown.
            static bool Complete(SalesforceReportResult r)
                => r.Cell(null, null).Aggregates[0].As<int>() == 3
                   && r.Groupings.Select(g => g.Label).Order().SequenceEqual(["Energy", "Media"])
                   && r.GroupingsAcross.Select(g => g.Label).Order().SequenceEqual(["Customer - Direct", "Prospect"]);
            var result = await RunUntilAsync(() => reports.RunReportAsync(reportId, new SalesforceReportRunOptions { IncludeDetails = false }), Complete);
            int Count(string industry, string? type)
                => result.Cell(result.Groupings.Single(g => g.Label == industry), type == null ? null : result.GroupingsAcross.Single(g => g.Label == type))
                    .Aggregates[0].As<int>();

            Assert.Equal(["Energy", "Media"], result.Groupings.Select(g => g.Label));
            Assert.Equal((1, 1, 2, 1), (Count("Energy", "Prospect"), Count("Energy", "Customer - Direct"), Count("Energy", null), Count("Media", "Prospect")));
            Assert.Equal(3, result.Cell(null, null).Aggregates[0].As<int>());

            // With details: the rows are at the crossings.
            var detailed = await RunUntilAsync(() => reports.RunReportAsync(reportId), r => Complete(r) && r.Rows.Count == 3);
            Assert.Equal(3, detailed.Rows.Count);
            Assert.Equal(2, detailed.Groupings.Single(g => g.Label == "Energy").Rows.Count);
        }
        finally
        {
            await reports.DeleteReportAsync(reportId);
        }
    }

    [LiveFact]
    public async Task Dashboards_are_created_refreshed_and_read()
    {
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var reports = services.GetRequiredService<ISalesforceReportsClient>();

        // A dashboard needs a folder; the org's own dashboards show what components read like.
        var folder = (await client.ExecuteSoqlAsync("SELECT Id FROM Folder WHERE Type = 'Dashboard' LIMIT 1")).Records.Select(r => r.GetProperty("Id").GetString()).FirstOrDefault();
        if (folder == null)
        {
            output.WriteLine("The org has no dashboard folder: nothing to create a dashboard in.");
            return;
        }

        var id = await reports.CreateDashboardAsync(_runName, folder);
        try
        {
            var created = await reports.GetDashboardAsync(id);
            Assert.Equal((_runName, folder), (created.Name, created.FolderId));
            Assert.Empty(created.Components);

            var refreshed = await reports.RefreshDashboardAsync(id);
            Assert.Equal(id[..15], refreshed.Id[..15]);
            Assert.Equal(_runName, (await reports.DescribeDashboardAsync(id)).GetProperty("name").GetString());
        }
        finally
        {
            // Not hiding the test's own failure.
            try
            {
                await reports.DeleteDashboardAsync(id);
            }
            catch (Exception e)
            {
                output.WriteLine($"Deleting dashboard {id} failed: {e.Message}");
            }
        }

        var existing = (await client.ExecuteSoqlAsync($"SELECT Id FROM Dashboard WHERE Id != '{id}' LIMIT 1")).Records
            .Select(r => r.GetProperty("Id").GetString()!).FirstOrDefault();
        if (existing != null)
        {
            var dashboard = await reports.GetDashboardAsync(existing);
            Assert.All(dashboard.Components, c => Assert.False(string.IsNullOrEmpty(c.Id)));
            Assert.All(dashboard.Components, c => Assert.True(c.Result != null || c.Status.DataStatus != null));
            output.WriteLine($"{dashboard.Name}: {string.Join(", ", dashboard.Components.Select(c => $"{c.Header} ({c.Status.DataStatus})"))}");
        }
    }

    [LiveFact]
    public async Task Dashboard_components_are_saved_refreshed_and_read()
    {
        await using var context = CreateContext();
        var accounts = new[] { "Energy", "Energy", "Media" }.Select((industry, i) => (Account: new LiveAccount { Name = $"{_runName}-dash-{i}" }, Industry: industry)).ToList();
        context.Accounts.AddRange(accounts.Select(a => a.Account));
        await context.SaveChangesAsync();
        _createdIds.AddRange(accounts.Select(a => a.Account.Id));

        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        await client.UpdateRecordsAsync(
            accounts.Select(a => new SalesforceRecord("Account", a.Account.Id, new Dictionary<string, object?> { ["Industry"] = a.Industry })).ToList(), true);
        var folder = (await client.ExecuteSoqlAsync("SELECT Id FROM Folder WHERE Type = 'Dashboard' LIMIT 1")).Records.Select(r => r.GetProperty("Id").GetString()).FirstOrDefault();
        if (folder == null)
        {
            output.WriteLine("The org has no dashboard folder: nothing to create a dashboard in.");
            return;
        }

        var reports = services.GetRequiredService<ISalesforceReportsClient>();
        var reportId = await reports.CreateReportAsync(new SalesforceReportMetadata(_runName, "AccountList")
        {
            Format = SalesforceReportFormat.Summary,
            DetailColumns = ["ACCOUNT.NAME"],
            GroupingsDown = [new("INDUSTRY")],
            Aggregates = ["RowCount"],
            Filters = [new("ACCOUNT.NAME", "startsWith", _runName + "-dash-")]
        });
        string? dashboardId = null;
        try
        {
            dashboardId = await reports.CreateDashboardAsync(_runName, folder);
            var saved = await reports.UpdateDashboardAsync(dashboardId, new SalesforceDashboardUpdate
            {
                Description = "Saved by the live tests",
                Components =
                [
                    new(reportId, SalesforceDashboardVisualization.Bar)
                    {
                        Header = "By industry", Groupings = [new("INDUSTRY") { SortOrder = "Desc", SortAggregate = "RowCount" }]
                    },
                    new(reportId, SalesforceDashboardVisualization.Metric) { Header = "Accounts", Position = null }
                ]
            });
            Assert.Equal(["By industry", "Accounts"], saved.Components.Select(c => c.Header));
            Assert.Equal(["Bar", "Metric"], saved.Components.Select(c => c.VisualizationType));
            Assert.Equal([new SalesforceDashboardPosition(0, 0, 4, 8), new SalesforceDashboardPosition(4, 0, 4, 8)], saved.Components.Select(c => c.Position));

            // The components' data, once refreshed.
            var dashboard = await reports.RefreshDashboardAsync(dashboardId);
            var (byIndustry, total) = (dashboard.Components.Single(c => c.Header == "By industry"), dashboard.Components.Single(c => c.Header == "Accounts"));
            Assert.Equal("DATA", byIndustry.Status.DataStatus);
            Assert.Equal(["Energy", "Media"], byIndustry.Result!.Groupings.Select(g => g.Label));
            Assert.Equal(3, total.Result!.Aggregates[0].As<int>());

            // Saving again replaces them.
            var replaced = await reports.UpdateDashboardAsync(dashboardId, new SalesforceDashboardUpdate
            {
                Name = _runName + " (renamed)",
                Components = [new(reportId, SalesforceDashboardVisualization.Donut) { Groupings = [new("INDUSTRY")], Position = new(0, 0, 12, 6) }]
            });
            Assert.Equal((_runName + " (renamed)", "Donut", new SalesforceDashboardPosition(0, 0, 12, 6)),
                (replaced.Name, replaced.Components.Single().VisualizationType, replaced.Components.Single().Position));
        }
        finally
        {
            try
            {
                if (dashboardId != null)
                {
                    await reports.DeleteDashboardAsync(dashboardId);
                }
            }
            finally
            {
                await reports.DeleteReportAsync(reportId);
            }
        }
    }

    [LiveFact]
    public async Task ExecuteUpdate_computes_values_from_each_record()
    {
        await using var context = CreateContext();
        var accounts = Enumerable.Range(0, 3).Select(i => new LiveAccount { Name = $"{_runName}-computed-{i}" }).ToList();
        foreach (var account in accounts)
        {
            account.Contacts.Add(new LiveContact { LastName = "c" + account.Name![^1] });
        }

        context.Accounts.AddRange(accounts);
        await context.SaveChangesAsync();
        _createdIds.AddRange(accounts.Select(a => a.Id));

        // From the record's fields (and a variable), through collections and through a bulk job.
        var suffix = "-x";
        var updated = await context.Contacts.Where(c => c.Account!.Name!.StartsWith(_runName + "-computed-"))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastName, c => c.LastName + "@" + c.AccountId + suffix));
        Assert.Equal(3, updated);
        Assert.Equal(3, await context.Contacts.Where(c => c.Account!.Name!.StartsWith(_runName + "-computed-")).WithBulkApi()
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastName, c => c.LastName + "!")));

        var names = await context.Contacts.AsNoTracking().Where(c => c.Account!.Name!.StartsWith(_runName + "-computed-"))
            .Select(c => c.LastName).ToListAsync();
        Assert.Equal(accounts.Select(a => $"c{a.Name![^1]}@{a.Id}-x!").Order(), names.Order());

        // From a parent's field: EF Core joins Account in, and its Name is read with the Ids.
        Assert.Equal(3, await context.Contacts.Where(c => c.Account!.Name!.StartsWith(_runName + "-computed-"))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastName, c => c.Account!.Name)));
        var parentNames = await context.Contacts.AsNoTracking().Where(c => c.Account!.Name!.StartsWith(_runName + "-computed-"))
            .Select(c => new { c.LastName, Account = c.Account!.Name }).ToListAsync();
        Assert.All(parentNames, n => Assert.Equal(n.Account, n.LastName));
    }

    [LiveFact]
    public async Task Large_SaveChanges_go_through_Bulk_API_jobs()
    {
        await using var context = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseBulkApi(minimumRecords: 20))
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var accounts = Enumerable.Range(0, 25).Select(i => new LiveAccount { Name = $"{_runName}-bulksave-{i:00}" }).ToList();
        foreach (var account in accounts)
        {
            account.Contacts.Add(new LiveContact { LastName = account.Name + "-contact" });
        }

        try
        {
            // Accounts, then their contacts (which reference them): a job each.
            context.Accounts.AddRange(accounts);
            Assert.Equal(50, await context.SaveChangesAsync());
            _createdIds.AddRange(accounts.Select(a => a.Id));
            Assert.All(accounts, a => Assert.Equal(a.Id, a.Contacts.Single().AccountId));

            var loaded = await context.Contacts.AsNoTracking().Where(c => c.LastName!.StartsWith(_runName + "-bulksave-")).ToListAsync();
            Assert.Equal(accounts.ToDictionary(a => a.Contacts.Single().Id, a => a.Id), loaded.ToDictionary(c => c.Id, c => c.AccountId));

            // Contacts have no concurrency token: their updates and deletes are jobs too.
            foreach (var contact in accounts.Select(a => a.Contacts.Single()))
            {
                contact.LastName += "-updated";
            }

            Assert.Equal(25, await context.SaveChangesAsync());
            Assert.Equal(25, await context.Contacts.CountAsync(c => c.LastName!.EndsWith("-updated") && c.LastName.StartsWith(_runName)));

            context.Contacts.RemoveRange(accounts.Select(a => a.Contacts.Single()));
            Assert.Equal(25, await context.SaveChangesAsync());
            Assert.Equal(0, await context.Contacts.CountAsync(c => c.LastName!.StartsWith(_runName + "-bulksave-")));
        }
        finally
        {
            await context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-bulksave-")).WithBulkApi().ExecuteDeleteAsync();
        }
    }

    [LiveFact]
    public async Task Bulk_API_jobs_insert_update_and_delete()
    {
        await using var context = CreateContext();
        var accounts = Enumerable.Range(0, 50)
            .Select(i => new LiveAccount { Name = $"{_runName}-bulk-{i:00}", Description = i % 2 == 0 ? "even, \"quoted\"" : null })
            .ToList();

        try
        {
            Assert.Equal(50, await context.Accounts.BulkInsertAsync(accounts));
            Assert.All(accounts, a => Assert.StartsWith("001", a.Id));
            _createdIds.AddRange(accounts.Select(a => a.Id));

            // Each entity got its own record's Id.
            var loaded = await context.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(_runName + "-bulk-")).ToDictionaryAsync(a => a.Id);
            Assert.All(accounts, a => Assert.Equal(a.Name, loaded[a.Id].Name));
            Assert.Equal("even, \"quoted\"", loaded[accounts[0].Id].Description);

            // Read back through a query job, too.
            var bulkLoaded = await context.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(_runName + "-bulk-")).WithBulkApi().ToListAsync();
            Assert.Equal(loaded.Keys.Order(), bulkLoaded.Select(a => a.Id).Order());
            Assert.All(bulkLoaded, a => Assert.Equal(loaded[a.Id].Description, a.Description));
            Assert.All(bulkLoaded, a => Assert.Equal(loaded[a.Id].CreatedDate, a.CreatedDate));

            // And with the result pages downloaded in parallel.
            await using (var parallel = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
                             .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseBulkApi(options: new SalesforceBulkOptions { MaxParallelDownloads = 4 }))
                             .Options))
            {
                var parallelLoaded = await parallel.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(_runName + "-bulk-")).WithBulkApi().ToListAsync();
                Assert.Equal(loaded.Keys.Order(), parallelLoaded.Select(a => a.Id).Order());
            }

            var updated = await context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-bulk-"))
                .WithBulkApi().ExecuteUpdateAsync(s => s.SetProperty(a => a.Description, (string?)null));
            Assert.Equal(50, updated);
            // (Description is a long text area, which SOQL can't filter by.)
            Assert.All(await context.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(_runName + "-bulk-")).ToListAsync(),
                a => Assert.Null(a.Description));

            var deleted = await context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-bulk-")).WithBulkApi().ExecuteDeleteAsync();
            Assert.Equal(50, deleted);
            Assert.Equal(0, await context.Accounts.CountAsync(a => a.Name!.StartsWith(_runName + "-bulk-")));
        }
        finally
        {
            output.WriteLine($"Bulk test records: {accounts.Count(a => a.Id != null)} with Ids");
        }
    }

    [LiveFact]
    public async Task Bulk_update_and_delete()
    {
        await CreateAccountAsync("bulk-1");
        await CreateAccountAsync("bulk-2");

        await using var context = CreateContext();
        var prefix = _runName + "-bulk-";

        Assert.Equal(2, await context.Accounts.Where(a => a.Name!.StartsWith(prefix))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Description, "bulk updated")));
        // Description is a long text area, which SOQL can't filter: check on the client.
        Assert.All(await context.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(prefix)).ToListAsync(),
            a => Assert.Equal("bulk updated", a.Description));

        Assert.Equal(2, await context.Accounts.Where(a => a.Name!.StartsWith(prefix)).ExecuteDeleteAsync());
        Assert.False(await context.Accounts.AnyAsync(a => a.Name!.StartsWith(prefix)));
    }

    [LiveFact]
    public async Task Large_save_as_a_composite_graph()
    {
        // 15 inserts with read-backs exceed one composite request (25), so they go out as one graph.
        await using var context = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Always))
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        var accounts = Enumerable.Range(0, 15).Select(i => new LiveAccount { Name = $"{_runName}-graph-{i}" }).ToList();
        context.Accounts.AddRange(accounts);
        Assert.Equal(15, await context.SaveChangesAsync());
        _createdIds.AddRange(accounts.Select(a => a.Id));

        Assert.All(accounts, a => Assert.StartsWith("001", a.Id));
        Assert.All(accounts, a => Assert.NotEqual(default, a.LastModifiedDate));

        // A failing graph saves nothing: one invalid account (no Name) among valid ones.
        context.Accounts.AddRange(Enumerable.Range(0, 14).Select(i => new LiveAccount { Name = $"{_runName}-graph-fail-{i}" }));
        context.Accounts.Add(new LiveAccount());
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        await using var check = CreateContext();
        Assert.Equal(0, await check.Accounts.CountAsync(a => a.Name!.StartsWith(_runName + "-graph-fail-")));
    }

    [LiveFact]
    public async Task By_default_a_large_mixed_save_is_one_graph()
    {
        var account = await CreateAccountAsync("mixed");
        await using (var setup = CreateContext())
        {
            setup.Contacts.AddRange(Enumerable.Range(0, 20).Select(i => new LiveContact { LastName = $"Mixed-{i:00}", AccountId = account.Id }));
            await setup.SaveChangesAsync();
        }

        // Updates and deletes (contacts have no concurrency token), and new parents with children: one graph.
        await using var context = CreateContext();
        var contacts = await context.Contacts.Where(c => c.AccountId == account.Id).OrderBy(c => c.LastName).ToListAsync();
        contacts.Take(10).ToList().ForEach(c => c.LastName += "-updated");
        context.Contacts.RemoveRange(contacts.Skip(15));
        var parents = Enumerable.Range(0, 8).Select(i => new LiveAccount { Name = $"{_runName}-mixed-new-{i}" }).ToList();
        context.Contacts.AddRange(parents.Select(p => new LiveContact { LastName = "Graph", Account = p }));

        Assert.Equal(10 + 5 + 16, await context.SaveChangesAsync());
        _createdIds.AddRange(parents.Select(p => p.Id));

        await using (var check = CreateContext())
        {
            var names = await check.Contacts.Where(c => c.AccountId == account.Id).Select(c => c.LastName!).ToListAsync();
            Assert.Equal(15, names.Count);
            Assert.Equal(10, names.Count(n => n.EndsWith("-updated")));
            Assert.Equal(8, await check.Contacts.CountAsync(c => c.Account!.Name!.StartsWith(_runName + "-mixed-new-")));
        }

        // A failing record fails the whole graph: the updates and inserts with it aren't saved.
        contacts.Take(15).ToList().ForEach(c => c.LastName = "second graph");
        context.Accounts.AddRange(Enumerable.Range(0, 15).Select(i => new LiveAccount { Name = $"{_runName}-mixed-rolledback-{i}" }));
        context.Contacts.Add(new LiveContact { AccountId = account.Id });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        await using var after = CreateContext();
        Assert.Equal(0, await after.Contacts.CountAsync(c => c.AccountId == account.Id && c.LastName == "second graph"));
        Assert.Equal(0, await after.Accounts.CountAsync(a => a.Name!.StartsWith(_runName + "-mixed-rolledback-")));
    }

    [LiveFact]
    public async Task Large_saves_checked_for_concurrency_are_not_sent_as_graphs()
    {
        await using (var setup = CreateContext())
        {
            setup.Accounts.AddRange(Enumerable.Range(0, 30).Select(i => new LiveAccount { Name = $"{_runName}-checked-{i}" }));
            await setup.SaveChangesAsync();
            _createdIds.AddRange(setup.Accounts.Local.Select(a => a.Id));
        }

        // Accounts have a concurrency token: by default, the save uses requests that check it.
        await using var context = CreateContext();
        var accounts = await context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-checked-")).ToListAsync();
        accounts.ForEach(a => a.Description = "checked");
        Assert.Equal(30, await context.SaveChangesAsync());

        await using (var other = CreateContext())
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            var theirs = await other.Accounts.SingleAsync(a => a.Id == accounts[3].Id);
            theirs.Description = "their change";
            await other.SaveChangesAsync();
        }

        accounts.ForEach(a => a.Description = "checked again");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        // Asked for graphs: fails before sending anything, rather than as Salesforce's rejection of the graph.
        await using var graphs = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Always))
            .Options);
        var reloaded = await graphs.Accounts.Where(a => a.Name!.StartsWith(_runName + "-checked-")).ToListAsync();
        reloaded.ForEach(a => a.Description = "in a graph");
        Assert.Contains("can't save changes checked for concurrency", (await Assert.ThrowsAsync<InvalidOperationException>(() => graphs.SaveChangesAsync())).Message);
    }

    [LiveFact]
    public async Task Large_save_through_sObject_Collections()
    {
        // 25 accounts with read-backs and 25 contacts exceed one composite request: collections, parents first (graphs
        // turned off: by default, a save this size is one graph).
        await using var context = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Never))
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var accounts = Enumerable.Range(0, 25).Select(i => new LiveAccount { Name = $"{_runName}-coll-{i}" }).ToList();
        var contacts = accounts.Select(a => new LiveContact { LastName = "Coll", Account = a }).ToList();
        context.Contacts.AddRange(contacts);

        Assert.Equal(50, await context.SaveChangesAsync());
        _createdIds.AddRange(accounts.Select(a => a.Id));

        Assert.All(accounts, a => Assert.StartsWith("001", a.Id));
        Assert.All(accounts, a => Assert.NotEqual(default, a.LastModifiedDate));
        Assert.All(contacts, c => Assert.Equal(c.Account!.Id, c.AccountId));

        await using (var check = CreateContext())
        {
            var counts = await check.Accounts.Where(a => a.Name!.StartsWith(_runName + "-coll-"))
                .Select(a => new { a.Name, Contacts = a.Contacts.Count() })
                .ToListAsync();
            Assert.Equal(25, counts.Count);
            Assert.All(counts, c => Assert.Equal(1, c.Contacts));
        }

        // Contacts have no concurrency token: updated and deleted 200 at a time.
        contacts.ForEach(c => c.LastName = "Renamed");
        Assert.Equal(25, await context.SaveChangesAsync());
        context.Contacts.RemoveRange(contacts);
        Assert.Equal(25, await context.SaveChangesAsync());

        await using var after = CreateContext();
        Assert.Equal(0, await after.Contacts.CountAsync(c => c.Account!.Name!.StartsWith(_runName + "-coll-")));
    }

    [LiveFact]
    public async Task Concurrent_delete_is_detected()
    {
        var created = await CreateAccountAsync("delete-race");

        await using var first = CreateContext();
        await using var second = CreateContext();
        var mine = await first.Accounts.SingleAsync(a => a.Id == created.Id);
        var theirs = await second.Accounts.SingleAsync(a => a.Id == created.Id);

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        theirs.Description = "their change";
        await second.SaveChangesAsync();

        first.Accounts.Remove(mine);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());

        // Not modified since loaded: the guarded delete goes through.
        await using var third = CreateContext();
        third.Accounts.Remove(await third.Accounts.SingleAsync(a => a.Id == created.Id));
        await third.SaveChangesAsync();
        Assert.False(await third.Accounts.AnyAsync(a => a.Id == created.Id));
    }

    [LiveFact]
    public async Task FromSoql_composes_with_LINQ()
    {
        await CreateAccountAsync("raw-b");
        await CreateAccountAsync("raw-a");
        await CreateAccountAsync("raw-c");

        await using var context = CreateContext();
        var pattern = _runName + "-raw-%";
        var raw = () => context.Accounts.FromSoql(
            $"SELECT Id, Name, Description, CreatedDate, LastModifiedDate FROM Account WHERE Name LIKE {pattern} WITH USER_MODE");

        var names = await raw().Where(a => !a.Name!.EndsWith("-c")).OrderByDescending(a => a.Name).Take(5).Select(a => a.Name).ToListAsync();
        Assert.Equal([_runName + "-raw-b", _runName + "-raw-a"], names);
        Assert.Equal(3, await raw().CountAsync());
        Assert.Equal(_runName + "-raw-a", (await raw().OrderBy(a => a.Name).FirstAsync()).Name);
    }

    [LiveFact]
    public async Task Binary_content_round_trips()
    {
        await using var context = CreateContext();
        var content = System.Text.Encoding.UTF8.GetBytes("hello from the live tests " + _runName);
        var version = new LiveContentVersion { Title = _runName, PathOnClient = "live.txt", VersionData = content };
        context.ContentVersions.Add(version);
        await context.SaveChangesAsync();

        try
        {
            Assert.NotNull(version.ContentDocumentId);

            await using var check = CreateContext();
            var loaded = await check.ContentVersions.SingleAsync(v => v.Id == version.Id);
            Assert.Equal(content, loaded.VersionData);
        }
        finally
        {
            await using var cleanup = CreateContext();
            var client = cleanup.GetInfrastructure().GetRequiredService<ISalesforceClient>();
            if (version.ContentDocumentId != null)
            {
                await client.DeleteAsync("ContentDocument", version.ContentDocumentId);
            }
        }
    }

    [LiveFact]
    public async Task Binary_content_is_saved_and_replaced_as_files()
    {
        var account = await CreateAccountAsync("files");
        await using var context = new AttachmentContext(new DbContextOptionsBuilder<AttachmentContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), o => o.UseMultipartUploadsForBinaryContent(minimumBytes: 1024))
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        // SaveChanges: the large file as a file of its own, the small one as base64 in the composite request.
        var large = new LiveAttachment { Name = "large.bin", ParentId = account.Id, Body = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray() };
        var small = new LiveAttachment { Name = "small.txt", ParentId = account.Id, Body = "small"u8.ToArray() };
        context.AddRange(large, small);
        Assert.Equal(2, await context.SaveChangesAsync());
        Assert.All(new[] { large, small }, a => Assert.StartsWith("00P", a.Id));
        Assert.NotEqual(default, large.LastModifiedDate);

        async Task<byte[]> Download(string id)
        {
            await using var stream = await context.Attachments.OpenBinaryAsync(id, a => a.Body);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return copy.ToArray();
        }

        Assert.Equal(large.Body, await Download(large.Id));
        Assert.Equal("small"u8.ToArray(), await Download(small.Id));

        // New content of a saved record, through SaveChanges (with a rename) and with UpdateBinaryAsync.
        large.Name = "renamed.bin";
        large.Body = Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray();
        await context.SaveChangesAsync();
        Assert.Equal(large.Body, await Download(large.Id));

        var before = large.LastModifiedDate;
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await context.Attachments.UpdateBinaryAsync(large.Id, a => a.Body, new MemoryStream("streamed"u8.ToArray()), "streamed.txt");
        Assert.Equal("streamed"u8.ToArray(), await Download(large.Id));
        Assert.True(large.LastModifiedDate > before);

        // The tracked copy's token was read back: saving it again isn't a conflict.
        large.Name = "after-stream.txt";
        large.Body = null;
        context.Entry(large).Property(a => a.Body).IsModified = false;
        await context.SaveChangesAsync();
    }

    private class AttachmentContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveAttachment> Attachments => Set<LiveAttachment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<LiveAttachment>(b =>
            {
                b.ToSalesforceObject("Attachment");
                b.Property(a => a.LastModifiedDate).IsConcurrencyToken();
            });
    }

    private class LiveAttachment
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? ParentId { get; set; }
        public byte[]? Body { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    [LiveFact]
    public async Task Picklist_labels_and_formatted_values_are_read_and_filtered()
    {
        await using var context = new LabelContext(new DbContextOptionsBuilder<LabelContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var account = new LabeledAccount { Name = $"{_runName}-labels", Industry = "Energy", AnnualRevenue = 1234567.5m };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        var row = await context.Accounts
            .Where(a => a.Id == account.Id && EF.Functions.ToLabel(a.Industry) != null)
            .Select(a => new { a.Industry, Label = EF.Functions.ToLabel(a.Industry), Revenue = EF.Functions.Format(a.AnnualRevenue), Created = EF.Functions.Format(a.CreatedDate) })
            .SingleAsync();

        // The label is in the running user's language; the formatted values in their locale (a currency symbol, a date).
        Assert.Equal("Energy", row.Industry);
        Assert.False(string.IsNullOrEmpty(row.Label));
        Assert.Contains("234", row.Revenue);
        Assert.NotEqual(account.AnnualRevenue.ToString(), row.Revenue);
        Assert.False(string.IsNullOrEmpty(row.Created));
        Assert.True(await context.Accounts.AnyAsync(a => a.Id == account.Id && EF.Functions.ToLabel(a.Industry) == row.Label));
    }

    [LiveFact]
    public async Task A_keyed_connection_and_a_context_over_it_work()
    {
        var services = new ServiceCollection();
        services.AddKeyedSalesforceClient("live", c =>
        {
            var live = LiveSettings.CreateConfig();
            c.DomainUrl = live.DomainUrl;
            c.Authentication = live.Authentication;
        });
        services.AddDbContext<LabelContext>(o => o.UseSalesforce(s => s.UseConnection("live")));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var limits = await scope.ServiceProvider.GetRequiredKeyedService<ISalesforceClient>("live").GetLimitsAsync();
        Assert.True(limits.ContainsKey("DailyApiRequests"));

        var context = scope.ServiceProvider.GetRequiredService<LabelContext>();
        var name = $"{_runName}-keyed";
        var account = new LabeledAccount { Name = name };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        Assert.Equal(account.Id, (await context.Accounts.SingleAsync(a => a.Name == name)).Id);
        Assert.NotNull(provider.GetRequiredKeyedService<SalesforceApiLimits>("live").Used);
    }

    [LiveFact]
    public async Task Rollup_and_cube_return_subtotals()
    {
        await using var context = new LabelContext(new DbContextOptionsBuilder<LabelContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var name = $"{_runName}-rollup";
        var accounts = new[] { "Energy", "Energy", "Media" }.Select(i => new LabeledAccount { Name = name, Industry = i, AnnualRevenue = 100 }).ToList();
        context.Accounts.AddRange(accounts);
        await context.SaveChangesAsync();
        _createdIds.AddRange(accounts.Select(a => a.Id));

        var rows = await context.Accounts
            .Where(a => a.Name == name)
            .GroupBy(a => EF.Functions.Rollup(a.Industry))
            .Select(g => new { Industry = g.Key, Count = g.Count(), Revenue = g.Sum(a => a.AnnualRevenue), IsTotal = EF.Functions.Grouping(g.Key) })
            .ToListAsync();

        Assert.Equal([("Energy", 2, false), ("Media", 1, false), (null, 3, true)],
            rows.OrderBy(r => r.IsTotal).ThenBy(r => r.Industry).Select(r => (r.Industry, r.Count, r.IsTotal)));
        Assert.Equal(300, rows.Single(r => r.IsTotal).Revenue);

        var cube = await context.Accounts
            .Where(a => a.Name == name)
            .GroupBy(a => EF.Functions.Cube(new { a.Industry, a.Name }))
            .Select(g => new { g.Key.Industry, Count = g.Count(), AllIndustries = EF.Functions.Grouping(g.Key.Industry), AllNames = EF.Functions.Grouping(g.Key.Name) })
            .ToListAsync();
        Assert.Equal(3, cube.Single(r => r.AllIndustries && r.AllNames).Count);
        Assert.Equal(3, cube.Single(r => r.AllIndustries && !r.AllNames).Count);
    }

    [LiveFact]
    public async Task The_schema_deployment_validates_against_the_org()
    {
        // Check only: Salesforce validates the whole deployment (a new object, fields of every type, a lookup, the
        // permission set) without saving anything, so the org isn't changed.
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<ISalesforceToolingClient>();
        await using var context = new SchemaProbeContext(new DbContextOptionsBuilder<SchemaProbeContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        var result = await context.Database.EnsureSalesforceSchemaAsync(tooling,
            new SalesforceSchemaOptions { CheckOnly = true, PermissionSetName = "EFCore_Schema_Probe" });
        output.WriteLine(result.ToString());

        Assert.Equal(["EfSchemaProbe__c"], result.CreatedObjects);
        Assert.Contains("Account.EfSchemaProbeScore__c", result.CreatedFields);
        Assert.Contains("EfSchemaProbe__c.Account__c", result.CreatedFields);
        Assert.Contains("EfSchemaProbe__c.Status__c", result.CreatedFields);
        Assert.Contains("EfSchemaProbe__c.Location__c", result.CreatedFields);
        Assert.True(result.CheckOnly);
    }

    private class SchemaProbeContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SchemaProbeAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Score).HasSalesforceFieldName("EfSchemaProbeScore__c");
            });
            modelBuilder.Entity<SchemaProbe>(b =>
            {
                b.ToSalesforceObject("EfSchemaProbe__c");
                b.Property(p => p.Amount).HasSalesforceFieldName("Amount__c").HasPrecision(16, 2);
                b.Property(p => p.Paid).HasSalesforceFieldName("Paid__c");
                b.Property(p => p.DueDate).HasSalesforceFieldName("Due_Date__c");
                b.Property(p => p.SentAt).HasSalesforceFieldName("Sent_At__c");
                b.Property(p => p.At).HasSalesforceFieldName("At__c");
                b.Property(p => p.Status).HasSalesforceFieldName("Status__c");
                b.Property(p => p.Tags).HasSalesforceFieldName("Tags__c");
                b.Property(p => p.Code).HasSalesforceFieldName("Code__c").HasMaxLength(40).IsSalesforceExternalId();
                b.Property(p => p.Notes).HasSalesforceFieldName("Notes__c").HasMaxLength(1000);
                b.Property(p => p.AccountId).HasSalesforceFieldName("Account__c");
                b.ComplexProperty(p => p.Location);
                b.HasOne(p => p.Account).WithMany(a => a.Probes).HasForeignKey(p => p.AccountId);
            });
        }
    }

    private class SchemaProbeAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public int? Score { get; set; }
        public List<SchemaProbe> Probes { get; set; } = [];
    }

    private class SchemaProbe
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? Amount { get; set; }
        public bool Paid { get; set; }
        public DateOnly? DueDate { get; set; }
        public DateTime? SentAt { get; set; }
        public TimeOnly? At { get; set; }
        public SchemaProbeStatus? Status { get; set; }
        public SchemaProbeTags Tags { get; set; }
        public string? Code { get; set; }
        public string? Notes { get; set; }
        public string? AccountId { get; set; }
        public SchemaProbeAccount? Account { get; set; }
        public SalesforceGeolocation Location { get; set; } = new();
    }

    private enum SchemaProbeStatus
    {
        Draft,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Sent Out")] Sent
    }

    [Flags]
    private enum SchemaProbeTags
    {
        None = 0,
        Urgent = 1,
        Disputed = 2
    }

    [LiveFact]
    public async Task A_query_s_plan_is_explained()
    {
        await using var context = CreateContext();
        var name = _runName;

        var byId = await context.Database.ExplainAsync(context.Accounts.Where(a => a.Id == "001000000000001AAA"));
        var byName = await context.Database.ExplainAsync(context.Accounts.Where(a => a.Name == name));
        output.WriteLine(byId.ToString());
        output.WriteLine(byName.ToString());

        Assert.Equal("Index", byId.Chosen!.LeadingOperationType);
        Assert.NotEmpty(byName.Plans);
        Assert.All(byName.Plans, p => Assert.Equal("Account", p.ObjectName));
    }

    [LiveFact]
    public async Task Changes_since_a_sync_are_read()
    {
        await using var context = CreateContext();
        var since = DateTimeOffset.UtcNow.AddMinutes(-5);
        var account = new LiveAccount { Name = $"{_runName}-sync" };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        context.Accounts.Remove(account);
        await context.SaveChangesAsync();

        var changes = await context.Accounts.GetChangesAsync(since);
        output.WriteLine($"{changes.Updated.Count} updated, {changes.Deleted.Count} deleted ({string.Join(", ", changes.Deleted.Select(d => $"{d.Id} at {d.DeletedDate:O}"))}), covered until {changes.LatestDateCovered:O}; ours {account.Id}, since {since:O}");

        // Deletions are listed at once; Salesforce may cover updates only up to an earlier time (LatestDateCovered).
        Assert.Contains(changes.Deleted, d => d.Id == account.Id);
        Assert.True(changes.LatestDateCovered <= DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [LiveFact]
    public async Task GraphQL_reads_records_with_parents_and_children()
    {
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var name = $"{_runName}-graphql";
        var accountId = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = name, ["AnnualRevenue"] = 5000 });
        _createdIds.Add(accountId);
        await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = accountId });

        var response = await services.GetRequiredService<Sussman.Salesforce.GraphQL.ISalesforceGraphQLClient>().ExecuteAsync("""
            query account($name: String) {
              uiapi { query { Account(where: { Name: { eq: $name } }, first: 5) {
                edges { node { Id Name { value } AnnualRevenue { value } Owner { Name { value } } Contacts { edges { node { LastName { value } } } } } }
                totalCount
              } } }
            }
            """, new { name });

        var account = Assert.Single(response.Records("Account"));
        Assert.Equal((accountId, name), (account.GetProperty("Id").GetString(), account.GetProperty("Name").GetString()));
        Assert.Equal(5000, account.GetProperty("AnnualRevenue").GetDecimal());
        Assert.False(string.IsNullOrEmpty(account.GetProperty("Owner").GetProperty("Name").GetString()));
        Assert.Equal("Doe", account.GetProperty("Contacts")[0].GetProperty("LastName").GetString());
        Assert.Equal(1, response.TotalCount("Account"));

        // An aggregate query's groups, under uiapi.aggregate, with a variable named as written.
        var aggregate = await services.GetRequiredService<Sussman.Salesforce.GraphQL.ISalesforceGraphQLClient>().ExecuteAsync("""
            query count($Name: String) { uiapi { aggregate { Account(where: { Name: { eq: $Name } }) { edges { node { aggregate { Id { count { value } } } } } } } } }
            """, new { Name = name });
        output.WriteLine(aggregate.Data.GetRawText());
        Assert.Equal(1, Assert.Single(aggregate.Records("Account")).GetProperty("aggregate").GetProperty("Id").GetProperty("count").GetInt32());

        var error = await Assert.ThrowsAsync<Sussman.Salesforce.GraphQL.SalesforceGraphQLException>(() => services.GetRequiredService<Sussman.Salesforce.GraphQL.ISalesforceGraphQLClient>()
            .ExecuteAsync("query { uiapi { query { Account { edges { node { Nope { value } } } } } } }"));
        Assert.Contains("'Nope'", error.Message);
    }

    [LiveFact]
    public async Task SelectMany_Last_and_ElementAt_run_in_the_org()
    {
        await using var context = CreateContext();
        var name = $"{_runName}-many";
        var account = new LiveAccount { Name = name, Contacts = [new LiveContact { LastName = "Ann" }, new LiveContact { LastName = "Bob" }, new LiveContact { LastName = "Cid" }] };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        await using var query = CreateContext();
        var children = query.Accounts.Where(a => a.Name == name).SelectMany(a => a.Contacts).OrderBy(c => c.LastName);
        Assert.Equal(["Ann", "Bob", "Cid"], (await children.ToListAsync()).Select(c => c.LastName));
        Assert.Equal("Cid", (await children.LastAsync()).LastName);
        Assert.Equal("Bob", (await children.ElementAtAsync(1)).LastName);
        Assert.Equal(3, await query.Accounts.WithUserMode().Where(a => a.Name == name).SelectMany(a => a.Contacts).CountAsync());
    }

    [LiveFact]
    public async Task Null_lookups_in_semi_joins_and_anti_joins()
    {
        await using var context = new NullLookupContext(new DbContextOptionsBuilder<NullLookupContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var client = context.Database.GetSalesforceClient();
        var created = new List<(string Object, string Id)>();
        try
        {
            // Account a with a contact and an opportunity, account b with neither; a contact and an opportunity with no account.
            var a = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = $"{_runName}-a" });
            created.Add(("Account", a));
            var b = await client.CreateAsync("Account", new Dictionary<string, object?> { ["Name"] = $"{_runName}-b" });
            created.Add(("Account", b));
            var withAccount = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-with", ["AccountId"] = a });
            created.Add(("Contact", withAccount));
            var without = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-without" });
            created.Add(("Contact", without));
            foreach (var (suffix, accountId) in new[] { ("with", a), ("without", (string?)null) })
            {
                created.Add(("Opportunity", await client.CreateAsync("Opportunity", new Dictionary<string, object?>
                {
                    ["Name"] = $"{_runName}-{suffix}", ["StageName"] = "Prospecting", ["CloseDate"] = "2030-01-01", ["AccountId"] = accountId,
                })));
            }

            var run = _runName + "%";
            async Task<string> Contacts(string where)
            {
                var names = await context.Contacts.FromSoqlRaw($"SELECT Id, LastName, AccountId FROM Contact WHERE LastName LIKE '{run}' AND {where}")
                    .Select(c => c.LastName!.Substring(_runName.Length + 1)).ToListAsync();
                return string.Join(",", names.Order());
            }

            async Task<string> Accounts(string where)
            {
                var names = await context.Accounts.FromSoqlRaw($"SELECT Id, Name, Description, CreatedDate, LastModifiedDate FROM Account WHERE Name LIKE '{run}' AND {where}")
                    .Select(c => c.Name!.Substring(_runName.Length + 1)).ToListAsync();
                return string.Join(",", names.Order());
            }

            // Salesforce matches a null to a null among the inner query's values, as LINQ does: a null lookup is NOT IN a
            // query of Ids, IN a query whose values include a null, and the inner query's nulls don't empty a NOT IN (as
            // they would in SQL).
            var inner = $"Name LIKE '{run}'";
            Assert.Equal("with", await Contacts($"AccountId IN (SELECT Id FROM Account WHERE {inner})"));
            Assert.Equal("without", await Contacts($"AccountId NOT IN (SELECT Id FROM Account WHERE {inner})"));
            Assert.Equal("a", await Accounts($"Id IN (SELECT AccountId FROM Contact WHERE LastName LIKE '{run}')"));
            Assert.Equal("b", await Accounts($"Id NOT IN (SELECT AccountId FROM Contact WHERE LastName LIKE '{run}')"));
            Assert.Equal("a,b", await Accounts($"Id NOT IN (SELECT AccountId FROM Contact WHERE LastName = '{_runName}-without')"));
            Assert.Equal("with,without", await Contacts($"AccountId IN (SELECT AccountId FROM Opportunity WHERE {inner})"));
            Assert.Equal("", await Contacts($"AccountId NOT IN (SELECT AccountId FROM Opportunity WHERE {inner})"));
            Assert.Equal("without", await Contacts($"AccountId NOT IN (SELECT AccountId FROM Opportunity WHERE Name = '{_runName}-with')"));
            Assert.Equal("without", await Contacts($"AccountId IN (SELECT AccountId FROM Opportunity WHERE Name = '{_runName}-without')"));
            Assert.Equal("with", await Contacts($"AccountId NOT IN (SELECT AccountId FROM Opportunity WHERE Name = '{_runName}-without')"));

            // A null in an IN list matches a null lookup too, and SOQL's NOT isn't three-valued: NOT (AccountId IN ('001...'))
            // has the contact with no account.
            Assert.Equal("with,without", await Contacts($"AccountId IN (null, '{a}')"));
            Assert.Equal("", await Contacts($"AccountId NOT IN (null, '{a}')"));
            Assert.Equal("", await Contacts($"(NOT (AccountId IN (null, '{a}')))"));
            Assert.Equal("without", await Contacts("AccountId IN (null)"));
            Assert.Equal("with", await Contacts("AccountId NOT IN (null)"));
            Assert.Equal("without", await Contacts($"AccountId NOT IN ('{a}')"));
            Assert.Equal("without", await Contacts($"(NOT (AccountId IN ('{a}')))"));

            // The provider's LINQ forms, which the in-memory org evaluates the same way.
            var skip = _runName.Length + 1;
            async Task<string> Names(IQueryable<string?> query) => string.Join(",", (await query.ToListAsync()).Select(n => n![skip..]).Order());
            var mine = context.Contacts.Where(c => c.LastName!.StartsWith(_runName));
            var accounts = context.Accounts.Where(x => x.Name!.StartsWith(_runName));
            var opportunities = context.Opportunities.Where(o => o.Name!.StartsWith(_runName)).Select(o => o.AccountId);
            Assert.Equal("without", await Names(mine.Where(c => !context.Accounts.Any(x => x.Id == c.AccountId && x.Name!.StartsWith(_runName))).Select(c => c.LastName)));
            Assert.Equal("without", await Names(mine.Where(c => !accounts.Select(x => x.Id).Contains(c.AccountId!)).Select(c => c.LastName)));
            Assert.Equal("with", await Names(mine.Where(c => accounts.Select(x => x.Id).Contains(c.AccountId!)).Select(c => c.LastName)));
            Assert.Equal("a,b", await Names(accounts.Where(x => x.Contacts.All(c => c.LastName != _runName + "-without")).Select(x => x.Name)));
            Assert.Equal("b", await Names(accounts.Where(x => !x.Contacts.Any(c => c.LastName!.StartsWith(_runName))).Select(x => x.Name)));
            Assert.Equal("with,without", await Names(mine.Where(c => opportunities.Contains(c.AccountId)).Select(c => c.LastName)));
            Assert.Equal("", await Names(mine.Where(c => !opportunities.Contains(c.AccountId)).Select(c => c.LastName)));
            List<string?> withNull = [null, a];
            List<string?> onlyA = [a];
            Assert.Equal("with,without", await Names(mine.Where(c => withNull.Contains(c.AccountId)).Select(c => c.LastName)));
            Assert.Equal("", await Names(mine.Where(c => !withNull.Contains(c.AccountId)).Select(c => c.LastName)));
            Assert.Equal("without", await Names(mine.Where(c => !onlyA.Contains(c.AccountId)).Select(c => c.LastName)));
            Assert.Equal("with,without", await Names(mine.Where(c => new[] { null, a }.Contains(c.AccountId)).Select(c => c.LastName)));
            Assert.Equal("", await Names(mine.Where(c => !new[] { null, a }.Contains(c.AccountId)).Select(c => c.LastName)));
        }
        finally
        {
            foreach (var (objectName, id) in Enumerable.Reverse(created))
            {
                try
                {
                    await client.DeleteAsync(objectName, id);
                }
                catch (SalesforceApiException e) when (e.ErrorCode is "ENTITY_IS_DELETED" or "NOT_FOUND")
                {
                }
                catch (Exception e)
                {
                    output.WriteLine($"Cleanup of {objectName} {id} failed: {e.Message}");
                }
            }
        }
    }

    [LiveFact]
    public async Task GROUP_BY_groups_text_that_differs_in_case_together()
    {
        // Two accounts whose names differ only in case (deleted after the test).
        await CreateAccountAsync("Case");
        await CreateAccountAsync("CASE");
        await using var context = CreateContext();
        var named = context.Accounts.Where(a => a.Name!.StartsWith(_runName + "-"));

        var groups = await named.GroupBy(a => a.Name).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        output.WriteLine("GROUP BY: " + string.Join(", ", groups.Select(g => $"{g.Key}={g.Count}")));
        var final = await named.GroupBy(a => a.Name).ToListAsync();
        output.WriteLine("Final GroupBy: " + string.Join(", ", final.Select(g => $"{g.Key}={g.Count()}")));
        // Salesforce groups text ignoring case, and so does a final GroupBy on the client.
        Assert.Equal(2, Assert.Single(groups).Count);
        Assert.Equal(2, Assert.Single(final).Count());
    }

    [LiveFact]
    public async Task Counts_of_a_page_final_groups_and_DefaultIfEmpty_match_the_rows()
    {
        // Read-only: users and their profiles. Each result is compared with the same LINQ over the rows read.
        await using var context = new ProfileContext(new DbContextOptionsBuilder<ProfileContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        var page = context.Users.OrderBy(u => u.Id).Skip(1).Take(5);
        var rows = await page.AsNoTracking().ToListAsync();
        Assert.Equal(rows.Count, await page.CountAsync());
        Assert.Equal(rows.Count, page.LongCount());
        Assert.Equal(rows.Count > 0, await page.AnyAsync());
        Assert.Equal(rows.Count(u => u.IsActive), await page.CountAsync(u => u.IsActive));
        Assert.Equal(rows.Any(u => !u.IsActive), await page.AnyAsync(u => !u.IsActive));
        Assert.Equal(rows.All(u => u.LastLoginDate != null), await page.AllAsync(u => u.LastLoginDate != null));
        Assert.Equal(rows.All(u => u.NumberOfFailedLogins > 0), await page.AllAsync(u => u.NumberOfFailedLogins > 0));

        // SOQL's OFFSET is at most 2,000, also for a page that's counted.
        output.WriteLine(Assert.ThrowsAny<Exception>(() => context.Users.OrderBy(u => u.Id).Skip(2001).Count()).Message);

        var users = await context.Users.AsNoTracking().ToListAsync();
        var groups = await context.Users.AsNoTracking().GroupBy(u => new { u.ProfileId, u.IsActive }).ToListAsync();
        Assert.Equal(
            users.GroupBy(u => (u.ProfileId, u.IsActive)).Select(g => (g.Key, g.Count())).OrderBy(g => g.Key.ProfileId).ThenBy(g => g.Key.IsActive),
            groups.Select(g => ((g.Key.ProfileId, g.Key.IsActive), g.Count())).OrderBy(g => g.Item1.ProfileId).ThenBy(g => g.Item1.IsActive));

        Assert.Equal([null], await context.Profiles.Where(p => p.Name == "No such profile (live tests)").DefaultIfEmpty().ToListAsync());
        Assert.Equal(await context.Profiles.CountAsync(), (await context.Profiles.DefaultIfEmpty().ToListAsync()).Count);
    }

    [LiveFact]
    public async Task Child_reads_merged_across_filters_and_orders_match_separate_queries()
    {
        // Read-only: profiles and their users. Salesforce follows a relationship once per query, so these reads are one
        // subquery, each filtering its rows again on the client or reading them from the last; each read alone is its own
        // subquery, filtered and ordered by Salesforce.
        await using var context = new ProfileContext(new DbContextOptionsBuilder<ProfileContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);
        var profiles = context.Profiles.OrderBy(p => p.Id);
        var since = (await context.Users.Where(u => u.LastLoginDate != null).OrderBy(u => u.LastLoginDate).Select(u => u.LastLoginDate).FirstOrDefaultAsync())
                    ?? DateTime.UtcNow;

        var merged = await profiles.Select(p => new
        {
            All = p.Users.Count(),
            LoggedIn = p.Users.Count(u => u.LastLoginDate != null),
            Since = p.Users.Count(u => u.LastLoginDate >= since),
            // NOT (LastLoginDate > x) doesn't hold for a null LastLoginDate in Salesforce: three-valued.
            NotAfter = p.Users.Count(u => !(u.LastLoginDate > since)),
            NotZero = p.Users.Count(u => u.NumberOfFailedLogins != 0),
            Active = p.Users.Where(u => u.IsActive).OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).Skip(1).Take(2).ToList(),
            First = p.Users.OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).FirstOrDefault(),
            Last = p.Users.OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).LastOrDefault(),
            Descending = p.Users.OrderByDescending(u => u.LastLoginDate).ThenByDescending(u => u.Id).Select(u => u.Id).ToList(),
        }).ToListAsync();

        Assert.Equal(await profiles.Select(p => p.Users.Count()).ToListAsync(), merged.Select(m => m.All));
        Assert.Equal(await profiles.Select(p => p.Users.Count(u => u.LastLoginDate != null)).ToListAsync(), merged.Select(m => m.LoggedIn));
        Assert.Equal(await profiles.Select(p => p.Users.Count(u => u.LastLoginDate >= since)).ToListAsync(), merged.Select(m => m.Since));
        Assert.Equal(await profiles.Select(p => p.Users.Count(u => !(u.LastLoginDate > since))).ToListAsync(), merged.Select(m => m.NotAfter));
        Assert.Equal(await profiles.Select(p => p.Users.Count(u => u.NumberOfFailedLogins != 0)).ToListAsync(), merged.Select(m => m.NotZero));
        Assert.Equal(
            (await profiles.Select(p => p.Users.Where(u => u.IsActive).OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).Skip(1).Take(2).ToList()).ToListAsync())
            .Select(ids => string.Join(",", ids)),
            merged.Select(m => string.Join(",", m.Active)));
        Assert.Equal(await profiles.Select(p => p.Users.OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).FirstOrDefault()).ToListAsync(), merged.Select(m => m.First));
        Assert.Equal(await profiles.Select(p => p.Users.OrderBy(u => u.LastLoginDate).ThenBy(u => u.Id).Select(u => u.Id).LastOrDefault()).ToListAsync(), merged.Select(m => m.Last));
        Assert.Equal(
            (await profiles.Select(p => p.Users.OrderByDescending(u => u.LastLoginDate).ThenByDescending(u => u.Id).Select(u => u.Id).ToList()).ToListAsync())
            .Select(ids => string.Join(",", ids)),
            merged.Select(m => string.Join(",", m.Descending)));
        Assert.Contains(merged, m => m.All > 0);
    }

    [LiveFact]
    public async Task Filters_on_the_current_time_patterns_and_case_run_in_the_org()
    {
        await using var context = CreateContext();
        var name = $"{_runName}-Filter_X";
        var account = new LiveAccount { Name = name };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        var mine = context.Accounts.Where(a => a.Id == account.Id);
        Assert.Equal(1, await mine.CountAsync(a => a.CreatedDate > DateTime.UtcNow.AddMinutes(-10) && a.CreatedDate < DateTime.Now.AddMinutes(10)));
        Assert.Equal(1, await mine.CountAsync(a => EF.Functions.Like(a.Name!, _runName + @"-filter\_%")));
        Assert.Equal(1, await mine.CountAsync(a => a.Name!.EndsWith("FILTER_x", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, await mine.CountAsync(a => string.Compare(a.Name, "zzz") < 0));
        Assert.Equal(1, await mine.CountAsync(a => (a.Name ?? "none") != "none"));
        Assert.Equal(0, await mine.CountAsync(a => (a.Name ?? "none") == "none"));
    }

    [LiveFact]
    public async Task Records_are_suggested_as_a_user_types()
    {
        await using var context = CreateContext();
        var account = new LiveAccount { Name = $"Zq{Guid.NewGuid().ToString("N")[..6]} {_runName}" };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        // Suggested right after it's created (unlike SOSL search, which indexes asynchronously).
        var suggested = await context.Accounts.SuggestAsync(account.Name[..6]);

        Assert.Contains(suggested, a => a.Id == account.Id);
    }

    [LiveFact]
    public async Task A_partial_save_saves_what_Salesforce_accepts()
    {
        await using var context = CreateContext();
        var good = new LiveAccount { Name = $"{_runName}-partial", Contacts = [new LiveContact { LastName = "Kept" }] };
        var refused = new LiveAccount { Name = null, Contacts = [new LiveContact { LastName = "Orphan" }] };   // Name is required
        context.Accounts.AddRange(good, refused);

        var result = await context.SaveChangesPartialAsync();
        if (good.Id is { Length: 18 })
        {
            _createdIds.Add(good.Id);
        }

        output.WriteLine(result.ToString());
        Assert.Equal(2, result.Saved);
        Assert.Contains(result.Failures, f => f.Entry.Entity == refused && f.Errors.Any(e => e.ErrorCode == "REQUIRED_FIELD_MISSING"));
        Assert.Contains(result.Failures, f => f.Entry.Entity is LiveContact { LastName: "Orphan" });
        Assert.Equal(EntityState.Unchanged, context.Entry(good).State);
        Assert.Equal(EntityState.Added, context.Entry(refused).State);

        // Large: through sObject Collections, each record on its own.
        await using var large = CreateContext();
        var many = Enumerable.Range(0, 30).Select(i => new LiveAccount { Name = i % 10 == 0 ? null : $"{_runName}-many-{i}" }).ToList();
        large.Accounts.AddRange(many);
        var bulk = await large.SaveChangesPartialAsync();
        _createdIds.AddRange(many.Where(a => large.Entry(a).State == EntityState.Unchanged).Select(a => a.Id));
        Assert.Equal((27, 3), (bulk.Saved, bulk.Failures.Count));
    }

    [LiveFact]
    public async Task Picklist_values_are_read_from_the_org()
    {
        await using var context = CreateContext();

        var picklists = await context.Accounts.GetPicklistsAsync();
        var industry = picklists["Industry"];
        output.WriteLine($"{picklists.Count} picklists; Industry: {string.Join(", ", industry.Values.Take(5).Select(v => v.Label))}...");
        Assert.Contains(industry.Values, v => v.Value == "Banking");
        Assert.False(industry.IsDependent);

        // State and country picklists, when the org has them: states depend on the country.
        if (picklists.TryGetValue("BillingStateCode", out var states))
        {
            Assert.True(states.IsDependent);
            Assert.Contains(states.ValuesFor("US"), v => v.Value == "TX");
            Assert.DoesNotContain(states.ValuesFor("AU"), v => v.Value == "TX");
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.GetPicklistAsync(a => a.Name));
        Assert.Contains("isn't a picklist field", exception.Message);
    }

    [LiveFact]
    public async Task Files_are_shared_with_records()
    {
        await using var context = CreateContext();
        var account = new LiveAccount { Name = $"{_runName}-files" };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _createdIds.Add(account.Id);

        var content = System.Text.Encoding.UTF8.GetBytes($"Contract for {_runName}");
        var file = await context.AddFileAsync(account, "contract.txt", new MemoryStream(content));
        try
        {
            output.WriteLine($"{file.ContentDocumentId} {file.LatestVersionId} {file.Title}.{file.FileExtension} {file.ContentSize} bytes {file.CreatedDate:O}");
            Assert.Equal(("contract", "txt", (long)content.Length), (file.Title, file.FileExtension, file.ContentSize));

            var files = await context.GetFilesAsync(account);
            var listed = Assert.Single(files);
            Assert.Equal((file.ContentDocumentId, file.LatestVersionId), (listed.ContentDocumentId, listed.LatestVersionId));
            Assert.True(listed.CreatedDate > DateTimeOffset.UtcNow.AddHours(-1));

            await using var stream = await context.OpenFileAsync(listed);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(content, copy.ToArray());
        }
        finally
        {
            await context.DeleteFileAsync(file);
        }

        Assert.Empty(await context.GetFilesAsync(account));
    }

    [LiveFact]
    public async Task A_tenant_s_connection_is_created_on_first_use()
    {
        var asked = 0;
        var services = new ServiceCollection();
        services.AddSalesforceConnections((_, tenant) =>
            {
                Interlocked.Increment(ref asked);
                return tenant is "live" ? LiveSettings.CreateConfig() : null;
            })
            .AddRestClient();
        services.AddDbContext<LiveContext>(o => o.UseSalesforce(s => s.UseConnection(_ => "live")));
        await using var provider = services.BuildServiceProvider();

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await using var scope = provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<LiveContext>();
            Assert.True(await context.Accounts.CountAsync() >= 0);   // signed in and queried the tenant's org
        }

        Assert.Equal(1, asked);
        Assert.Equal(LiveSettings.CreateConfig().DomainUrl, provider.GetRequiredKeyedService<SalesforceConfig>("live").DomainUrl);
    }

    [LiveFact]
    public async Task List_views_are_queried_as_defined()
    {
        var created = await CreateAccountAsync("listview");
        await using var context = CreateContext();

        // All Accounts, filtered further; My Accounts (USING SCOPE mine), counted; a view by label.
        var all = await (await context.Accounts.FromListViewAsync("AllAccounts")).Where(a => a.Name == created.Name).ToListAsync();
        var mine = await (await context.Accounts.FromListViewAsync("MyAccounts")).CountAsync();
        var thisWeek = await (await context.Accounts.FromListViewAsync("New This Week")).Where(a => a.Id == created.Id).Select(a => a.Name).ToListAsync();

        output.WriteLine($"mine: {mine}");
        Assert.Equal(created.Id, Assert.Single(all).Id);
        Assert.True(mine >= 1);   // the API user owns what it created
        Assert.Equal([created.Name], thisWeek);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Accounts.FromListViewAsync("NoSuchView"));
    }

    [LiveFact]
    public async Task Approvals_fail_clearly_where_no_process_applies()
    {
        // Needs no setup: a record no Account process applies to is refused, and has nothing to approve.
        var created = await CreateAccountAsync("approval");
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == created.Id);

        var processes = await context.Database.GetSalesforceClient().GetApprovalProcessesAsync();
        output.WriteLine($"approval processes: {string.Join(", ", processes.SelectMany(p => p.Value.Select(v => $"{p.Key}.{v.Name}")))}");
        if (processes.TryGetValue("Account", out var accountProcesses) && accountProcesses.Any(p => p.Name != LiveApprovalLabel))
        {
            output.WriteLine("Skipped: the org has its own Account approval processes, whose criteria the record may meet.");
            return;
        }

        var refused = await Assert.ThrowsAsync<SalesforceApiException>(() => context.SubmitForApprovalAsync(account, "live test"));
        Assert.Equal("NO_APPLICABLE_PROCESS", refused.ErrorCode);
        Assert.Contains("no pending approval", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.ApproveAsync(account))).Message);
    }

    /// <summary>The approval process the approval test submits to: on Account, for records named <c>efcore-live-...-approvable...</c>.</summary>
    private const string LiveApprovalProcess = "EfLive_Approval";

    private const string LiveApprovalLabel = "EF Live Approval";

    private const string LiveApprovalPackage = $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <Package xmlns="http://soap.sforce.com/2006/04/metadata">
            <types><members>Account.{LiveApprovalProcess}</members><name>ApprovalProcess</name></types>
            <version>62.0</version>
        </Package>
        """;

    /// <summary>
    /// Deploys <see cref="LiveApprovalProcess"/>, active or not. Its entry criteria match only records the approval test
    /// names for it, and the submitter names the approver (so it doesn't depend on the API user's name).
    /// </summary>
    private async Task DeployLiveApprovalProcessAsync(ISalesforceToolingClient tooling, bool active)
    {
        var deployment = await tooling.DeployMetadataAsync(new Dictionary<string, string>
        {
            ["package.xml"] = LiveApprovalPackage,
            [$"approvalProcesses/Account.{LiveApprovalProcess}.approvalProcess"] = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ApprovalProcess xmlns="http://soap.sforce.com/2006/04/metadata">
                    <active>{(active ? "true" : "false")}</active>
                    <allowRecall>true</allowRecall>
                    <allowedSubmitters><type>owner</type></allowedSubmitters>
                    <approvalPageFields><field>Name</field><field>Owner</field></approvalPageFields>
                    <approvalStep>
                        <allowDelegate>false</allowDelegate>
                        <assignedApprover><approver><type>adhoc</type></approver><whenMultipleApprovers>FirstResponse</whenMultipleApprovers></assignedApprover>
                        <label>Live test approval</label>
                        <name>Live_Test_Approval</name>
                    </approvalStep>
                    <description>Used by the Salesforce EF Core provider's live tests.</description>
                    <enableMobileDeviceAccess>false</enableMobileDeviceAccess>
                    <entryCriteria>
                        <criteriaItems><field>Account.Name</field><operation>startsWith</operation><value>{LiveSettings.RecordPrefix}</value></criteriaItems>
                        <criteriaItems><field>Account.Name</field><operation>contains</operation><value>-approvable</value></criteriaItems>
                    </entryCriteria>
                    <finalApprovalRecordLock>false</finalApprovalRecordLock>
                    <finalRejectionRecordLock>false</finalRejectionRecordLock>
                    <label>{LiveApprovalLabel}</label>
                    <recordEditability>AdminOnly</recordEditability>
                    <showApprovalHistory>false</showApprovalHistory>
                </ApprovalProcess>
                """
        });
        Assert.True(deployment.IsSuccess, string.Join("; ", deployment.Failures.Select(f => $"{f.FullName}: {f.Problem}")));
    }

    [LiveOrgSetupFact]
    public async Task Records_are_submitted_approved_and_rejected()
    {
        // Deployed (activated) for this test and deactivated after. It stays in the org: Salesforce doesn't delete an
        // approval process once records have been submitted to it, even after they were approved or rejected ("You can't
        // delete this approval process because records were submitted for approval and haven't completed the process").
        // Deploying it again reactivates it, so reruns start the same way.
        await using var setup = LiveSettings.CreateServices();
        var tooling = setup.GetRequiredService<ISalesforceToolingClient>();
        output.WriteLine($"Deploying the {LiveApprovalProcess} approval process on Account.");
        await DeployLiveApprovalProcessAsync(tooling, active: true);
        try
        {
            await SubmitApproveAndRejectAsync(await tooling.GetUserIdAsync());
        }
        finally
        {
            // Logged, not asserted: a failure here mustn't hide the test's own.
            try
            {
                await DeployLiveApprovalProcessAsync(tooling, active: false);
            }
            catch (Exception e)
            {
                output.WriteLine($"Deactivating {LiveApprovalProcess} failed: {e.Message}");
            }
        }

        var left = await setup.GetRequiredService<ISalesforceClient>().GetApprovalProcessesAsync();
        Assert.DoesNotContain(left.GetValueOrDefault("Account") ?? [], p => p.Name == LiveApprovalLabel);
    }

    private async Task SubmitApproveAndRejectAsync(string me)
    {
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        var processes = await client.GetApprovalProcessesAsync();
        output.WriteLine($"approval processes: {string.Join(", ", processes.SelectMany(p => p.Value.Select(v => $"{p.Key}.{v.Name}")))}");
        // The listing names a process by its label; submissions take its developer name or Id (not its label).
        var definitionId = (await client.ExecuteSoqlAsync($"SELECT Id FROM ProcessDefinition WHERE DeveloperName = '{LiveApprovalProcess}'"))
            .Records.Single().GetProperty("Id").GetString()!;
        var listed = Assert.Single(processes["Account"], p => definitionId.StartsWith(p.Id, StringComparison.Ordinal));
        Assert.Equal(LiveApprovalLabel, listed.Name);

        // Where the org has Account approval processes of its own, their criteria may match the test's records too: what
        // depends on which process applies (outside every one's criteria; the first whose criteria match) is checked only without them.
        var onlyProcess = processes["Account"].Count == 1;
        if (onlyProcess)
        {
            // A record outside every process's criteria: Salesforce refuses it, and there's nothing to approve.
            var outsideId = (await CreateAccountAsync("approval")).Id;
            var outside = await context.Accounts.SingleAsync(a => a.Id == outsideId);
            var refused = await Assert.ThrowsAsync<SalesforceApiException>(() => context.SubmitForApprovalAsync(outside, "live test"));
            Assert.Equal("NO_APPLICABLE_PROCESS", refused.ErrorCode);
            Assert.Contains("no pending approval", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.ApproveAsync(outside))).Message);
        }
        else
        {
            output.WriteLine($"The org has other Account approval processes: the refused submission is skipped, and every submission names {LiveApprovalProcess}.");
        }

        // Submitted (the submitter names the approver: the API user), then approved.
        var approvedId = (await CreateAccountAsync("approvable-1")).Id;
        var approved = await context.Accounts.SingleAsync(a => a.Id == approvedId);
        var submitted = await context.SubmitForApprovalAsync(approved, "live test", process: LiveApprovalProcess, nextApproverIds: [me]);
        output.WriteLine($"submitted: {submitted.InstanceStatus} {submitted.InstanceId} -> {string.Join(", ", submitted.ActorIds)}");
        Assert.Equal("Pending", submitted.InstanceStatus);
        Assert.Equal(me[..15], Assert.Single(submitted.ActorIds)[..15]);
        var pending = Assert.Single(await context.GetPendingApprovalsAsync(approved));
        Assert.Equal(Assert.Single(submitted.NewWorkitemIds), pending.Id);

        var approval = await context.ApproveAsync(approved, "approved by the live test");
        Assert.Equal("Approved", approval.InstanceStatus);
        Assert.Empty(await context.GetPendingApprovalsAsync(approved));
        Assert.Equal("Approved", await InstanceStatusAsync(approved.Id));

        // Another, submitted by the Id the listing gives, and rejected.
        var rejectedId = (await CreateAccountAsync("approvable-2")).Id;
        var rejected = await context.Accounts.SingleAsync(a => a.Id == rejectedId);
        Assert.Equal("Pending", (await context.SubmitForApprovalAsync(rejected, process: listed.Id, nextApproverIds: [me])).InstanceStatus);
        var rejection = await context.RejectAsync(rejected, "rejected by the live test");
        Assert.Equal("Rejected", rejection.InstanceStatus);
        Assert.Equal("Rejected", await InstanceStatusAsync(rejected.Id));
        Assert.Contains("no pending approval", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.RejectAsync(rejected))).Message);

        // A third, without a named process (the first whose criteria it meets) where it's the only one, rejected by its work item.
        var thirdId = (await CreateAccountAsync("approvable-3")).Id;
        var third = await context.Accounts.SingleAsync(a => a.Id == thirdId);
        Assert.Equal("Pending", (await context.SubmitForApprovalAsync(third, process: onlyProcess ? null : LiveApprovalProcess, nextApproverIds: [me])).InstanceStatus);
        var workitem = Assert.Single(await context.GetPendingApprovalsAsync(third));
        Assert.Equal(me[..15], workitem.ActorId?[..15]);
        Assert.Equal("Rejected", (await context.RejectAsync(third, workitemId: workitem.Id)).InstanceStatus);

        async Task<string?> InstanceStatusAsync(string recordId)
            => (await client.ExecuteSoqlAsync($"SELECT Status FROM ProcessInstance WHERE TargetObjectId = '{recordId}' ORDER BY CreatedDate DESC LIMIT 1"))
                .Records.Select(r => r.GetProperty("Status").GetString()).SingleOrDefault();
    }

    [LiveFact]
    public async Task Records_are_converted_merged_restored_and_checked_for_duplicates_over_SOAP()
    {
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();
        var soap = context.GetService<Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforceSoapClientAccessor>().Client;

        // A lead converted without an opportunity (by Id: the live model has no Lead entity).
        var leadId = await client.CreateAsync("Lead", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-lead", ["Company"] = $"{_runName}-company" });
        _createdRecords.Add(("Lead", leadId));
        var converted = (await soap.ConvertLeadsAsync([new Sussman.Salesforce.Soap.SalesforceLeadConvert(leadId) { CreateOpportunity = false }]))[0];
        output.WriteLine($"converted: {converted.IsSuccess} {converted.AccountId} {converted.ContactId} {string.Join("; ", converted.Errors.Select(e => e.Message))}");
        TrackConverted(converted);
        Assert.True(converted.IsSuccess);
        Assert.Null(converted.OpportunityId);
        var again = (await soap.ConvertLeadsAsync([new Sussman.Salesforce.Soap.SalesforceLeadConvert(leadId)]))[0];
        TrackConverted(again);
        Assert.Equal("CANNOT_UPDATE_CONVERTED_LEAD", again.Errors.Single().ErrorCode);

        // A duplicate account, with a contact, merged into the converted one: the contact moves.
        var master = await context.Accounts.SingleAsync(a => a.Id == converted.AccountId);
        var duplicate = await CreateAccountAsync("duplicate");
        var tracked = await context.Accounts.SingleAsync(a => a.Id == duplicate.Id);
        var movedId = await client.CreateAsync("Contact", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-moved", ["AccountId"] = duplicate.Id });
        var merged = await context.MergeAsync(master, tracked);
        Assert.Contains(duplicate.Id, merged.MergedIds);
        Assert.Contains(movedId, merged.UpdatedRelatedIds);
        Assert.Equal(EntityState.Detached, context.Entry(tracked).State);

        // The merged duplicate restored from the Recycle Bin, tracked.
        var restored = Assert.Single(await context.Accounts.UndeleteAsync([duplicate.Id]));
        Assert.Equal(duplicate.Name, restored.Name);
        var refused = await Assert.ThrowsAsync<SalesforceApiException>(() => context.Accounts.UndeleteAsync([duplicate.Id]));
        output.WriteLine($"undelete again: {refused.ErrorCode} {refused.Message}");

        // The org's duplicate rules: they run (an org may have none active for accounts).
        var duplicates = await context.FindDuplicatesAsync(new LiveAccount { Name = master.Name });
        output.WriteLine($"duplicate rules: {string.Join(", ", duplicates.Rules.Select(r => $"{r.Name} ({r.Matches.Count} matches)"))}");
        Assert.True(duplicates.IsSuccess);

        // What a conversion created, deleted with the test's records whatever fails (the lead itself is, above: deleting
        // the account doesn't delete it).
        void TrackConverted(Sussman.Salesforce.Soap.SalesforceLeadConvertResult result)
        {
            _createdRecords.AddRange(new[] { ("Opportunity", result.OpportunityId), ("Contact", result.ContactId) }
                .Where(r => r.Item2 != null).Select(r => (r.Item1, r.Item2!)));
            if (result.AccountId is { } accountId)
            {
                _createdIds.Add(accountId);
            }
        }
    }

    [LiveOrgSetupFact]
    public async Task Leads_are_converted_with_the_default_status_by_its_API_name()
    {
        // A converted Lead Status whose label differs from its API name, first among the converted ones, added to the
        // org's set for this test and removed after: redeploying the set without it removes it entirely (also with a
        // lead of that status in the Recycle Bin).
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<ISalesforceToolingClient>();
        const string ApiName = "EfLive_Converted", Label = "EF Live Converted Label", SetPath = "standardValueSets/LeadStatus.standardValueSet";
        const string Package = """<?xml version="1.0" encoding="UTF-8"?><Package xmlns="http://soap.sforce.com/2006/04/metadata"><types><members>LeadStatus</members><name>StandardValueSet</name></types><version>62.0</version></Package>""";
        XNamespace md = "http://soap.sforce.com/2006/04/metadata";
        Task<SalesforceDeployResult> DeployAsync(XDocument set) => tooling.DeployMetadataAsync(new Dictionary<string, string> { ["package.xml"] = Package, [SetPath] = set.ToString() });

        var retrieved = await tooling.RetrieveMetadataAsync([new("StandardValueSet", "LeadStatus")]);
        var original = XDocument.Parse(retrieved[SetPath]!.Text);
        var leftovers = original.Root!.Elements(md + "standardValue").Where(v => (string?)v.Element(md + "fullName") == ApiName).ToList();
        if (leftovers.Count > 0)
        {
            // A failed run's value: removed from the org first, so the set restored at the end is the org's own.
            leftovers.ForEach(v => v.Remove());
            var cleaned = await DeployAsync(original);
            Assert.True(cleaned.IsSuccess, $"Removing a previous run's {ApiName}: {string.Join("; ", cleaned.Failures.Select(f => f.Problem))}");
        }

        var added = new XDocument(original);
        added.Root!.Elements(md + "standardValue").First(v => (string?)v.Element(md + "converted") == "true").AddBeforeSelf(
            new XElement(md + "standardValue",
                new XElement(md + "fullName", ApiName), new XElement(md + "default", "false"),
                new XElement(md + "label", Label), new XElement(md + "converted", "true")));
        var deployed = await DeployAsync(added);
        Assert.True(deployed.IsSuccess, string.Join("; ", deployed.Failures.Select(f => f.Problem)));

        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();
        var soap = context.GetService<Sussman.EntityFrameworkCore.Salesforce.Storage.Internal.SalesforceSoapClientAccessor>().Client;
        var created = new List<(string Object, string Id)>();
        SalesforceDeployResult? restored = null;
        Exception? restoreError = null;
        try
        {
            var byDefault = await client.CreateAsync("Lead", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-lead-status", ["Company"] = $"{_runName}-lead-status" });
            created.Add(("Lead", byDefault));
            var byLabel = await client.CreateAsync("Lead", new Dictionary<string, object?> { ["LastName"] = $"{_runName}-lead-label", ["Company"] = $"{_runName}-lead-label" });
            created.Add(("Lead", byLabel));

            var results = await soap.ConvertLeadsAsync(
            [
                new Sussman.Salesforce.Soap.SalesforceLeadConvert(byDefault) { CreateOpportunity = false },
                new Sussman.Salesforce.Soap.SalesforceLeadConvert(byLabel) { CreateOpportunity = false, ConvertedStatus = Label }
            ]);
            output.WriteLine(string.Join("\n", results.Select(r => $"{r.LeadId}: {r.IsSuccess} {string.Join("; ", r.Errors.Select(e => $"{e.ErrorCode}: {e.Message}"))}")));
            foreach (var result in results)
            {
                created.AddRange(new[] { ("Opportunity", result.OpportunityId), ("Contact", result.ContactId), ("Account", result.AccountId) }
                    .Where(r => r.Item2 != null).Select(r => (r.Item1, r.Item2!)));
            }

            Assert.True(results[0].IsSuccess);
            var status = (await client.ExecuteSoqlAsync($"SELECT Status FROM Lead WHERE Id = '{byDefault}'")).Records.Single().GetProperty("Status").GetString();
            Assert.Equal(ApiName, status);
            Assert.False(results[1].IsSuccess, "The status's label was accepted as convertedStatus.");
            Assert.Equal("INVALID_STATUS", results[1].Errors.Single().ErrorCode);
        }
        finally
        {
            // The org's set restored first, whatever else fails; then the records, each on its own.
            try
            {
                restored = await DeployAsync(original);
                output.WriteLine($"restored: {restored.Status} {string.Join("; ", restored.Failures.Select(f => f.Problem))}");
            }
            catch (Exception e)
            {
                restoreError = e;
                output.WriteLine($"Restoring the LeadStatus set failed: {e}");
            }

            var order = new[] { "Opportunity", "Contact", "Lead", "Account" };
            foreach (var (objectName, id) in created.OrderBy(c => Array.IndexOf(order, c.Object)))
            {
                try
                {
                    await client.DeleteAsync(objectName, id);
                }
                catch (SalesforceApiException e) when (e.ErrorCode is "ENTITY_IS_DELETED" or "NOT_FOUND")
                {
                }
                catch (Exception e)
                {
                    output.WriteLine($"Deleting {objectName} {id} failed: {e.Message}");
                }
            }
        }

        Assert.Null(restoreError);
        Assert.True(restored!.IsSuccess, string.Join("; ", restored.Failures.Select(f => f.Problem)));
        var statuses = (await client.ExecuteSoqlAsync("SELECT ApiName FROM LeadStatus")).Records.Select(r => r.GetProperty("ApiName").GetString()).ToList();
        Assert.DoesNotContain(ApiName, statuses);
    }

    [LiveFact]
    public async Task Record_counts_and_recently_viewed_records_are_read()
    {
        var created = await CreateAccountAsync("recent");
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        // Viewed through the API (FOR VIEW updates LastViewedDate, as opening it would).
        await context.Accounts.FromSoql($"SELECT Id, Name, Description, CreatedDate, LastModifiedDate FROM Account WHERE Id = {created.Id} FOR VIEW").ToListAsync();
        var recent = await context.Accounts.GetRecentlyViewedAsync(5);
        var counts = await client.GetRecordCountsAsync(["Account", "Contact"]);

        output.WriteLine($"recent: {string.Join(", ", recent.Select(a => a.Name))}; counts: {string.Join(", ", counts.Select(c => $"{c.Key}={c.Value}"))}");
        Assert.NotEmpty(recent);
        Assert.Equal(created.Id, recent[0].Id);
        Assert.True(counts.ContainsKey("Account"));
    }

    [LiveOrgSetupFact]
    public async Task Apex_tests_run_with_their_results_and_coverage()
    {
        // A throwaway class and its test (one passing, one failing method), deployed for this test and deleted after (as approved).
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>();
        const string Package = """<?xml version="1.0" encoding="UTF-8"?><Package xmlns="http://soap.sforce.com/2006/04/metadata"><types><members>SussmanLiveCode</members><members>SussmanLiveTest</members><name>ApexClass</name></types><version>62.0</version></Package>""";
        const string Meta = """<?xml version="1.0" encoding="UTF-8"?><ApexClass xmlns="http://soap.sforce.com/2006/04/metadata"><apiVersion>62.0</apiVersion><status>Active</status></ApexClass>""";
        var deployed = await tooling.DeployMetadataAsync(new Dictionary<string, string>
        {
            ["package.xml"] = Package,
            ["classes/SussmanLiveCode.cls"] = "public class SussmanLiveCode {\n    public static Integer twice(Integer x) {\n        return x * 2;\n    }\n    public static Integer unused(Integer x) {\n        return x + 1;\n    }\n}",
            ["classes/SussmanLiveCode.cls-meta.xml"] = Meta,
            ["classes/SussmanLiveTest.cls"] = "@IsTest\nprivate class SussmanLiveTest {\n    @IsTest static void passes() { System.assertEquals(4, SussmanLiveCode.twice(2)); }\n    @IsTest static void fails() { System.assertEquals(5, SussmanLiveCode.twice(2), 'two twice is four'); }\n}",
            ["classes/SussmanLiveTest.cls-meta.xml"] = Meta
        }, new Sussman.Salesforce.Tooling.SalesforceDeployOptions { TestLevel = "NoTestRun" });
        Assert.True(deployed.IsSuccess, string.Join("; ", deployed.Failures.Select(f => f.Problem)));
        try
        {
            var run = await tooling.RunTestsAsync(["SussmanLiveTest"]);

            output.WriteLine($"{run.JobId}: {string.Join(", ", run.Results.Select(r => $"{r.MethodName}={r.Outcome}"))}; {string.Join(", ", run.Coverage.Select(c => $"{c.Name} {c.Percent:0}%"))}");
            Assert.False(run.IsSuccess);
            Assert.Contains("two twice is four", Assert.Single(run.Failures).Message);
            Assert.Contains(run.Results, r => r is { MethodName: "passes", Outcome: Sussman.Salesforce.Tooling.SalesforceTestOutcome.Pass });
            var coverage = Assert.Single(run.Coverage, c => c.Name == "SussmanLiveCode");
            Assert.True(coverage.LinesCovered > 0 && coverage.LinesUncovered > 0, $"{coverage.LinesCovered} covered, {coverage.LinesUncovered} not");
        }
        finally
        {
            var removed = await tooling.DeployMetadataAsync(new Dictionary<string, string>
            {
                ["package.xml"] = """<?xml version="1.0" encoding="UTF-8"?><Package xmlns="http://soap.sforce.com/2006/04/metadata"><version>62.0</version></Package>""",
                ["destructiveChanges.xml"] = Package
            }, new Sussman.Salesforce.Tooling.SalesforceDeployOptions { TestLevel = "NoTestRun" });
            output.WriteLine($"removed: {removed.Status}");
        }
    }

    [LiveOrgSetupFact]
    public async Task Debug_logs_are_turned_on_read_and_deleted()
    {
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>();
        var flag = await tooling.StartDebugLogsAsync(duration: TimeSpan.FromMinutes(5));
        try
        {
            // Starting again (as another session would) updates the same flag.
            Assert.Equal(flag.Id, (await tooling.StartDebugLogsAsync(duration: TimeSpan.FromMinutes(5))).Id);

            // Anonymous Apex (nothing stored in the org) logs a marker.
            var started = DateTimeOffset.UtcNow.AddMinutes(-1);
            var marker = $"{_runName}-marker";
            var executed = await tooling.ExecuteAnonymousAsync($"System.debug('{marker}');");
            Assert.True(executed.IsSuccess, executed.CompileProblem ?? executed.ExceptionMessage);

            // Until the anonymous Apex's log is there (the API user's other requests are logged too).
            IReadOnlyList<Sussman.Salesforce.Tooling.SalesforceDebugLog> logs = [];
            var found = false;
            for (var attempt = 0; attempt < 15 && !found; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                logs = await tooling.GetDebugLogsAsync(flag.UserId, since: started);
                foreach (var log in logs.Where(l => l.Operation?.Contains("executeAnonymous", StringComparison.OrdinalIgnoreCase) == true))
                {
                    found |= (await tooling.ReadDebugLogAsync(log.Id)).Contains(marker, StringComparison.Ordinal);
                }
            }

            output.WriteLine($"{logs.Count} logs: {string.Join(", ", logs.Select(l => $"{l.Operation} {l.Status} {l.Length}b"))}");
            Assert.True(found, "The anonymous Apex's log, with its marker, wasn't found.");
            await tooling.DeleteDebugLogsAsync(logs.Select(l => l.Id).ToList());
            Assert.Empty((await tooling.GetDebugLogsAsync(flag.UserId, since: started)).Where(l => logs.Any(d => d.Id == l.Id)));
        }
        finally
        {
            await tooling.StopDebugLogsAsync(flag.UserId);
        }

        Assert.Empty(await tooling.QueryAsync($"SELECT Id FROM TraceFlag WHERE TracedEntityId = '{flag.UserId}' AND LogType = 'USER_DEBUG'"));
    }

    [LiveFact]
    public async Task Metadata_is_retrieved_as_files()
    {
        await using var services = LiveSettings.CreateServices();
        var tooling = services.GetRequiredService<Sussman.Salesforce.Tooling.ISalesforceToolingClient>();

        // Read only: a standard object and a class that doesn't exist.
        var result = await tooling.RetrieveMetadataAsync([new("CustomObject", "Account"), new("ApexClass", "SussmanNoSuchClass")]);

        output.WriteLine($"{result.Id}: {string.Join(", ", result.Files.Select(f => $"{f.Path} ({f.Type})"))}; problems: {string.Join(" | ", result.Problems)}");
        var account = result["objects/Account.object"];
        Assert.NotNull(account);
        Assert.Equal(("CustomObject", "Account"), (account.Type, account.FullName));
        Assert.Contains("<CustomObject", account.Text);
        Assert.NotNull(result["package.xml"]);
        Assert.Contains(result.Problems, p => p.Contains("SussmanNoSuchClass", StringComparison.Ordinal));
    }

    [LiveFact]
    public async Task Event_log_files_are_listed_and_read()
    {
        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();

        // Read only. Logs appear a day after the activity they record, so a new org may have none yet.
        var files = await client.GetEventLogFilesAsync(from: DateTimeOffset.UtcNow.AddDays(-30));
        output.WriteLine($"{files.Count} log files: {string.Join(", ", files.GroupBy(f => (f.EventType, f.Interval)).Select(g => $"{g.Key.EventType} ({g.Key.Interval}) x{g.Count()}"))}");
        Assert.All(files, f => Assert.StartsWith("0AT", f.Id));
        Assert.Equal(files.OrderByDescending(f => f.LogDate).Select(f => f.LogDate), files.Select(f => f.LogDate));

        var logins = await client.GetEventLogFilesAsync("Login", from: DateTimeOffset.UtcNow.AddDays(-30), interval: "Daily");
        Assert.Equal(files.Where(f => f is { EventType: "Login", Interval: "Daily" }).Select(f => f.Id), logins.Select(f => f.Id));

        if (files.OrderBy(f => f.LogFileLength).FirstOrDefault() is { } smallest)
        {
            var count = 0;
            await foreach (var row in client.ReadEventLogFileAsync(smallest))
            {
                if (count++ == 0)
                {
                    output.WriteLine($"{smallest.EventType} {smallest.LogDate:yyyy-MM-dd}, {smallest.LogFileLength} bytes; columns: {string.Join(", ", row.Keys)}");
                }

                Assert.Equal(smallest.EventType, row.EventType);
                Assert.NotNull(row.Timestamp);
            }

            output.WriteLine($"{count} rows");
        }

        // An Id that's no log file.
        await Assert.ThrowsAsync<SalesforceApiException>(async () => await client.ReadEventLogFileAsync("0AT000000000000").ToListAsync());
    }

    [LiveFact]
    public async Task Picklist_values_are_cached_when_asked()
    {
        // Only reads. Contexts over the same configuration share the connection, and so its cache.
        LiveContext Create() => new(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateConfig(), s => s.CachePicklists(TimeSpan.FromMinutes(5)))
            .Options);

        await using var first = Create();
        await using var second = Create();
        var cached = await first.Accounts.GetPicklistsAsync();
        Assert.Same(cached, await second.Accounts.GetPicklistsAsync());

        // Without the cache, a fresh read of the same values.
        await using var uncached = CreateContext();
        Assert.Equal(cached["Industry"], (await uncached.Accounts.GetPicklistsAsync())["Industry"]);

        await using var services = LiveSettings.CreateServices();
        var client = services.GetRequiredService<ISalesforceClient>();
        var values = await client.GetPicklistValuesAsync("Account", null, TimeSpan.FromMinutes(5));
        Assert.Same(values, await services.GetRequiredService<ISalesforceClient>().GetPicklistValuesAsync("Account", null, TimeSpan.FromMinutes(5)));
        Assert.Equal(values["Industry"], cached["Industry"]);
        output.WriteLine($"{values.Count} picklists cached; Industry has {values["Industry"].Values.Count} values");
    }

    [LiveFact]
    public async Task Layouts_and_quick_actions_are_described_and_an_action_runs_for_an_entity()
    {
        var created = await CreateAccountAsync("quick-action");
        await using var context = CreateContext();
        var client = context.Database.GetSalesforceClient();

        var layout = await client.DescribeLayoutAsync("Account");
        output.WriteLine($"layout {layout.Id}: " + string.Join(" | ", layout.EditSections.Select(s =>
            $"{s.Heading} ({s.Columns}): {string.Join(", ", s.Items.Select(i => $"{string.Join("+", i.FieldNames)}{(i.Required ? "*" : "")}{(i.ReadOnly ? " ro" : "")}"))}")));
        Assert.Contains(layout.EditSections.SelectMany(s => s.Items), i => i.FieldNames.Contains("Name") && i.Required);
        Assert.Contains(layout.DetailSections.SelectMany(s => s.Items), i => i.FieldNames.Contains("CreatedById") && i.ReadOnly);
        var master = await client.DescribeLayoutAsync("Account", SalesforceClient.MasterRecordTypeId);
        output.WriteLine($"master record type's layout: {master.Id}");

        var actions = await client.GetQuickActionsAsync("Account");
        output.WriteLine("actions: " + string.Join(", ", actions.Select(a => $"{a.Name} ({a.Type})")));
        Assert.Contains(actions, a => a is { Name: "LogACall", Type: "LogACall" });

        var logACall = await client.DescribeQuickActionAsync("LogACall");
        output.WriteLine($"LogACall -> {logACall.TargetObjectName}: {string.Join(", ", logACall.Fields.Select(f => string.Join("+", f.FieldNames)))}");
        Assert.Equal("Task", logACall.TargetObjectName);
        Assert.Contains(logACall.Fields, f => f.FieldNames.Contains("Subject"));

        var defaults = await client.GetQuickActionDefaultsAsync("LogACall", created.Id);
        output.WriteLine("defaults: " + string.Join(", ", defaults.Select(d => $"{d.Key}={d.Value}")));
        Assert.Equal(created.Id, defaults["WhatId"].GetString());

        var account = new LiveAccount { Id = created.Id, Name = created.Name };
        context.Attach(account);
        var taskIds = new List<string>();
        try
        {
            var result = await context.InvokeQuickActionAsync(account, "LogACall", new Dictionary<string, object?> { ["Subject"] = $"{_runName}-call" });
            if (result.Id != null)
            {
                taskIds.Add(result.Id);
            }

            output.WriteLine($"ran: {result.Id} {result.SuccessMessage} created={result.Created} feed={string.Join(",", result.FeedItemIds)}");
            Assert.True(result.IsSuccess && result.Created);
            var task = Assert.Single((await client.ExecuteSoqlAsync($"SELECT Id, WhatId, Subject, TaskSubtype FROM Task WHERE Id = '{result.Id}'")).Records);
            Assert.Equal((created.Id, "Call"), (task.GetProperty("WhatId").GetString(), task.GetProperty("TaskSubtype").GetString()));

            // A refused action fails the call with Salesforce's error (here, an owner that doesn't exist); nothing is created.
            SalesforceApiException? refused = null;
            try
            {
                var unexpected = await client.InvokeQuickActionAsync(
                    "NewTask", created.Id, new Dictionary<string, object?> { ["Subject"] = $"{_runName}-x", ["OwnerId"] = "005000000000000AAA" });
                if (unexpected.Id != null)
                {
                    taskIds.Add(unexpected.Id); // deleted below
                }
            }
            catch (SalesforceApiException e)
            {
                refused = e;
            }

            Assert.NotNull(refused);
            output.WriteLine($"refused: {refused.ErrorCode} {refused.Message}");

            // The Chatter publisher's actions have no REST resource: they aren't listed, and naming one fails clearly.
            Assert.DoesNotContain(actions, a => a.Name.StartsWith("FeedItem.", StringComparison.Ordinal));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.DescribeQuickActionAsync("FeedItem.TextPost"));
        }
        finally
        {
            foreach (var taskId in taskIds)
            {
                await client.DeleteAsync("Task", taskId);
            }
        }
    }

    private class LabelContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LabeledAccount> Accounts => Set<LabeledAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<LabeledAccount>().ToSalesforceObject("Account");
    }

    private class LabeledAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public DateTime CreatedDate { get; set; }
    }

    [LiveFact]
    public async Task Binary_content_streams_both_ways()
    {
        // Larger than a typical JSON body, sent and read as streams.
        var content = new byte[3 * 1024 * 1024];
        new Random(42).NextBytes(content);

        await using var context = CreateContext();
        var version = new LiveContentVersion { Title = _runName + "-stream", PathOnClient = "live-stream.bin" };
        await using (var upload = new MemoryStream(content))
        {
            var entry = await context.ContentVersions.AddWithBinaryAsync(version, v => v.VersionData, upload, "live-stream.bin");
            Assert.Equal(EntityState.Unchanged, entry.State);
        }

        try
        {
            await using var download = await context.ContentVersions.OpenBinaryAsync(version.Id, v => v.VersionData);
            using var copy = new MemoryStream();
            await download.CopyToAsync(copy);
            Assert.Equal(content, copy.ToArray());
        }
        finally
        {
            // Deleting the document deletes its versions.
            await using var cleanup = CreateContext();
            if (await cleanup.ContentVersions.Where(v => v.Id == version.Id).Select(v => v.ContentDocumentId).SingleOrDefaultAsync() is { } documentId)
            {
                await cleanup.GetInfrastructure().GetRequiredService<ISalesforceClient>().DeleteAsync("ContentDocument", documentId);
            }
        }
    }

    [LiveFact]
    public void Synchronous_calls_work()
    {
        using var context = CreateContext();
        var account = new LiveAccount { Name = $"{_runName}-sync" };
        context.Accounts.Add(account);
        context.SaveChanges();
        _createdIds.Add(account.Id);

        account.Description = "changed synchronously";
        context.SaveChanges();

        using var check = CreateContext();
        Assert.Equal("changed synchronously", check.Accounts.Single(a => a.Id == account.Id).Description);
    }

    [LiveFact]
    public async Task Deleting_parents_with_their_children()
    {
        // Salesforce cascades an account's delete to its contacts, and fails a contact's own delete in the same
        // transaction. Without cascade configured, the contacts go in an earlier request; with it, they're left to
        // Salesforce.
        foreach (var cascade in new[] { false, true })
        {
            await using var context = cascade
                ? new CascadingLiveContext(new DbContextOptionsBuilder<CascadingLiveContext>().UseSalesforce(LiveSettings.CreateConfig()).Options)
                : CreateContext();
            var account = new LiveAccount { Name = $"{_runName}-cascade-{cascade}" };
            account.Contacts.AddRange([new LiveContact { LastName = "One" }, new LiveContact { LastName = "Two" }]);
            context.Add(account);
            await context.SaveChangesAsync();
            _createdIds.Add(account.Id);

            context.RemoveRange(account.Contacts);
            context.Remove(account);
            Assert.Equal(3, await context.SaveChangesAsync());

            await using var check = CreateContext();
            Assert.False(await check.Accounts.AnyAsync(a => a.Id == account.Id));
            Assert.Equal(0, await check.Contacts.CountAsync(c => c.AccountId == account.Id));
        }
    }

    private class CascadingLiveContext(DbContextOptions options) : LiveContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<LiveContact>().HasOne(c => c.Account).WithMany(a => a.Contacts).OnDelete(DeleteBehavior.Cascade);
        }
    }

    [LiveFact]
    public async Task User_mode_queries()
    {
        var created = await CreateAccountAsync("user-mode");
        await using var context = CreateContext();

        var account = await context.Accounts.WithUserMode().Include(a => a.Contacts).SingleAsync(a => a.Id == created.Id);
        Assert.Equal(created.Name, account.Name);
        Assert.Equal(1, await context.Accounts.WithUserMode().CountAsync(a => a.Id == created.Id));
    }

    [LiveJwtFact]
    public async Task Authenticates_with_the_JWT_bearer_flow()
    {
        await using var context = new LiveContext(new DbContextOptionsBuilder<LiveContext>()
            .UseSalesforce(LiveSettings.CreateJwtConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

        Assert.True(await context.Accounts.CountAsync() >= 0);
    }

    [LiveFact]
    public async Task Invalid_field_mapping_reports_the_Salesforce_error()
    {
        await using var context = new InvalidMappingContext(new DbContextOptionsBuilder<InvalidMappingContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .Options);

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => context.Accounts.Take(1).ToListAsync());

        Assert.Equal("INVALID_FIELD", exception.ErrorCode);
    }

    private class LiveContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveAccount> Accounts => Set<LiveAccount>();
        public DbSet<LiveContact> Contacts => Set<LiveContact>();
        public DbSet<LiveContentVersion> ContentVersions => Set<LiveContentVersion>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.LastModifiedDate).IsConcurrencyToken();
            });

            modelBuilder.Entity<LiveContact>().ToSalesforceObject("Contact");

            modelBuilder.Entity<LiveContentVersion>(b =>
            {
                b.ToSalesforceObject("ContentVersion");
                b.Property(v => v.ContentDocumentId).ValueGeneratedOnAddOrUpdate();
            });
        }
    }

    private class ProfileContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveProfile> Profiles => Set<LiveProfile>();
        public DbSet<LiveProfileUser> Users => Set<LiveProfileUser>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveProfile>().ToSalesforceObject("Profile");
            modelBuilder.Entity<LiveProfileUser>(b =>
            {
                b.ToSalesforceObject("User");
                b.HasOne<LiveProfile>().WithMany(p => p.Users).HasForeignKey(u => u.ProfileId);
            });
        }
    }

    private class LiveProfile
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<LiveProfileUser> Users { get; set; } = [];
    }

    private class LiveProfileUser
    {
        public string Id { get; set; } = null!;
        public string? ProfileId { get; set; }
        public bool IsActive { get; set; }
        public DateTime? LastLoginDate { get; set; }
        public int? NumberOfFailedLogins { get; set; }
    }

    private class NullLookupContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveAccount> Accounts => Set<LiveAccount>();
        public DbSet<LiveContact> Contacts => Set<LiveContact>();
        public DbSet<LiveOpportunity> Opportunities => Set<LiveOpportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveAccount>().ToSalesforceObject("Account");
            modelBuilder.Entity<LiveContact>().ToSalesforceObject("Contact");
            modelBuilder.Entity<LiveOpportunity>(b =>
            {
                b.ToSalesforceObject("Opportunity");
                b.HasOne<LiveAccount>().WithMany().HasForeignKey(o => o.AccountId);
            });
        }
    }

    private class LiveOpportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? AccountId { get; set; }
    }

    private class SearchContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveUser> Users => Set<LiveUser>();
        public DbSet<LiveAccount> Accounts => Set<LiveAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveUser>().ToSalesforceObject("User");
            modelBuilder.Entity<LiveAccount>().ToSalesforceObject("Account");
        }
    }

    private class LiveUser
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public bool IsActive { get; set; }
    }

    private class InvalidMappingContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LiveAccount> Accounts => Set<LiveAccount>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<LiveAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Description).HasSalesforceFieldName("No_Such_Field__c");
            });

            modelBuilder.Entity<LiveContact>().ToSalesforceObject("Contact");
        }
    }

    private class LiveAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Description { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public List<LiveContact> Contacts { get; set; } = [];
    }

    private class LiveContentVersion
    {
        public string Id { get; set; } = null!;
        public string? Title { get; set; }
        public string? PathOnClient { get; set; }
        public byte[]? VersionData { get; set; }
        public string? ContentDocumentId { get; set; }
    }

    private class LiveContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public LiveAccount? Account { get; set; }
    }
}
