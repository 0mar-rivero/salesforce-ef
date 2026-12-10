# Salesforce Entity Framework Core Provider

This is a pet project for building an Entity Framework Core provider for Salesforce.

- `Salesforce.Client`: Salesforce REST API client (authentication, SOQL queries with pagination, record create/update/delete, error mapping). No EF Core dependency.
- `Salesforce.EntityFrameworkCore`: the EF Core provider. It translates LINQ to SOQL and saves changes through the sObject REST API.

## Getting started

### 1. Create an External Client App / Connected App

Create a Connected App (or External Client App) with OAuth enabled and the `api` scope, then pick a flow:

- **Client credentials** (`Flow: ClientCredentials`): enable *Client Credentials Flow* and set a *Run As* user; queries and saves run as that user. Needs the consumer key and secret, and your **My Domain** URL (e.g. `https://yourdomain.my.salesforce.com`) as `DomainUrl`.
- **JWT bearer** (`Flow: JwtBearer`): enable *Use digital signatures* and upload a certificate; pre-authorize the user (*Admin approved users are pre-authorized*). Needs the consumer key, the username to act as, and the certificate's private key (`PrivateKey` as PEM text, or `PrivateKeyFile`). `DomainUrl` may be your My Domain or `https://login.salesforce.com`; requests are sent to the `instance_url` Salesforce returns. The JWT audience defaults to `https://test.salesforce.com` for sandbox domains and `https://login.salesforce.com` otherwise (override with `Audience`).

Keep secrets and keys out of source control, e.g. with `dotnet user-secrets` or environment variables. The configuration is validated on first use, and every problem is reported at once.

### 2. Configure the context

Option A: register the client from configuration and let EF Core resolve it (recommended for ASP.NET Core and the generic host):

```csharp
builder.Services.AddSalesforceClient(); // binds the "Salesforce" configuration section
builder.Services.AddDbContext<CrmContext>(options => options.UseSalesforce());
```

```json
{
  "Salesforce": {
    "DomainUrl": "https://yourdomain.my.salesforce.com",
    "ApiVersion": "67.0",
    "Authentication": { "Flow": "ClientCredentials", "ClientId": "...", "ClientSecret": "..." }
  }
}
```

Option B: configure the connection in code:

```csharp
options.UseSalesforce(sf =>
{
    sf.DomainUrl = "https://yourdomain.my.salesforce.com";
    sf.Authentication = new() { ClientId = clientId, ClientSecret = clientSecret };
});
```

For JWT bearer:

```json
"Authentication": { "Flow": "JwtBearer", "ClientId": "...", "Username": "integration@acme.com", "PrivateKeyFile": "/secrets/salesforce.key" }
```

Option C: pass your own `ISalesforceClient`, e.g. one using a different authentication flow: `options.UseSalesforce(client)`. Or register your own `ISalesforceAuthenticator` and leave `Authentication` unset.

### 3. Map entities

Entities map to sObjects by CLR type name and to fields by property name. Override either with explicit mappings:

```csharp
public class Invoice
{
    public string Id { get; set; } = null!;
    public decimal Amount { get; set; }
    public DateOnly DueDate { get; set; }
    public string? OwnerName { get; set; }
    public DateTime LastModifiedDate { get; set; }
}

modelBuilder.Entity<Invoice>(b =>
{
    b.ToSalesforceObject("Invoice__c");
    b.Property(i => i.Amount).HasSalesforceFieldName("Amount__c");
    b.Property(i => i.DueDate).HasSalesforceFieldName("Due_Date__c");
    b.Property(i => i.OwnerName).HasSalesforceFieldName("Owner.Name"); // relationship field, read-only
    b.Property(i => i.LastModifiedDate).IsConcurrencyToken();           // optimistic concurrency (see Saving)
});
```

- A string key mapped to the `Id` field is treated as server-generated. After `SaveChanges`, added entities get their Salesforce Id.
- System audit fields (`CreatedDate`, `CreatedById`, `LastModifiedDate`, `LastModifiedById`, `SystemModstamp`) are treated as store-generated: never sent on save, re-read after it.
- Map Salesforce **Date** fields to `DateOnly` and **Date/Time** fields to `DateTime` (UTC) or `DateTimeOffset`.
- Picklists can be mapped to `string` or to an `enum`. An enum member maps to the picklist value of the same name; for other values use `[JsonStringEnumMemberName("Closed Won")]` (or `[EnumMember(Value = "Closed Won")]`). The same mapping is used for reads, filters and saves, and a value with no matching member fails with a descriptive error.
- Salesforce **Time** fields map to `TimeOnly` or `TimeSpan` (a time of day).
- Make a property nullable if the Salesforce field can be blank; a null in a non-nullable property throws a descriptive error.
- Models are validated when they're built. Many-to-many navigations, inheritance, owned/complex types, shadow properties (other than foreign keys), duplicate field mappings and unsupported property types fail immediately, with a message describing the fix.

### 4. Relationships

