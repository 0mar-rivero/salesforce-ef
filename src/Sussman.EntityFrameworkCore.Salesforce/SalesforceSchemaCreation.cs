using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Tooling;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>Options of <see cref="SalesforceDatabaseFacadeExtensions.EnsureSalesforceSchemaAsync"/>.</summary>
public sealed record SalesforceSchemaOptions
{
    /// <summary>
    /// The permission set granting the API user access to what's created (objects and fields are invisible to users
    /// until granted): created if needed, and assigned to the API user.
    /// </summary>
    public string PermissionSetName { get; init; } = "EFCore_Schema";

    /// <summary>Validates the deployment without saving anything: <see cref="SalesforceSchemaResult"/> says what would be created.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>How long to wait for the deployment.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>The outcome of <see cref="SalesforceDatabaseFacadeExtensions.EnsureSalesforceSchemaAsync"/>.</summary>
public sealed class SalesforceSchemaResult(
    IReadOnlyList<string> createdObjects, IReadOnlyList<string> createdFields, IReadOnlyList<SalesforceModelIssue> skipped, bool checkOnly)
{
    /// <summary>The custom objects created (or, with <see cref="SalesforceSchemaOptions.CheckOnly"/>, that would be).</summary>
    public IReadOnlyList<string> CreatedObjects { get; } = createdObjects;

    /// <summary>The custom fields created, as <c>Object.Field__c</c> (or that would be).</summary>
    public IReadOnlyList<string> CreatedFields { get; } = createdFields;

    /// <summary>What the model needs but can't be created from it (e.g. a missing standard field, a formula): set it up in the org.</summary>
    public IReadOnlyList<SalesforceModelIssue> Skipped { get; } = skipped;

    public bool CheckOnly { get; } = checkOnly;

    public override string ToString()
        => string.Join(Environment.NewLine,
            CreatedObjects.Select(o => $"{(CheckOnly ? "Would create" : "Created")} object {o}")
                .Concat(CreatedFields.Select(f => $"{(CheckOnly ? "Would create" : "Created")} field {f}"))
                .Concat(Skipped.Select(s => $"Skipped: {s}")));
}

