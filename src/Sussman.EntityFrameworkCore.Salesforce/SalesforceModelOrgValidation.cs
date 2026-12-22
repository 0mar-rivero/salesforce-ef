using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce;

public enum SalesforceModelIssueSeverity
{
    /// <summary>Queries or saves involving the mapping will fail.</summary>
    Error,

    /// <summary>The mapping works, but may fail for some records or operations.</summary>
    Warning
}

/// <summary>A difference between the EF Core model and the Salesforce org.</summary>
public sealed record SalesforceModelIssue(
    SalesforceModelIssueSeverity Severity,
    string EntityType,
    string? Member,
    string Message)
{
    public override string ToString()
        => $"{Severity}: {EntityType}{(Member == null ? "" : "." + Member)}: {Message}";
}

/// <summary>The result of <see cref="SalesforceDatabaseFacadeExtensions.ValidateSalesforceModelAsync"/>.</summary>
public sealed class SalesforceModelValidationResult
{
    internal SalesforceModelValidationResult(IReadOnlyList<SalesforceModelIssue> issues)
    {
        Issues = issues;
    }

    public IReadOnlyList<SalesforceModelIssue> Issues { get; }

    public bool HasErrors => Issues.Any(i => i.Severity == SalesforceModelIssueSeverity.Error);

    /// <summary>Throws an <see cref="InvalidOperationException"/> listing every issue if there is any error.</summary>
    public void ThrowIfInvalid()
    {
        if (HasErrors)
        {
            throw new InvalidOperationException(
                "The EF Core model doesn't match the Salesforce org:" + Environment.NewLine
                + string.Join(Environment.NewLine, Issues.Select(i => "  " + i)));
        }
    }

    public override string ToString() => string.Join(Environment.NewLine, Issues);
}

