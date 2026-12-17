using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// What a differential case queries: the run's accounts, contacts and opportunities, as the provider's queries (filtered by
/// the run's marker) or as LINQ to objects over the rows read from the org (<see cref="SalesforceSemanticsQueryable{T}"/>).
/// </summary>
public sealed record DiffSource(IQueryable<DiffAccount> Accounts, IQueryable<DiffContact> Contacts, IQueryable<DiffOpportunity> Opportunities, string Marker);

/// <summary>
/// One query of the differential catalogue. <see cref="Query"/> runs through the provider against the org and, unless
/// <see cref="Expected"/> is given, as LINQ to objects over the rows read from the org, with the provider's documented
/// text and null semantics (<see cref="SalesforceSemanticsQueryable{T}"/>). It returns a sequence (an
/// <see cref="IQueryable{T}"/>, read synchronously) or a value (<c>Count()</c>, <c>First()</c>, ...).
/// </summary>
public sealed record DiffCase(string Name, Func<DiffSource, object?> Query)
{
    /// <summary>The LINQ to objects result, when the query itself can't give it (an <c>EF.Functions</c> method LINQ to objects lacks).</summary>
    public Func<DiffSource, object?>? Expected { get; init; }

    /// <summary>Whether the order of the rows matters (the query orders them totally: add a tie-breaker such as the name).</summary>
    public bool Ordered { get; init; }

    /// <summary>Whether text in the results is compared ignoring case (a group's key, which Salesforce takes from one of its rows).</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>
    /// A documented difference from LINQ (the org's collation, an approximation): a mismatch is reported, with both
    /// results, but doesn't fail the test.
    /// </summary>
    public string? KnownDifference { get; init; }

    /// <summary>Run through a context with <c>CompareTextOnClient()</c> (text compared on the client, ignoring case).</summary>
    public bool CompareTextOnClient { get; init; }

    /// <summary>Why the provider refuses this query, as documented: it must fail translation, and the test fails if it translates.</summary>
    public string? Refused { get; init; }
}

public enum DiffOutcome
{
    Pass,
    KnownDifference,
    RefusedAsDocumented,
    Mismatch,
    UnexpectedRefusal,
    TranslatesThoughDocumentedRefused,
    Error
}

public sealed record DiffResult(DiffCase Case, DiffOutcome Outcome, string Expected, string Actual, IReadOnlyList<string> Soql)
{
    public bool Failed => Outcome is DiffOutcome.Mismatch or DiffOutcome.UnexpectedRefusal or DiffOutcome.TranslatesThoughDocumentedRefused or DiffOutcome.Error;
}

