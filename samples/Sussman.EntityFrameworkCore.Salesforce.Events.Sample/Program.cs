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
using Grpc.Core;
using Sussman.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Events.Sample;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;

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
        try
        {
#pragma warning disable SFEXP001 // Managed subscriptions, a beta feature of Salesforce: their API may change (docs/experimental.md).
            if (options.Managed && await tooling.FindManagedEventSubscriptionAsync(ManagedSubscription, stoppingToken) == null)
            {
                // Salesforce remembers how far this subscription got: no replay ids to store.
                await tooling.CreateManagedEventSubscriptionAsync(ManagedSubscription, "/data/AccountChangeEvent", cancellationToken: stoppingToken);
                Console.WriteLine($"Created the managed subscription {ManagedSubscription}.");
            }

            Console.WriteLine($"Listening for Account changes{(options.Managed ? $" ({ManagedSubscription})" : "")}...");
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await foreach (var change in options.Managed
                                       ? context.Accounts.SubscribeManagedChangesAsync(ManagedSubscription, cancellationToken: stoppingToken)
                                       : context.Accounts.SubscribeChangesAsync(cancellationToken: stoppingToken))
#pragma warning restore SFEXP001
                    {
                        Print(change);
                    }

                    return;
                }
                catch (RpcException e) when (options.Managed && e.StatusCode == StatusCode.NotFound && attempt < 12)
                {
                    // A new managed subscription takes about a minute to reach the Pub/Sub API.
                    Console.WriteLine($"{ManagedSubscription} isn't available yet; retrying in 10 seconds.");
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            // Said, without stopping the other worker.
            Console.WriteLine($"Account changes stopped: {e.Message} (Is Change Data Capture enabled for Account? Run with --setup.)");
        }
    }

    private static void Print(SalesforceEntityChange<Account> change)
    {
        // One event can cover several records changed together.
        var ids = string.Join(", ", change.RecordIds);
        Console.WriteLine(change.ChangeType switch
        {
            SalesforceChangeType.Create => $"[Account created] {change.Entity.Name} ({ids})",
            SalesforceChangeType.Update => $"[Account updated] {ids}: "
                                           + string.Join(", ", change.ChangedProperties.Select(p => $"{p} = {typeof(Account).GetProperty(p)?.GetValue(change.Entity)}")),
            SalesforceChangeType.Delete => $"[Account deleted] {ids}",
            SalesforceChangeType.Undelete => $"[Account undeleted] {ids}",
            _ => "[Gap] Salesforce couldn't send some changes: re-read the records."
        });
    }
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
                Console.WriteLine($"[{SampleMessage.EventName}] {message.Entity.Text} (#{message.Entity.Count}, replay id {message.ReplayId})");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Console.WriteLine($"{SampleMessage.EventName} events stopped: {e.Message} (Does the event exist? Run with --setup.)");
        }

        await publishing;
    }

    private async Task PublishAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<EventsContext>();
        try
        {
            for (var count = 1; ; count++)
            {
                // After the subscriber has connected (it starts at the latest event).
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                try
                {
                    var results = await context.Messages.PublishAsync([new SampleMessage { Text = $"Hello at {DateTime.Now:T}", Count = count }], stoppingToken);
                    Console.WriteLine(results[0].IsSuccess ? $"Published message #{count}." : $"Publishing #{count} failed: {results[0].Error}");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Console.WriteLine($"Publishing #{count} failed: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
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
        if (!deployment.IsSuccess)
        {
            throw new InvalidOperationException("Deploying the Platform Event failed: "
                                                + string.Join("; ", deployment.Failures.Select(f => $"{f.FullName}: {f.Problem}")));
        }
    }
}
