using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Salesforce.EntityFrameworkCore.Metadata.Internal;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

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
            foreach (var entry in tracker.Entries().ToList())
            {
                if (entry.State is EntityState.Deleted or EntityState.Detached)
                {
                    continue;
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
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
    }
}
