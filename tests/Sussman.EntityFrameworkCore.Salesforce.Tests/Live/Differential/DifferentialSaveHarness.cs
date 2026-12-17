using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Sussman.EntityFrameworkCore.Salesforce.Infrastructure;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// One save of the save differential catalogue: it writes through the provider (<c>SaveChanges</c>, a partial save,
/// <c>ExecuteUpdate</c>/<c>ExecuteDelete</c>, an upsert, a Bulk API job), computes the state it intends (the tracked
/// entities after the save, or LINQ over the records read before it) and compares it with the records read back through a
/// fresh context (<see cref="SaveScope.CheckStateAsync{T}"/>), and what the save reported with what's documented
/// (<see cref="SaveScope.Check"/>).
/// </summary>
public sealed record SaveCase(string Name, Func<SaveScope, Task> Run)
{
    /// <summary>
    /// A documented difference in the checks named in <see cref="KnownDifferenceChecks"/>: their mismatch is reported,
    /// with both sides, but doesn't fail the test; a mismatch of any other check does.
    /// </summary>
    public string? KnownDifference { get; init; }

    /// <summary>The checks (by <see cref="SaveCheck.What"/>) <see cref="KnownDifference"/> is about.</summary>
    public IReadOnlyList<string> KnownDifferenceChecks { get; init; } = [];

    /// <summary>Writes through Bulk API jobs, which save a long text area's <c>\r\n</c> as <c>\n</c>.</summary>
    public bool BulkWrites { get; init; }

    /// <summary>Upserts by the External ID field <see cref="LiveSettings.ExternalIdField"/>: skipped when the org doesn't have it.</summary>
    public bool NeedsExternalId { get; init; }
}

public enum SaveOutcome
{
    Pass,
    KnownDifference,
    Skipped,
    Mismatch,
    Error
}

/// <summary>A comparison of a save case: what LINQ (or the documentation) expects, and what the org has (or the provider did).</summary>
public sealed record SaveCheck(string What, string Expected, string Actual)
{
    public bool Same => Expected == Actual;
}

public sealed record SaveResult(SaveCase Case, SaveOutcome Outcome, IReadOnlyList<SaveCheck> Checks, string Calls, string? Error, TimeSpan Elapsed)
{
    public bool Failed => Outcome is SaveOutcome.Mismatch or SaveOutcome.Error;
}

/// <summary>What the save cases run against: contexts of one org, and what's known about it.</summary>
public sealed class SaveEnvironment(
    Func<Action<SalesforceDbContextOptionsBuilder>?, DbContextOptions<SaveContext>> options,
    Func<DbContextOptions<SaveUpsertContext>>? upsertOptions,
    IReadOnlyList<string> channelOrder)
{
    public SaveContext CreateContext(Action<SalesforceDbContextOptionsBuilder>? configure = null) => new(options(configure));

    /// <summary>A context for upserts, or null when the org has no <see cref="LiveSettings.ExternalIdField"/>.</summary>
    public SaveUpsertContext? CreateUpsertContext() => upsertOptions == null ? null : new SaveUpsertContext(upsertOptions());

    /// <summary>The values of <c>QuickText.Channel</c>, in the order of the field's definition.</summary>
    public IReadOnlyList<string> ChannelOrder { get; } = channelOrder;
}

