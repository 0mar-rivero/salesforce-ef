using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>SOSL's WITH HIGHLIGHT through EF.Functions.Highlight.</summary>
public class SalesforceSearchHighlightTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _searches = [];

    public SalesforceSearchHighlightTests()
    {
        _client.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var sosl = call.Arg<string>();
                _searches.Add(sosl);

                // Like SOSL: records of the objects searched.
                var records = new List<string>();
                if (sosl.Contains("Account(", StringComparison.Ordinal))
                {
                    records.Add("""{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme Corp","highlight.Name":"<mark>Acme</mark> Corp","Industry":"Energy"}""");
                    records.Add("""{"attributes":{"type":"Account"},"Id":"001B","Name":"Globex R&D","Industry":"Acme supplies"}""");
                }

                if (sosl.Contains("Contact(", StringComparison.Ordinal))
                {
                    records.Add("""{"attributes":{"type":"Contact"},"Id":"003A","LastName":"Acme-Smith","highlight.LastName":"<mark>Acme</mark>-Smith"}""");
                }

                return JsonSerializer.Deserialize<SalesforceQueryResult>(
                    $$"""{"totalSize":{{records.Count}},"done":true,"records":[{{string.Join(",", records)}}]}""")!;
            });
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task Highlights_mark_the_terms_and_read_unmatched_values_as_they_are()
    {
        await using var context = CreateContext();

        var results = await context.Accounts.Search("acme")
            .Select(a => new { a.Id, Name = EF.Functions.Highlight(a.Name), a.Industry })
            .ToListAsync();

        Assert.Equal("FIND {acme} IN ALL FIELDS RETURNING Account(Id, Industry, Name) WITH HIGHLIGHT", _searches.Single());
        // HTML: values without a highlight are encoded like Salesforce's.
        Assert.Equal(["<mark>Acme</mark> Corp", "Globex R&amp;D"], results.Select(r => r.Name));
        Assert.Equal("Acme supplies", results[1].Industry);
    }

    [Fact]
    public async Task One_highlighting_search_highlights_the_whole_request()
    {
        await using var context = CreateContext();

        var results = await context.SearchAsync(
            context.Accounts.Search("acme"),
            context.Contacts.Search("acme").Select(c => EF.Functions.Highlight(c.LastName)));

        Assert.Equal(
            "FIND {acme} IN ALL FIELDS RETURNING Account(Id, Industry, Name), Contact(LastName) WITH HIGHLIGHT",
            _searches.Single());
        Assert.Equal("<mark>Acme</mark>-Smith", results.Of<string>().Single());
    }

    [Fact]
    public void Highlights_outside_a_search_or_of_other_fields_fail_clearly()
    {
        using var context = CreateContext();

        var query = Assert.Throws<InvalidOperationException>(() => context.Accounts.Select(a => EF.Functions.Highlight(a.Name)).ToList());
        Assert.Contains("only be used in a Search() query", query.ToString());

        var notText = Assert.Throws<InvalidOperationException>(() =>
            context.Accounts.Search("acme").Select(a => EF.Functions.Highlight(a.Name + "!")).ToList());
        Assert.Contains("needs a text field", notText.ToString());
        Assert.Empty(_searches);
    }

    [Fact]
    public async Task Highlights_can_t_be_filtered_or_ordered_and_match_names_in_any_case()
    {
        await using var context = CreateContext();

        var filtered = Assert.Throws<InvalidOperationException>(() => context.Accounts.Search("acme")
            .Select(a => new { H = EF.Functions.Highlight(a.Name) }).Where(x => x.H != null).ToList());
        Assert.Contains("filter and order by the field itself", filtered.ToString());

        var ordered = Assert.Throws<InvalidOperationException>(() => context.Accounts.Search("acme")
            .Select(a => new { H = EF.Functions.Highlight(a.Name) }).OrderBy(x => x.H).ToList());
        Assert.Contains("filter and order by the field itself", ordered.ToString());

        var direct = Assert.Throws<InvalidOperationException>(() => context.Accounts.Search("acme")
            .Where(a => EF.Functions.Highlight(a.Name) != null).ToList());
        Assert.Contains("filter and order by the field itself", direct.ToString());
        Assert.Empty(_searches);

        // A field mapped as "name": Salesforce answers highlight.Name.
        await using var lower = new LowerCaseContext(new DbContextOptionsBuilder<LowerCaseContext>().UseSalesforce(_client).Options);
        var names = await lower.Accounts.Search("acme").Select(a => EF.Functions.Highlight(a.Name)).ToListAsync();
        Assert.Equal("<mark>Acme</mark> Corp", names[0]);
    }

    private class LowerCaseContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Account>().Property(a => a.Name).HasSalesforceFieldName("name");
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Contact> Contacts => Set<Contact>();
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Industry { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
    }
}
