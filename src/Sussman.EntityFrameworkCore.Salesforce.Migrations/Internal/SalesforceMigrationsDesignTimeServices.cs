using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sussman.EntityFrameworkCore.Salesforce.Migrations.Internal;

/// <summary>
/// Gives <c>dotnet ef migrations</c> the relational model of the schema instead of the context's model, and what reads it.
/// Contexts without <c>UseSalesforceMigrations</c> keep the tools' own services.
/// </summary>
public class SalesforceMigrationsDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection services)
    {
        // Added after the context's own, which are registered already: the last one is used.
        // The tools read the migrations assembly from a relational extension, which the context's own options don't have.
        services.AddScoped<IDbContextOptions>(sp =>
        {
            var options = ((IInfrastructure<IServiceProvider>)sp.GetRequiredService<ICurrentDbContext>().Context).Instance.GetRequiredService<IDbContextOptions>();
            if (options.FindExtension<SalesforceMigrationsOptionsExtension>() is not { } migrations)
            {
                return options;
            }

            var assembly = migrations.Options.MigrationsAssembly ?? sp.GetRequiredService<ICurrentDbContext>().Context.GetType().Assembly;
            var builder = new DbContextOptionsBuilder((DbContextOptions)options);
            ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
                (SchemaModel.SchemaProviderExtension)new SchemaModel.SchemaProviderExtension().WithMigrationsAssembly(assembly));
            return builder.Options;
        });
        services.AddScoped<IModel>(sp =>
        {
            var context = sp.GetRequiredService<ICurrentDbContext>().Context;
            return UsesMigrations(sp) ? SchemaModel.For(context) : ((IInfrastructure<IServiceProvider>)context).Instance.GetRequiredService<IDesignTimeModel>().Model;
        });
        services.AddScoped<IModelRuntimeInitializer>(sp => UsesMigrations(sp)
            ? SchemaModel.Services.ModelRuntimeInitializer
            : ((IInfrastructure<IServiceProvider>)sp.GetRequiredService<ICurrentDbContext>().Context).Instance.GetRequiredService<IModelRuntimeInitializer>());
        services.AddSingleton<IRelationalTypeMappingSource>(_ => SchemaModel.Services.TypeMappingSource);

        // What the snapshot generator writes relational annotations with (ToTable, HasColumnType). Only this one: the
        // relational services as a whole would also replace the provider's generator of compiled models.
        services.TryAddSingleton<AnnotationCodeGeneratorDependencies>();
        services.TryAddSingleton<IAnnotationCodeGenerator, AnnotationCodeGenerator>();
    }

    private static bool UsesMigrations(IServiceProvider services)
        => services.GetService<IDbContextOptions>()?.FindExtension<SalesforceMigrationsOptionsExtension>() != null;
}
