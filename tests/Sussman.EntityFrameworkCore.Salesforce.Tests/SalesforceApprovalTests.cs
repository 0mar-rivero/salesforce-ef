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

    public SalesforceApprovalTests()
    {
        _client.ProcessApprovalsAsync(Arg.Any<IReadOnlyList<SalesforceApprovalRequest>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _requests.AddRange(call.Arg<IReadOnlyList<SalesforceApprovalRequest>>());
            return [new SalesforceApprovalResult(true, OpportunityId, "04g000000000001AAA", "Pending", [], [], [])];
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
        _workitems = """[{"Id":"04i000000000001AAA"}]""";
        await context.ApproveAsync(opportunity, "OK");
        await context.RejectAsync(opportunity);

        Assert.Equal(
        [
            new SalesforceApprovalRequest(SalesforceApprovalAction.Submit, OpportunityId, "Discount over 20%", null, "Discounts", true),
            new SalesforceApprovalRequest(SalesforceApprovalAction.Approve, "04i000000000001AAA", "OK"),
            new SalesforceApprovalRequest(SalesforceApprovalAction.Reject, "04i000000000001AAA")
        ], _requests);
        await _client.Received().ExecuteSoqlAsync(
            $"SELECT Id FROM ProcessInstanceWorkitem WHERE ProcessInstance.TargetObjectId = '{OpportunityId}' AND ProcessInstance.Status = 'Pending' ORDER BY CreatedDate, Id LIMIT 1",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Records_without_a_pending_approval_or_an_Id_fail_clearly()
    {
        await using var context = CreateContext();
        var opportunity = new Opportunity { Id = OpportunityId };
        context.Attach(opportunity);

        Assert.Contains("has no pending approval to be approved", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.ApproveAsync(opportunity))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => context.SubmitForApprovalAsync(opportunity, skipEntryCriteria: true));

        var unsaved = context.Add(new Opportunity { Name = "New" }).Entity;
        Assert.Contains("call SaveChanges first", (await Assert.ThrowsAsync<InvalidOperationException>(() => context.SubmitForApprovalAsync(unsaved))).Message);
        Assert.Empty(_requests);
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
