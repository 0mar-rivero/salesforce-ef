using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Reads of a child relationship in a projection that compare with (or project) the enclosing row's fields
/// (<c>a.Contacts.Count(c =&gt; c.CreatedDate &gt; a.CreatedDate)</c>): SOQL compares a field only with a value, also in a
/// child subquery (checked in an org, see <c>LiveFieldComparisonTests</c>), so those parts are applied to the children on the
/// client, for the comparisons evaluated there as Salesforce would; the others, and filters of the parents by them, are
/// refused with the reason.
/// </summary>
public class SalesforceChildOuterFieldTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforceChildOuterFieldTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>("""
                {"totalSize":2,"done":true,"records":[
                  {"Id":"001A","Name":"Acme","OwnerId":"005X","CreatedDate":"2024-01-01T00:00:00.000+0000","Revenue":10.5,
                   "Contacts":{"totalSize":3,"done":true,"records":[
                     {"Id":"003A","LastName":"Smith","OwnerId":"005X","AccountId":"001A","CreatedDate":"2023-06-01T00:00:00.000+0000","Birthdate":null,"ReportsTo":null,"Age":30,"Score":1.5},
                     {"Id":"003B","LastName":"Jones","OwnerId":"005Y","AccountId":"001A","CreatedDate":"2024-06-01T00:00:00.000+0000","Birthdate":null,"ReportsTo":null,"Age":40,"Score":2.5},
                     {"Id":"003C","LastName":"Smith","OwnerId":"005Y","AccountId":"001A","CreatedDate":"2025-01-01T00:00:00.000+0000","Birthdate":null,"ReportsTo":null,"Age":null,"Score":null}]}},
                  {"Id":"001B","Name":"Globex","OwnerId":"005Y","CreatedDate":"2024-01-01T00:00:00.000+0000","Revenue":null,"Contacts":null}]}
                """)!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public void Children_counted_by_a_date_comparison_with_the_parent_are_counted_on_the_client()
    {
        using var context = CreateContext();

        var rows = context.Accounts.Select(a => new { a.Name, Later = a.Contacts.Count(c => c.CreatedDate > a.CreatedDate) }).ToList();

        Assert.Equal("SELECT CreatedDate, Name, (SELECT CreatedDate FROM Contacts) FROM Account", _executedSoql.Single());
        Assert.Equal([("Acme", 2), ("Globex", 0)], rows.Select(r => (r.Name, r.Later)));
    }

    [Fact]
    public void Conditions_on_the_childrens_own_fields_stay_in_the_subquery()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => a.Contacts.Where(c => c.LastName == "Smith" && c.OwnerId == a.OwnerId).Select(c => c.Id).ToList())
            .ToList();

        Assert.Equal("SELECT OwnerId, (SELECT Id, OwnerId FROM Contacts WHERE (LastName = 'Smith')) FROM Account", _executedSoql.Single());
        Assert.Equal(["003A"], rows[0]);
        Assert.Empty(rows[1]);
    }

    [Fact]
    public void Any_and_All_compare_Ids_with_the_parents()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new
            {
                Mine = a.Contacts.Any(c => c.OwnerId == a.OwnerId),
                AllMine = a.Contacts.All(c => c.OwnerId == a.OwnerId),
                Others = a.Contacts.Count(c => c.OwnerId != a.OwnerId),
                Aged = a.Contacts.All(c => c.CreatedDate >= a.CreatedDate && c.LastName != null)
            })
            .ToList();

        // One subquery of Contacts: the reads are merged.
        Assert.Equal("SELECT CreatedDate, OwnerId, (SELECT OwnerId, CreatedDate, LastName FROM Contacts) FROM Account", _executedSoql.Single());
        Assert.Equal([(true, false, 2, false), (false, true, 0, true)], rows.Select(r => (r.Mine, r.AllMine, r.Others, r.Aged)));
    }

    [Fact]
    public void Nulls_compare_as_in_LINQ()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new
            {
                Before = a.Contacts.Count(c => c.Birthdate < a.CreatedDate),
                NotBefore = a.Contacts.Count(c => !(c.Birthdate < a.CreatedDate)),
                AllBefore = a.Contacts.All(c => c.Birthdate < a.CreatedDate)
            })
            .ToList();

        // No contact has a birthdate: a comparison with null is false, its negation true.
        Assert.Equal([(0, 3, false), (0, 0, true)], rows.Select(r => (r.Before, r.NotBefore, r.AllBefore)));
    }

    [Fact]
    public void An_aggregate_of_the_children_filtered_by_the_parents_field()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new
            {
                Ages = a.Contacts.Where(c => c.CreatedDate >= a.CreatedDate).Sum(c => c.Age),
                Oldest = a.Contacts.Where(c => c.OwnerId != a.OwnerId).Max(c => c.Age)
            })
            .ToList();

        Assert.Equal("SELECT CreatedDate, OwnerId, (SELECT Age, CreatedDate, OwnerId FROM Contacts) FROM Account", _executedSoql.Single());
        Assert.Equal([(40, (int?)40), (0, null)], rows.Select(r => (r.Ages ?? 0, r.Oldest)));
    }

    [Fact]
    public void The_children_projected_with_the_parents_field()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => a.Contacts.Select(c => new { c.LastName, Account = a.Name }).ToList())
            .ToList();

        Assert.Equal("SELECT Name, (SELECT LastName FROM Contacts) FROM Account", _executedSoql.Single());
        Assert.Equal([("Smith", "Acme"), ("Jones", "Acme"), ("Smith", "Acme")], rows[0].Select(r => (r.LastName, r.Account)));
        Assert.Empty(rows[1]);
    }

    [Fact]
    public void The_children_filtered_by_the_parents_field_as_entities()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new { a.Name, Later = a.Contacts.Where(c => c.CreatedDate > a.CreatedDate).ToList() })
            .ToList();

        Assert.Equal(["003B", "003C"], rows[0].Later.Select(c => c.Id));
        Assert.Empty(rows[1].Later);
    }

    [Fact]
    public async Task A_sequence_member_and_a_nullable_aggregate()
    {
        await using var context = CreateContext();

        var rows = await context.Accounts
            .Select(a => new Summary
            {
                Later = a.Contacts.Where(c => c.CreatedDate > a.CreatedDate),
                Youngest = (int?)a.Contacts.Where(c => c.CreatedDate > a.CreatedDate && c.Age != null).Min(c => c.Age!.Value)
            })
            .ToListAsync();

        Assert.Equal(["003B", "003C"], rows[0].Later.Select(c => c.Id));
        Assert.Equal(40, rows[0].Youngest);
        Assert.Empty(rows[1].Later);
        Assert.Null(rows[1].Youngest);
    }

    private class Summary
    {
        public IEnumerable<Contact> Later { get; set; } = [];
        public int? Youngest { get; set; }
    }

    [Fact]
    public void Orderings_stay_in_the_subquery_and_paging_after_the_filter_is_applied_on_the_client()
    {
        using var context = CreateContext();

        var rows = context.Accounts
            .Select(a => new
            {
                First = a.Contacts.Where(c => c.OwnerId != a.OwnerId).OrderBy(c => c.CreatedDate).Take(1).Select(c => c.Id).ToList(),
                Element = a.Contacts.OrderByDescending(c => c.CreatedDate).FirstOrDefault(c => c.OwnerId != a.OwnerId)
            })
            .ToList();

        // The page is of the children the condition keeps, so the subquery isn't limited.
        Assert.DoesNotContain("LIMIT", _executedSoql.Single());
        Assert.Equal(["003B"], rows[0].First);
        Assert.Equal("003C", rows[0].Element!.Id);
        Assert.Null(rows[1].Element);
    }

    [Fact]
    public void A_comparison_with_a_variable_or_through_the_childs_parent_is_not_rewritten()
    {
        using var context = CreateContext();
        var since = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        _ = context.Accounts.Select(a => a.Contacts.Count(c => c.CreatedDate > since)).ToList();
        Assert.Equal("SELECT (SELECT Id FROM Contacts WHERE (CreatedDate > 2024-01-01T00:00:00Z)) FROM Account", _executedSoql.Single());

        // c.Account.Name is the child's parent's field, read in the subquery: compared with a value, it's in its filter, and
        // compared with a field, it's SOQL's usual refusal.
        _executedSoql.Clear();
        _ = context.Accounts.Select(a => a.Contacts.Count(c => c.Account!.Name == "Acme")).ToList();
        Assert.Equal("SELECT (SELECT Id FROM Contacts WHERE (Account.Name = 'Acme')) FROM Account", _executedSoql.Single());

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Count(c => c.LastName == c.Account!.Name)).ToList());
        Assert.Contains("SOQL compares a field with a value, not with another field (LastName = Account.Name)", error.Message);
    }

    [Fact]
    public void A_condition_of_the_parents_fields_only_reads_the_childrens_Ids()
    {
        using var context = CreateContext();
        var since = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var rows = context.Accounts.Select(a => a.Contacts.Count(c => a.CreatedDate > since)).ToList();

        Assert.Equal("SELECT CreatedDate, (SELECT Id FROM Contacts) FROM Account", _executedSoql.Single());
        Assert.Equal([3, 0], rows);
    }

    [Fact]
    public void A_condition_selected_is_aggregated_not_applied_as_a_filter()
    {
        using var context = CreateContext();

        var rows = context.Accounts.Select(a => a.Contacts.Max(c => (bool?)(c.CreatedDate > a.CreatedDate))).ToList();

        Assert.Equal([true, null], rows);
    }

    [Fact]
    public void A_parents_field_of_the_children_compares_as_null_when_the_parent_is_missing()
    {
        using var context = CreateContext();

        // Read as DateTime, a missing ReportsTo would compare as DateTime.MinValue (and count every contact).
        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => c.ReportsTo!.CreatedDate < a.CreatedDate)).ToList());
        Assert.Contains("which is missing for the children without that parent, and isn't nullable (DateTime): cast it to a nullable type", error.Message);

        var rows = context.Accounts.Select(a => a.Contacts.Count(c => (DateTime?)c.ReportsTo!.CreatedDate < a.CreatedDate)).ToList();
        Assert.Equal([0, 0], rows);
    }

    [Fact]
    public void A_whole_number_converted_to_compare_with_a_fractional_one_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => (decimal?)c.Age > a.Revenue)).ToList());

        Assert.Contains("a fractional number may be a currency field", error.Message);
    }

    [Fact]
    public void A_comparer_of_the_children_filtered_by_the_parents_field_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Where(c => c.CreatedDate > a.CreatedDate).Select(c => c.LastName).Max(StringComparer.Ordinal)).ToList());

        Assert.Contains("Max with these arguments", error.Message);
    }

    [Fact]
    public void Text_compared_with_the_parents_field_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Count(c => c.LastName == a.Name)).ToList());

        Assert.Contains("The children of Contacts are filtered by comparing with the enclosing row's field Account.Name, which SOQL can't do in a child subquery", error.Message);
        Assert.Contains("Salesforce compares text case-insensitively", error.Message);
        Assert.Contains("add a formula field on Contact", error.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Fractional_numbers_compared_with_the_parents_field_are_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => a.Contacts.Any(c => c.Score > a.Revenue)).ToList());

        Assert.Contains("a fractional number may be a currency field", error.Message);
    }

    [Fact]
    public void A_computed_comparison_with_the_parents_field_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.Count(c => c.CreatedDate > a.CreatedDate.AddDays(30))).ToList());

        Assert.Contains("not of the computed value", error.Message);
    }

    [Fact]
    public void Ordering_by_the_parents_field_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts
            .Select(a => a.Contacts.OrderBy(c => c.OwnerId == a.OwnerId).Select(c => c.Id).ToList()).ToList());

        Assert.Contains("The children of Contacts are ordered by a value of the enclosing Account row", error.Message);
    }

    [Fact]
    public void Filtering_the_parents_by_a_comparison_of_their_children_with_their_fields_is_refused()
    {
        using var context = CreateContext();

        var any = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.Any(c => c.OwnerId == a.OwnerId)).ToList());
        var all = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.All(c => c.CreatedDate > a.CreatedDate)).ToList());

        Assert.Contains("The subquery of Contact compares OwnerId with the enclosing Account row's field OwnerId, which SOQL can't do", any.Message);
        Assert.Contains("a checkbox: OwnerId = Account.OwnerId", any.Message);
        Assert.Contains("The subquery of Contact compares CreatedDate with the enclosing Account row's field CreatedDate", all.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Filtering_the_parents_by_another_lookup_of_their_children_is_refused()
    {
        using var context = CreateContext();

        var error = Assert.Throws<InvalidOperationException>(() => context.Accounts.Where(a => a.Contacts.Any(c => c.MasterAccountId == a.Id)).ToList());

        Assert.Contains("The subquery of Contact is Account's children by AccountId (its relationship), and also compares MasterAccountId with the enclosing Account row's Id", error.Message);

        // What the message suggests: the other lookup in a condition of its own, a second semi-join.
        var soql = context.Accounts
            .Where(a => a.Contacts.Any(c => c.LastName == "Smith") && context.Contacts.Any(c => c.MasterAccountId == a.Id))
            .Select(a => a.Id)
            .ToQueryString();
        Assert.Equal(
            "SELECT Id FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Smith')) AND Id IN (SELECT MasterAccountId FROM Contact)",
            soql);
    }

    [Fact]
    public void Filtering_the_parents_by_a_count_of_their_children_compared_with_0_is_a_semi_join()
    {
        using var context = CreateContext();

        Assert.Equal(
            "SELECT Id FROM Account WHERE Id IN (SELECT AccountId FROM Contact WHERE (LastName = 'Smith'))",
            context.Accounts.Where(a => a.Contacts.Count(c => c.LastName == "Smith") > 0).Select(a => a.Id).ToQueryString());

        // Other counts are computed on the client, as in a projection: the children's owners compared with the row's.
        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Contacts.Count(c => c.OwnerId != a.OwnerId) > 1).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, OwnerId, (SELECT OwnerId FROM Contacts) FROM Account", _executedSoql[^1]);

        // Compared with 0, too: a semi-join can't compare with the row's fields.
        Assert.Equal(["Acme"], context.Accounts.Where(a => a.Contacts.Count(c => c.OwnerId != a.OwnerId) > 0).Select(a => a.Name).ToList());
        Assert.Equal("SELECT Name, OwnerId, (SELECT OwnerId FROM Contacts) FROM Account", _executedSoql[^1]);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().HasOne<User>().WithMany().HasForeignKey(a => a.OwnerId);
            modelBuilder.Entity<Account>().HasMany(a => a.Contacts).WithOne(c => c.Account).HasForeignKey(c => c.AccountId);
            modelBuilder.Entity<Contact>().HasOne<User>().WithMany().HasForeignKey(c => c.OwnerId);
            modelBuilder.Entity<Contact>().HasOne(c => c.ReportsTo).WithMany().HasForeignKey(c => c.ReportsToId);

            // A second lookup to Account, declared first: messages name the relationship the query follows.
            modelBuilder.Entity<Contact>().HasOne(c => c.MasterAccount).WithMany().HasForeignKey(c => c.MasterAccountId);
        }
    }

    private class User
    {
        public string Id { get; set; } = null!;
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? OwnerId { get; set; }
        public DateTime CreatedDate { get; set; }
        public decimal? Revenue { get; set; }
        public List<Contact> Contacts { get; set; } = [];
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? OwnerId { get; set; }
        public string? MasterAccountId { get; set; }
        public Account? MasterAccount { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
        public string? ReportsToId { get; set; }
        public Contact? ReportsTo { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateTime? Birthdate { get; set; }
        public int? Age { get; set; }
        public decimal? Score { get; set; }
    }
}
