namespace Sussman.Salesforce.Configuration;

public record SalesforceConfig
{
    public required string DomainUrl { get; set; }
    public string ApiVersion { get; set; } = "67.0";
    public required SalesforceAuthenticationConfig? Authentication { get; set; }
    public SalesforceResilienceConfig Resilience { get; set; } = new();
    public SalesforceTelemetryConfig Telemetry { get; set; } = new();
}

/// <summary>Tracing settings (see <c>SalesforceTelemetry</c>).</summary>
public record SalesforceTelemetryConfig
{
    /// <summary>
    /// Records the SOQL or SOSL text of queries in traces (<c>db.query.text</c>). Off by default: the text holds the
    /// filtered values (names, emails, Ids) as literals.
    /// </summary>
    public bool RecordQueryText { get; set; }
}

public record SalesforceAuthenticationConfig
{
    public AuthenticationFlowType Flow { get; set; }

    /// <summary>Consumer key of the connected app. Required by every flow.</summary>
    public string? ClientId { get; set; }

    /// <summary>Consumer secret. Required by <see cref="AuthenticationFlowType.ClientCredentials"/>.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Username to act as. Required by <see cref="AuthenticationFlowType.JwtBearer"/>.</summary>
    public string? Username { get; set; }

    /// <summary>
    /// PEM-encoded RSA private key matching the certificate uploaded to the connected app
    /// (<see cref="AuthenticationFlowType.JwtBearer"/>). Set this or <see cref="PrivateKeyFile"/>.
    /// </summary>
    public string? PrivateKey { get; set; }

    /// <summary>Path to a PEM file with the private key (<see cref="AuthenticationFlowType.JwtBearer"/>).</summary>
    public string? PrivateKeyFile { get; set; }

    /// <summary>
    /// JWT audience (<see cref="AuthenticationFlowType.JwtBearer"/>). Defaults to <c>https://test.salesforce.com</c>
    /// when <see cref="SalesforceConfig.DomainUrl"/> is a sandbox, and <c>https://login.salesforce.com</c> otherwise.
    /// </summary>
    public string? Audience { get; set; }
}

public enum AuthenticationFlowType
{
    /// <summary>OAuth 2.0 client credentials flow: consumer key and secret, running as the app's "Run As" user.</summary>
    ClientCredentials,

    /// <summary>OAuth 2.0 JWT bearer flow: a JWT signed with the app's certificate key, acting as <c>Username</c>.</summary>
    JwtBearer
}

/// <summary>
/// Retry and timeout settings. Only safe requests (GET, and Composite requests made only of queries) are retried, so
/// creates, updates, deletes and composite saves are never sent twice. A Composite request of several queries has the
/// timeouts of that many requests.
/// </summary>
public record SalesforceResilienceConfig
{
    /// <summary>Retries for transient failures (5xx, 408, 429, network errors). 0 disables retries.</summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>Base delay of the exponential backoff between retries.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Timeout of a single HTTP attempt. SOQL queries over large objects can be slow, so this is generous.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Timeout of a request including all retries.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Logs a warning when daily API usage reported by Salesforce (<c>Sforce-Limit-Info</c>) reaches this fraction
    /// of the limit.
    /// </summary>
    public double ApiUsageWarningThreshold { get; set; } = 0.9;

    /// <summary>
    /// Stops sending requests once the org's daily API usage (as last reported by Salesforce) reaches this fraction of the
    /// limit, e.g. 0.95, leaving the rest to other integrations and users: requests then fail with a
    /// <see cref="SalesforceApiException"/> (<c>API_BUDGET_EXCEEDED</c>) without being sent. Off (null) by default.
    /// </summary>
    /// <remarks>
    /// Usage is read from responses, so while requests are refused, one is let through every
    /// <see cref="ApiUsageRecheckInterval"/> to read it again; they go on once it's below the limit (Salesforce frees
    /// requests over a rolling 24 hours).
    /// </remarks>
    public double? ApiUsageLimit { get; set; }

    /// <summary>How often a request is let through to re-read usage while <see cref="ApiUsageLimit"/> refuses requests.</summary>
    public TimeSpan ApiUsageRecheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Timeout of a streamed upload (<c>CreateWithBlobAsync</c>, <c>UpdateWithBlobAsync</c>, and the provider's multipart saves),
    /// which sends the whole file within the request: used instead of <see cref="AttemptTimeout"/> and <see cref="TotalTimeout"/>.
    /// </summary>
    public TimeSpan UploadTimeout { get; set; } = TimeSpan.FromHours(1);
}
