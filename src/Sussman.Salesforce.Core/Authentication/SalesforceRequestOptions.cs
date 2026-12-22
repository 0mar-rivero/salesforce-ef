namespace Sussman.Salesforce.Authentication;

/// <summary>
/// Request options (<see cref="HttpRequestMessage.Options"/>) that an API client passes to the Salesforce pipeline: set them
/// on the requests of a client of your own, registered with <see cref="SalesforceBuilder.AddApiClient{TClient}"/>.
/// </summary>
public static class SalesforceRequestOptions
{
    /// <summary>The user the request acts for (see <see cref="ISalesforceUserContext"/>); without it, the configured user.</summary>
    public static readonly HttpRequestOptionsKey<ISalesforceUserContext> UserContext = new("Sussman.Salesforce.UserContext");

    /// <summary>
    /// The request's content can only be sent once (a stream): after a 401 it isn't sent again with a new token, but the
    /// response is returned, and the next request gets a new token. Its time limit is
    /// <see cref="Configuration.SalesforceResilienceConfig.UploadTimeout"/>.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> NotReplayable = new("Sussman.Salesforce.NotReplayable");

    /// <summary>
    /// The request has effects although its method is safe (anonymous Apex is a GET): it isn't retried after a timeout or
    /// a transient error, since Salesforce may have run it already.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> NoRetry = new("Sussman.Salesforce.NoRetry");

    /// <summary>
    /// The request has no effects although its method isn't safe, since it only runs this many queries (a Composite POST
    /// of GET queries): it's retried as a query is, and its timeouts are those of that many queries.
    /// </summary>
    internal static readonly HttpRequestOptionsKey<int> Queries = new("Sussman.Salesforce.Queries");
}
