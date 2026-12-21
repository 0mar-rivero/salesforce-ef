using Microsoft.EntityFrameworkCore;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests.Live.Differential;

/// <summary>
/// The differential cases: LINQ queries over the seeded records (<see cref="DifferentialData"/>), each run through the
/// provider against the org and as LINQ to objects over the same rows. To add one, append a <see cref="DiffCase"/> to the
/// list: a name, the query (over <see cref="DiffSource"/>), <c>Ordered = true</c> when it orders the rows totally (with a
/// tie-breaker), and <c>KnownDifference</c>/<c>Refused</c> with the documented reason when the provider departs from LINQ
/// on purpose. See docs/testing.md.
/// </summary>
public static class DifferentialCatalogue
{
    private const string PicklistOrder = "Salesforce sorts a picklist by the order of its values in the field's definition (Industry's "
                                         + "Other is last), not alphabetically; mapped to a string, LINQ to objects sorts it as text (the "
                                         + "provider's client and in-memory orderings follow the values a model lists, docs/querying.md). An "
                                         + "enum declared in the field's order sorts as the org does.";

    public static IReadOnlyList<DiffCase> All { get; } = Build().ToList();

    private static IEnumerable<DiffCase> Build()
    {
        var born1990 = new DateOnly(1990, 1, 1);
        var born2000 = new DateOnly(2000, 1, 1);
        var close = new DateOnly(2030, 1, 15);

        // Filters: nulls, negations and ranges of each type.
        yield return new("Contacts: Title == null", s => s.Contacts.Where(c => c.Title == null).Select(c => c.LastName));
        yield return new("Contacts: Title != null", s => s.Contacts.Where(c => c.Title != null).Select(c => c.LastName));
        yield return new("Contacts: Title == \"abe\" (case)", s => s.Contacts.Where(c => c.Title == "abe").Select(c => c.LastName));
        yield return new("Contacts: Title != \"Abe\"", s => s.Contacts.Where(c => c.Title != "Abe").Select(c => c.LastName));
        yield return new("Contacts: !(Title == \"Abe\")", s => s.Contacts.Where(c => !(c.Title == "Abe")).Select(c => c.LastName));
        yield return new("Contacts: Title.Equals(\"zed\")", s => s.Contacts.Where(c => c.Title!.Equals("zed")).Select(c => c.LastName));
        yield return new("Contacts: FirstName == \"alvaro\" (accent)", s => s.Contacts.Where(c => c.FirstName == "alvaro").Select(c => c.LastName));
        yield return new("Contacts: FirstName == \"ZOË\" (accent, case)", s => s.Contacts.Where(c => c.FirstName == "ZOË").Select(c => c.LastName));
        yield return new("Opportunities: IsPrivate", s => s.Opportunities.Where(o => o.IsPrivate).Select(o => o.Name));
        yield return new("Opportunities: !IsPrivate", s => s.Opportunities.Where(o => !o.IsPrivate).Select(o => o.Name));
        yield return new("Opportunities: IsPrivate != IsClosed", s => s.Opportunities.Where(o => o.IsPrivate != o.IsClosed).Select(o => o.Name));
        yield return new("Opportunities: IsWon == (Amount > 0)", s => s.Opportunities.Where(o => o.IsWon == (o.Amount > 0)).Select(o => o.Name));
        yield return new("Contacts: Birthdate == null", s => s.Contacts.Where(c => c.Birthdate == null).Select(c => c.LastName));
        yield return new("Contacts: Birthdate > 1990", s => s.Contacts.Where(c => c.Birthdate > born1990).Select(c => c.LastName));
        yield return new("Contacts: !(Birthdate > 1990)", s => s.Contacts.Where(c => !(c.Birthdate > born1990)).Select(c => c.LastName));
        yield return new("Contacts: Birthdate in [1990, 2000)", s => s.Contacts.Where(c => c.Birthdate >= born1990 && c.Birthdate < born2000).Select(c => c.LastName));
        yield return new("Contacts: !(Birthdate in [1990, 2000))", s => s.Contacts.Where(c => !(c.Birthdate >= born1990 && c.Birthdate < born2000)).Select(c => c.LastName));
        yield return new("Contacts: Birthdate != 1990-05-17", s => s.Contacts.Where(c => c.Birthdate != new DateOnly(1990, 5, 17)).Select(c => c.LastName));
        // A member of a ?? (docs/querying.md): the field's date function, and the nulls when the fallback's member matches.
        yield return new("Contacts: Birthdate.GetValueOrDefault().Year > 1990", s => s.Contacts.Where(c => c.Birthdate.GetValueOrDefault().Year > 1990).Select(c => c.LastName));
        yield return new("Contacts: Birthdate.GetValueOrDefault().Year != 1990", s => s.Contacts.Where(c => c.Birthdate.GetValueOrDefault().Year != 1990).Select(c => c.LastName));
        yield return new("Contacts: (Birthdate ?? 2000).Year == 2000", s => s.Contacts.Where(c => (c.Birthdate ?? born2000).Year == 2000).Select(c => c.LastName));
        yield return new("Contacts: !((Birthdate ?? 1990).Month == 1)", s => s.Contacts.Where(c => !((c.Birthdate ?? born1990).Month == 1)).Select(c => c.LastName));
        yield return new("Contacts: (Birthdate ?? 2010-01-01).Day <= 4", s => s.Contacts.Where(c => (c.Birthdate ?? new DateOnly(2010, 1, 1)).Day <= 4).Select(c => c.LastName));
        yield return new("Opportunities: CloseDate > d ? IsPrivate : IsClosed", s => s.Opportunities.Where(o => o.CloseDate > close ? o.IsPrivate : o.IsClosed).Select(o => o.Name));
        yield return new("Accounts: NumberOfEmployees > 0", s => s.Accounts.Where(a => a.NumberOfEmployees > 0).Select(a => a.Name));
        yield return new("Accounts: !(NumberOfEmployees > 0)", s => s.Accounts.Where(a => !(a.NumberOfEmployees > 0)).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees <= 0", s => s.Accounts.Where(a => a.NumberOfEmployees <= 0).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees == null", s => s.Accounts.Where(a => a.NumberOfEmployees == null).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees != 100", s => s.Accounts.Where(a => a.NumberOfEmployees != 100).Select(a => a.Name));
        yield return new("Accounts: AnnualRevenue < 0", s => s.Accounts.Where(a => a.AnnualRevenue < 0).Select(a => a.Name));
        yield return new("Accounts: AnnualRevenue >= 99.99", s => s.Accounts.Where(a => a.AnnualRevenue >= 99.99m).Select(a => a.Name));
        yield return new("Accounts: !(AnnualRevenue >= 99.99)", s => s.Accounts.Where(a => !(a.AnnualRevenue >= 99.99m)).Select(a => a.Name));
        yield return new("Accounts: AnnualRevenue == 0", s => s.Accounts.Where(a => a.AnnualRevenue == 0).Select(a => a.Name));
        yield return new("Accounts: Industry == \"energy\" (picklist, case)", s => s.Accounts.Where(a => a.Industry == "energy").Select(a => a.Name));
        yield return new("Accounts: Industry != \"Energy\"", s => s.Accounts.Where(a => a.Industry != "Energy").Select(a => a.Name));
        yield return new("Opportunities: Quantity > 1.5", s => s.Opportunities.Where(o => o.Quantity > 1.5).Select(o => o.Name));
        yield return new("Opportunities: !(Quantity > 1.5)", s => s.Opportunities.Where(o => !(o.Quantity > 1.5)).Select(o => o.Name));
        yield return new("Opportunities: Amount == null || Amount < 0", s => s.Opportunities.Where(o => o.Amount == null || o.Amount < 0).Select(o => o.Name));
        yield return new("Opportunities: CloseDate < 2030-01-15", s => s.Opportunities.Where(o => o.CloseDate < close).Select(o => o.Name));
        yield return new("Opportunities: CloseDate == 2030-01-15", s => s.Opportunities.Where(o => o.CloseDate == close).Select(o => o.Name));
        yield return new("Opportunities: IsPrivate && Amount > 0", s => s.Opportunities.Where(o => o.IsPrivate && o.Amount > 0).Select(o => o.Name));
        yield return new("Opportunities: Probability >= 50", s => s.Opportunities.Where(o => o.Probability >= 50).Select(o => o.Name));
        yield return new("Opportunities: StageName == ClosedWon (enum picklist)", s => s.Opportunities.Where(o => o.StageName == DiffStage.ClosedWon).Select(o => o.Name));
        yield return new("Opportunities: StageName in [Prospecting, Closed Lost]", s => s.Opportunities.Where(o => new[] { DiffStage.Prospecting, DiffStage.ClosedLost }.Contains(o.StageName)).Select(o => o.Name));

        // Parents' fields, missing parents.
        yield return new("Contacts: Account.Industry == \"Technology\"", s => s.Contacts.Where(c => c.Account!.Industry == "Technology").Select(c => c.LastName));
        yield return new("Contacts: Account.Industry != \"Technology\"", s => s.Contacts.Where(c => c.Account!.Industry != "Technology").Select(c => c.LastName));
        yield return new("Contacts: Account == null", s => s.Contacts.Where(c => c.Account == null).Select(c => c.LastName));
        yield return new("Contacts: AccountId != null", s => s.Contacts.Where(c => c.AccountId != null).Select(c => c.LastName));
        yield return new("Contacts: Account.NumberOfEmployees > 5", s => s.Contacts.Where(c => c.Account!.NumberOfEmployees > 5).Select(c => c.LastName));
        yield return new("Contacts: !(Account.NumberOfEmployees > 5)", s => s.Contacts.Where(c => !(c.Account!.NumberOfEmployees > 5)).Select(c => c.LastName));
        yield return new("Contacts: ReportsTo.Title == null", s => s.Contacts.Where(c => c.ReportsTo!.Title == null).Select(c => c.LastName));
        yield return new("Contacts: ReportsTo.Account.Site == \"ACME\"", s => s.Contacts.Where(c => c.ReportsTo!.Account!.Site == "ACME").Select(c => c.LastName));
        yield return new("Opportunities: Account.AnnualRevenue < 100", s => s.Opportunities.Where(o => o.Account!.AnnualRevenue < 100).Select(o => o.Name));

        // Text methods, LIKE, text ranges.
        yield return new("Contacts: FirstName.StartsWith(\"a\")", s => s.Contacts.Where(c => c.FirstName!.StartsWith("a")).Select(c => c.LastName));
        yield return new("Contacts: !FirstName.StartsWith(\"a\")", s => s.Contacts.Where(c => !c.FirstName!.StartsWith("a")).Select(c => c.LastName));
        yield return new("Contacts: FirstName.Contains(\"O\")", s => s.Contacts.Where(c => c.FirstName!.Contains("O")).Select(c => c.LastName));
        yield return new("Contacts: FirstName.EndsWith(\"E\")", s => s.Contacts.Where(c => c.FirstName!.EndsWith("E")).Select(c => c.LastName));
        yield return new("Contacts: FirstName.Contains(\"'\")", s => s.Contacts.Where(c => c.FirstName!.Contains("'")).Select(c => c.LastName));
        yield return new("Contacts: FirstName.Contains(\" \")", s => s.Contacts.Where(c => c.FirstName!.Contains(" ")).Select(c => c.LastName));
        yield return new("Contacts: FirstName.StartsWith(\"a\", OrdinalIgnoreCase)",
            s => s.Contacts.Where(c => c.FirstName!.StartsWith("a", StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName));
        // Ids compared ignoring case: the one Id that equals the value ignoring case (Salesforce matches Ids with their case).
        yield return new("Contacts: AccountId.Equals(an Id in uppercase, OrdinalIgnoreCase)", s =>
        {
            var id = s.Accounts.OrderBy(a => a.Name).Select(a => a.Id).First().ToUpperInvariant();
            return s.Contacts.Where(c => c.AccountId!.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(c => c.LastName);
        });
        yield return new("Contacts: !string.Equals(Id, an Id in lowercase, InvariantCultureIgnoreCase)", s =>
        {
            var id = s.Contacts.OrderBy(c => c.LastName).Select(c => c.Id).First().ToLowerInvariant();
            return s.Contacts.Where(c => !string.Equals(c.Id, id, StringComparison.InvariantCultureIgnoreCase)).Select(c => c.LastName);
        });
        yield return new("Contacts: AccountId.StartsWith(\"001\")", s => s.Contacts.Where(c => c.AccountId!.StartsWith("001")).Select(c => c.LastName))
        {
            Refused = "Salesforce rejects LIKE of an Id or a lookup (INVALID_QUERY_FILTER_OPERATOR, checked in an org): StartsWith, EndsWith and Contains of one are refused (docs/querying.md)."
        };
        yield return new("Accounts: Site.Contains(\"%\")", s => s.Accounts.Where(a => a.Site!.Contains("%")).Select(a => a.Name));
        yield return new("Accounts: Site.StartsWith(\"_\")", s => s.Accounts.Where(a => a.Site!.StartsWith("_")).Select(a => a.Name));
        yield return new("Accounts: Site.StartsWith(\"acme\")", s => s.Accounts.Where(a => a.Site!.StartsWith("acme")).Select(a => a.Name));
        yield return new("Contacts: Like(FirstName, \"_n%\")", s => s.Contacts.Where(c => EF.Functions.Like(c.FirstName, "_n%")).Select(c => c.LastName));
        yield return new("Accounts: Like(Site, \"%co.\")", s => s.Accounts.Where(a => EF.Functions.Like(a.Site, "%co.")).Select(a => a.Name));
        yield return new("Accounts: !Like(Site, \"a%\")", s => s.Accounts.Where(a => !EF.Functions.Like(a.Site, "a%")).Select(a => a.Name));
        yield return new("Accounts: Like(Site, \"\\_%\")", s => s.Accounts.Where(a => EF.Functions.Like(a.Site, "\\_%")).Select(a => a.Name));
        yield return new("Contacts: string.Compare(Title, \"M\") < 0", s => s.Contacts.Where(c => string.Compare(c.Title, "M") < 0).Select(c => c.LastName));
        yield return new("Contacts: !(string.Compare(Title, \"M\") > 0)", s => s.Contacts.Where(c => !(string.Compare(c.Title, "M") > 0)).Select(c => c.LastName));
        yield return new("Contacts: FirstName.CompareTo(\"b\") >= 0 (accents)", s => s.Contacts.Where(c => c.FirstName!.CompareTo("b") >= 0).Select(c => c.LastName));
        yield return new("Contacts: Department in [\"sales\", \"OPS\"]", s => s.Contacts.Where(c => new[] { "sales", "OPS" }.Contains(c.Department)).Select(c => c.LastName));
        yield return new("Contacts: Department not in [\"sales\"]", s => s.Contacts.Where(c => !new[] { "sales" }.Contains(c.Department)).Select(c => c.LastName));
        yield return new("Contacts: Department in [null, \"Ops\"]", s => s.Contacts.Where(c => new[] { null, "Ops" }.Contains(c.Department)).Select(c => c.LastName));
        yield return new("Contacts: FirstName.ToUpper() in a projection", s => s.Contacts.OrderBy(c => c.LastName).Select(c => new { c.LastName, Upper = c.FirstName!.ToUpper() })) { Ordered = true };
        yield return new("Contacts: (int?)FirstName.Length in a projection", s => s.Contacts.Select(c => new { c.LastName, Length = (int?)c.FirstName!.Length }));
        // A case conversion of a field compared with a value: the field compared (SOQL ignores case), no match for a value
        // the conversion doesn't leave as it is.
        var term = "AN";
        yield return new("Contacts: Where FirstName.ToUpper() == \"ANA\"", s => s.Contacts.Where(c => c.FirstName!.ToUpper() == "ANA").Select(c => c.LastName));
        yield return new("Contacts: FirstName.ToLower() == \"Ana\" (never)", s => s.Contacts.Where(c => c.FirstName!.ToLower() == "Ana").Select(c => c.LastName));
        yield return new("Contacts: FirstName.ToLower().Contains(term.ToLower()) (accents)", s => s.Contacts.Where(c => c.FirstName!.ToLower().Contains(term.ToLower())).Select(c => c.LastName));
        yield return new("Contacts: FirstName.ToLower().StartsWith(term) (never)", s => s.Contacts.Where(c => c.FirstName!.ToLower().StartsWith(term)).Select(c => c.LastName));
        yield return new("Contacts: Title.ToUpperInvariant() != \"ZED\"", s => s.Contacts.Where(c => c.Title!.ToUpperInvariant() != "ZED").Select(c => c.LastName));
        yield return new("Contacts: FirstName.ToLower().Equals(\"Ana\") (never)", s => s.Contacts.Where(c => c.FirstName!.ToLower().Equals("Ana")).Select(c => c.LastName));
        yield return new("Contacts: string.Equals(FirstName.ToUpper(), \"ANA\")", s => s.Contacts.Where(c => string.Equals(c.FirstName!.ToUpper(), "ANA")).Select(c => c.LastName));
        yield return new("Contacts: !Department.ToLower().EndsWith(\"s\")", s => s.Contacts.Where(c => !c.Department!.ToLower().EndsWith("s")).Select(c => c.LastName));

        // A long text area: read, but neither filtered on nor sorted by in Salesforce ("can not be filtered/sorted in a query
        // call"), so refused up front when marked (IsSalesforceFilterable/IsSalesforceSortable(false)).
        yield return new("Accounts: Description in a projection (long text area)", s => s.Accounts.OrderBy(a => a.Name).Select(a => new { a.Name, a.Description })) { Ordered = true };
        yield return new("Accounts: Where Description != null (long text area)", s => s.Accounts.Where(a => a.Description != null).Select(a => a.Name))
        {
            Refused = "Salesforce can't filter on a long text area (filterable: false in the describe): marked with IsSalesforceFilterable(false), the condition is refused before it's sent (docs/model.md)."
        };
        yield return new("Contacts: Where Account.Description.Contains(\"notes\") (parent's long text area)",
            s => s.Contacts.Where(c => c.Account!.Description!.Contains("notes")).Select(c => c.LastName))
        {
            Refused = "Salesforce can't filter on a long text area, also a parent's: refused before it's sent (docs/model.md)."
        };
        yield return new("Accounts: OrderBy Description (long text area)", s => s.Accounts.OrderBy(a => a.Description).ThenBy(a => a.Name).Select(a => a.Name))
        {
            Ordered = true,
            Refused = "Salesforce can't sort by a long text area (sortable: false in the describe): marked with IsSalesforceSortable(false), the ordering is refused before it's sent (docs/model.md)."
        };

        // Orderings, ascending and descending, multi-key, nullable and parents' fields.
        yield return new("Contacts: OrderBy Birthdate, LastName", s => s.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderByDescending Birthdate, LastName", s => s.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderBy Title, LastName (case ties)", s => s.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => new { c.LastName, c.Title })) { Ordered = true };
        yield return new("Contacts: OrderByDescending Title, LastName desc", s => s.Contacts.OrderByDescending(c => c.Title).ThenByDescending(c => c.LastName).Select(c => new { c.LastName, c.Title }))
        {
            Ordered = true
        };
        yield return new("Opportunities: OrderBy IsClosed, CloseDate desc, Name",
            s => s.Opportunities.OrderBy(o => o.IsClosed).ThenByDescending(o => o.CloseDate).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Contacts: OrderBy Account.Name, LastName", s => s.Contacts.OrderBy(c => c.Account!.Name).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderByDescending Account.NumberOfEmployees, LastName",
            s => s.Contacts.OrderByDescending(c => c.Account!.NumberOfEmployees).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderByDescending ReportsTo.Birthdate, LastName",
            s => s.Contacts.OrderByDescending(c => c.ReportsTo!.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Opportunities: OrderBy Amount, Name", s => s.Opportunities.OrderBy(o => o.Amount).ThenBy(o => o.Name).Select(o => new { o.Name, o.Amount })) { Ordered = true };
        yield return new("Opportunities: OrderByDescending Amount, Name", s => s.Opportunities.OrderByDescending(o => o.Amount).ThenBy(o => o.Name).Select(o => new { o.Name, o.Amount })) { Ordered = true };
        yield return new("Opportunities: OrderByDescending Quantity, Name", s => s.Opportunities.OrderByDescending(o => o.Quantity).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderBy CloseDate, Amount desc, Name",
            s => s.Opportunities.OrderBy(o => o.CloseDate).ThenByDescending(o => o.Amount).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderBy IsPrivate desc, Name", s => s.Opportunities.OrderByDescending(o => o.IsPrivate).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderBy NextStep, Name (accents, case)", s => s.Opportunities.OrderBy(o => o.NextStep).ThenBy(o => o.Name).Select(o => new { o.Name, o.NextStep }))
        {
            Ordered = true
        };
        yield return new("Accounts: OrderBy Site, Name (accents, punctuation)", s => s.Accounts.OrderBy(a => a.Site).ThenBy(a => a.Name).Select(a => a.Site)) { Ordered = true };
        yield return new("Accounts: OrderByDescending Site, Name", s => s.Accounts.OrderByDescending(a => a.Site).ThenBy(a => a.Name).Select(a => a.Site)) { Ordered = true };
        yield return new("Contacts: OrderBy FirstName, LastName (accents)", s => s.Contacts.OrderBy(c => c.FirstName).ThenBy(c => c.LastName).Select(c => c.FirstName)) { Ordered = true };
        // Text as Salesforce orders it (checked in an en_US org): ASCII first, punctuation before digits before letters,
        // the letters ignoring case, then other characters by code point, with case (µ U+00B5, Á, ÿ U+00FF, Ā U+0100).
        yield return new("Contacts: OrderByDescending FirstName, LastName (code points)",
            s => s.Contacts.OrderByDescending(c => c.FirstName).ThenBy(c => c.LastName).Select(c => new { c.LastName, c.FirstName })) { Ordered = true };
        yield return new("Contacts: OrderBy Title, LastName (punctuation, digits)", s => s.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.Title)) { Ordered = true };
        yield return new("Contacts: string.Compare(Title, \"a\") < 0 (punctuation, digits)", s => s.Contacts.Where(c => string.Compare(c.Title, "a") < 0).Select(c => c.LastName));
        yield return new("Contacts: FirstName.CompareTo(\"ÿ\") > 0 (code points)", s => s.Contacts.Where(c => c.FirstName!.CompareTo("ÿ") > 0).Select(c => c.LastName));
        yield return new("Contacts: GroupBy FirstName OrderBy Key (client groups)",
            s => s.Contacts.GroupBy(c => c.FirstName).OrderBy(g => g.Key).Select(g => new { g.Key, Names = g.Select(c => c.LastName).OrderBy(n => n).ToList() })) { Ordered = true, IgnoreCase = true };
        // Industry is a string picklist, whose order the model doesn't know: the org puts Other last (its definition order).
        yield return new("Accounts: OrderBy Industry (string picklist), Name", s => s.Accounts.OrderBy(a => a.Industry).ThenBy(a => a.Name).Select(a => new { a.Name, a.Industry }))
        {
            Ordered = true, KnownDifference = PicklistOrder
        };
        // An enum picklist declared in the field's order: LINQ sorts it as Salesforce does.
        yield return new("Opportunities: OrderBy StageName (enum picklist), Name", s => s.Opportunities.OrderBy(o => o.StageName).ThenBy(o => o.Name).Select(o => new { o.Name, o.StageName }))
        {
            Ordered = true
        };
        yield return new("Opportunities: OrderByDescending StageName, Name", s => s.Opportunities.OrderByDescending(o => o.StageName).ThenBy(o => o.Name).Select(o => o.Name))
        {
            Ordered = true
        };

        // Orderings by a ?? (docs/querying.md): SOQL's ordering of the field when the fallback is below or above every value
        // (a variable's decided when the query runs), otherwise sorted on the client when nothing pages the rows after it.
        yield return new("Accounts: OrderBy AnnualRevenue ?? 0, Name (client)", s => s.Accounts.OrderBy(a => a.AnnualRevenue ?? 0).ThenBy(a => a.Name).Select(a => new { a.Name, a.AnnualRevenue }))
        {
            Ordered = true
        };
        yield return new("Accounts: OrderByDescending NumberOfEmployees.GetValueOrDefault(), Name (client)",
            s => s.Accounts.OrderByDescending(a => a.NumberOfEmployees.GetValueOrDefault()).ThenBy(a => a.Name).Select(a => a.Name)) { Ordered = true };
        yield return new("Opportunities: OrderBy IsClosed, Amount ?? 50, Name (client, within ties)",
            s => s.Opportunities.OrderBy(o => o.IsClosed).ThenBy(o => o.Amount ?? 50).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderBy Amount ?? decimal.MaxValue, Name (NULLS LAST)",
            s => s.Opportunities.OrderBy(o => o.Amount ?? decimal.MaxValue).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderByDescending Amount ?? decimal.MinValue, Name Take 3",
            s => s.Opportunities.OrderByDescending(o => o.Amount ?? decimal.MinValue).ThenBy(o => o.Name).Take(3).Select(o => o.Name)) { Ordered = true };
        yield return new("Contacts: OrderBy Birthdate ?? 1990, LastName (client)",
            s => s.Contacts.OrderBy(c => c.Birthdate ?? born1990).ThenBy(c => c.LastName).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderBy Birthdate ?? DateOnly.MaxValue, LastName Take 4 (NULLS LAST)",
            s => s.Contacts.OrderBy(c => c.Birthdate ?? DateOnly.MaxValue).ThenBy(c => c.LastName).Take(4).Select(c => c.LastName)) { Ordered = true };
        yield return new("Accounts: OrderByDescending Site ?? \"\", Name", s => s.Accounts.OrderByDescending(a => a.Site ?? "").ThenBy(a => a.Name).Select(a => a.Name)) { Ordered = true };
        yield return new("Accounts: OrderBy Site ?? \"m\", Name (client text)", s => s.Accounts.OrderBy(a => a.Site ?? "m").ThenBy(a => a.Name).Select(a => a.Name))
        {
            Ordered = true, CompareTextOnClient = true
        };
        yield return new("Accounts: children OrderBy Birthdate ?? DateOnly.MinValue",
            s => s.Accounts.OrderBy(a => a.Name).Select(a => new { a.Name, Contacts = a.Contacts.OrderBy(c => c.Birthdate ?? DateOnly.MinValue).ThenBy(c => c.LastName).Select(c => c.LastName).ToList() }))
        {
            Ordered = true
        };
        yield return new("Accounts: OrderBy AnnualRevenue ?? 0 Take 3", s => s.Accounts.OrderBy(a => a.AnnualRevenue ?? 0).ThenBy(a => a.Name).Take(3).Select(a => a.Name))
        {
            Refused = "A ?? whose fallback may sort among the values is sorted on the client, so Skip, Take, First, Last and ElementAt can't follow it (docs/querying.md)."
        };

        // Paging and single rows.
        yield return new("Contacts: OrderBy LastName Skip 2 Take 3", s => s.Contacts.OrderBy(c => c.LastName).Skip(2).Take(3).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderByDescending Birthdate Take 4", s => s.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).Take(4).Select(c => c.LastName)) { Ordered = true };
        yield return new("Contacts: OrderBy Title, LastName First", s => s.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.LastName).First());
        yield return new("Contacts: OrderBy Birthdate, LastName Last", s => s.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName).Last());
        yield return new("Contacts: OrderByDescending Birthdate, LastName First", s => s.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).First());
        yield return new("Opportunities: OrderBy Amount, Name LastOrDefault", s => s.Opportunities.OrderBy(o => o.Amount).ThenBy(o => o.Name).Select(o => o.Name).LastOrDefault());
        yield return new("Contacts: OrderBy Birthdate, LastName ElementAt 2", s => s.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName).ElementAt(2));
        yield return new("Contacts: Single by LastName", s => s.Contacts.Single(c => c.LastName == s.Marker + "c03"));
        yield return new("Contacts: SingleOrDefault of none", s => s.Contacts.SingleOrDefault(c => c.FirstName == "nobody"));
        yield return new("Contacts: Single of several throws", s => s.Contacts.Single(c => c.Title == "zed"));
        yield return new("Contacts: FirstOrDefault Title == \"ZED\" by LastName", s => s.Contacts.OrderBy(c => c.LastName).Where(c => c.Title == "ZED").Select(c => c.LastName).FirstOrDefault());
        yield return new("Contacts: First of none throws", s => s.Contacts.First(c => c.Title == "nope"));
        yield return new("Contacts: Count after Skip/Take", s => s.Contacts.OrderBy(c => c.LastName).Skip(2).Take(5).Count());
        yield return new("Contacts: Any(Birthdate == null) after Skip/Take", s => s.Contacts.OrderBy(c => c.LastName).Skip(9).Take(5).Any(c => c.Birthdate == null));
        yield return new("Contacts: All(Birthdate != null) after Take", s => s.Contacts.OrderBy(c => c.LastName).Take(2).All(c => c.Birthdate != null));
        yield return new("Contacts: Count(Title == \"zed\") after Take", s => s.Contacts.OrderBy(c => c.LastName).Take(6).Count(c => c.Title == "zed"));

        // Distinct.
        yield return new("Contacts: Distinct Department (case)", s => s.Contacts.Select(c => c.Department).Distinct())
        {
            IgnoreCase = true // Salesforce groups text ignoring case and returns one row's spelling.
        };
        yield return new("Opportunities: Distinct StageName", s => s.Opportunities.Select(o => o.StageName).Distinct());
        yield return new("Opportunities: Distinct IsPrivate Count", s => s.Opportunities.Select(o => o.IsPrivate).Distinct().Count());
        yield return new("Accounts: Distinct NumberOfEmployees Take 3 Any(> 5)", s => s.Accounts.Select(a => a.NumberOfEmployees).Distinct().OrderBy(n => n).Take(3).Any(n => n > 5));
        yield return new("Contacts: Distinct Department Take 3 Any(== \"sales\")", s => s.Contacts.Select(c => c.Department).Distinct().Take(3).Any(d => d == "sales"))
        {
            Refused = "Without CompareTextOnClient(), a text condition over a page of distinct values is refused: the client would need Salesforce's collation (docs/querying.md)."
        };

        // Aggregates.
        yield return new("Contacts: Count", s => s.Contacts.Count());
        yield return new("Contacts: Count(Title == null)", s => s.Contacts.Count(c => c.Title == null));
        yield return new("Opportunities: Sum Amount", s => s.Opportunities.Sum(o => o.Amount));
        yield return new("Opportunities: Min/Max/Average Amount", s => new[] { s.Opportunities.Min(o => o.Amount), s.Opportunities.Max(o => o.Amount), s.Opportunities.Average(o => o.Amount) });
        yield return new("Opportunities: Average Quantity", s => s.Opportunities.Average(o => o.Quantity));
        yield return new("Opportunities: Sum Amount of none", s => s.Opportunities.Where(o => o.Name == "none").Sum(o => o.Amount));
        yield return new("Opportunities: Max Amount of none", s => s.Opportunities.Where(o => o.Name == "none").Max(o => o.Amount));
        yield return new("Contacts: Max Birthdate", s => s.Contacts.Max(c => c.Birthdate));
        yield return new("Accounts: Sum NumberOfEmployees", s => s.Accounts.Sum(a => a.NumberOfEmployees));
        yield return new("Contacts: Any(Title == \"zed\")", s => s.Contacts.Any(c => c.Title == "zed"));
        yield return new("Opportunities: All(Amount > -100)", s => s.Opportunities.All(o => o.Amount > -100));
        yield return new("Contacts: Select(LastName).Contains", s => s.Contacts.Select(c => c.LastName).Contains(s.Marker + "C05"));

        // GROUP BY, HAVING, ROLLUP.
        yield return new("Contacts: GroupBy Department Count (case)", s => s.Contacts.GroupBy(c => c.Department).Select(g => new { g.Key, Count = g.Count() })) { IgnoreCase = true };
        yield return new("Opportunities: GroupBy StageName aggregates", s => s.Opportunities.GroupBy(o => o.StageName).Select(g => new
        {
            g.Key, Count = g.Count(), Sum = g.Sum(o => o.Amount), Max = g.Max(o => o.Quantity), Average = g.Average(o => o.Amount), Min = g.Min(o => o.CloseDate)
        }));
        yield return new("Opportunities: GroupBy StageName HAVING Count > 1", s => s.Opportunities.GroupBy(o => o.StageName).Where(g => g.Count() > 1).Select(g => g.Key));
        yield return new("Opportunities: GroupBy StageName HAVING Sum < 100", s => s.Opportunities.GroupBy(o => o.StageName).Where(g => g.Sum(o => o.Amount) < 100).Select(g => g.Key));
        yield return new("Opportunities: GroupBy StageName HAVING !(Max(Amount) > 0)", s => s.Opportunities.GroupBy(o => o.StageName).Where(g => !(g.Max(o => o.Amount) > 0)).Select(g => g.Key));
        yield return new("Opportunities: GroupBy StageName OrderBy Key", s => s.Opportunities.GroupBy(o => o.StageName).OrderBy(g => g.Key).Select(g => new { g.Key, Count = g.Count() }))
        {
            Ordered = true
        };
        yield return new("Opportunities: GroupBy StageName OrderByDescending Key Take 3 (client groups)",
            s => s.Opportunities.GroupBy(o => o.StageName).OrderByDescending(g => g.Key).Take(3).Select(g => g.Key)) { Ordered = true };
        yield return new("Opportunities: GroupBy StageName OrderByDescending Max(Quantity), Key",
            s => s.Opportunities.GroupBy(o => o.StageName).OrderByDescending(g => g.Max(o => o.Quantity)).ThenBy(g => g.Key).Select(g => g.Key)) { Ordered = true };
        yield return new("Opportunities: GroupBy StageName OrderBy Sum(Amount), Key (negative sums)",
            s => s.Opportunities.GroupBy(o => o.StageName).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount) }))
        {
            Ordered = true
        };
        yield return new("Opportunities: GroupBy StageName OrderByDescending Sum(Amount), Key Desc (negative sums)",
            s => s.Opportunities.GroupBy(o => o.StageName).OrderByDescending(g => g.Sum(o => o.Amount)).ThenByDescending(g => g.Key).Select(g => g.Key))
        {
            Ordered = true
        };
        yield return new("Opportunities: GroupBy AccountId OrderBy Sum(Amount), Key (sums of 0 and of nulls)",
            s => s.Opportunities.GroupBy(o => o.AccountId).OrderBy(g => g.Sum(o => o.Amount)).ThenBy(g => g.Key).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount) }))
        {
            Ordered = true
        };
        yield return new("Opportunities: GroupBy AccountId Count", s => s.Opportunities.GroupBy(o => o.AccountId).Select(g => new { g.Key, Count = g.Count() }));
        yield return new("Contacts: GroupBy Account.Industry Count", s => s.Contacts.GroupBy(c => c.Account!.Industry).Select(g => new { g.Key, Count = g.Count() }));
        yield return new("Opportunities: GroupBy (IsPrivate, IsClosed)",
            s => s.Opportunities.GroupBy(o => new { o.IsPrivate, o.IsClosed }).Select(g => new { g.Key.IsPrivate, g.Key.IsClosed, Count = g.Count(), Sum = g.Sum(o => o.Amount) }));
        yield return new("Contacts: GroupBy Birthdate.Year", s => s.Contacts.GroupBy(c => (int?)c.Birthdate!.Value.Year).Select(g => new { Year = g.Key, Count = g.Count() }))
        {
            Expected = s => s.Contacts.AsEnumerable().GroupBy(c => c.Birthdate?.Year).Select(g => new { Year = g.Key, Count = g.Count() })
        };
        yield return new("Opportunities: GroupBy Count", s => s.Opportunities.GroupBy(o => o.StageName).Count());
        yield return new("Opportunities: Rollup StageName", s => s.Opportunities.GroupBy(o => EF.Functions.Rollup((DiffStage?)o.StageName))
            .Select(g => new { g.Key, Subtotal = EF.Functions.Grouping(g.Key), Count = g.Count(), Sum = g.Sum(o => o.Amount) }))
        {
            Expected = s => s.Opportunities.AsEnumerable().GroupBy(o => o.StageName).Select(g => new { Key = (DiffStage?)g.Key, Subtotal = false, Count = g.Count(), Sum = g.Sum(o => o.Amount) })
                .Append(new { Key = (DiffStage?)null, Subtotal = true, Count = s.Opportunities.Count(), Sum = s.Opportunities.Sum(o => o.Amount) })
        };

        // Groups returned or composed further, on the client (#118).
        yield return new("Contacts: GroupBy Department ToList", s => s.Contacts.GroupBy(c => c.Department)) { IgnoreCase = true };
        yield return new("Contacts: GroupBy Department Where Count > 1 OrderBy Key Select",
            s => s.Contacts.GroupBy(c => c.Department).Where(g => g.Count() > 1).OrderBy(g => g.Key)
                .Select(g => new { g.Key, Count = g.Count(), Names = g.Select(c => c.LastName).OrderBy(n => n).ToList() })) { Ordered = true, IgnoreCase = true };
        yield return new("Contacts: GroupBy Title Where Key == \"zed\"", s => s.Contacts.GroupBy(c => c.Title).Where(g => g.Key == "zed").Select(g => g.Count()));
        yield return new("Contacts: GroupBy AccountId OrderBy Key Take 2", s => s.Contacts.GroupBy(c => c.AccountId).OrderBy(g => g.Key).Take(2).Select(g => g.Count())) { Ordered = true };
        yield return new("Opportunities: GroupBy StageName OrderByDescending Count First",
            s => s.Opportunities.GroupBy(o => o.StageName).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).First());
        yield return new("Contacts: GroupBy Title Any(Count > 2)", s => s.Contacts.GroupBy(c => c.Title).Any(g => g.Count() > 2));

        // More of the groups on the client (#123): aggregates, Last/ElementAt, a key filter pushed into SOQL.
        yield return new("Opportunities: GroupBy StageName OrderBy Key Take 3 Max(Count)", s => s.Opportunities.GroupBy(o => o.StageName).OrderBy(g => g.Key).Take(3).Max(g => g.Count()));
        yield return new("Opportunities: GroupBy StageName Sum of Counts", s => s.Opportunities.GroupBy(o => o.StageName).Sum(g => g.Count()));
        yield return new("Opportunities: GroupBy CloseDate OrderBy Key Last", s => s.Opportunities.GroupBy(o => o.CloseDate).OrderBy(g => g.Key).Select(g => new { g.Key, Count = g.Count() }).Last());
        yield return new("Opportunities: GroupBy StageName OrderBy Key ElementAt 1", s => s.Opportunities.GroupBy(o => o.StageName).OrderBy(g => g.Key).ElementAt(1).Key);
        yield return new("Contacts: GroupBy Department Where Key == \"sales\" (pushed down)", s => s.Contacts.GroupBy(c => c.Department).Where(g => g.Key == "sales")) { IgnoreCase = true };
        yield return new("Contacts: GroupBy Birthdate Where Key > 1990 (pushed down) Count", s => s.Contacts.GroupBy(c => c.Birthdate).Where(g => g.Key > born1990).Take(10).Count());
        yield return new("Opportunities: OrderBy Name Take 4 Sum Amount (page)", s => s.Opportunities.OrderBy(o => o.Name).Take(4).Sum(o => o.Amount));
        // (Not of TotalOpportunityQuantity: Salesforce can't group by it, "field can not be grouped", as Distinct needs.)
        yield return new("Accounts: Distinct NumberOfEmployees Average", s => s.Accounts.Select(a => a.NumberOfEmployees).Distinct().Average());

        // Child relationships in projections.
        yield return new("Accounts: Contacts' names", s => s.Accounts.OrderBy(a => a.Name).Select(a => new { a.Name, Contacts = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ToList() }))
        {
            Ordered = true
        };
        yield return new("Accounts: Contacts where Title == \"abe\"", s => s.Accounts.Select(a => new { a.Name, Abes = a.Contacts.Where(c => c.Title == "abe").Select(c => c.LastName).ToList() }));
        yield return new("Accounts: Contacts OrderByDescending Title", s => s.Accounts.OrderBy(a => a.Name)
            .Select(a => new { a.Name, Titles = a.Contacts.OrderByDescending(c => c.Title).ThenBy(c => c.LastName).Select(c => c.Title).ToList() })) { Ordered = true };
        yield return new("Accounts: child aggregates", s => s.Accounts.Select(a => new
        {
            a.Name,
            Contacts = a.Contacts.Count(),
            Sum = a.Opportunities.Sum(o => o.Amount),
            Max = a.Opportunities.Max(o => o.Amount),
            Average = a.Opportunities.Average(o => o.Quantity)
        }));
        yield return new("Accounts: child Any/All", s => s.Accounts.Select(a => new
        {
            a.Name, Any = a.Contacts.Any(), Public = a.Opportunities.Any(o => !o.IsPrivate), AllBorn = a.Contacts.All(c => c.Birthdate > born1990)
        }));
        yield return new("Accounts: first and last contact by Title", s => s.Accounts.Select(a => new
        {
            a.Name,
            First = a.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            Last = a.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.LastName).LastOrDefault()
        }));
        yield return new("Accounts: youngest contact's name", s => s.Accounts.Select(a => new { a.Name, Youngest = a.Contacts.OrderByDescending(c => c.Birthdate).ThenBy(c => c.LastName).FirstOrDefault()!.LastName }));
        yield return new("Accounts: merged child reads", s => s.Accounts.Select(a => new
        {
            a.Name,
            Count = a.Contacts.Count(),
            Titled = a.Contacts.Count(c => c.Title != null),
            Born = a.Contacts.Count(c => c.Birthdate >= born1990),
            Oldest = a.Contacts.OrderBy(c => c.Birthdate).ThenBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault()
        }));
        yield return new("Accounts: Contacts Skip 1 Take 1", s => s.Accounts.Select(a => new { a.Name, Second = a.Contacts.OrderBy(c => c.LastName).Skip(1).Take(1).Select(c => c.LastName).ToList() }));
        yield return new("Accounts: Contacts ElementAt 1", s => s.Accounts.Select(a => new { a.Name, Second = a.Contacts.OrderBy(c => c.LastName).Select(c => c.LastName).ElementAtOrDefault(1) }));
        yield return new("Accounts (Technology): SelectMany Contacts", s => s.Accounts.Where(a => a.Industry == "Technology").SelectMany(a => a.Contacts).Select(c => c.LastName));

        // Semi-joins.
        yield return new("Accounts: Contacts.Any()", s => s.Accounts.Where(a => a.Contacts.Any()).Select(a => a.Name));
        yield return new("Accounts: !Contacts.Any()", s => s.Accounts.Where(a => !a.Contacts.Any()).Select(a => a.Name));
        yield return new("Accounts: Opportunities.Any(IsPrivate)", s => s.Accounts.Where(a => a.Opportunities.Any(o => o.IsPrivate)).Select(a => a.Name));
        yield return new("Accounts: Opportunities.All(IsPrivate)", s => s.Accounts.Where(a => a.Opportunities.All(o => o.IsPrivate)).Select(a => a.Name));
        yield return new("Accounts: Contacts.Any(Title == \"zed\")", s => s.Accounts.Where(a => a.Contacts.Any(c => c.Title == "zed")).Select(a => a.Name));
        yield return new("Contacts: AccountId in (Energy accounts)", s =>
        {
            var energy = s.Accounts.Where(a => a.Industry == "Energy").Select(a => a.Id);
            return s.Contacts.Where(c => energy.Contains(c.AccountId!)).Select(c => c.LastName);
        });
        // Filters and orderings by the children's aggregates: on the client (a count compared with 0 or 1 is a semi-join).
        yield return new("Accounts: Where Contacts.Count() > 2", s => s.Accounts.Where(a => a.Contacts.Count() > 2).Select(a => a.Name));
        yield return new("Accounts: Where Contacts.Count() >= 2 && Industry != null",
            s => s.Accounts.Where(a => a.Contacts.Count() >= 2 && a.Industry != null).Select(a => a.Name));
        yield return new("Accounts: Where Contacts.Count(Title != null) == 1", s => s.Accounts.Where(a => a.Contacts.Count(c => c.Title != null) == 1).Select(a => a.Name));
        yield return new("Accounts: Where Contacts.Count() == 0 (semi-join)", s => s.Accounts.Where(a => a.Contacts.Count() == 0).Select(a => a.Name));
        yield return new("Accounts: Where Opportunities.Sum(Amount) < 0", s => s.Accounts.Where(a => a.Opportunities.Sum(o => o.Amount) < 0).Select(a => a.Name));
        yield return new("Accounts: OrderByDescending Contacts.Count(), ThenBy Name",
            s => s.Accounts.OrderByDescending(a => a.Contacts.Count()).ThenBy(a => a.Name).Select(a => new { a.Name, Contacts = a.Contacts.Count() })) { Ordered = true };
        // Paged, counted and aggregated after them, on the client.
        yield return new("Accounts: Where Contacts.Count() > 1, Take(2)", s => s.Accounts.Where(a => a.Contacts.Count() > 1).OrderBy(a => a.Name).Take(2).Select(a => a.Name)) { Ordered = true };
        yield return new("Accounts: OrderByDescending Contacts.Count(), ThenBy Name, Skip(1).Take(3)",
            s => s.Accounts.OrderByDescending(a => a.Contacts.Count()).ThenBy(a => a.Name).Skip(1).Take(3).Select(a => a.Name)) { Ordered = true };
        yield return new("Accounts: OrderBy Contacts.Count(), ThenBy Name, Last", s => s.Accounts.OrderBy(a => a.Contacts.Count()).ThenBy(a => a.Name).Select(a => a.Name).Last());
        yield return new("Accounts: Count(Contacts.Count() > 1)", s => s.Accounts.Count(a => a.Contacts.Count() > 1));
        yield return new("Accounts: Where Contacts.Count() > 1, Sum(AnnualRevenue)", s => s.Accounts.Where(a => a.Contacts.Count() > 1).Sum(a => a.AnnualRevenue));

        // Children compared with the enclosing row's fields, on the client (#119).
        yield return new("Accounts: Contacts whose manager is on the account", s => s.Accounts.Select(a => new { a.Name, Count = a.Contacts.Count(c => c.ReportsTo!.AccountId == a.Id) }))
        {
            Refused = "Another lookup of the children compared with the row's Id: a subquery is matched to the row by one lookup (docs/querying.md)."
        };
        yield return new("Accounts: Contacts whose manager was created before the account",
            s => s.Accounts.Select(a => new { a.Name, Count = a.Contacts.Count(c => (DateTime?)c.ReportsTo!.CreatedDate <= a.CreatedDate) }));
        yield return new("Accounts: filtered Contacts with the account's NumberOfEmployees", s => s.Accounts.Select(a => new
        {
            a.Name, Names = a.Contacts.Where(c => c.Title == null || c.Birthdate == null).OrderBy(c => c.LastName).Select(c => new { c.LastName, a.NumberOfEmployees }).ToList()
        }));
        yield return new("Accounts: Contacts created after the account", s => s.Accounts.Select(a => new { a.Name, Count = a.Contacts.Count(c => c.CreatedDate >= a.CreatedDate) }));
        yield return new("Accounts: Contacts with the account's owner", s => s.Accounts.Select(a => new
        {
            a.Name, Names = a.Contacts.Where(c => c.OwnerId == a.OwnerId && c.Birthdate != null).Select(c => c.LastName).ToList()
        }));
        yield return new("Accounts: Contacts with the account's name", s => s.Accounts.Select(a => new { a.Name, Contacts = a.Contacts.Select(c => new { c.LastName, Account = a.Name }).ToList() }));
        yield return new("Accounts: Contacts.Count(LastName == account Name)", s => s.Accounts.Select(a => a.Contacts.Count(c => c.LastName == a.Name)))
        {
            Refused = "Without CompareTextOnClient(), a child compared with the enclosing row's text is refused: the client would compare it ordinally, Salesforce by its collation (docs/querying.md)."
        };

        // Text compared on the client with CompareTextOnClient() (ignoring case): what's refused without it.
        yield return new("Accounts: merged child reads filtering text (CompareTextOnClient)", s => s.Accounts.Select(a => new
        {
            a.Name,
            All = a.Contacts.Count(),
            Zeds = a.Contacts.Count(c => c.Title == "zed"),
            Sales = a.Contacts.Count(c => c.Department == "SALES" || c.Department == null),
            NotA = a.Contacts.Count(c => !c.FirstName!.StartsWith("a"))
        })) { CompareTextOnClient = true };
        yield return new("Accounts: Contacts compared with the account's text (CompareTextOnClient)",
            s => s.Accounts.Select(a => new { a.Name, Count = a.Contacts.Count(c => c.Title == a.Site || c.Department == a.Industry) })) { CompareTextOnClient = true };
        yield return new("Contacts: Distinct Department OrderBy Take 3 Any(== \"sales\") (CompareTextOnClient)",
            s => s.Contacts.Select(c => c.Department).Distinct().OrderBy(d => d).Take(3).Any(d => d == "sales")) { CompareTextOnClient = true };

        // Text ranges and orderings on the client with CompareTextOnClient(), as Salesforce orders text.
        yield return new("Accounts: merged child reads with text ranges (CompareTextOnClient)", s => s.Accounts.Select(a => new
        {
            a.Name,
            All = a.Contacts.Count(),
            Late = a.Contacts.Count(c => string.Compare(c.Title, "M") > 0),
            Early = a.Contacts.Count(c => c.FirstName!.CompareTo("b") < 0),
            UpToZed = a.Contacts.Count(c => string.Compare(c.Title, "zed") <= 0)
        })) { CompareTextOnClient = true };
        yield return new("Accounts: Contacts compared with the account's text by range (CompareTextOnClient)",
            s => s.Accounts.Select(a => new { a.Name, Before = a.Contacts.Count(c => string.Compare(c.FirstName, a.Site) < 0), After = a.Contacts.Count(c => c.Title!.CompareTo(a.Site) >= 0) }))
        {
            CompareTextOnClient = true
        };
        yield return new("Contacts: Distinct Title OrderBy Take 6 Count(string.Compare > \"m\") (CompareTextOnClient)",
            s => s.Contacts.Select(c => c.Title).Distinct().OrderBy(t => t).Take(6).Count(t => string.Compare(t, "m") > 0)) { CompareTextOnClient = true };
        yield return new("Accounts: merged child reads in other orders of text (CompareTextOnClient)", s => s.Accounts.Select(a => new
        {
            a.Name,
            ByTitle = a.Contacts.OrderBy(c => c.Title).ThenBy(c => c.LastName).Select(c => c.LastName).ToList(),
            FirstByName = a.Contacts.OrderBy(c => c.FirstName).ThenBy(c => c.LastName).Select(c => c.LastName).FirstOrDefault(),
            LastByDepartment = a.Contacts.OrderByDescending(c => c.Department).ThenBy(c => c.LastName).Select(c => c.LastName).LastOrDefault()
        })) { CompareTextOnClient = true };
        yield return new("Accounts: merged child reads in other orders of dates", s => s.Accounts.Select(a => new
        {
            a.Name,
            ByBirthdate = a.Contacts.OrderBy(c => c.Birthdate).ThenByDescending(c => c.CreatedDate).Select(c => c.LastName).FirstOrDefault(),
            Youngest = a.Contacts.OrderByDescending(c => c.Birthdate).Select(c => c.Birthdate).FirstOrDefault()
        }));
        yield return new("Contacts: GroupBy Title Where string.Compare(Key, \"m\") > 0 (pushed down)",
            s => s.Contacts.GroupBy(c => c.Title).Where(g => string.Compare(g.Key, "m") > 0)) { IgnoreCase = true };
        yield return new("Contacts: GroupBy FirstName Where Key.CompareTo(\"b\") < 0 OrderBy Key (pushed down)",
            s => s.Contacts.GroupBy(c => c.FirstName).Where(g => g.Key!.CompareTo("b") < 0).OrderBy(g => g.Key).Select(g => g.Count())) { Ordered = true };

        // DefaultIfEmpty.
        yield return new("Contacts: DefaultIfEmpty of none", s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty());
        yield return new("Contacts: DefaultIfEmpty of some", s => s.Contacts.Where(c => c.Title == "Zed").DefaultIfEmpty());
        yield return new("Contacts: DefaultIfEmpty Select constant", s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty().Select(_ => "none"));
        yield return new("Contacts: DefaultIfEmpty of none Select field", s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty().Select(c => c!.LastName));
        yield return new("Contacts: DefaultIfEmpty of some Select field", s => s.Contacts.Where(c => c.Title == "Zed").DefaultIfEmpty().Select(c => c!.LastName));
        yield return new("Opportunities: DefaultIfEmpty of none Max Amount", s => s.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Max(o => o!.Amount));
        yield return new("Contacts: DefaultIfEmpty of some Where Department != null", s => s.Contacts.Where(c => c.Title == "Zed").DefaultIfEmpty().Where(c => c!.Department != null));
        yield return new("Contacts: DefaultIfEmpty of some Where none match", s => s.Contacts.Where(c => c.Title == "Zed").DefaultIfEmpty().Where(c => c!.Title == null));
        yield return new("Contacts: DefaultIfEmpty of none Where Title == null", s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty().Where(c => c!.Title == null));
        yield return new("Contacts: DefaultIfEmpty of none Where Title != null", s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty().Where(c => c!.Title != null));
        yield return new("Contacts: DefaultIfEmpty of none Where !StartsWith Select LastName",
            s => s.Contacts.Where(c => c.Title == "nope").DefaultIfEmpty().Where(c => !c!.LastName.StartsWith("b")).Select(c => c!.LastName));
        yield return new("Opportunities: DefaultIfEmpty of none Where !(Amount > 5) Select Name",
            s => s.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => !(o!.Amount > 5)).Select(o => o!.Name));
        yield return new("Opportunities: DefaultIfEmpty Where Amount > 0 Sum Amount", s => s.Opportunities.DefaultIfEmpty().Where(o => o!.Amount > 0).Sum(o => o!.Amount));
        yield return new("Opportunities: DefaultIfEmpty of none Where Amount == null Max Quantity ?? 0",
            s => s.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => o!.Amount == null).Max(o => o!.Quantity ?? 0));
        yield return new("Opportunities: Select Amount ?? 0 DefaultIfEmpty Max", s => s.Opportunities.Select(o => o.Amount ?? 0).DefaultIfEmpty().Max());
        yield return new("Opportunities: Select Amount ?? 0 of none DefaultIfEmpty Min", s => s.Opportunities.Where(o => o.Name == "none").Select(o => o.Amount ?? 0).DefaultIfEmpty().Min());
        yield return new("Opportunities: OrderBy Name Take 3 DefaultIfEmpty Max Amount", s => s.Opportunities.OrderBy(o => o.Name).Take(3).DefaultIfEmpty().Max(o => o!.Amount));
        yield return new("Opportunities: OrderBy Name Skip 100 DefaultIfEmpty Max Amount ?? 0",
            s => s.Opportunities.OrderBy(o => o.Name).Skip(100).Select(o => o.Amount ?? 0).DefaultIfEmpty().Max());
        yield return new("Opportunities: DefaultIfEmpty of none Where !(Amount.Value > 5) Select Name",
            s => s.Opportunities.Where(o => o.Name == "none").DefaultIfEmpty().Where(o => !(o!.Amount!.Value > 5)).Select(o => o!.Name));

        // Members of nullable values: .Value is the nullable field itself (where LINQ to objects throws for a null),
        // HasValue its != null, GetValueOrDefault() its ?? default.
        var limit = 50m;
        var fallback = 7m;
        yield return new("Opportunities: Amount.Value == 0", s => s.Opportunities.Where(o => o.Amount!.Value == 0).Select(o => o.Name));
        yield return new("Opportunities: Amount.Value != 0", s => s.Opportunities.Where(o => o.Amount!.Value != 0).Select(o => o.Name));
        yield return new("Opportunities: !(Amount.Value > 0)", s => s.Opportunities.Where(o => !(o.Amount!.Value > 0)).Select(o => o.Name));
        yield return new("Opportunities: Amount.Value < limit (parameter)", s => s.Opportunities.Where(o => o.Amount!.Value < limit).Select(o => o.Name));
        yield return new("Opportunities: Quantity.Value in [5, 2.5]", s => s.Opportunities.Where(o => new[] { 5, 2.5 }.Contains(o.Quantity!.Value)).Select(o => o.Name));
        yield return new("Opportunities: Quantity.Value not in [5]", s => s.Opportunities.Where(o => !new[] { 5.0 }.Contains(o.Quantity!.Value)).Select(o => o.Name));
        yield return new("Contacts: Birthdate.Value.Year > 1990", s => s.Contacts.Where(c => c.Birthdate!.Value.Year > 1990).Select(c => c.LastName));
        yield return new("Contacts: Birthdate.Value < 1990", s => s.Contacts.Where(c => c.Birthdate!.Value < born1990).Select(c => c.LastName));
        yield return new("Contacts: Account.AnnualRevenue.Value > 100 (parent)", s => s.Contacts.Where(c => c.Account!.AnnualRevenue!.Value > 100).Select(c => c.LastName));
        yield return new("Accounts: NumberOfEmployees.HasValue", s => s.Accounts.Where(a => a.NumberOfEmployees.HasValue).Select(a => a.Name));
        yield return new("Accounts: !AnnualRevenue.HasValue", s => s.Accounts.Where(a => !a.AnnualRevenue.HasValue).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees.GetValueOrDefault() < 50", s => s.Accounts.Where(a => a.NumberOfEmployees.GetValueOrDefault() < 50).Select(a => a.Name));
        yield return new("Accounts: !(NumberOfEmployees.GetValueOrDefault() < 50)", s => s.Accounts.Where(a => !(a.NumberOfEmployees.GetValueOrDefault() < 50)).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees.GetValueOrDefault() == 0", s => s.Accounts.Where(a => a.NumberOfEmployees.GetValueOrDefault() == 0).Select(a => a.Name));
        yield return new("Accounts: NumberOfEmployees.GetValueOrDefault() != 0", s => s.Accounts.Where(a => a.NumberOfEmployees.GetValueOrDefault() != 0).Select(a => a.Name));
        yield return new("Opportunities: Amount.GetValueOrDefault() < limit (parameter)", s => s.Opportunities.Where(o => o.Amount.GetValueOrDefault() < limit).Select(o => o.Name));
        yield return new("Opportunities: Amount.GetValueOrDefault(fallback) > 5 (parameter)", s => s.Opportunities.Where(o => o.Amount.GetValueOrDefault(fallback) > 5).Select(o => o.Name));
        yield return new("Contacts: Birthdate.GetValueOrDefault(2000) >= 2000", s => s.Contacts.Where(c => c.Birthdate.GetValueOrDefault(born2000) >= born2000).Select(c => c.LastName));
        yield return new("Opportunities: OrderBy Amount.Value, Name", s => s.Opportunities.OrderBy(o => o.Amount!.Value).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: OrderByDescending Amount.Value, Name", s => s.Opportunities.OrderByDescending(o => o.Amount!.Value).ThenBy(o => o.Name).Select(o => o.Name)) { Ordered = true };
        yield return new("Opportunities: GroupBy StageName Sum Amount.Value", s => s.Opportunities.GroupBy(o => o.StageName).Select(g => new { g.Key, Sum = g.Sum(o => o.Amount!.Value) }));
        yield return new("Opportunities: GroupBy StageName HAVING Sum Amount.Value > 0",
            s => s.Opportunities.GroupBy(o => o.StageName).Where(g => g.Sum(o => o.Amount!.Value) > 0).Select(g => g.Key));
        yield return new("Opportunities: Sum Amount.Value", s => s.Opportunities.Sum(o => o.Amount!.Value));
        yield return new("Accounts: Contacts Where Birthdate.Value.Year > 1990 (child subquery)", s => s.Accounts.Select(a => new
        {
            a.Name, Names = a.Contacts.Where(c => c.Birthdate!.Value.Year > 1990).Select(c => c.LastName).OrderBy(n => n).ToList()
        }));
        yield return new("Accounts: Any Contacts Birthdate.HasValue", s => s.Accounts.Where(a => a.Contacts.Any(c => c.Birthdate.HasValue)).Select(a => a.Name));
    }
}