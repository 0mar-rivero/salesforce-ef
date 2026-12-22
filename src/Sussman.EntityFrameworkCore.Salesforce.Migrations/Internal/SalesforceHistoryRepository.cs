using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>
/// The applied migrations, as records of a custom metadata type. They're metadata, so a migration's own deployment
/// creates its record: both are saved, or neither is.
/// </summary>
public class SalesforceHistoryRepository(ISalesforceClient client, ToolingClientAccessor tooling) : IHistoryRepository
{
    public const string TypeName = "EFMigrationsHistory__mdt";

    public bool Exists() => Run(ct => ExistsAsync(ct));

    public async Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
        // As the org has it, whatever the API user can see: a history that can't be read must not look like none.
        => (await tooling.Client.QueryAsync($"SELECT QualifiedApiName FROM EntityDefinition WHERE QualifiedApiName = '{TypeName}'", cancellationToken).ConfigureAwait(false)).Count > 0;

    public IReadOnlyList<HistoryRow> GetAppliedMigrations() => Run(GetAppliedMigrationsAsync);

    public async Task<IReadOnlyList<HistoryRow>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
    {
        if (!await ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var result = await client.ExecuteSoqlAsync($"SELECT DeveloperName, MigrationId__c, ProductVersion__c FROM {TypeName} ORDER BY DeveloperName", cancellationToken).ConfigureAwait(false);
        return result.Records.Select(r => new HistoryRow(Text(r, "MigrationId__c"), Text(r, "ProductVersion__c"))).OrderBy(r => r.MigrationId, StringComparer.Ordinal).ToList();

        static string Text(JsonElement record, string name) => record.GetProperty(name).GetString()!;
    }

    internal static T Run<T>(Func<CancellationToken, Task<T>> action) => Task.Run(() => action(CancellationToken.None)).GetAwaiter().GetResult();

    public LockReleaseBehavior LockReleaseBehavior => LockReleaseBehavior.Explicit;
    public void Create() => throw WithDeployment();
    public Task CreateAsync(CancellationToken cancellationToken = default) => throw WithDeployment();
    public IMigrationsDatabaseLock AcquireDatabaseLock() => throw WithDeployment();
    public Task<IMigrationsDatabaseLock> AcquireDatabaseLockAsync(CancellationToken cancellationToken = default) => throw WithDeployment();
    public string GetCreateScript() => throw WithDeployment();
    public string GetCreateIfNotExistsScript() => throw WithDeployment();
    public string GetInsertScript(HistoryRow row) => throw WithDeployment();
    public string GetDeleteScript(string migrationId) => throw WithDeployment();
    public string GetBeginIfNotExistsScript(string migrationId) => throw WithDeployment();
    public string GetBeginIfExistsScript(string migrationId) => throw WithDeployment();
    public string GetEndIfScript() => throw WithDeployment();

    private static NotSupportedException WithDeployment() => new("The migrations history is deployed with each migration, not written separately.");
}
