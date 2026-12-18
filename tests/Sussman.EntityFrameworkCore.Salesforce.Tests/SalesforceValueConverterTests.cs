using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NSubstitute;
using Sussman.EntityFrameworkCore.Salesforce.Testing;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// Properties stored through a value converter (<c>HasConversion&lt;string&gt;()</c> of an enum, an explicit converter, a
/// number for an enum, text for a bool): read into entities, projections and complex types, compared in filters and written
/// in saves as the converter's provider value, against the in-memory org and the REST API.
/// </summary>
public class SalesforceValueConverterTests
{
    private readonly InMemorySalesforceOrg _org = new(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforceInMemory(_org).Options);

    private string AddLead(string name, string? rating = "Cold", string? status = "Working", string? grade = "Warm", string? hot = "1", int? tier = 2, string? addressRating = "Hot")
        => _org.Add("Lead", new Dictionary<string, object?>
        {
            ["LastName"] = name, ["Rating__c"] = rating, ["Status"] = status, ["Grade__c"] = grade, ["Hot__c"] = hot, ["Tier__c"] = tier,
            ["Address_Rating__c"] = addressRating
        });

    [Fact]
    public async Task Entities_are_materialized_through_their_properties_converters()
    {
        AddLead("a");
        AddLead("b", rating: null, status: null, hot: null, tier: null, addressRating: null);
        await using var context = CreateContext();

        var leads = await context.Leads.OrderBy(l => l.LastName).ToListAsync();

        Assert.Equal(
            [("a", Rating.Cold, LeadStatus.Working, Rating.Warm, true, Rating.Cold, Rating.Hot), ("b", null, null, Rating.Warm, null, null, null)],
            leads.Select(l => (l.LastName, l.Rating, l.Status, l.Grade, l.Hot, l.Tier, l.Address.Rating)));

        // Tracked: nothing changed.
        Assert.False(context.ChangeTracker.HasChanges());
        // No tracking.
        Assert.Equal(Rating.Cold, (await context.Leads.AsNoTracking().SingleAsync(l => l.LastName == "a")).Rating);
    }

    [Fact]
    public async Task Projections_and_filters_apply_the_converters()
    {
        AddLead("a");
        AddLead("b", rating: "Hot", status: "Open", grade: "Cold", hot: "0", tier: 0, addressRating: "Cold");
        AddLead("c", rating: null, status: null, hot: null, tier: null, addressRating: null);
        await using var context = CreateContext();

        Assert.Equal([Rating.Cold, Rating.Hot, null], await context.Leads.OrderBy(l => l.LastName).Select(l => l.Rating).ToListAsync());
        Assert.Equal([Rating.Warm, Rating.Cold, Rating.Warm], await context.Leads.OrderBy(l => l.LastName).Select(l => l.Grade).ToListAsync());
        Assert.Equal([Rating.Hot, Rating.Cold, null], await context.Leads.OrderBy(l => l.LastName).Select(l => l.Address.Rating).ToListAsync());

        Assert.Equal(["b"], await context.Leads.Where(l => l.Rating == Rating.Hot).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["a"], await context.Leads.Where(l => l.Status == LeadStatus.Working).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["b"], await context.Leads.Where(l => l.Grade == Rating.Cold).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["a"], await context.Leads.Where(l => l.Hot == true).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["b"], await context.Leads.Where(l => l.Tier == Rating.Hot).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["a"], await context.Leads.Where(l => l.Address.Rating == Rating.Hot).Select(l => l.LastName).ToListAsync());
        var rating = Rating.Cold;
        Assert.Equal(["a"], await context.Leads.Where(l => l.Rating == rating).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["a", "b"], await context.Leads.Where(l => new Rating?[] { Rating.Hot, Rating.Cold }.Contains(l.Rating)).OrderBy(l => l.LastName).Select(l => l.LastName).ToListAsync());
        Assert.Equal(["c"], await context.Leads.Where(l => l.Rating == null).Select(l => l.LastName).ToListAsync());
    }

