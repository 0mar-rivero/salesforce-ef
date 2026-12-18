using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Polymorphic lookups: <c>Task.What</c> holds an Account or an Opportunity (a <see cref="SalesforcePolymorphicAttribute"/>
/// struct, a union on .NET 11), mapped to the <c>WhatId</c> field.
/// </summary>
public class SalesforcePolymorphicTests
{
    private const string TaskOnAccount = """
        {"Id":"00T1","Subject":"Call","WhatId":"001A","What":{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"}}
        """;

    private const string TaskOnOpportunity = """
        {"Id":"00T2","Subject":"Quote","WhatId":"006A","What":{"attributes":{"type":"Opportunity"},"Id":"006A","Amount":500,"IsWon":false,"Name":"Big deal"}}
        """;

    private const string TaskOnSomethingElse = """
        {"Id":"00T3","Subject":"Note","WhatId":"a01X","What":{"attributes":{"type":"Project__c"},"Id":"a01X"}}
        """;

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];

    public SalesforcePolymorphicTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        Returns(TaskOnAccount, TaskOnOpportunity, TaskOnSomethingElse);

        var created = 0;
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
                        r.Method == "POST" ? JsonDocument.Parse($$"""{"id":"NEW{{created++}}","success":true}""").RootElement.Clone() : default))
                    .ToList();
            });
    }

    private void Returns(params string[] records)
        => _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>(
                $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""")!);

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    private static string Describe(TaskWhat what)
        => what.Value switch
        {
            Account a => "Account " + a.Name,
            Opportunity o => "Opportunity " + o.Amount,
            null => "none",
            _ => "other"
        };

    [Fact]
    public void The_lookup_maps_to_one_relationship_per_allowed_type()
    {
        using var context = CreateContext();
        var task = context.Model.FindEntityType(typeof(SalesforceTask))!;

        Assert.Null(task.FindProperty(nameof(SalesforceTask.What)));
        Assert.Equal(
            [("WhatId", nameof(Account)), ("WhatId", nameof(Opportunity))],
            task.GetForeignKeys().Select(fk => (fk.Properties.Single().Name, fk.PrincipalEntityType.ClrType.Name)).OrderBy(x => x.Item2));
    }

    [Fact]
    public async Task Include_selects_the_parent_with_TYPEOF_and_fills_the_union()
    {
        await using var context = CreateContext();

        var tasks = await context.Tasks.Include(t => t.What).ToListAsync();

        Assert.Equal(
            "SELECT Id, Subject, WhatId, TYPEOF What WHEN Account THEN Id, Name WHEN Opportunity THEN Id, Amount, IsWon, Name, OwnerId END FROM Task",
            _executedSoql.Single());
        Assert.Equal(["Account Acme", "Opportunity 500", "none"], tasks.Select(t => Describe(t.What)));

        // A parent of a type the model doesn't map: no value, but its Id is still there.
        Assert.Equal("a01X", tasks[2].WhatId);

        // The parents are tracked entities like any other, and fixed up from their side too.
        var account = Assert.IsType<Account>(tasks[0].What.Value);
        Assert.Same(account, context.Accounts.Local.Single());
        Assert.Same(tasks[0], account.Tasks.Single());
    }

    [Fact]
    public async Task Without_Include_the_union_is_empty_and_the_Id_is_kept()
    {
        await using var context = CreateContext();

        var task = (await context.Tasks.ToListAsync())[0];

        Assert.Equal("SELECT Id, Subject, WhatId FROM Task", _executedSoql.Single());
        Assert.Null(task.What.Value);
        Assert.Equal("001A", task.WhatId);
        Assert.Equal(0, await context.SaveChangesAsync());
    }

    [Fact]
    public void Projections_read_a_polymorphic_parent_s_fields_through_TYPEOF()
    {
        using var context = CreateContext();

        var rows = context.Tasks
            .Select(t => new
            {
                t.Subject,
                Account = (t.What.Value as Account)!.Name,
                Opportunity = ((Opportunity)t.What.Value!).Name,
                ((Opportunity)t.What.Value!).Amount,
                Won = ((Opportunity)t.What.Value!).IsWon
            })
            .ToList();

        // The same field of each type is its own TYPEOF branch; other types (and no parent) read as null.
        Assert.Equal(
            "SELECT Subject, TYPEOF What WHEN Account THEN Name WHEN Opportunity THEN Name, Amount, IsWon END FROM Task",
            _executedSoql.Single());
        Assert.Equal([("Call", "Acme", null), ("Quote", null, "Big deal"), ("Note", null, null)],
            rows.Select(r => (r.Subject, r.Account, r.Opportunity)));
        Assert.Equal([null, 500m, null], rows.Select(r => r.Amount));
        Assert.Equal([false, false, false], rows.Select(r => r.Won));
    }

    [Fact]
    public void Grouping_by_a_polymorphic_parent_s_field_fails_clearly()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() => context.Tasks
            .GroupBy(t => (t.What.Value as Account)!.Name).Select(g => new { g.Key, Count = g.Count() }).ToList());

        Assert.Contains("can't group by a field of the polymorphic relationship 'What'", exception.ToString());
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void What_SOQL_can_t_do_with_polymorphic_fields_fails_clearly()
    {
        using var context = CreateContext();

        void Fails(Action query, string message) => Assert.Contains(message, Assert.Throws<InvalidOperationException>(query).ToString());

        Fails(() => context.Tasks.Select(t => (t.What.Value as Account)!.Name).Distinct().ToList(), "can't make values of the polymorphic relationship 'What' distinct");
        Fails(() => context.Tasks.Select(t => ((Opportunity)t.What.Value!).Amount).Sum(), "can't apply SUM to a field of the polymorphic relationship 'What'");
        // Also after DefaultIfEmpty(): refused as SOQL's aggregate, not computed on the client over every task.
        Fails(() => context.Tasks.DefaultIfEmpty().Max(t => ((Opportunity)t!.What.Value!).Amount), "can't apply MAX to a field of the polymorphic relationship 'What'");
        Fails(() => context.Tasks.GroupBy(t => t.Subject).Select(g => g.Max(t => (t.What.Value as Account)!.Name)).ToList(),
            "can't apply MAX to a field of the polymorphic relationship 'What'");
        Fails(() => context.Tasks.Select(t => EF.Functions.ConvertCurrency(((Opportunity)t.What.Value!).Amount)).ToList(),
            "can't apply convertCurrency to a field of the polymorphic relationship 'What'");
        Fails(() => context.Tasks.Select(t => t.What.Value is Account ? "account" : "other").ToList(), "the polymorphic parent isn't loaded there");
        Fails(() => context.Tasks.Select(t => new { Won = ((Opportunity)t.What.Value!).IsWon }).GroupBy(x => x.Won).Select(g => g.Key).ToList(),
            "can't group by a field of the polymorphic relationship 'What'");
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Polymorphic_fields_compose_with_entities_and_filters()
    {
        Returns(TaskOnAccount);
        using var context = CreateContext();

        var row = context.Tasks.Where(t => t.What.Value is Account)
            .Select(t => new { Task = t, Account = (t.What.Value as Account)!.Name })
            .Single();

        Assert.Contains("TYPEOF What WHEN Account THEN Name END", _executedSoql.Single());
        Assert.EndsWith("FROM Task WHERE (What.Type = 'Account') LIMIT 2", _executedSoql.Single());
        Assert.Equal(("Call", "Acme"), (row.Task.Subject, row.Account));
        Assert.Equal("Acme", context.Tasks.Select(t => (t.What.Value as Account)!.Name).First());
    }

    [Fact]
    public void Filters_check_the_parent_type()
    {
        using var context = CreateContext();

        Assert.EndsWith("WHERE (What.Type = 'Account')",
            context.Tasks.Where(t => t.What.Value is Account).ToQueryString());
        Assert.EndsWith("WHERE ((What.Type = 'Account') AND (What.Name = 'Acme'))",
            context.Tasks.Where(t => ((Account)t.What.Value!).Name == "Acme").ToQueryString());

        // Tasks on other objects have no Account, so its Name is null, which is != "Acme".
        Assert.EndsWith("WHERE ((What.Type != 'Account') OR (What.Name != 'Acme'))",
            context.Tasks.Where(t => (t.What.Value as Account)!.Name != "Acme").ToQueryString());
        Assert.EndsWith("WHERE ((What.Type = 'Opportunity') AND What.Name LIKE 'Big%')",
            context.Tasks.Where(t => ((Opportunity)t.What.Value!).Name!.StartsWith("Big")).ToQueryString());

        // The same parent's field equals itself (null equals null); different parents' fields are two fields.
        Assert.DoesNotContain("WHERE", context.Tasks.Where(t => ((Account)t.What.Value!).Name == ((Account)t.What.Value!).Name).ToQueryString());
        Assert.Throws<InvalidOperationException>(() => context.Tasks.Where(t => ((Account)t.What.Value!).Name == ((Opportunity)t.What.Value!).Name).ToQueryString());
    }

    [Fact]
    public void Type_tests_with_a_broader_type_match_every_allowed_type_it_covers()
    {
        using var context = CreateContext();

        // "Has a parent of a mapped type", not "never".
        Assert.EndsWith("WHERE ((What.Type = 'Account') OR (What.Type = 'Opportunity'))",
            context.Tasks.Where(t => t.What.Value is object).ToQueryString());
        Assert.EndsWith("WHERE (What.Type = 'Account')",
            context.Tasks.Where(t => t.What.Value is IHasName).ToQueryString());
        Assert.EndsWith("WHERE (Id = null)",
            context.Tasks.Where(t => t.What.Value is string).ToQueryString());
    }

    [Fact]
    public void Only_Id_and_Name_of_a_polymorphic_parent_can_be_filtered()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Tasks.Where(t => ((Opportunity)t.What.Value!).Amount > 100).ToList());

        Assert.Contains("only filter a polymorphic relationship ('What') by Id and Name", exception.Message);
    }

    [Fact]
    public void Counting_through_the_parent_type()
    {
        using var context = CreateContext();
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""{"totalSize":4,"done":true,"records":[]}""")!);

        Assert.Equal(4, context.Tasks.Count(t => t.What.Value is Opportunity));
        Assert.Equal("SELECT COUNT() FROM Task WHERE (What.Type = 'Opportunity')", _executedSoql.Single());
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
    public void ThenInclude_after_a_polymorphic_lookup_fails_clearly()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Tasks.Include(t => t.What).ThenInclude(w => w.Value).ToList());

        Assert.Contains("ThenInclude after including a polymorphic lookup", exception.Message);
    }

    [Fact]
    public async Task Assigning_a_new_parent_inserts_it_and_references_it()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Name = "Deal" };
        var task = new SalesforceTask { Subject = "Follow up", What = opportunity };
        context.Tasks.Add(task);

        Assert.Equal(2, await context.SaveChangesAsync());

        var request = _saves.Single();
        Assert.Equal(["POST sobjects/Opportunity", "POST sobjects/Task"], request.Select(r => $"{r.Method} {r.Url}"));
        Assert.Equal("@{op0.id}", ((Dictionary<string, object?>)request[1].Body!)["WhatId"]);
        Assert.Equal(opportunity.Id, task.WhatId);
    }

    [Fact]
    public async Task Reassigning_or_clearing_the_lookup_updates_the_field()
    {
        await using var context = CreateContext();
        var task = (await context.Tasks.Include(t => t.What).ToListAsync())[0];

        task.What = new Opportunity { Id = "006B", Name = "Existing" };
        await context.SaveChangesAsync();
        task.What = default;
        await context.SaveChangesAsync();

        Assert.Equal(
            [["PATCH sobjects/Task/00T1 WhatId=006B"], ["PATCH sobjects/Task/00T1 WhatId="]],
            _saves.Select(s => s.Select(r => $"{r.Method} {r.Url} WhatId={((Dictionary<string, object?>)r.Body!)["WhatId"]}").ToArray()));
        Assert.Null(task.WhatId);
    }

    [Fact]
    public async Task Querying_again_keeps_an_assignment_not_saved_yet()
    {
        await using var context = CreateContext();
        var task = (await context.Tasks.Include(t => t.What).ToListAsync())[0];
        var opportunity = new Opportunity { Id = "006B" };

        task.What = opportunity;
        _ = await context.Tasks.Include(t => t.What).ToListAsync();

        Assert.Same(opportunity, task.What.Value);
        await context.SaveChangesAsync();
        Assert.Equal("006B", ((Dictionary<string, object?>)_saves.Single().Single().Body!)["WhatId"]);
    }

    [Fact]
    public async Task A_new_parent_s_own_lookups_are_written_too()
    {
        await using var context = CreateContext();
        var task = new SalesforceTask { Subject = "Kickoff", What = new Opportunity { Name = "Deal", Owner = new User { Id = "005A" } } };
        context.Tasks.Add(task);

        await context.SaveChangesAsync();

        var opportunityInsert = _saves.Single().Single(r => r.Url == "sobjects/Opportunity");
        Assert.Equal("005A", ((Dictionary<string, object?>)opportunityInsert.Body!)["OwnerId"]);
    }

    [Fact]
    public void Including_a_lookup_through_another_relationship_fails_clearly()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Include(a => a.Tasks).ThenInclude(t => t.What).ToList());

        Assert.Contains("Including the polymorphic lookup 'SalesforceTask.What' through another relationship isn't supported", exception.Message);
    }

    [Fact]
    public void A_keyless_allowed_type_fails_clearly()
    {
        using var context = new KeylessContext(new DbContextOptionsBuilder<KeylessContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("'Report', allowed by the polymorphic lookup 'Note.Parent', has no key", exception.Message);
    }

#if NET11_0_OR_GREATER
    [Fact]
    public void A_class_as_the_lookup_type_fails_clearly()
    {
        using var context = new ClassUnionContext(new DbContextOptionsBuilder<ClassUnionContext>().UseSalesforce(_client).Options);

        var exception = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("is of class type 'ClassWhat'; it must be a struct", exception.Message);
    }
#endif

    [Fact]
    public async Task Loading_the_parent_is_not_taken_for_an_assignment()
    {
        await using var context = CreateContext();
        _ = await context.Tasks.Include(t => t.What).ToListAsync();

        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Empty(_saves);
    }

    [Fact]
    public async Task Deleting_a_parent_and_its_tasks_deletes_the_tasks_in_an_earlier_request()
    {
        // Salesforce may cascade a parent's delete to its activities, and then fails the child's own delete in the same
        // transaction (ENTITY_IS_DELETED), even when it comes first. Without cascade configured: separate requests.
        await using var context = CreateContext();
        var account = new Account { Id = "001A" };
        var task = new SalesforceTask { Id = "00T1", WhatId = "001A" };
        context.AttachRange(account, task);
        context.RemoveRange(account, task);

        Assert.Equal(2, await context.SaveChangesAsync());

        Assert.Equal([["sobjects/Task/00T1"], ["sobjects/Account/001A"]], _saves.Select(c => c.Select(r => r.Url).ToArray()));
    }

    [Fact]
    public async Task With_cascade_delete_the_parent_s_delete_removes_its_children()
    {
        await using var context = new CascadingCrmContext(new DbContextOptionsBuilder<CascadingCrmContext>().UseSalesforce(_client).Options);
        var account = new Account { Id = "001A" };
        var onAccount = new SalesforceTask { Id = "00T1", WhatId = "001A" };
        var elsewhere = new SalesforceTask { Id = "00T2", WhatId = "006B" };
        context.AttachRange(account, onAccount, elsewhere);
        context.RemoveRange(account, onAccount, elsewhere);

        Assert.Equal(3, await context.SaveChangesAsync());

        // One atomic request; the task on the account is deleted by Salesforce's cascade.
        Assert.Equal(["sobjects/Task/00T2", "sobjects/Account/001A"], _saves.Single().Select(r => r.Url));
        Assert.All(new object[] { account, onAccount, elsewhere }, e => Assert.Equal(EntityState.Detached, context.Entry(e).State));
    }

    [Fact]
    public async Task ForeignKey_on_the_lookup_names_its_foreign_key_property()
    {
        Returns("""{"Id":"a0A1","RegardingRecordId":"001A","Regarding__r":{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"}}""");
        await using var context = new NamedKeyContext(new DbContextOptionsBuilder<NamedKeyContext>().UseSalesforce(_client).Options);

        Assert.Equal(
            [("RegardingRecordId", nameof(Account)), ("RegardingRecordId", nameof(Opportunity))],
            context.Model.FindEntityType(typeof(Visit))!.GetForeignKeys()
                .Select(fk => (fk.Properties.Single().Name, fk.PrincipalEntityType.ClrType.Name)).OrderBy(x => x.Item2));

        var visit = (await context.Visits.Include(v => v.Regarding).ToListAsync()).Single();

        // The relationship comes from the field (Regarding__c → Regarding__r), not from the property's name.
        Assert.StartsWith("SELECT Id, Regarding__c, TYPEOF Regarding__r WHEN Account THEN Id, Name WHEN Opportunity", _executedSoql.Single());
        Assert.Equal("Account Acme", Describe(visit.Regarding));

        // Setting the lookup sets the named foreign key.
        visit.Regarding = new Opportunity { Id = "006B" };
        context.Attach((Opportunity)visit.Regarding.Value!);
        await context.SaveChangesAsync();
        Assert.Equal("006B", visit.RegardingRecordId);
        Assert.Equal("006B", ((Dictionary<string, object?>)_saves.Single().Single().Body!)["Regarding__c"]);
    }

    [Fact]
    public void ForeignKey_on_the_foreign_key_names_the_lookup()
    {
        using var context = new NamedKeyContext(new DbContextOptionsBuilder<NamedKeyContext>().UseSalesforce(_client).Options);

        Assert.Equal(
            ["ParentRecordId", "ParentRecordId"],
            context.Model.FindEntityType(typeof(Attachment))!.GetForeignKeys().Select(fk => fk.Properties.Single().Name));
    }

    [Fact]
    public void A_ForeignKey_naming_a_missing_property_fails_clearly()
    {
        using var context = new MissingKeyContext(new DbContextOptionsBuilder<MissingKeyContext>().UseSalesforce(_client).Options);

        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("needs a string property 'Nope'", error.Message);
        Assert.Contains("It's named by [ForeignKey]", error.Message);
    }

    [Fact]
    public void ForeignKey_on_a_derived_type_names_a_base_type_s_lookup()
    {
        using var context = new DerivedKeyContext(new DbContextOptionsBuilder<DerivedKeyContext>().UseSalesforce(_client).Options);

        Assert.Equal(["LinkedRecordId", "LinkedRecordId"], context.Model.FindEntityType(typeof(DerivedVisit))!.GetForeignKeys().Select(fk => fk.Properties.Single().Name));
    }

    [Fact]
    public void ForeignKey_attributes_naming_different_properties_fail_clearly()
    {
        using var context = new ConflictingKeyContext(new DbContextOptionsBuilder<ConflictingKeyContext>().UseSalesforce(_client).Options);

        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("is marked [ForeignKey(\"RegardingId\")], but 'RegardingRecordId' is marked [ForeignKey(\"Regarding\")]", error.Message);
    }

    [Fact]
    public void A_polymorphic_lookup_s_relationship_name_can_be_configured_on_its_foreign_key()
    {
        using var context = new RelationshipNameContext(new DbContextOptionsBuilder<RelationshipNameContext>().UseSalesforce(_client).Options);

        Assert.StartsWith("SELECT Id, Regarding__c, TYPEOF Related_Record__r WHEN Account THEN", context.Visits.Include(v => v.Regarding).ToQueryString());
    }

    [Fact]
    public void String_includes_of_a_loosely_typed_query_find_the_entity_type_under_other_operators()
    {
        using var context = new NamedKeyContext(new DbContextOptionsBuilder<NamedKeyContext>().UseSalesforce(_client).Options);
        IQueryable<object> visits = context.Visits;

        var soql = visits.OrderBy(v => ((Visit)v).Id).Include("Regarding").ToQueryString();

        Assert.Contains("TYPEOF Regarding__r WHEN Account THEN", soql);
    }

    private class DerivedKeyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<DerivedVisit> Visits => Set<DerivedVisit>();
    }

    private class ConflictingKeyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<ConflictingVisit> Visits => Set<ConflictingVisit>();
    }

    private class RelationshipNameContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Visit>().Property(v => v.RegardingRecordId).HasSalesforceRelationshipName("Related_Record__r");
    }

    /// <summary>The lookup on a base class, its foreign key on the derived entity type.</summary>
    public abstract class VisitBase
    {
        public string Id { get; set; } = null!;

        public TaskWhat Linked { get; set; }
    }

    public class DerivedVisit : VisitBase
    {
        [System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(Linked))]
        public string? LinkedRecordId { get; set; }
    }

    public class ConflictingVisit
    {
        public string Id { get; set; } = null!;
        public string? RegardingId { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(Regarding))]
        public string? RegardingRecordId { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(RegardingId))]
        public TaskWhat Regarding { get; set; }
    }

    private class NamedKeyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Visit> Visits => Set<Visit>();
        public DbSet<Attachment> Attachments => Set<Attachment>();
    }

    private class MissingKeyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<BrokenVisit> Visits => Set<BrokenVisit>();
    }

    [SalesforceObject("Visit__c")]
    public class Visit
    {
        public string Id { get; set; } = null!;

        [SalesforceField("Regarding__c")]
        public string? RegardingRecordId { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(RegardingRecordId))]
        public TaskWhat Regarding { get; set; }
    }

    public class Attachment
    {
        public string Id { get; set; } = null!;

        [System.ComponentModel.DataAnnotations.Schema.ForeignKey(nameof(Parent))]
        public string? ParentRecordId { get; set; }

        public TaskWhat Parent { get; set; }
    }

    public class BrokenVisit
    {
        public string Id { get; set; } = null!;

        [System.ComponentModel.DataAnnotations.Schema.ForeignKey("Nope")]
        public TaskWhat Regarding { get; set; }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<SalesforceTask> Tasks => Set<SalesforceTask>();
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SalesforceTask>().ToSalesforceObject("Task");

            // The parent's side of one of the lookup's relationships.
            modelBuilder.Entity<Account>().HasMany(a => a.Tasks).WithOne().HasForeignKey(t => t.WhatId);
        }
    }

    private class CascadingCrmContext(DbContextOptions options) : CrmContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Account>().HasMany(a => a.Tasks).WithOne().HasForeignKey(t => t.WhatId).OnDelete(DeleteBehavior.Cascade);
        }
    }

    private class KeylessContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Note> Notes => Set<Note>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Report>().HasNoKey();
    }

    [SalesforcePolymorphic(typeof(Account), typeof(Report))]
    public readonly struct NoteParent
    {
        public object? Value { get; }
        public NoteParent(Account value) => Value = value;
        public NoteParent(Report value) => Value = value;
    }

    public class Note
    {
        public string Id { get; set; } = null!;
        public string? ParentId { get; set; }
        public NoteParent Parent { get; set; }
    }

    public class Report
    {
        public string? Name { get; set; }
    }

