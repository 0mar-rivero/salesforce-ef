using Microsoft.EntityFrameworkCore.Storage;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

public class SalesforceDatabaseCreator : IDatabaseCreator
{
    public bool EnsureDeleted() => false;
    public Task<bool> EnsureDeletedAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public bool EnsureCreated() => true;
    public Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public bool CanConnect() => true;
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}
