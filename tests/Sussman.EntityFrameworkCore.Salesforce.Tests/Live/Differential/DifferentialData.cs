using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// The records the differential tests seed: accounts, contacts and opportunities whose name (an Account's and an
/// Opportunity's <c>Name</c>, a Contact's <c>LastName</c>) starts with the run's marker, so queries filter to them and
/// parallel runs or leftovers don't interfere. The other fields cover nulls of every type used, mixed case, accents and
/// punctuation in text, negative, zero and fractional numbers, dates, checkboxes (the opportunities': the test org's API user can't see Contact's), missing parents, accounts without
/// children and repeated values to group by.
/// </summary>
public static class DifferentialData
{
    /// <summary>The start of every marker, which finds leftovers of crashed runs.</summary>
    public const string MarkerPrefix = LiveSettings.RecordPrefix + "diff-";

    public static string NewMarker() => MarkerPrefix + Guid.NewGuid().ToString("N")[..10] + "-";

    private static readonly (string Key, string? Site, string? Industry, int? Employees, decimal? Revenue)[] AccountRows =
    [
        ("a01", "Acme", "Technology", 100, 1000.50m),
        ("a02", "ACME", "Technology", 0, 0m),
        ("a03", "Ábaco", "Energy", -5, -250.75m),
        ("a04", "zeta", null, null, null),
        ("a05", null, "Energy", 100, 99.99m),
        ("a06", "o'brien & co.", "Banking", 7, 1000000m),
        ("a07", "Éclair", null, 3, null), // no children
        ("a08", "_under%score", "Technology", null, 5m), // no children
        ("a09", "acme-2", "Other", 12, 12.5m) // opportunities only; Other is the last Industry value, not alphabetical
    ];

    private static readonly (string Key, string? First, string? Title, string? Department, string? Birthdate, string? Account, string? ReportsTo)[] ContactRows =
    [
        ("c01", "Ana", "Mid", "Sales", "1990-05-17", "a01", null),
        ("c04", "Zoë", "Abe", null, "1975-12-31", "a02", null),
        ("c02", "ana", null, "sales", null, "a01", "c01"),
        ("c03", "Álvaro", "Zed", "Ops", "2000-02-29", "a01", "c01"),
        ("c05", null, "abe", "Sales", "1990-05-17", "a02", "c04"),
        ("c06", "Émile", "ZED", "Ops", null, "a03", null),
        ("c07", "o'Neil", "Mid", null, "2010-01-01", "a05", "c04"),
        ("c08", "Bob-Smith", null, "Ops", "1985-07-04", "a05", null),
        ("c09", "bob smith", "Zed", "Sales", "1999-12-31", "a06", "c01"),
        ("c10", "zed", null, null, null, null, null),
        ("c11", "123", "Abe", "ops", "2001-01-01", null, "c04"),
        ("c12", "Ñandú", "Mid", "Sales", "1960-01-01", null, "c04"),
        // Text ordered by code point after ASCII (µ U+00B5, ÿ U+00FF, Ā U+0100), punctuation before digits before letters.
        ("c13", "µ-ray", "[Lead]", null, null, null, null),
        ("c14", "ÿves", "9th", null, null, null, null),
        ("c15", "Āna", "^up", null, null, null, null)
    ];

    private static readonly (string Key, string Stage, string Close, decimal? Amount, double? Quantity, string? NextStep, bool Private, string? Account)[] OpportunityRows =
    [
        ("o01", "Prospecting", "2030-01-15", 1000.50m, 5, "Call", false, "a01"),
        ("o02", "Prospecting", "2030-03-01", null, null, null, false, "a01"),
        ("o03", "Closed Won", "2029-12-31", -50m, 0, "call", true, "a02"),
        ("o04", "Closed Lost", "2030-01-15", 0m, 2.5, "Email", false, "a03"),
        ("o05", "Qualification", "2031-06-30", 99.99m, -1, null, true, null),
        ("o06", "Closed Won", "2030-07-04", 250m, 1.5, "Émail", false, "a05"),
        ("o07", "Prospecting", "2028-02-29", null, 3, "Zed", false, null),
        ("o08", "Needs Analysis", "2030-01-15", null, null, null, false, "a09"),
        ("o09", "Closed Lost", "2030-05-05", -10.25m, 10, "zed", true, "a06"),
        ("o10", "Needs Analysis", "2030-09-09", null, 1, null, false, "a06")
    ];

