using System.Runtime.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.TestUtilities;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// The specification suites' evaluator (<see cref="InMemorySoqlExecutor"/>) orders text as Salesforce does
/// (<see cref="SalesforceCollation"/>), also an enum's text (its picklist values).
/// </summary>
public class SpecificationEvaluatorTextOrderTests
{
    private static readonly Item[] Rows =
    [
        new() { Id = "a01", Name = "b", Code = Code.Letter },
        new() { Id = "a02", Name = "_x", Code = Code.Underscore },
        new() { Id = "a03", Name = "9", Code = null },
    ];

    private static ItemContext CreateContext()
        => new(new DbContextOptionsBuilder<ItemContext>()
            .UseSalesforce(Substitute.For<ISalesforceClient>())
            .ReplaceService<ISalesforceQueryExecutor, Executor>()
            .Options);

    [Fact]
    public async Task Text_and_an_enum_s_text_are_ordered_as_Salesforce_orders_text()
    {
        await using var context = CreateContext();

        // _ before the digits before the letters (OrdinalIgnoreCase puts _ after the letters).
        Assert.Equal(["_x", "9", "b"], await context.Items.OrderBy(i => i.Name).Select(i => i.Name).ToListAsync());
        Assert.Equal(["9", "_x"], (await context.Items.Where(i => string.Compare(i.Name, "a") < 0).Select(i => i.Name).ToListAsync()).Order(StringComparer.Ordinal));

        // MAX of an enum compares its stored text: "b" (Letter) after "_x" (Underscore).
        Assert.Equal(Code.Letter, await context.Items.MaxAsync(i => i.Code));
        Assert.Equal(Code.Underscore, await context.Items.MinAsync(i => i.Code));
    }

    private sealed class Executor() : InMemorySoqlExecutor(new Data());

    private sealed class Data : ISetSource
    {
        public IQueryable<TEntity> Set<TEntity>()
            where TEntity : class
            => (typeof(TEntity) == typeof(Item) ? Rows.Cast<TEntity>() : Array.Empty<TEntity>()).AsQueryable();
    }

    private class ItemContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Item>(b =>
            {
                b.ToSalesforceObject("Item__c");
                b.Property(i => i.Code).HasSalesforceFieldName("Code__c").IsSalesforcePicklist(false);
            });
    }

    public class Item
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public Code? Code { get; set; }
    }

    // Declared in the opposite order of the text, so the enum's order and the text's differ.
    public enum Code
    {
        [EnumMember(Value = "b")] Letter,
        [EnumMember(Value = "_x")] Underscore
    }
}
