using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;

namespace Salesforce.EntityFrameworkCore.TestUtilities;

public class SalesforceTestStore : TestStore
{
    public SalesforceTestStore(string name, bool shared)
        : base(name, shared)
    {
    }

    public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
    {
        return builder.UseSalesforce("Host=localhost");
    }

    public static SalesforceTestStore Create(string name)
        => new(name, shared: false);

    public static SalesforceTestStore GetOrCreate(string name)
        => new(name, shared: true);
}