    /// <summary>
    /// Creates the records through <paramref name="create"/> (an object's records in one call, returning their Ids in
    /// order): accounts, then contacts (managers first), then opportunities.
    /// </summary>
    public static async Task SeedAsync(string marker, Func<string, IReadOnlyList<Dictionary<string, object?>>, Task<IReadOnlyList<string>>> create)
    {
        var ids = new Dictionary<string, string>();

        async Task Create(string objectName, IReadOnlyList<(string Key, Dictionary<string, object?> Fields)> rows)
        {
            var created = await create(objectName, rows.Select(r => r.Fields).ToList());
            for (var i = 0; i < rows.Count; i++)
            {
                ids[rows[i].Key] = created[i];
            }
        }

        string? Id(string? key) => key == null ? null : ids[key];

        await Create("Account", AccountRows.Select(a => (a.Key, new Dictionary<string, object?>
        {
            ["Name"] = marker + a.Key, ["Site"] = a.Site, ["Industry"] = a.Industry, ["NumberOfEmployees"] = a.Employees, ["AnnualRevenue"] = a.Revenue,
            // A long text area, which Salesforce can't filter on or sort by.
            ["Description"] = a.Key switch { "a01" => "Key account, renewal due", "a03" => "ábaco notes", "a06" => "O'Brien & Co. (legal)", _ => null }
        })).ToList());

        (string, Dictionary<string, object?>) Contact((string Key, string? First, string? Title, string? Department, string? Birthdate, string? Account, string? ReportsTo) c)
            => (c.Key, new Dictionary<string, object?>
            {
                ["LastName"] = marker + c.Key, ["FirstName"] = c.First, ["Title"] = c.Title, ["Department"] = c.Department, ["Birthdate"] = c.Birthdate,
                ["AccountId"] = Id(c.Account), ["ReportsToId"] = Id(c.ReportsTo)
            });

        // The contacts without a manager first, as the others report to them.
        await Create("Contact", ContactRows.Where(c => c.ReportsTo == null).Select(Contact).ToList());
        await Create("Contact", ContactRows.Where(c => c.ReportsTo != null).Select(Contact).ToList());

        await Create("Opportunity", OpportunityRows.Select(o => (o.Key, new Dictionary<string, object?>
        {
            ["Name"] = marker + o.Key, ["StageName"] = o.Stage, ["CloseDate"] = o.Close, ["Amount"] = o.Amount, ["TotalOpportunityQuantity"] = o.Quantity,
            ["NextStep"] = o.NextStep, ["IsPrivate"] = o.Private, ["AccountId"] = Id(o.Account)
        })).ToList());
    }

    /// <summary>
    /// Reads the seeded records once, plainly and without tracking, and links them as the model does (an account's
    /// contacts and opportunities, a contact's account and manager, an opportunity's account), for LINQ to objects.
    /// </summary>
    public static DifferentialRows Read(DifferentialContext context, string marker)
    {
        var accounts = context.Accounts.AsNoTracking().Where(a => a.Name.StartsWith(marker)).ToList();
        var contacts = context.Contacts.AsNoTracking().Where(c => c.LastName.StartsWith(marker)).ToList();
        var opportunities = context.Opportunities.AsNoTracking().Where(o => o.Name.StartsWith(marker)).ToList();
        var accountsById = accounts.ToDictionary(a => a.Id);
        var contactsById = contacts.ToDictionary(c => c.Id);
        foreach (var account in accounts)
        {
            account.Contacts = contacts.Where(c => c.AccountId == account.Id).ToList();
            account.Opportunities = opportunities.Where(o => o.AccountId == account.Id).ToList();
        }

        foreach (var contact in contacts)
        {
            contact.Account = contact.AccountId == null ? null : accountsById[contact.AccountId];
            contact.ReportsTo = contact.ReportsToId == null ? null : contactsById[contact.ReportsToId];
        }

        foreach (var opportunity in opportunities)
        {
            opportunity.Account = opportunity.AccountId == null ? null : accountsById[opportunity.AccountId];
        }

        if (accounts.Count != AccountRows.Length || contacts.Count != ContactRows.Length || opportunities.Count != OpportunityRows.Length)
        {
            throw new InvalidOperationException(
                $"Read {accounts.Count} accounts, {contacts.Count} contacts and {opportunities.Count} opportunities of the run, expected {AccountRows.Length}, {ContactRows.Length} and {OpportunityRows.Length}.");
        }

        return new DifferentialRows(accounts, contacts, opportunities);
    }
}

