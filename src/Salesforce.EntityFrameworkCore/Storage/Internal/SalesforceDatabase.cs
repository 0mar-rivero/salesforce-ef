using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

public class SalesforceDatabase : Database
{
    public SalesforceDatabase(DatabaseDependencies dependencies)
        : base(dependencies)
    {
    }

    public override int SaveChanges(IList<IUpdateEntry> entries)
    {
        return 0; // Not implemented yet
    }

    public override Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(0); // Not implemented yet
    }
}