/// <summary>A save case's run: its marker, contexts and checks.</summary>
public sealed class SaveScope(string marker, SaveEnvironment environment, bool bulkWrites = false) : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _contexts = [];

    /// <summary>The start of the names of this case's records (accounts' and opportunities' <c>Name</c>, contacts' <c>LastName</c>).</summary>
    public string Marker { get; } = marker;

    public List<SaveCheck> Checks { get; } = [];

    /// <summary>The Salesforce API operations the case's saves called (not its reads of the state), in order.</summary>
    public List<string> Calls { get; } = [];

    internal bool Recording { get; set; } = true;

    public string Name(string key) => Marker + key;

    /// <summary>A new context, disposed with the scope.</summary>
    public SaveContext Context(Action<SalesforceDbContextOptionsBuilder>? configure = null)
    {
        var context = environment.CreateContext(configure);
        _contexts.Add(context);
        return context;
    }

    public SaveUpsertContext UpsertContext()
    {
        var context = environment.CreateUpsertContext() ?? throw new InvalidOperationException("The org has no External ID field for upserts.");
        _contexts.Add(context);
        return context;
    }

    /// <summary>Compares a value (a count, what was reported, the exception thrown) with the expected one.</summary>
    public void Check(string what, object? expected, object? actual)
        => Checks.Add(new SaveCheck(what, Show(expected), Show(actual)));

    /// <summary>
    /// Reads this case's records of <typeparamref name="T"/> through a fresh context and compares them with
    /// <paramref name="expected"/>, after the changes Salesforce makes to saved values (<see cref="SaveNormalization"/>):
    /// field by field, sorted by Id.
    /// </summary>
    public async Task CheckStateAsync<T>(string what, IEnumerable<T> expected, params string[] ignore) where T : class
    {
        var expectedText = Show(expected.Select(e => SaveNormalization.Normalize(e, environment.ChannelOrder, bulkWrites)), ignore);
        Checks.Add(new SaveCheck(what, expectedText, Show(await ReadAsync<T>(), ignore)));
    }

    /// <summary>This case's records of <typeparamref name="T"/>, read plainly through a fresh context (not recorded as calls).</summary>
    public async Task<List<T>> ReadAsync<T>() where T : class
    {
        var wasRecording = Recording;
        Recording = false;
        try
        {
            if (typeof(T) == typeof(SaveUpsertAccount) || typeof(T) == typeof(SaveUpsertContact))
            {
                await using var upsert = environment.CreateUpsertContext()!;
                return typeof(T) == typeof(SaveUpsertAccount)
                    ? (List<T>)(object)await upsert.Accounts.AsNoTracking().Where(a => a.Name.StartsWith(Marker)).ToListAsync()
                    : (List<T>)(object)await upsert.Contacts.AsNoTracking().Where(c => c.LastName.StartsWith(Marker)).ToListAsync();
            }

            await using var context = environment.CreateContext();
            object rows = typeof(T).Name switch
            {
                nameof(SaveAccount) => await context.Accounts.AsNoTracking().Where(a => a.Name.StartsWith(Marker)).ToListAsync(),
                nameof(SaveContact) => await context.Contacts.AsNoTracking().Where(c => c.LastName.StartsWith(Marker)).ToListAsync(),
                nameof(SaveContactTime) => await context.ContactTimes.AsNoTracking().Where(c => c.LastName.StartsWith(Marker)).ToListAsync(),
                nameof(SaveOpportunity) => await context.Opportunities.AsNoTracking().Where(o => o.Name.StartsWith(Marker)).ToListAsync(),
                nameof(SaveQuickText) => await context.QuickTexts.AsNoTracking().Where(q => q.Name.StartsWith(Marker)).ToListAsync(),
                nameof(SaveVersionedAccount) => await context.VersionedAccounts.AsNoTracking().Where(a => a.Name.StartsWith(Marker)).ToListAsync(),
                _ => throw new NotSupportedException(typeof(T).Name)
            };
            return (List<T>)rows;
        }
        finally
        {
            Recording = wasRecording;
        }
    }

    /// <summary>
    /// The value as text: entities as their fields (not navigations), sorted when in a sequence; date/times exactly,
    /// with their kind or offset; decimals and doubles to 9 decimal places; the run's marker shortened to <c>~</c>.
    /// </summary>
    public string Show(object? value, params string[] ignore)
    {
        var text = new StringBuilder();
        Write(value, top: true);
        return text.ToString();

        void Write(object? v, bool top)
        {
            switch (v)
            {
                case DateTime dt:
                    text.Append(dt.ToString("O", CultureInfo.InvariantCulture)).Append(dt.Kind switch { DateTimeKind.Utc => "", DateTimeKind.Local => " (local)", _ => " (unspecified)" });
                    break;
                case DateTimeOffset dto:
                    text.Append(dto.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case null or string or bool or decimal or double or float or DateOnly or Enum:
                case IFormattable when v.GetType().IsPrimitive:
                    text.Append(DifferentialRunner.Format(v, sort: false, Marker));
                    break;
                case Type type:
                    text.Append(type.Name);
                    break;
                case System.Runtime.CompilerServices.ITuple tuple:
                    text.Append('(');
                    for (var i = 0; i < tuple.Length; i++)
                    {
                        text.Append(i == 0 ? "" : ", ");
                        Write(tuple[i], top: false);
                    }

                    text.Append(')');
                    break;
                case IEnumerable sequence:
                    // Entities sorted (by Id, their first field); other values (a multi-select's) in their order.
                    var items = sequence.Cast<object?>().Select(Item).ToList();
                    text.Append('[').Append(string.Join(", ", top && items.Count > 0 && IsEntity(sequence.Cast<object?>().First()) ? items.Order(StringComparer.Ordinal) : items)).Append(']');
                    break;
                default:
                    text.Append('{');
                    var first = true;
                    foreach (var property in v.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (IsNavigation(property) || ignore.Contains(property.Name))
                        {
                            continue;
                        }

                        text.Append(first ? "" : ", ").Append(property.Name).Append('=');
                        Write(property.GetValue(v), top: false);
                        first = false;
                    }

                    text.Append('}');
                    break;
            }
        }

        string Item(object? item)
        {
            var inner = new StringBuilder();
            (inner, text) = (text, inner);
            Write(item, top: false);
            (inner, text) = (text, inner);
            return inner.ToString();
        }
    }

    internal static bool IsEntity(object? value) => value != null && value.GetType().Namespace == typeof(SaveAccount).Namespace && value.GetType().Name.StartsWith("Save", StringComparison.Ordinal);

    internal static bool IsNavigation(PropertyInfo property)
        => property.PropertyType.Namespace == typeof(SaveAccount).Namespace
           || property.PropertyType != typeof(string) && property.PropertyType.IsAssignableTo(typeof(IEnumerable))
                                                       && !property.PropertyType.IsAssignableTo(typeof(IEnumerable<string>));

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts)
        {
            await context.DisposeAsync();
        }
    }
}

