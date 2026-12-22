# Agent Notes

## Project Intent

This repository is intended to become an Entity Framework Core provider for Salesforce. Keep the provider boundary clean: Salesforce API concerns should be isolated from EF Core query translation, metadata, and provider services.

## Current State

- Solution file: `salesforce-ef.slnx`
- Projects: the API clients `Sussman.Salesforce.*`, the provider `Sussman.EntityFrameworkCore.Salesforce` (and `.Design`, `.Tool`, `.PubSub`, `.Schema`, `.Testing`), the Aspire integrations `Sussman.Aspire.*.Salesforce`, the tests `Sussman.Salesforce.Tests` and `Sussman.EntityFrameworkCore.Salesforce.Tests`. Package IDs, assemblies and namespaces match; extension methods on EF Core, DI and hosting types go in the conventional `Microsoft.*` (and `Aspire.Hosting`) namespaces.
- Target framework: `net10.0`
- Nullable reference types and implicit usings are enabled.

## Proposed Solution Layout

Use separate projects for the Salesforce transport/client layer, the EF Core provider layer, and their tests:

- `Sussman.Salesforce.Core`, `Sussman.Salesforce.Rest`, `Sussman.Salesforce.Bulk`, `Sussman.Salesforce.PubSub`, `Sussman.Salesforce.Tooling`, `Sussman.Salesforce.Reports` (and one package per further Salesforce API)
  - Core owns configuration, authentication, the HTTP pipeline (API versioning, retries, limits, telemetry) and error mapping; each API package owns one Salesforce API (REST, Bulk API 2.0, Pub/Sub, ...) and registers its client on `services.AddSalesforce()`.
  - Should not reference EF Core.
- `Sussman.EntityFrameworkCore.Salesforce`
  - Owns EF Core provider integration, query translation, type mapping, migrations behavior if supported, change tracking/write behavior, and `DbContextOptionsBuilder` extensions.
  - May depend on the API packages it uses.
- `Sussman.Salesforce.Tests`
  - Unit and integration-style tests for the Salesforce client layer.
  - Prefer mocked HTTP handlers for deterministic behavior.
- `Sussman.EntityFrameworkCore.Salesforce.Tests`
  - Provider tests for model building, query translation, generated SOQL, type mapping, and save behavior.

Consider adding these later if the project grows:

- `Sussman.EntityFrameworkCore.Salesforce.Abstractions`
  - Only if shared public contracts become necessary and are stable enough to justify a separate package.
- `Sussman.EntityFrameworkCore.Salesforce.Design`
  - Only if EF Core design-time services are needed for tooling integration.
- `samples/`
  - Small runnable examples showing connection setup, entity configuration, querying, and writes.

## Design Guidance

- Treat Salesforce as a remote API, not a relational database. Avoid leaking relational assumptions into the client layer.
- Keep SOQL generation testable without making live Salesforce calls.
- Prefer explicit mappings for Salesforce object names, field names, ID fields, relationships, and unsupported CLR/EF concepts.
- Make unsupported EF Core operations fail clearly with actionable exceptions.
- Keep authentication pluggable. Do not bake a single OAuth flow into the EF provider.
- Avoid storing secrets in source files, test data, or committed configuration.

### Public API rules

After 0.1.0 the public API only grows, so its shape has to allow growing:

