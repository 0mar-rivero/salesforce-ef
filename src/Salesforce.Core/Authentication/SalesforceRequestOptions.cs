namespace Salesforce.Authentication;

/// <summary>Request options the client passes to its HTTP handlers.</summary>
public static class SalesforceRequestOptions
{
    /// <summary>The user the request acts for (see <see cref="ISalesforceUserContext"/>).</summary>
    public static readonly HttpRequestOptionsKey<ISalesforceUserContext> UserContext = new("Salesforce.UserContext");

    /// <summary>The request's content can only be sent once (a stream): it isn't resent after a 401.</summary>
    public static readonly HttpRequestOptionsKey<bool> NotReplayable = new("Salesforce.NotReplayable");
}
