using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// The saves the save differential tests make: <see cref="Rest"/> through REST requests (composite requests, Composite
/// Graphs, sObject Collections), <see cref="Bulk"/> through Bulk API 2.0 jobs. Each compares the records read back with
/// the state the save intends (see <see cref="SaveCase"/>).
/// </summary>
public static class DifferentialSaveCatalogue
{
    public static IEnumerable<SaveCase> Rest
    {
        get
        {
            yield return new("Insert: one account (composite request)", async s =>
            {
                await using var context = s.Context();
                var account = new SaveAccount
                {
                    Name = s.Name("a1") + "  ", Site = "  padded site\t", Description = "  line 1\r\nline 2\n\tindented\n\n  ", Industry = "Energy",
                    NumberOfEmployees = -5, AnnualRevenue = 1000.505m
                };
                context.Accounts.Add(account);
                await context.SaveChangesAsync();

                s.Check("the new Id's length", 18, account.Id.Length);
                s.Check("sent as one composite request", "composite", s.Calls.FirstOrDefault());
                await s.CheckStateAsync("accounts", [account]);
            });

            yield return new("Insert: contacts with dates, date/times in other time zones and blank text", async s =>
            {
                await using var context = s.Context();
                SaveContact[] contacts =
                [
                    new()
                    {
                        LastName = s.Name("c1"), FirstName = "   ", Title = "", Department = "\tOps\t", Birthdate = new DateOnly(1700, 1, 1),
                        EmailBouncedDate = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 123, TimeSpan.FromHours(5.5))
                    },
                    new()
                    {
                        LastName = s.Name("c2"), FirstName = "Zoë", Title = "o'Brien &\r\n\"co\"\nltd", Birthdate = new DateOnly(4000, 12, 31),
                        EmailBouncedDate = new DateTimeOffset(2029, 12, 31, 23, 59, 59, 999, TimeSpan.FromHours(-8))
                    },
                    new() { LastName = s.Name("c3"), Birthdate = new DateOnly(2000, 2, 29), EmailBouncedDate = new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero) },
                    new() { LastName = s.Name("c4") }
                ];
                context.Contacts.AddRange(contacts);
                await context.SaveChangesAsync();

                await s.CheckStateAsync("contacts", contacts);
            });

            yield return new("Insert: date/times as DateTime of every kind", async s =>
            {
                await using var context = s.Context();
                var instant = new DateTime(2030, 3, 10, 1, 30, 45, 678, DateTimeKind.Utc);
                SaveContactTime[] contacts =
                [
                    new() { LastName = s.Name("utc"), EmailBouncedDate = instant },
                    new() { LastName = s.Name("local"), EmailBouncedDate = instant.ToLocalTime() },
                    new() { LastName = s.Name("unspecified"), EmailBouncedDate = DateTime.SpecifyKind(instant, DateTimeKind.Unspecified) },
                    new() { LastName = s.Name("null") }
                ];
                context.ContactTimes.AddRange(contacts);
                await context.SaveChangesAsync();

                // The provider sends a local time converted to UTC, and an unspecified one as UTC.
                await s.CheckStateAsync("contacts", contacts);
            });

            yield return new("Insert: multi-select picklists", async s =>
            {
                await using var context = s.Context();
                SaveQuickText[] texts =
                [
                    new() { Name = s.Name("q1"), Message = "m", Channel = ["Phone", "Email", "Phone"] },
                    new() { Name = s.Name("q2"), Message = "m", Channel = ["Task", "Email"] },
                    new() { Name = s.Name("q3"), Message = "m", Channel = ["Internal"] }
                ];
                context.QuickTexts.AddRange(texts);
                await context.SaveChangesAsync();

                await s.CheckStateAsync("quick texts", texts);
            });

            yield return new("Insert: an empty multi-select picklist", async s =>
            {
                await using var context = s.Context();
                var text = new SaveQuickText { Name = s.Name("q"), Message = "m", Channel = [] };
                context.QuickTexts.Add(text);
                await context.SaveChangesAsync();

                await s.CheckStateAsync("quick texts", [text]);
            })
            {
                KnownDifference = "An empty multi-select picklist is saved as null, and an insert leaves nulls out, so the field's default applies "
                                  + "(QuickText.Channel's is Email in the test org). To save it blank, update it to empty after the insert.",
                KnownDifferenceChecks = ["quick texts"]
            };

            yield return new("Update: a lookup set to a 15-character Id", async s =>
            {
                var account = await AddAsync(s, new SaveAccount { Name = s.Name("a") });
                var contact = await AddAsync(s, new SaveContact { LastName = s.Name("c") });
                await using var context = s.Context();
                var loaded = await context.Contacts.SingleAsync(c => c.Id == contact.Id);
                loaded.AccountId = account.Id[..15];
                await context.SaveChangesAsync();

                await s.CheckStateAsync("contacts", [loaded]);
            });

            yield return new("Insert: 30 accounts (one Composite Graph)", async s =>
            {
                await using var context = s.Context();
                var accounts = Enumerable.Range(0, 30).Select(i => new SaveAccount
                {
                    Name = s.Name($"a{i:00}"), Site = i % 3 == 0 ? null : $"site {i}", NumberOfEmployees = i % 4 == 0 ? null : i - 10,
                    AnnualRevenue = i % 5 == 0 ? null : i * 1.25m, Industry = i % 2 == 0 ? "Banking" : null
                }).ToList();
                context.Accounts.AddRange(accounts);
                await context.SaveChangesAsync();

                s.Check("sent as a Composite Graph", true, s.Calls.Contains("composite.graph"));
                await s.CheckStateAsync("accounts", accounts);
            });

