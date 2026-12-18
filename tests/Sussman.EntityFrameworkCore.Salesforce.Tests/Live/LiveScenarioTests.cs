using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
#if !NET11_0_OR_GREATER
using Xunit.Abstractions; // xunit v3 (EF Core 11) has ITestOutputHelper in Xunit
#endif

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live;

/// <summary>
/// What a small CRM app writes against a model mapped as the scaffolder maps it (concurrency tokens, picklists and the
/// fields Salesforce can't group, filter or sort by marked, Salesforce's cascades): dashboards, paged and searched lists,
/// details pages, projections, nullable values, date filters, child collections, compiled queries, and saves. Each query
/// is compared with LINQ to objects over the records the test creates (named with <see cref="LiveSettings.RecordPrefix"/>)
/// and deletes, even when it fails.
/// </summary>
[Trait("Category", "Live")]
public class LiveScenarioTests(ITestOutputHelper output)
{
    [LiveFact]
    public async Task The_model_matches_the_org()
    {
        await using var context = CreateContext();

        var result = await context.Database.ValidateSalesforceModelAsync();

        output.WriteLine(result.ToString());
        Assert.Empty(result.Issues);
    }

    [LiveFact]
    public async Task Dashboards_lists_and_details_return_what_LINQ_does()
    {
        var tag = Tag();
        try
        {
            await SeedAsync(tag);
            List<CrmAccount> seeded;
            await using (var context = CreateContext())
            {
                seeded = await context.Accounts.AsNoTracking().Where(a => a.Name!.StartsWith(tag))
                    .Include(a => a.Contacts).Include(a => a.Opportunities).Include(a => a.Cases).ToListAsync();
            }

            Assert.Equal(3, seeded.Count);
            var opportunities = seeded.SelectMany(a => a.Opportunities).ToList();
            var cases = seeded.SelectMany(a => a.Cases).ToList();
            var contacts = seeded.SelectMany(a => a.Contacts).ToList();
            var today = DateOnly.FromDateTime(DateTime.UtcNow);

            await using var db = CreateContext();

            // Dashboards: the pipeline by stage, its total, open cases by priority, top accounts, revenue by industry.
            Assert.Equal(
                opportunities.Where(o => !o.IsClosed).GroupBy(o => o.StageName).Select(g => (g.Key, g.Count(), g.Sum(o => o.Amount))).Order(),
                (await db.Opportunities.Where(o => o.Name!.StartsWith(tag) && !o.IsClosed).GroupBy(o => o.StageName)
                    .Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount) }).ToListAsync())
                .Select(g => (g.Key, g.Count, g.Total)).Order());
            Assert.Equal(opportunities.Where(o => !o.IsClosed).Sum(o => o.Amount ?? 0),
                await db.Opportunities.Where(o => o.Name!.StartsWith(tag) && !o.IsClosed).SumAsync(o => o.Amount ?? 0));
            Assert.Equal(
                cases.Where(c => !c.IsClosed).GroupBy(c => c.Priority).Select(g => (g.Key, g.Count())).OrderByDescending(g => g.Item2).ThenBy(g => g.Key, StringComparer.Ordinal),
                (await db.Cases.Where(c => c.Subject!.StartsWith(tag) && !c.IsClosed).GroupBy(c => c.Priority)
                    .Select(g => new { g.Key, Count = g.Count() }).OrderByDescending(g => g.Count).ThenBy(g => g.Key).ToListAsync())
                .Select(g => (g.Key, g.Count)));
            Assert.Equal(seeded.OrderByDescending(a => a.AnnualRevenue).Take(2).Select(a => a.Name),
                await db.Accounts.Where(a => a.Name!.StartsWith(tag)).OrderByDescending(a => a.AnnualRevenue).Take(2).Select(a => a.Name).ToListAsync());
            Assert.Equal(
                seeded.GroupBy(a => a.Industry).Select(g => (g.Key, g.Sum(a => a.AnnualRevenue), g.Count())).OrderByDescending(g => g.Item2),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag)).GroupBy(a => a.Industry)
                    .Select(g => new { g.Key, Revenue = g.Sum(a => a.AnnualRevenue), Count = g.Count() }).OrderByDescending(g => g.Revenue).ToListAsync())
                .Select(g => (g.Key, g.Revenue, g.Count)));
            Assert.Equal(
                opportunities.GroupBy(o => (o.CloseDate.Year, o.CloseDate.Month)).Select(g => (g.Key.Year, g.Key.Month, g.Sum(o => o.Amount))).Order(),
                (await db.Opportunities.Where(o => o.Name!.StartsWith(tag)).GroupBy(o => new { o.CloseDate.Year, o.CloseDate.Month })
                    .Select(g => new { g.Key.Year, g.Key.Month, Total = g.Sum(o => o.Amount) }).ToListAsync())
                .Select(g => (g.Year, g.Month, g.Total)).Order());
            var industries = seeded.ToDictionary(a => a.Id, a => a.Industry);
            Assert.Equal(
                opportunities.GroupBy(o => industries[o.AccountId!]).Select(g => (g.Key, g.Count())).Order(),
                (await db.Opportunities.Where(o => o.Name!.StartsWith(tag)).GroupBy(o => o.Account!.Industry)
                    .Select(g => new { g.Key, Count = g.Count() }).ToListAsync()).Select(g => (g.Key, g.Count)).Order());

            // A paged, searched and filtered list, with its total.
            string? search = "a", industry = "Energy";
            IQueryable<CrmAccount> list = db.Accounts.Where(a => a.Name!.StartsWith(tag));
            if (!string.IsNullOrWhiteSpace(search))
            {
                list = list.Where(a => a.Name!.Contains(search));
            }

            if (industry != null)
            {
                list = list.Where(a => a.Industry == industry);
            }

            var expected = seeded.Where(a => a.Name!.Contains(search, StringComparison.OrdinalIgnoreCase) && a.Industry == industry)
                .OrderBy(a => a.Name, StringComparer.Ordinal).ToList();
            Assert.Equal(expected.Count, await list.CountAsync());
            Assert.Equal(expected.Skip(1).Take(1).Select(a => a.Name), await list.OrderBy(a => a.Name).Skip(1).Take(1).Select(a => a.Name).ToListAsync());
            Assert.Equal(contacts.Count(c => c.Email?.Contains("EXAMPLE", StringComparison.OrdinalIgnoreCase) == true),
                await db.Contacts.CountAsync(c => c.LastName!.StartsWith(tag) && c.Email!.Contains("EXAMPLE", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(contacts.Count(c => !string.IsNullOrEmpty(c.Email)),
                await db.Contacts.CountAsync(c => c.LastName!.StartsWith(tag) && !string.IsNullOrEmpty(c.Email)));
            var stages = new[] { "Prospecting", "Qualification" };
            Assert.Equal(opportunities.Count(o => stages.Contains(o.StageName)),
                await db.Opportunities.CountAsync(o => o.Name!.StartsWith(tag) && stages.Contains(o.StageName)));

            // A details page: an account with its contacts (ordered), its open opportunities and its owner; a contact's
            // account and the account's owner; explicit loading.
            var alphaId = seeded.Single(a => a.Name == tag + "-Alpha").Id;
            var alpha = await db.Accounts.Include(a => a.Contacts.OrderBy(c => c.LastName)).Include(a => a.Opportunities.Where(o => !o.IsClosed))
                .Include(a => a.Owner).SingleAsync(a => a.Id == alphaId);
            Assert.Equal(3, alpha.Contacts.Count);
            Assert.Equal(2, alpha.Opportunities.Count);
            Assert.NotNull(alpha.Owner?.Name);
            var contact = await db.Contacts.Include(c => c.Account).ThenInclude(a => a!.Owner).Where(c => c.LastName!.StartsWith(tag)).OrderBy(c => c.LastName).FirstAsync();
            Assert.NotNull(contact.Account?.Owner?.Name);

            // Projections: a DTO with the owner's name, a count and a filtered sum of children; children's DTOs; nullable values.
            Assert.Equal(
                seeded.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => (a.Name, a.Contacts.Count, a.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount))),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag)).OrderBy(a => a.Name)
                    .Select(a => new { a.Name, Owner = a.Owner!.Name, Contacts = a.Contacts.Count, Won = a.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount) })
                    .ToListAsync()).Select(a => (a.Name, a.Contacts, a.Won)));
            Assert.Equal(
                seeded.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => (a.Name, a.Opportunities.OrderByDescending(o => o.CloseDate).Select(o => o.Name).FirstOrDefault())),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag)).OrderBy(a => a.Name)
                    .Select(a => new { a.Name, Latest = a.Opportunities.OrderByDescending(o => o.CloseDate).Select(o => o.Name).FirstOrDefault() })
                    .ToListAsync()).Select(a => (a.Name, a.Latest)));
            Assert.Equal(contacts.Count, (await db.Accounts.Where(a => a.Name!.StartsWith(tag))
                .Select(a => new { a.Name, Contacts = a.Contacts.Select(c => new { c.Id, Full = c.FirstName + " " + c.LastName }).ToList() })
                .ToListAsync()).Sum(a => a.Contacts.Count));
            Assert.Equal(
                contacts.OrderBy(c => c.LastName, StringComparer.Ordinal).Select(c => (c.Email ?? "(none)", seeded.Single(a => a.Id == c.AccountId).Name, c.Title ?? c.FirstName ?? "?")),
                (await db.Contacts.Where(c => c.LastName!.StartsWith(tag)).OrderBy(c => c.LastName)
                    .Select(c => new { Email = c.Email ?? "(none)", Account = c.Account != null ? c.Account.Name : "(no account)", Title = c.Title ?? c.FirstName ?? "?" })
                    .ToListAsync()).Select(c => (c.Email, c.Account, c.Title)));
            Assert.Equal(opportunities.Count(o => !(o.Amount > 500)),
                await db.Opportunities.CountAsync(o => o.Name!.StartsWith(tag) && !(o.Amount > 500)));

            // Dates: this month, the last 30 days, today, overdue.
            var first = new DateOnly(today.Year, today.Month, 1);
            var next = first.AddMonths(1);
            Assert.Equal(opportunities.Count(o => o.CloseDate >= first && o.CloseDate < next),
                await db.Opportunities.CountAsync(o => o.Name!.StartsWith(tag) && o.CloseDate >= first && o.CloseDate < next));
            Assert.Equal(seeded.Count, await db.Accounts.CountAsync(a => a.Name!.StartsWith(tag) && a.CreatedDate >= DateTime.UtcNow.AddDays(-30)));
            Assert.Equal(seeded.Count, await db.Accounts.CountAsync(a => a.Name!.StartsWith(tag) && a.CreatedDate.Date == DateTime.UtcNow.Date));
            Assert.Equal(opportunities.Count(o => !o.IsClosed && o.CloseDate < today),
                await db.Opportunities.CountAsync(o => o.Name!.StartsWith(tag) && !o.IsClosed && o.CloseDate < DateOnly.FromDateTime(DateTime.UtcNow)));
            Assert.Equal(1, await db.Tasks.CountAsync(t => t.Subject!.StartsWith(tag) && t.ActivityDate == today));

            // Children: Any, !Any, All, a count and a conditional count in a projection.
            Assert.Equal(seeded.Where(a => a.Contacts.Any(c => c.Email == null)).Select(a => a.Name).Order(),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag) && a.Contacts.Any(c => c.Email == null)).Select(a => a.Name).ToListAsync()).Order());
            Assert.Equal(seeded.Where(a => !a.Opportunities.Any()).Select(a => a.Name),
                await db.Accounts.Where(a => a.Name!.StartsWith(tag) && !a.Opportunities.Any()).Select(a => a.Name).ToListAsync());
            Assert.Equal(seeded.Where(a => a.Opportunities.All(o => o.IsClosed)).Select(a => a.Name).Order(),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag) && a.Opportunities.All(o => o.IsClosed)).Select(a => a.Name).ToListAsync()).Order());
            Assert.Equal(
                seeded.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => (a.Opportunities.Count(o => o.IsWon), a.Opportunities.Count(o => !o.IsClosed))),
                (await db.Accounts.Where(a => a.Name!.StartsWith(tag)).OrderBy(a => a.Name)
                    .Select(a => new { Won = a.Opportunities.Count(o => o.IsWon), Open = a.Opportunities.Count(o => !o.IsClosed) }).ToListAsync())
                .Select(a => (a.Won, a.Open)));

            // Compiled queries.
            Assert.Equal(3, (await AccountById(db, alphaId))!.Contacts.Count);
            var page = new List<string?>();
            await foreach (var name in AccountsPage(db, tag, 1, 2))
            {
                page.Add(name);
            }

            Assert.Equal(seeded.OrderBy(a => a.Name, StringComparer.Ordinal).Skip(1).Take(2).Select(a => a.Name), page);
            Assert.Equal(opportunities.Count(o => !o.IsClosed), await OpenOpportunities(db, tag));
        }
        finally
        {
            await CleanUpAsync(tag);
        }
    }

    [LiveFact]
    public async Task Saves_of_a_CRM_app_are_applied()
    {
        var tag = Tag();
        try
        {
            await SeedAsync(tag);
            var gammaId = await Read(db => db.Accounts.Where(a => a.Name == tag + "-Gamma").Select(a => a.Id).SingleAsync());

            // A tracked update, also of a complex type's member; an update of an object read without tracking.
            await using (var db = CreateContext())
            {
                var beta = await db.Accounts.SingleAsync(a => a.Name == tag + "-Beta");
                beta.Phone = "555-0199";
                await db.SaveChangesAsync();
            }

            Assert.Equal("555-0199", await Read(db => db.Accounts.Where(a => a.Name == tag + "-Beta").Select(a => a.Phone).SingleAsync()));
            var detached = await Read(db => db.Accounts.AsNoTracking().SingleAsync(a => a.Id == gammaId));
            detached.Website = "https://gamma.example.com";
            await using (var db = CreateContext())
            {
                db.Accounts.Update(detached);
                await db.SaveChangesAsync();
            }

            Assert.Equal("https://gamma.example.com", await Read(db => db.Accounts.Where(a => a.Id == gammaId).Select(a => a.Website).SingleAsync()));

            // An entity attached with only its Id is refused before it's sent (Salesforce would refuse its If-Unmodified-Since
            // of year 1 as a conflict), and saved once it has the version it was read with.
            await using (var db = CreateContext())
            {
                var stub = new CrmAccount { Id = gammaId };
                db.Accounts.Attach(stub);
                stub.Site = "HQ";
                Assert.Contains("IsConcurrencyToken(false)", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync())).Message);
                db.Entry(stub).Property(a => a.LastModifiedDate).OriginalValue
                    = await Read(c => c.Accounts.Where(a => a.Id == gammaId).Select(a => a.LastModifiedDate).SingleAsync());
                await db.SaveChangesAsync();
            }

            Assert.Equal("HQ", await Read(db => db.Accounts.Where(a => a.Id == gammaId).Select(a => a.Site).SingleAsync()));

            // A conflicting change since the record was read.
            await using (var first = CreateContext())
            await using (var second = CreateContext())
            {
                var mine = await first.Contacts.SingleAsync(c => c.LastName == tag + "-Jones");
                var theirs = await second.Contacts.SingleAsync(c => c.LastName == tag + "-Jones");
                await Task.Delay(1100); // If-Unmodified-Since has one-second precision.
                mine.Title = "First";
                await first.SaveChangesAsync();
                theirs.Title = "Second";
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
            }

            // A record Salesforce refuses, in a save and in a partial save.
            await using (var db = CreateContext())
            {
                db.Opportunities.Add(new CrmOpportunity { Name = tag + "-bad", CloseDate = DateOnly.FromDateTime(DateTime.UtcNow), AccountId = gammaId });
                var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                Assert.Contains("REQUIRED_FIELD_MISSING", refused.Message);
            }

            await using (var db = CreateContext())
            {
                var good = new CrmContact { LastName = tag + "-partial", AccountId = gammaId };
                db.Contacts.AddRange(good, new CrmContact { FirstName = "No last name", AccountId = gammaId });
                var result = await db.SaveChangesPartialAsync();
                Assert.NotNull(good.Id);
                Assert.Equal("REQUIRED_FIELD_MISSING", Assert.Single(result.Failures).Errors.Single().ErrorCode);
            }

            // A child added to a loaded parent, a child moved to another parent, and a delete.
            await using (var db = CreateContext())
            {
                var gamma = await db.Accounts.Include(a => a.Contacts).SingleAsync(a => a.Id == gammaId);
                gamma.Contacts.Add(new CrmContact { LastName = tag + "-NewKid" });
                var moved = await db.Opportunities.SingleAsync(o => o.Name == tag + "-B2");
                moved.AccountId = gammaId;
                db.Contacts.Remove(gamma.Contacts.Single(c => c.LastName == tag + "-partial"));
                await db.SaveChangesAsync();
            }

            Assert.Equal([tag + "-B2"], await Read(db => db.Opportunities.Where(o => o.AccountId == gammaId).Select(o => o.Name).ToListAsync()));
            Assert.Equal([tag + "-NewKid"], await Read(db => db.Contacts.Where(c => c.AccountId == gammaId).Select(c => c.LastName).ToListAsync()));

            // Set-based changes: values constant, computed from each record and from a variable; deletes.
            await using (var db = CreateContext())
            {
                var open = await db.Opportunities.CountAsync(o => o.Name!.StartsWith(tag) && !o.IsClosed);
                Assert.Equal(open, await db.Opportunities.Where(o => o.Name!.StartsWith(tag) && !o.IsClosed)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextStep, "Call back").SetProperty(o => o.Description, o => o.Name + " (bulk)")));
                Assert.All(await db.Opportunities.Where(o => o.Name!.StartsWith(tag) && !o.IsClosed).Select(o => new { o.Name, o.NextStep, o.Description }).ToListAsync(),
                    o => Assert.Equal(("Call back", o.Name + " (bulk)"), (o.NextStep, o.Description)));
                decimal? bump = 10m;
                // Read without tracking: ExecuteUpdate doesn't change tracked entities, and a query returns them as tracked.
                var amounts = await db.Opportunities.AsNoTracking().Where(o => o.Name!.StartsWith(tag) && o.Amount != null).ToDictionaryAsync(o => o.Id, o => o.Amount);
                await db.Opportunities.Where(o => o.Name!.StartsWith(tag) && o.Amount != null).ExecuteUpdateAsync(s => s.SetProperty(o => o.Amount, o => o.Amount + bump));
                Assert.Equal(amounts.ToDictionary(p => p.Key, p => p.Value + 10m),
                    await db.Opportunities.AsNoTracking().Where(o => o.Name!.StartsWith(tag) && o.Amount != null).ToDictionaryAsync(o => o.Id, o => o.Amount));
                Assert.Equal(2, await db.Leads.Where(l => l.Company!.StartsWith(tag)).ExecuteDeleteAsync());
            }
        }
        finally
        {
            await CleanUpAsync(tag);
        }
    }

    private static string Tag() => LiveSettings.RecordPrefix + "scenario-" + Guid.NewGuid().ToString("N")[..8];

    private CrmScenarioContext CreateContext()
        => new(new DbContextOptionsBuilder<CrmScenarioContext>()
            .UseSalesforce(LiveSettings.CreateConfig())
            .LogTo(output.WriteLine, LogLevel.Information)
            .Options);

    private async Task<T> Read<T>(Func<CrmScenarioContext, Task<T>> query)
    {
        await using var context = CreateContext();
        return await query(context);
    }

    /// <summary>Three accounts with contacts, opportunities, cases and a task, and two leads, in one SaveChanges.</summary>
    private async Task SeedAsync(string tag)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var context = CreateContext();
        var alpha = new CrmAccount { Name = tag + "-Alpha", Industry = "Energy", AnnualRevenue = 5_000_000m, Rating = "Hot", NumberOfEmployees = 100 };
        alpha.Contacts.Add(new CrmContact { FirstName = "Ann", LastName = tag + "-Smith", Email = "ann@example.com" });
        alpha.Contacts.Add(new CrmContact { FirstName = "Bob", LastName = tag + "-Jones" });
        alpha.Contacts.Add(new CrmContact { LastName = tag + "-Zed", Email = "zed@EXAMPLE.com", Title = "CTO" });
        alpha.Opportunities.Add(new CrmOpportunity { Name = tag + "-A1", StageName = "Prospecting", Amount = 1000m, CloseDate = today });
        alpha.Opportunities.Add(new CrmOpportunity { Name = tag + "-A2", StageName = "Closed Won", Amount = 5000m, CloseDate = today.AddDays(-40) });
        alpha.Opportunities.Add(new CrmOpportunity { Name = tag + "-A3", StageName = "Qualification", CloseDate = today.AddDays(10) });
        alpha.Cases.Add(new CrmCase { Subject = tag + "-case1", Priority = "High", Status = "New" });
        alpha.Cases.Add(new CrmCase { Subject = tag + "-case2", Priority = "Low", Status = "Closed" });
        alpha.Tasks.Add(new CrmTask { Subject = tag + "-call", Status = "Not Started", Priority = "Normal", ActivityDate = today });
        var beta = new CrmAccount { Name = tag + "-Beta", Industry = "Technology", AnnualRevenue = 1_000_000m };
        beta.Contacts.Add(new CrmContact { FirstName = "Cy", LastName = tag + "-Brown", Email = "cy@example.com" });
        beta.Opportunities.Add(new CrmOpportunity { Name = tag + "-B1", StageName = "Closed Lost", Amount = 200m, CloseDate = today.AddDays(-5) });
        beta.Opportunities.Add(new CrmOpportunity { Name = tag + "-B2", StageName = "Prospecting", Amount = 300m, CloseDate = today.AddDays(3) });
        beta.Cases.Add(new CrmCase { Subject = tag + "-case3", Priority = "Medium", Status = "New" });
        beta.Cases.Add(new CrmCase { Subject = tag + "-case4", Priority = "High", Status = "Working" });
        context.Accounts.AddRange(alpha, beta, new CrmAccount { Name = tag + "-Gamma", Industry = "Energy" });
        context.Leads.AddRange(
            new CrmLead { LastName = tag + "-lead1", Company = tag + "-LeadCo", Status = "Open - Not Contacted" },
            new CrmLead { LastName = tag + "-lead2", Company = tag + "-LeadCo2", Status = "Open - Not Contacted" });
        await context.SaveChangesAsync();

        Assert.All(alpha.Contacts, c => Assert.Equal(alpha.Id, c.AccountId));
        Assert.Equal(alpha.Id, alpha.Tasks.Single().WhatId);
    }

    private async Task CleanUpAsync(string tag)
    {
        await using var context = CreateContext();
        foreach (var delete in new Func<Task<int>>[]
                 {
                     () => context.Tasks.Where(t => t.Subject!.StartsWith(tag)).ExecuteDeleteAsync(),
                     () => context.Cases.Where(c => c.Subject!.StartsWith(tag)).ExecuteDeleteAsync(),
                     () => context.Opportunities.Where(o => o.Name!.StartsWith(tag)).ExecuteDeleteAsync(),
                     () => context.Contacts.Where(c => c.LastName!.StartsWith(tag)).ExecuteDeleteAsync(),
                     () => context.Leads.Where(l => l.LastName!.StartsWith(tag)).ExecuteDeleteAsync(),
                     () => context.Accounts.Where(a => a.Name!.StartsWith(tag)).ExecuteDeleteAsync()
                 })
        {
            try
            {
                await delete();
            }
            catch (Exception e)
            {
                output.WriteLine($"Cleaning up {tag} failed: {e.Message}");
            }
        }
    }

    private static readonly Func<CrmScenarioContext, string, Task<CrmAccount?>> AccountById =
        EF.CompileAsyncQuery((CrmScenarioContext db, string id) => db.Accounts.Include(a => a.Contacts).FirstOrDefault(a => a.Id == id));

    private static readonly Func<CrmScenarioContext, string, int, int, IAsyncEnumerable<string?>> AccountsPage =
        EF.CompileAsyncQuery((CrmScenarioContext db, string prefix, int skip, int take)
            => db.Accounts.Where(a => a.Name!.StartsWith(prefix)).OrderBy(a => a.Name).Skip(skip).Take(take).Select(a => a.Name));

    private static readonly Func<CrmScenarioContext, string, Task<int>> OpenOpportunities =
        EF.CompileAsyncQuery((CrmScenarioContext db, string prefix) => db.Opportunities.Count(o => o.Name!.StartsWith(prefix) && !o.IsClosed));

    /// <summary>Mapped as the scaffolder maps these fields (see docs/scaffolding.md), a subset of each object's.</summary>
    private class CrmScenarioContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<CrmAccount> Accounts => Set<CrmAccount>();
        public DbSet<CrmContact> Contacts => Set<CrmContact>();
        public DbSet<CrmOpportunity> Opportunities => Set<CrmOpportunity>();
        public DbSet<CrmCase> Cases => Set<CrmCase>();
        public DbSet<CrmLead> Leads => Set<CrmLead>();
        public DbSet<CrmTask> Tasks => Set<CrmTask>();
        public DbSet<CrmUser> Users => Set<CrmUser>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<CrmAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(e => e.Industry).IsSalesforcePicklist();
                b.Property(e => e.Rating).IsSalesforcePicklist();
                b.Property(e => e.AnnualRevenue).IsSalesforceGroupable(false);
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(e => e.Owner).WithMany().HasForeignKey(e => e.OwnerId);
                b.HasMany(e => e.Tasks).WithOne().HasForeignKey(e => e.WhatId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<CrmContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(e => e.Account).WithMany(p => p.Contacts).HasForeignKey(e => e.AccountId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<CrmOpportunity>(b =>
            {
                b.ToSalesforceObject("Opportunity");
                b.Property(e => e.StageName).IsSalesforcePicklist();
                b.Property(e => e.Amount).IsSalesforceGroupable(false);
                b.Property(e => e.Description).IsSalesforceGroupable(false).IsSalesforceFilterable(false).IsSalesforceSortable(false);
                b.Property(e => e.IsClosed).ValueGeneratedOnAddOrUpdate();
                b.Property(e => e.IsWon).ValueGeneratedOnAddOrUpdate();
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(e => e.Account).WithMany(p => p.Opportunities).HasForeignKey(e => e.AccountId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<CrmCase>(b =>
            {
                b.ToSalesforceObject("Case");
                b.Property(e => e.Priority).IsSalesforcePicklist();
                b.Property(e => e.Status).IsSalesforcePicklist();
                b.Property(e => e.IsClosed).ValueGeneratedOnAddOrUpdate();
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
                b.HasOne(e => e.Account).WithMany(p => p.Cases).HasForeignKey(e => e.AccountId);
            });
            modelBuilder.Entity<CrmLead>(b =>
            {
                b.ToSalesforceObject("Lead");
                b.Property(e => e.Status).IsSalesforcePicklist();
                b.Property(e => e.IsConverted).ValueGeneratedOnAddOrUpdate();
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
            });
            modelBuilder.Entity<CrmTask>(b =>
            {
                b.ToSalesforceObject("Task");
                b.Property(e => e.Subject).IsSalesforceGroupable(false);
                b.Property(e => e.Status).IsSalesforcePicklist();
                b.Property(e => e.Priority).IsSalesforcePicklist();
                b.Property(e => e.LastModifiedDate).IsConcurrencyToken();
            });
            modelBuilder.Entity<CrmUser>(b =>
            {
                b.ToSalesforceObject("User");
                b.Property(e => e.Name).ValueGeneratedOnAddOrUpdate();
            });
        }
    }

    private class CrmAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
        public decimal? AnnualRevenue { get; set; }
        public int? NumberOfEmployees { get; set; }
        public string? Rating { get; set; }
        public string? Phone { get; set; }
        public string? Website { get; set; }
        public string? Site { get; set; }
        public string? OwnerId { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public CrmUser? Owner { get; set; }
        public List<CrmContact> Contacts { get; set; } = [];
        public List<CrmOpportunity> Opportunities { get; set; } = [];
        public List<CrmCase> Cases { get; set; } = [];
        public List<CrmTask> Tasks { get; set; } = [];
    }

    private class CrmContact
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Email { get; set; }
        public string? Title { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public CrmAccount? Account { get; set; }
    }

    private class CrmOpportunity
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public string? Name { get; set; }
        public string? StageName { get; set; }
        public decimal? Amount { get; set; }
        public DateOnly CloseDate { get; set; }
        public bool IsClosed { get; set; }
        public bool IsWon { get; set; }
        public string? NextStep { get; set; }
        public string? Description { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public CrmAccount? Account { get; set; }
    }

    private class CrmCase
    {
        public string Id { get; set; } = null!;
        public string? AccountId { get; set; }
        public string? Subject { get; set; }
        public string? Priority { get; set; }
        public string? Status { get; set; }
        public bool IsClosed { get; set; }
        public DateTime LastModifiedDate { get; set; }
        public CrmAccount? Account { get; set; }
    }

    private class CrmLead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Company { get; set; }
        public string? Status { get; set; }
        public bool IsConverted { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    private class CrmTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public string? Subject { get; set; }
        public string? Status { get; set; }
        public string? Priority { get; set; }
        public DateOnly? ActivityDate { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    private class CrmUser
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public bool IsActive { get; set; }
    }
}
