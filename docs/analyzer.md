# Analyzer: untranslatable LINQ

The provider's package includes an analyzer. It flags LINQ that SOQL can't express where it's written, rather than when the query runs:

| ID | Flags | E.g. |
|----|-------|------|
| SFEF101 | Operators SOQL has nothing for: set operations, `Reverse`, `SkipWhile`/`TakeWhile`, `TakeLast`/`SkipLast`, `Append`/`Prepend`, `Zip`, `Aggregate`, `Count`/`Any`/`All` after `Skip`/`Take` that the provider can't count from the page's rows: in another query's lambda, with a filter or another page after the page (`Skip(5).Where(...).Count()`, `Take(5).Skip(1).Count()`), `Distinct` of values after it, a condition over a page of distinct values or groups, or over `FromSoql`, `Contains` on a query other than a top-level one of a field's values (also of a page) or, in a top-level query's filter, one of another object's own field tested for a field of the row, `Cast`, `RightJoin`, `GroupBy` returning groups after `Where`, `OrderBy`, `Skip`/`Take` or `Distinct` of them, or to `First`/`Single`, of a page, of distinct values, of `FromSoql`, by `EF.Functions.Rollup`/`Cube`, or in another query's lambda (a query's final `GroupBy` is grouped on the client) | `context.Accounts.Union(...)` |
| SFEF102 | Filters SOQL can't express | two fields compared (also with `Equals`), arithmetic or concatenation, `Length`, `Trim()`/`Substring()`..., `ToLower()`, `Math`, `??` over fields (`?:` only where a branch is one of these) |
| SFEF103 | `Last` without an order (or after `Skip`/`Take`), `ElementAt` without an order (ordering by a constant isn't one) | `context.Contacts.Last()` |

On a child relationship in a query (`a.Contacts....`, `Enumerable`'s operators, which EF Core makes the child subquery's), what the provider refuses there is flagged too:

- SFEF101: set operations, `Reverse`, `SkipWhile`/`TakeWhile`, `TakeLast`/`SkipLast` of the children, with what to do on children (select them with `ToList()` and combine after the query, order them the other way...).
- SFEF102: the children's filters (`Where`, and the predicates of `Count`, `Any`, `First`...), as a query's, in any lambda of the query's operators (`Select`, `Where`, `GroupBy`'s and `SelectMany`'s selectors...).
- SFEF102 also: a filter of the children comparing with the enclosing row's fields where the provider refuses it: in a filter or an ordering of the query's rows (`context.Accounts.Where(a => a.Contacts.Any(c => c.OwnerId == a.OwnerId))`), with a grandparent's fields, and, in a top-level query's projection (where the provider compares the children with their parent row's Ids, checkboxes, whole numbers, dates and date/times on the client), text, fractional numbers, enums and computed values (`a.Contacts.Count(c => c.LastName == a.Name)`). The analyzer doesn't see the model, so text compared with text is taken for Ids when both properties are named `Id` or end in `Id` (`c.OwnerId == a.OwnerId`, which the provider compares as Ids only when both are keys or foreign keys of the model). SFEF101 flags an ordering of the children by the enclosing row's fields (`a.Contacts.OrderBy(c => c.OwnerId == a.OwnerId)`). Comparisons with a variable (also a parameter of a lambda around the query, such as a handler's), with the child's own parent's fields (`c.Account.Name == "x"`), or of the relationship's lookup with the row's `Id` (`c.AccountId == a.Id`, the lookup told by its name: the row's type, or a navigation's, followed by `Id`) aren't flagged.
- SFEF103: `Last` or `ElementAt` of the children in a top-level query's projection (`context.Accounts.Select(a => a.Contacts.Last())`, also of grandchildren, and in `EF.CompileQuery`), as at the top level: without an order, or `Last` after `Skip`/`Take`.
- Not `Count`/`Any` after `Skip`/`Take` of a query of the child object matched to the row (a filter comparing one of its fields with one of the row's: `context.Contacts.Where(c => c.AccountId == a.Id).Take(1).Any()`) in a top-level query's projection, which is counted as its rows are read. Other paged counts in a projection still are.
- A child relationship is a navigation read on the lambda's own parameter, where that parameter is a row of a query over a context's set (or a child of one: `a.Contacts.Select(c => c.Cases....)`), not of a captured list (`cached.Select(x => x.Contacts.Last())`), nor a parent's children (`c.Account.Contacts`). Its elements must be an entity type of the context as far as its types tell: its sets' types and the classes their properties reach, not `[NotMapped]` properties nor `[Owned]`/`[ComplexType]` types. The outermost query's context decides whether it's over Salesforce.
- One child is checked only in a projection (`Last` in a filter or an ordering is refused ordered or not). `ElementAt(Index)` of the children isn't flagged: EF Core doesn't translate it, ordered or not.
- The client evaluation fix isn't offered for these (the children are read by the query either way). The *Order the other way* fix is.

```csharp
context.Accounts.Where(a => a.Name == a.Site)      // SFEF102: SOQL compares a field with a value, not with another field
```

- **What's checked:** queries on a context's `DbSet` (or `Set<T>()`), written on it or held in locals:
  - `var q = context.Accounts.Where(...); q.Last();`, chains of locals, and updates such as `if (...) q = q.Where(...);` are followed.
  - A local is followed only when every write to it is known: one assignment of a query (in its declaration or later), plus updates of itself. A local that may hold something else (assigned twice, passed by `ref`/`out`, aliased by a ref local, `??=`, a `foreach` or pattern variable) isn't checked.
  - `Last`/`ElementAt` on a local an update may order (`if (...) q = q.OrderBy(...)`) aren't flagged.
  - Queries passed through helper methods (`Active(context.Accounts).Last()`) aren't followed.
- **Code fix:** *Evaluate on the client (AsEnumerable())* inserts `.AsEnumerable()` before the operator, and the query up to there still runs in Salesforce. It's offered for `Union`, `UnionBy`, `Concat`, `SkipWhile`, `TakeWhile`, `Append`, `Prepend`, `Zip` and `Aggregate` (SFEF101). It's also offered for filters whose message suggests filtering on the client (SFEF102): arithmetic, two fields compared, `Length`, `Trim()`/`Substring()`... Case conversions and `??` get a rewrite in their message instead. The fix is offered only where the code keeps compiling and meaning the same:
  - The operator must then bind to LINQ to objects, and nothing after it may be a query again (`AsQueryable()`).
  - The expression must keep its type, so not `var q = ...Where(...)`, nor an async operator such as `ToListAsync()` after it.
  - It must not be inside another query's lambda.
  - Every lambda that moves to the client (the filter, and operators after it that would have been translated) must meet these conditions. The fix doesn't check the lambdas of the SFEF101 operator itself, since SOQL has no meaning for them.
    - It reads no navigation or complex property. Those aren't loaded on the client.
    - It calls no member of a nullable field. `a.Site.Trim()` throws where SOQL reads null.
    - It compares or passes on none of the record's text: `==`, `Equals`, `StartsWith`, `ids.Contains(a.Id)`... SOQL compares text case-insensitively, .NET case-sensitively. So the fix isn't offered for, e.g., `a.Name == a.Site`.
- **Code fix:** *Order the other way instead of Reverse()* rewrites `Reverse()` right after an ordering as the ordering reversed: `OrderBy(a => a.Name).ThenByDescending(a => a.Site).Reverse()` becomes `OrderByDescending(a => a.Name).ThenBy(a => a.Site)`, the same rows in the same order (SOQL sorts nulls first ascending and last descending). It's offered on a child relationship too (`a.Contacts.OrderBy(c => c.LastName).Reverse()`), and only when `Reverse()` directly follows `OrderBy`/`ThenBy` (not after `Take`, `Where` or `Select`) and the code keeps its type (not `var q = ...Reverse()`, which would become an `IOrderedQueryable`).
- **Which contexts:** in a project that references no other EF Core provider, every context. A provider is any assembly with a `Use*` extension of `DbContextOptionsBuilder`. Otherwise, only contexts configured with `UseSalesforce` in the project:
  - In their `OnConfiguring`: reported as you type.
  - Where they're registered (`AddDbContext<T>(o => o.UseSalesforce(...))` and the like): reported on builds.
- **Turning it off:** the warnings are ordinary ones: suppress them with `<NoWarn>` or `.editorconfig` where a query is meant to fail.
