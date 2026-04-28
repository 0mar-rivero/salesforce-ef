using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.Json;
using System.Linq.Expressions;

namespace Salesforce.EntityFrameworkCore.Storage.Internal;

public class SalesforceTypeMappingSource : TypeMappingSource
{
    public SalesforceTypeMappingSource(TypeMappingSourceDependencies dependencies)
        : base(dependencies)
    {
    }

    protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType != null)
        {
            return new SalesforceTypeMapping(clrType);
        }

        return base.FindMapping(mappingInfo);
    }

    private sealed class SalesforceTypeMapping : CoreTypeMapping
    {
        public SalesforceTypeMapping(Type clrType) 
            : base(new CoreTypeMappingParameters(clrType))
        {
        }

        private SalesforceTypeMapping(CoreTypeMappingParameters parameters) 
            : base(parameters)
        {
        }

        protected override CoreTypeMapping Clone(CoreTypeMappingParameters parameters)
            => new SalesforceTypeMapping(parameters);

        public override CoreTypeMapping WithComposedConverter(
            ValueConverter? converter,
            ValueComparer? comparer = null,
            ValueComparer? keyComparer = null,
            CoreTypeMapping? elementMapping = null,
            JsonValueReaderWriter? jsonValueReaderWriter = null)
            => Clone(Parameters.WithComposedConverter(converter, comparer, keyComparer, elementMapping, jsonValueReaderWriter));
    }
}
