using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Multi-select picklists as string collections and [Flags] enums: reading, saving and INCLUDES/EXCLUDES.</summary>
public class SalesforceMultiSelectTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _saves = [];
    private string _records = "[]";

    public SalesforceMultiSelectTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _executedSoql.Add(call.Arg<string>());
                return JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":{{_records}}}""")!;
            });
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _saves.Add(requests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)requests
                    .Select(r => new SalesforceCompositeSubresponse(r.ReferenceId, r.Method == "POST" ? 201 : 204,
                        JsonDocument.Parse(r.Method == "POST" ? """{"id":"003NEW","success":true,"errors":[]}""" : "null").RootElement.Clone()))
                    .ToList();
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public void Contains_on_a_string_collection_becomes_INCLUDES_and_its_negation_EXCLUDES()
    {
        using var context = CreateContext();
        var sport = "Tennis";

        _ = context.Contacts.Where(c => c.Interests.Contains("Golf")).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => !c.Interests.Contains(sport)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => c.Languages.Contains("English") || c.Languages.Contains("O'Brien")).Select(c => c.Id).ToList();

        Assert.Equal(
        [
            "SELECT Id FROM Contact WHERE Interests__c INCLUDES ('Golf')",
            "SELECT Id FROM Contact WHERE Interests__c EXCLUDES ('Tennis')",
            @"SELECT Id FROM Contact WHERE Languages__c INCLUDES ('English', 'O\'Brien')"
        ], _executedSoql);
    }

    [Fact]
    public void Any_of_a_variable_s_values_is_one_INCLUDES_and_EXCLUDES_merge_too()
    {
        using var context = CreateContext();
        var languages = new List<string> { "English", "O'Brien" };
        var none = Array.Empty<string>();

        _ = context.Contacts.Where(c => languages.Any(l => c.Languages.Contains(l))).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => !languages.Any(l => c.Interests.Contains(l))).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => !c.Interests.Contains("Golf") && !c.Interests.Contains("Chess")).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => none.Any(l => c.Interests.Contains(l))).Select(c => c.Id).ToList();
        languages.Add("French");
        _ = context.Contacts.Where(c => languages.Any(l => c.Languages.Contains(l))).Select(c => c.Id).ToList();

        Assert.Equal(
        [
            @"SELECT Id FROM Contact WHERE Languages__c INCLUDES ('English', 'O\'Brien')",
            @"SELECT Id FROM Contact WHERE Interests__c EXCLUDES ('English', 'O\'Brien')",
            "SELECT Id FROM Contact WHERE Interests__c EXCLUDES ('Golf', 'Chess')",
            "SELECT Id FROM Contact WHERE (Id = null)",
            @"SELECT Id FROM Contact WHERE Languages__c INCLUDES ('English', 'O\'Brien', 'French')"
        ], _executedSoql);
    }

    [Fact]
    public void Any_skips_blank_values_and_explains_what_it_can_t_do()
    {
        using var context = CreateContext();
        var withBlanks = new List<string?> { "English", null, "" };
        List<string>? missing = null;
        var many = Enumerable.Range(0, 20_000).Select(i => "Language" + i).ToList();

        _ = context.Contacts.Where(c => withBlanks.Any(l => c.Languages.Contains(l!))).Select(c => c.Id).ToList();
        Assert.Equal("SELECT Id FROM Contact WHERE Languages__c INCLUDES ('English')", _executedSoql.Single());

        Assert.Contains("collection whose values are looked for", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => missing!.Any(l => c.Languages.Contains(l))).ToList()).Message);
        Assert.Contains("can't be split", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => many.Any(l => c.Languages.Contains(l))).ToList()).Message);
        Assert.Contains("needs a variable (or constant) collection", Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => many.Where(l => l != "").Any(l => c.Languages.Contains(l))).ToList()).ToString());
    }

    [Fact]
    public void HasFlag_on_a_flags_enum_becomes_INCLUDES_of_all_its_values()
    {
        using var context = CreateContext();
        var wanted = Channel.Email | Channel.TextMessage;

        _ = context.Contacts.Where(c => c.Channels.HasFlag(Channel.Phone)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => c.Channels.HasFlag(wanted)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => !c.Channels.HasFlag(Channel.Email)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => c.Channels == (Channel.Email | Channel.Phone)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => c.Channels == Channel.None).Select(c => c.Id).ToList();

        Assert.Equal(
        [
            "SELECT Id FROM Contact WHERE Channels__c INCLUDES ('Phone')",
            "SELECT Id FROM Contact WHERE Channels__c INCLUDES ('Email;Text message')",
            "SELECT Id FROM Contact WHERE Channels__c EXCLUDES ('Email')",
            "SELECT Id FROM Contact WHERE (Channels__c = 'Email;Phone')",
            "SELECT Id FROM Contact WHERE (Channels__c = null)"
        ], _executedSoql);
    }

    [Fact]
    public void HasFlag_of_no_flags_is_always_true_as_in_CSharp()
    {
        using var context = CreateContext();
        var none = Channel.None;

        _ = context.Contacts.Where(c => c.Channels.HasFlag(none)).Select(c => c.Id).ToList();
        _ = context.Contacts.Where(c => !c.Channels.HasFlag(Channel.None)).Select(c => c.Id).ToList();

        Assert.Equal(["SELECT Id FROM Contact WHERE (Id != null)", "SELECT Id FROM Contact WHERE (Id = null)"], _executedSoql);
    }

    [Fact]
    public void A_value_with_a_semicolon_fails_instead_of_meaning_several_values()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.Interests.Contains("Golf;Tennis")).ToList());

        Assert.Contains("contains a semicolon", exception.Message);
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Looking_for_null_fails_clearly()
    {
        using var context = CreateContext();
        string? missing = null;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            context.Contacts.Where(c => c.Interests.Contains(missing!)).ToList());

        Assert.Contains("must not be null or empty", exception.Message);
    }

    [Fact]
    public void Values_are_read_split_and_blank_values_are_empty()
    {
        _records = """
            [{"attributes":{"type":"Contact"},"Id":"003A","Interests__c":"Golf;Tennis","Languages__c":"English","Channels__c":"Email;Text message","Regions__c":"EMEA"},
             {"attributes":{"type":"Contact"},"Id":"003B","Interests__c":null,"Languages__c":null,"Channels__c":null,"Regions__c":null}]
            """;
        using var context = CreateContext();

        var contacts = context.Contacts.OrderBy(c => c.Id).ToList();

        Assert.Equal(["Golf", "Tennis"], contacts[0].Interests);
        Assert.Equal(["English"], contacts[0].Languages);
        Assert.Equal(Channel.Email | Channel.TextMessage, contacts[0].Channels);
        Assert.Equal(Region.Emea, contacts[0].Regions);
        Assert.Empty(contacts[1].Interests);
        Assert.Empty(contacts[1].Languages);
        Assert.Equal(Channel.None, contacts[1].Channels);
        Assert.Null(contacts[1].Regions);
    }

    [Fact]
    public void Saving_joins_values_with_semicolons_and_detects_changes_inside_collections()
    {
        _records = """
            [{"attributes":{"type":"Contact"},"Id":"003A","Interests__c":"Golf","Languages__c":null,"Channels__c":"Email","Regions__c":null}]
            """;
        using var context = CreateContext();

        var contact = context.Contacts.Single();
        contact.Interests = [.. contact.Interests, "Tennis"];
        contact.Languages.Add("Spanish");
        contact.Channels |= Channel.Phone;
        context.Add(new Contact { Id = null!, Interests = [], Channels = Channel.None, Regions = Region.Emea | Region.Americas });
        context.SaveChanges();

        var requests = _saves.Single();
        var update = Assert.IsType<Dictionary<string, object?>>(requests.Single(r => r.Method == "PATCH").Body);
        Assert.Equal("Golf;Tennis", update["Interests__c"]);
        Assert.Equal("Spanish", update["Languages__c"]);
        Assert.Equal("Email;Phone", update["Channels__c"]);

        var insert = Assert.IsType<Dictionary<string, object?>>(requests.Single(r => r.Method == "POST").Body);
        // No selections is blank: inserts leave out blank fields.
        Assert.Null(insert.GetValueOrDefault("Interests__c"));
        Assert.Null(insert.GetValueOrDefault("Channels__c"));
        Assert.Equal("Americas;EMEA", insert["Regions__c"]);
    }

    [Fact]
    public void Flags_combinations_without_a_member_per_bit_fail_clearly()
    {
        using var context = CreateContext();
        context.Add(new Contact { Id = null!, Channels = (Channel)64 });

        var exception = Assert.Throws<InvalidOperationException>(() => context.SaveChanges());

        Assert.Contains("aren't a member with a single bit", exception.Message);
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Contact>(b =>
            {
                b.Property(c => c.Interests).HasSalesforceFieldName("Interests__c");
                b.Property(c => c.Languages).HasSalesforceFieldName("Languages__c");
                b.Property(c => c.Channels).HasSalesforceFieldName("Channels__c");
                b.Property(c => c.Regions).HasSalesforceFieldName("Regions__c");
            });
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string[] Interests { get; set; } = [];
        public List<string> Languages { get; set; } = [];
        public Channel Channels { get; set; }
        public Region? Regions { get; set; }
    }

    [Flags]
    private enum Channel
    {
        None = 0,
        Email = 1,
        Phone = 2,
        [JsonStringEnumMemberName("Text message")] TextMessage = 4,
        All = Email | Phone | TextMessage
    }

    [Flags]
    private enum Region : long
    {
        [JsonStringEnumMemberName("EMEA")] Emea = 1L << 40,
        Americas = 1
    }
}
