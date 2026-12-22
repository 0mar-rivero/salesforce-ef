using System.Text.Json;
using NSubstitute;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

/// <summary>RunTestsAsync: an asynchronous run, its queue polled, its results and merged coverage read (shapes verified against an org).</summary>
public class ApexTestRunTests
{
    private readonly ISalesforceToolingClient _tooling = Substitute.For<ISalesforceToolingClient>();
    private int _polls;

    private static bool Sends(object? body, string key, string value)
        => body is Dictionary<string, object?> fields && fields.TryGetValue(key, out var sent) && (string?)sent == value;

    // Parsed without reflection (the client tests also run with reflection-based JSON off).
    private static IReadOnlyList<JsonElement> Rows(string json) => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    public ApexTestRunTests()
    {
        _tooling.SendDataAsync(HttpMethod.Post, "tooling/runTestsAsynchronous", Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(JsonDocument.Parse("\"707g80000155W8q\"").RootElement);
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestQueueItem")), Arg.Any<CancellationToken>())
            .Returns(_ => ++_polls < 2 ? Rows("""[{"Status":"Processing"}]""") : Rows("""[{"Status":"Completed"}]"""));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestResult")), Arg.Any<CancellationToken>()).Returns(Rows("""
            [{"ApexClassId":"01pT0000000001A","ApexClass":{"Name":"OrderTest"},"MethodName":"fails","Outcome":"Fail","Message":"System.AssertException: Assertion Failed","StackTrace":"Class.OrderTest.fails: line 3","RunTime":47},
             {"ApexClassId":"01pT0000000001A","ApexClass":{"Name":"OrderTest"},"MethodName":"passes","Outcome":"Pass","Message":null,"StackTrace":null,"RunTime":8}]
            """));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexCodeCoverage")), Arg.Any<CancellationToken>()).Returns(Rows("""
            [{"ApexClassOrTrigger":{"Name":"OrderService"},"Coverage":{"coveredLines":[1,2],"uncoveredLines":[3,4]}},
             {"ApexClassOrTrigger":{"Name":"OrderService"},"Coverage":{"coveredLines":[3],"uncoveredLines":[1,2,4]}}]
            """));
    }

    [Fact]
    public async Task A_run_reports_each_method_and_the_coverage_its_tests_reached()
    {
        var run = await _tooling.RunTestsAsync(["OrderTest"], new SalesforceTestRunOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.Equal("707g80000155W8q", run.JobId);
        Assert.False(run.IsSuccess);
        var failure = Assert.Single(run.Failures);
        Assert.Equal(("OrderTest", "fails", "System.AssertException: Assertion Failed"), (failure.ClassName, failure.MethodName, failure.Message));
        Assert.Equal(TimeSpan.FromMilliseconds(8), run.Results.Single(r => r.Outcome == SalesforceTestOutcome.Pass).RunTime);

        // A line any test covered is covered: 1, 2, 3 of 4.
        var coverage = Assert.Single(run.Coverage);
        Assert.Equal(("OrderService", 3, 1, 75.0), (coverage.Name, coverage.LinesCovered, coverage.LinesUncovered, coverage.Percent));
        await _tooling.Received().SendDataAsync(HttpMethod.Post, "tooling/runTestsAsynchronous",
            Arg.Is<object?>(b => Sends(b, "classNames", "OrderTest")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_run_whose_classes_couldn_t_run_hasn_t_succeeded()
    {
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestQueueItem")), Arg.Any<CancellationToken>())
            .Returns(Rows("""[{"ApexClass":{"Name":"OrderTest"},"Status":"Aborted","ExtendedStatus":"Aborted by a user"}]"""));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestResult")), Arg.Any<CancellationToken>()).Returns(Rows("[]"));

        var run = await _tooling.RunTestsAsync(["OrderTest"], new SalesforceTestRunOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

        Assert.False(run.IsSuccess);
        Assert.Equal(["OrderTest: Aborted (Aborted by a user)"], run.Errors);
    }

    [Fact]
    public async Task A_poll_interval_longer_than_the_timeout_still_waits_for_it_and_cancelling_names_the_job()
    {
        // Processing at the first check, done at the second: it waits out the (short) timeout instead of giving up at once.
        var run = await _tooling.RunTestsAsync(["OrderTest"], new SalesforceTestRunOptions { PollInterval = TimeSpan.FromMinutes(1), Timeout = TimeSpan.FromMilliseconds(50) });
        Assert.Equal(2, run.Results.Count);

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestQueueItem")), Arg.Any<CancellationToken>()).Returns(Rows("""[{"Status":"Queued"}]"""));
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _tooling.RunLocalTestsAsync(new SalesforceTestRunOptions { PollInterval = TimeSpan.FromSeconds(5) }, cancel.Token));
        Assert.Contains("707g80000155W8q", cancelled.Message);
    }

    [Fact]
    public async Task Local_tests_run_by_test_level_and_slow_runs_time_out()
    {
        _tooling.QueryAsync(Arg.Is<string>(q => q.Contains("FROM ApexTestQueueItem")), Arg.Any<CancellationToken>()).Returns(Rows("""[{"Status":"Queued"}]"""));

        var timeout = await Assert.ThrowsAsync<SalesforceOperationTimeoutException>(() => _tooling.RunLocalTestsAsync(
            new SalesforceTestRunOptions { PollInterval = TimeSpan.FromMilliseconds(5), Timeout = TimeSpan.FromMilliseconds(30) }));

        Assert.Contains("707g80000155W8q", timeout.Message);
        Assert.Equal("707g80000155W8q", timeout.OperationId);
        await _tooling.Received().SendDataAsync(HttpMethod.Post, "tooling/runTestsAsynchronous",
            Arg.Is<object?>(b => Sends(b, "testLevel", "RunLocalTests")), Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<ArgumentException>(() => _tooling.RunTestsAsync(["Order'Test"]));
        await Assert.ThrowsAsync<ArgumentException>(() => _tooling.RunTestsAsync([]));
    }
}
