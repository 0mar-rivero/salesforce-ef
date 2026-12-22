using System.Net.Http;
using Grpc.Core;

namespace Sussman.Salesforce.PubSub;

/// <summary>
/// A failure of the Pub/Sub API: a topic or subscription that doesn't exist or that the user can't read, an event it refuses,
/// or a connection that stayed down after the reconnection attempts.
/// </summary>
public sealed class SalesforcePubSubException : SalesforceException
{
    /// <param name="message">What failed.</param>
    /// <param name="statusCode">The gRPC status' name (see <see cref="StatusCode"/>).</param>
    /// <param name="innerException">The cause, if another exception.</param>
    public SalesforcePubSubException(string message, string? statusCode, Exception? innerException = null)
        : base(message, innerException)
        => StatusCode = statusCode;

    /// <summary>
    /// The gRPC status' name: <c>NotFound</c> (e.g. a managed subscription that doesn't exist, or was created less than about a
    /// minute ago), <c>PermissionDenied</c>, <c>Unauthenticated</c>, <c>InvalidArgument</c>, <c>AlreadyExists</c> (another consumer
    /// holds the managed subscription), <c>Unavailable</c>, ... Null when Salesforce kept closing the subscription
    /// without one.
    /// </summary>
    public string? StatusCode { get; }

    /// <summary>
    /// Whether it may pass on its own: <c>Unavailable</c>, <c>Internal</c>, <c>DeadlineExceeded</c>, <c>ResourceExhausted</c>,
    /// <c>Aborted</c>, or a subscription Salesforce kept closing. A subscription has reconnected
    /// <c>MaxReconnectAttempts</c> times by then.
    /// </summary>
    public override bool IsTransient
        => StatusCode is null or nameof(global::Grpc.Core.StatusCode.Unavailable) or nameof(global::Grpc.Core.StatusCode.Internal)
            or nameof(global::Grpc.Core.StatusCode.DeadlineExceeded) or nameof(global::Grpc.Core.StatusCode.ResourceExhausted)
            or nameof(global::Grpc.Core.StatusCode.Aborted);

    internal static SalesforcePubSubException From(string action, RpcException exception)
        => new($"{action} failed: {exception.StatusCode}: {exception.Status.Detail}", exception.StatusCode.ToString(), exception);
}