- A record that mirrors a Salesforce payload (a describe, an event, a report's component) and has six or more members, or is likely to get more, has `init` properties, not a positional parameter list. Small closed types (a name and a value) stay positional.
- A positional list never changes after 0.1.0: adding, removing or reordering a parameter breaks the constructor and `Deconstruct`. Add an `init` property in the record's body instead.
- Failures of the service or its answers are `SalesforceException`s, timeouts `TimeoutException`s, and other libraries' exceptions only inner ones; writes through EF Core throw `DbUpdateException`. Misuse is `ArgumentException`/`InvalidOperationException` (see `docs/errors.md`).
- A property added after 0.1.0 is never `required`. In a type read from JSON, only what every response has is `required`: the deserializer throws without it.
- Source-generated JSON ignores an `init` property's initializer (`= true`) when the JSON leaves the property out. Give such a type an internal `[JsonConstructor]` with those defaults, as `SalesforceFieldDescription` does (its parameters are named as the properties).
- Client interfaces (`ISalesforceClient`, ...) may get members in a minor version, with a default body that throws `NotSupportedException` (see `docs/compatibility.md`).
- No tuples in public signatures: use a small named record.
- Results say `IsSuccess`, and their `Errors` list is never null. `PublicApiTests` checks this and the tuples.
- A type that holds a secret doesn't print it in `ToString()` (`SalesforceSecret.Redact`).

## Testing Guidance

- Use fast unit tests for query translation and client request construction.
- Use mocked `HttpMessageHandler` or equivalent test infrastructure for API tests.
- **Specification Tests**: Use the EF Core specification test suite for long-term compatibility. 
    - Base classes are in `Microsoft.EntityFrameworkCore.Specification.Tests`.
    - Infrastructure is in `tests/Sussman.EntityFrameworkCore.Salesforce.Tests/TestUtilities`.
    - Implement new test classes by inheriting from `*QueryTestBase` and using `NorthwindQuerySalesforceFixture`.
    - The fixture maps Northwind's string-keyed relationship as a Salesforce lookup: `Customer.CustomerID` is the `Id` field, `Order.Customer` the parent relationship `Customer` and `Customer.Orders` the child relationship `Orders`. Relationships with int, uint or composite keys (OrderDetails, Product, Employee.Manager), which no Salesforce relationship can have, are removed in `OnModelCreating`.
    - Unlike a real org, which rejects `LIKE` of an Id or a lookup (`INVALID_QUERY_FILTER_OPERATOR`) and where the provider refuses `StartsWith`/`EndsWith`/`Contains` of one, the fixture lets them through for keys and foreign keys (`CustomerID.StartsWith("A")`, which hundreds of the suite's tests use to filter while testing something else): it sets the internal model annotation `Sussman:Specification:LikeOfKeys` (`SoqlTranslator.SpecificationLikeOfKeysAnnotation`, for this fixture only), and `InMemorySoqlExecutor` evaluates such a `LIKE` with case, as LINQ does. Northwind's keys (`"ALFKI"`) aren't Salesforce Ids; the other Id rules still apply.
    - `InMemorySoqlExecutor` follows relationship paths (`Customer.City`, a missing parent as `"Customer": null`) and evaluates child subqueries (`"Orders": null` when there are none), and rejects what Salesforce rejects (a child relationship followed twice, child subqueries in a grouped query).
- Put live Salesforce tests behind an explicit opt-in environment variable and document required environment variables before adding them.
- Add regression tests whenever fixing translation, mapping, or API error-handling bugs.

## Development Commands

From the repository root:

```powershell
dotnet restore salesforce-ef.slnx
dotnet build salesforce-ef.slnx
dotnet test salesforce-ef.slnx
```

## Repository Hygiene

- Do not commit `bin/`, `obj/`, local IDE state, secrets, or generated credentials.
- Keep public APIs small until the provider shape is proven by tests.
- After changing the public API of a library, and after rebasing such a change, run `python eng/update-public-api.py` and commit the `PublicAPI.Unshipped.txt` files: CI fails on an unrecorded change (`RS0016`, `RS0017`). See `docs/development.md`.
- The packages depend on each other's exact version (`Directory.Build.targets`), so they're always released together.
- Prefer source-compatible changes while the package surface is still emerging, but document intentional breaking changes in `CHANGELOG.md` (and on the affected page in `docs/`). User documentation lives in `docs/` (index: `docs/README.md`); the root `README.md` keeps the quick start, which `ReadmeExampleTests` checks, and the package table. It is also the NuGet package readme, so its links are absolute GitHub URLs.
