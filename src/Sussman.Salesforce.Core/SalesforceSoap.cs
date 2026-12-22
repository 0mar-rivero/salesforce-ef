using System.Text;
using System.Xml;
using System.Xml.Linq;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce;

/// <summary>
/// SOAP calls over the connection's HTTP pipeline, for the APIs only SOAP has (the partner API's record operations, the
/// Metadata API's retrieve): the envelope, the token in its SessionHeader, one retry with a fresh token, and faults.
/// </summary>
internal static class SalesforceSoap
{
    internal static readonly XNamespace Envelope = "http://schemas.xmlsoap.org/soap/envelope/";

    /// <summary>
    /// Sends one call to <paramref name="path"/> (e.g. <c>/services/Soap/u/67.0</c>) with the user's token in a SessionHeader
    /// of <paramref name="headerNamespace"/> (the SOAP API doesn't read the Authorization header), once more with a fresh
    /// token if Salesforce rejects it; returns the response's Body element. A fault throws a
    /// <see cref="SalesforceApiException"/> with its code and message.
    /// </summary>
    internal static async Task<XElement> CallAsync(
        HttpClient httpClient, ISalesforceTokenProvider tokens, ISalesforceUserContext? userContext, string path, XNamespace headerNamespace,
        XElement call, CancellationToken cancellationToken, XElement? header = null, IEnumerable<XAttribute>? namespaces = null)
    {
        var declarations = namespaces?.ToList() ?? [];
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetTokenAsync(userContext, forceRefresh: attempt > 0, cancellationToken).ConfigureAwait(false);
            var envelope = new XDocument(new XElement(Envelope + "Envelope",
                new XAttribute(XNamespace.Xmlns + "soapenv", Envelope.NamespaceName),
                declarations,
                new XElement(Envelope + "Header", new XElement(headerNamespace + "SessionHeader", new XElement(headerNamespace + "sessionId", token.AccessToken)), header),
                new XElement(Envelope + "Body", call)));

            // A POST: never retried by the pipeline (a lost response may have converted, merged or started a job already).
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
            };
            request.Headers.Add("SOAPAction", "\"\"");
            try
            {
                using var response = await SalesforceHttp.SendAsync(httpClient, request, userContext, sync: false, cancellationToken).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                XDocument document;
                try
                {
                    document = XDocument.Parse(text);
                }
                catch (XmlException e)
                {
                    throw SalesforceHttp.Malformed(response, e);
                }

                return document.Root?.Element(Envelope + "Body")?.Elements().FirstOrDefault()
                       ?? throw new SalesforceException("Salesforce returned a SOAP response without a body.");
            }
            catch (SalesforceApiException e) when (Fault(e.RawBody) is { } fault)
            {
                if (fault.ErrorCode == "INVALID_SESSION_ID" && attempt == 0)
                {
                    continue;
                }

                throw new SalesforceApiException(e.StatusCode, [fault], e.RawBody);
            }
        }
    }

    /// <summary>A SOAP fault's code and message (<c>exceptionCode</c>, or the fault code without its prefix), or null.</summary>
    internal static SalesforceError? Fault(string? body)
    {
        if (body?.Contains("Fault", StringComparison.Ordinal) != true)
        {
            return null;
        }

        try
        {
            var fault = XDocument.Parse(body).Descendants(Envelope + "Fault").FirstOrDefault();
            if (fault == null)
            {
                return null;
            }

            // By local name: a fault's elements are unqualified, but whatever the envelope declares, they're found.
            string? Value(string name) => fault.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
            var code = Value("exceptionCode") ?? Value("faultcode")?.Split(':').Last();
            var message = Value("exceptionMessage") ?? Value("faultstring");
            return new SalesforceError(code, message);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