/// <summary>Runs differential cases and compares their results.</summary>
public static class DifferentialRunner
{
    public static DiffResult Run(DiffCase diffCase, DiffSource provider, DiffSource memory, List<string> soqlLog)
    {
        soqlLog.Clear();
        var (actual, actualError) = Evaluate(() => diffCase.Query(provider));
        var soql = soqlLog.ToList();
        var (expected, expectedError) = Evaluate(() => (diffCase.Expected ?? diffCase.Query)(memory));

        // A refusal is EF Core's translation failure; anything else the provider throws is an error (or, when LINQ throws
        // the same exception, as First of no rows does, a match).
        var refused = actualError is InvalidOperationException e && e.Message.Contains("could not be translated");
        string Show(object? value, Exception? error) => error != null
            ? $"throws {error.GetType().Name}: {FirstLine(error.Message)}"
            : Format(value, !diffCase.Ordered, memory.Marker, diffCase.IgnoreCase);

        var expectedText = Show(expected, expectedError);
        var actualText = Show(actual, actualError);
        DiffOutcome outcome;
        if (refused)
        {
            outcome = diffCase.Refused != null ? DiffOutcome.RefusedAsDocumented : DiffOutcome.UnexpectedRefusal;
            actualText = $"refused: {string.Join(" ", actualError!.Message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}";
        }
        else if (actualError != null && (expectedError?.GetType() != actualError.GetType() || actualError is SalesforceApiException))
        {
            outcome = DiffOutcome.Error;
            actualText = $"throws {actualError}";
        }
        else if (diffCase.Refused != null)
        {
            outcome = DiffOutcome.TranslatesThoughDocumentedRefused;
        }
        else
        {
            if (expectedError != null && actualError == null)
            {
                // Show the whole exception: the expectation itself failed.
                expectedText = $"throws {expectedError}";
            }

            var same = actualError != null
                       || expectedError == null && string.Equals(expectedText, actualText, diffCase.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            outcome = same ? DiffOutcome.Pass : diffCase.KnownDifference != null ? DiffOutcome.KnownDifference : DiffOutcome.Mismatch;
        }

        return new DiffResult(diffCase, outcome, expectedText, actualText, soql);
    }

    private static (object? Value, Exception? Error) Evaluate(Func<object?> query)
    {
        try
        {
            var value = query();
            return (value is IEnumerable sequence and not string ? sequence.Cast<object?>().ToList() : value, null);
        }
        catch (Exception e)
        {
            return (null, e is TargetInvocationException { InnerException: { } inner } ? inner : e);
        }
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    /// <summary>
    /// The result as text: sequences in brackets (sorted when the order doesn't matter, at every level), objects as their
    /// properties (an entity's fields, not its navigations), decimals and doubles to 9 decimal places, the run's marker
    /// shortened to <c>~</c>.
    /// </summary>
    public static string Format(object? value, bool sort, string marker, bool ignoreCase = false)
    {
        var text = new StringBuilder();
        Write(value);
        return text.ToString();

        void Write(object? v)
        {
            switch (v)
            {
                case null:
                    text.Append("null");
                    break;
                case string s:
                    text.Append('"').Append(s.Replace(marker, "~")).Append('"');
                    break;
                case bool b:
                    text.Append(b ? "true" : "false");
                    break;
                case decimal d:
                    text.Append(Math.Round(d, 9).ToString("0.#########", CultureInfo.InvariantCulture));
                    break;
                case double d:
                    text.Append(Math.Round(d, 9).ToString("0.#########", CultureInfo.InvariantCulture));
                    break;
                case float f:
                    text.Append(Math.Round(f, 6).ToString("0.######", CultureInfo.InvariantCulture));
                    break;
                case DateTime dt:
                    text.Append(dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                    break;
                case DateTimeOffset dto:
                    text.Append(dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                    break;
                case DateOnly date:
                    text.Append(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    break;
                case IFormattable f when v.GetType().IsPrimitive || v.GetType().IsEnum:
                    text.Append(f.ToString(null, CultureInfo.InvariantCulture));
                    break;
                case IEnumerable sequence when v.GetType().GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IGrouping<,>)) is { } grouping:
                    text.Append("{Key=");
                    Write(grouping.GetProperty("Key")!.GetValue(v));
                    text.Append(", ");
                    WriteSequence(sequence);
                    text.Append('}');
                    break;
                case IEnumerable sequence:
                    WriteSequence(sequence);
                    break;
                default:
                    var type = v.GetType();
                    var entity = type.Namespace == typeof(DiffAccount).Namespace && !type.IsDefined(typeof(CompilerGeneratedAttribute));
                    text.Append('{');
                    var first = true;
                    foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        // An entity's navigations aren't read with it (and lead back to it in memory).
                        if (entity && (property.PropertyType.Namespace == type.Namespace || property.PropertyType != typeof(string) && property.PropertyType.IsAssignableTo(typeof(IEnumerable))))
                        {
                            continue;
                        }

                        text.Append(first ? "" : ", ").Append(property.Name).Append('=');
                        Write(property.GetValue(v));
                        first = false;
                    }

                    text.Append('}');
                    break;
            }
        }

        void WriteSequence(IEnumerable sequence)
        {
            var items = sequence.Cast<object?>().Select(item => Format(item, sort, marker, ignoreCase));
            text.Append('[').Append(string.Join(", ", sort ? items.Order(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) : items)).Append(']');
        }
    }

    /// <summary>
    /// The results as a report: a summary, then every case that didn't pass (with the SOQL sent and both results) and the
    /// org's result for the known-difference cases that did.
    /// </summary>
    public static string Report(IReadOnlyList<DiffResult> results, TimeSpan elapsed)
    {
        var text = new StringBuilder();
        text.AppendLine($"{results.Count} cases in {elapsed.TotalSeconds:0.0}s: "
                        + string.Join(", ", results.GroupBy(r => r.Outcome).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key}")));
        foreach (var result in results)
        {
            if (result.Outcome == DiffOutcome.Pass && result.Case.KnownDifference == null)
            {
                continue;
            }

            text.AppendLine($"[{result.Outcome}] {result.Case.Name}");
            if (result.Outcome == DiffOutcome.Pass)
            {
                // What the org did where it may differ (its collation), as data.
                text.AppendLine($"    org (as LINQ): {result.Actual}");
                continue;
            }

            if ((result.Case.KnownDifference ?? result.Case.Refused) is { } why)
            {
                text.AppendLine($"    documented: {why}");
            }

            foreach (var soql in result.Soql)
            {
                text.AppendLine($"    SOQL: {soql}");
            }

            text.AppendLine($"    LINQ: {result.Expected}");
            text.AppendLine($"    org:  {result.Actual}");
        }

        return text.ToString();
    }
}