            yield return new("Insert: 3 accounts with 10 contacts each, graphs off (sObject Collections, parents first)", async s =>
            {
                await using var context = s.Context(o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Never));
                var accounts = Enumerable.Range(0, 3).Select(i => new SaveAccount
                {
                    Name = s.Name($"a{i}"), Industry = "Energy",
                    Contacts = Enumerable.Range(0, 10).Select(j => new SaveContact { LastName = s.Name($"a{i}-c{j}"), Title = j % 2 == 0 ? $"t{j}" : null }).ToList()
                }).ToList();
                context.Accounts.AddRange(accounts);
                await context.SaveChangesAsync();

                s.Check("sent through sObject Collections, without graphs",
                    (true, false), (s.Calls.Contains("composite.sobjects"), s.Calls.Contains("composite.graph")));
                await s.CheckStateAsync("accounts", accounts);
                await s.CheckStateAsync("contacts", accounts.SelectMany(a => a.Contacts));
            });

            yield return new("Insert: a new account with 25 contacts and 2 opportunities (Composite Graph)", async s =>
            {
                await using var context = s.Context();
                var account = new SaveAccount
                {
                    Name = s.Name("parent"), AnnualRevenue = 5m,
                    Contacts = Enumerable.Range(0, 25).Select(j => new SaveContact { LastName = s.Name($"c{j:00}"), Birthdate = new DateOnly(1990, 1, 1).AddDays(j) }).ToList(),
                    Opportunities =
                    [
                        new() { Name = s.Name("o1"), StageName = "Prospecting", CloseDate = new DateOnly(2030, 1, 15), Amount = 1.5m, Quantity = 2.25, IsPrivate = true },
                        new() { Name = s.Name("o2"), StageName = "Closed Won", CloseDate = new DateOnly(2029, 2, 28), NextStep = "  next  " }
                    ]
                };
                context.Accounts.Add(account);
                await context.SaveChangesAsync();

                s.Check("sent as a Composite Graph", true, s.Calls.Contains("composite.graph"));
                await s.CheckStateAsync("accounts", [account]);
                await s.CheckStateAsync("contacts", account.Contacts);
                await s.CheckStateAsync("opportunities", account.Opportunities);
            });

            yield return new("Update: only the changed fields are sent (a competing change to another field stays)", async s =>
            {
                var account = await AddAsync(s, new SaveAccount { Name = s.Name("a"), Site = "s0", Industry = "Energy", NumberOfEmployees = 1 });
                await using var mine = s.Context();
                await using var theirs = s.Context();
                var loaded = await mine.Accounts.SingleAsync(a => a.Id == account.Id);
                var competing = await theirs.Accounts.SingleAsync(a => a.Id == account.Id);
                competing.Site = "competing";
                await theirs.SaveChangesAsync();

                loaded.Industry = "Banking";
                loaded.NumberOfEmployees = 2;
                await mine.SaveChangesAsync();

                var expected = SaveNormalization.Copy(loaded);
                expected.Site = "competing";
                await s.CheckStateAsync("accounts", [expected]);
            });

            yield return new("Update: fields set to null", async s =>
            {
                var account = await AddAsync(s, new SaveAccount
                {
                    Name = s.Name("a"), Site = "site", Description = "description", Industry = "Energy", NumberOfEmployees = 3, AnnualRevenue = 4.5m,
                    Contacts = [new() { LastName = s.Name("c"), FirstName = "Ana", Title = "Mid", Birthdate = new DateOnly(1990, 5, 17), EmailBouncedDate = DateTimeOffset.UtcNow }]
                });
                await using var context = s.Context();
                var loaded = await context.Accounts.Include(a => a.Contacts).SingleAsync(a => a.Id == account.Id);
                (loaded.Site, loaded.Description, loaded.Industry, loaded.NumberOfEmployees, loaded.AnnualRevenue) = (null, null, null, null, null);
                var contact = loaded.Contacts.Single();
                (contact.FirstName, contact.Title, contact.Birthdate, contact.EmailBouncedDate) = (null, null, null, null);
                contact.Account = null;
                await context.SaveChangesAsync();

                s.Check("the contact's lookup is cleared in the context", null, contact.AccountId);
                await s.CheckStateAsync("accounts", [loaded]);
                await s.CheckStateAsync("contacts", [contact]);
            });

            yield return new("Update: dates, date/times, numbers, checkboxes, picklists and text", async s =>
            {
                var opportunity = await AddAsync(s, new SaveOpportunity
                {
                    Name = s.Name("o"), StageName = "Prospecting", CloseDate = new DateOnly(2030, 1, 15), Amount = 12.345m, Quantity = 1.5, IsPrivate = true, NextStep = "x"
                });
                var contact = await AddAsync(s, new SaveContact { LastName = s.Name("c"), EmailBouncedDate = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) });
                await using var context = s.Context();
                var o = await context.Opportunities.SingleAsync(x => x.Id == opportunity.Id);
                (o.StageName, o.CloseDate, o.Amount, o.Quantity, o.IsPrivate, o.NextStep) = ("Needs Analysis", new DateOnly(2031, 12, 31), -0.001m, -2.25, false, "  y  ");
                var c = await context.Contacts.SingleAsync(x => x.Id == contact.Id);
                c.EmailBouncedDate = new DateTimeOffset(2030, 7, 4, 23, 30, 15, 500, TimeSpan.FromHours(-3));
                c.Birthdate = new DateOnly(1999, 12, 31);
                await context.SaveChangesAsync();

                await s.CheckStateAsync("opportunities", [o]);
                await s.CheckStateAsync("contacts", [c]);
            });

            yield return new("Update: multi-select picklists changed in place and cleared", async s =>
            {
                var first = await AddAsync(s, new SaveQuickText { Name = s.Name("q1"), Message = "m", Channel = ["Phone", "Email"] });
                var second = await AddAsync(s, new SaveQuickText { Name = s.Name("q2"), Message = "m", Channel = ["Task"] });
                await using var context = s.Context();
                var texts = await context.QuickTexts.Where(q => q.Name.StartsWith(s.Marker)).ToListAsync();
                var q1 = texts.Single(q => q.Id == first.Id);
                q1.Channel.Remove("Phone");
                q1.Channel.Add("Internal");
                q1.Channel.Add("Event");
                texts.Single(q => q.Id == second.Id).Channel.Clear();
                await context.SaveChangesAsync();

                await s.CheckStateAsync("quick texts", texts);
            });

            yield return new("Update: 30 contacts (one Composite Graph)", async s =>
            {
                await AddRangeAsync(s, Enumerable.Range(0, 30).Select(i => new SaveContact { LastName = s.Name($"c{i:00}"), Title = "before" }));
                await using var context = s.Context();
                var contacts = await context.Contacts.Where(c => c.LastName.StartsWith(s.Marker)).ToListAsync();
                s.Calls.Clear();
                foreach (var (contact, i) in contacts.Select((c, i) => (c, i)))
                {
                    contact.Title = i % 3 == 0 ? null : $"after {i}";
                    contact.Birthdate = new DateOnly(2000, 1, 1).AddDays(i);
                }

                await context.SaveChangesAsync();

                s.Check("sent as a Composite Graph", true, s.Calls.Contains("composite.graph"));
                await s.CheckStateAsync("contacts", contacts);
            });

            yield return new("Update and delete 30 contacts, graphs off (sObject Collections)", async s =>
            {
                await AddRangeAsync(s, Enumerable.Range(0, 30).Select(i => new SaveContact { LastName = s.Name($"c{i:00}"), Department = "before" }));
                await using var context = s.Context(o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Never));
                var contacts = await context.Contacts.Where(c => c.LastName.StartsWith(s.Marker)).OrderBy(c => c.LastName).ToListAsync();
                s.Calls.Clear();
                foreach (var contact in contacts.Take(15))
                {
                    contact.Department = null;
                    contact.FirstName = "updated";
                }

                context.Contacts.RemoveRange(contacts.Skip(15));
                await context.SaveChangesAsync();

                s.Check("sent through sObject Collections, without graphs",
                    (true, false), (s.Calls.Contains("composite.sobjects"), s.Calls.Contains("composite.graph")));
                await s.CheckStateAsync("contacts", contacts.Take(15));
            });

            yield return new("Delete: an account, whose children Salesforce deletes with it", async s =>
            {
                var doomed = await AddAsync(s, new SaveAccount
                {
                    Name = s.Name("doomed"),
                    Contacts = [new() { LastName = s.Name("doomed-c1") }, new() { LastName = s.Name("doomed-c2") }],
                    Opportunities = [new() { Name = s.Name("doomed-o"), StageName = "Prospecting", CloseDate = new DateOnly(2030, 1, 1) }]
                });
                var kept = await AddAsync(s, new SaveAccount { Name = s.Name("kept"), Contacts = [new() { LastName = s.Name("kept-c") }] });
                await using var context = s.Context();
                context.Accounts.Remove(await context.Accounts.SingleAsync(a => a.Id == doomed.Id));
                await context.SaveChangesAsync();

                await s.CheckStateAsync("accounts", [kept]);
                await s.CheckStateAsync("contacts", kept.Contacts);
                await s.CheckStateAsync("opportunities", Array.Empty<SaveOpportunity>());
            });

            yield return new("Delete: an account with its contacts loaded (OnDelete(Cascade): deleted with it)", async s =>
            {
                var account = await AddAsync(s, new SaveAccount { Name = s.Name("a"), Contacts = [new() { LastName = s.Name("c1") }, new() { LastName = s.Name("c2") }] });
                await using var context = s.Context();
                var loaded = await context.Accounts.Include(a => a.Contacts).SingleAsync(a => a.Id == account.Id);
                var contacts = loaded.Contacts.ToList();
                context.Accounts.Remove(loaded);
                await context.SaveChangesAsync();

                s.Check("the contacts' states in the context", "Detached, Detached", string.Join(", ", contacts.Select(c => context.Entry(c).State)));
                await s.CheckStateAsync("accounts", Array.Empty<SaveAccount>());
                await s.CheckStateAsync("contacts", Array.Empty<SaveContact>());
            });

            yield return new("Replace: removing an entity and adding one with the same Id replaces every writable field", async s =>
            {
                var account = await AddAsync(s, new SaveAccount { Name = s.Name("a"), Site = "old site", Industry = "Energy", NumberOfEmployees = 9, AnnualRevenue = 1m });
                await using var context = s.Context();
                context.Accounts.Remove(await context.Accounts.SingleAsync(a => a.Id == account.Id));
                var replacement = new SaveAccount { Id = account.Id, Name = s.Name("a-replaced"), Description = "new" };
                context.Accounts.Add(replacement);
                await context.SaveChangesAsync();

                await s.CheckStateAsync("accounts", [replacement]);
            });

            yield return new("Concurrency: a change after a competing one throws DbUpdateConcurrencyException, after a reload it saves", async s =>
            {
                var account = await AddAsync(s, new SaveVersionedAccount { Name = s.Name("v"), Site = "original" });
                await using var mine = s.Context();
                await using var theirs = s.Context();
                var loaded = await mine.VersionedAccounts.SingleAsync(a => a.Id == account.Id);
                var competing = await theirs.VersionedAccounts.SingleAsync(a => a.Id == account.Id);

                // The competing change in a later second than the version loaded (If-Unmodified-Since has one-second
                // precision), so the conflict is always detected.
                await SaveInLaterSecondAsync(theirs, competing, n => competing.Site = $"competing {n}", loaded.LastModifiedDate);

                loaded.Site = "mine";
                s.Check("update after a competing change", typeof(DbUpdateConcurrencyException), await ThrowsAsync(() => mine.SaveChangesAsync()));
                await s.CheckStateAsync("accounts after the conflict", [competing]);

                await mine.Entry(loaded).ReloadAsync();
                await SaveInLaterSecondAsync(mine, loaded, n => loaded.Site = $"mine {n}", competing.LastModifiedDate);
                await s.CheckStateAsync("accounts after the reload and update", [loaded]);

                theirs.VersionedAccounts.Remove(competing);
                s.Check("delete after a competing change", typeof(DbUpdateConcurrencyException), await ThrowsAsync(() => theirs.SaveChangesAsync()));
                await s.CheckStateAsync("accounts after the refused delete", [loaded]);

                mine.VersionedAccounts.Remove(loaded);
                await mine.SaveChangesAsync();
                await s.CheckStateAsync("accounts after the delete", Array.Empty<SaveVersionedAccount>());
            });

            yield return new("Partial save: one composite request with refused records and a dependent", async s =>
            {
                var updated = await AddAsync(s, new SaveAccount { Name = s.Name("p-updated"), Site = "before" });
                var deleted = await AddAsync(s, new SaveAccount { Name = s.Name("p-deleted") });
                await using var context = s.Context();
                var accepted = new SaveAccount { Name = s.Name("p-accepted"), Contacts = [new() { LastName = s.Name("p-accepted-c") }] };
                var missingName = new SaveAccount { Name = null!, Site = s.Name("missing-name"), Contacts = [new() { LastName = s.Name("p-orphan") }] };
                var tooLong = new SaveAccount { Name = s.Name("p-too-long"), Site = new string('x', 81) };
                context.Accounts.AddRange(accepted, missingName, tooLong);
                var toUpdate = await context.Accounts.SingleAsync(a => a.Id == updated.Id);
                toUpdate.Site = "after";
                var toDelete = await context.Accounts.SingleAsync(a => a.Id == deleted.Id);
                context.Accounts.Remove(toDelete);

                var result = await context.SaveChangesPartialAsync();

                s.Check("saved", 4, result.Saved);
                s.Check("failures", new[] { "Account (Added): REQUIRED_FIELD_MISSING", "Account (Added): STRING_TOO_LONG", "Contact (Added): PARENT_NOT_SAVED" },
                    Failures(result));
                s.Check("states", "Unchanged, Added, Added, Unchanged, Detached",
                    string.Join(", ", new object[] { accepted, missingName, tooLong, toUpdate, toDelete }.Select(e => context.Entry(e).State)));
                await s.CheckStateAsync("accounts", [accepted, toUpdate]);
                await s.CheckStateAsync("contacts", accepted.Contacts);
            });

            yield return new("Partial save: 30 accounts, 3 refused (sObject Collections)", async s =>
            {
                await using var context = s.Context();
                var accounts = Enumerable.Range(0, 30).Select(i => new SaveAccount { Name = s.Name($"a{i:00}"), Site = i % 10 == 0 ? new string('x', 81) : $"site {i}" }).ToList();
                context.Accounts.AddRange(accounts);

                var result = await context.SaveChangesPartialAsync();

                s.Check("saved", 27, result.Saved);
                s.Check("failures", Enumerable.Repeat("Account (Added): STRING_TOO_LONG", 3), Failures(result));
                s.Check("sent through sObject Collections", true, s.Calls.Contains("composite.sobjects"));
                await s.CheckStateAsync("accounts", accounts.Where(a => context.Entry(a).State == EntityState.Unchanged));
            });

            yield return new("Partial save: a stale concurrency-checked update is reported as a conflict, the rest saved", async s =>
            {
                var account = await AddAsync(s, new SaveVersionedAccount { Name = s.Name("v"), Site = "original" });
                await using var mine = s.Context();
                await using var theirs = s.Context();
                var loaded = await mine.VersionedAccounts.SingleAsync(a => a.Id == account.Id);
                var competing = await theirs.VersionedAccounts.SingleAsync(a => a.Id == account.Id);
                await SaveInLaterSecondAsync(theirs, competing, n => competing.Site = $"competing {n}", loaded.LastModifiedDate);

                loaded.Site = "mine";
                var added = new SaveVersionedAccount { Name = s.Name("added") };
                mine.VersionedAccounts.Add(added);
                var result = await mine.SaveChangesPartialAsync();

                s.Check("saved", 1, result.Saved);
                s.Check("conflicts", new[] { true }, result.Failures.Select(f => f.IsConcurrencyConflict));
                s.Check("state of the stale entity", EntityState.Modified, mine.Entry(loaded).State);
                await s.CheckStateAsync("accounts", [competing, added]);
            });

            foreach (var update in Updates(bulk: false))
            {
                yield return update;
            }

            yield return new("Upsert in SaveChanges: the matching record updated (nulls not sent), a new one created with a child", async s =>
            {
                var key = Guid.NewGuid().ToString("N")[..12];
                await using (var setup = s.UpsertContext())
                {
                    setup.Accounts.Add(new SaveUpsertAccount { Code = key + "-0", Name = s.Name("u0"), Site = "old", NumberOfEmployees = 1 });
                    await setup.SaveChangesAsync();
                }

                var existing = (await s.ReadAsync<SaveUpsertAccount>()).Single();
                await using var context = s.UpsertContext();
                var matching = new SaveUpsertAccount { Code = key + "-0", Name = s.Name("u0-upserted"), NumberOfEmployees = 2 };
                var created = new SaveUpsertAccount { Code = key + "-1", Name = s.Name("u1"), Site = "new", Contacts = [new() { LastName = s.Name("u1-c") }] };
                context.Accounts.UpsertRange([matching, created]);
                await context.SaveChangesAsync();

                s.Check("the matching record's Id", existing.Id, matching.Id);
                var expected = SaveNormalization.Copy(matching);
                expected.Site = "old";
                await s.CheckStateAsync("accounts", [expected, created]);
                await s.CheckStateAsync("contacts", created.Contacts);
            })
            {
                NeedsExternalId = true
            };
        }
    }

    public static IEnumerable<SaveCase> Bulk
    {
        get
        {
            yield return new("Bulk read: WithBulkApi() returns what the REST query returns", async s =>
            {
                await SeedAsync(s);
                await AddRangeAsync(s, new SaveQuickText[]
                {
                    new() { Name = s.Name("q1"), Message = "line 1\nline 2, \"quoted\"", Channel = ["Phone", "Email"] },
                    new() { Name = s.Name("q2"), Message = "m", Channel = [] }
                });
                await AddRangeAsync(s, new SaveContactTime[] { new() { LastName = s.Name("t1"), EmailBouncedDate = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc) } });
                await using var context = s.Context();

                async Task Compare<T>(string what, Func<IQueryable<T>> query)
                {
                    var rest = await query().ToListAsync();
                    var bulk = await query().WithBulkApi().ToListAsync();
                    s.Check(what, rest, bulk);
                }

                await Compare("accounts", () => context.Accounts.AsNoTracking().Where(a => a.Name.StartsWith(s.Marker)).OrderBy(a => a.Name));
                await Compare("contacts with their account's fields", () => context.Contacts.Where(c => c.LastName.StartsWith(s.Marker)).OrderBy(c => c.LastName)
                    .Select(c => new
                    {
                        c.Id, c.LastName, c.FirstName, c.Title, c.Birthdate, c.EmailBouncedDate, c.AccountId, AccountName = c.Account!.Name, c.Account.Industry,
                        c.Account.AnnualRevenue, c.Account.NumberOfEmployees
                    }));
                await Compare("opportunities", () => context.Opportunities.AsNoTracking().Where(o => o.Name.StartsWith(s.Marker)).OrderBy(o => o.Name));
                await Compare("quick texts", () => context.QuickTexts.AsNoTracking().Where(q => q.Name.StartsWith(s.Marker)).OrderBy(q => q.Name));
                await Compare("contacts' date/times as DateTime", () => context.ContactTimes.AsNoTracking().Where(c => c.LastName.StartsWith(s.Marker)).OrderBy(c => c.LastName));
            });

            yield return new("Bulk SaveChanges: UseBulkApi(5) inserts, updates and deletes through jobs", async s =>
            {
                await using var context = s.Context(o => o.UseBulkApi(minimumRecords: 5));
                var accounts = Enumerable.Range(0, 6).Select(i => new SaveAccount
                {
                    Name = s.Name($"a{i}"), Site = i % 2 == 0 ? "  site, \"quoted\"  " : null, AnnualRevenue = i * 0.5m, NumberOfEmployees = i == 0 ? null : -i,
                    Contacts = [new() { LastName = s.Name($"a{i}-c"), Birthdate = new DateOnly(1990, 1, 1).AddDays(i), EmailBouncedDate = new DateTimeOffset(2030, 1, 1, 12, 0, i, TimeSpan.FromHours(2)) }]
                }).ToList();
                context.Accounts.AddRange(accounts);
                await context.SaveChangesAsync();

                s.Check("inserted through jobs", true, s.Calls.Any(c => c.StartsWith("jobs", StringComparison.Ordinal)));
                await s.CheckStateAsync("accounts after the insert", accounts);
                var contacts = accounts.Select(a => a.Contacts.Single()).ToList();
                await s.CheckStateAsync("contacts after the insert", contacts);

                foreach (var (contact, i) in contacts.Select((c, i) => (c, i)))
                {
                    contact.Title = $"title {i}";
                    contact.Birthdate = null;
                    contact.EmailBouncedDate = i % 2 == 0 ? null : contact.EmailBouncedDate!.Value.AddDays(1);
                }

                await context.SaveChangesAsync();
                await s.CheckStateAsync("contacts after the update", contacts);

                context.Contacts.RemoveRange(contacts);
                await context.SaveChangesAsync();
                await s.CheckStateAsync("contacts after the delete", Array.Empty<SaveContact>());
            });

            yield return new("Bulk insert: BulkInsertAsync of opportunities and multi-select picklists", async s =>
            {
                await using var context = s.Context();
                var opportunities = Enumerable.Range(0, 5).Select(i => new SaveOpportunity
                {
                    Name = s.Name($"o{i}"), StageName = i % 2 == 0 ? "Prospecting" : "Closed Won", CloseDate = new DateOnly(2030, 1, 1).AddMonths(i),
                    Amount = i == 0 ? null : i * -1.005m, Quantity = i == 1 ? null : i / 4.0, IsPrivate = i % 2 == 1, NextStep = i == 2 ? "  a, \"b\"\nc  " : null
                }).ToList();
                s.Check("inserted", 5, await context.Opportunities.BulkInsertAsync(opportunities));
                await s.CheckStateAsync("opportunities", opportunities);

                var texts = new SaveQuickText[]
                {
                    new() { Name = s.Name("q1"), Message = "  line 1\r\nline 2, \"quoted\"  ", Channel = ["Task", "Phone", "Email"] },
                    new() { Name = s.Name("q2"), Message = "m", Channel = ["Phone", "Phone"] }
                };
                s.Check("inserted", 2, await context.QuickTexts.BulkInsertAsync(texts));
                await s.CheckStateAsync("quick texts", texts);

                // Values Salesforce echoes in another form (date/times in UTC with milliseconds, numbers) or saves changed
                // (trimmed text, line breaks as spaces, 15-character Ids): each entity must still get its Id.
                var account = await AddAsync(s, new SaveAccount { Name = s.Name("parent") });
                var contacts = new SaveContact[]
                {
                    new()
                    {
                        LastName = s.Name("c1") + "  ", FirstName = "  Ana  ", Title = "a\r\nb", AccountId = account.Id[..15], Birthdate = new DateOnly(1990, 5, 17),
                        EmailBouncedDate = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 999, TimeSpan.FromHours(5.5))
                    },
                    new() { LastName = s.Name("c2"), FirstName = "  Ana  ", EmailBouncedDate = new DateTimeOffset(2030, 1, 15, 10, 20, 30, 123, TimeSpan.Zero), AccountId = account.Id },
                    new() { LastName = s.Name("c3"), EmailBouncedDate = new DateTimeOffset(2030, 1, 15, 10, 20, 30, TimeSpan.Zero) }
                };
                s.Check("inserted", 3, await context.Contacts.BulkInsertAsync(contacts));
                s.Check("each contact's Id", "18, 18, 18", string.Join(", ", contacts.Select(c => c.Id?.Length)));
                await s.CheckStateAsync("contacts", contacts);

                var times = new SaveContactTime[]
                {
                    new() { LastName = s.Name("t1"), EmailBouncedDate = new DateTime(2030, 3, 10, 1, 30, 45, 678, DateTimeKind.Local) },
                    new() { LastName = s.Name("t2"), EmailBouncedDate = new DateTime(2030, 3, 10, 1, 30, 45, 678, DateTimeKind.Unspecified) }
                };
                s.Check("inserted", 2, await context.ContactTimes.BulkInsertAsync(times));
                s.Check("each contact's Id", "18, 18", string.Join(", ", times.Select(c => c.Id?.Length)));
                await s.CheckStateAsync("contacts as DateTime", times.Concat(contacts.Select(c => new SaveContactTime
                {
                    Id = c.Id, LastName = c.LastName, EmailBouncedDate = c.EmailBouncedDate?.UtcDateTime
                })));
            })
            {
                BulkWrites = true
            };

            yield return new("Bulk upsert: BulkUpsertAsync updates the matching records (nulls not sent) and creates the others", async s =>
            {
                var key = Guid.NewGuid().ToString("N")[..12];
                await using var context = s.UpsertContext();
                var first = new[]
                {
                    new SaveUpsertAccount { Code = key + "-0", Name = s.Name("u0"), Site = "old 0", NumberOfEmployees = 1 },
                    new SaveUpsertAccount { Code = key + "-1", Name = s.Name("u1"), Site = "old 1" }
                };
                s.Check("upserted", 2, await context.Accounts.BulkUpsertAsync(first));
                var second = new[]
                {
                    new SaveUpsertAccount { Code = key + "-0", Name = s.Name("u0-again"), NumberOfEmployees = 2 },
                    new SaveUpsertAccount { Code = key + "-2", Name = s.Name("u2"), Site = "new" }
                };
                s.Check("upserted", 2, await context.Accounts.BulkUpsertAsync(second));

                s.Check("the matching record's Id", first[0].Id, second[0].Id);
                var expected = SaveNormalization.Copy(second[0]);
                expected.Site = "old 0";
                await s.CheckStateAsync("accounts", [expected, first[1], second[1]]);
            })
            {
                NeedsExternalId = true
            };

            foreach (var update in Updates(bulk: true))
            {
                yield return update;
            }
        }
    }

    /// <summary>
    /// <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> over <see cref="SeedAsync"/>'s records, compared with LINQ over the
    /// records read before: constants, nulls, values computed from the record's fields and its parent's.
    /// </summary>
    private static IEnumerable<SaveCase> Updates(bool bulk)
    {
        var prefix = bulk ? "Bulk ExecuteUpdate" : "ExecuteUpdate";
        yield return Update<SaveContact>($"{prefix}: contacts of Energy accounts: a constant and null", bulk,
            q => q.Where(c => c.Account!.Industry == "Energy"),
            DiffSetter<SaveContact>.Of(c => c.Title, c => "Updated"),
            DiffSetter<SaveContact>.Of(c => c.Department, c => null));

        yield return Update<SaveContact>($"{prefix}: contacts: text computed from their fields and their account's", bulk,
            q => q,
            DiffSetter<SaveContact>.Of(c => c.Title, c => c.FirstName + " x"),
            DiffSetter<SaveContact>.Of(c => c.Department, c => c.Account!.Industry),
            DiffSetter<SaveContact>.Of(c => c.FirstName, c => c.Account!.Name));

        yield return Update<SaveOpportunity>($"{prefix}: opportunities: numbers, dates, checkboxes and formatting computed", bulk,
            q => q.Where(o => o.Amount != null || o.Quantity != null),
            DiffSetter<SaveOpportunity>.Of(o => o.Amount, o => o.Amount * 1.1m),
            DiffSetter<SaveOpportunity>.Of(o => o.Quantity, o => o.Quantity + 1),
            DiffSetter<SaveOpportunity>.Of(o => o.CloseDate, o => o.CloseDate.AddDays(7)),
            DiffSetter<SaveOpportunity>.Of(o => o.IsPrivate, o => !o.IsPrivate),
            DiffSetter<SaveOpportunity>.Of(o => o.NextStep, o => o.Amount > 50 ? "big " + o.Quantity : $"small {o.Amount}"));

        yield return Update<SaveAccount>($"{prefix}: the first account by name with employees: its own fields", bulk,
            q => q.Where(a => a.NumberOfEmployees > 0).OrderBy(a => a.Name).Take(1),
            DiffSetter<SaveAccount>.Of(a => a.Site, a => a.Name + "!"),
            DiffSetter<SaveAccount>.Of(a => a.NumberOfEmployees, a => a.NumberOfEmployees * 2),
            DiffSetter<SaveAccount>.Of(a => a.AnnualRevenue, a => null));

        yield return Delete<SaveContact>($"{(bulk ? "Bulk ExecuteDelete" : "ExecuteDelete")}: contacts of Banking accounts or without one", bulk,
            q => q.Where(c => c.Account!.Industry == "Banking" || c.AccountId == null));

        yield return Delete<SaveOpportunity>($"{(bulk ? "Bulk ExecuteDelete" : "ExecuteDelete")}: the two largest opportunities", bulk,
            q => q.OrderByDescending(o => o.Amount).ThenBy(o => o.Name).Take(2));
    }

    private static SaveCase Update<T>(string name, bool bulk, Func<IQueryable<T>, IQueryable<T>> filter, params DiffSetter<T>[] setters) where T : class
        => new(name, async s =>
        {
            var (rows, matched) = await SeedAndMatchAsync(s, filter);
            await using var context = s.Context();
            var query = filter(Set<T>(context, s));
            s.Calls.Clear();
            var count = await (bulk ? query.WithBulkApi() : query).ExecuteUpdateAsync(b =>
            {
                foreach (var setter in setters)
                {
                    setter.Apply(b);
                }
            });

            s.Check("updated", matched.Count, count);
            if (bulk)
            {
                s.Check("through a job", true, s.Calls.Any(c => c.StartsWith("jobs", StringComparison.Ordinal)));
            }

            var expected = rows.Select(row =>
            {
                var copy = SaveNormalization.Copy(row);
                if (matched.Contains(row))
                {
                    foreach (var setter in setters)
                    {
                        setter.ApplyInMemory(copy, row);
                    }
                }

                return copy;
            });

            // An account's LastModifiedDate changes with it, as for any update.
            await s.CheckStateAsync(typeof(T).Name, expected, "LastModifiedDate");
        });

    private static SaveCase Delete<T>(string name, bool bulk, Func<IQueryable<T>, IQueryable<T>> filter) where T : class
        => new(name, async s =>
        {
            var (rows, matched) = await SeedAndMatchAsync(s, filter);
            await using var context = s.Context();
            var query = filter(Set<T>(context, s));
            s.Calls.Clear();
            var count = await (bulk ? query.WithBulkApi() : query).ExecuteDeleteAsync();

            s.Check("deleted", matched.Count, count);
            if (bulk)
            {
                s.Check("through a job", true, s.Calls.Any(c => c.StartsWith("jobs", StringComparison.Ordinal)));
            }

            await s.CheckStateAsync(typeof(T).Name, rows.Where(r => !matched.Contains(r)), "LastModifiedDate");
        });

    /// <summary>Seeds the records, reads them back linked, and the rows the filter matches in LINQ to objects.</summary>
    private static async Task<(List<T> Rows, HashSet<T> Matched)> SeedAndMatchAsync<T>(SaveScope s, Func<IQueryable<T>, IQueryable<T>> filter) where T : class
    {
        await SeedAsync(s);
        var accounts = await s.ReadAsync<SaveAccount>();
        var contacts = await s.ReadAsync<SaveContact>();
        var opportunities = await s.ReadAsync<SaveOpportunity>();
        var byId = accounts.ToDictionary(a => a.Id);
        foreach (var contact in contacts)
        {
            contact.Account = contact.AccountId == null ? null : byId[contact.AccountId];
        }

        foreach (var opportunity in opportunities)
        {
            opportunity.Account = opportunity.AccountId == null ? null : byId[opportunity.AccountId];
        }

        var rows = (List<T>)(object)(typeof(T).Name switch
        {
            nameof(SaveAccount) => accounts,
            nameof(SaveContact) => contacts,
            nameof(SaveOpportunity) => opportunities,
            _ => throw new NotSupportedException(typeof(T).Name)
        });
        return (rows, filter(new SalesforceSemanticsQueryable<T>(rows)).ToHashSet(ReferenceEqualityComparer.Instance as IEqualityComparer<T>));
    }

    private static IQueryable<T> Set<T>(SaveContext context, SaveScope s) where T : class
        => (IQueryable<T>)(typeof(T).Name switch
        {
            nameof(SaveAccount) => context.Accounts.Where(a => a.Name.StartsWith(s.Marker)),
            nameof(SaveContact) => context.Contacts.Where(c => c.LastName.StartsWith(s.Marker)),
            nameof(SaveOpportunity) => (object)context.Opportunities.Where(o => o.Name.StartsWith(s.Marker)),
            _ => throw new NotSupportedException(typeof(T).Name)
        });

    /// <summary>
    /// Accounts, contacts and opportunities for the updates: nulls, negative and fractional numbers, missing parents,
    /// accounts of different industries.
    /// </summary>
    private static async Task SeedAsync(SaveScope s)
    {
        await AddRangeAsync(s, new SaveAccount[]
        {
            new()
            {
                Name = s.Name("a1"), Industry = "Energy", NumberOfEmployees = 10, AnnualRevenue = 100.5m, Site = "Main",
                Contacts =
                [
                    new() { LastName = s.Name("c1"), FirstName = "Ana", Title = "Mid", Department = "Sales", Birthdate = new DateOnly(1990, 5, 17) },
                    new() { LastName = s.Name("c2") }
                ],
                Opportunities = [new() { Name = s.Name("o1"), StageName = "Prospecting", CloseDate = new DateOnly(2030, 1, 15), Amount = 100m, Quantity = 2, NextStep = "Call" }]
            },
            new()
            {
                Name = s.Name("a2"), Industry = "Banking",
                Contacts = [new() { LastName = s.Name("c3"), FirstName = "Bob" }],
                Opportunities = [new() { Name = s.Name("o2"), StageName = "Prospecting", CloseDate = new DateOnly(2030, 2, 1) }]
            },
            new()
            {
                Name = s.Name("a3"), NumberOfEmployees = -3, AnnualRevenue = 0m,
                Contacts = [new() { LastName = s.Name("c5"), FirstName = "Ed", Title = "Lead" }],
                Opportunities = [new() { Name = s.Name("o4"), StageName = "Closed Won", CloseDate = new DateOnly(2029, 12, 31), Amount = 99.99m, Quantity = 0.5 }]
            }
        });
        await AddRangeAsync(s, new SaveContact[] { new() { LastName = s.Name("c4"), FirstName = "Zoë", Department = "Ops" } });
        await AddRangeAsync(s, new SaveOpportunity[]
        {
            new() { Name = s.Name("o3"), StageName = "Qualification", CloseDate = new DateOnly(2031, 6, 30), Amount = -10.25m, Quantity = 1.5, IsPrivate = true }
        });
    }

    private static async Task<T> AddAsync<T>(SaveScope s, T entity) where T : class
    {
        await AddRangeAsync(s, [entity]);
        return entity;
    }

    /// <summary>Saves new records through their own context, without recording the calls (the case's setup).</summary>
    private static async Task AddRangeAsync<T>(SaveScope s, IEnumerable<T> entities) where T : class
    {
        var recording = s.Recording;
        s.Recording = false;
        try
        {
            await using var context = s.Context();
            context.AddRange(entities);
            await context.SaveChangesAsync();
        }
        finally
        {
            s.Recording = recording;
        }
    }

    /// <summary>
    /// Changes and saves the entity until its <c>LastModifiedDate</c> is in a later second than <paramref name="than"/>
    /// (a change in the same second is saved again a second later), so a concurrency check against that version fails.
    /// </summary>
    private static async Task SaveInLaterSecondAsync(DbContext context, object entity, Action<int> change, DateTime than)
    {
        var entry = context.Entry(entity);
        for (var attempt = 1; ; attempt++)
        {
            change(attempt);
            await context.SaveChangesAsync();
            if (SaveNormalization.Truncate((DateTime)entry.Property("LastModifiedDate").CurrentValue!) > SaveNormalization.Truncate(than))
            {
                return;
            }

            await Task.Delay(1000);
        }
    }

    private static async Task<object> ThrowsAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "doesn't throw";
        }
        catch (Exception e)
        {
            return e.GetType();
        }
    }

    private static IEnumerable<string> Failures(SalesforceSaveResult result)
        => result.Failures.Select(f => $"{f.Entry.Metadata.ClrType.Name.Replace("Save", "")} ({f.Entry.State}): {string.Join(", ", f.Errors.Select(e => e.ErrorCode))}").Order();
}
