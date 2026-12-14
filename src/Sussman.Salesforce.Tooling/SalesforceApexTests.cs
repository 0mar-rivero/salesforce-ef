using System.Text.Json;

namespace Sussman.Salesforce.Tooling;

/// <summary>Options of an Apex test run.</summary>
public sealed record SalesforceTestRunOptions
{
    /// <summary>The first wait between checks of the run (it doubles, up to ten times this).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for the run before giving up (it keeps running in Salesforce).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Whether to read the code coverage the run's tests reached.</summary>
    public bool IncludeCoverage { get; init; } = true;
}

/// <summary>How an Apex test method ended.</summary>
public enum SalesforceTestOutcome
{
    Pass,
    Fail,
    CompileFail,
    Skip
}

/// <summary>An Apex test method's result.</summary>
/// <param name="ClassName">The test class.</param>
/// <param name="MethodName">The test method.</param>
/// <param name="Outcome">Pass, Fail, CompileFail or Skip.</param>
/// <param name="Message">Why it failed (e.g. the assertion's message).</param>
/// <param name="StackTrace">Where it failed.</param>
/// <param name="RunTime">How long it ran.</param>
public sealed record SalesforceTestResult(
    string ClassName, string MethodName, SalesforceTestOutcome Outcome, string? Message, string? StackTrace, TimeSpan RunTime);

/// <summary>The lines of an Apex class or trigger the run's tests covered.</summary>
public sealed record SalesforceCodeCoverage(string Name, int LinesCovered, int LinesUncovered)
{
    /// <summary>The share of lines covered, from 0 to 100 (100 for a class without lines to cover).</summary>
    public double Percent => LinesCovered + LinesUncovered == 0 ? 100 : 100.0 * LinesCovered / (LinesCovered + LinesUncovered);
}

/// <summary>The outcome of an Apex test run.</summary>
/// <param name="JobId">The run's job (<c>AsyncApexJob</c>), as Setup &gt; Apex Test Execution shows it.</param>
public sealed record SalesforceTestRunResult(string JobId, IReadOnlyList<SalesforceTestResult> Results, IReadOnlyList<SalesforceCodeCoverage> Coverage)
{
    /// <summary>Whether every test passed (or was skipped).</summary>
    public bool Succeeded => Results.All(r => r.Outcome is SalesforceTestOutcome.Pass or SalesforceTestOutcome.Skip);

    /// <summary>The tests that failed or didn't compile.</summary>
    public IReadOnlyList<SalesforceTestResult> Failures => Results.Where(r => r.Outcome is SalesforceTestOutcome.Fail or SalesforceTestOutcome.CompileFail).ToList();
}

