using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>The context's migrations and snapshot, found as EF Core finds them (its own class is internal API).</summary>
public class SalesforceMigrationsAssembly(ICurrentDbContext currentContext, IDbContextOptions options, IMigrationsIdGenerator idGenerator) : IMigrationsAssembly
{
    private readonly Type _contextType = currentContext.Context.GetType();
    private IReadOnlyDictionary<string, TypeInfo>? _migrations;
    private ModelSnapshot? _snapshot;

    public Assembly Assembly { get; } = options.FindExtension<SalesforceMigrationsOptionsExtension>()?.Options.MigrationsAssembly ?? currentContext.Context.GetType().Assembly;

    public IReadOnlyDictionary<string, TypeInfo> Migrations => _migrations ??= new SortedList<string, TypeInfo>(
        (from type in OfContext<Migration>()
         let id = type.GetCustomAttribute<MigrationAttribute>()?.Id
         where id != null
         select (id, type)).ToDictionary(m => m.id, m => m.type), StringComparer.OrdinalIgnoreCase);

    public ModelSnapshot? ModelSnapshot => _snapshot ??= OfContext<ModelSnapshot>().Select(t => (ModelSnapshot)Activator.CreateInstance(t)!).FirstOrDefault();

    // New in EF Core 11's interface, for "dotnet ef database update --add": migrations compiled by the tool.
    private readonly List<Assembly> _added = [];

    public void AddMigrations(Assembly additional)
    {
        _added.Add(additional);
        _migrations = null;
        _snapshot = null;
    }

    private IEnumerable<TypeInfo> OfContext<T>()
        => _added.AsEnumerable().Reverse().Append(Assembly).SelectMany(a => a.DefinedTypes).Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(T)) && t.GetCustomAttribute<DbContextAttribute>()?.ContextType == _contextType);

    public string? FindMigrationId(string nameOrId)
        => Migrations.Keys.FirstOrDefault(id => string.Equals(id, nameOrId, StringComparison.OrdinalIgnoreCase)
                                                || !idGenerator.IsValidId(nameOrId) && string.Equals(idGenerator.GetName(id), nameOrId, StringComparison.OrdinalIgnoreCase));

    public Migration CreateMigration(TypeInfo migrationClass, string activeProvider)
    {
        var migration = (Migration)Activator.CreateInstance(migrationClass.AsType())!;
        migration.ActiveProvider = activeProvider;
        return migration;
    }
}
