// Shared with the code fixes' assembly (linked there): the keys of the analyzer's diagnostics' properties.
namespace Sussman.EntityFrameworkCore.Salesforce;

internal static class SalesforceDiagnosticProperties
{
    /// <summary>
    /// Set where evaluating the operator on the client (<c>AsEnumerable()</c> before it) is what the message suggests. The
    /// code fix checks the rest (the code still compiles, nothing changes meaning).
    /// </summary>
    public const string ClientEvaluation = "ClientEvaluation";
}
