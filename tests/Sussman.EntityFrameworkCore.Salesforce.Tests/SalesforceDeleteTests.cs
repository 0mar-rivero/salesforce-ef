using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Deleting related records together. Verified against an org: Salesforce fails the delete of a child in the same
/// transaction as a parent whose delete cascades to it (ENTITY_IS_DELETED), whatever the order.
/// </summary>
public class SalesforceDeleteTests
{
    private const string Loaded = "Mon, 15 Jan 2024 10:30:00 GMT";
    private static readonly DateTime LoadedDate = new(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc);

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _calls = [];
    private Func<SalesforceCompositeSubrequest, SalesforceCompositeSubresponse> _respond
        = r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
            r.Method == "POST" ? JsonDocument.Parse("""{"id":"NEW","success":true}""").RootElement.Clone() : default);

    public SalesforceDeleteTests()
        => _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _calls.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests.Select(r => _respond(r)).ToList();
            });

    private List<string[]> Requests => _calls.Select(c => c.Select(r => $"{r.Method} {r.Url}").ToArray()).ToList();

    private static DbContextOptions<T> Options<T>(ISalesforceClient client) where T : DbContext
        => new DbContextOptionsBuilder<T>().UseSalesforce(client).Options;

    [Fact]
    public async Task Required_lookups_are_not_cascaded_unless_configured()
    {
        await using var context = new PlainContext(Options<PlainContext>(_client));

        // EF Core would make a required foreign key Cascade; whether Salesforce cascades is up to the org.
        Assert.Equal(DeleteBehavior.ClientNoAction, context.Model.FindEntityType(typeof(Child))!.GetForeignKeys().Single().DeleteBehavior);

        var parent = new Parent { Id = "P1" };
        var child = new Child { Id = "C1", ParentId = "P1" };
        context.AttachRange(parent, child);
        context.RemoveRange(parent, child);

        Assert.Equal(2, await context.SaveChangesAsync());
        Assert.Equal([["DELETE sobjects/Child__c/C1"], ["DELETE sobjects/Parent__c/P1"]], Requests);
    }

    [Fact]
    public async Task A_grandchild_of_a_cascaded_child_is_deleted_before_the_root_parent()
    {
        await using var context = new CascadingContext(Options<CascadingContext>(_client));
        var parent = new Parent { Id = "P1" };
        var child = new Child { Id = "C1", ParentId = "P1" };
        var grandchild = new GrandChild { Id = "G1", ChildId = "C1" };
        context.AttachRange(parent, child, grandchild);
        context.RemoveRange(parent, child, grandchild);

        Assert.Equal(3, await context.SaveChangesAsync());

        // The child goes with the parent (cascade); the grandchild may too, so it's deleted in an earlier request.
        Assert.Equal([["DELETE sobjects/GrandChild__c/G1"], ["DELETE sobjects/Parent__c/P1"]], Requests);
    }

    [Fact]
    public async Task Concurrency_checks_of_later_deletes_run_before_anything_is_deleted()
    {
        await using var context = new PlainContext(Options<PlainContext>(_client));
        var parent = new Parent { Id = "P1", LastModifiedDate = LoadedDate };
        var child = new Child { Id = "C1", ParentId = "P1" };
        context.AttachRange(parent, child);
        context.RemoveRange(parent, child);

        await context.SaveChangesAsync();

        // The parent's check runs first, and isn't repeated after its children are gone (roll-ups may change it).
        Assert.Equal([["PATCH sobjects/Parent__c/P1"], ["DELETE sobjects/Child__c/C1"], ["DELETE sobjects/Parent__c/P1"]], Requests);
        Assert.Equal(Loaded, _calls[0][0].Headers!["If-Unmodified-Since"]);
    }

    [Fact]
    public async Task A_conflict_found_by_the_early_check_deletes_nothing()
    {
        _respond = r => new SalesforceCompositeSubresponse(r.ReferenceId, 412,
            JsonDocument.Parse("""[{"errorCode":"ENTITY_FAILED_IFLASTMODIFIED_ON_UPDATE","message":"modified"}]""").RootElement.Clone());
        await using var context = new PlainContext(Options<PlainContext>(_client));
        var parent = new Parent { Id = "P1", LastModifiedDate = LoadedDate };
        var child = new Child { Id = "C1", ParentId = "P1" };
        context.AttachRange(parent, child);
        context.RemoveRange(parent, child);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Same(parent, exception.Entries.Single().Entity);
        Assert.Single(_calls);
        Assert.Equal(EntityState.Deleted, context.Entry(child).State);
    }

    [Fact]
    public async Task A_refused_early_check_says_that_nothing_was_saved()
    {
        _respond = r => new SalesforceCompositeSubresponse(r.ReferenceId, 400,
            JsonDocument.Parse("""[{"errorCode":"REQUIRED_FIELD_MISSING","message":"Required fields are missing: [Name]","fields":["Name"]}]""").RootElement.Clone());
        await using var context = new PlainContext(Options<PlainContext>(_client));
        var parent = new Parent { Id = "P1", LastModifiedDate = LoadedDate };
        var child = new Child { Id = "C1", ParentId = "P1" };
        context.AttachRange(parent, child);
        context.RemoveRange(parent, child);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.StartsWith("Checking 'Parent' before deleting it failed: ", exception.Message);
        Assert.EndsWith("Required fields are missing: [Name] (fields: Name). Nothing was saved.", exception.Message);
        Assert.Single(_calls);
    }

    [Fact]
    public async Task Cascaded_children_with_a_concurrency_token_are_still_checked()
    {
        await using var context = new CascadingContext(Options<CascadingContext>(_client));
        var parent = new Parent { Id = "P1" };
        var child = new Child { Id = "C1", ParentId = "P1", LastModifiedDate = LoadedDate };
        context.AttachRange(parent, child);
        context.RemoveRange(parent, child);

        Assert.Equal(2, await context.SaveChangesAsync());

        Assert.Equal([["PATCH sobjects/Child__c/C1"], ["DELETE sobjects/Parent__c/P1"]], Requests);
    }

    [Fact]
    public async Task Delete_checks_follow_the_other_writes_of_their_request()
    {
        await using var context = new PlainContext(Options<PlainContext>(_client));
        var parent = new Parent { Id = "P1", LastModifiedDate = LoadedDate };
        context.Attach(parent);
        context.Remove(parent);
        context.Add(new Parent { Name = "New" });

        await context.SaveChangesAsync();

        Assert.Equal(["POST", "GET", "PATCH", "DELETE"], _calls.Single().Select(r => r.Method));
    }

    [Fact]
    public async Task A_long_chain_of_deleted_records_does_not_overflow_the_stack()
    {
        await using var context = new PlainContext(new DbContextOptionsBuilder<PlainContext>()
            .UseSalesforce(_client, o => o.UseSObjectCollections(false)).Options);
        var nodes = Enumerable.Range(0, 5000).Select(i => new Parent { Id = "P" + i, ParentId = i == 0 ? null : "P" + (i - 1) }).ToList();
        context.AttachRange(nodes);
        context.RemoveRange(nodes);

        Assert.Equal(5000, await context.SaveChangesAsync());

        // Deepest first, each in its own request: any of them might cascade to the next.
        Assert.Equal("DELETE sobjects/Parent__c/P4999", Requests[0].Single());
        Assert.Equal("DELETE sobjects/Parent__c/P0", Requests[^1].Single());
    }

    private class PlainContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parent>(b =>
            {
                b.ToSalesforceObject("Parent__c");
                b.Property(p => p.LastModifiedDate).IsConcurrencyToken();
                b.HasOne<Parent>().WithMany().HasForeignKey(p => p.ParentId);
            });
            modelBuilder.Entity<Child>(b =>
            {
                b.ToSalesforceObject("Child__c");
                b.Property(c => c.ParentId).HasSalesforceFieldName("Parent__c");
                b.Property(c => c.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(c => c.Parent).WithMany().HasForeignKey(c => c.ParentId);
            });
            modelBuilder.Entity<GrandChild>(b =>
            {
                b.ToSalesforceObject("GrandChild__c");
                b.Property(g => g.ChildId).HasSalesforceFieldName("Child__c");
                b.HasOne<Child>().WithMany().HasForeignKey(g => g.ChildId);
            });
        }
    }

    private class CascadingContext(DbContextOptions options) : PlainContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Child>().HasOne(c => c.Parent).WithMany().OnDelete(DeleteBehavior.Cascade);
        }
    }

    private class Parent
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? ParentId { get; set; }
        public DateTime? LastModifiedDate { get; set; }
    }

    private class Child
    {
        public string Id { get; set; } = null!;
        public string ParentId { get; set; } = null!;
        public Parent? Parent { get; set; }
        public DateTime? LastModifiedDate { get; set; }
    }

    private class GrandChild
    {
        public string Id { get; set; } = null!;
        public string? ChildId { get; set; }
    }
}