    [Fact]
    public async Task Inserts_and_updates_write_the_provider_values_and_read_them_back()
    {
        await using (var context = CreateContext())
        {
            context.Leads.Add(new Lead
            {
                LastName = "n", Rating = Rating.Hot, Status = LeadStatus.Closed, Grade = Rating.Cold, Hot = false, Tier = Rating.Warm,
                Address = new LeadAddress { Rating = Rating.Warm }
            });
            await context.SaveChangesAsync();
        }

        var record = _org.Records("Lead").Single();
        Assert.Equal(("Hot", "Closed", "Cold", "0", 1, "Warm"),
            (record["Rating__c"], record["Status"], record["Grade__c"], record["Hot__c"], Convert.ToInt32(record["Tier__c"]), record["Address_Rating__c"]));

        await using (var context = CreateContext())
        {
            var lead = await context.Leads.SingleAsync(l => l.Rating == Rating.Hot && l.Status == LeadStatus.Closed);
            Assert.Equal((Rating.Cold, false, Rating.Warm, Rating.Warm), (lead.Grade, lead.Hot, lead.Tier, lead.Address.Rating));

            lead.Rating = null;
            lead.Grade = Rating.Hot;
            lead.Address.Rating = Rating.Cold;
            await context.SaveChangesAsync();
        }

        record = _org.Records("Lead").Single();
        Assert.Equal((null, "Hot", "Cold"), (record["Rating__c"], record["Grade__c"], record["Address_Rating__c"]));
        await using (var context = CreateContext())
        {
            Assert.Equal((null, Rating.Hot, Rating.Cold), await context.Leads.Select(l => new ValueTuple<Rating?, Rating, Rating?>(l.Rating, l.Grade, l.Address.Rating)).SingleAsync());
        }
    }

