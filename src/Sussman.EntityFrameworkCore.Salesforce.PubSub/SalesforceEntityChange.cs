using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.PubSub;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>The kind of a record change.</summary>
public enum SalesforceChangeType
{
    Create,
    Update,
    Delete,
    Undelete,

    /// <summary>
    /// Salesforce couldn't send the change's details (a <c>GAP_</c> event, e.g. after a bulk change outside the
    /// application server): re-read the records.
    /// </summary>
    Gap
}

/// <summary>A change to records of an entity's object, from Change Data Capture.</summary>
/// <typeparam name="TEntity">The entity type whose object changed.</typeparam>
public sealed record SalesforceEntityChange<TEntity>
    where TEntity : class
{
    /// <summary>What happened.</summary>
    public required SalesforceChangeType ChangeType { get; init; }

    /// <summary>The changed records (several when changes are made together).</summary>
    public IReadOnlyList<string> RecordIds { get; init; } = [];

    /// <summary>
    /// The new values: for a create, every field set; for an update, the changed fields (others keep their defaults); for a
    /// delete or a gap, only the Id. Not tracked.
    /// </summary>
    public required TEntity Entity { get; init; }

    /// <summary>The entity properties the change set (for a create, every non-null one).</summary>
    public IReadOnlyList<string> ChangedProperties { get; init; } = [];

    /// <summary>
    /// Properties that changed but whose new value the event doesn't carry (long text fields Salesforce sends as a diff):
    /// not set on <see cref="Entity"/>; re-read them.
    /// </summary>
    public IReadOnlyList<string> StaleProperties { get; init; } = [];

    /// <summary>The underlying event, with its replay id (store it to resume after this change).</summary>
    public required SalesforceEvent RawEvent { get; init; }
}

