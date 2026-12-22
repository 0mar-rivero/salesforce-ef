namespace Sussman.Salesforce;

/// <summary>Shows whether a secret is set without showing it.</summary>
internal static class SalesforceSecret
{
    public static string Redact(string? value) => string.IsNullOrEmpty(value) ? "" : "***";
}
