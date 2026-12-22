using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using Sussman.Salesforce.Rest;
using SchemaPlan = Microsoft.EntityFrameworkCore.SalesforceSchemaExtensions.SchemaPlan;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>
/// The relational model of what a Salesforce model maps: a table per object, a column per custom field, a foreign key per
/// lookup. It's a second model, of a private context with a relational provider that never runs a query: EF Core's own
/// relational model, differ and snapshot generator work on it, and the provider's model stays as it is.
/// </summary>
public static class SchemaModel
{
    public const string RelationshipName = "Salesforce:RelationshipName";
    public const string ReferenceTo = "Salesforce:ReferenceTo";
    public const string PicklistValues = "Salesforce:PicklistValues";
    public const string ExternalId = "Salesforce:ExternalId";

    private static readonly ConditionalWeakTable<IModel, IModel> Models = new();

    /// <summary>The EF Core relational services of the private context.</summary>
    public static SchemaServices Services { get; } = new();

    public static IModel For(DbContext context)
        => Models.GetValue(((IInfrastructure<IServiceProvider>)context).Instance.GetRequiredService<IDesignTimeModel>().Model, static source =>
        {
            using var schema = new SchemaContext(source);
            return schema.GetService<IDesignTimeModel>().Model;
        });

    public static bool IsCustomObject(string name) => name.EndsWith("__c", StringComparison.OrdinalIgnoreCase);

