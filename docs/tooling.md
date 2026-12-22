# Setting up the org (Tooling API)

`Sussman.Salesforce.Tooling` changes the org's setup from code, e.g. in a deployment step or test fixture:

```csharp
using Sussman.Salesforce.Tooling;

var tooling = services.GetRequiredService<ISalesforceToolingClient>();   // AddSalesforce().AddToolingClient()

// Change Data Capture for an object (idempotent), and back off.
await tooling.EnableChangeDataCaptureAsync("Invoice__c");

// A custom field, made visible to the API user through a permission set.
if (await tooling.FindCustomFieldAsync("Account", "Erp_Key__c") == null)
{
    await tooling.CreateCustomFieldAsync(new SalesforceCustomField("Account", "Erp_Key__c", "ERP Key") { Length = 40, ExternalId = true, Unique = true });
}
await tooling.GrantFieldAccessAsync("Integration_Access", "Account", "Erp_Key__c");
await tooling.AssignPermissionSetAsync("Integration_Access");    // the API user by default

// Anonymous Apex: compile problems and exceptions are in the result.
var result = await tooling.ExecuteAnonymousAsync("Database.executeBatch(new RecalculateScores());");

// Any tooling object: queries and records (ApexClass, CustomField, ...).
var classes = await tooling.QueryAsync("SELECT Id, Name FROM ApexClass WHERE NamespacePrefix = null");

// What the Tooling API can't create (objects, Platform Events): a Metadata API deployment of source files.
var deployment = await tooling.DeployMetadataAsync(new Dictionary<string, string>
{
    ["package.xml"] = packageXml,                       // <types><members>Order_Shipped__e</members><name>CustomObject</name></types>
    ["objects/Order_Shipped__e.object"] = objectXml     // <CustomObject> with eventType, fields, ...
});
if (!deployment.IsSuccess) { /* deployment.Failures: component, problem */ }
```

Metadata changes need the API user's permissions (Customize Application, Modify All Data, Author Apex). Apex classes can be created this way in sandboxes and developer orgs, not in production.

## Retrieving metadata

Read components from the org as source files, e.g. to back them up or compare two orgs:

```csharp
var retrieved = await tooling.RetrieveMetadataAsync([new("ApexClass", "OrderService"), new("CustomObject", "Account"), new("Flow", "*")]);
var source = retrieved["classes/OrderService.cls"]?.Text;
var root = Path.GetFullPath("force-app");
foreach (var file in retrieved.Files)                 // objects/Account.object, flows/..., package.xml
{
    var target = Path.GetFullPath(Path.Combine(root, file.Path));
    if (!target.StartsWith(root + Path.DirectorySeparatorChar)) continue;   // only under the folder
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.WriteAllBytes(target, file.Content);
}
foreach (var problem in retrieved.Problems)           // e.g. a component that doesn't exist
    Console.WriteLine(problem);
```

- **Components:** each one is a Metadata API type and a name; `*` retrieves every component of the type.
- **Results:** the files' paths are as in a project's source (`singlePackage`). Components that weren't retrieved are in `Problems`, not thrown. A retrieve that fails as a whole throws with Salesforce's reason.
- **How it runs:** only the Metadata API's SOAP endpoint can retrieve, and the client calls it with the connection's sign-in. It waits for the retrieve, up to `Timeout` (10 minutes by default); a failed status check (a network error, a timeout) is checked again. Past the timeout, or when cancelled, it throws naming the retrieve, which keeps running in Salesforce (after a timeout, a `SalesforceOperationTimeoutException` with its `OperationId`).

## Running Apex tests

Run the org's Apex tests and wait for them, e.g. in CI against a sandbox:

```csharp
var run = await tooling.RunTestsAsync(["OrderServiceTest", "InvoiceTest"]);   // or tooling.RunLocalTestsAsync()
foreach (var failure in run.Failures)
    Console.WriteLine($"{failure.ClassName}.{failure.MethodName}: {failure.Message} ({failure.StackTrace})");
foreach (var coverage in run.Coverage)
    Console.WriteLine($"{coverage.Name}: {coverage.Percent:0}%");
```

- **Failing tests don't throw:** check `run.IsSuccess`. It's false if a test failed, a class couldn't run (it didn't compile, or the run was aborted: `run.Errors`), or no test ran.
- **Timeout and cancellation:** a run past `Timeout` (10 minutes by default) throws a `SalesforceOperationTimeoutException` (a `TimeoutException`) whose `OperationId` is its job's Id. A cancelled call throws an `OperationCanceledException` naming it too. Either way the run keeps going in Salesforce (see Setup > Apex Test Execution).
- **Coverage** is the test classes' latest coverage, merged per class: a line any of their tests covered counts as covered. Salesforce keeps only the latest per test method, so a run of the same classes finishing right after this one would show its own. Set `IncludeCoverage = false` to skip reading it.

## Debug logs

Turn on Apex debug logs for a while, e.g. to see why a trigger or a validation rule refuses a save, then read them:

```csharp
var started = DateTimeOffset.UtcNow;
var flag = await tooling.StartDebugLogsAsync(duration: TimeSpan.FromMinutes(15));   // the API user, by default
// ... the requests to look at ...
foreach (var log in await tooling.GetDebugLogsAsync(flag.UserId, since: started))
    Console.WriteLine(await tooling.ReadDebugLogAsync(log.Id));
await tooling.StopDebugLogsAsync(flag.UserId);
```

- **The trace flag:** `StartDebugLogsAsync` sets a user trace flag, for up to 24 hours, at the levels you pass (`SalesforceDebugLevels`: Apex code at `DEBUG` by default). Each set of levels gets a debug level of its own (`Sussman_Debug_...`), so flags with different levels don't change each other's.
- **Existing flags:** a flag it set before is updated. A user already logged by a flag set up otherwise (in Setup, by an admin) is left alone, and starting fails, saying until when. `StopDebugLogsAsync` deletes only the flags it set up.
- **Keeping logs:** Salesforce keeps logs for about a day, and a limited amount in total. Delete the ones you've read with `DeleteDebugLogsAsync`.
