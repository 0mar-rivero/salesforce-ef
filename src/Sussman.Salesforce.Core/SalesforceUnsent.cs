using System.Runtime.CompilerServices;

namespace Sussman.Salesforce;

/// <summary>
/// Failures of signing in for a request, which Salesforce therefore can't have applied: a save tells them from a write whose
/// own answer didn't come.
/// </summary>
internal static class SalesforceUnsent
{
    /// <summary>
    /// Set while the authentication handler gets the request's token, also after Salesforce rejected the one it was sent with
    /// (a 401, so it wasn't applied either). Not set by an <see cref="HttpClient"/> without that handler.
    /// </summary>
    private static readonly HttpRequestOptionsKey<bool> SigningIn = new("Sussman.Salesforce.SigningIn");

    // Not in Exception.Data: concurrent requests waiting for one token get the same exception.
    private static readonly ConditionalWeakTable<Exception, object> Failures = new();

    public static void SetSigningIn(HttpRequestMessage request, bool value) => request.Options.Set(SigningIn, value);

    public static bool IsSigningIn(HttpRequestMessage request) => request.Options.TryGetValue(SigningIn, out var value) && value;

    /// <summary>For an exception filter: remembers the failure if the request was still signing in. Never catches.</summary>
    public static bool Note(HttpRequestMessage request, Exception exception)
    {
        if (IsSigningIn(request))
        {
            Failures.TryAdd(exception, exception.GetType());
        }

        return false;
    }

    /// <summary>Whether the failure is known to have come before the request was sent.</summary>
    public static bool Contains(Exception exception) => Failures.TryGetValue(exception, out _);
}