Lookup and master-detail relationships map to ordinary EF Core navigations:

```csharp
public class Contact
{
    public string Id { get; set; } = null!;
    public string? LastName { get; set; }
    public string? AccountId { get; set; }   // the lookup field
    public Account? Account { get; set; }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public List<Contact> Contacts { get; set; } = [];
}
```

- A relationship must use a single string foreign key referencing the parent's `Id`.
- **Parent relationship names** are inferred from the foreign key field: `AccountId` → `Account`, `Parent__c` → `Parent__r`.
- **Child relationship names** default to the collection navigation's name (`Contacts`). Custom objects usually need an explicit name: `b.Navigation(p => p.Line_Items).HasSalesforceRelationshipName("Line_Items__r")`. The same method overrides a parent relationship name.
- Many-to-many relationships aren't supported: map the junction object as its own entity.

| LINQ | SOQL |
| --- | --- |
| `c.Account.Name` in `Where`, `OrderBy` or `Select` | `Account.Name` (up to Salesforce's five levels: `Account.Owner.Name`) |
| `Include(c => c.Account)`, `ThenInclude(...)` | parent fields in the same query |
| `Include(a => a.Contacts)`, including filtered includes (`Where`, `OrderBy`, `Take`) | a child subquery: `(SELECT ... FROM Contacts WHERE ...)` |
| `Where(a => a.Contacts.Any(c => ...))`, `!Any()` | semi-join / anti-join: `Id IN (SELECT AccountId FROM Contact WHERE ...)` |

Child subqueries are only supported on the queried object itself, not on joined parents. Large child result sets are paged automatically.

Saving a parent and its new children in one `SaveChanges` works: the children reference the parent's insert within the same composite request, and children are deleted before their parents.

## Querying

Supported LINQ, translated to SOQL:

| LINQ | SOQL |
| --- | --- |
| `Where` with `==`, `!=`, `<`, `<=`, `>`, `>=`, `&&`, `\|\|`, `!`, bool members, null checks | `WHERE` |
| `StartsWith`, `EndsWith`, `Contains` on strings | `LIKE` (wildcards in values are escaped) |
| `list.Contains(e.Field)` | `IN (...)`; long lists are split into several queries (see below) |
| `OrderBy` / `ThenBy` (and descending) | `ORDER BY` |
| `Take` / `Skip` | `LIMIT` / `OFFSET` |
| `Select` of members / anonymous types | only the fields used are selected; `Where`/`OrderBy` can follow the `Select` |
| `First`, `FirstOrDefault`, `Single`, `SingleOrDefault`, `Find` | `LIMIT 1` / `LIMIT 2` |
| `Count`, `LongCount`, `Any` | `SELECT COUNT()` |
| `Sum`, `Min`, `Max`, `Average` | `SELECT SUM(Amount) ...` |
| `GroupBy(...).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(...) })` | `GROUP BY`; a `Where`/`OrderBy` after the `Select` becomes `HAVING` / `ORDER BY COUNT(Id)` |
| `.Year`, `.Month`, `.Day`, `.DayOfYear`, `.Hour`, `.Date` of date fields | `CALENDAR_YEAR(CreatedDate)`, ..., `DAY_ONLY(CreatedDate)` (UTC) |
| `EF.Functions.DateLiteral("LAST_N_DAYS:30")` | the date literal; wrap in `DateOnly.FromDateTime(...)` for `DateOnly` properties |
| `query.IncludeDeleted()` | executes through `queryAll` (deleted and archived records) |

Results larger than one batch are paged automatically via `nextRecordsUrl`. Queries are tracked by default (identity resolution included); use `AsNoTracking()` for read-only queries.

Anything else (`Distinct`, arbitrary joins, returning whole groups, filtering after `Take`, methods without a SOQL equivalent) fails with EF Core's standard "could not be translated" exception. Add `AsEnumerable()` to evaluate the rest on the client.

Note that SOQL string comparisons are case-insensitive, unlike C#.

### Long queries

Queries are sent in the request URL, which Salesforce limits to about 16,000 characters. When a long `Contains()` list would exceed that, the query is split into several queries whose results are concatenated (or, for `Count`, summed). This is only done when it's equivalent: the query must not use `OrderBy`, `Take`/`Skip` or aggregates, and the `Contains()` must be combined with other filters using `&&`. Otherwise the query fails with an explanation instead of sending a request Salesforce would reject.

### Async and sync

Prefer the async APIs (`ToListAsync`, `SaveChangesAsync`). Synchronous calls work too: they run their HTTP calls on the thread pool, so they can't deadlock under a synchronization context (UI threads, classic ASP.NET), but they block a thread while waiting.

## Saving

`SaveChanges` sends all changes in one [Composite API](https://developer.salesforce.com/docs/atlas.en-us.api_rest.meta/api_rest/resources_composite_composite.htm) request with `allOrNone`, so **either every change is saved or none is**:

- Added → `POST sobjects/{Object}` (null properties are omitted so Salesforce applies defaults)
- Modified → `PATCH sobjects/{Object}/{Id}` with only the modified properties
- Deleted → `DELETE sobjects/{Object}/{Id}`

Store-generated fields such as `LastModifiedDate` are read back within the same request, so tracked entities stay current.

The Composite API allows 25 operations per request (an insert or update with store-generated fields counts as two). Larger saves are split into several requests: each is atomic, but a failure in a later request does not roll back earlier ones. A `SalesforceEventId.SaveSpansMultipleRequests` warning is logged when this happens. If a later request fails, the entities saved by earlier requests are marked as saved (with their new Ids), so calling `SaveChanges` again only retries the rest.

Removing an entity and adding a new instance with the same `Id` updates the record, replacing every writable field.

Salesforce errors surface as `DbUpdateException` whose inner exception is a `SalesforceApiException` carrying the error code (e.g. `REQUIRED_FIELD_MISSING`). Transactions (`BeginTransaction`) are not supported.

### Optimistic concurrency

Mark a `DateTime`/`DateTimeOffset` property mapped to `LastModifiedDate` (or `SystemModstamp`) with `IsConcurrencyToken()`. Updates and deletes then send `If-Unmodified-Since`, and a record changed or deleted by someone else since it was loaded fails with `DbUpdateConcurrencyException`. Without a token, saves are last-write-wins.

The header has one-second precision: a competing change within the same second as the version you loaded is not detected.

## Logging and diagnostics

The provider logs through EF Core's logging (`LogTo`, `ILoggerFactory`, diagnostic listeners):

| Event | Level | |
| --- | --- | --- |
| `SalesforceEventId.ExecutedQuery` | Information | SOQL text and duration. Values appear as `:parameter` placeholders unless `EnableSensitiveDataLogging()` is on |
| `SalesforceEventId.ExecutedNextRecords` | Debug | Each further page of a large result |
| `SalesforceEventId.ExecutedSave` | Information | Each composite request: operations, objects and fields (record Ids only with sensitive data logging) |
| `SalesforceEventId.SaveSpansMultipleRequests` | Warning | A save that isn't fully atomic (see above) |

Failed queries are logged with EF Core's standard `CoreEventId.QueryIterationFailed`.

## Retries, timeouts and API limits

`SalesforceConfig.Resilience` controls the HTTP pipeline:

- **Retries:** queries (GET) are retried on transient failures (5xx, 408, 429, network errors) with exponential backoff, 3 attempts by default. Writes are **never** retried, because a lost response doesn't mean the write didn't happen.
- **Timeouts:** 2 minutes per attempt and 5 minutes overall by default.
- **API limits:** the org's daily API usage from the `Sforce-Limit-Info` header is available from the `SalesforceApiLimits` service (`context.GetService<SalesforceApiLimits>()` when using `UseSalesforce(config)`). A warning is logged when usage crosses `ApiUsageWarningThreshold` (90% by default).

## Development

### Building the Solution

```powershell
dotnet build salesforce-ef.slnx
```

### Running Tests

Tests use a mocked Salesforce client or mocked HTTP handlers; no org is needed.

```powershell
dotnet test salesforce-ef.slnx
```

The EF Core specification tests (`Northwind*`) run against a mock that returns no rows, so most of them fail by design. They track which query shapes translate, not result correctness.

CI (`.github/workflows/ci.yml`) builds and runs the tests on every push to `master`/`initial` and on pull requests. It excludes the specification suite until its fixture is fixed:

```powershell
dotnet test salesforce-ef.slnx --filter "FullyQualifiedName!~Salesforce.EntityFrameworkCore.Query."
```

### Live tests

Tests in `tests/Salesforce.EntityFrameworkCore.Tests/Live` run against a real org and are skipped unless enabled. They create, update and delete `Account` and `Contact` records named `efcore-live-*` and clean them up afterwards. **Use a sandbox or developer org.**

| Variable | |
| --- | --- |
| `SALESFORCE_LIVE_TESTS` | `1` to enable |
| `SALESFORCE_DOMAIN_URL` | My Domain URL, e.g. `https://yourdomain.my.salesforce.com` |
| `SALESFORCE_CLIENT_ID` | Consumer key of an app with the client credentials flow enabled |
| `SALESFORCE_CLIENT_SECRET` | Consumer secret |
| `SALESFORCE_API_VERSION` | Optional, defaults to `67.0` |
| `SALESFORCE_JWT_USERNAME` | Optional: also test the JWT bearer flow as this user (same consumer key) |
| `SALESFORCE_JWT_PRIVATE_KEY_FILE` | Optional: PEM private key for the JWT bearer test |

The Run As user needs create/edit/delete permission on Account and Contact.

```powershell
$env:SALESFORCE_LIVE_TESTS = "1"   # plus the connection variables
dotnet test salesforce-ef.slnx --filter "Category=Live"
```

## Roadmap

See [ROADMAP.md](ROADMAP.md).
