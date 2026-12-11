// Change Data Capture and Platform Events with the Salesforce EF Core provider.
//
// Configure the connection with user secrets (never commit them), e.g. for the client credentials flow:
//   dotnet user-secrets set "Salesforce:DomainUrl" "https://yourdomain.my.salesforce.com"
//   dotnet user-secrets set "Salesforce:Authentication:ClientId" "<consumer key>"
//   dotnet user-secrets set "Salesforce:Authentication:ClientSecret" "<consumer secret>"
//
// Then run it (Ctrl+C stops it):
//   dotnet run                   prints Account changes and EfSample_Message__e events as they happen
//   dotnet run -- --setup        first enables Change Data Capture for Account and deploys the EfSample_Message__e
//                                Platform Event (changes the org's setup: use a sandbox or developer org)
//   dotnet run -- --publish      also publishes an EfSample_Message__e every 10 seconds
//   dotnet run -- --managed      reads Account changes through a managed subscription (created if needed), so a
//                                restarted app resumes where it stopped instead of at the latest change
//
// Change an Account in Salesforce while it runs to see the change arrive.

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Salesforce;
using Salesforce.EntityFrameworkCore;
using Salesforce.EntityFrameworkCore.Events.Sample;
using Salesforce.PubSub;
using Salesforce.Rest;
using Salesforce.Tooling;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSalesforce()       // binds the "Salesforce" configuration section
    .AddRestClient()
    .AddPubSubClient()
    .AddToolingClient();
builder.Services.AddDbContext<EventsContext>(options => options.UseSalesforce());

var options = new SampleOptions(args.Contains("--publish"), args.Contains("--managed"));
builder.Services.AddSingleton(options);
builder.Services.AddHostedService<AccountChangesWorker>();
builder.Services.AddHostedService<MessagesWorker>();

using var host = builder.Build();
if (args.Contains("--setup"))
{
    await OrgSetup.RunAsync(host.Services.GetRequiredService<ISalesforceToolingClient>());
}

await host.RunAsync();

internal sealed record SampleOptions(bool Publish, bool Managed);

/// <summary>Account changes, typed: what changed, with the new values set on the entity.</summary>
internal sealed class AccountChangesWorker(IServiceScopeFactory scopes, SampleOptions options, ISalesforceToolingClient tooling) : BackgroundService
{
    private const string ManagedSubscription = "EfSample_Account_Changes";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EventsContext>();

        IAsyncEnumerable<SalesforceEntityChange<Account>> changes;
        if (options.Managed)
        {
            // Salesforce remembers how far this subscription got: no replay ids to store.
            if (await tooling.FindManagedEventSubscriptionAsync(ManagedSubscription, stoppingToken) == null)
            {
                await tooling.CreateManagedEventSubscriptionAsync(ManagedSubscription, "/data/AccountChangeEvent", cancellationToken: stoppingToken);

                // A new managed subscription takes about a minute to reach the Pub/Sub API.
                Console.WriteLine($"Created the managed subscription {ManagedSubscription}; waiting a minute for it to be available.");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }

            changes = context.Accounts.SubscribeManagedChangesAsync(ManagedSubscription, cancellationToken: stoppingToken);
        }
        else
        {
            changes = context.Accounts.SubscribeChangesAsync(cancellationToken: stoppingToken);
        }

        Console.WriteLine($"Listening for Account changes{(options.Managed ? $" ({ManagedSubscription})" : "")}...");
        try
        {
            await foreach (var change in changes)
            {
                var account = change.Entity;
                Console.WriteLine(change.ChangeType switch
                {
                    SalesforceChangeType.Create => $"[Account created] {account.Name} ({account.Id})",
                    SalesforceChangeType.Update => $"[Account updated] {account.Id}: "
                                                   + string.Join(", ", change.ChangedProperties.Select(p => $"{p} = {Value(account, p)}")),
                    SalesforceChangeType.Gap => "[Gap] Salesforce couldn't send some changes: re-read the records.",
                    SalesforceChangeType.Delete => $"[Account deleted] {account.Id}",
                    _ => $"[Account undeleted] {account.Id}"
                });
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private static object? Value(Account account, string property)
        => typeof(Account).GetProperty(property)?.GetValue(account);
}

/// <summary>A Platform Event: received as entities, and published through the Pub/Sub API.</summary>
internal sealed class MessagesWorker(IServiceScopeFactory scopes, SampleOptions options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EventsContext>();
        var publishing = options.Publish ? PublishAsync(stoppingToken) : Task.CompletedTask;

        Console.WriteLine($"Listening for {SampleMessage.EventName} events...");
        try
        {
            await foreach (var message in context.Messages.SubscribeAsync(cancellationToken: stoppingToken))
            {
                Console.WriteLine($"[{SampleMessage.EventName}] {message.Event.Text} (#{message.Event.Count}, replay id {message.ReplayId})");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await publishing;
    }

    private async Task PublishAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EventsContext>();
        for (var count = 1; !stoppingToken.IsCancellationRequested; count++)
        {
            try
            {
                var results = await context.Messages.PublishAsync([new SampleMessage { Text = $"Hello at {DateTime.Now:T}", Count = count }], stoppingToken);
                Console.WriteLine(results[0].Success ? $"Published message #{count}." : $"Publishing failed: {results[0].Error}");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
        }
    }
}

/// <summary>What the sample needs in the org: Change Data Capture for Account, and its Platform Event.</summary>
internal static class OrgSetup
{
    public static async Task RunAsync(ISalesforceToolingClient tooling)
    {
        if (await tooling.EnableChangeDataCaptureAsync("Account"))
        {
            Console.WriteLine("Enabled Change Data Capture for Account (changes may take a minute to start arriving).");
        }

        if ((await tooling.QueryAsync($"SELECT DurableId FROM EntityDefinition WHERE QualifiedApiName = '{SampleMessage.EventName}'")).Count > 0)
        {
            return;
        }

        Console.WriteLine($"Deploying the {SampleMessage.EventName} Platform Event...");
        var deployment = await tooling.DeployMetadataAsync(new Dictionary<string, string>
        {
            ["package.xml"] = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <Package xmlns="http://soap.sforce.com/2006/04/metadata">
                    <types><members>{SampleMessage.EventName}</members><name>CustomObject</name></types>
                    <version>67.0</version>
                </Package>
                """,
            [$"objects/{SampleMessage.EventName}.object"] = """
                <?xml version="1.0" encoding="UTF-8"?>
                <CustomObject xmlns="http://soap.sforce.com/2006/04/metadata">
                    <deploymentStatus>Deployed</deploymentStatus>
                    <eventType>HighVolume</eventType>
                    <label>EF Sample Message</label>
                    <pluralLabel>EF Sample Messages</pluralLabel>
                    <publishBehavior>PublishImmediately</publishBehavior>
                    <description>Used by the Salesforce EF Core provider's events sample.</description>
                    <fields><fullName>Text__c</fullName><label>Text</label><type>Text</type><length>255</length></fields>
                    <fields><fullName>Count__c</fullName><label>Count</label><type>Number</type><precision>18</precision><scale>0</scale></fields>
                </CustomObject>
                """
        });
        if (!deployment.Success)
        {
            throw new InvalidOperationException("Deploying the Platform Event failed: "
                                                + string.Join("; ", deployment.Failures.Select(f => $"{f.FullName}: {f.Problem}")));
        }
    }
}
