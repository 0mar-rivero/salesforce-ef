using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Configuration;

namespace Sussman.Salesforce;

/// <summary>
/// Names of the client's traces and metrics, for OpenTelemetry: <c>.AddSource(SalesforceTelemetry.ActivitySourceName)</c>
/// and <c>.AddMeter(SalesforceTelemetry.MeterName)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every Salesforce API call made through <c>AddSalesforceClient</c> is an activity named after its operation and
/// object (<c>query</c>, <c>search</c>, <c>describe Account</c>, <c>sobjects Account</c>, <c>composite</c>,
/// <c>composite.sobjects</c>, ...), tagged with <c>db.system.name</c> (<c>salesforce</c>), <c>db.operation.name</c>,
/// <c>db.collection.name</c> (the object, when the URL names one), <c>server.address</c>,
/// <c>http.request.method</c>, <c>http.response.status_code</c> and, on failure, <c>error.type</c>. Retries and
/// authentication happen inside it. The query text is recorded only with <c>Telemetry.RecordQueryText</c>.
/// </para>
/// <para>
/// Metrics: <c>salesforce.client.request.duration</c> (seconds, by operation and status), and the org's daily API
/// requests as last reported by Salesforce: <c>salesforce.client.api.usage</c> and <c>salesforce.client.api.limit</c>.
/// </para>
/// </remarks>
public static class SalesforceTelemetry
{
    public const string ActivitySourceName = "Sussman.Salesforce";
    public const string MeterName = "Sussman.Salesforce";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, typeof(SalesforceTelemetry).Assembly.GetName().Version?.ToString());

    /// <summary>The operation and object of a REST API request, from its URL (<c>/services/data/v67.0/sobjects/Account/001...</c>).</summary>
    internal static (string Operation, string? Object) Describe(Uri? uri)
    {
        var path = uri?.AbsolutePath ?? "";

        // Apex REST (/services/apexrest/...): the endpoint is the class's own, not an API operation.
        if (path.StartsWith("/services/apexrest/", StringComparison.OrdinalIgnoreCase))
        {
            return ("apexrest", null);
        }

        var start = path.IndexOf("/services/data/", StringComparison.OrdinalIgnoreCase);
        var segments = (start < 0 ? path : path[(start + "/services/data/".Length)..])
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();

        // Skip the version segment (v67.0).
        if (segments.Length > 0 && segments[0].StartsWith('v') && segments[0].Contains('.'))
        {
            segments = segments[1..];
        }

        return segments switch
        {
            ["sobjects", var name, "describe", ..] => ("describe", name),
            ["sobjects", var name, ..] => ("sobjects", name),
            ["composite", "sobjects", var name, ..] => ("composite.sobjects", name),
            ["composite", var kind, ..] => ("composite." + kind, null),
            [var operation, ..] => (operation, null),
            _ => ("request", null)
        };
    }
}

