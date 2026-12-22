using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>Applies and reverts migrations, a Metadata API deployment each.</summary>
public class SalesforceMigrator(
    ICurrentDbContext currentContext,
    IDbContextOptions contextOptions,
    IMigrationsAssembly assembly,
    IHistoryRepository history,
    IMigrationsModelDiffer differ,
    IDatabaseProvider provider,
    ISalesforceClient client,
    ToolingClientAccessor tooling,
    IDiagnosticsLogger<DbLoggerCategory.Migrations> logger) : IMigrator
{
    private readonly SalesforceMigrationsOptions _options = contextOptions.FindExtension<SalesforceMigrationsOptionsExtension>()!.Options;

    public void Migrate(string? targetMigration = null)
        => SalesforceHistoryRepository.Run(async ct =>
        {
            await MigrateAsync(targetMigration, ct).ConfigureAwait(false);
            return true;
        });

    public async Task MigrateAsync(string? targetMigration = null, CancellationToken cancellationToken = default)
    {
        await SalesforceSchemaExtensions.CheckDevelopmentOrgAsync(client, tooling.Client, cancellationToken).ConfigureAwait(false);
        var applied = (await history.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Select(r => r.MigrationId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var steps = Steps(applied, targetMigration);
        if (steps.Count == 0)
        {
            Log("No migrations were applied. The org is already up to date.");
        }

        foreach (var step in steps)
        {
            Log($"{(_options.ValidateOnly ? "Validating" : step.Revert ? "Reverting" : "Applying")} migration '{step.Id}'.");
            var result = await tooling.Client.DeployMetadataAsync(Files(step),
                new SalesforceDeployOptions { CheckOnly = _options.ValidateOnly, Timeout = _options.Timeout }, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException(
                    $"Salesforce refused the deployment {result.Id} of migration '{step.Id}' ({result.Status}); nothing of it was saved, and it isn't recorded as applied:" + Environment.NewLine
                    + string.Join(Environment.NewLine, result.Failures.Select(f => $"  {f.ComponentType} {f.FullName}: {f.Problem}")));
            }

            Log($"Deployment {result.Id}: {result.Status}{(_options.ValidateOnly ? " (validated only, nothing saved)" : "")}.");
            if (_options.ValidateOnly)
            {
                if (steps.Count > 1)
                {
                    Log($"{steps.Count - 1} later migration(s) can't be validated: they build on this one, which isn't applied.");
                }

                return;
            }
        }

        // A data record, so not in the deployment. It changes nothing when it's there, and the next update repeats it.
        if (steps.Count > 0)
        {
            await tooling.Client.AssignPermissionSetAsync(_options.PermissionSetName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public string GenerateScript(string? fromMigration = null, string? toMigration = null, MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
    {
        if (options.HasFlag(MigrationsSqlGenerationOptions.Idempotent))
        {
            throw new NotSupportedException("A Metadata API deployment has no conditions, so there's no idempotent script.");
        }

        var from = fromMigration is null or Migration.InitialDatabase ? null : Find(fromMigration);
        var applied = from == null ? [] : assembly.Migrations.Keys.Where(id => string.Compare(id, from, StringComparison.OrdinalIgnoreCase) <= 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var script = new StringBuilder();
        foreach (var step in Steps(applied, toMigration))
        {
            foreach (var (path, content) in Files(step))
            {
                script.AppendLine($"<!-- {step.Id}{(step.Revert ? " (revert)" : "")}: {path} -->").AppendLine(content).AppendLine();
            }
        }

        return script.ToString();
    }

    public bool HasPendingModelChanges()
    {
        var snapshot = assembly.ModelSnapshot?.Model;
        var last = snapshot == null ? null : SchemaModel.Services.ModelRuntimeInitializer.Initialize(snapshot, designTime: true, validationLogger: null).GetRelationalModel();
        return differ.HasDifferences(last, SchemaModel.For(currentContext.Context).GetRelationalModel());
    }

    private sealed record Step(string Id, Migration Migration, bool Revert, IModel? ResultingModel);

    private List<Step> Steps(HashSet<string> applied, string? target)
    {
        var ids = assembly.Migrations.Keys.ToList();
        var last = target == null ? ids.Count - 1 : target == Migration.InitialDatabase ? -1 : ids.IndexOf(Find(target));
        var migrations = assembly.Migrations.Values.Select(t => assembly.CreateMigration(t, provider.Name)).ToList();
        var revert = Enumerable.Range(0, ids.Count).Where(i => i > last && applied.Contains(ids[i])).Reverse()
            .Select(i => new Step(ids[i], migrations[i], true, i == 0 ? null : migrations[i - 1].TargetModel));
        var apply = Enumerable.Range(0, ids.Count).Where(i => i <= last && !applied.Contains(ids[i]))
            .Select(i => new Step(ids[i], migrations[i], false, migrations[i].TargetModel));
        return [.. revert, .. apply];
    }

    private string Find(string nameOrId)
        => assembly.FindMigrationId(nameOrId) ?? throw new InvalidOperationException($"The migration '{nameOrId}' was not found.");

    private IReadOnlyDictionary<string, string> Files(Step step)
        => MigrationDeployment.Create(step.Revert ? step.Migration.DownOperations : step.Migration.UpOperations, step.Id, step.Revert, step.ResultingModel,
            _options.PermissionSetName, SalesforceSchemaExtensions.ApiVersion(currentContext.Context.Database));

    private void Log(string message) => logger.Logger.LogInformation("{Message}", message);
}
