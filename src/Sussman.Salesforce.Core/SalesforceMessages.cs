namespace Sussman.Salesforce;

internal static class SalesforceMessages
{
    /// <summary>A message (Salesforce's or .NET's, which often have no final period) to be followed by another sentence.</summary>
    public static string Sentence(string message)
    {
        var text = message.TrimEnd();
        return text.Length == 0 || text[^1] is '.' or '!' or '?' or ':' ? text : text + ".";
    }
}