    internal static void Build(ModelBuilder modelBuilder, IModel source)
    {
        var groups = source.GetEntityTypes().Where(e => e.FindPrimaryKey() != null && !e.IsOwned())
            .GroupBy(e => e.GetSalesforceObjectName(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();

        // The Schema package's own mapping, with every standard object described as having no fields, so that what it
        // plans is what the model maps rather than what an org lacks.
        var plan = new SchemaPlan(
            groups.Where(g => !IsCustomObject(g.Key)).ToDictionary(g => g.Key, g => (SalesforceObjectDescription?)new SalesforceObjectDescription { Name = g.Key }, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase));
        foreach (var group in groups)
        {
            plan.Add(group.Key, group.ToList());
        }

        foreach (var group in groups)
        {
            modelBuilder.Entity(group.Key, entity =>
            {
                entity.ToTable(group.Key);
                entity.Property<string>("Id").HasColumnType("Id").ValueGeneratedNever();
                entity.HasKey("Id");
                foreach (var field in plan.Fields.GetValueOrDefault(group.Key) ?? [])
                {
                    AddColumn(entity, field);
                }
            });
        }

        foreach (var group in groups)
        {
            foreach (var field in plan.Fields.GetValueOrDefault(group.Key) ?? [])
            {
                if (Text(field, "referenceTo") is { } principal && modelBuilder.Model.FindEntityType(principal) != null)
                {
                    modelBuilder.Entity(group.Key).HasOne(principal, null).WithMany().HasForeignKey(Text(field, "fullName")!).OnDelete(DeleteBehavior.SetNull);
                }
            }
        }
    }

    private static void AddColumn(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder entity, XElement field)
    {
        var type = Text(field, "type")!;
        var (clrType, columnType) = type switch
        {
            "Text" or "LongTextArea" => (typeof(string), $"{type}({Text(field, "length")})"),
            "Number" => (typeof(decimal?), $"Number({Text(field, "precision")},{Text(field, "scale")})"),
            "Checkbox" => (typeof(bool), type),
            "Date" => (typeof(DateOnly?), type),
            "DateTime" => (typeof(DateTime?), type),
            "Time" => (typeof(TimeOnly?), type),
            _ => (typeof(string), type)
        };
        var property = entity.Property(clrType, Text(field, "fullName")!).HasColumnType(columnType);
        if (Text(field, "relationshipName") is { } relationship)
        {
            property.HasAnnotation(RelationshipName, relationship).HasAnnotation(ReferenceTo, Text(field, "referenceTo"));
        }

        if (Text(field, "externalId") == "true")
        {
            property.HasAnnotation(ExternalId, true);
        }

        var values = field.Descendants().Where(e => e.Name.LocalName == "value").Select(v => Text(v, "fullName")!).ToArray();
        if (values.Length > 0)
        {
            property.HasAnnotation(PicklistValues, values);
        }
    }

    private static string? Text(XElement element, string name) => element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    /// <summary>EF Core's relational services, resolved from the private context by their public interfaces.</summary>
    public sealed class SchemaServices
    {
        private readonly SchemaContext _context = new(null);

        public IMigrationsIdGenerator MigrationsIdGenerator => _context.GetService<IMigrationsIdGenerator>();
        public IRelationalTypeMappingSource TypeMappingSource => _context.GetService<IRelationalTypeMappingSource>();
        public IModelRuntimeInitializer ModelRuntimeInitializer => _context.GetService<IModelRuntimeInitializer>();
        public IMigrationsModelDiffer CreateDiffer(out IDisposable owner)
        {
            var context = new SchemaContext(null);
            owner = context;
            return context.GetService<IMigrationsModelDiffer>();
        }
    }

    private sealed class SchemaContext(IModel? source) : DbContext(Options)
    {
        private static readonly DbContextOptions Options = CreateOptions();

        public IModel? Source { get; } = source;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            if (Source != null)
            {
                Build(modelBuilder, Source);
            }
        }

        private static DbContextOptions CreateOptions()
        {
            var builder = new DbContextOptionsBuilder<SchemaContext>();
            ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(new SchemaProviderExtension());
            return builder.ReplaceService<IModelCacheKeyFactory, CacheKeys>().Options;
        }

        private sealed class CacheKeys : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime) => (((SchemaContext)context).Source, designTime);
        }
    }

    internal sealed class SchemaProviderExtension : RelationalOptionsExtension
    {
        public override DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

        protected override RelationalOptionsExtension Clone() => new SchemaProviderExtension();

        public override void ApplyServices(IServiceCollection services)
            => new EntityFrameworkRelationalServicesBuilder(services)
                .TryAdd<LoggingDefinitions, SchemaLoggingDefinitions>()
                .TryAdd<IDatabaseProvider, DatabaseProvider<SchemaProviderExtension>>()
                .TryAdd<IRelationalTypeMappingSource, SchemaTypeMappingSource>()
                .TryAdd<IRelationalAnnotationProvider, SchemaAnnotationProvider>()
                .TryAdd<ISqlGenerationHelper, RelationalSqlGenerationHelper>()
                .TryAdd<IProviderConventionSetBuilder, SchemaConventionSetBuilder>()
                .TryAdd<IModificationCommandBatchFactory, NoCommands>()
                .TryAdd<IUpdateSqlGenerator, NoUpdates>()
                .TryAdd<IRelationalConnection, NoConnection>()
                .TryAdd<IRelationalDatabaseCreator>(_ => throw NoCommands.Unsupported())
                .TryAdd<IHistoryRepository>(_ => throw NoCommands.Unsupported())
                .TryAddCoreServices();

        private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : RelationalExtensionInfo(extension)
        {
            public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
            {
            }
        }
    }

    private sealed class SchemaLoggingDefinitions : RelationalLoggingDefinitions;

    private sealed class NoCommands : IModificationCommandBatchFactory
    {
        public ModificationCommandBatch Create() => throw Unsupported();
        public static NotSupportedException Unsupported() => new("Salesforce migrations have no SQL connection or commands.");
    }

    /// <summary>EF Core resolves the connection with any relational context; this one is never opened.</summary>
    private sealed class NoConnection(RelationalConnectionDependencies dependencies) : RelationalConnection(dependencies)
    {
        protected override System.Data.Common.DbConnection CreateDbConnection() => throw NoCommands.Unsupported();
    }

    private sealed class NoUpdates(UpdateSqlGeneratorDependencies dependencies) : UpdateSqlGenerator(dependencies);

    /// <summary>Lookups are indexed by Salesforce, so foreign keys get no index of their own.</summary>
    private sealed class SchemaConventionSetBuilder(
        ProviderConventionSetBuilderDependencies dependencies, RelationalConventionSetBuilderDependencies relationalDependencies)
        : RelationalConventionSetBuilder(dependencies, relationalDependencies)
    {
        public override ConventionSet CreateConventionSet()
        {
            var conventions = base.CreateConventionSet();
            conventions.Remove(typeof(ForeignKeyIndexConvention));
            return conventions;
        }
    }

    private sealed class SchemaAnnotationProvider(RelationalAnnotationProviderDependencies dependencies) : RelationalAnnotationProvider(dependencies)
    {
        public override IEnumerable<IAnnotation> For(IColumn column, bool designTime)
            => column.PropertyMappings.First().Property.GetAnnotations().Where(a => a.Name.StartsWith("Salesforce:", StringComparison.Ordinal));
    }

    /// <summary>Column types are Salesforce's field types, as written: <c>Text(80)</c>, <c>Number(18,2)</c>, <c>Lookup</c>.</summary>
    private sealed class SchemaTypeMappingSource(TypeMappingSourceDependencies dependencies, RelationalTypeMappingSourceDependencies relationalDependencies)
        : RelationalTypeMappingSource(dependencies, relationalDependencies)
    {
        protected override RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo info)
        {
            var type = info.ClrType is { } clr ? Nullable.GetUnderlyingType(clr) ?? clr : null;
            var name = info.StoreTypeName;
            return type switch
            {
                _ when type == typeof(bool) => new BoolTypeMapping(name ?? "Checkbox"),
                _ when type == typeof(decimal) => new DecimalTypeMapping(name ?? "Number(18,2)"),
                _ when type == typeof(int) => new IntTypeMapping(name ?? "Number(18,0)"),
                _ when type == typeof(DateOnly) => new DateOnlyTypeMapping(name ?? "Date"),
                _ when type == typeof(DateTime) => new DateTimeTypeMapping(name ?? "DateTime"),
                _ when type == typeof(TimeOnly) => new TimeOnlyTypeMapping(name ?? "Time"),
                _ when type == typeof(string) || type == null && name != null => new StringTypeMapping(name ?? "Text(255)", System.Data.DbType.String),
                _ => null
            };
        }
    }
}
