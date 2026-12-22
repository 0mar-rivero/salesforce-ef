using System.Reflection;
using Sussman.Salesforce.Tooling;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations;

/// <summary>Options of <see cref="Microsoft.EntityFrameworkCore.SalesforceMigrationsExtensions.UseSalesforceMigrations"/>.</summary>
public sealed class SalesforceMigrationsOptions
{
    /// <summary>The assembly with the migrations; null: the context's.</summary>
    public Assembly? MigrationsAssembly { get; set; }

    /// <summary>The tooling client, needed with <c>UseSalesforce(client)</c>; otherwise it's the connection's.</summary>
    public ISalesforceToolingClient? ToolingClient { get; set; }

    /// <summary>Validates the first pending migration in the org (a check-only deployment) and saves nothing.</summary>
    public bool ValidateOnly { get; set; }

    /// <summary>The permission set, deployed with each migration, that grants access to what the migrations' model maps.</summary>
    public string PermissionSetName { get; set; } = "EFCore_Migrations";

    /// <summary>How long to wait for a deployment.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);
}
