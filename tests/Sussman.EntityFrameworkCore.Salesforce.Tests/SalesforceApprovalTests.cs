using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>Approvals by entity: submitted, then the pending work item approved or rejected.</summary>
public class SalesforceApprovalTests
{
    private const string OpportunityId = "006000000000001AAA";
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<SalesforceApprovalRequest> _requests = [];
    private string _workitems = "[]";
    private bool _succeeds = true;

    public SalesforceApprovalTests()
    {
        _client.ProcessApprovalsAsync(Arg.Any<IReadOnlyList<SalesforceApprovalRequest>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _requests.AddRange(call.Arg<IReadOnlyList<SalesforceApprovalRequest>>());
            return [_succeeds
                ? new SalesforceApprovalResult
                {
                    IsSuccess = true,
                    EntityId = OpportunityId,
                    InstanceId = "04g000000000001AAA",
                    InstanceStatus = "Pending",
                    NewWorkitemIds = [],
                    ActorIds = [],
                    Errors = []
                }
                : new SalesforceApprovalResult
                {
                    IsSuccess = false,
                    EntityId = OpportunityId,
                    InstanceId = null,
                    InstanceStatus = null,
                    NewWorkitemIds = [],
                    ActorIds = [],
                    Errors = [new Sussman.Salesforce.SalesforceError("INVALID_OPERATION", "Not yours")]
                }];
        });
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => JsonSerializer.Deserialize<SalesforceQueryResult>($$"""{"totalSize":1,"done":true,"records":{{_workitems}}}""")!);
    }

    private CrmContext CreateContext() => new(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(_client).Options);

    [Fact]
    public async Task A_record_is_submitted_then_approved()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId, Name = "Big deal" };
        context.Attach(opportunity);

        await context.SubmitForApprovalAsync(opportunity, "Discount over 20%", process: "Discounts", skipEntryCriteria: true);
        _workitems = """[{"Id":"04i000000000001AAA","ActorId":"005000000000001AAA","CreatedDate":"2026-12-14T10:00:00.000+0000"}]""";
        await context.ApproveAsync(opportunity, "OK");
        await context.RejectAsync(opportunity);

        Assert.Equal(
        [
            new SalesforceApprovalRequest
            {
                Action = SalesforceApprovalAction.Submit, ContextId = OpportunityId, Comments = "Discount over 20%",
                ProcessDefinitionNameOrId = "Discounts", SkipEntryCriteria = true
            },
            new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Approve, ContextId = "04i000000000001AAA", Comments = "OK" },
            new SalesforceApprovalRequest { Action = SalesforceApprovalAction.Reject, ContextId = "04i000000000001AAA" }
        ], _requests);
        await _client.Received().ExecuteSoqlAsync(
            $"SELECT Id, ActorId, CreatedDate FROM ProcessInstanceWorkitem WHERE ProcessInstance.TargetObjectId = '{OpportunityId}' AND ProcessInstance.Status = 'Pending' ORDER BY CreatedDate, Id",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_next_approvers_are_passed_on()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId };
        context.Attach(opportunity);

        await context.SubmitForApprovalAsync(opportunity, nextApproverIds: ["005000000000002AAA"]);
        await context.ApproveAsync(opportunity, nextApproverIds: ["005000000000003AAA"], workitemId: "04i000000000001AAA");

        Assert.Equal([["005000000000002AAA"], ["005000000000003AAA"]], _requests.Select(r => r.NextApproverIds));
    }

    [Fact]
    public async Task Records_without_a_pending_approval_or_an_Id_fail_clearly()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId };
        context.Attach(opportunity);

        Assert.Contains("has no pending approval to be approved", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.ApproveAsync(opportunity))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.SubmitForApprovalAsync(opportunity, skipEntryCriteria: true));
        await Assert.ThrowsAsync<ArgumentException>(() => context.SubmitForApprovalAsync(opportunity, process: " ", skipEntryCriteria: true));

        var unsaved = context.Add(new Opportunity { Name = "New" }).Entity;
        Assert.Contains("call SaveChanges first", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SubmitForApprovalAsync(unsaved))).Message);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task A_step_with_several_approvers_needs_the_work_item()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId };
        context.Attach(opportunity);
        _workitems = """
            [{"Id":"04i000000000001AAA","ActorId":"005000000000001AAA","CreatedDate":"2026-12-14T10:00:00.000+0000"},
             {"Id":"04i000000000002AAA","ActorId":"005000000000002AAA","CreatedDate":"2026-12-14T10:00:00.000+0000"}]
            """;

        var pending = await context.GetPendingApprovalsAsync(opportunity);
        var ambiguous = await Assert.ThrowsAsync<InvalidOperationException>(() => context.ApproveAsync(opportunity));
        await context.ApproveAsync(opportunity, workitemId: pending[1].Id);

        Assert.Equal(("005000000000002AAA", new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)), (pending[1].ActorId, pending[1].CreatedDate));
        Assert.Contains("04i000000000002AAA for 005000000000002AAA", ambiguous.Message);
        Assert.Equal("04i000000000002AAA", Assert.Single(_requests).ContextId);
    }

    [Fact]
    public async Task A_refused_request_fails_with_Salesforce_s_error()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId };
        context.Attach(opportunity);
        _succeeds = false;

        var exception = await Assert.ThrowsAsync<Sussman.Salesforce.SalesforceApiException>(() => context.RejectAsync(opportunity, workitemId: "04i000000000001AAA"));
        Assert.Equal(("INVALID_OPERATION", null), (exception.ErrorCode, exception.StatusCode));
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    }

    private class Opportunity
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
    }
}