#if NET11_0_OR_GREATER
    private class ClassUnionContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<ClassUnionTask> Tasks => Set<ClassUnionTask>();
    }

    /// <summary>C# 15 allows custom unions as classes; the provider needs a struct ("no parent" is its default).</summary>
    [System.Runtime.CompilerServices.Union]
    public sealed class ClassWhat
    {
        public object? Value { get; }
        public ClassWhat(Account value) => Value = value;
    }

    public class ClassUnionTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public ClassWhat? What { get; set; }
    }
#endif

    public interface IHasName
    {
        string? Name { get; }
    }

    [SalesforcePolymorphic(typeof(User))]
    public readonly struct OpportunityOwner
    {
        public object? Value { get; }
        public OpportunityOwner(User value) => Value = value;
        public static implicit operator OpportunityOwner(User value) => new(value);
    }

    public class User
    {
        public string Id { get; set; } = null!;
    }

    [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
    public readonly struct TaskWhat
    {
        public object? Value { get; }
        public TaskWhat(Account value) => Value = value;
        public TaskWhat(Opportunity value) => Value = value;
        public static implicit operator TaskWhat(Account value) => new(value);
        public static implicit operator TaskWhat(Opportunity value) => new(value);
    }

    public class SalesforceTask
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? WhatId { get; set; }
        public TaskWhat What { get; set; }
    }

    public class Account : IHasName
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public List<SalesforceTask> Tasks { get; set; } = [];
    }

    public class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public decimal? Amount { get; set; }
        public bool IsWon { get; set; }
        public string? OwnerId { get; set; }
        public OpportunityOwner Owner { get; set; }
    }
}
