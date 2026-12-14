using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;

namespace Sussman.EntityFrameworkCore.Salesforce.TestUtilities;

public class SalesforceTestStore : TestStore
{
    public SalesforceTestStore(string name, bool shared)
        : base(name, shared)
    {
    }

    public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
    {
        return builder.UseSalesforce();
    }

    public static SalesforceTestStore Create(string name)
        => new(name, shared: false);

    public static SalesforceTestStore GetOrCreate(string name)
        => new(name, shared: true);
}
