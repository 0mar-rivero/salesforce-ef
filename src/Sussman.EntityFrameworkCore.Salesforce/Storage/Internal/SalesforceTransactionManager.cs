using System.Transactions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

public class SalesforceTransactionManager : IDbContextTransactionManager
{
    public virtual IDbContextTransaction BeginTransaction()
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

    public virtual Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

    public virtual void CommitTransaction()
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

    public virtual Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

    public virtual void RollbackTransaction()
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

    public virtual Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Salesforce provider does not support transactions.");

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
