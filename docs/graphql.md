# GraphQL API

`Sussman.Salesforce.GraphQL` runs GraphQL queries: several objects, their parents and children, filters, ordering, cursors and aggregates in one request, as the calling user sees them (field-level security and sharing apply):

```csharp
var graphql = services.GetRequiredService<ISalesforceGraphQLClient>();   // AddSalesforce().AddGraphQLClient()
var response = await graphql.ExecuteAsync("""
    query accounts($name: String) {
      uiapi { query { Account(where: { Name: { like: $name } }, first: 50) {
        edges { node { Id Name { value } Owner { Name { value } } Contacts { edges { node { LastName { value } } } } } }
        totalCount pageInfo { hasNextPage endCursor }
      } } }
    }
    """, new { name = "Acme%" });

foreach (var account in response.Records("Account"))   // flattened: { "Id": ..., "Name": "Acme", "Owner": { "Name": ... }, "Contacts": [ ... ] }
    Console.WriteLine($"{account.GetProperty("Name")}: {account.GetProperty("Contacts").GetArrayLength()} contacts");
var next = response.NextCursor("Account");             // pass as after: for the next page, null on the last
```

- **The raw response:** `response.Data` is the JSON exactly as Salesforce returned it.
- **Flattened records:** `Records(objectName)` unwraps `edges`/`node` and each field's `{ value }`. It reads record queries (`uiapi { query { ... } }`) and aggregate queries (`uiapi { aggregate { ... } }`). A child connection's count and cursor stay in `Data`.
- **Retries:** GraphQL requests are POSTs, so transient failures aren't retried.
- **Errors:** an unknown field or invalid syntax throws a `SalesforceGraphQLException` with Salesforce's errors (type, message, line and column).
