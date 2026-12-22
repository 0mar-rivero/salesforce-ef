# API compatibility

From 0.1.0, what a minor version may change in the API clients (`Sussman.Salesforce.*`), and how to write code it doesn't break.

- **Client interfaces** (`ISalesforceClient`, `ISalesforceBulkClient`, `ISalesforceSoapClient`, `ISalesforceToolingClient`, `ISalesforceGraphQLClient`, `ISalesforceReportsClient`, `ISalesforcePubSubClient`, `ISalesforceSyncClient`, `ISalesforceTokenProvider`) are implemented by this library. Minor versions may add members, so mock them (NSubstitute, Moq) rather than implementing them. An added member has a default body that throws `NotSupportedException`, so a class that does implement or wrap one still compiles and loads, but doesn't pass the new calls on.
- **`ISalesforceAuthenticator` and `ISalesforceUserContext`** are for your app to implement. A member added to them has a default that keeps today's behavior.
- **Records** that mirror a Salesforce payload (`SalesforceFieldDescription`, `SalesforceEvent`, `SalesforceDebugLog`, ...) have `init` properties and may get more, which are never `required`. In tests, build them with an object initializer: `new SalesforceFieldDescription { Name = "Name", Type = "string" }`. Records with a positional parameter list (`SalesforceError`, `SalesforceChildRelationship`, ...) keep that list.
- **`.Internal` namespaces** (`Sussman.EntityFrameworkCore.Salesforce.Query.Internal`, ...) aren't supported API, and may change in any release.
- **[Experimental APIs](experimental.md)** may change in any release.
