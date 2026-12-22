using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class SalesforceSaveTests
{
    private const string Loaded = "2024-01-15T10:30:00.000+0000";
    private const string Refreshed = "2024-02-01T08:00:00.000+0000";

    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _calls = [];
    private readonly List<string> _logs = [];
    private Func<SalesforceCompositeSubrequest, SalesforceCompositeSubresponse> _respond;
    private int _created;

    public SalesforceSaveTests()
    {
        _respond = DefaultResponse;

        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _calls.Add(subrequests);
                return (IReadOnlyList<SalesforceCompositeSubresponse>)subrequests.Select(r => _respond(r)).ToList();
            });

        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>($$"""
                {"totalSize":1,"done":true,"records":[
                  {"Id":"001","Name":"Acme","Phone":null,"CreatedDate":"{{Loaded}}","LastModifiedDate":"{{Loaded}}"}]}
                """)!);
    }

    private static SalesforceCompositeSubresponse Response(SalesforceCompositeSubrequest request, int status, string json)
        => new(request.ReferenceId, status, JsonDocument.Parse(json).RootElement.Clone());

    private SalesforceCompositeSubresponse DefaultResponse(SalesforceCompositeSubrequest request)
        => request.Method switch
        {
            "POST" => Response(request, 201, $$"""{"id":"001NEW{{_created++}}","success":true,"errors":[]}"""),
            // Upsert by external Id: sobjects/{Object}/{Field}/{Value}
            "PATCH" when request.Url.Count(c => c == '/') == 3
                => Response(request, 201, $$"""{"id":"01tUP{{_created++}}","success":true,"created":true,"errors":[]}"""),
            "GET" => Response(request, 200, $$"""{"attributes":{"type":"Account"},"CreatedDate":"{{Refreshed}}","LastModifiedDate":"{{Refreshed}}"}"""),
            _ => Response(request, 204, "null")
        };

    private static SalesforceCompositeSubresponse Failure(SalesforceCompositeSubrequest request, int status, string errorCode, string message = "failed")
        => Response(request, status, $$"""[{"errorCode":"{{errorCode}}","message":"{{message}}"}]""");

    private readonly List<IReadOnlyList<SalesforceCompositeSubrequest>> _graphs = [];

    private readonly List<(string Kind, IReadOnlyList<object> Records)> _collections = [];
    private readonly List<(string Object, IReadOnlyList<string> Ids, IReadOnlyList<string> Fields)> _retrieves = [];
    private Func<object, SalesforceRecordResult> _respondRecord = _ => new SalesforceRecordResult(null, true, []);

    private SalesforceRecordResult RecordResult(string kind, object record)
    {
        var result = _respondRecord(record);
        return kind == "create" && result is { IsSuccess: true, Id: null } ? result with { Id = "a0NEW" + _created++ } : result;
    }

    /// <param name="graph">Send large saves as composite graphs; null for the default (when they fit one graph).</param>
    /// <param name="collections">Send large saves through sObject Collections (the default outside these tests).</param>
    private CrmContext CreateContext(bool? graph = false, bool collections = false)
    {
        _client.CreateRecordsAsync(Arg.Any<IReadOnlyList<SalesforceNewRecord>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var records = call.Arg<IReadOnlyList<SalesforceNewRecord>>();
                _collections.Add(("create", records));
                return (IReadOnlyList<SalesforceRecordResult>)records.Select(r => RecordResult("create", r)).ToList();
            });
        _client.UpdateRecordsAsync(Arg.Any<IReadOnlyList<SalesforceRecord>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var records = call.Arg<IReadOnlyList<SalesforceRecord>>();
                _collections.Add(("update", records));
                return (IReadOnlyList<SalesforceRecordResult>)records.Select(r => RecordResult("update", r) with { Id = r.Id }).ToList();
            });
        _client.DeleteRecordsAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ids = call.Arg<IReadOnlyList<string>>();
                _collections.Add(("delete", ids));
                return (IReadOnlyList<SalesforceRecordResult>)ids.Select(id => RecordResult("delete", id) with { Id = id }).ToList();
            });
        _client.RetrieveRecordsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ids = call.ArgAt<IReadOnlyList<string>>(1);
                _retrieves.Add((call.ArgAt<string>(0), ids, call.ArgAt<IReadOnlyList<string>>(2)));
                return (IReadOnlyList<JsonElement>)ids.Select(id => JsonDocument.Parse($$"""
                    {"attributes":{"type":"Account"},"Id":"{{id}}","CreatedDate":"{{Refreshed}}","LastModifiedDate":"{{Refreshed}}"}
                    """).RootElement.Clone()).ToList();
            });

        _client.ExecuteGraphAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var subrequests = call.Arg<IReadOnlyList<SalesforceCompositeSubrequest>>();
                _graphs.Add(subrequests);
                var responses = subrequests.Select(r => _respond(r)).ToList();
                return new SalesforceGraphResult(responses.All(r => r.IsSuccess), responses);
            });

        return new CrmContext(new DbContextOptionsBuilder<CrmContext>()
            .UseSalesforce(_client, o =>
            {
                o.UseSObjectCollections(collections);
                if (graph is { } useGraph)
                {
                    o.UseCompositeGraphs(useGraph ? SalesforceCompositeGraphUsage.Always : SalesforceCompositeGraphUsage.Never);
                }
            })
            .LogTo(_logs.Add, Microsoft.Extensions.Logging.LogLevel.Information)
            .Options);
    }

    [Fact]
    public async Task Add_inserts_and_reads_back_store_generated_values_in_one_atomic_request()
    {
        await using var context = CreateContext();
        var account = new Account { Name = "Acme", CreatedDate = DateTime.UnixEpoch };
        context.Accounts.Add(account);

        Assert.Equal(1, await context.SaveChangesAsync());

        var call = Assert.Single(_calls);
        await _client.Received(1).ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), true, Arg.Any<CancellationToken>());

        Assert.Equal(("POST", "sobjects/Account"), (call[0].Method, call[0].Url));
        var body = Assert.IsType<Dictionary<string, object?>>(call[0].Body);
        // Nulls are omitted so Salesforce applies defaults; system fields are never sent.
        Assert.Equal(["Name"], body.Keys);
        Assert.Null(call[0].Headers);

        Assert.Equal(("GET", "sobjects/Account/@{op0.id}?fields=CreatedDate,LastModifiedDate"), (call[1].Method, call[1].Url));

        Assert.Equal("001NEW0", account.Id);
        Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), account.CreatedDate);
        Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), account.LastModifiedDate);
        Assert.Equal(EntityState.Unchanged, context.Entry(account).State);
    }

    [Fact]
    public async Task Values_are_formatted_for_the_REST_API()
    {
        await using var context = CreateContext();
        context.Invoices.Add(new Invoice { Amount = 5m, DueDate = new DateOnly(2024, 3, 1), Status = InvoiceStatus.Paid, OwnerName = "ignored" });
        await context.SaveChangesAsync();

        var body = Assert.IsType<Dictionary<string, object?>>(_calls.Single().Single().Body);
        Assert.Equal("2024-03-01", body["Due_Date__c"]);
        Assert.Equal("Paid", body["Status__c"]);
        Assert.Equal(5m, body["Amount__c"]);
        // Relationship fields are read-only.
        Assert.False(body.ContainsKey("Owner.Name"));
    }

    [Fact]
    public async Task Picklist_names_and_times_are_written_in_Salesforce_format()
    {
        await using var context = CreateContext();
        context.Invoices.Add(new Invoice { Amount = 1m, Status = InvoiceStatus.PartiallyPaid, DueTime = new TimeSpan(9, 15, 0) });
        await context.SaveChangesAsync();

        var body = Assert.IsType<Dictionary<string, object?>>(_calls.Single().Single().Body);
        Assert.Equal("Partially Paid", body["Status__c"]);
        Assert.Equal("09:15:00.000Z", body["Due_Time__c"]);
    }

    [Fact]
    public async Task Removing_and_re_adding_with_the_same_Id_updates_the_record()
    {
        await using var context = CreateContext();
        var loaded = await context.Accounts.SingleAsync();
        context.Accounts.Remove(loaded);
        var replacement = new Account { Id = "001", Name = "Replaced" };
        context.Accounts.Add(replacement);

        Assert.Equal(1, await context.SaveChangesAsync());

        var call = Assert.Single(_calls);
        Assert.Equal(("PATCH", "sobjects/Account/001"), (call[0].Method, call[0].Url));
        // Every writable field is sent, so fields not set on the replacement are cleared.
        Assert.Equal(new Dictionary<string, object?> { ["Name"] = "Replaced", ["Phone"] = null }, call[0].Body);
        Assert.Equal("Mon, 15 Jan 2024 10:30:00 GMT", call[0].Headers!["If-Unmodified-Since"]);
        Assert.Equal("001", replacement.Id);
        Assert.Equal(EntityState.Unchanged, context.Entry(replacement).State);
    }

    [Theory]
    [InlineData("""[{"errorCode":"REQUIRED_FIELD_MISSING","message":"Required fields are missing: [Name]","fields":["Name"]}]""",
        "REQUIRED_FIELD_MISSING: Required fields are missing: [Name] (fields: Name). No changes were saved by this request.")]
    [InlineData("""[{"errorCode":"FIELD_CUSTOM_VALIDATION_EXCEPTION","message":"Name is required."}]""",
        "FIELD_CUSTOM_VALIDATION_EXCEPTION: Name is required. No changes were saved by this request.")]
    public async Task A_refused_record_s_error_is_a_sentence_of_the_message(string errors, string expected)
    {
        _respond = request => Response(request, 400, errors);
        await using var context = CreateContext();
        context.Accounts.Add(new Account());

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.EndsWith(expected, exception.Message);
    }

    [Fact]
    public async Task Changes_saved_before_a_later_request_fails_are_not_saved_again()
    {
        var failSecondRequest = true;
        var calls = 0;
        _respond = request => failSecondRequest && calls > 0 && request.Body is Dictionary<string, object?> body && (decimal)body["Amount__c"]! == 29m
            ? Failure(request, 400, "FIELD_CUSTOM_VALIDATION_EXCEPTION", "Amount too high")
            : DefaultResponse(request);
        _client.When(c => c.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(_ => calls++);

        await using var context = CreateContext();
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }).ToList();
        context.Invoices.AddRange(invoices);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("25 earlier change(s) in this SaveChanges call were saved by an earlier request", exception.Message);

        // The first request's 25 inserts were committed: they keep their Salesforce Ids and are no longer pending.
        Assert.All(invoices.Take(25), i => Assert.Equal(EntityState.Unchanged, context.Entry(i).State));
        Assert.All(invoices.Take(25), i => Assert.StartsWith("001NEW", i.Id));
        Assert.All(invoices.Skip(25), i => Assert.Equal(EntityState.Added, context.Entry(i).State));

        // Retrying only sends the 5 that failed.
        failSecondRequest = false;
        Assert.Equal(5, await context.SaveChangesAsync());
        Assert.Equal(5, _calls[^1].Count);
        Assert.Equal(30, invoices.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task Upsert_patches_by_external_Id_and_sets_the_record_Id()
    {
        await using var context = CreateContext();
        var product = new Product { Sku = "ABC/1", Name = "Widget" };
        context.Products.Upsert(product);

        Assert.Equal(1, await context.SaveChangesAsync());

        var call = Assert.Single(_calls);
        Assert.Equal(("PATCH", "sobjects/Product2/Sku__c/ABC%2F1"), (call[0].Method, call[0].Url));
        // The external Id is in the URL, not the body; null fields are omitted so they don't overwrite values.
        Assert.Equal(new Dictionary<string, object?> { ["Name"] = "Widget" }, call[0].Body);
        Assert.Equal(("GET", "sobjects/Product2/@{op0.id}?fields=LastModifiedDate"), (call[1].Method, call[1].Url));

        Assert.Equal("01tUP0", product.Id);
        Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), product.LastModifiedDate);
        Assert.Equal(EntityState.Unchanged, context.Entry(product).State);
        Assert.Contains(_logs, l => l.Contains("UPSERT Product2 (Sku__c, Name)"));
    }

    [Fact]
    public async Task Upserts_and_inserts_can_be_mixed()
    {
        await using var context = CreateContext();
        context.Products.UpsertRange([new Product { Sku = "A" }, new Product { Sku = "B" }]);
        context.Products.Add(new Product { Sku = "C" });

        await context.SaveChangesAsync();

        Assert.Equal(
            ["sobjects/Product2", "sobjects/Product2/Sku__c/A", "sobjects/Product2/Sku__c/B"],
            _calls.Single().Where(r => r.Method != "GET").Select(r => r.Url).Order());
    }

    [Fact]
    public async Task An_entity_detached_after_Upsert_and_added_again_is_inserted()
    {
        await using var context = CreateContext();
        var product = new Product { Sku = "A1", Name = "Widget" };
        context.Products.Upsert(product);
        context.Entry(product).State = EntityState.Detached;
        context.Products.Add(product);

        await context.SaveChangesAsync();

        Assert.Equal(("POST", "sobjects/Product2"), (_calls.Single()[0].Method, _calls.Single()[0].Url));
    }

    [Fact]
    public async Task Upserts_cleared_from_the_change_tracker_are_forgotten()
    {
        await using var context = CreateContext();
        var product = new Product { Sku = "A1", Name = "Widget" };
        context.Products.Upsert(product);
        context.ChangeTracker.Clear();
        context.Products.Add(product);

        await context.SaveChangesAsync();

        Assert.Equal("POST", _calls.Single()[0].Method);
    }

    [Fact]
    public async Task Upserting_the_same_external_Id_twice_fails_before_sending()
    {
        await using var context = CreateContext();
        context.Products.UpsertRange([new Product { Sku = "A1", Name = "x" }, new Product { Sku = "A1", Name = "y" }]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("same external Id 'A1'", exception.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Upserting_an_external_Id_that_is_already_tracked_fails_before_sending()
    {
        await using var context = CreateContext();
        context.Products.Attach(new Product { Id = "01t1", Sku = "A1", Name = "Loaded" });
        context.Products.Upsert(new Product { Sku = "A1", Name = "New" });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("already tracked", exception.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public void Upsert_requires_an_external_Id()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<InvalidOperationException>(() => context.Accounts.Upsert(new Account { Name = "Acme" }));
        Assert.Contains("IsSalesforceExternalId()", exception.Message);
    }

    [Fact]
    public async Task Upsert_with_a_null_external_Id_fails_clearly()
    {
        await using var context = CreateContext();
        context.Products.Upsert(new Product { Name = "No SKU" });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Contains("external Id 'Sku' is null", exception.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Update_sends_changed_fields_with_If_Unmodified_Since_and_refreshes_the_token()
    {
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();
        account.Name = "Acme Corp";

        Assert.Equal(1, await context.SaveChangesAsync());

        var call = Assert.Single(_calls);
        Assert.Equal(("PATCH", "sobjects/Account/001"), (call[0].Method, call[0].Url));
        Assert.Equal(new Dictionary<string, object?> { ["Name"] = "Acme Corp" }, call[0].Body);
        Assert.Equal("Mon, 15 Jan 2024 10:30:00 GMT", call[0].Headers!["If-Unmodified-Since"]);

        // Only fields changed by updates are re-read (CreatedDate is set once, on insert).
        Assert.Equal(("GET", "sobjects/Account/001?fields=LastModifiedDate"), (call[1].Method, call[1].Url));
        Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), account.LastModifiedDate);

        // The next save uses the refreshed token.
        account.Phone = "555";
        await context.SaveChangesAsync();
        Assert.Equal("Thu, 01 Feb 2024 08:00:00 GMT", _calls[1][0].Headers!["If-Unmodified-Since"]);
    }

    [Fact]
    public async Task Delete_is_guarded_by_a_conditional_empty_update()
    {
        await using var context = CreateContext();
        context.Accounts.Remove(await context.Accounts.SingleAsync());

        context.SaveChanges();

        // Salesforce fails DELETE with conditional headers (500), so an empty PATCH carries the condition: a changed
        // record fails it with 412, and allOrNone rolls the delete back.
        var (guard, delete) = (_calls.Single()[0], _calls.Single()[1]);
        Assert.Equal(("PATCH", "sobjects/Account/001"), (guard.Method, guard.Url));
        Assert.Empty((Dictionary<string, object?>)guard.Body!);
        Assert.Equal("Mon, 15 Jan 2024 10:30:00 GMT", guard.Headers!["If-Unmodified-Since"]);
        Assert.Equal(("DELETE", "sobjects/Account/001", null), (delete.Method, delete.Url, delete.Headers));
    }

    [Fact]
    public async Task Delete_guards_precede_all_deletes_of_a_request()
    {
        await using var context = CreateContext();
        var accounts = new[] { "001", "002" }.Select(id => new Account { Id = id, Name = id, LastModifiedDate = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc) }).ToList();
        context.Accounts.AttachRange(accounts);
        context.Accounts.RemoveRange(accounts);

        await context.SaveChangesAsync();

        // Verified against an org: guard, delete, guard, delete fails the second delete with ENTITY_IS_DELETED.
        Assert.Equal(["PATCH", "PATCH", "DELETE", "DELETE"], _calls.Single().Select(r => r.Method));
    }

    [Fact]
    public async Task A_failed_delete_guard_is_a_concurrency_failure()
    {
        _respond = request => request.ReferenceId.EndsWith("_check")
            ? Failure(request, 412, "ENTITY_FAILED_IFLASTMODIFIED_ON_UPDATE", "modified")
            : Failure(request, 400, "PROCESSING_HALTED", "rolled back");
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();
        context.Accounts.Remove(account);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Same(account, exception.Entries.Single().Entity);
    }

    [Fact]
    public async Task Entities_without_concurrency_token_send_no_condition()
    {
        await using var context = CreateContext();
        var invoice = new Invoice { Id = "a01", Amount = 1m };
        context.Invoices.Attach(invoice);
        invoice.Amount = 2m;

        await context.SaveChangesAsync();

        var request = _calls.Single().Single();
        Assert.Null(request.Headers);
        Assert.Equal(new Dictionary<string, object?> { ["Amount__c"] = 2m }, request.Body);
    }

    [Fact]
    public async Task All_changes_are_sent_in_one_request()
    {
        await using var context = CreateContext();
        var existing = await context.Accounts.SingleAsync();
        existing.Name = "Renamed";
        context.Accounts.Add(new Account { Name = "New" });
        context.Invoices.Add(new Invoice { Amount = 1m });

        Assert.Equal(3, await context.SaveChangesAsync());

        Assert.Single(_calls);
        Assert.DoesNotContain(_logs, l => l.Contains("SaveSpansMultipleRequests"));
    }

    [Fact]
    public async Task Large_saves_are_split_into_25_operation_requests_with_a_warning()
    {
        await using var context = CreateContext();
        for (var i = 0; i < 30; i++)
        {
            // Invoices have no store-generated fields, so each change is a single subrequest.
            context.Invoices.Add(new Invoice { Amount = i });
        }

        Assert.Equal(30, await context.SaveChangesAsync());

        Assert.Equal([25, 5], _calls.Select(c => c.Count));
        Assert.Contains(_logs, l => l.Contains("SaveSpansMultipleRequests") && l.Contains("30 changes in 2"));
    }

    [Fact]
    public async Task With_composite_graph_a_large_save_is_one_all_or_nothing_graph()
    {
        await using var context = CreateContext(graph: true);
        context.Invoices.AddRange(Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }));

        Assert.Equal(30, await context.SaveChangesAsync());

        Assert.Equal(30, _graphs.Single().Count);
        Assert.Empty(_calls);
        Assert.DoesNotContain(_logs, l => l.Contains("SaveSpansMultipleRequests"));
    }

    [Fact]
    public async Task With_composite_graph_small_saves_still_use_one_composite_request()
    {
        await using var context = CreateContext(graph: true);
        context.Invoices.Add(new Invoice { Amount = 1 });

        await context.SaveChangesAsync();

        Assert.Single(_calls);
        Assert.Empty(_graphs);
    }

    [Fact]
    public async Task With_composite_graph_store_generated_values_are_read_after_commit()
    {
        await using var context = CreateContext(graph: true);
        var accounts = Enumerable.Range(0, 20).Select(i => new Account { Name = "A" + i }).ToList();
        context.Accounts.AddRange(accounts);

        await context.SaveChangesAsync();

        // The graph holds only the 20 inserts; the read-backs follow in one retrieve call.
        Assert.Equal(20, _graphs.Single().Count);
        Assert.All(_graphs.Single(), r => Assert.Equal("POST", r.Method));
        Assert.Empty(_calls);
        var (objectName, ids, fields) = Assert.Single(_retrieves);
        Assert.Equal("Account", objectName);
        Assert.Equal(accounts.Select(a => a.Id), ids);
        Assert.Equal(["CreatedDate", "LastModifiedDate"], fields);

        Assert.All(accounts, a => Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), a.LastModifiedDate));
        Assert.All(accounts, a => Assert.Equal(EntityState.Unchanged, context.Entry(a).State));
    }

    [Fact]
    public async Task A_failed_graph_saves_nothing()
    {
        _respond = request => request.Body is Dictionary<string, object?> body && (decimal)body["Amount__c"]! == 29m
            ? Failure(request, 400, "FIELD_CUSTOM_VALIDATION_EXCEPTION", "Amount too high")
            : Failure(request, 400, "PROCESSING_HALTED", "rolled back");

        await using var context = CreateContext(graph: true);
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }).ToList();
        context.Invoices.AddRange(invoices);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("FIELD_CUSTOM_VALIDATION_EXCEPTION", exception.Message);
        Assert.DoesNotContain("earlier change", exception.Message);
        Assert.All(invoices, i => Assert.Equal(EntityState.Added, context.Entry(i).State));
    }

    [Fact]
    public async Task A_network_error_reading_back_after_a_graph_does_not_fail_the_save()
    {
        await using var context = CreateContext(graph: true);
        _client.RetrieveRecordsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JsonElement>>(_ => throw new HttpRequestException("connection reset"));

        var accounts = Enumerable.Range(0, 20).Select(i => new Account { Name = "A" + i }).ToList();
        context.Accounts.AddRange(accounts);

        // The graph committed: the inserts must not stay Added, or saving again would duplicate them.
        Assert.Equal(20, await context.SaveChangesAsync());
        Assert.All(accounts, a => Assert.Equal(EntityState.Unchanged, context.Entry(a).State));
    }

    [Fact]
    public async Task A_failed_read_back_after_a_graph_does_not_fail_the_save()
    {
        _client.RetrieveRecordsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<JsonElement>>(_ => throw new SalesforceApiException(HttpStatusCode.NotFound, [new SalesforceError("NOT_FOUND", "gone")], null));

        await using var context = CreateContext(graph: true);
        var accounts = Enumerable.Range(0, 20).Select(i => new Account { Name = "A" + i }).ToList();
        context.Accounts.AddRange(accounts);

        Assert.Equal(20, await context.SaveChangesAsync());
        Assert.All(accounts, a => Assert.StartsWith("001NEW", a.Id));
    }

    [Fact]
    public async Task By_default_a_large_save_that_fits_one_graph_is_one_all_or_nothing_graph()
    {
        await using var context = CreateContext(graph: null, collections: true);
        var accounts = Enumerable.Range(0, 250).Select(i => new Account { Name = "A" + i }).ToList();
        context.Accounts.AddRange(accounts);

        Assert.Equal(250, await context.SaveChangesAsync());

        Assert.Equal(250, _graphs.Single().Count);
        Assert.Empty(_calls);
        Assert.Empty(_collections);
        Assert.DoesNotContain(_logs, l => l.Contains("SaveSpansMultipleRequests"));
        Assert.All(accounts, a => Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), a.LastModifiedDate));
    }

    [Fact]
    public async Task By_default_a_save_larger_than_one_graph_uses_sObject_Collections()
    {
        await using var context = CreateContext(graph: null, collections: true);
        context.Invoices.AddRange(Enumerable.Range(0, 600).Select(i => new Invoice { Amount = i }));

        Assert.Equal(600, await context.SaveChangesAsync());

        Assert.Empty(_graphs);
        Assert.Equal([200, 200, 200], _collections.Select(c => c.Records.Count));
    }

    [Fact]
    public async Task By_default_small_saves_stay_one_composite_request()
    {
        await using var context = CreateContext(graph: null, collections: true);
        context.Invoices.AddRange(Enumerable.Range(0, 20).Select(i => new Invoice { Amount = i }));

        await context.SaveChangesAsync();

        Assert.Single(_calls);
        Assert.Empty(_graphs);
    }

    [Fact]
    public void The_use_of_graphs_can_be_set_back_to_the_default()
    {
        SalesforceCompositeGraphUsage Usage(Action<Infrastructure.SalesforceDbContextOptionsBuilder> configure)
            => new DbContextOptionsBuilder().UseSalesforce(_client, configure).Options
                .FindExtension<Infrastructure.Internal.SalesforceOptionsExtension>()!.CompositeGraphUsage;

        Assert.Equal(SalesforceCompositeGraphUsage.WhenSaveFits, Usage(_ => { }));
        Assert.Equal(SalesforceCompositeGraphUsage.Never, Usage(o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Never).UseSObjectCollections()));
        Assert.Equal(SalesforceCompositeGraphUsage.WhenSaveFits, Usage(o => o.UseCompositeGraphs(SalesforceCompositeGraphUsage.Always).UseCompositeGraphs(SalesforceCompositeGraphUsage.WhenSaveFits)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Usage(o => o.UseCompositeGraphs((SalesforceCompositeGraphUsage)3)));
    }

    private TreeContext CreateTreeContext(bool? graph = null, string apiVersion = "67.0")
    {
        // The client's mocks.
        CreateContext().Dispose();
        return new TreeContext(new DbContextOptionsBuilder<TreeContext>()
            .UseSalesforce(_client, o =>
            {
                if (graph is { } useGraph)
                {
                    o.UseCompositeGraphs(useGraph ? SalesforceCompositeGraphUsage.Always : SalesforceCompositeGraphUsage.Never);
                }
            })
            .UseApplicationServiceProvider(new ServiceCollection()
                .Configure<Sussman.Salesforce.Configuration.SalesforceConfig>(c => c.ApiVersion = apiVersion)
                .BuildServiceProvider())
            .Options);
    }

    private static List<Node> Chain(int length)
    {
        var nodes = new List<Node>();
        for (var i = 0; i < length; i++)
        {
            nodes.Add(new Node { Name = "N" + i, Parent = i == 0 ? null : nodes[i - 1] });
        }

        return nodes;
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    public async Task By_default_a_graph_holds_chains_of_up_to_15_new_records(int length, bool graph)
    {
        await using var context = CreateTreeContext();
        context.Nodes.AddRange(Chain(length));
        context.Nodes.AddRange(Enumerable.Range(0, 20).Select(i => new Node { Name = "Leaf" + i }));

        Assert.Equal(length + 20, await context.SaveChangesAsync());

        // Deeper chains are inserted level by level through collections instead.
        Assert.Equal(graph ? 1 : 0, _graphs.Count);
        Assert.Equal(graph ? 0 : length, _collections.Count);
    }

    [Fact]
    public async Task Asked_for_graphs_a_chain_deeper_than_a_graph_takes_fails_before_sending_anything()
    {
        await using var context = CreateTreeContext(graph: true);
        context.Nodes.AddRange(Chain(16));
        context.Nodes.AddRange(Enumerable.Range(0, 20).Select(i => new Node { Name = "Leaf" + i }));

        Assert.Contains("more than 15 deep", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync())).Message);
        Assert.Empty(_graphs);
        Assert.Empty(_collections);
    }

    [Fact]
    public async Task By_default_binary_content_is_not_sent_in_a_graph()
    {
        await using var context = CreateTreeContext();
        context.Documents.AddRange(Enumerable.Range(0, 30).Select(i => new Document { Title = "D" + i, Body = [1, 2, 3] }));

        await context.SaveChangesAsync();

        Assert.Empty(_graphs);
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task By_default_API_versions_before_50_use_no_graphs()
    {
        await using var context = CreateTreeContext(apiVersion: "49.0");
        context.Nodes.AddRange(Enumerable.Range(0, 30).Select(i => new Node { Name = "N" + i }));

        await context.SaveChangesAsync();

        Assert.Empty(_graphs);
        Assert.Single(_collections);
    }

    [Fact]
    public async Task Large_saves_use_sObject_Collections_200_records_per_request()
    {
        await using var context = CreateContext(collections: true);
        var invoices = Enumerable.Range(0, 250).Select(i => new Invoice { Amount = i }).ToList();
        context.Invoices.AddRange(invoices);

        Assert.Equal(250, await context.SaveChangesAsync());

        Assert.Equal([("create", 200), ("create", 50)], _collections.Select(c => (c.Kind, c.Records.Count)));
        Assert.Empty(_calls);
        Assert.Equal(250, invoices.Select(i => i.Id).Distinct().Count());
        Assert.All(invoices, i => Assert.Equal(EntityState.Unchanged, context.Entry(i).State));
        Assert.Equal(7m, ((SalesforceNewRecord)_collections[0].Records[7]).Fields["Amount__c"]);
        Assert.Contains(_logs, l => l.Contains("SaveSpansMultipleRequests") && l.Contains("250 changes in 2"));
    }

    [Fact]
    public async Task With_sObject_Collections_parents_are_created_before_children_and_values_read_back()
    {
        await using var context = CreateContext(collections: true);
        var accounts = Enumerable.Range(0, 15).Select(i => new Account { Name = "A" + i }).ToList();
        var contacts = accounts.Select(a => new Contact { LastName = "C", Account = a }).ToList();
        context.Contacts.AddRange(contacts);

        Assert.Equal(30, await context.SaveChangesAsync());

        Assert.Equal(["Account", "Contact"], _collections.Select(c => ((SalesforceNewRecord)c.Records[0]).ObjectName));
        Assert.Equal(accounts.Select(a => (object?)a.Id), _collections[1].Records.Select(r => ((SalesforceNewRecord)r).Fields["AccountId"]));
        Assert.All(contacts, c => Assert.Equal(c.Account!.Id, c.AccountId));

        // Accounts' store-generated values in one read; contacts have none.
        var (objectName, ids, _) = Assert.Single(_retrieves);
        Assert.Equal("Account", objectName);
        Assert.Equal(15, ids.Count);
        Assert.All(accounts, a => Assert.Equal(new DateTime(2024, 2, 1, 8, 0, 0, DateTimeKind.Utc), a.LastModifiedDate));
    }

    [Fact]
    public async Task With_sObject_Collections_concurrency_checked_changes_still_use_composite()
    {
        await using var context = CreateContext(collections: true);
        var account = await context.Accounts.SingleAsync();
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Id = "a0X" + i, Amount = i }).ToList();
        context.Invoices.AttachRange(invoices);

        account.Phone = "555";
        invoices.ForEach(i => i.Amount += 1);
        context.Invoices.Remove(invoices[0]);

        await context.SaveChangesAsync();

        // Updates of invoices (no concurrency token) go 200 at a time, the account's (checked) through composite.
        Assert.Equal([("update", 29), ("delete", 1)], _collections.Select(c => (c.Kind, c.Records.Count)));
        var patch = _calls.Single()[0];
        Assert.Equal(("PATCH", "sobjects/Account/001"), (patch.Method, patch.Url));
        Assert.NotNull(patch.Headers?["If-Unmodified-Since"]);
    }

    [Fact]
    public async Task By_default_a_large_save_checked_for_concurrency_is_not_a_graph()
    {
        // Salesforce doesn't take conditional requests in a graph: planned as without graphs.
        await using var context = CreateContext(graph: null, collections: true);
        var account = await context.Accounts.SingleAsync();
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Id = "a0X" + i, Amount = i }).ToList();
        context.Invoices.AttachRange(invoices);
        account.Phone = "555";
        invoices.ForEach(i => i.Amount += 1);

        await context.SaveChangesAsync();

        Assert.Empty(_graphs);
        Assert.Equal([("update", 30)], _collections.Select(c => (c.Kind, c.Records.Count)));
        Assert.NotNull(_calls.Single()[0].Headers?["If-Unmodified-Since"]);
    }

    [Fact]
    public async Task Asked_for_graphs_a_large_save_checked_for_concurrency_fails_before_sending_anything()
    {
        await using var context = CreateContext(graph: true);
        var account = await context.Accounts.SingleAsync();
        _calls.Clear();
        context.Invoices.AddRange(Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }));
        account.Phone = "555";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("Nothing was saved", error.Message);
        Assert.Contains("'Account' being modified", error.Message);
        Assert.Empty(_graphs);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Asked_for_graphs_a_replaced_record_is_named_as_replaced()
    {
        await using var context = CreateContext(graph: true);
        var account = await context.Accounts.SingleAsync();
        _calls.Clear();
        context.Remove(account);
        context.Add(new Account { Id = account.Id, Name = "Replacement" });
        context.Invoices.AddRange(Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }));

        Assert.Contains("'Account' being replaced", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync())).Message);
    }

    [Fact]
    public async Task With_sObject_Collections_a_failed_request_reports_its_cause_and_keeps_earlier_ones()
    {
        await using var context = CreateContext(collections: true);
        var requests = 0;
        _client.When(c => c.CreateRecordsAsync(Arg.Any<IReadOnlyList<SalesforceNewRecord>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(_ => requests++);
        _respondRecord = record => requests == 2 && ((SalesforceNewRecord)record).Fields["Amount__c"] is 210m
            ? new SalesforceRecordResult(null, false, [new SalesforceError("FIELD_CUSTOM_VALIDATION_EXCEPTION", "Amount too high")])
            : requests == 2
                ? new SalesforceRecordResult(null, false, [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "rolled back")])
                : new SalesforceRecordResult(null, true, []);

        var invoices = Enumerable.Range(0, 250).Select(i => new Invoice { Amount = i }).ToList();
        context.Invoices.AddRange(invoices);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("FIELD_CUSTOM_VALIDATION_EXCEPTION", exception.Message);
        Assert.Contains("200 earlier change(s) in this SaveChanges call were saved by an earlier request", exception.Message);
        Assert.Same(invoices[210], exception.Entries.Single().Entity);
        Assert.All(invoices.Take(200), i => Assert.Equal(EntityState.Unchanged, context.Entry(i).State));
        Assert.All(invoices.Skip(200), i => Assert.Equal(EntityState.Added, context.Entry(i).State));
    }

    [Fact]
    public async Task With_sObject_Collections_deleting_a_deleted_record_is_a_concurrency_failure()
    {
        await using var context = CreateContext(collections: true);
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Id = "a0X" + i, Amount = i }).ToList();
        context.Invoices.AttachRange(invoices);
        context.Invoices.RemoveRange(invoices);
        _respondRecord = record => record is "a0X3"
            ? new SalesforceRecordResult(null, false, [new SalesforceError("ENTITY_IS_DELETED", "entity is deleted")])
            : new SalesforceRecordResult(null, false, [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "rolled back")]);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Same(invoices[3], exception.Entries.Single().Entity);
    }

    [Fact]
    public async Task With_sObject_Collections_deleting_a_missing_record_is_a_concurrency_failure()
    {
        await using var context = CreateContext(collections: true);
        var invoices = Enumerable.Range(0, 30).Select(i => new Invoice { Id = "a0X" + i, Amount = i }).ToList();
        context.Invoices.AttachRange(invoices);
        context.Invoices.RemoveRange(invoices);
        _respondRecord = record => record is "a0X5"
            ? new SalesforceRecordResult(null, false, [new SalesforceError("INVALID_CROSS_REFERENCE_KEY", "invalid cross reference id")])
            : new SalesforceRecordResult(null, false, [new SalesforceError("ALL_OR_NONE_OPERATION_ROLLED_BACK", "rolled back")]);

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Same(invoices[5], exception.Entries.Single().Entity);
    }

    [Fact]
    public async Task An_operation_and_its_refresh_stay_in_the_same_request()
    {
        await using var context = CreateContext();
        for (var i = 0; i < 13; i++)
        {
            context.Accounts.Add(new Account { Name = "A" + i });
        }

        await context.SaveChangesAsync();

        // 13 inserts x (POST + GET) = 26 subrequests: 12 operations (24) fit in the first request.
        Assert.Equal([24, 2], _calls.Select(c => c.Count));
    }

    [Fact]
    public async Task Failure_reports_the_cause_not_the_rolled_back_operations()
    {
        _respond = request => request.Body is Dictionary<string, object?> body && body.GetValueOrDefault("Name") == null
            ? Failure(request, 400, "REQUIRED_FIELD_MISSING", "Required fields are missing: [Name]")
            : Failure(request, 400, "PROCESSING_HALTED", "The transaction was rolled back since another operation in the same transaction failed.");

        await using var context = CreateContext();
        context.Accounts.Add(new Account { Name = "Valid" });
        var invalid = new Account();
        context.Accounts.Add(invalid);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("REQUIRED_FIELD_MISSING", exception.Message);
        Assert.Contains("No changes were saved", exception.Message);
        Assert.Same(invalid, exception.Entries.Single().Entity);
        Assert.Equal("REQUIRED_FIELD_MISSING", Assert.IsType<SalesforceApiException>(exception.InnerException).ErrorCode);

        // Never an empty body: Salesforce fails the whole composite request with JSON_PARSER_ERROR for {}.
        Assert.Equal(new Dictionary<string, object?> { ["Name"] = null }, (Dictionary<string, object?>)_calls.Single()[2].Body!);
    }

    [Fact]
    public async Task Modified_since_loaded_throws_DbUpdateConcurrencyException()
    {
        _respond = request => request.Method == "PATCH"
            ? Response(request, 412, """[{"errorCode":"PRECONDITION_FAILED","message":"The requested entity has been modified."}]""")
            : Failure(request, 400, "PROCESSING_HALTED");

        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();
        account.Name = "Mine";

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());

        Assert.Contains("was modified in Salesforce after it was loaded", exception.Message);
        Assert.Same(account, exception.Entries.Single().Entity);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("replace")]
    public async Task Entity_attached_without_its_concurrency_token_fails_before_sending(string change)
    {
        // Seen against an org: If-Unmodified-Since of year 1 fails every such save with 412, reported as a conflict.
        await using var context = CreateContext();
        var stub = new Account { Id = "001000000000001AAA" };
        switch (change)
        {
            case "update":
                context.Accounts.Attach(stub);
                stub.Name = "Renamed";
                break;
            case "delete":
                context.Accounts.Remove(stub);
                break;
            default:
                context.Accounts.Remove(stub);
                context.Accounts.Add(new Account { Id = stub.Id, Name = "Replacement" });
                break;
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());

        Assert.Contains("Nothing was saved", exception.Message);
        Assert.Contains("'Account.LastModifiedDate'", exception.Message);
        Assert.Contains("IsConcurrencyToken(false)", exception.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Entity_attached_with_its_concurrency_token_is_checked()
    {
        await using var context = CreateContext();
        var stub = new Account { Id = "001000000000001AAA", LastModifiedDate = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc) };
        context.Accounts.Attach(stub);
        stub.Name = "Renamed";

        await context.SaveChangesAsync();

        var patch = _calls.Single().First(r => r.Method == "PATCH");
        Assert.Equal("Mon, 15 Jan 2024 10:30:00 GMT", patch.Headers!["If-Unmodified-Since"]);
    }

    [Fact]
    public async Task Deleted_by_someone_else_throws_DbUpdateConcurrencyException()
    {
        _respond = request => Failure(request, 404, "ENTITY_IS_DELETED", "entity is deleted");

        await using var context = CreateContext();
        context.Accounts.Remove(await context.Accounts.SingleAsync());

        var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        Assert.Contains("no longer exists", exception.Message);
    }

    [Fact]
    public async Task Saving_a_field_the_org_doesn_t_have_points_to_the_mapping()
    {
        _respond = request => Failure(request, 400, "INVALID_FIELD", "No such column 'Amount__c' on sobject of type Invoice__c");
        await using var context = CreateContext();
        context.Invoices.Add(new Invoice { Amount = 1 });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("No such column 'Amount__c'", exception.Message);
        Assert.Contains("ValidateSalesforceModelAsync()", exception.Message);
    }

    [Fact]
    public async Task A_collection_save_naming_a_field_the_org_doesn_t_have_points_to_the_mapping()
    {
        await using var context = CreateContext(collections: true);
        _client.CreateRecordsAsync(Arg.Any<IReadOnlyList<SalesforceNewRecord>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SalesforceApiException(HttpStatusCode.BadRequest, [new SalesforceError("INVALID_FIELD", "No such column 'Amount__c'")], null));
        context.Invoices.AddRange(Enumerable.Range(0, 30).Select(i => new Invoice { Amount = i }));

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Contains("ValidateSalesforceModelAsync()", exception.Message);
    }

    [Fact]
    public async Task Request_level_errors_surface_as_DbUpdateException()
    {
        _client.ExecuteCompositeAsync(Arg.Any<IReadOnlyList<SalesforceCompositeSubrequest>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SalesforceApiException(HttpStatusCode.Forbidden,
                [new SalesforceError("REQUEST_LIMIT_EXCEEDED", "TotalRequests Limit exceeded.")], null));

        await using var context = CreateContext();
        context.Accounts.Add(new Account { Name = "A" });

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains("REQUEST_LIMIT_EXCEEDED", exception.Message);
    }

    [Fact]
    public async Task Unchanged_modifications_send_nothing()
    {
        await using var context = CreateContext();
        var account = await context.Accounts.SingleAsync();
        account.Name = "Acme";

        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Saves_are_logged_without_ids_unless_sensitive_logging_is_enabled()
    {
        await using (var context = CreateContext())
        {
            var account = await context.Accounts.SingleAsync();
            account.Name = "X";
            await context.SaveChangesAsync();
        }

        var log = Assert.Single(_logs, l => l.Contains("SalesforceEventId.ExecutedSave"));
        Assert.Contains("UPDATE Account (Name)", log);
        // The record's Id (not "001" anywhere: the duration can read "(1,001ms)").
        Assert.DoesNotContain("Account/001", log);

        _logs.Clear();
        await using (var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>()
                         .UseSalesforce(_client)
                         .EnableSensitiveDataLogging()
                         .LogTo(_logs.Add, Microsoft.Extensions.Logging.LogLevel.Information)
                         .Options))
        {
            var account = await context.Accounts.SingleAsync();
            account.Name = "Y";
            await context.SaveChangesAsync();
        }

        Assert.Contains(_logs, l => l.Contains("UPDATE Account/001 (Name)"));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();
        public DbSet<Invoice> Invoices => Set<Invoice>();
        public DbSet<Product> Products => Set<Product>();
        public DbSet<Contact> Contacts => Set<Contact>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // CreatedDate and LastModifiedDate are store-generated by convention.
            modelBuilder.Entity<Account>().Property(a => a.LastModifiedDate).IsConcurrencyToken();

            modelBuilder.Entity<Product>(b =>
            {
                b.ToSalesforceObject("Product2");
                b.Property(p => p.Sku).HasSalesforceFieldName("Sku__c").IsSalesforceExternalId();
            });

            modelBuilder.Entity<Invoice>(b =>
            {
                b.ToSalesforceObject("Invoice__c");
                b.Property(i => i.Amount).HasSalesforceFieldName("Amount__c");
                b.Property(i => i.DueDate).HasSalesforceFieldName("Due_Date__c");
                b.Property(i => i.OwnerName).HasSalesforceFieldName("Owner.Name");
                b.Property(i => i.Status).HasSalesforceFieldName("Status__c");
                b.Property(i => i.DueTime).HasSalesforceFieldName("Due_Time__c");
            });
        }
    }

    private class TreeContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Node> Nodes => Set<Node>();
        public DbSet<Document> Documents => Set<Document>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Node>(b =>
            {
                b.ToSalesforceObject("Node__c");
                b.Property(n => n.Name).HasSalesforceFieldName("Name");
                b.HasOne(n => n.Parent).WithMany().HasForeignKey(n => n.ParentId);
                b.Property(n => n.ParentId).HasSalesforceFieldName("Parent__c");
            });
            modelBuilder.Entity<Document>().ToSalesforceObject("Document__c");
        }
    }

    private class Node
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? ParentId { get; set; }
        public Node? Parent { get; set; }
    }

    private class Document
    {
        public string Id { get; set; } = null!;
        public string? Title { get; set; }
        public byte[]? Body { get; set; }
    }

    private class Contact
    {
        public string Id { get; set; } = null!;
        public string? LastName { get; set; }
        public string? AccountId { get; set; }
        public Account? Account { get; set; }
    }

    private class Account
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public DateTime CreatedDate { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    private class Product
    {
        public string Id { get; set; } = null!;
        public string? Sku { get; set; }
        public string? Name { get; set; }
        public DateTime LastModifiedDate { get; set; }
    }

    private enum InvoiceStatus
    {
        Draft,
        Paid,
        [System.Text.Json.Serialization.JsonStringEnumMemberName("Partially Paid")]
        PartiallyPaid
    }

    private class Invoice
    {
        public string Id { get; set; } = null!;
        public decimal Amount { get; set; }
        public DateOnly? DueDate { get; set; }
        public string? OwnerName { get; set; }
        public InvoiceStatus Status { get; set; }
        public TimeSpan? DueTime { get; set; }
    }
}
