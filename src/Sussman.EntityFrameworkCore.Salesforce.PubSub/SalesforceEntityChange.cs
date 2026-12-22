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
/// <param name="ChangeType">What happened.</param>
/// <param name="RecordIds">The changed records (several when changes are made together).</param>
/// <param name="Entity">
/// The new values: for a create, every field set; for an update, the changed fields (others keep their defaults); for a
/// delete or a gap, only the Id. Not tracked.
/// </param>
/// <param name="ChangedProperties">The entity properties the change set (for a create, every non-null one).</param>
/// <param name="RawEvent">The underlying event, with its replay id (store it to resume after this change).</param>
/// <param name="StaleProperties">
/// Properties that changed but whose new value the event doesn't carry (long text fields Salesforce sends as a diff):
/// not set on <paramref name="Entity"/>; re-read them.
/// </param>
public sealed record SalesforceEntityChange<TEntity>(
    SalesforceChangeType ChangeType,
    IReadOnlyList<string> RecordIds,
    TEntity Entity,
    IReadOnlyList<string> ChangedProperties,
    SalesforceEvent RawEvent,
    IReadOnlyList<string> StaleProperties)
    where TEntity : class;

