using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace Sussman.EntityFrameworkCore.Salesforce.ValueGeneration.Internal;

public class SalesforceValueGeneratorSelector(ValueGeneratorSelectorDependencies dependencies)
    : ValueGeneratorSelector(dependencies)
{
    protected override ValueGenerator? FindForType(IProperty property, ITypeBase typeBase, Type clrType)
        => clrType == typeof(string)
            ? new SalesforceTemporaryIdValueGenerator()
            : base.FindForType(property, typeBase, clrType);
}

/// <summary>
/// Generates placeholder string keys for added entities. The real ID is assigned by Salesforce on insert and
/// written back during <c>SaveChanges</c>.
/// </summary>
public class SalesforceTemporaryIdValueGenerator : ValueGenerator<string>
{
    public override bool GeneratesTemporaryValues => true;

    public override string Next(EntityEntry entry) => "tmp-" + Guid.NewGuid().ToString("N");
}