/// <summary>Traces each Salesforce API call and records its duration (see <see cref="SalesforceTelemetry"/>).</summary>
internal sealed class SalesforceTelemetryHandler(SalesforceClientMetrics metrics, IOptions<SalesforceConfig> options) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (activity, operation, started) = Start(request);
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            Stop(activity, operation, started, response, null);
            return response;
        }
        catch (Exception e)
        {
            Stop(activity, operation, started, null, e);
            throw;
        }
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (activity, operation, started) = Start(request);
        try
        {
            var response = base.Send(request, cancellationToken);
            Stop(activity, operation, started, response, null);
            return response;
        }
        catch (Exception e)
        {
            Stop(activity, operation, started, null, e);
            throw;
        }
    }

    private (Activity? Activity, string Operation, long Started) Start(HttpRequestMessage request)
    {
        var (operation, objectName) = SalesforceTelemetry.Describe(request.RequestUri);
        var activity = SalesforceTelemetry.ActivitySource.StartActivity(
            objectName == null ? operation : $"{operation} {objectName}", ActivityKind.Client);

        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag("db.system.name", "salesforce");
            activity.SetTag("db.operation.name", operation);
            activity.SetTag("db.collection.name", objectName);
            activity.SetTag("server.address", request.RequestUri?.Host);
            activity.SetTag("http.request.method", request.Method.Method);

            // The SOQL/SOSL text is the q parameter of query, queryAll and search.
            if (options.Value.Telemetry.RecordQueryText && operation is "query" or "queryAll" or "search"
                && request.RequestUri?.Query is { Length: > 3 } query && query.StartsWith("?q=", StringComparison.Ordinal))
            {
                activity.SetTag("db.query.text", Uri.UnescapeDataString(query[3..].Replace('+', ' ')));
            }
        }

        return (activity, operation, Stopwatch.GetTimestamp());
    }

    private void Stop(Activity? activity, string operation, long started, HttpResponseMessage? response, Exception? exception)
    {
        var status = response == null ? null : (int?)response.StatusCode;
        var error = exception != null
            ? exception is OperationCanceledException ? "canceled" : exception.GetType().FullName
            : response is { IsSuccessStatusCode: false } ? status!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        metrics.RecordRequest(operation, status, error, Stopwatch.GetElapsedTime(started));

        if (activity == null)
        {
            return;
        }

        if (status != null)
        {
            activity.SetTag("http.response.status_code", status);
        }

        // Authentication sends the request to the token's instance, which may differ from the configured domain.
        if (response?.RequestMessage?.RequestUri?.Host is { Length: > 0 } host)
        {
            activity.SetTag("server.address", host);
        }

        if (error != null)
        {
            activity.SetTag("error.type", error);
            activity.SetStatus(ActivityStatusCode.Error, exception?.Message ?? ((HttpStatusCode)status!).ToString());
        }

        activity.Dispose();
    }
}

/// <summary>The client's metrics (see <see cref="SalesforceTelemetry"/>). Registered as a singleton by <c>AddSalesforceClient</c>.</summary>
internal sealed class SalesforceClientMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Histogram<double> _duration;
    private readonly KeyValuePair<string, object?>[] _connectionTags;

    public SalesforceClientMetrics(SalesforceApiLimits limits, IMeterFactory? meterFactory = null)
        : this(limits, meterFactory, null)
    {
    }

    /// <param name="connection">A keyed connection's key: its meter and measurements are tagged <c>salesforce.connection</c>.</param>
    internal SalesforceClientMetrics(SalesforceApiLimits limits, IMeterFactory? meterFactory, string? connection)
    {
        _connectionTags = connection == null ? [] : [new("salesforce.connection", connection)];
        var meterOptions = new MeterOptions(SalesforceTelemetry.MeterName) { Tags = _connectionTags };
        _ownsMeter = meterFactory == null;
        _meter = meterFactory?.Create(meterOptions) ?? new Meter(meterOptions);

        _duration = _meter.CreateHistogram<double>(
            "salesforce.client.request.duration", "s", "Duration of Salesforce API requests, retries included.");

        _meter.CreateObservableGauge(
            "salesforce.client.api.usage",
            () => limits.Used is { } used ? [new Measurement<int>(used, _connectionTags)] : Array.Empty<Measurement<int>>(),
            "{request}", "The org's API requests in the last 24 hours, as last reported by Salesforce.");
        _meter.CreateObservableGauge(
            "salesforce.client.api.limit",
            () => limits.Max is { } max ? [new Measurement<int>(max, _connectionTags)] : Array.Empty<Measurement<int>>(),
            "{request}", "The org's daily API request limit, as last reported by Salesforce.");
    }

    internal void RecordRequest(string operation, int? status, string? error, TimeSpan duration)
    {
        if (!_duration.Enabled)
        {
            return;
        }

        var tags = new TagList(_connectionTags) { { "db.operation.name", operation } };
        if (status != null)
        {
            tags.Add("http.response.status_code", status);
        }

        if (error != null)
        {
            tags.Add("error.type", error);
        }

        _duration.Record(duration.TotalSeconds, tags);
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}
