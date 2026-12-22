using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Sussman.Salesforce;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// What a support desk with a background sync writes against a model mapped as the scaffolder maps it: case queues, polymorphic
/// owners and task lookups, comments, files, removed children, concurrency, and changes. Queries are compared with LINQ to objects
/// over the records the test creates (named with <see cref="LiveSettings.RecordPrefix"/>) and deletes, even when it fails. No record
/// has a real email address, and no email header is sent.
/// </summary>
[Trait("Category", "Live")]
public class LiveSupportDeskTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task Queues_lookups_and_details_return_what_LINQ_does()
    {
        var tag = Tag();
        try
        {
            await SeedAsync(tag);
            await using var db = CreateContext();
            var cases = await db.Cases.AsNoTracking().Where(c => c.Subject!.StartsWith(tag)).ToListAsync();
            var comments = await db.CaseComments.AsNoTracking().Where(c => c.Parent!.Subject!.StartsWith(tag)).ToListAsync();
            Assert.Equal(4, cases.Count);
            Assert.Equal(3, comments.Count);

            // The queue, by priority (the picklist's order), and SLA filters with the arithmetic on the value.
            string[] priorities = ["High", "Medium", "Low"];
            Assert.Equal(
                cases.Where(c => !c.IsClosed).OrderBy(c => Array.IndexOf(priorities, c.Priority)).ThenBy(c => c.Subject, StringComparer.Ordinal).Select(c => c.Subject),
                await db.Cases.Where(c => c.Subject!.StartsWith(tag) && !c.IsClosed).OrderBy(c => c.Priority).ThenBy(c => c.Subject).Select(c => c.Subject).ToListAsync());
            var due = DateTimeOffset.UtcNow.AddHours(4);
            Assert.Equal(cases.Count(c => c.CreatedDate < due), await db.Cases.CountAsync(c => c.Subject!.StartsWith(tag) && c.CreatedDate < due));

            // The latest comment, cases without comments, and open child cases (the same object: read and filtered on the client).
            Assert.Equal(
                cases.OrderBy(c => c.Subject, StringComparer.Ordinal)
                    .Select(c => (c.Subject, comments.Where(m => m.ParentId == c.Id).OrderByDescending(m => m.CommentBody, StringComparer.Ordinal).Select(m => m.CommentBody).FirstOrDefault())),
                (await db.Cases.Where(c => c.Subject!.StartsWith(tag)).OrderBy(c => c.Subject)
                    .Select(c => new { c.Subject, Latest = c.CaseComments.OrderByDescending(m => m.CommentBody).Select(m => m.CommentBody).FirstOrDefault() })
                    .ToListAsync()).Select(c => (c.Subject, c.Latest)));
            Assert.Equal(cases.Count(c => comments.All(m => m.ParentId != c.Id)), await db.Cases.CountAsync(c => c.Subject!.StartsWith(tag) && !c.CaseComments.Any()));
            Assert.Equal(
                [tag + "-login"],
                await db.Cases.Where(c => c.Subject!.StartsWith(tag) && c.Cases.Count(k => !k.IsClosed) > 0).Select(c => c.Subject).ToListAsync());

            // Polymorphic lookups: by type, null, and a user's fields; projected; the contact's fields through a semi-join.
            var me = await db.Cases.Where(c => c.Subject!.StartsWith(tag)).Select(c => (c.Owner.Value as DeskUser)!.Username).FirstAsync();
            Assert.Equal(4, await db.Cases.CountAsync(c => c.Subject!.StartsWith(tag) && (c.Owner.Value as DeskUser)!.Username == me && (c.Owner.Value as DeskUser)!.IsActive));
            Assert.Equal(0, await db.Cases.CountAsync(c => c.Subject!.StartsWith(tag) && c.Owner.Value is DeskGroup));
            Assert.Equal(
                [tag + "-alone"], await db.Tasks.Where(t => t.Subject!.StartsWith(tag) && t.What.Value == null && t.Who.Value == null).Select(t => t.Subject).ToListAsync());
            Assert.Equal(
                [tag + "-call"],
                await db.Tasks.Where(t => t.Subject!.StartsWith(tag) && db.Contacts.Where(c => c.Email == "ann@example.com").Select(c => c.Id).Contains(t.WhoId)).Select(t => t.Subject).ToListAsync());
            var task = await db.Tasks.Include(t => t.Who).Include(t => t.What).SingleAsync(t => t.Subject == tag + "-call");
            Assert.Equal(tag + "-Ann", Assert.IsType<DeskContact>(task.Who.Value).LastName);
            Assert.Equal(tag + "-login", Assert.IsType<DeskCase>(task.What.Value).Subject);

            // A null test of the parent in a projection.
            Assert.Equal(
                ["(none)", "(none)", tag + "-Ann", "(none)"],
                await db.Cases.Where(c => c.Subject!.StartsWith(tag)).OrderBy(c => c.Subject).Select(c => c.Contact == null ? "(none)" : c.Contact.LastName).ToListAsync());
        }
        finally
        {
            await CleanUpAsync(tag);
        }
    }

    [LiveFact]
    public async Task A_query_too_long_for_a_URL_runs()
    {
        await using var db = CreateContext();
        var ids = Enumerable.Range(0, 1200).Select(i => $"500000000{i:D6}").ToList();

        Assert.Empty(await db.Cases.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject).ToListAsync());
        Assert.Empty(await db.Cases.IncludeDeleted().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject).ToListAsync());
    }

    [LiveFact]
    public async Task Files_orphaned_comments_and_concurrency()
    {
        var tag = Tag();
        try
        {
            await SeedAsync(tag);
            await using var db = CreateContext();
            var @case = await db.Cases.Include(c => c.CaseComments).Include(c => c.Owner).SingleAsync(c => c.Subject == tag + "-login");

            // A comment removed from the case is deleted.
            @case.CaseComments.RemoveAll(c => c.CommentBody == "first");
            await db.SaveChangesAsync();
            Assert.Equal(["second"], await db.CaseComments.AsNoTracking().Where(c => c.ParentId == @case.Id).Select(c => c.CommentBody).ToListAsync());

            // A file on the case, read back through its links.
            await db.AddFileAsync(@case, tag + "-log.txt", new MemoryStream("hello"u8.ToArray()));
            Assert.Equal([tag + "-log"], await db.ContentDocumentLinks.Where(l => l.LinkedEntityId == @case.Id).Select(l => l.ContentDocument!.Title).ToListAsync());

            // Two agents edit the same case.
            await db.Entry(@case).ReloadAsync();
            await using (var other = CreateContext())
            {
                (await other.Cases.SingleAsync(c => c.Id == @case.Id)).Priority = "Low";
                await Task.Delay(1100); // LastModifiedDate counts seconds
                await other.SaveChangesAsync();
            }

            @case.Status = "Closed";
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
            await db.Entry(@case).ReloadAsync();
            @case.Status = "Closed";
            await db.SaveChangesAsync();
            Assert.True(await db.Cases.AsNoTracking().Where(c => c.Id == @case.Id).Select(c => c.IsClosed).SingleAsync());
        }
        finally
        {
            await CleanUpAsync(tag);
        }
    }

    [LiveFact]
    public async Task A_background_sync_loads_reads_and_follows_changes()
    {
        var tag = Tag();
        try
        {
            var since = DateTimeOffset.UtcNow.AddMinutes(-1);
            await using var db = CreateContext();
            var contact = new DeskContact { LastName = tag + "-Bulk" };
            db.Add(contact);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var cases = Enumerable.Range(0, 20).Select(i => new DeskCase { Subject = $"{tag}-{i:D2}", Status = "New", Contact = contact }).ToList();
            Assert.Equal(20, await db.Cases.BulkInsertAsync(cases));
            Assert.All(cases, c => Assert.Equal(contact.Id, c.ContactId));

            var read = 0;
            await foreach (var row in db.Cases.AsNoTracking().Where(c => c.Subject!.StartsWith(tag)).OrderBy(c => c.Subject).AsAsyncEnumerable())
            {
                Assert.Equal($"{tag}-{read++:D2}", row.Subject);
            }

            Assert.Equal(20, read);

            // Whatever Salesforce says it covered, the next sync doesn't start before this one.
            var changes = await db.Cases.GetChangesAsync(since);
            Assert.True(changes.LatestDateCovered >= since);
            var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => db.ContentDocumentLinks.GetChangesAsync(since));
            Assert.Contains("SystemModstamp", exception.Message);
        }
        finally
        {
            await CleanUpAsync(tag);
        }
    }

    private static string Tag() => LiveSettings.RecordPrefix + Guid.NewGuid().ToString("N")[..8];

    private DeskContext CreateContext()
        => new(new DbContextOptionsBuilder<DeskContext>().UseSalesforce(LiveSettings.CreateConfig()).LogTo(output.WriteLine, LogLevel.Information).Options);

    private async Task SeedAsync(string tag)
    {
        await using var context = CreateContext();
        var ann = new DeskContact { LastName = tag + "-Ann", Email = "ann@example.com" };
        var login = new DeskCase { Subject = tag + "-login", Status = "New", Priority = "High", Contact = ann };
        login.CaseComments.Add(new DeskCaseComment { CommentBody = "first" });
        login.CaseComments.Add(new DeskCaseComment { CommentBody = "second" });
        login.Tasks.Add(new DeskTask { Subject = tag + "-call", Status = "Not Started", Priority = "High", Who = ann });
        var jam = new DeskCase { Subject = tag + "-jam", Status = "Working", Priority = "Medium" };
        jam.CaseComments.Add(new DeskCaseComment { CommentBody = "jam" });
        login.Cases.Add(new DeskCase { Subject = tag + "-child", Status = "New", Priority = "Low" });
        context.AddRange(login, jam, new DeskCase { Subject = tag + "-refund", Status = "Closed", Priority = "Low" });
        context.Add(new DeskTask { Subject = tag + "-alone", Status = "In Progress", Priority = "Normal" });
        await context.SaveChangesAsync();
    }

    private async Task CleanUpAsync(string tag)
    {
        await using var context = CreateContext();
        var failures = new List<string>();
        foreach (var (name, delete, left) in new (string, Func<Task<int>>, Func<Task<int>>)[]
                 {
                     ("files", () => context.ContentDocuments.Where(d => d.Title!.StartsWith(tag)).ExecuteDeleteAsync(), () => context.ContentDocuments.CountAsync(d => d.Title!.StartsWith(tag))),
                     ("tasks", () => context.Tasks.Where(t => t.Subject!.StartsWith(tag)).ExecuteDeleteAsync(), () => context.Tasks.CountAsync(t => t.Subject!.StartsWith(tag))),
                     ("cases", () => context.Cases.Where(c => c.Subject!.StartsWith(tag)).ExecuteDeleteAsync(), () => context.Cases.CountAsync(c => c.Subject!.StartsWith(tag))),
                     ("contacts", () => context.Contacts.Where(c => c.LastName!.StartsWith(tag)).ExecuteDeleteAsync(), () => context.Contacts.CountAsync(c => c.LastName!.StartsWith(tag)))
                 })
        {
            try
            {
                await delete();
                if (await left() is > 0 and var count)
                {
                    failures.Add($"{count} {name} left");
                }
            }
            catch (Exception e)
            {
                failures.Add($"{name}: {e.Message}");
            }
        }

        output.WriteLine($"Cleaned up {tag}: {(failures.Count == 0 ? "nothing left" : string.Join("; ", failures))}");
        Assert.Empty(failures);
    }

    /// <summary>Mapped as the scaffolder maps these fields (see docs/scaffolding.md), a subset of each object's.</summary>
    private class DeskContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<DeskCase> Cases => Set<DeskCase>();
        public DbSet<DeskCaseComment> CaseComments => Set<DeskCaseComment>();
        public DbSet<DeskContact> Contacts => Set<DeskContact>();
        public DbSet<DeskTask> Tasks => Set<DeskTask>();
        public DbSet<DeskDocument> ContentDocuments => Set<DeskDocument>();
        public DbSet<DeskDocumentLink> ContentDocumentLinks => Set<DeskDocumentLink>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DeskCase>(b =>
            {
                b.ToSalesforceObject("Case");
                b.Property(e => e.Status).IsSalesforcePicklist("New", "Working", "Escalated", "Closed");
                b.Property(e => e.Priority).IsSalesforcePicklist("High", "Medium", "Low");
                b.Property(e => e.IsClosed).ValueGeneratedOnAddOrUpdate();
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(e => e.Contact).WithMany().HasForeignKey(e => e.ContactId);
                b.HasOne(e => e.Parent).WithMany(p => p.Cases).HasForeignKey(e => e.ParentId);
                b.HasMany(e => e.Tasks).WithOne().HasForeignKey(e => e.WhatId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<DeskCaseComment>(b =>
            {
                b.ToSalesforceObject("CaseComment");
                b.Property(e => e.ParentId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
                b.Property(e => e.CommentBody).IsSalesforceGroupable(false);
                b.HasOne(e => e.Parent).WithMany(p => p.CaseComments).HasForeignKey(e => e.ParentId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<DeskContact>().ToSalesforceObject("Contact");
            modelBuilder.Entity<DeskTask>(b =>
            {
                b.ToSalesforceObject("Task");
                b.Property(e => e.Status).IsSalesforcePicklist("Not Started", "In Progress", "Completed", "Waiting on someone else", "Deferred");
                b.Property(e => e.Priority).IsSalesforcePicklist("High", "Normal", "Low");
            });
            modelBuilder.Entity<DeskUser>().ToSalesforceObject("User");
            modelBuilder.Entity<DeskGroup>().ToSalesforceObject("Group");
            modelBuilder.Entity<DeskDocument>().ToSalesforceObject("ContentDocument");
            modelBuilder.Entity<DeskDocumentLink>(b =>
            {
                b.ToSalesforceObject("ContentDocumentLink");
                b.HasOne(e => e.ContentDocument).WithMany().HasForeignKey(e => e.ContentDocumentId);
            });
        }
    }

    public class DeskCase
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? Status { get; set; }
        public string? Priority { get; set; }
        public bool IsClosed { get; private set; }
        public DateTimeOffset? CreatedDate { get; private set; }
        public DateTimeOffset? LastModifiedDate { get; private set; }
        public string? ContactId { get; set; }
        public DeskContact? Contact { get; set; }
        public string? ParentId { get; set; }
        public DeskCase? Parent { get; set; }
        public string? OwnerId { get; set; }
        public DeskCaseOwner Owner { get; set; }
        public List<DeskCase> Cases { get; set; } = [];
        public List<DeskCaseComment> CaseComments { get; set; } = [];
        public List<DeskTask> Tasks { get; set; } = [];
    }

    public class DeskCaseComment
    {
        public string Id { get; set; } = null!;
        public string? CommentBody { get; set; }
        public string? ParentId { get; set; }
        public DeskCase? Parent { get; set; }
    }

    public class DeskContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
    }

    public class DeskTask
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? Status { get; set; }
        public string? Priority { get; set; }
        public string? WhoId { get; set; }
        public DeskTaskWho Who { get; set; }
        public string? WhatId { get; set; }
        public DeskTaskWhat What { get; set; }
    }

    public class DeskUser
    {
        public string Id { get; set; } = null!;
        public string? Name { get; private set; }
        public string? Username { get; set; }
        public bool IsActive { get; set; }
    }

    public class DeskGroup
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    public class DeskDocument
    {
        public string Id { get; set; } = null!;
        public string? Title { get; set; }
    }

    public class DeskDocumentLink
    {
        public string Id { get; set; } = null!;
        public string? LinkedEntityId { get; set; }
        public string? ContentDocumentId { get; set; }
        public DeskDocument? ContentDocument { get; set; }
    }

    [SalesforcePolymorphic(typeof(DeskUser), typeof(DeskGroup))]
    public readonly struct DeskCaseOwner
    {
        public object? Value { get; }
        public DeskCaseOwner(DeskUser value) => Value = value;
        public DeskCaseOwner(DeskGroup value) => Value = value;
    }

    [SalesforcePolymorphic(typeof(DeskContact))]
    public readonly struct DeskTaskWho
    {
        public object? Value { get; }
        public DeskTaskWho(DeskContact value) => Value = value;
        public static implicit operator DeskTaskWho(DeskContact value) => new(value);
    }

    [SalesforcePolymorphic(typeof(DeskCase))]
    public readonly struct DeskTaskWhat
    {
        public object? Value { get; }
        public DeskTaskWhat(DeskCase value) => Value = value;
    }
}
