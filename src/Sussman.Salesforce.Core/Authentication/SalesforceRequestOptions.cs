namespace Sussman.Salesforce.Authentication;

/// <summary>Request options the client passes to its HTTP handlers.</summary>
public static class SalesforceRequestOptions
{
    /// <summary>The user the request acts for (see <see cref="ISalesforceUserContext"/>).</summary>
    public static readonly HttpRequestOptionsKey<ISalesforceUserContext> UserContext = new("Sussman.Salesforce.UserContext");

    /// <summary>The request's content can only be sent once (a stream): it isn't resent after a 401.</summary>
    public static readonly HttpRequestOptionsKey<bool> NotReplayable = new("Sussman.Salesforce.NotReplayable");

    /// <summary>
    /// The request has effects although its method is safe (anonymous Apex is a GET): it isn't retried after a timeout or
    /// a transient error, since Salesforce may have run it already.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> NoRetry = new("Sussman.Salesforce.NoRetry");
}
