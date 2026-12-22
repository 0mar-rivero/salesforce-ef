# Mapping the model

## Entities and fields

The mapping methods come with `using Microsoft.EntityFrameworkCore;`. The attributes and types such as `SalesforceGeolocation` need `using Sussman.EntityFrameworkCore.Salesforce;`.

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

Or with attributes, which fluent configuration overrides (`IsSalesforcePicklist(false)` unmarks a `[SalesforcePicklist]`). An attribute where it would have no effect (a navigation, an unmapped member or field, a property's backing field, `[SalesforcePicklist]`, `[SalesforceGroupable]`, `[SalesforceFilterable]` or `[SalesforceSortable]` on a complex property rather than its members) fails model validation instead of being ignored:

```csharp
[SalesforceObject("Invoice__c")]
public class Invoice
{
    public string Id { get; set; } = null!;
    [SalesforceField("Amount__c")] public decimal Amount { get; set; }
    [SalesforceField("Erp_Key__c"), SalesforceExternalId] public string? ErpKey { get; set; }
    [SalesforceField("Status__c"), SalesforcePicklist] public string? Status { get; set; }
    [SalesforceField("Paid_At__c"), SalesforceGroupable(false)] public DateTime? PaidAt { get; set; }
    [SalesforceField("Partner__c"), SalesforceReference] public string? PartnerId { get; set; }
    [SalesforceGroupable(false), SalesforceFilterable(false), SalesforceSortable(false)] public string? Description { get; set; } // long text area
    [ConcurrencyCheck] public DateTime LastModifiedDate { get; set; }
}
```

- A string key mapped to the `Id` field is treated as server-generated. After `SaveChanges`, added entities get their Salesforce Id.
- System audit fields (`CreatedDate`, `CreatedById`, `LastModifiedDate`, `LastModifiedById`, `SystemModstamp`) are treated as store-generated: never sent on save, re-read after it.
- Map Salesforce **Date** fields to `DateOnly` and **Date/Time** fields to `DateTime` (UTC) or `DateTimeOffset`.
- Picklists can be mapped to `string` or to an `enum`. An enum member maps to the picklist value of the same name; for other values use `[JsonStringEnumMemberName("Closed Won")]` (or `[EnumMember(Value = "Closed Won")]`). The same mapping is used for reads, filters and saves, and a value with no matching member fails with a descriptive error.
  - **Range comparisons:** Salesforce compares picklists as text, and evaluates their ranges inconsistently (checked in an org: `StartDay < 'M'` counts the records without a value, but `StartDay = null AND StartDay < 'M'` counts none; `NOT (CountryCode > 'M')` counts records that are `> 'M'`). So a range of an enum picklist (`c.Level > Level.Mid`) fails translation, and so does a text range (`string.Compare(a.Industry, "M") < 0`, `CompareTo`) of a `string` property marked with `IsSalesforcePicklist()` or `[SalesforcePicklist]` (also on a complex type's member): compare them for equality or list the values (`new[] { "Hot", "Warm" }.Contains(a.Rating)`). Ordering by them is sent as written, and Salesforce sorts a picklist in its values' order in the field's definition, not alphabetically: an enum declared in that order (as scaffolded) sorts the same on the client and in the in-memory org, and so does a `string` picklist whose values are listed in that order, `IsSalesforcePicklist("Hot", "Warm", "Cold")` or `[SalesforcePicklist("Hot", "Warm", "Cold")]` (see [Querying](querying.md)); without them it sorts as text there. Listing one twice (as SOQL's `=` compares text), an empty one, or values on an enum or a non-string fails model validation; compiled models carry them. The scaffolder marks the picklists it maps to strings (and an address's `StateCode`/`CountryCode` with state and country picklists, `ComplexProperty(..., c => c.Property(a => a.CountryCode).IsSalesforcePicklist())`); the model can't tell otherwise, and `ValidateSalesforceModelAsync` warns about unmarked ones.
  - **An enum mapped to a text field** (not a picklist), in a hand-written model (the scaffolder maps only picklists to enums): mark it with `IsSalesforcePicklist(false)`. Salesforce sorts a text field as text, and so do the in-memory org and the groups of a final `GroupBy` ordered by it then (unmarked, they sort the enum in its order, as Salesforce sorts a picklist); `EnsureSalesforceSchemaAsync` creates a text field for it. Its ranges are still refused: Salesforce compares the text, which isn't the enum's order LINQ compares. `ValidateSalesforceModelAsync` warns about an unmarked enum on a text field, and a marked one on a picklist.
- **Value converters** (`HasConversion<string>()` of an enum, which stores its member names, not its picklist values; an explicit `ValueConverter` such as `EnumToStringConverter<T>`; `HasConversion<int>()` of an enum into a number field; a typed Id, which is read and compared, though saves other than the Bulk API's need a `string` key) apply wherever the property is read or written: entities (also through a complex type's member), projections, the values of filters (`Where(l => l.Rating == Rating.Hot)` sends `Rating__c = 'Hot'`) and saves get the converter's provider value, against an org and the in-memory org. A blank field is null, or fails naming the property when it's non-nullable, unless the converter converts nulls (`convertsNulls: true`), which then gets it. EF Core's own conversions are used as they are: `HasConversion<string>()` of a `bool` stores `1` and `0`, not `true`/`false`.
- **Fields Salesforce can't group by** (`groupable: false` in the describe): date/times, numbers with decimals, currencies, percents, long text areas, auto-numbers (checked in an org: `GROUP BY Amount`, `CreatedDate`, `TotalOpportunityQuantity`, `Description` and `CaseNumber` fail with `MALFORMED_QUERY` "field 'Amount' can not be grouped in a query call"). Mark them with `IsSalesforceGroupable(false)` or `[SalesforceGroupable(false)]` (a complex type's member, such as an address's `Latitude`, with `c.Property(a => a.Latitude).IsSalesforceGroupable(false)`), and the provider refuses what it would send as their `GROUP BY` before sending it, saying what to write instead: a `GroupBy` by one with a `Select` of aggregates, `Distinct` of one, `Rollup`/`Cube`. A part of a date/time groups (`GroupBy(o => o.CreatedDate.Year)`, `CALENDAR_YEAR`; `.Date`, `DAY_ONLY`), aggregates of them work, and a final `GroupBy` (returning the groups) groups the rows on the client. The scaffolder marks the fields the describe says can't be grouped; properties mapped to `CreatedDate`, `LastModifiedDate` and `SystemModstamp` (also a parent's, `Owner.CreatedDate`) are marked by convention (`IsSalesforceGroupable()` unmarks one); `ValidateSalesforceModelAsync` lists an entity's unmarked ones in one warning.
- **Fields Salesforce can't filter on or sort by** (`filterable`/`sortable: false` in the describe): long text areas (`Description`, neither), some computed fields (`Opportunity.HasOpenActivity`, neither, though it groups), `Case.Comments` (sorted, not filtered). Checked in an org: a condition on one in `WHERE` or `HAVING` (also a parent's, `Account.Description`, or in a semi-join's subquery) fails with `INVALID_FIELD` "field 'Description' can not be filtered in a query call", an `ORDER BY` with `MALFORMED_QUERY` "field 'Description' can not be sorted in a query call"; in a child subquery (`(SELECT Id FROM Contacts WHERE Description = 'x')`) only once the query returns parent records, so such a query works on an empty org and fails later. Mark them with `IsSalesforceFilterable(false)` and `IsSalesforceSortable(false)`, or `[SalesforceFilterable(false)]` and `[SalesforceSortable(false)]` (a complex type's member with `c.Property(...)`), and the provider refuses before sending: a `Where` with a condition on one (also a parent's field, children's in `Any`, `Count(...)` or a projection, `Count`/`Any`/`All`/`First` with a condition, a `Where` of the groups after `GroupBy(...).Select(...)`, which is `HAVING`), and an `OrderBy`/`ThenBy` by one (also of children and of groups; `Last` reverses an ordering the provider already refused), saying to filter or sort on the client after `AsEnumerable()`. Selecting them works. A date function of one fails as the field does (checked in an org: `CALENDAR_YEAR(CreatedDate)` and `DAY_ONLY(CreatedDate)` of a `CreatedDate` that can't be filtered, `ActivityFieldHistory`'s), so functions and aggregates of a marked field are refused too, except `DISTANCE` of a location, whose compound field can't be filtered itself but whose distance can (checked in an org). A `Where` of a final `GroupBy`'s groups on such a key (`GroupBy(o => o.HasOpenActivity).Where(g => g.Key)`), which the provider otherwise sends as a `WHERE` of the rows, filters the groups on the client. The scaffolder marks the fields the describe says can't be filtered or sorted, and `ValidateSalesforceModelAsync` warns about unmarked ones, and about a marker on a field Salesforce can filter or sort. Nothing is marked by convention: a hand-written model gets the markers from the validation's warnings. Unmarked, such a query is sent, and fails with Salesforce's error naming the field (the in-memory org evaluates it).
- **Lookups:** the values of a lookup field (`reference` in the describe) are record Ids, which Salesforce compares as Ids (a 15-character Id matches its 18-character form), and text ignoring case. That matters where the provider compares them on the client (`CompareTextOnClient()`), and for comparisons that differ for Ids and text: `Equals` with a `StringComparison` and `StartsWith`/`EndsWith`/`Contains`, which Salesforce rejects of an Id (see [How Salesforce compares text](querying.md#how-salesforce-compares-text)). The key and foreign keys are lookups; mark the others with `IsSalesforceReference()` or `[SalesforceReference]` (a lookup without a relationship in the model, `OwnerId` without a `User` entity, `Partner__c`), and text fields named like lookups with `IsSalesforceReference(false)` (`JigsawContactId`). An unmarked field whose name ends in `Id` is taken for a lookup by `CompareTextOnClient()`, and those comparisons of it are refused, saying to mark it. The scaffolder marks both, and `ValidateSalesforceModelAsync` reports unmarked ones (and, in a context with `CompareTextOnClient()`, lookups named otherwise).
- **Multi-select picklists** map to a collection of strings (`string[]`, `List<string>`, `HashSet<string>` or an interface they implement) or to a `[Flags]` enum whose single-bit members are the values (named as for picklists). The stored `Golf;Tennis` reads as `["Golf", "Tennis"]` or `Interest.Golf | Interest.Tennis`, and a blank field as an empty collection or `0`. Changes inside a collection (`contact.Interests.Add("Golf")`) are detected. In filters, `c.Interests.Contains("Golf")` and `c.Interests.HasFlag(Interest.Golf | Interest.Tennis)` become `INCLUDES ('Golf')` and `INCLUDES ('Golf;Tennis')` (both values), and their negations `EXCLUDES`.
- **Record types:** `HasSalesforceRecordType("Enterprise")` maps an entity to the records of one record type (by developer name). Its queries add `RecordType.DeveloperName = 'Enterprise'`, including child collections and inner joins; an included parent of another record type reads as `null`. Inserts set `RecordTypeId` (looked up once per context and object, unless the entity sets it). Map more entity types to the same object for its other record types, or one without a record type for all its records. Upserts set it too, which moves a matched record to that record type. `FromSoql` text isn't restricted to the record type, and an entity mapped to a record type can't be a polymorphic lookup's parent (SOQL can't check its record type), which fails with an explanation.

  ```csharp
  modelBuilder.Entity<EnterpriseAccount>().ToSalesforceObject("Account").HasSalesforceRecordType("Enterprise");
  ```
- **Record types as inheritance:** derive a class per record type from the object's class, and each record is materialized as its record type's class:

  ```csharp
  public class Account { public string Id { get; set; } = null!; public string? Name { get; set; } }
  public class EnterpriseAccount : Account { public string? Tier { get; set; } }      // Tier__c
  public class SmallBusinessAccount : Account { public int? Employees { get; set; } } // NumberOfEmployees

  modelBuilder.Entity<EnterpriseAccount>().HasSalesforceRecordType("Enterprise");
  modelBuilder.Entity<SmallBusinessAccount>().HasSalesforceRecordType("Small_Business");

  var accounts = await context.Accounts.ToListAsync();                    // EnterpriseAccount, SmallBusinessAccount or Account
  var enterprise = await context.Set<EnterpriseAccount>().ToListAsync(); // WHERE RecordType.DeveloperName = 'Enterprise'
  ```

  The discriminator is the record's `RecordType.DeveloperName` (configured by the provider; it's never written). Every concrete derived class needs a record type, and each record type maps to one class. A concrete root without one holds the records of every other record type (and of none); an abstract root returns only its derived types' record types (`IN (...)`). Derived classes map to the root's object, and their properties to fields of that object. `OfType<T>()`, `e is T`, casts to read a derived property (`((EnterpriseAccount)a).Tier`), includes, child collections, search and saves work as for other entities; inserts set `RecordTypeId`. Filters on a derived property through a cast also check the record type. `FromSoql` over a hierarchy must select `RecordType.DeveloperName` and every type's fields. As a polymorphic lookup's parent, the root is loaded as the root class (TYPEOF can't read the record type), and derived classes can't be parents. The scaffolder generates a class per active record type with `--record-types`.
- Salesforce **Time** fields map to `TimeOnly` or `TimeSpan` (a time of day).
- Make a property nullable if the Salesforce field can be blank; a null in a non-nullable property throws a descriptive error.
- Compound fields such as addresses map to complex types whose members are the component fields:

  ```csharp
  public record Address { public string? Street { get; set; } public string? City { get; set; } public string? PostalCode { get; set; } }

  modelBuilder.Entity<Account>().ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing"); // BillingStreet, BillingCity, ...
  ```

  Members can be filtered, ordered, projected and saved like other properties (`Where(a => a.BillingAddress.City == "Paris")`). Use `HasSalesforceFieldName` on a member for other names. Complex properties must be required; collections of complex types aren't supported.
- Geolocation fields map to `SalesforceGeolocation` (`Latitude`, `Longitude`). A property maps to the custom field named after it (`Location` → `Location__Latitude__s`, `Location__Longitude__s`); name another with `ComplexProperty(s => s.Depot).HasSalesforceGeolocation("Depot_Location__c")`. `EF.Functions.Distance` queries distances from a geolocation, or an address, to a point:

  ```csharp
  public SalesforceGeolocation Location { get; set; } = new();

  var nearby = await context.Stores
      .Where(s => EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers) < 20)   // SOQL allows < and >
      .OrderBy(s => EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers))
      .Select(s => new { s.Name, Km = EF.Functions.Distance(s.Location, lat, lon, SalesforceDistanceUnit.Kilometers) })
      .ToListAsync();
  ```

  The scaffolder generates custom geolocations as `SalesforceGeolocation` properties (unless addresses are flattened).
- Models are validated when they're built. Many-to-many navigations, inheritance other than record types, owned/complex types, shadow properties (other than foreign keys), duplicate field mappings and unsupported property types fail immediately, with a message describing the fix.

## Relationships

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
| `Include(c => c.Account)`, `ThenInclude(...)` | parent fields in the same query. Not a parent's children (`Include(o => o.Account).ThenInclude(a => a.Contacts)`): SOQL's child subqueries are only of the queried object, so it fails saying to query the parent with its children, or to load them with `Entry(...).Collection(...).LoadAsync()` |
| `Include(a => a.Contacts)`, including filtered includes (`Where`, `OrderBy`, `Take`) | a child subquery: `(SELECT ... FROM Contacts WHERE ...)` |
| `Where(a => a.Contacts.Any(c => ...))`, `!Any()`, `a.Contacts.All(c => ...)` | semi-join / anti-join: `Id IN (SELECT AccountId FROM Contact WHERE ...)`; `All` is `Id NOT IN (SELECT ... WHERE NOT ...)`. Salesforce refuses one over the same object (`c.Cases.Any()` of a case's child cases), or over `Task`, `Event`, `Note`, `Attachment`, `ContentDocumentLink`, `OpenActivity` or `ActivityHistory`: those fail translation. Compare a count instead (`c.Tasks.Count(t => !t.IsClosed) > 0`), which is evaluated [on the client](querying.md#filters-and-orderings-by-the-childrens-aggregates) |
| `Where(a => context.Contacts.Select(c => c.AccountId).Contains(a.Id))`, `!...Contains(...)` | `Id IN (SELECT AccountId FROM Contact)` / `NOT IN`: an Id or lookup field (the key or a foreign key in the model) of each object, pointing to the same object; the inner query on another object, filtered (its order and `Distinct` are dropped), not paged. A null matches a null among the inner query's values, as in LINQ (a contact with no account is `NOT IN` a query of Ids, and `IN` the opportunities' `AccountId`s when one has no account), and the inner query's nulls don't empty a `NOT IN` as SQL's would |

As Salesforce requires, a filter has at most two subqueries (`Any`, `All`, `Contains` over a query), each a condition of its own joined to the rest with `&&` (not under `||` or a negated `!(... && ...)`), not paged, and they aren't nested (no `Any()` in the condition of another `Any()` over a query); the provider refuses the others, saying why.

Child subqueries are only supported on the queried object itself, not on joined parents. Large child result sets are paged automatically.

**Polymorphic lookups** are fields that can point at records of several objects, such as `Task.WhatId` (an Account, an Opportunity, a Case...) or `Task.WhoId` (a Contact or a Lead). They map to one property whose type can only hold the allowed parents, next to the field's Id:

```csharp
[SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
#if NET11_0_OR_GREATER
[System.Runtime.CompilerServices.Union]   // C# 15: a union, with exhaustive switches
#endif
public readonly struct TaskWhat
{
    public object? Value { get; }
    public TaskWhat(Account value) => Value = value;
    public TaskWhat(Opportunity value) => Value = value;
    public static implicit operator TaskWhat(Account value) => new(value);
    public static implicit operator TaskWhat(Opportunity value) => new(value);
}

public class SalesforceTask
{
    public string Id { get; set; } = null!;
    public string? WhatId { get; set; }      // the field
    public TaskWhat What { get; set; }       // the parent record, when included
}
```

The provider's package includes a source generator that writes these members: declare the struct `partial` and leave it empty, and `Value`, the constructors, the conversions and (on .NET 11) `[Union]` are generated, skipping any you write yourself:

```csharp
[SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
public readonly partial struct TaskWhat;
```

Record structs work the same way. A struct that isn't `partial` is used as written, and must declare a public `Value` property and public constructors itself. The generator reports these errors:

- `SFEF001`: a non-partial struct is missing `Value` or a constructor.
- `SFEF002`: a type isn't an entity class (static, abstract and framework types such as `object` aren't), or is listed twice.
- `SFEF003`: the struct is generic, or nested in a generic type.
- `SFEF004`: the attribute lists no types.
- `SFEF005`: the struct declares a `Value` the generated constructors can't assign.

`[Union]` is added on .NET 11 when the language version has unions and the struct has no other one-argument constructors. The scaffolder generates these structs in full from the org's metadata. On .NET 11, a C# 15 `union TaskWhat(Account, Opportunity);` declaration works as well.

- **Assigning:** `task.What = opportunity` compiles only for the allowed types (`task.What = user` doesn't). Saving sets `WhatId`, and inserts a new opportunity in the same request. `task.What = default` clears the field.
- **Reading:** `Include(t => t.What)` selects `TYPEOF What WHEN Account THEN ... WHEN Opportunity THEN ... END` and fills `What` with the parent of its actual type. Without `Include`, `What` is empty, and `WhatId` still has the Id, also for parents of objects the model doesn't map.
- **Switching:** on .NET 11, `task.What switch { Account a => ..., Opportunity o => ..., null => ... }` needs no `_` branch, and a missing case is a compiler warning. Earlier versions switch on `task.What.Value`.
- **Filtering:** `t.What.Value is Opportunity` becomes `What.Type = 'Opportunity'`, and `((Account)t.What.Value).Name == "Acme"` (or `as Account`) becomes `What.Type = 'Account' AND What.Name = 'Acme'`. `t.What.Value == null` is `WhatId = null`. SOQL reads the relationship as its `Name` object, so only `Id` and `Name` can be filtered, and for a `User` also `Email`, `Username`, `FirstName`, `LastName`, `Alias`, `IsActive` and `ProfileId` (for a contact, `Who.Email` is null even when it has one, checked in an org). For other fields, filter by a query of the parents: `context.Contacts.Where(c => c.Email == email).Select(c => c.Id).Contains(t.WhoId)`. SOQL doesn't allow ordering by the relationship.
- **Projecting:** `Select(t => new { t.Subject, Account = (t.What.Value as Account).Name, ((Opportunity)t.What.Value).Amount })` selects `TYPEOF What WHEN Account THEN Name WHEN Opportunity THEN Amount END`, without loading the parents. A field of another type than the parent's reads as null (a non-nullable member's default, `false` for `IsWon`). SOQL can't group by these fields, which fails with an explanation. The lookup itself (`t.What`, `t.What.Value is Account`) can't be projected, since its parent isn't loaded: project its fields (`(c.Owner.Value as User).Name ?? (c.Owner.Value as Group).Name`) or its Id.
- **Changing the Id:** after `task.WhatId = id` is saved, `What` holds the tracked record with that Id, or none.
- **From the parent's side:** a collection such as `Account.Tasks` is configured from the parent with `modelBuilder.Entity<Account>().HasMany(a => a.Tasks).WithOne().HasForeignKey(t => t.WhatId)`.

The property is paired with the string property of its name plus `Id` (`What` and `WhatId`); to pair it with another, name it with `[ForeignKey]` on either side: `[ForeignKey(nameof(RegardingRecordId))] public TaskWhat Regarding { get; set; }`. The scaffolder does this when the plain name is taken. The relationship in SOQL is inferred from the field (`Regarding__c` is read as `Regarding__r`), not from the property; for another name, configure it on the foreign key: `b.Property(e => e.RegardingRecordId).HasSalesforceRelationshipName("Related_Record__r")` (scaffolded when the org's name differs). Earlier versions of the scaffolder skipped such lookups ("configure the lookup by hand"); regenerating now adds them, so remove a hand-written copy from your partial class if you added one. `ThenInclude` after a polymorphic lookup isn't supported, since `TYPEOF` only selects the parent's own fields.

Saving a parent and its new children in one `SaveChanges` works: the children reference the parent's insert within the same composite request.

**Deleting a parent with its children:** Salesforce deletes some children together with their parent, such as an Account's contacts and opportunities, master-detail children, and activities. It then fails the child's own delete in the same transaction (`ENTITY_IS_DELETED`). Configure such relationships with `OnDelete(DeleteBehavior.Cascade)` (the scaffolder does this from the org's metadata). The provider then sends only the parent's delete and marks the children deleted with it, in one atomic request. For other relationships it can't know whether Salesforce cascades, so children are deleted in an earlier request than their parents.

**Removing a child from its parent's collection** (`@case.CaseComments.Remove(comment)`) follows EF Core's rules: the child of a required relationship (`IsRequired()`) is deleted, and an optional one's lookup is cleared. The scaffolder marks the relationships whose lookup can't be blank and that Salesforce cascades (a case's comments) as required.

**`CreatedBy` of comments and history:** Salesforce reads `CaseComment.CreatedBy` and `CaseHistory.CreatedBy` as its `Name` object, though it describes them as users (checked in an org), so `Include(c => c.CreatedBy)` of a scaffolded `User` fails with `INVALID_FIELD`. Project what you need: `Select(c => new { c.CommentBody, Author = c.CreatedBy.Name })`.

## Checking the model against the org

Mapping mistakes otherwise only surface when a query or save first uses them. Compare the model with the org's metadata at startup, or in a test against a sandbox:

```csharp
var result = await context.Database.ValidateSalesforceModelAsync();
result.ThrowIfInvalid();   // or inspect result.Issues
```

It describes each mapped object once and reports every issue together. **Errors:** missing objects or fields (including fields the API user can't see), incompatible types, writes to fields Salesforce won't accept on insert, external Ids that aren't External ID fields, and wrong parent or child relationship names (with the right name when it can be found). **Warnings:** non-nullable properties for fields that can be blank, fields that can't be changed after creation, `string` properties mapped to picklists without `IsSalesforcePicklist()` (their text ranges would be sent, and Salesforce evaluates them inconsistently: mark them, or map them to an enum; scaffolded models are marked), and `IsSalesforcePicklist()` on a field that isn't a picklist; a string picklist's listed values that aren't the org's active values in the field's order (missing, extra or reordered ones); an entity's fields Salesforce can't group by that aren't marked with `IsSalesforceGroupable(false)` (one warning listing them; scaffolded models are marked), and the marker on a field it can group by; fields it can't filter on or sort by without `IsSalesforceFilterable(false)`/`IsSalesforceSortable(false)` (one warning per property, naming the markers it needs), and either marker on a field it can filter or sort; an enum on a text field without `IsSalesforcePicklist(false)`, and the marker on a picklist; and, with `CompareTextOnClient()`, lookups the model takes for text and text it takes for lookups (`IsSalesforceReference`).

### Creating the schema in a sandbox

In a sandbox or developer org, what the model maps and the org lacks can be created from the model itself, e.g. in a test fixture or a dev environment's startup, with the `Sussman.EntityFrameworkCore.Salesforce.Schema` package:

```csharp
var tooling = services.GetRequiredService<ISalesforceToolingClient>();   // Sussman.Salesforce.Tooling: AddSalesforce().AddToolingClient()
var result = await context.Database.EnsureSalesforceSchemaAsync(tooling);
Console.WriteLine(result);   // created objects and fields, and what was skipped
```

**What it creates:**
- custom objects (`__c`), with their fields
- custom fields on existing objects

**How field types follow the properties:**
- text, or long text past 255 characters (the model's max length)
- number (with the model's precision), checkbox, date, date/time, time
- an enum becomes a picklist (`[Flags]`: a multi-select) of its API values, or a text field with `IsSalesforcePicklist(false)`
- external Ids
- a relationship becomes a lookup, named by the navigation's child relationship
- a `SalesforceGeolocation` becomes a location field

**How it's deployed:** everything goes in one Metadata API deployment. The API user is then granted access to what was created, through a permission set (`EFCore_Schema` by default; its other permissions stay), which is assigned to it. If the deployment fails, nothing is created and the exception lists Salesforce's problems. `CheckOnly = true` validates without saving.

**What it doesn't do:**
- It's additive only: nothing existing is changed or deleted. What exists is found through the Tooling API, so an object or field the API user can't see is reported (grant access to it), not deployed again.
- It refuses production orgs, and a tooling client of another org than the context's.
- It skips and reports what the model can't define: standard objects or fields that don't exist, formulas and roll-ups (store-generated properties), binary content, string multi-selects, polymorphic lookups and record types.
