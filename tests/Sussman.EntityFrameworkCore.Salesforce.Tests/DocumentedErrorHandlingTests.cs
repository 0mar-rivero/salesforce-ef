using Microsoft.EntityFrameworkCore;
using Sussman.Salesforce;
using Sussman.Salesforce.Bulk;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>
/// The code of docs/errors.md, compared with the page's text and run. What real failures look like to it is in
/// <see cref="SalesforceRequestFailureTests"/>.
/// </summary>
public class DocumentedErrorHandlingTests
{
    // <transient>
    static bool IsTransient(Exception? exception) => exception switch
    {
        SalesforceException e => e.IsTransient,
        SalesforceOperationTimeoutException => false,      // the work goes on: wait for it, don't start it again
        TimeoutException or HttpRequestException => true,
        DbUpdateException e => IsTransient(e.InnerException),
        _ => false
    };
    // </transient>

    /// <summary>Which documented catch block handles a write's failure.</summary>
    internal static async Task<string> HandleAsync(Func<Task> write)
    {
        try
        {
            await write();
            return "none";
        }
        // <catch>
        catch (DbUpdateConcurrencyException)
        // </catch>
        {
            return "conflict";
        }
        // <catch>
        catch (DbUpdateException e) when (e.InnerException is SalesforceApiException { ErrorCode: "FIELD_CUSTOM_VALIDATION_EXCEPTION" } refused)
        // </catch>
        {
            return "refused: " + refused.Errors[0].Message;
        }
        // <catch>
        catch (DbUpdateException e) when (e.InnerException is TimeoutException or HttpRequestException
                                              or SalesforceBulkException { InnerException: TimeoutException or HttpRequestException })
        // </catch>
        {
            return "unanswered";
        }
    }

    [Fact]
    public void The_page_and_the_changelog_have_the_code_tested_here()
    {
        var source = Normalize(File.ReadAllText(Path.Combine(Root(), "tests", "Sussman.EntityFrameworkCore.Salesforce.Tests", "DocumentedErrorHandlingTests.cs")));
        var page = Normalize(File.ReadAllText(Path.Combine(Root(), "docs", "errors.md")));

        Assert.Contains(Snippets(source, "transient").Single(), page);
        var catches = Snippets(source, "catch");
        Assert.Equal(3, catches.Count);
        Assert.All(catches, c => Assert.Contains(c, page));
        Assert.Contains(catches[2], Normalize(File.ReadAllText(Path.Combine(Root(), "CHANGELOG.md"))));

        static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        static List<string> Snippets(string source, string name)
            => source.Split($"// <{name}> ").Skip(1).Select(s => s.Split($" // </{name}>")[0]).Where(s => !s.StartsWith('"')).ToList();
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "salesforce-ef.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.FullName;
    }

    [Fact]
    public async Task Each_failure_reaches_its_block()
    {
        var bulk = new SalesforceBulkException("failed", new SalesforceBulkResult([], [], [], 1), new SalesforceOperationTimeoutException("slow", "750J"));

        Assert.Equal("conflict", await HandleAsync(() => throw new DbUpdateConcurrencyException("changed")));
        Assert.Equal("refused: no", await HandleAsync(() => throw new DbUpdateException("failed",
            new SalesforceApiException(null, [new SalesforceError("FIELD_CUSTOM_VALIDATION_EXCEPTION", "no")]))));
        Assert.Equal("unanswered", await HandleAsync(() => throw new DbUpdateException("failed", bulk)));
        Assert.Equal("unanswered", await HandleAsync(() => throw new SalesforcePartialSaveException("failed", [], [], new TimeoutException())));
    }

    [Fact]
    public void Transient_failures_are_found_in_any_exception()
    {
        SalesforceBulkException Bulk(Exception cause) => new("failed", new SalesforceBulkResult([], [], [], 0), cause);

        Assert.True(IsTransient(new TimeoutException()));
        Assert.True(IsTransient(new DbUpdateException("failed", new HttpRequestException())));
        Assert.True(IsTransient(new SalesforceApiException(System.Net.HttpStatusCode.ServiceUnavailable, [])));
        Assert.True(IsTransient(new DbUpdateException("failed", Bulk(new TimeoutException()))));
        Assert.False(IsTransient(new DbUpdateException("failed", Bulk(new SalesforceOperationTimeoutException("slow", "750J")))));
        Assert.False(IsTransient(new SalesforceOperationTimeoutException("slow", "750J")));
        Assert.False(IsTransient(new OperationCanceledException()));
        Assert.False(IsTransient(null));
    }
}
