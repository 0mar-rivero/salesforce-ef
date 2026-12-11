namespace Salesforce.Client.Auth;

/// <summary>Request options the client passes to its HTTP handlers.</summary>
public static partial class SalesforceRequestOptions
{
    /// <summary>The request's content can only be sent once (a stream): it isn't resent after a 401.</summary>
    public static readonly HttpRequestOptionsKey<bool> NotReplayable = new("Salesforce.NotReplayable");
}
