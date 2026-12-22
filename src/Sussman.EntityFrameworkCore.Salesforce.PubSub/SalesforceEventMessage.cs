using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;
using Sussman.Salesforce.PubSub;

namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>A Platform Event received as its entity.</summary>
/// <param name="Entity">The event's values, mapped through the model. Not tracked.</param>
/// <param name="RawEvent">The underlying event: its fields, schema and replay id.</param>
public sealed record SalesforceEventMessage<TEntity>(TEntity Entity, SalesforceEvent RawEvent)
    where TEntity : class
{
    /// <summary>Store it to resume after this event (<see cref="SalesforceSubscribeOptions.ReplayAfter"/>).</summary>
    public string ReplayId => RawEvent.ReplayId;
}