/// <summary>
/// The changes Salesforce makes to the values it saves, applied to the expected state. Each was checked in the test org
/// (API v67, by these tests): see docs/saving.md ("What Salesforce changes in saved values").
/// </summary>
public static class SaveNormalization
{
    /// <summary>
    /// A copy of the entity (its fields, not its navigations) with the values as Salesforce stores them: text without
    /// leading and trailing whitespace, line breaks in single-line text as spaces, and blank text as null; Ids in 18 characters; date/times in UTC, to the second
    /// (milliseconds dropped); a long text area's <c>\r\n</c> as <c>\n</c> through the Bulk API; a multi-select picklist's values in the order of the field's definition (duplicates kept).
    /// </summary>
    public static T Normalize<T>(T entity, IReadOnlyList<string> channelOrder, bool bulkWrites = false)
    {
        var copy = (T)Activator.CreateInstance(entity!.GetType())!;
        foreach (var property in entity.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && !SaveScope.IsNavigation(p)))
        {
            var value = property.GetValue(entity);
            property.SetValue(copy, value switch
            {
                string id when IsIdField(property.Name) && id.Length == 15 => To18(id),
                string text => (MultiLineFields.Contains(property.Name) ? bulkWrites ? text.Replace("\r\n", "\n") : text : SingleLine(text)).Trim() is { Length: > 0 } trimmed ? trimmed : null,
                DateTime dateTime => Truncate((dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : DateTime.SpecifyKind(dateTime, DateTimeKind.Utc))),
                DateTimeOffset dateTimeOffset => new DateTimeOffset(Truncate(dateTimeOffset.UtcDateTime)),
                List<string> values => values.OrderBy(v => channelOrder.IndexOf(v) is var i and >= 0 ? i : int.MaxValue).ToList(),
                _ => value
            });
        }

