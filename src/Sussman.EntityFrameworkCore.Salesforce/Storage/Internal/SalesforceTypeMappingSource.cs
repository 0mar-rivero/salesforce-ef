using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.Json;
using System.Linq.Expressions;

namespace Sussman.EntityFrameworkCore.Salesforce.Storage.Internal;

public class SalesforceTypeMappingSource : TypeMappingSource
{
    public SalesforceTypeMappingSource(TypeMappingSourceDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <summary>CLR types that can be read from and written to Salesforce fields.</summary>
    private static readonly HashSet<Type> SupportedTypes =
    [
        typeof(string), typeof(bool), typeof(char), typeof(Guid),
        typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong),
        typeof(float), typeof(double), typeof(decimal),
        typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan)
    ];

    /// <summary>
    /// Returns <c>null</c> for unsupported types, so that EF Core reports the property as unmappable while the model
    /// is built (instead of failing when a record is read or saved).
    /// </summary>
    protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType == null)
        {
            return base.FindMapping(mappingInfo);
        }

        // Binary (base64) fields, e.g. Attachment.Body, compared by content.
        if (clrType == typeof(byte[]))
        {
            return SalesforceTypeMapping.ForBinary();
        }

        // Multi-select picklists, e.g. string[] Interests ("Golf;Tennis"), compared by their values.
        if (SalesforceMultiSelect.IsStringCollection(clrType))
        {
            return SalesforceTypeMapping.ForMultiSelect(clrType);
        }

        var underlying = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return SupportedTypes.Contains(underlying) || underlying.IsEnum
            ? new SalesforceTypeMapping(clrType)
            : null;
    }
}

/// <summary>The provider's type mapping: values are read and written as their CLR types (see <c>SalesforceValueReader</c>).</summary>
public sealed class SalesforceTypeMapping : CoreTypeMapping
{
    /// <summary>Used by compiled models' generated code, which clones it for each property.</summary>
    public static SalesforceTypeMapping Default { get; } = new(typeof(string));

    public SalesforceTypeMapping(Type clrType) 
        : base(new CoreTypeMappingParameters(clrType))
    {
    }

    public static SalesforceTypeMapping ForBinary()
        => new(new CoreTypeMappingParameters(typeof(byte[]), comparer: new ValueComparer<byte[]>(
            (a, b) => a == null ? b == null : b != null && a.SequenceEqual(b),
            v => v.Length,
            v => v.ToArray())));

    public static SalesforceTypeMapping ForMultiSelect(Type clrType)
        => new(new CoreTypeMappingParameters(clrType, comparer: SalesforceMultiSelect.ComparerFor(clrType)));

    private SalesforceTypeMapping(CoreTypeMappingParameters parameters) 
        : base(parameters)
    {
    }

    protected override CoreTypeMapping Clone(CoreTypeMappingParameters parameters)
    {
        // Compiled models (native AOT) create each property's mapping as Default.Clone(comparer: ...), without the CLR type:
        // the comparer's type is the property's.
        if (parameters.Comparer is { Type: var comparerType } && comparerType != parameters.ClrType && parameters.Converter == null)
        {
            parameters = new CoreTypeMappingParameters(
                comparerType, parameters.Converter, parameters.Comparer, parameters.KeyComparer, parameters.ProviderValueComparer,
                parameters.ValueGeneratorFactory, parameters.ElementTypeMapping, parameters.JsonValueReaderWriter);
        }

        return new SalesforceTypeMapping(parameters);
    }

    public override CoreTypeMapping WithComposedConverter(
        ValueConverter? converter,
        ValueComparer? comparer = null,
        ValueComparer? keyComparer = null,
        CoreTypeMapping? elementMapping = null,
        JsonValueReaderWriter? jsonValueReaderWriter = null)
        => Clone(Parameters.WithComposedConverter(converter, comparer, keyComparer, elementMapping, jsonValueReaderWriter));
}
