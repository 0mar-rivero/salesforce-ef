using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

/// <summary>
/// Writes polymorphic lookup assignments (<c>task.What = opportunity</c>) to their foreign key (<c>WhatId</c>) before a
/// save. EF Core doesn't track the union property itself, so this compares it with the value it had when loaded (or
/// last saved): unchanged unions, including unloaded ones, leave the foreign key alone.
/// </summary>
public sealed class SalesforcePolymorphicSaveInterceptor : SaveChangesInterceptor
{
    public static SalesforcePolymorphicSaveInterceptor Instance { get; } = new();

    /// <summary>The parent each entity's unions held when loaded or last synchronized, by property.</summary>
    private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> Snapshots = new();

    private static readonly object Unset = new();

    /// <summary>
    /// Whether the union was assigned since it was loaded (or last saved), and not saved yet: a query mustn't overwrite
    /// that with the parent from the database.
    /// </summary>
    public static bool HasPendingAssignment(object entity, SalesforcePolymorphicProperty property)
    {
        var value = property.GetValue(entity);
        lock (Snapshots)
        {
            return Snapshots.TryGetValue(entity, out var snapshot) && snapshot.TryGetValue(property.Property.Name, out var seen)
                ? !ReferenceEquals(seen, value)
                : value != null;
        }
    }

    /// <summary>Records the parent a union holds as loaded, so it isn't taken for an assignment.</summary>
    public static void Loaded(object entity, SalesforcePolymorphicProperty property, object? value)
    {
        lock (Snapshots)
        {
            Snapshots.GetOrCreateValue(entity)[property.Property.Name] = value;
        }
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Synchronize(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Synchronize(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Synchronize(DbContext? context)
    {
        if (context == null)
        {
            return;
        }

        var tracker = context.ChangeTracker;
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false; // Entries() would detect changes, and call back into saving.
        try
        {
            // Parents added along the way (task.What = new Opportunity { Owner = ... }) have unions of their own: repeat
            // until no new entities appear.
            var processed = new HashSet<object>(ReferenceEqualityComparer.Instance);
            while (tracker.Entries().Where(e => !processed.Contains(e.Entity)).ToList() is { Count: > 0 } pending)
            {
                foreach (var entry in pending)
                {
                    processed.Add(entry.Entity);
                    SynchronizeEntry(context, entry);
                }
            }
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }

    private static void SynchronizeEntry(DbContext context, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        if (entry.State is EntityState.Deleted or EntityState.Detached)
        {
            return;
        }

        foreach (var polymorphic in SalesforcePolymorphicProperty.For(entry.Metadata))
        {
            var value = polymorphic.GetValue(entry.Entity);
            object? seen;
            lock (Snapshots)
            {
                var snapshot = Snapshots.GetOrCreateValue(entry.Entity);
                seen = snapshot.GetValueOrDefault(polymorphic.Property.Name, Unset);

                // Never loaded nor assigned: a new entity's empty union, or one queried without Include.
                if (seen == Unset && value == null)
                {
                    snapshot[polymorphic.Property.Name] = null;
                    continue;
                }

                if (ReferenceEquals(seen, value))
                {
                    if (value != null)
                    {
                        FollowForeignKey(context, entry, polymorphic, value, snapshot);
                    }

                    continue;
                }

                snapshot[polymorphic.Property.Name] = value;
            }

            var foreignKey = entry.Property(polymorphic.ForeignKeyPropertyName);
            if (value == null)
            {
                foreignKey.CurrentValue = null;
                continue;
            }

            // A parent not tracked yet: new (no Id) is inserted in the same save, existing is attached.
            var parent = context.Entry(value);
            var key = parent.Metadata.FindPrimaryKey()!.Properties[0];
            if (parent.State == EntityState.Detached)
            {
                if (parent.Property(key.Name).CurrentValue == null)
                {
                    context.Add(value);
                }
                else
                {
                    context.Attach(value);
                }
            }

            // The parent's Id, or the temporary key a new parent's insert is referenced by.
            foreignKey.CurrentValue = parent.Property(key.Name).CurrentValue;
        }
    }

    /// <summary>
    /// The foreign key was set to another parent (<c>task.WhatId = id</c>) while the union still holds the one it was loaded with:
    /// the union follows it, as EF Core's fixup does for navigations: the tracked parent with that Id, or none. Left as it was,
    /// assigning the old parent again wouldn't look like a change.
    /// </summary>
    private static void FollowForeignKey(
        DbContext context, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, SalesforcePolymorphicProperty polymorphic, object value,
        Dictionary<string, object?> snapshot)
    {
        var id = entry.Property(polymorphic.ForeignKeyPropertyName).CurrentValue as string;
        if (SameId(id, KeyOf(context.Entry(value))))
        {
            return;
        }

        var parent = id == null
            ? null
            : context.ChangeTracker.Entries()
                .FirstOrDefault(e => polymorphic.Types.Any(t => t.IsInstanceOfType(e.Entity)) && SameId(id, KeyOf(e)))?.Entity;
        polymorphic.SetValue(entry.Entity, parent);
        snapshot[polymorphic.Property.Name] = parent;

        static string? KeyOf(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry parent)
            => parent.Property(parent.Metadata.FindPrimaryKey()!.Properties[0].Name).CurrentValue as string;

        // An Id's 15 characters are the first of its 18.
        static bool SameId(string? left, string? right)
            => left == right
               || left != null && right != null && (left.Length, right.Length) is (15, 18) or (18, 15) && string.CompareOrdinal(left, 0, right, 0, 15) == 0;
    }
}