        return copy;
    }

    /// <summary>A copy of the entity's fields (not its navigations), as it is.</summary>
    public static T Copy<T>(T entity)
    {
        var copy = (T)Activator.CreateInstance(entity!.GetType())!;
        foreach (var property in entity.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && !SaveScope.IsNavigation(p)))
        {
            property.SetValue(copy, property.GetValue(entity) is List<string> values ? values.ToList() : property.GetValue(entity));
        }

        return copy;
    }

    /// <summary>The long text areas of the model; its other text fields are single-line.</summary>
    private static readonly HashSet<string> MultiLineFields = ["Description", "Message"];

    /// <summary>A single-line text field's line breaks are saved as spaces (<c>\r\n</c> as one).</summary>
    private static string SingleLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    private static bool IsIdField(string name) => name == "Id" || name.EndsWith("Id", StringComparison.Ordinal);

    private static int IndexOf(this IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    public static DateTime Truncate(DateTime value) => new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Kind);

    /// <summary>An Id's 18-character form: the 15 characters and a suffix encoding the case of their letters.</summary>
    public static string To18(string id)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ012345";
        var suffix = new StringBuilder(id);
        for (var block = 0; block < 3; block++)
        {
            var flags = 0;
            for (var i = 0; i < 5; i++)
            {
                if (char.IsAsciiLetterUpper(id[block * 5 + i]))
                {
                    flags |= 1 << i;
                }
            }

            suffix.Append(alphabet[flags]);
        }

        return suffix.ToString();
    }
}

/// <summary>A <c>SetProperty</c> of an <c>ExecuteUpdate</c>, for the provider and for LINQ to objects.</summary>
public sealed class DiffSetter<T>
{
    private DiffSetter(string text, Func<UpdateSettersBuilder<T>, UpdateSettersBuilder<T>> apply, Action<T, T> applyInMemory)
        => (Text, Apply, ApplyInMemory) = (text, apply, applyInMemory);

    public string Text { get; }

    /// <summary>Adds the setter to an <c>ExecuteUpdate</c>.</summary>
    public Func<UpdateSettersBuilder<T>, UpdateSettersBuilder<T>> Apply { get; }

    /// <summary>Sets the property of a copy (the first argument) to the value computed from the record read from the org, with its parents (the second).</summary>
    public Action<T, T> ApplyInMemory { get; }

    /// <summary>
    /// Sets <paramref name="property"/> to <paramref name="value"/>: in memory as the provider documents it (.NET's
    /// semantics, a missing parent's fields read as null).
    /// </summary>
    public static DiffSetter<T> Of<TProperty>(Expression<Func<T, TProperty>> property, Expression<Func<T, TProperty>> value)
    {
        var member = (PropertyInfo)((MemberExpression)property.Body).Member;
        var compute = ((Expression<Func<T, TProperty>>)new SalesforceSemanticsRewriter().Visit(value)).Compile();
        return new DiffSetter<T>($"{member.Name} = {value.Body}", b => b.SetProperty(property, value), (copy, row) =>
        {
            // Formatting (ToString, concatenation) as the provider does it: in the invariant culture.
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                member.SetValue(copy, compute(row));
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        });
    }
}

/// <summary>Records the API operations of each save case (the client's activities, by <see cref="SalesforceTelemetry"/>).</summary>
public static class SaveApiCalls
{
    private static readonly AsyncLocal<SaveScope?> Current = new();
    private static readonly Lock Gate = new();
    private static ActivityListener? _listener;

    /// <summary>Records the activities started in this async flow into <paramref name="scope"/>'s calls.</summary>
    public static void RecordInto(SaveScope? scope)
    {
        lock (Gate)
        {
            if (_listener == null)
            {
                _listener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == SalesforceTelemetry.ActivitySourceName,
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                    ActivityStarted = activity =>
                    {
                        if (Current.Value is { Recording: true } recording)
                        {
                            lock (recording.Calls)
                            {
                                recording.Calls.Add(activity.DisplayName);
                            }
                        }
                    }
                };
                ActivitySource.AddActivityListener(_listener);
            }
        }