/// <summary>Running the org's Apex tests (the Tooling API's <c>runTestsAsynchronous</c>), e.g. in CI against a sandbox.</summary>
public static class SalesforceApexTestExtensions
{
    /// <summary>
    /// Runs the test methods of <paramref name="testClasses"/> and waits for them: each method's outcome (with the failure's
    /// message and stack trace), and the code coverage they reached, e.g.
    /// <c>var run = await tooling.RunTestsAsync(["OrderServiceTest"]); Assert.True(run.Succeeded, ...)</c>.
    /// </summary>
    /// <remarks>Failing tests don't throw: check <see cref="SalesforceTestRunResult.Succeeded"/>. A run past the timeout throws a <see cref="TimeoutException"/>.</remarks>
    public static Task<SalesforceTestRunResult> RunTestsAsync(
        this ISalesforceToolingClient tooling, IReadOnlyList<string> testClasses, SalesforceTestRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(testClasses);
        if (testClasses.Count == 0 || testClasses.Any(c => string.IsNullOrWhiteSpace(c) || !c.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.')))
        {
            throw new ArgumentException("Name one or more Apex test classes (their API names).", nameof(testClasses));
        }

        return RunAsync(tooling, new Dictionary<string, object?> { ["classNames"] = string.Join(",", testClasses) }, options, cancellationToken);
    }

    /// <summary>
    /// Runs the org's local tests (all but managed packages' tests, as a production deployment does) and waits for them.
    /// </summary>
    public static Task<SalesforceTestRunResult> RunLocalTestsAsync(
        this ISalesforceToolingClient tooling, SalesforceTestRunOptions? options = null, CancellationToken cancellationToken = default)
        => RunAsync(tooling, new Dictionary<string, object?> { ["testLevel"] = "RunLocalTests" }, options, cancellationToken);

    private static async Task<SalesforceTestRunResult> RunAsync(
        ISalesforceToolingClient tooling, Dictionary<string, object?> request, SalesforceTestRunOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tooling);
        options ??= new SalesforceTestRunOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero, nameof(options));

        var started = await tooling.SendDataAsync(HttpMethod.Post, "tooling/runTestsAsynchronous", request, cancellationToken).ConfigureAwait(false);
        var jobId = started is { ValueKind: JsonValueKind.String } id && id.GetString() is { Length: 15 or 18 } value && value.All(char.IsAsciiLetterOrDigit)
            ? value
            : throw new InvalidOperationException($"Salesforce didn't return the test run's job: {started?.GetRawText()}");

        // Done when every queued class is: completed, failed (didn't compile) or aborted.
        var deadline = DateTimeOffset.UtcNow + options.Timeout;
        var wait = options.PollInterval;
        while (true)
        {
            var queue = await tooling.QueryAsync($"SELECT Status, ExtendedStatus FROM ApexTestQueueItem WHERE ParentJobId = '{jobId}'", cancellationToken).ConfigureAwait(false);
            if (queue.Count > 0 && queue.All(q => Text(q, "Status") is "Completed" or "Failed" or "Aborted"))
            {
                break;
            }

            if (DateTimeOffset.UtcNow + wait > deadline)
            {
                throw new TimeoutException($"Apex test run {jobId} didn't finish in {options.Timeout} (it keeps running: see Setup > Apex Test Execution).");
            }

            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, options.PollInterval.Ticks * 10));
        }

        var rows = await tooling.QueryAsync(
            $"SELECT ApexClassId, ApexClass.Name, MethodName, Outcome, Message, StackTrace, RunTime FROM ApexTestResult WHERE AsyncApexJobId = '{jobId}' ORDER BY ApexClass.Name, MethodName",
            cancellationToken).ConfigureAwait(false);
        var results = rows.Select(r => new SalesforceTestResult(
                r.TryGetProperty("ApexClass", out var apexClass) && apexClass.ValueKind == JsonValueKind.Object ? Text(apexClass, "Name") ?? "" : "",
                Text(r, "MethodName") ?? "",
                Enum.TryParse<SalesforceTestOutcome>(Text(r, "Outcome"), ignoreCase: true, out var outcome) ? outcome : SalesforceTestOutcome.Fail,
                Text(r, "Message"),
                Text(r, "StackTrace"),
                TimeSpan.FromMilliseconds(r.TryGetProperty("RunTime", out var runTime) && runTime.ValueKind == JsonValueKind.Number ? runTime.GetDouble() : 0)))
            .ToList();

        var coverage = options.IncludeCoverage
            ? await CoverageAsync(tooling, rows.Select(r => Text(r, "ApexClassId")).OfType<string>().Distinct().ToList(), cancellationToken).ConfigureAwait(false)
            : [];
        return new SalesforceTestRunResult(jobId, results, coverage);
    }

    /// <summary>
    /// The lines the test classes' latest runs covered (ApexCodeCoverage: one row per test method and class covered), merged
    /// per class: a line covered by any test is covered.
    /// </summary>
    private static async Task<IReadOnlyList<SalesforceCodeCoverage>> CoverageAsync(ISalesforceToolingClient tooling, List<string> testClassIds, CancellationToken cancellationToken)
    {
        if (testClassIds.Count == 0)
        {
            return [];
        }

        var lines = new Dictionary<string, (HashSet<int> Covered, HashSet<int> Uncovered)>(StringComparer.Ordinal);
        foreach (var chunk in testClassIds.Chunk(100))
        {
            var rows = await tooling.QueryAsync(
                "SELECT ApexClassOrTrigger.Name, Coverage FROM ApexCodeCoverage WHERE ApexTestClassId IN ('" + string.Join("','", chunk) + "')",
                cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (!row.TryGetProperty("ApexClassOrTrigger", out var covered) || covered.ValueKind != JsonValueKind.Object || Text(covered, "Name") is not { } name
                    || !row.TryGetProperty("Coverage", out var coverage) || coverage.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!lines.TryGetValue(name, out var entry))
                {
                    lines[name] = entry = ([], []);
                }

                entry.Covered.UnionWith(Numbers(coverage, "coveredLines"));
                entry.Uncovered.UnionWith(Numbers(coverage, "uncoveredLines"));
            }
        }

        return lines.OrderBy(l => l.Key, StringComparer.Ordinal)
            .Select(l => new SalesforceCodeCoverage(l.Key, l.Value.Covered.Count, l.Value.Uncovered.Count(line => !l.Value.Covered.Contains(line))))
            .ToList();
    }

    private static IEnumerable<int> Numbers(JsonElement element, string name)
        => element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Number).Select(n => n.GetInt32())
            : [];

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
