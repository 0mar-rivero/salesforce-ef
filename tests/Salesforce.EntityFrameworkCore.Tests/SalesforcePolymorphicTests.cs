using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Salesforce.Client;

namespace Salesforce.EntityFrameworkCore.Tests;

/// <summary>Polymorphic lookups: Task.WhatId points at an Account or an Opportunity.</summary>
public class SalesforcePolymorphicTests
{
    private const string TaskOnAccount = """
        {"Id":"00T1","Subject":"Call","WhatId":"001A","What":{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"}}
        """;

    private const string TaskOnOpportunity = """
        {"Id":"00T2","Subject":"Quote","WhatId":"006A","What":{"attributes":{"type":"Opportunity"},"Id":"006A","Amount":500,"IsWon":false,"Name":"Big deal"}}
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforcePolymorphicTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        Returns(TaskOnAccount, TaskOnOpportunity);
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(
                $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!);

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Including_each_target_uses_TYPEOF_and_fills_the_matching_navigation()
    {
        await using var context = CreateContext();

        var tasks = await context.Tasks.Include(t => t.WhatAccount).Include(t => t.WhatOpportunity).ToListAsync();

        Assert.Equal(
            "SELECT Id, Subject, WhatId, TYPEOF What WHEN Account THEN Id, Name WHEN Opportunity THEN Id, Amount, IsWon, Name END FROM Task",
            _executedSoql.Single());

        var onAccount = tasks.Single(t => t.Id == "00T1");
        Assert.Equal("Acme", onAccount.WhatAccount!.Name);
        Assert.Null(onAccount.WhatOpportunity);

        var onOpportunity = tasks.Single(t => t.Id == "00T2");
        Assert.Null(onOpportunity.WhatAccount);
        Assert.Equal(500m, onOpportunity.WhatOpportunity!.Amount);

        // Fixup to the principal's collection works as for any relationship.
        Assert.Same(onAccount, onAccount.WhatAccount.Tasks.Single());
    }

    [Fact]
    public void Filters_check_the_parent_type()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE ((What.Type = 'Account') AND (What.Name = 'Acme'))",
            context.Tasks.Where(t => t.WhatAccount!.Name == "Acme").ToQueryString());

        // Tasks on other objects have no WhatAccount, so its Name is null, which is != "Acme".
        Assert.EndsWith("WHERE ((What.Type != 'Account') OR (What.Name != 'Acme'))",
            context.Tasks.Where(t => t.WhatAccount!.Name != "Acme").ToQueryString());

        Assert.EndsWith("WHERE ((What.Type = 'Opportunity') AND What.Name LIKE 'Big%')",
            context.Tasks.Where(t => t.WhatOpportunity!.Name!.StartsWith("Big")).ToQueryString());
    }

    [Fact]
    public void Comparisons_with_parameters_check_the_type_by_the_parameter_s_value()
    {
        var name = "Acme";
        string? none = null;

        Assert.Equal("SELECT Id, Subject, WhatId FROM Task WHERE ((What.Type != 'Account') OR (What.Name != 'Acme'))", Soql(c => c.Tasks.Where(t => t.WhatAccount!.Name != name)));
        Assert.Equal("SELECT Id, Subject, WhatId FROM Task WHERE ((What.Type = 'Account') AND (What.Name = 'Acme'))", Soql(c => c.Tasks.Where(t => t.WhatAccount!.Name == name)));

        // A null parameter: every task not on an Account has a null WhatAccount.Name.
        Assert.Equal("SELECT Id, Subject, WhatId FROM Task WHERE ((What.Type != 'Account') OR (What.Name = null))", Soql(c => c.Tasks.Where(t => t.WhatAccount!.Name == none)));
        Assert.Equal("SELECT Id, Subject, WhatId FROM Task WHERE ((What.Type = 'Account') AND (What.Name != null))", Soql(c => c.Tasks.Where(t => t.WhatAccount!.Name != none)));
    }

    [Fact]
    public void IsNullOrEmpty_matches_other_parent_types()
        => Assert.Equal(
            "SELECT Id, Subject, WhatId FROM Task WHERE ((What.Type != 'Account') OR ((What.Name = null) OR (What.Name = '')))",
            Soql(c => c.Tasks.Where(t => string.IsNullOrEmpty(t.WhatAccount!.Name))));

    [Fact]
    public void Boolean_fields_of_a_polymorphic_parent_are_rejected()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() => context.Tasks.Where(t => t.WhatOpportunity!.IsWon).ToList());
        Assert.Contains("only filter a polymorphic relationship ('What') by Id and Name, not 'IsWon'", exception.Message);

        exception = Assert.Throws<InvalidOperationException>(() => context.Tasks.Where(t => !t.WhatOpportunity!.IsWon).ToList());
        Assert.Contains("by Id and Name, not 'IsWon'", exception.Message);
    }

    [Fact]
    public void Ordering_by_a_polymorphic_parent_is_rejected()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() => context.Tasks.OrderBy(t => t.WhatAccount!.Name).ToList());

        Assert.Contains("Ordering by a field of the polymorphic relationship 'What' isn't supported", exception.Message);
    }

    /// <summary>The SOQL sent for a query, with parameter values.</summary>
    private string Soql<T>(Func<CrmContext, IQueryable<T>> query)
    {
        _executedSoql.Clear();
        using var context = CreateContext();
        _ = query(context).ToList();
        return _executedSoql.Single();
    }

    [Fact]
    public void Only_Id_and_Name_of_a_polymorphic_parent_can_be_filtered()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Tasks.Where(t => t.WhatOpportunity!.Amount > 100).ToList());

        Assert.Contains("only filter a polymorphic relationship ('What') by Id and Name", exception.Message);
    }

    [Fact]
    public async Task Projected_fields_of_other_types_are_null()
    {
        await using var context = CreateContext();

        var rows = await context.Tasks.Select(t => new { t.Subject, Account = t.WhatAccount!.Name }).ToListAsync();

        Assert.Equal("SELECT Subject, TYPEOF What WHEN Account THEN Name END FROM Task", _executedSoql.Single());
        Assert.Equal([("Call", "Acme"), ("Quote", null)], rows.Select(r => (r.Subject, r.Account)));
    }

    [Fact]
    public void Counting_through_a_polymorphic_parent()
    {
        using var context = CreateContext();

        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":4,"done":true,"records":[]}""")!);

        Assert.Equal(4, context.Tasks.Count(t => t.WhatAccount!.Name == "Acme"));
        Assert.Equal("SELECT COUNT() FROM Task WHERE ((What.Type = 'Account') AND (What.Name = 'Acme'))", _executedSoql.Single());
    }

    [Fact]
    public void The_parent_s_children_are_a_normal_child_relationship()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id, Name, (SELECT Id, Subject, WhatId FROM Tasks) FROM Account",
            context.Accounts.Include(a => a.Tasks).ToQueryString());
    }

    [Fact]
    public async Task Saving_a_task_on_a_new_parent_references_it()
    {
        var calls = new List<IReadOnlyList<SalesforceCompositeSubrequest>>();
        var created = 0;
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                calls.Add(subrequests);
                return subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201,
                        JsonDocument.Parse($$"""{"id":"NEW{{created++}}","success":true}""").RootElement.Clone()))
                    .ToList();
            });

        await using var context = CreateContext();
        context.Tasks.Add(new SalesforceTask { Subject = "Follow up", WhatOpportunity = new Opportunity { Name = "Deal" } });
        await context.SaveChangesAsync();

        var request = calls.Single();
        Assert.Equal(["sobjects/Opportunity", "sobjects/Task"], request.Select(r => r.Url));
        Assert.Equal("@{op0.id}", ((Dictionary<string, object?>)request[1].Body!)["WhatId"]);
    }

    private List<IReadOnlyList<SalesforceCompositeSubrequest>> RecordComposite()
    {
        var calls = new List<IReadOnlyList<SalesforceCompositeSubrequest>>();
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                calls.Add(subrequests);
                return subrequests.Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 204, default)).ToList();
            });
        return calls;
    }

    [Fact]
    public async Task Deleting_a_parent_and_its_tasks_deletes_the_tasks_in_an_earlier_request()
    {
        // Salesforce may cascade a parent's delete to its activities, and then fails the child's own delete in the same
        // transaction (ENTITY_IS_DELETED), even when it comes first. Without cascade configured: separate requests.
        var calls = RecordComposite();
        await using var context = CreateContext();
        var account = new Account { Id = "001A" };
        var task = new SalesforceTask { Id = "00T1", WhatId = "001A" };
        context.AttachRange(account, task);
        context.RemoveRange(account, task);

        Assert.Equal(2, await context.SaveChangesAsync());

        Assert.Equal([["sobjects/Task/00T1"], ["sobjects/Account/001A"]], calls.Select(c => c.Select(r => r.Url).ToArray()));
    }

    [Fact]
    public async Task With_cascade_delete_the_parent_s_delete_removes_its_children()
    {
        var calls = RecordComposite();
        await using var context = new CascadingCrmContext(new DbContextOptionsBuilder<CascadingCrmContext>().UseSalesforce(_client).Options);
        var account = new Account { Id = "001A" };
        var onAccount = new SalesforceTask { Id = "00T1", WhatId = "001A" };
        var elsewhere = new SalesforceTask { Id = "00T2", WhatId = "006B" };
        context.AttachRange(account, onAccount, elsewhere);
        context.RemoveRange(account, onAccount, elsewhere);

        Assert.Equal(3, await context.SaveChangesAsync());

        // One atomic request; the task on the account is deleted by Salesforce's cascade.
        Assert.Equal(["sobjects/Task/00T2", "sobjects/Account/001A"], calls.Single().Select(r => r.Url));
        Assert.All(new object[] { account, onAccount, elsewhere }, e => Assert.Equal(EntityState.Detached, context.Entry(e).State));
    }

    private class CascadingCrmContext(DbContextOptions options) : CrmContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<SalesforceTask>().HasOne(t => t.WhatAccount).WithMany(a => a.Tasks).OnDelete(DeleteBehavior.Cascade);
        }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<SalesforceTask> Tasks => Set<SalesforceTask>();
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<SalesforceTask>(b =>
            {
                b.ToSalesforceObject("Task");

                // One lookup field, several possible parents: a navigation per parent type.
                b.HasOne(t => t.WhatAccount).WithMany(a => a.Tasks).HasForeignKey(t => t.WhatId);
                b.HasOne(t => t.WhatOpportunity).WithMany().HasForeignKey(t => t.WhatId);
            });
    }

    private class SalesforceTask
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? WhatId { get; set; }
        public Account? WhatAccount { get; set; }
        public Opportunity? WhatOpportunity { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<SalesforceTask> Tasks { get; set; } = [];
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? Amount { get; set; }
        public bool IsWon { get; set; }
    }
}
