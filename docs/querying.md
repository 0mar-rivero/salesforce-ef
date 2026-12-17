# Querying

## Supported LINQ

Supported LINQ, translated to SOQL:

| LINQ | SOQL |
| --- | --- |
| `Where` with `==`, `!=`, `<`, `<=`, `>`, `>=`, `&&`, `\|\|`, `!`, bool members, null checks | `WHERE` |
| `StartsWith`, `EndsWith`, `Contains` on strings (also with `StringComparison.*IgnoreCase`; `Equals` too) | `LIKE` (wildcards in values are escaped); SOQL ignores case, so a case-sensitive comparison is refused |
| `EF.Functions.Like(a.Name, "Ac%")` | `LIKE 'Ac%'`: the pattern as written (`%`, `_`, escaped with `\`) |
| `DateTime.Now`, `UtcNow`, `Today`, `DateTimeOffset.Now`/`UtcNow` | a value, evaluated each time the query runs |
| Conditions compared (`c.DoNotCall == (c.NumberOfReports > 5)`, `(bool?)a.Name.EndsWith("x") == true`), conditionals (`a.Score > 5 ? a.IsActive : a.IsPartner`, `(a.Site == null ? a.Name : a.Site) == "x"`) | `(A AND B) OR (NOT A AND NOT B)`; `(C AND X) OR (NOT C AND Y)`, the comparison or call in each branch; constant parts fold away. Not over a parent's checkbox, which is null without a parent, nor where a subquery (`Any()`) would end up inside OR |
| `a.GetType() == typeof(Account)` (no derived types), `a.Equals(account)` / `a == account` with a variable, `a.Name == a.Name` | known up front (always true / false); `Id = :account.Id` (by key, as EF Core compares entities); always true (null equals null) |
| `string.Compare(a.Name, "B") < 0`, `a.Name.CompareTo("B")`; `(a.Industry ?? "None") == "None"` | `Name < 'B'` (which has the records without a name: Salesforce sorts a null first, as `string.Compare` does; refused for picklists, see [Mapping](model.md)); `(Industry = 'None' OR Industry = null)` (compared with a constant) |
| `list.Contains(e.Field)` | `IN (...)`; long lists are split into several queries (see below) |
| `e.Interests.Contains("Golf")`, `e.Interests.HasFlag(Interest.Golf)` on multi-select picklists | `INCLUDES ('Golf')`; negated: `EXCLUDES` |
| `values.Any(v => e.Interests.Contains(v))`, `e.Interests.Contains("Golf") \|\| e.Interests.Contains("Chess")` | `INCLUDES ('Golf', 'Chess')` (any of them); negated (or `!Contains(a) && !Contains(b)`): `EXCLUDES ('Golf', 'Chess')` |
| `OrderBy` / `ThenBy` (and descending) | `ORDER BY`, with nulls sorted as LINQ sorts them, lowest: first ascending, and last descending (`ORDER BY Title DESC NULLS LAST`, for a value that can be null: Salesforce puts nulls first in both directions by default, see below); by a constant or a variable (`OrderBy(a => 3)`), nothing: the rows stay unordered (`Last`/`ElementAt` need another order), and a `ThenBy` after it orders |
| `Take` / `Skip` | `LIMIT` / `OFFSET` |
| `Select` of members / anonymous types | only the fields used are selected; `Where`/`OrderBy` can follow the `Select` |
| `First`, `FirstOrDefault`, `Single`, `SingleOrDefault`, `Find` | `LIMIT 1` / `LIMIT 2` |
| `ElementAt(n)`, `Last` after `OrderBy` | `LIMIT 1 OFFSET n`; `Last` reverses the ordering (nulls stay where they were) |
| `Accounts.Where(...).SelectMany(a => a.Contacts)` | the children whose parent matches: `FROM Contact WHERE AccountId IN (SELECT Id FROM Account WHERE ...)` (only the children: reach the parent through the child's navigation) |
| `Count`, `LongCount`, `Any` | `SELECT COUNT()` |
| `Count`, `LongCount`, `Any`, `All` after `Skip`/`Take` (`OrderBy(a => a.Name).Take(10).Count()`) | the page's Ids (`SELECT Id ... ORDER BY Name ASC LIMIT 10`), counted on the client (`COUNT()` counts every matching row, whatever the `LIMIT`); `Any` reads one. With a condition (`Take(10).Any(a => a.Industry == "Tech")`), a second query counts the page's rows that match it: `SELECT COUNT() ... WHERE (Industry = 'Tech') AND Id IN (the page's Ids)` (`All`: those that don't), so the condition has SOQL's semantics as in any filter. That's two queries (two API calls), not one snapshot: a record changed or deleted between them is counted as it is when the second runs. A page read with `WithBulkApi()` is counted over REST (query jobs don't count). An ordering after the page doesn't matter to a count and is dropped. A page of distinct values or groups (`Select(a => a.Industry).Distinct().Take(5)`) is counted too; it has no Ids, so a condition over it (`Select(a => a.NumberOfEmployees).Distinct().Take(5).Any(n => n > 100)`) is evaluated on the client over the page's values (one query), only when it's one the provider evaluates exactly as Salesforce does (as for merged reads of a child relationship, below): null checks, checkboxes compared with `==`/`!=`, and whole numbers, dates and date/times compared with values of their type, with SOQL's null rules. A condition on text or a picklist (Salesforce compares them ignoring case, by the org's collation; with [`CompareTextOnClient()`](#comparing-text-on-the-client) their `==`, `!=`, `Contains` of a list, `StartsWith`, `EndsWith` and `Contains` are evaluated on the client), a fractional number (a currency field compares converted amounts in multi-currency orgs) or an aggregate of a group is refused, saying so. Salesforce allows an `OFFSET` of at most 2,000 (checked in an org) |
| `All(a => condition)` | `!Any(a => !condition)`: `SELECT COUNT() ... WHERE NOT (condition)`, with C#'s null semantics as in filters (see below: `All(o => o.Amount > 5)` counts `(Amount <= 5) OR (Amount = null)`) |
| `Select(a => a.Name).Contains(name)` | `SELECT COUNT() ... WHERE Name = ...` (a value, not an entity) |
| `Select(...).Distinct()` | `GROUP BY` on the selected fields (the queried entities are already distinct, also after `Take`; a parent of each row, `Select(c => c.Account).Distinct()`, repeats and is refused); `.Count()` counts the distinct values |
| `GroupBy(...).Count()` | the number of groups (`GROUP BY` without returning rows to the client) |
| `GroupBy(a => a.Industry).ToList()` (a final `GroupBy`, returning the groups) | the rows (`SELECT Id, Industry, Name FROM Account`), grouped on the client in the order their keys first appear, as LINQ groups them. Rows are in one group when the key's values are equal: its fields, and an entity's Id for an entity key (`GroupBy(c => c.Account)`, the contacts without an account together), also for a key type without equality (`new KeyClass { Industry = a.Industry }`), as on EF Core's relational providers. Text keys are compared ignoring case, as Salesforce's `GROUP BY` groups them (checked in an org: `Acme` and `ACME` are one group); the group's key is its first row's. `Where`, `OrderBy`/`ThenBy` (and descending), `Skip`, `Take`, `First`/`FirstOrDefault`/`Single`/`SingleOrDefault`, `Last`/`LastOrDefault`, `ElementAt`/`ElementAtOrDefault`, `Count`/`LongCount`/`Any`/`All`, `Sum`/`Average`/`Min`/`Max` (`Take(5).Max(g => g.Count())`) and, after one of those, `Select` of the groups (`GroupBy(a => a.Industry).Where(g => g.Count() > 1).OrderBy(g => g.Key).Take(5)`, which EF Core's relational providers refuse) are applied there too, with LINQ to Objects over the groups' elements: a page of groups can't be read, as a group spans rows, so every row is read (only the key's fields when the result doesn't read the elements: `GroupBy(a => a.Industry).Take(5).Select(g => g.Key)` is `SELECT Industry FROM Account`). Text compared with `==`, `!=` or `Equals` there ignores case, as the keys are grouped and as Salesforce compares text (`Where(g => g.Key == "tech")` is the group of `Tech`); `StartsWith`, `EndsWith` and `Contains` of text ignore case too and are false for a null (the null key's group), as `LIKE` is in a group filter; text is ordered ordinally ignoring case (`OrderBy(g => g.Key)`). That's an approximation of Salesforce's comparison, which follows the org's collation (accents and punctuation can compare or sort differently); other text methods are .NET's. `Last` and `ElementAt` need an order, as for rows: of the groups (`OrderBy(g => g.Key)`), or of the rows before `GroupBy` (the groups are in the order their keys first appear); without one they fail saying so. `Distinct` of groups changes nothing (each group has its own key) and is dropped. A negative `ElementAt` index throws (`ElementAtOrDefault`: no group), as in LINQ. `Min`/`Max` of the groups themselves (without a selector) fail saying to pass one. A `Where` of the groups on the key alone (`Where(g => g.Key == "Tech")`, `Where(g => g.Key != null)`), before any `Skip`/`Take`/`Select` of them, filters the rows in SOQL before they're grouped, when it translates as a filter of the rows (`SELECT Id, Industry, Name FROM Account WHERE (Industry = 'Tech')`) and Salesforce evaluates it as the client would: `==`, `!=`, `Equals` (text ignoring case both ways), `StartsWith`/`EndsWith`/`Contains` of text, null checks, and ranges of numbers, dates and checkboxes, with `&&`, `||` and `!`. Text or picklist ranges (`CompareTo`, `string.Compare`: Salesforce orders text by the org's collation), other methods and conditions that read the elements are applied on the client. Query options among the operators (`AsNoTracking()`, `TagWith(...)`) apply to the query as usual. A navigation of the elements (not read with them), another query or an `EF.Functions` method in those lambdas fails saying so. A `Select` of the key and aggregates directly after the `GroupBy` (and its `Where`/`OrderBy`) is still SOQL's `GROUP BY` (with `HAVING`); one there that reads the elements (`.Where(g => g.Count() > 1).Select(g => new { g.Key, Names = g.Select(a => a.Name).ToList() })`), which `GROUP BY` can't compute, is applied on the client with them. So are `Count`/`Any`/`All` of the groups that SOQL can compute (`GroupBy(...).Count(g => g.Count() > 1)`); an aggregate of the groups without a page (`GroupBy(a => a.Industry).Max(g => g.Count())`, `.Select(g => g.Count()).Max()`) is the `GROUP BY`'s values (`SELECT COUNT(Id) a0 FROM Account GROUP BY Industry`), aggregated on the client, as SOQL can't aggregate aggregates. Groups of a page (`Take(5).GroupBy(...)`), of distinct values, of `FromSoql` and by `EF.Functions.Rollup`/`Cube` still fail |
| `Where(...).DefaultIfEmpty()` (top-level) | the rows, or the default (`null`, `0` for a value) when there are none, added on the client. A `Select` can follow it: of a value that doesn't depend on the row (`.DefaultIfEmpty().Select(_ => "x")`), the default row's value too, and of the row's fields (`.DefaultIfEmpty().Select(a => a.Name)`), read from a row of nulls for the default row: `null`, as on EF Core's relational providers, a non-nullable value type's default (`0`, `false`), an entity in it `null` and a child relationship empty. After values projected before `DefaultIfEmpty()` (`Select(o => o.Probability).DefaultIfEmpty().Select(p => p * 2)`), the default row is the value's default and the `Select` is applied to it; when that's `null` of a reference type (`Select(o => new { o.Name }).DefaultIfEmpty().Select(a => a.Name)`), it fails, saying to project once after `DefaultIfEmpty()`. So is `Sum`/`Average`/`Min`/`Max`: SOQL's aggregate of the rows (`Select(o => o.Probability).DefaultIfEmpty().Max()` is `SELECT MAX(Probability) a0 FROM Opportunity`), or the default row's value when there are none (`0` for a non-nullable value, where `Max` of no values throws). Other operators (`Where`, a join, another query) can't follow it, nor an aggregate after `Skip`/`Take`; `DefaultIfEmpty(value)` isn't translated, as on EF Core's relational providers |
| `EF.Functions.ConvertCurrency(o.Amount)` in `Select` | `convertCurrency(Amount)`: the value in the user's currency (multi-currency orgs) |
| `EF.Functions.ToLabel(a.Industry)` in `Select` or `Where` | `toLabel(Industry)`: a picklist's label in the user's language (also a parent's field); not in `OrderBy` |
| `EF.Functions.Format(a.AnnualRevenue)` in `Select` | `FORMAT(AnnualRevenue)`: the value formatted for the user's locale, as text (`$1,234,568`, `12/13/2026, 6:51 PM`) |
| `o.Amount > EF.Functions.Currency("USD", 5000)` | `Amount > USD5000`: compared after converting to each record's currency (multi-currency orgs) |
| `Sum`, `Min`, `Max`, `Average` | `SELECT SUM(Amount) ...`. Of a page (`OrderBy(o => o.Name).Take(10).Sum(o => o.Amount)`), which SOQL's aggregate would ignore (it aggregates every matching row, whatever the `LIMIT`), or of a `GROUP BY`'s values (`Select(o => o.Probability).Distinct().Sum()`, `GroupBy(...).Select(g => g.Count()).Max()`), which SOQL can't aggregate again: the values (`SELECT Amount FROM Opportunity ORDER BY Name ASC LIMIT 10`), aggregated on the client with LINQ's semantics (`Max` of no values throws unless its type is nullable; text's `Min`/`Max` compare ordinally ignoring case, an approximation of the org's collation) |
| `GroupBy(...).Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(...) })` | `GROUP BY`; a `Where`/`OrderBy` of the groups, before or after the `Select` (`.Where(g => g.Count() > 1)`, `.OrderBy(g => g.Key)`), becomes `HAVING` / `ORDER BY COUNT(Id)` |
| `GroupBy(a => EF.Functions.Rollup(new { a.Industry, a.Type }))`, `EF.Functions.Cube(...)` | `GROUP BY ROLLUP(Industry, Type)` / `CUBE(...)`: the groups plus subtotal rows (up to 3 fields), in which the rolled-up fields are null (a non-nullable key, e.g. `a.CreatedDate.Year`, reads as its default there: write `(int?)a.CreatedDate.Year` to see the null); `EF.Functions.Grouping(g.Key.Industry)` in the `Select` (`GROUPING(Industry)`) is true in the rows that subtotal over it, telling them from a group whose value is null |
| `.Year`, `.Month`, `.Day`, `.DayOfYear`, `.Hour`, `.Date` of date fields | `CALENDAR_YEAR(CreatedDate)`, ..., `DAY_ONLY(CreatedDate)` (UTC) |
| `EF.Functions.ConvertTimezone(o.CreatedDate).Hour` (any date part) | `HOUR_IN_DAY(convertTimezone(CreatedDate))`: in the user's time zone |
| `EF.Functions.DateLiteral("LAST_N_DAYS:30")` | the date literal; wrap in `DateOnly.FromDateTime(...)` for `DateOnly` properties |
| `query.IncludeDeleted()` | executes through `queryAll` (deleted and archived records) |

Results larger than one batch are paged automatically via `nextRecordsUrl`. Queries are tracked by default (identity resolution included); use `AsNoTracking()` for read-only queries.

Related data can also be loaded later: explicitly (`await context.Entry(account).Collection(a => a.Contacts).LoadAsync()`, or `.Query()` to filter or count it) or lazily with `UseLazyLoadingProxies()` (Microsoft.EntityFrameworkCore.Proxies) and `virtual` navigations. Each load is a query.

For faster startup, generate a compiled model with `dotnet ef dbcontext optimize` (the startup project needs Microsoft.EntityFrameworkCore.Design, and the configuration the context needs to be created; nothing connects to Salesforce). The provider's features work with it, and with models generated with `--nativeaot`; publishing an app with native AOT hasn't been tested.

Anything else (`Distinct` of values after `Take`, arbitrary joins, filtering after `Take`, methods without a SOQL equivalent) fails with EF Core's standard "could not be translated" exception. Add `AsEnumerable()` to evaluate the rest on the client. The [analyzer](analyzer.md) flags such LINQ where it's written.

Note that SOQL string comparisons are case-insensitive, unlike C#.

Conditions over null fields return the rows LINQ does (C#'s semantics: `c.Amount > 5` is false for a null `Amount`, and `!(c.Amount > 5)` true). Salesforce evaluates a range comparison (`<`, `<=`, `>`, `>=`) of a null number, date, date/time or time as unknown, as SQL does, so neither `Amount > 5` nor `NOT (Amount > 5)` holds for it, and `=` with a date literal (`= THIS_MONTH`) is unknown too; `=`, `!=` and `IN` aren't (`!=` holds for a null field, a null in an `IN` list matches one), nor are text ranges, where a null sorts first, as in `string.Compare` (all checked in an org). So where a negation covers such a range of a field that can be null (a nullable property, a parent's field, a date function, an aggregate other than `COUNT`), it's pushed into the comparison, which then matches the nulls: `!(o.Amount > 5)` is `(Amount <= 5) OR (Amount = null)`, `!(a && b)` is `!a || !b`, `!(c.Birthdate == EF.Functions.DateLiteral("THIS_MONTH"))` is `Birthdate != THIS_MONTH`, and the same goes for the negations in a boolean `?:`, conditions compared and `All`. `!(EF.Functions.Distance(...) < d)` fails translation saying what to write (SOQL compares `DISTANCE` only with `<` and `>`). A negation that would put a subquery under OR (`!(a.AnnualRevenue > 5 && a.Contacts.Any())`) fails translation saying so. Members and methods of a `?:` whose branch is null (`(a.Type == "x" ? null : a.Site).StartsWith("P")`, translated as the condition over each branch, where LINQ to objects would throw) are null in that branch, as a field's are: `StartsWith`/`EndsWith`/`Contains` of the null are false and their negation true, as `LIKE` and `NOT ... LIKE` of a null text field are in Salesforce (checked in an org); `Equals` of it is whether the argument is null, as `a.Site.Equals(name)` is `Site = null` for a null name; and a value of it (`(x ? (DateTime?)null : a.CloseDate).Value.Year`, `.Length`) compares as C# lifts a comparison with a null (`==` and ranges false, `!=` and the negations true). A variable as the branch is checked when the query runs. Methods of a `Nullable<T>` aren't propagated: they work on a null (`n.Equals(null)`, `n.ToString()`). A date part of a nullable field (`c.Birthdate.Value.Year`) is its function (`CALENDAR_YEAR(Birthdate)`). A range with a variable that's null when the query runs is false for numbers, dates and date/times, and puts the null first for text, as in LINQ (it isn't sent as `> null`). Ranges of an enum stored as a picklist (`c.Level > Level.Mid`; not one converted to a number with `HasConversion<int>()`) fail translation: Salesforce compares picklist values as text, not in the enum's order, and not consistently for nulls; list the values with `Contains`. A picklist mapped to `string` can't be told from text, so `string.Compare` over one is sent as written. The in-memory org (`UseSalesforceInMemory`) evaluates conditions with these rules.

`Sum` of a group whose values are all null is 0 in LINQ, and `SUM(Amount)` null in Salesforce (checked in an org), so a group filter compares such a group's Sum as 0: when the comparison holds for 0 it also matches the null groups, `g.Sum(o => o.Amount) < 5` is `HAVING ((SUM(Amount) < 5) OR (SUM(Amount) = null))` and `== 0` is `((SUM(Amount) = 0) OR (SUM(Amount) = null))`, and when it doesn't, it leaves them out, `!= 0` is `((SUM(Amount) != 0) AND (SUM(Amount) != null))` (Salesforce's `!=` matches a null SUM, as it does a null field; `> 5` and `= 3` don't). A currency literal (`g.Sum(o => o.Amount) < EF.Functions.Currency("USD", 5)`) is compared the same way, by its amount (not checked in an org: the test org doesn't have multiple currencies). Negated, the comparison is turned around (`!(g.Sum(o => o.Amount) < 5)` is `SUM(Amount) >= 5`), and with a variable, whether 0 matches is decided when the query runs (a log or `ToQueryString` shows the comparison as written, `SUM(Amount) < :max`). As LINQ's `Sum` is never null, `g.Sum(...) == null` matches no group and `!= null` every one. A projected `g.Sum(o => o.Amount)` reads such a group as 0 also when its type is nullable (`decimal?`).

A group filter that's known to always or never hold (`g.Sum(...) == null`, `(g.Sum(...) ?? 0) == null`, a range of `Max`/`Min`/`Average` with a variable that's null, which is false in LINQ and which Salesforce refuses as `MAX(Amount) > null`, or a boolean variable) is decided before the query is sent: one that always holds is left out, and one that never does is `HAVING COUNT(Id) < 0` (no group), as a HAVING can't test `Id` (checked in an org: "HAVING expression must be grouped or aggregated").

Salesforce sorts nulls first by default both ascending and descending (checked in an org for text, numbers, dates, parents' fields, date functions such as `CALENDAR_YEAR`, aggregates, grouped fields and child subqueries; only Id and lookup fields, such as `AccountId`, put them last descending), where LINQ sorts null lowest, last descending. So a descending ordering of a value that can be null is sent with `NULLS LAST`: anything but the Id and a non-nullable value-type property (`int`, `DateTime`, `bool`, ...) of the queried object, so also a `string` property whatever its nullable annotation (a non-nullable `string` can still read a null), a parent's field, a function, an aggregate other than a count, and a `Rollup`/`Cube` key (null in the subtotal rows, which Salesforce sorts with the nulls, checked in an org), and the rows come in LINQ's order; `OrderBy(...).Last()`, sent as the reversed ordering, is LINQ's last row too. `FromSoql` text is sent as written. Ordered by a Sum (`OrderBy(g => g.Sum(o => o.Amount))`), the null groups are where their 0 is when no sum is negative. With negative sums, the null groups are still first (or last), before (or after) the negative ones, where LINQ puts them between the negative and positive sums: order on the client (`AsEnumerable()`) when that matters. Groups whose sum is 0 and null groups aren't ordered by a following `ThenBy` between themselves (the null ones come first ascending, last descending).

Salesforce sorts a picklist by the order of its values in the field's definition, not alphabetically (checked in an org: `ORDER BY StageName` returns Prospecting, Qualification, Needs Analysis, Closed Won, Closed Lost, also for the groups of a `GROUP BY StageName`, and `Industry`'s `Other` comes after `Technology`). The provider keeps that order: `OrderBy(o => o.StageName)` is sent as `ORDER BY StageName`, and the rows come in the picklist's order.

- **A picklist mapped to an enum** sorts in the enum's order (its members' values, which follow their declaration unless assigned) wherever the rows are ordered on the client too: the groups of a final `GroupBy` (`GroupBy(o => o.Stage).OrderBy(g => g.Key).Take(5)`) and the in-memory org. The scaffolder declares a picklist's members in the field's order, and adds new values in that order when it merges, so a scaffolded enum sorts as the org does; regenerate it when the picklist's values are reordered in Salesforce.
- **A picklist mapped to a `string`** (marked with `IsSalesforcePicklist()`): the model doesn't know the values' order, so the client and the in-memory org sort it as text, which can differ from the org's order (`Other` before `Technology`). Map it to an enum to get the org's order everywhere.

Children can be projected too, shaped as needed, in one query: `context.Accounts.Select(a => new { a.Name, Contacts = a.Contacts.Where(c => c.Email != null).OrderBy(c => c.LastName).Take(5).Select(c => new { c.LastName, c.Email }).ToList() })` sends `SELECT Name, (SELECT Email, LastName FROM Contacts WHERE (Email != null) ORDER BY LastName ASC LIMIT 5) FROM Account` (`ToList`, `ToArray` or `AsEnumerable`; the children may read their own parents' fields). `Skip` of the children is applied as the rows are read: Salesforce allows `OFFSET` in a child subquery only when the query returns one record, so `a.Contacts.OrderBy(c => c.LastName).Skip(10).Take(5)` reads the first 15 (`LIMIT 15`) and keeps the last 5.

One child works too: `a.Contacts.OrderBy(c => c.CreatedDate).FirstOrDefault()` (or a member of it, `.FirstOrDefault().LastName`) is the child subquery with `LIMIT 1`, and `First(predicate)` filters it. `Single` reads two children (`LIMIT 2`) and throws for more than one, `Last` reverses the order, and `ElementAt(n)` reads the first n + 1 (it needs an order, as `Last` does). As on EF Core's relational providers, a record without children gives null, also for `First`, `Single`, `Last` and `ElementAt`, and so does a member of the missing child (read as nullable: `c.Orders.FirstOrDefault().OrderDate` is a `DateTime?`); only a non-nullable value of no children (`a.Contacts.Select(c => c.LastName.Length).First()`) throws, as LINQ does.

Members and methods evaluated on the client in a projection, of a value read from Salesforce (`c.Title.Length`, `(int?)c.Title.IndexOf("x")`, `c.Title.ToUpper()`, also of a child's value: `(int?)a.Contacts.Select(c => c.Title).FirstOrDefault().Length`), are null when the value is null, as on EF Core's relational providers (where they're SQL's, and null propagates). A non-nullable result of a null value (`new { c.Title.Length }`) throws `InvalidOperationException` ("Nullable object must have a value"), as there; cast it to a nullable type to get null. Code after `AsEnumerable()` keeps C#'s semantics.

Aggregates over child relationships work in projections, e.g. `a.Contacts.Count()` or `a.Opportunities.Where(o => o.IsWon).Sum(o => o.Amount)`. SOQL can't aggregate inside a child subquery, so the subquery selects one value per child (`(SELECT Amount FROM Opportunities WHERE IsWon = TRUE)`) and the aggregate is computed as rows are read. `a.Contacts.All(c => ...)` is `!a.Contacts.Any(c => !(...))`: the subquery reads the children that don't match (with the null rules above). SOQL can't group in a child subquery either, so `a.Contacts.GroupBy(c => c.LastName)` in a projection fails translation saying to read the children and group them on the client, or to group the child object by its lookup. A query follows each child relationship once (Salesforce rejects a second subquery of it), so several reads of the same children (`a.Contacts.Count()` and `a.Contacts.Select(c => c.LastName).ToList()`, or an `Include` too) share one subquery. They may take different numbers of children: the subquery reads the most any of them does (all, if one reads all), and each read keeps its own, so `a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()` with `a.Contacts.Count()` is one unlimited subquery ordered by `LastName`. Reads in opposite orders (`a.Contacts.OrderBy(c => c.LastName).FirstOrDefault()` with `LastOrDefault()`, or `OrderBy` and `OrderByDescending` of the same fields) are one subquery of all the children in one order, the opposite reads taking them from the last; nulls sort first ascending and last descending (sent with `NULLS LAST`), so that's the opposite order. Reads that filter the children differently are one subquery too, of every child when one read doesn't filter them, or of those any filter keeps (the filters ORed), and each read applies its own filter again to the rows as they're read, before its `Skip`/`Take` (so the subquery then has no `LIMIT`): `new { All = a.Contacts.Count(), Callable = a.Contacts.Count(c => !c.DoNotCall) }` is `(SELECT DoNotCall FROM Contacts)`. That's only when every condition is one the provider evaluates exactly as Salesforce does: a null check of any field (`c.Title != null`), checkboxes compared with `==`/`!=`, and whole numbers, dates and date/times compared (also `Contains` of a list) with values of their type (a date/time as the query sends it, to the second, in UTC), combined with `&&`, `||` and `!`, with SOQL's null rules (checked in an org): `!=` holds for a null field and a null in a `Contains` list matches one, while for a null number, date or date/time neither `<`/`>` nor their negation holds. Other filters are refused (the message names the condition): text and picklists (Salesforce compares them case-insensitively, in its own collation, and Ids in 15 or 18 characters; with [`CompareTextOnClient()`](#comparing-text-on-the-client) their `==`, `!=`, `Contains` of a list and `StartsWith`/`EndsWith`/`Contains` are evaluated on the client, not their ranges), fractional numbers (a currency field compares converted amounts in multi-currency orgs; currency fields should be mapped to `decimal`, as scaffolding does), parents' fields, `StartsWith`/`EndsWith`/`Contains` (without the option), `EF.Functions.Like` patterns, multi-select picklists, date literals and subqueries. Reads ordered by different fields are refused, as is `Last` with a read that takes some children in no order (`Take(n)` without `OrderBy`). That fetches every matching child, so for large totals prefer a grouped query on the child object: `context.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Total = g.Sum(o => o.Amount) })`.

The children compared with the enclosing row's fields (`a.Contacts.Count(c => c.CreatedDate > a.CreatedDate)`, `a.Contacts.Where(c => c.OwnerId == a.OwnerId)`), or projected with them (`a.Contacts.Select(c => new { c.LastName, a.Name })`), are read in a projection too. SOQL compares a field only with a value, also in a child subquery (checked in an org: `(SELECT Id FROM Contacts WHERE OwnerId = Account.OwnerId)` and `WHERE LastName = Account.Name` are a `MALFORMED_QUERY`; `Account.Name` compared with a value, the child's own parent's field, works), so the subquery reads the children without those parts, selecting the child fields they use, and they're applied to each row's children on the client, with the row's fields: `context.Accounts.Select(a => a.Contacts.Count(c => c.CreatedDate > a.CreatedDate))` sends `SELECT CreatedDate, (SELECT CreatedDate FROM Contacts) FROM Account`. The children's other conditions (`c.LastName == "Smith" && c.OwnerId == a.OwnerId`) and orderings stay in the subquery, and a `Skip`/`Take` after the comparison is applied on the client (the subquery reads all the children it keeps). The comparisons evaluated on the client are those it makes as Salesforce would: Ids with Ids (the model's keys and foreign keys, which Salesforce returns in 18 characters: map `OwnerId` as a foreign key of a `User` entity), checkboxes with `==`/`!=`, whole numbers, dates and date/times, and null checks, combined with `&&`, `||` and `!`, with LINQ's null semantics (null equals null, a range comparison with null is false: SOQL has none for these). The others fail translation saying why: text (Salesforce compares it case-insensitively, in the org's collation; with [`CompareTextOnClient()`](#comparing-text-on-the-client) text and picklists are compared with `==`, `!=`, `Equals`, `StartsWith`, `EndsWith` and `Contains`, not ranges), fractional numbers (possibly currency fields; also a whole number converted to compare with one, `(decimal?)c.Age > a.Revenue`), picklists (without the option), values with a converter, computed values (`a.CreatedDate.AddDays(30)`), a `Min`/`Max` with a comparer, and an ordering of the children by the row's fields. A non-nullable field of the child's parent (`c.ReportsTo.CreatedDate < a.CreatedDate`) is refused too, as a child without that parent would compare its default: cast it to nullable (`(DateTime?)c.ReportsTo.CreatedDate`), and it's null (the comparison false) for those children. Instead, compare with a variable, add a formula field on the child that computes the comparison (a checkbox, `LastName = Account.Name`) and filter by it, or read the children and filter them after the query. A filter of the rows by such a comparison of their children (`context.Accounts.Where(a => a.Contacts.Any(c => c.OwnerId == a.OwnerId))`) is refused saying so: it's a semi-join (`Id IN (SELECT AccountId FROM Contact WHERE ...)`), which can't compare with the outer row's fields either, and evaluating it on the client would mean reading every row and its children; filter by such a formula field instead. So is a comparison of another lookup of the children with the row's Id (`a.Contacts.Any(c => c.MasterAccountId == a.Id)`: a subquery is matched to the row by one lookup), and a filter by a count of the children (`Where(a => a.Contacts.Count() > 2)`: SOQL has no count in a filter; `Any(...)` is a semi-join, and a roll-up summary field can be filtered by).

### Comparing text on the client

Salesforce compares text ignoring case, by the org's collation, so by default the provider doesn't compare text on the client where SOQL can't: a child relationship read twice with different filters on text (`new { All = a.Contacts.Count(), Smiths = a.Contacts.Count(c => c.LastName == "Smith") }`), children compared with the enclosing row's text (`a.Contacts.Count(c => c.LastName == a.Name)`), and a condition over a page of distinct values (`Select(a => a.Industry).Distinct().Take(5).Any(i => i == "Tech")`) fail translation, saying why. `CompareTextOnClient()` lets the client compare it, ordinally ignoring case (`StringComparison.OrdinalIgnoreCase`):

```csharp
services.AddDbContext<CrmContext>(o => o.UseSalesforce(s => s.CompareTextOnClient()));
```

Those queries then translate: the merged reads are one subquery (`(SELECT LastName FROM Contacts)`), each read filtering the rows again; the children are compared with the row's text as they're read; the page's values are tested as they're read. Text and picklists (mapped to `string` or to an enum, compared by their values; not multi-select picklists) are compared with `==`, `!=`, `Equals` (also `object.Equals`), `Contains` of a list (SOQL's `=`, `!=`, `IN`) and `StartsWith`, `EndsWith` and `Contains` (SOQL's `LIKE`), with Salesforce's null semantics: a null equals only a null, `!=` holds for a null field, and a `LIKE` of a null field is false (its negation true); a `LIKE` of a null variable (`StartsWith(prefix)` with a null `prefix`) fails, as the query does. Where the client alone compares (children with the row's fields), `StartsWith`/`EndsWith`/`Contains` are taken without a comparison or with `StringComparison.OrdinalIgnoreCase`, not a culture's. Ids are compared as Salesforce matches them: an 18-character Id as the 15-character Id its last three characters encode the case of, so it matches its 15-character form (with case), and not its 18 characters in lowercase (checked in an org). Ids are keys and foreign keys, and fields named as Salesforce's reference fields are, ending in `Id` (`OwnerId`, `RecordTypeId`, also when the model has no relationship for them); two values of those that aren't Ids (15 letters and digits, or 18 with a valid suffix) are compared as text, and an Id differs from a value that isn't one. A custom lookup (`Partner__c`) without a relationship in the model is text: map it as a foreign key to compare it as an Id. Ranges and orderings of text stay refused, as Salesforce orders text by the org's collation (in a developer org, `_x` sorts before `1` and accented letters after `Z`, unlike either ordinal or invariant-culture order). The analyzer (SFEF102) can't see the option and still flags children compared with the row's text.

Contexts with and without the option don't share queries (the option is in EF Core's compiled-query cache key), but a compiled query (`EF.CompileQuery`) is compiled once, for the first context that runs it: run on a context with the other setting, it fails saying so. Compile it once for each setting.

It's an approximation. Checked in a developer org, `=` and `LIKE` ignore case with full case mapping and tell accents apart. `StringComparison.OrdinalIgnoreCase` agrees on ordinary text (`smith` = `Smith`, `RENÉ` = `René`, `ΣΊΣΥΦΟΣ` = `Σίσυφος`, `ｓmith` = `Ｓmith`; `Rene` ≠ `René`, `Aesir` ≠ `Æsir`, `O’Brien` ≠ `O'Brien`, `istanbul` ≠ `İstanbul`), and never matched what Salesforce tells apart there, but misses what only full case mapping matches: `Straße` = `STRASSE`, `Kılıç` = `KILIÇ` and `ﬁsh` = `FISH` in Salesforce. A record whose text differs only that way may be counted differently from Salesforce. Culture comparisons aren't offered: the invariant culture's (on .NET 10 with ICU) matches `ﬁsh` = `FISH` but not the other two, and matches `Straße` = `STRAẞE`, which Salesforce tells apart; the current culture's would depend on the thread a cached query first ran on.

## Long queries

Queries are sent in the request URL, which Salesforce limits to about 16,000 characters. When a long `Contains()` list would exceed that, the query is split into several queries whose results are concatenated (or, for `Count`, summed). This is only done when it's equivalent: the query must not use `OrderBy`, `Take`/`Skip` or aggregates, and the `Contains()` must be combined with other filters using `&&`. Otherwise the query fails with an explanation instead of sending a request Salesforce would reject.

When the field list itself is too long (objects with hundreds of fields, such as `User` with its parents' fields), the query is split by fields instead. The first query keeps the filter, ordering, paging, subqueries and as many fields as fit. For each page of its results, further queries read the remaining fields of those records by Id, and the results are merged. That costs one or two extra requests per page; select fewer fields to avoid it. If a record is deleted or hidden between the parts, the query fails rather than returning nulls. A field-split query with a long `Contains()` list isn't split further.

## Query plans

On a large object, a filter that isn't selective scans the object, which can be slow or time out. To see how Salesforce would run a query, explain it without running it:

```csharp
var plan = await context.Database.ExplainAsync(context.Contacts.Where(c => c.Email == email));
if (!plan.IsSelective) logger.LogWarning("Unindexed filter: {Plan}", plan);
```

- **What you get:** the plans, cheapest first. The first is the one Salesforce would use.
- **For each plan:**
  - its leading operation (`Index`, `TableScan`, ...) and the fields it uses
  - its relative cost (1 or more means non-selective)
  - the estimated rows
  - notes on filters Salesforce couldn't use
- **What's explained:** the query's SOQL, with the parameters' values in it. Bulk API queries are explained without starting a job. A query split into several statements returns its least selective plan. Queries of deleted records (`IncludeDeleted()`) have no plan.
- **Without EF:** `ISalesforceClient.ExplainSoqlAsync(soql)` explains SOQL text.

## User mode

`WithUserMode()` adds `WITH USER_MODE`: Salesforce explicitly checks the running user's object and field permissions and sharing for the query, and fails it (listing every inaccessible field) if it reads something the user can't access. REST API queries already run with the API user's access; user mode makes the check explicit and strict, as in Apex. The running user is the one the access token belongs to (the connected app's run-as user with client credentials). Recent API versions reject the older `WITH SECURITY_ENFORCED`. On `FromSoql`, it's added to the text unless the text has another `WITH` clause, in which case the query fails rather than dropping user mode.

```csharp
var visible = await context.Accounts.WithUserMode().Where(a => a.Industry == "Energy").ToListAsync();
```

## Async and sync

Prefer the async APIs (`ToListAsync`, `SaveChangesAsync`). Synchronous calls (`ToList`, `SaveChanges`, `ExecuteUpdate`) use synchronous HTTP (`HttpClient.Send`) through the same authentication, retry and limit-tracking handlers, so they don't block on async work and can't deadlock under a synchronization context. Fetching a new access token (about once an hour) is the exception: it runs on the thread pool. This applies to the client `AddSalesforceClient()` or a `SalesforceConfig` creates. A `SalesforceClient` you construct over your own `HttpClient` uses it only with `SupportsSynchronousIO = true`, which requires every handler in that `HttpClient` to override `Send` (a handler that only overrides `SendAsync` would be skipped). A custom `ISalesforceClient` gets synchronous I/O by implementing `ISalesforceSyncClient`. Otherwise, synchronous calls run the async methods on the thread pool.

## Several queries in one request

`QueryBatchAsync` runs several queries with one Composite API request (one per 5 queries, Salesforce's limit for queries in a Composite request) instead of one request each, e.g. for a page that loads several unrelated sets:

```csharp
var results = await context.QueryBatchAsync(
    context.Accounts.Where(a => a.Id == id),
    context.Opportunities.Where(o => o.AccountId == id && !o.IsClosed),
    context.Cases.Where(c => c.AccountId == id).OrderByDescending(c => c.CreatedDate).Take(5));

var account = results.Of<Account>().Single();
var openCases = results.Of<Case>();   // or results[2]
```

Each query is materialized (and tracked) as if it had run on its own; results longer than a page fetch the rest as usual. Nothing is sent until every query is translated, and a query that Salesforce rejects fails the batch with its `SalesforceApiException`. The queries must come from the context the batch runs on; `WithBulkApi()` queries can't be batched. A replaced `ISalesforceQueryExecutor` runs the batch through its `ExecuteBatchAsync` (by default, one query at a time).

## Raw SOQL

For queries LINQ can't express, write SOQL and get tracked entities back:

```csharp
var accounts = await context.Accounts
    .FromSoql($"SELECT Id, Name, Industry FROM Account WHERE Name = {name} WITH USER_MODE")
    .ToListAsync();
```

Interpolated values are sent as escaped SOQL literals, so user input can't change the query; they're logged as `:p0` placeholders unless sensitive data logging is on. `FromSoqlRaw(string)` runs text as-is (never build it from user input). The query must select every field the entity maps.

SOQL can't wrap a query in another, so LINQ operators after `FromSoql` are merged into its text:
- `Where` is combined with its `WHERE`, including global query filters.
- `OrderBy` replaces its `ORDER BY`.
- `Take`/`Skip` become `LIMIT`/`OFFSET`, `Count`/`Any` become `COUNT()`, and `First`/`Single` add a `LIMIT`.
- `Select` works as usual.

```csharp
var page = await context.Accounts
    .FromSoql($"SELECT Id, Name, Industry FROM Account WHERE Industry = {industry} WITH USER_MODE")
    .Where(a => a.Name.StartsWith("A"))
    .OrderBy(a => a.Name)
    .Take(20)
    .ToListAsync();
// SELECT Id, Name, Industry FROM Account WHERE (Industry = 'Energy') AND (Name LIKE 'A%') WITH USER_MODE ORDER BY Name ASC LIMIT 20
```

Operators that would change what the text means fail with an explanation, e.g. a filter after its `LIMIT`, `GROUP BY` or `OFFSET`. So do joins through navigations, which would need fields the text doesn't select.

### List views

Query what a list view shows, as an admin or user defined it. Its filters, scope (e.g. "My Accounts") and sort order come from the view, and LINQ composes onto it:

```csharp
var mine = await context.Accounts.FromListViewAsync("MyAccounts");        // developer name, label or Id
var recent = await mine.Where(a => a.Industry == "Energy").Take(20).ToListAsync();
// SELECT Id, Industry, Name FROM Account USING SCOPE mine WHERE (Industry = 'Energy') ORDER BY Name ASC NULLS LAST, Id ASC NULLS LAST LIMIT 20
```

- **Reading the view:** its definition is read when `FromListViewAsync` is called: its Id by name, then its query (`client.GetListViewsAsync`, `DescribeListViewAsync`).
- **Fields and filters:** the query selects the entity's fields, not the view's columns. An entity mapped to a record type keeps its record-type filter.
- **Naming a view:** a label several views share is refused. Name the view by its developer name instead.
- **Composing:** as with `FromSoql`.
- **Testing:** not in an in-memory org, which doesn't run SOQL text.

## Search (SOSL)

`Search` runs a SOSL search over the object's records, and the LINQ operators composed onto it go into its `RETURNING` clause:

```csharp
var found = await context.Accounts
    .Search("acme*", SalesforceSearchScope.NameFields)   // FIND {acme*} IN NAME FIELDS
    .Where(a => a.Industry == "Energy")
    .OrderBy(a => a.Name)
    .Take(20)
    .ToListAsync();
// FIND {acme*} IN NAME FIELDS RETURNING Account(Id, Industry, Name WHERE (Industry = 'Energy') ORDER BY Name ASC LIMIT 20)
```

The terms are a SOSL search expression (`*` and `?` wildcards, `"phrases"`, `AND`, `OR`, `AND NOT`), sent as a query parameter. To search for user input as plain text, pass `SalesforceSearch.Escape(input)`, which escapes the reserved characters. Braces are always escaped, so terms can't end the `FIND` clause. `Where`, `OrderBy`, `Skip`, `Take`, `Select`, parent fields and `First` work; counting, grouping, child relationships (`Include` of a collection), polymorphic parents and filters on child records fail with an explanation, as do `WithUserMode()` and `IncludeDeleted()`. A search returns at most 2,000 records, and Salesforce's search index updates shortly after a change, so a record just saved may not be found yet.

`EF.Functions.Highlight` reads a field as HTML with the terms marked (SOSL's `WITH HIGHLIGHT`): `Select(a => new { a.Id, Name = EF.Functions.Highlight(a.Name) })` gives `"<mark>Acme</mark> R&amp;D"`, ready to render. The text is HTML-encoded as Salesforce returns it, and values without a highlight are encoded alike. Salesforce highlights name fields. Filter and order by the field itself, not the highlight.

To search several objects with one request, pass their searches (same terms and scope, different objects) to `SearchAsync`:

```csharp
var results = await context.SearchAsync(
    context.Accounts.Search("acme*").OrderBy(a => a.Name).Take(10),
    context.Contacts.Search("acme*").Where(c => c.Email != null));
// FIND {acme*} IN ALL FIELDS RETURNING Account(... ORDER BY Name ASC LIMIT 10), Contact(... WHERE ...)

var accounts = results.Of<Account>();   // or results[0]
var contacts = results.Of<Contact>();
```

Each query's results are materialized and tracked as if it had run on its own.

## Suggestions (type-ahead)

For an autocomplete, ask Salesforce for the records whose name matches what the user is typing. Its own type-ahead (`search/suggestions`) does the matching, and the records come back as entities, most relevant first:

```csharp
var accounts = await context.Accounts.SuggestAsync("acm", limit: 10);   // at least 3 characters
```

- **Freshness:** unlike `Search()`, recently created records are suggested at once.
- **Without EF:** `ISalesforceClient.SuggestAsync(object, text)` returns the Ids and names.
