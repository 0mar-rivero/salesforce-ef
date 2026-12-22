using System.Transactions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

public class SalesforceTransactionManager : IDbContextTransactionManager
{
    private static NotSupportedException NotSupported()
        => new("Salesforce provider does not support transactions: the REST API has none that span requests. One SaveChanges is "
               + "all-or-nothing up to 500 operations, new parents with their children included, so make the changes in one SaveChanges "
               + "instead of several; ExecuteUpdate, ExecuteDelete and Bulk API operations can't be undone.");

    public virtual IDbContextTransaction BeginTransaction()
        => throw NotSupported();

    public virtual Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public virtual void CommitTransaction()
        => throw NotSupported();

    public virtual Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public virtual void RollbackTransaction()
        => throw NotSupported();

    public virtual Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        => throw NotSupported();

    public virtual IDbContextTransaction? CurrentTransaction => null;

    public virtual void ResetState()
    {
    }

    public virtual Task ResetStateAsync(CancellationToken cancellationToken = default)
    {
        ResetState();
        return Task.CompletedTask;
    }
}