        Current.Value = scope;
    }

    /// <summary>The calls, consecutive repeats counted: <c>composite.graph, query x2</c>.</summary>
    public static string Summarize(IReadOnlyList<string> calls)
    {
        var parts = new List<string>();
        for (var i = 0; i < calls.Count;)
        {
            var j = i;
            while (j < calls.Count && calls[j] == calls[i])
            {
                j++;
            }

            parts.Add(j - i > 1 ? $"{calls[i]} x{j - i}" : calls[i]);
            i = j;
        }

        return string.Join(", ", parts);
    }
}

/// <summary>Runs save cases and reports them.</summary>
public static class DifferentialSaveRunner
{
    public static async Task<IReadOnlyList<SaveResult>> RunAsync(IEnumerable<SaveCase> cases, SaveEnvironment environment, string marker, bool hasExternalId)
    {
        var results = new List<SaveResult>();
        var index = 0;
        foreach (var saveCase in cases)
        {
            index++;
            if (saveCase.NeedsExternalId && !hasExternalId)
            {
                results.Add(new SaveResult(saveCase, SaveOutcome.Skipped, [], "", $"the org has no External ID field {LiveSettings.ExternalIdField} on Account", TimeSpan.Zero));
                continue;
            }

            results.Add(await RunAsync(saveCase, environment, $"{marker}s{index:00}-"));
        }

        return results;
    }

    public static async Task<SaveResult> RunAsync(SaveCase saveCase, SaveEnvironment environment, string marker)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var scope = new SaveScope(marker, environment, saveCase.BulkWrites);
        string? error = null;
        SaveApiCalls.RecordInto(scope);
        try
        {
            await saveCase.Run(scope);
        }
        catch (Exception e)
        {
            error = e.ToString().Replace(marker, "~");
        }
        finally
        {
            SaveApiCalls.RecordInto(null);
        }

        var outcome = error != null ? SaveOutcome.Error
            : scope.Checks.All(c => c.Same) ? SaveOutcome.Pass
            : saveCase.KnownDifference != null && scope.Checks.Where(c => !c.Same).All(c => saveCase.KnownDifferenceChecks.Contains(c.What)) ? SaveOutcome.KnownDifference
            : SaveOutcome.Mismatch;
        List<string> calls;
        lock (scope.Calls)
        {
            calls = scope.Calls.ToList();
        }

        return new SaveResult(saveCase, outcome, scope.Checks.ToList(), SaveApiCalls.Summarize(calls), error, stopwatch.Elapsed);
    }

    /// <summary>
    /// The results as a report: a summary, every case on a line (outcome, time, the API calls of its saves), and the
    /// checks of those that didn't pass, with both sides.
    /// </summary>
    public static string Report(IReadOnlyList<SaveResult> results, TimeSpan elapsed)
    {
        var text = new StringBuilder();
        text.AppendLine($"{results.Count} save cases in {elapsed.TotalSeconds:0.0}s: "
                        + string.Join(", ", results.GroupBy(r => r.Outcome).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key}")));
        foreach (var result in results)
        {
            text.AppendLine($"[{result.Outcome}] {result.Case.Name} ({result.Elapsed.TotalSeconds:0.0}s; {result.Checks.Count} checks){(result.Calls.Length > 0 ? ": " + result.Calls : "")}");
            if (result.Outcome == SaveOutcome.Pass)
            {
                continue;
            }

            if (result.Case.KnownDifference is { } why)
            {
                text.AppendLine($"    documented: {why}");
            }

            if (result.Error != null)
            {
                text.AppendLine($"    {(result.Outcome == SaveOutcome.Skipped ? "skipped" : "error")}: {result.Error}");
            }

            foreach (var check in result.Checks.Where(c => !c.Same))
            {
                text.AppendLine($"    {check.What}");
                text.AppendLine($"      expected: {check.Expected}");
                text.AppendLine($"      org:      {check.Actual}");
            }
        }

        return text.ToString();
    }
}