    [Fact]
    public async Task The_REST_API_s_records_are_materialized_and_filtered_through_the_converters()
    {
        var client = Substitute.For<ISalesforceClient>();
        var sent = new List<string>();
        client.ExecuteSoqlAsync(Arg.Do<string>(sent.Add), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""
                {"totalSize":1,"done":true,"records":[{"attributes":{"type":"Lead"},"Id":"00Q1","LastName":"a","Rating__c":"Cold",
                  "Status":"Working","Grade__c":"Warm","Hot__c":"1","Tier__c":2.0,"Address_Rating__c":null}]}
                """)!);
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        var lead = await context.Leads.Where(l => l.Rating == Rating.Cold && l.Grade != Rating.Hot && l.Hot == true && l.Tier == Rating.Cold).SingleAsync();

        Assert.Equal((Rating.Cold, LeadStatus.Working, Rating.Warm, true, Rating.Cold, null), (lead.Rating, lead.Status, lead.Grade, lead.Hot, lead.Tier, lead.Address.Rating));
        Assert.EndsWith("WHERE ((((Rating__c = 'Cold') AND (Grade__c != 'Hot')) AND (Hot__c = '1')) AND (Tier__c = 2)) LIMIT 2", sent.Single());
        Assert.Equal(Rating.Cold, await context.Leads.Select(l => l.Rating).FirstAsync());
    }

    [Fact]
    public async Task The_REST_API_s_saves_send_the_provider_values()
    {
        var client = Substitute.For<ISalesforceClient>();
        IReadOnlyList<SalesforceCompositeSubrequest>? sent = null;
        client.ExecuteCompositeAsync(Arg.Do<IReadOnlyList<SalesforceCompositeSubrequest>>(r => sent = r), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<SalesforceCompositeSubresponse>)call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>()
                .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, 201, JsonDocument.Parse("""{"id":"00QNEW","success":true}""").RootElement.Clone()))
                .ToList());
        await using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(client).Options);

        context.Leads.Add(new Lead { LastName = "n", Rating = Rating.Hot, Status = LeadStatus.Closed, Grade = Rating.Cold, Hot = false, Tier = Rating.Warm });
        await context.SaveChangesAsync();

        var body = JsonSerializer.SerializeToElement(sent!.Single().Body);
        Assert.Equal(("Hot", "Closed", "Cold", "0", 1),
            (body.GetProperty("Rating__c").GetString(), body.GetProperty("Status").GetString(), body.GetProperty("Grade__c").GetString(),
                body.GetProperty("Hot__c").GetString(), body.GetProperty("Tier__c").GetInt32()));
    }

    [Fact]
    public async Task A_typed_Id_is_read_and_compared_through_its_converter()
    {
        var id = _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "a" });
        await using var context = new IdContext(new DbContextOptionsBuilder<IdContext>().UseSalesforceInMemory(_org).Options);

        var contact = await context.Contacts.SingleAsync(c => c.Id == new ContactId(id));
        Assert.Equal((new ContactId(id), "a"), (contact.Id, contact.LastName));
        Assert.Equal([new ContactId(id)], await context.Contacts.Select(c => c.Id).ToListAsync());
    }

    [Fact]
    public async Task A_blank_field_of_a_non_nullable_converted_property_fails_naming_it()
    {
        AddLead("a", grade: null!);
        await using var context = CreateContext();

        // As for a property without a converter: not the enum's default (Hot), tracked as the record's value.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Leads.ToListAsync());
        Assert.Equal(
            "Salesforce returned null for field 'Lead.Grade__c', but property 'Lead.Grade' is of non-nullable type 'Rating'. "
            + "Make the property nullable to read records where this field is blank.", exception.Message);
        // A projection of it, as LINQ's cast of a null to the enum.
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Leads.Select(l => l.Grade).ToListAsync());
    }

    [Fact]
    public async Task A_converter_of_nulls_reads_a_blank_field_in_entities_and_projections_alike()
    {
        AddLead("a");
        _org.Add("Lead", new Dictionary<string, object?> { ["LastName"] = "b", ["Grade__c"] = "Cold", ["Mood__c"] = "Hot" });
        await using var context = new NullsContext(new DbContextOptionsBuilder<NullsContext>().UseSalesforceInMemory(_org).Options);

        // The blank Mood__c is the converter's Warm, whether the entity or the property is read.
        Assert.Equal([("a", Rating.Warm), ("b", Rating.Hot)], (await context.Leads.OrderBy(l => l.LastName).ToListAsync()).Select(l => (l.LastName, l.Mood)));
        Assert.Equal([Rating.Warm, Rating.Hot], await context.Leads.OrderBy(l => l.LastName).Select(l => l.Mood).ToListAsync());
    }

    [Fact]
    public async Task Parents_and_children_are_read_through_their_converters()
    {
        var acme = _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Acme", ["Rating__c"] = "Cold", ["Tier__c"] = "Warm" });
        _org.Add("Account", new Dictionary<string, object?> { ["Name"] = "Bare", ["Rating__c"] = null, ["Tier__c"] = null });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Doe", ["AccountId"] = acme, ["Rating__c"] = "Hot" });
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Roe", ["Rating__c"] = null });
        await using var context = new FamilyContext(new DbContextOptionsBuilder<FamilyContext>().UseSalesforceInMemory(_org).Options);

        // A parent (with Include, and through a navigation in a projection), none for Roe.
        var contacts = await context.Contacts.Where(c => c.LastName == "Doe" || c.LastName == "Roe").Include(c => c.Account).OrderBy(c => c.LastName).ToListAsync();
        Assert.Equal([("Doe", Rating.Hot, Rating.Cold), ("Roe", null, null)], contacts.Select(c => (c.LastName, c.Rating, c.Account?.Rating)));
        Assert.Equal(Rating.Warm, contacts[0].Account!.Tier);
        Assert.Equal([Rating.Cold, null], await context.Contacts.OrderBy(c => c.LastName).Select(c => c.Account!.Rating).ToListAsync());

        // Children, with Include and as a projected collection.
        var account = await context.Accounts.Include(a => a.Contacts).SingleAsync(a => a.Name == "Acme");
        Assert.Equal([Rating.Hot], account.Contacts.Select(c => c.Rating));
        Assert.Equal([Rating.Hot], (await context.Accounts.Where(a => a.Name == "Acme").Select(a => a.Contacts.ToList()).SingleAsync()).Select(c => c.Rating));

        // A parent's blank field of a non-nullable converted property fails as the record's own does.
        _org.Add("Contact", new Dictionary<string, object?> { ["LastName"] = "Poe", ["AccountId"] = _org.Records("Account").Single(a => (string?)a["Name"] == "Bare")["Id"] });
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Contacts.Include(c => c.Account).SingleAsync(c => c.LastName == "Poe"));
        Assert.StartsWith("Salesforce returned null for field 'Account.Tier__c', but property 'FamilyAccount.Tier' is of non-nullable type 'Rating'.", exception.Message);
    }

    private class NullsContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<MoodLead> Leads => Set<MoodLead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<MoodLead>(b =>
            {
                b.ToSalesforceObject("Lead");
                b.Property(l => l.Mood).HasSalesforceFieldName("Mood__c").IsSalesforcePicklist(false).HasConversion(new ValueConverter<Rating, string?>(
                    r => r.ToString(), s => s == null ? Rating.Warm : Enum.Parse<Rating>(s), convertsNulls: true));
            });
    }

    private class MoodLead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public Rating Mood { get; set; }
    }

    private class FamilyContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<FamilyAccount> Accounts => Set<FamilyAccount>();
        public DbSet<FamilyContact> Contacts => Set<FamilyContact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<FamilyAccount>(b =>
            {
                b.ToSalesforceObject("Account");
                b.Property(a => a.Rating).HasSalesforceFieldName("Rating__c").HasConversion<string>().IsSalesforcePicklist(false);
                b.Property(a => a.Tier).HasSalesforceFieldName("Tier__c").HasConversion<string>().IsSalesforcePicklist(false);
            });
            modelBuilder.Entity<FamilyContact>(b =>
            {
                b.ToSalesforceObject("Contact");
                b.Property(c => c.Rating).HasSalesforceFieldName("Rating__c").HasConversion<string>().IsSalesforcePicklist(false);
                b.HasOne(c => c.Account).WithMany(a => a.Contacts).HasForeignKey(c => c.AccountId);
            });
        }
    }

    private class FamilyAccount
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public Rating? Rating { get; set; }
        public Rating Tier { get; set; }
        public List<FamilyContact> Contacts { get; set; } = [];
    }

    private class FamilyContact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public Rating? Rating { get; set; }
        public string? AccountId { get; set; }
        public FamilyAccount? Account { get; set; }
    }

    private class IdContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>().Property(c => c.Id).HasConversion(id => id.Value, value => new ContactId(value));
    }

    private readonly record struct ContactId(string Value);

    private class Contact
    {
        public ContactId Id { get; set; }
        public string? LastName { get; set; }
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Lead> Leads => Set<Lead>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Lead>(b =>
            {
                // A text field: HasConversion<string>() stores the member names.
                b.Property(l => l.Rating).HasSalesforceFieldName("Rating__c").HasConversion<string>().IsSalesforcePicklist(false);
                // Unmarked: the model can't tell it from a picklist.
                b.Property(l => l.Status).HasConversion<string>();
                // An explicit converter, of a non-nullable enum.
                b.Property(l => l.Grade).HasSalesforceFieldName("Grade__c").HasConversion(new EnumToStringConverter<Rating>()).IsSalesforcePicklist(false);
                // A text field holding 1 or 0 (EF Core's bool to string).
                b.Property(l => l.Hot).HasSalesforceFieldName("Hot__c").HasConversion<string>();
                // A number field.
                b.Property(l => l.Tier).HasSalesforceFieldName("Tier__c").HasConversion<int?>();
                b.ComplexProperty(l => l.Address, a => a.Property(r => r.Rating).HasSalesforceFieldName("Address_Rating__c").HasConversion<string>().IsSalesforcePicklist(false));
            });
    }

    private class Lead
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public Rating? Rating { get; set; }
        public LeadStatus? Status { get; set; }
        public Rating Grade { get; set; }
        public bool? Hot { get; set; }
        public Rating? Tier { get; set; }
        public LeadAddress Address { get; set; } = new();
    }

    private class LeadAddress
    {
        public Rating? Rating { get; set; }
    }

    // Declared in an order that isn't the text's.
    private enum Rating
    {
        Hot,
        Warm,
        Cold
    }

    private enum LeadStatus
    {
        Open,
        Working,
        Closed
    }
}
