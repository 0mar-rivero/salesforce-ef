namespace Sussman.EntityFrameworkCore.Salesforce;

/// <summary>
/// When saves that don't fit one composite request (25 operations) are sent as Composite Graphs, which Salesforce applies
/// all-or-nothing for up to 500 operations each (<c>o =&gt; o.UseCompositeGraphs(...)</c>).
/// </summary>
public enum SalesforceCompositeGraphUsage
{
    /// <summary>
    /// The default: a save that fits one graph is sent as one, so it's atomic; larger saves, and those Salesforce doesn't
    /// take in a graph, go through several requests.
    /// </summary>
    WhenSaveFits,

    /// <summary>
    /// Larger saves are sent as several graphs too (each atomic, not together). A save Salesforce doesn't take in a graph
    /// fails before anything is sent.
    /// </summary>
    Always,

    /// <summary>Graphs aren't used.</summary>
    Never
}
