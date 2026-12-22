using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce;
using Sussman.Salesforce.Configuration;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>What writing a support desk against a scaffolded model found (see <c>Live/LiveSupportDeskTests.cs</c>).</summary>
public class SalesforceSupportDeskTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _composites = [];
    private string[] _records = [];

    public SalesforceSupportDeskTests()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _executedSoql.Add(call.Arg<string>());
            return JsonSerializer.Deserialize<SalesforceQueryResult>(Json(_records))!;
        });
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var requests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
            _composites.Add(requests);
            return (IReadOnlyList<SalesforceCompositeSubresponse>)requests
                .Select(r => r.Method == "GET"
                    ? new SalesforceCompositeSubresponse(r.ReferenceId, 200, JsonDocument.Parse(Json(_records)).RootElement.Clone())
                    : new SalesforceCompositeSubresponse(r.ReferenceId, 204, default)).ToList();
        });
    }

    private static string Json(string[] records)
        => $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""";

    private DeskContext CreateContext() => new(new DbContextOptionsBuilder<DeskContext>().UseSalesforce(_client).Options);

    private void Fails(Func<DeskContext, object?> query, params string[] messages)
    {
        using var context = CreateContext();
        var exception = Assert.Throws<InvalidOperationException>(() => query(context)).ToString();
        Assert.All(messages, m => Assert.Contains(m, exception));
        Assert.Empty(_executedSoql);
    }

    [Fact]
    public void Any_over_children_of_the_same_object_fails_before_it_is_sent()
    {
        // Salesforce: "The inner and outer selects should not be on the same object type".
        Fails(db => db.Cases.Where(c => c.Cases.Any(k => !k.IsClosed)).ToList(), "can't query the same object as the outer query (Case)", "Count(...) > 0");
        Fails(db => db.Cases.Where(c => !c.Cases.Any()).ToList(), "can't query the same object as the outer query (Case)");
        Fails(db => db.Cases.Where(c => c.Cases.All(k => k.IsClosed)).ToList(), "can't query the same object as the outer query (Case)");
    }

    [Fact]
    public void Any_over_an_object_semi_joins_do_not_take_fails_before_it_is_sent()
        => Fails(db => db.Cases.Where(c => c.Tasks.Any()).ToList(), "doesn't allow Task in a semi-join's inner query", "Count(...) > 0");

    [Fact]
    public void A_count_of_the_same_children_is_compared_on_the_client()
    {
        _records =
        [
            """{"Id":"500A","Subject":"parent","Cases":{"totalSize":1,"done":true,"records":[{"Id":"500B","IsClosed":false}]}}""",
            """{"Id":"500B","Subject":"child","Cases":null}"""
        ];
        using var context = CreateContext();

        Assert.Equal(["parent"], context.Cases.Where(c => c.Cases.Count(k => !k.IsClosed) > 0).Select(c => c.Subject).ToList());
        Assert.DoesNotContain(" IN (SELECT", _executedSoql.Single());
    }

    [Fact]
    public void A_polymorphic_parent_is_compared_with_null()
    {
        using var context = CreateContext();

        _ = context.Tasks.Where(t => t.Who.Value == null).Select(t => t.Id).ToList();
        _ = context.Tasks.Where(t => null != t.Who.Value).Select(t => t.Id).ToList();

        Assert.Equal(["SELECT Id FROM Task WHERE (WhoId = null)", "SELECT Id FROM Task WHERE (WhoId != null)"], _executedSoql);
    }

    [Fact]
    public void Comparing_a_polymorphic_parent_with_an_entity_suggests_its_Id()
    {
        var contact = new Contact { Id = "003A" };
        Fails(db => db.Tasks.Where(t => t.Who.Value == contact).ToList(), "compare its Id ('WhoId')");
    }

    [Fact]
    public void A_user_owner_can_be_filtered_by_the_fields_of_Name()
    {
        using var context = CreateContext();

        _ = context.Cases.Where(c => (c.Owner.Value as User)!.Email == "agent@example.com").Select(c => c.Id).ToList();
        _ = context.Cases.Where(c => (c.Owner.Value as User)!.IsActive).Select(c => c.Id).ToList();

        Assert.Contains("Owner.Email = 'agent@example.com'", _executedSoql[0]);
        Assert.Contains("Owner.Type = 'User'", _executedSoql[0]);
        Assert.Contains("Owner.IsActive = TRUE", _executedSoql[1]);
    }

    [Fact]
    public void Other_fields_of_a_polymorphic_parent_suggest_a_semi_join()
    {
        // Who.Email is null in SOQL for a contact with an email.
        Fails(db => db.Tasks.Where(t => (t.Who.Value as Contact)!.Email != null).ToList(), "by Id and Name, not 'Email'", "Contains(x.LookupId)");
        using var context = CreateContext();
        var message = Assert.Throws<InvalidOperationException>(() => context.Tasks.Where(t => (t.Who.Value as Contact)!.Email != null).ToList()).ToString();
        Assert.DoesNotContain("unmapped", message);
    }

    [Fact]
    public void A_polymorphic_lookup_in_a_projection_fails_instead_of_being_empty()
    {
        Fails(db => db.Tasks.Select(t => new { t.Id, t.Who }).ToList(),
            "'CrmTask.Who' can't be read or tested in a projection", "(x.Who.Value as Contact).Name ?? (x.Who.Value as Lead).Name", "x.WhoId");
        Fails(db => db.Tasks.Select(t => t.Who.Value is Contact).ToList(), "'CrmTask.Who' can't be read or tested in a projection");
    }

    [Fact]
    public void A_polymorphic_lookup_of_a_computed_entity_in_a_projection_fails_too()
    {
        const string message = "can't be read or tested in a projection";
        Fails(db => db.Cases.Select(c => c.Tasks.OrderBy(t => t.Id).FirstOrDefault()!.Who.Value).ToList(), message);
        Fails(db => db.Cases.Select(c => c.Tasks.Select(t => t.Who).ToList()).ToList(), message);
        Fails(db => db.Cases.Select(c => c.Parent!.Owner.Value).ToList(), message);
        Fails(db => db.Cases.Select(c => (c.Parent ?? c).Owner).ToList(), message);
        Fails(db => db.Cases.Select(c => (c.Parent ?? c).Owner.Value).ToList(), message);
        Fails(db => db.Tasks.Select(t => (t.Id == "x" ? t : t).Who.Value is Contact).ToList(), message);
        Fails(db => db.Tasks.Select(t => EF.Property<TaskWho>(t, "Who")).ToList(), message);
    }

    [Fact]
    public void A_null_parent_test_in_a_projection_reads_its_key_only()
    {
        _records = ["""{"Contact":{"Id":"003A","LastName":"Ann"}}""", """{"Contact":null}"""];
        using var context = CreateContext();

        var names = context.Cases.Select(c => c.Contact == null ? "(none)" : c.Contact.LastName).ToList();

        Assert.Equal(["Ann", "(none)"], names);
        Assert.Equal("SELECT Contact.Id, Contact.LastName FROM Case", _executedSoql.Single());
    }

    [Fact]
    public void Untranslatable_filters_orders_and_groups_say_what_to_write()
    {
        var now = DateTimeOffset.UtcNow;
        Fails(db => db.Cases.Where(c => c.CreatedDate.AddHours(4) < now).ToList(), "can't compute with fields (AddHours of a date)", "AddHours(-4)");
        Fails(db => db.Cases.OrderBy(c => c.Priority == "High" ? 0 : 1).ToList(), "it has no CASE");
        Fails(db => db.Cases.GroupBy(c => 1).Select(g => new { Total = g.Count(), Latest = g.Max(c => c.CreatedDate) }).ToList(), "can't group by a constant");
    }

    [Fact]
    public async Task Transactions_say_what_SaveChanges_does()
    {
        await using var context = CreateContext();
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => context.Database.BeginTransactionAsync());
        Assert.Contains("make the changes in one SaveChanges", exception.Message);
    }

    [Fact]
    public async Task Setting_the_foreign_key_moves_the_union_and_reassigning_the_old_parent_is_saved()
    {
        _records = ["""{"Id":"500A","Subject":"x","IsClosed":false,"CreatedDate":"2026-01-01T00:00:00.000+0000","OwnerId":"005A","Owner":{"attributes":{"type":"User"},"Id":"005A","Name":"One","IsActive":true}}"""];
        await using var context = CreateContext();
        var @case = await context.Cases.Include(c => c.Owner).SingleAsync();
        var original = (User)@case.Owner.Value!;
        var other = context.Attach(new User { Id = "005B", Name = "Two" }).Entity;

        @case.OwnerId = "005B";
        await context.SaveChangesAsync();
        Assert.Same(other, @case.Owner.Value);

        @case.Owner = original;
        await context.SaveChangesAsync();

        Assert.Equal("005A", @case.OwnerId);
        Assert.Equal(["005B", "005A"], _composites.Select(c => JsonSerializer.SerializeToElement(c.Single(r => r.Method == "PATCH").Body).GetProperty("OwnerId").GetString()));

        // Not tracked: none, rather than the previous owner.
        @case.OwnerId = "00G9";
        await context.SaveChangesAsync();
        Assert.Null(@case.Owner.Value);
        Assert.Equal("00G9", @case.OwnerId);
    }

    [Fact]
    public async Task A_query_too_long_for_the_URL_is_sent_in_the_body()
    {
        _records = ["""{"Id":"500A","Subject":"found"}"""];
        var ids = Enumerable.Range(0, 1200).Select(i => $"500{i:D15}").ToList();
        await using var context = CreateContext();

        var found = await context.Cases.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject).Select(c => c.Subject).ToListAsync();

        Assert.Equal(["found"], found);
        Assert.Empty(_executedSoql);
        var request = Assert.Single(Assert.Single(_composites));
        Assert.Equal("GET", request.Method);
        Assert.StartsWith("query?q=SELECT%20", request.Url);
        Assert.EndsWith("ORDER BY Subject ASC", Uri.UnescapeDataString(request.Url));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_long_query_is_retried_after_a_503_as_a_short_one(bool async)
    {
        // The request fails, then the query inside a response that succeeds, then neither.
        var handler = new FailingHandler(
            (HttpStatusCode.ServiceUnavailable, """[{"errorCode":"SERVER_UNAVAILABLE","message":"try later"}]"""),
            (HttpStatusCode.OK, """{"compositeResponse":[{"body":[{"errorCode":"SERVER_UNAVAILABLE","message":"try later"}],"httpHeaders":{},"httpStatusCode":503,"referenceId":"q0"}]}"""),
            (HttpStatusCode.OK, """{"compositeResponse":[{"body":{"totalSize":1,"done":true,"records":[{"Subject":"found"}]},"httpHeaders":{},"httpStatusCode":200,"referenceId":"q0"}]}"""));
        await using var services = new ServiceCollection()
            .AddSalesforceClient(c =>
            {
                c.DomainUrl = "https://example.my.salesforce.com";
                c.Authentication = new SalesforceAuthenticationConfig { ClientId = "id", ClientSecret = "secret" };
                c.Resilience.RetryDelay = TimeSpan.FromMilliseconds(1);
            }).Services
            .ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler))
            .BuildServiceProvider();
        await using var context = new DeskContext(new DbContextOptionsBuilder<DeskContext>().UseSalesforce(services.GetRequiredService<ISalesforceClient>()).Options);
        var ids = Enumerable.Range(0, 1200).Select(i => $"500{i:D15}").ToList();
        var query = context.Cases.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject).Select(c => c.Subject);

        Assert.Equal(["found"], async ? await query.ToListAsync() : query.ToList());

        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal((HttpMethod.Post, "/services/data/v67.0/composite", !async), r));
    }

    private sealed class FailingHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, bool Sync)> Requests { get; } = [];

        private HttpResponseMessage Respond(HttpRequestMessage request, bool sync)
        {
            var (status, body) = request.RequestUri!.AbsolutePath == "/services/oauth2/token"
                ? (HttpStatusCode.OK, """{"access_token":"t","instance_url":"https://example.my.salesforce.com","id":"i","token_type":"Bearer","issued_at":"0","signature":"s"}""")
                : responses[Requests.Count];
            if (request.RequestUri.AbsolutePath != "/services/oauth2/token")
            {
                Requests.Add((request.Method, request.RequestUri.AbsolutePath, sync));
            }

            return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Respond(request, sync: true);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Respond(request, sync: false));
    }

    [Fact]
    public async Task A_list_of_dates_with_a_null_too_long_for_the_URL_is_sent_in_the_body()
    {
        // A null among a date function's values is compared apart; a time of day never matches a date.
        var days = Enumerable.Range(0, 1200).Select(i => (DateTime?)new DateTime(2020, 1, 1).AddDays(i)).Append(null).Append(new DateTime(2020, 1, 1, 8, 0, 0)).ToList();
        await using var context = CreateContext();

        await context.Cases.Where(c => days.Contains(c.ClosedAt!.Value.Date)).OrderBy(c => c.Subject).Select(c => c.Subject).ToListAsync();

        Assert.Empty(_executedSoql);
        var soql = Uri.UnescapeDataString(Assert.Single(Assert.Single(_composites)).Url);
        Assert.StartsWith("query?q=SELECT Subject FROM Case WHERE (DAY_ONLY(ClosedAt) IN (2020-01-01, 2020-01-02,", soql);
        Assert.EndsWith(") OR DAY_ONLY(ClosedAt) = null) ORDER BY Subject ASC", soql);

        // Without an order it's split, the null in one of the parts.
        _composites.Clear();
        await context.Cases.Where(c => days.Contains(c.ClosedAt!.Value.Date)).Select(c => c.Subject).ToListAsync();
        var parts = _executedSoql.Concat(_composites.SelectMany(c => c).Select(r => Uri.UnescapeDataString(r.Url))).ToList();
        Assert.True(parts.Count > 1);
        Assert.Single(parts, p => p.Contains("= null", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_short_query_that_is_long_once_encoded_is_sent_in_the_body()
    {
        // 9 characters encoded for each of the names' characters: under 5,000 characters of SOQL, over 15,000 in a URL.
        var names = Enumerable.Range(0, 300).Select(i => "山田太郎様" + (char)('一' + i)).ToList();
        await using var context = CreateContext();
        var query = context.Cases.Where(c => names.Contains(c.Subject!)).OrderBy(c => c.Subject).Select(c => c.Subject);

        await query.ToListAsync();

        Assert.Empty(_executedSoql);
        Assert.InRange(Uri.UnescapeDataString(Assert.Single(Assert.Single(_composites)).Url).Length, 1_700, 5_000);
        Assert.Contains("too long to explain", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.ExplainAsync(query))).Message);
    }

    [Fact]
    public async Task A_failed_long_query_throws_Salesforce_s_error()
    {
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([new SalesforceCompositeSubresponse("q0", 400, JsonDocument.Parse("""[{"errorCode":"QUERY_TIMEOUT","message":"Too slow"}]""").RootElement.Clone())]);
        var ids = Enumerable.Range(0, 1200).Select(i => $"500{i:D15}").ToList();
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => context.Cases.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject).ToListAsync());
        Assert.Contains("Too slow", exception.Message);
    }

    [Fact]
    public void An_object_that_is_not_replicable_gets_its_own_hint()
    {
        var exception = new SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
            [new SalesforceError("INVALID_TYPE", "sObject type 'ContentDocumentLink' is not replicable", null)], null);

        Assert.Contains("SystemModstamp", exception.Message);
        Assert.DoesNotContain("Check that the object exists", exception.Message);
    }

    [Fact]
    public async Task Including_a_user_Salesforce_reads_as_Name_says_to_project_its_fields()
    {
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<SalesforceQueryResult>(_ => throw new SalesforceApiException(
            System.Net.HttpStatusCode.BadRequest, [new SalesforceError("INVALID_FIELD", "No such column 'AboutMe' on entity 'Name'.", null)], null));
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<SalesforceApiException>(() => context.Cases.ToListAsync());
        Assert.Contains("Author = c.CreatedBy.Name", exception.Message);
        Assert.DoesNotContain("ValidateSalesforceModelAsync", exception.Message);
    }

    [Fact]
    public async Task A_sync_never_goes_back_before_its_start()
    {
        // As an org answered: a latestDateCovered hours before the window.
        var since = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).AddDays(-1);
        _client.GetUpdatedAsync("Contact", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceUpdatedRecords([], since.AddHours(-10)));
        _client.GetDeletedAsync("Contact", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new SalesforceDeletedRecords([], since.AddDays(-20), since.AddHours(-3)));
        await using var context = CreateContext();

        Assert.Equal(since, (await context.Set<Contact>().GetChangesAsync(since)).LatestDateCovered);
    }

    [Fact]
    public async Task Explaining_a_query_too_long_for_the_URL_fails_clearly()
    {
        var ids = Enumerable.Range(0, 1200).Select(i => $"500{i:D15}").ToList();
        await using var context = CreateContext();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => context.Database.ExplainAsync(context.Cases.Where(c => ids.Contains(c.Id)).OrderBy(c => c.Subject)));
        Assert.Contains("too long to explain", exception.Message);
        Assert.Empty(_composites);
    }

    [Fact]
    public async Task Removing_a_required_child_from_its_parent_deletes_it()
    {
        // As scaffolded for a comment: its ParentId isn't nillable and can't be updated.
        _records = ["""{"Id":"500A","Subject":"x","IsClosed":false,"CreatedDate":"2026-01-01T00:00:00.000+0000","Comments":{"totalSize":1,"done":true,"records":[{"Id":"00a1","ParentId":"500A"}]}}"""];
        await using var context = CreateContext();
        var @case = await context.Cases.Include(c => c.Comments).SingleAsync();

        @case.Comments.Clear();
        await context.SaveChangesAsync();

        Assert.Equal(("DELETE", "sobjects/CaseComment/00a1"), _composites.Single().Where(r => r.Method == "DELETE").Select(r => (r.Method, r.Url)).Single());
    }

    private class DeskContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Case> Cases => Set<Case>();
        public DbSet<CrmTask> Tasks => Set<CrmTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Case>().HasMany(c => c.Tasks).WithOne().HasForeignKey(t => t.WhatId);
            modelBuilder.Entity<Case>().HasMany(c => c.Cases).WithOne(c => c.Parent).HasForeignKey(c => c.ParentId);
            modelBuilder.Entity<Contact>();
            modelBuilder.Entity<Lead>();
            modelBuilder.Entity<Group>();
            modelBuilder.Entity<CrmTask>().ToSalesforceObject("Task");
            modelBuilder.Entity<CaseComment>(b =>
            {
                b.Property(c => c.ParentId).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
                b.HasOne(c => c.Parent).WithMany(c => c.Comments).HasForeignKey(c => c.ParentId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            });
        }
    }

    public class Case
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? Priority { get; set; }
        public bool IsClosed { get; set; }
        public DateTimeOffset CreatedDate { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? ParentId { get; set; }
        public Case? Parent { get; set; }
        public string? ContactId { get; set; }
        public Contact? Contact { get; set; }
        public string? OwnerId { get; set; }
        public CaseOwner Owner { get; set; }
        public List<Case> Cases { get; set; } = [];
        public List<CrmTask> Tasks { get; set; } = [];
        public List<CaseComment> Comments { get; set; } = [];
    }

    public class CaseComment
    {
        public string Id { get; set; } = null!;
        public string? ParentId { get; set; }
        public Case? Parent { get; set; }
    }

    public class CrmTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public string? WhoId { get; set; }
        public TaskWho Who { get; set; }
    }

    public class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? Email { get; set; }
    }

    public class Lead
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    public class User
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Email { get; set; }
        public bool IsActive { get; set; }
    }

    public class Group
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }

    [SalesforcePolymorphic(typeof(User), typeof(Group))]
    public readonly struct CaseOwner
    {
        public object? Value { get; }
        public CaseOwner(User value) => Value = value;
        public CaseOwner(Group value) => Value = value;
        public static implicit operator CaseOwner(User value) => new(value);
    }

    [SalesforcePolymorphic(typeof(Contact), typeof(Lead))]
    public readonly struct TaskWho
    {
        public object? Value { get; }
        public TaskWho(Contact value) => Value = value;
        public TaskWho(Lead value) => Value = value;
    }
}