public sealed record DifferentialRows(List<DiffAccount> Accounts, List<DiffContact> Contacts, List<DiffOpportunity> Opportunities);

public class DifferentialContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<DiffAccount> Accounts => Set<DiffAccount>();
    public DbSet<DiffContact> Contacts => Set<DiffContact>();
    public DbSet<DiffOpportunity> Opportunities => Set<DiffOpportunity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DiffUser>().ToSalesforceObject("User");
        modelBuilder.Entity<DiffAccount>(b =>
        {
            b.ToSalesforceObject("Account");
            b.Property(a => a.Industry).IsSalesforcePicklist();
            b.Property(a => a.Description).IsSalesforceGroupable(false).IsSalesforceFilterable(false).IsSalesforceSortable(false);
            b.HasOne<DiffUser>().WithMany().HasForeignKey(a => a.OwnerId);
        });
        modelBuilder.Entity<DiffContact>(b =>
        {
            b.ToSalesforceObject("Contact");
            b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            b.HasOne(c => c.ReportsTo).WithMany().HasForeignKey(c => c.ReportsToId);
            b.HasOne<DiffUser>().WithMany().HasForeignKey(c => c.OwnerId);
        });
        modelBuilder.Entity<DiffOpportunity>(b =>
        {
            b.ToSalesforceObject("Opportunity");
            b.Property(o => o.Quantity).HasSalesforceFieldName("TotalOpportunityQuantity");
            b.HasOne(o => o.Account).WithMany(a => a.Opportunities).HasForeignKey(o => o.AccountId);
        });
    }
}

public class DiffUser
{
    public string Id { get; set; } = null!;
}

public class DiffAccount
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string? Site { get; set; }
    public string? Industry { get; set; }
    public int? NumberOfEmployees { get; set; }
    public decimal? AnnualRevenue { get; set; }
    public string? Description { get; set; }
    public DateTime CreatedDate { get; set; }
    public string OwnerId { get; set; } = null!;
    public List<DiffContact> Contacts { get; set; } = [];
    public List<DiffOpportunity> Opportunities { get; set; } = [];
}

public class DiffContact
{
    public string Id { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public string? FirstName { get; set; }
    public string? Title { get; set; }
    public string? Department { get; set; }
    public DateOnly? Birthdate { get; set; }
    public DateTime CreatedDate { get; set; }
    public string OwnerId { get; set; } = null!;
    public string? AccountId { get; set; }
    public DiffAccount? Account { get; set; }
    public string? ReportsToId { get; set; }
    public DiffContact? ReportsTo { get; set; }
}

public class DiffOpportunity
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public DiffStage StageName { get; set; }
    public DateOnly CloseDate { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Probability { get; set; }
    public double? Quantity { get; set; }
    public string? NextStep { get; set; }
    public bool IsPrivate { get; set; }
    public bool IsClosed { get; set; }
    public bool IsWon { get; set; }
    public string? AccountId { get; set; }
    public DiffAccount? Account { get; set; }
}

/// <summary>Opportunity's standard stages, declared in the field's order (as the scaffolder declares a picklist's values).</summary>
public enum DiffStage
{
    Prospecting,
    Qualification,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Needs Analysis")]
    NeedsAnalysis,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Value Proposition")]
    ValueProposition,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Id. Decision Makers")]
    IdDecisionMakers,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Perception Analysis")]
    PerceptionAnalysis,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Proposal/Price Quote")]
    ProposalPriceQuote,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Negotiation/Review")]
    NegotiationReview,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Closed Won")]
    ClosedWon,
    [System.Text.Json.Serialization.JsonStringEnumMemberName("Closed Lost")]
    ClosedLost
}