// Salesforce EF Core provider sample.
//
// Configure the connection with user secrets (never commit them), e.g. for the client credentials flow:
//   dotnet user-secrets set "Salesforce:DomainUrl" "https://yourdomain.my.salesforce.com"
//   dotnet user-secrets set "Salesforce:Authentication:ClientId" "<consumer key>"
//   dotnet user-secrets set "Salesforce:Authentication:ClientSecret" "<consumer secret>"
//
// Then run it. It only reads data, unless you pass --write (use a sandbox or developer org): then it also creates,
// updates and deletes an Account and Contact named "efcore-sample-*".

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce;
using Sussman.EntityFrameworkCore.Salesforce.Sample;
using Sussman.Salesforce;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSalesforce()       // binds the "Salesforce" configuration section
    .AddRestClient()
    .AddBulkClient();
builder.Services.AddDbContext<CrmContext>(options => options
    .UseSalesforce()
    // Shows the SOQL each query sends.
    .LogTo(message => Console.WriteLine($"  {message}"), [DbLoggerCategory.Database.Command.Name], LogLevel.Information));

using var host = builder.Build();
await using var scope = host.Services.CreateAsyncScope();
var context = scope.ServiceProvider.GetRequiredService<CrmContext>();

try
{
    Console.WriteLine("Checking the model against the org...");
    var validation = await context.Database.ValidateSalesforceModelAsync();
    Console.WriteLine(validation.Issues.Count == 0 ? "  The model matches the org." : validation.ToString());
    validation.ThrowIfInvalid();

    Console.WriteLine("\nLargest accounts, with their contacts:");
    var accounts = await context.Accounts
        .Where(a => a.AnnualRevenue != null)
        .OrderByDescending(a => a.AnnualRevenue)
        .Take(5)
        .Include(a => a.Contacts)
        .AsNoTracking()
        .ToListAsync();
    foreach (var account in accounts)
    {
        Console.WriteLine($"  {account.Name} ({account.BillingAddress.City}): {account.AnnualRevenue:N0}, {account.Contacts.Count} contact(s)");
    }

    Console.WriteLine("\nOpen pipeline by stage:");
    var pipeline = await context.Opportunities
        .Where(o => !o.IsWon && o.CloseDate >= DateOnly.FromDateTime(DateTime.UtcNow))
        .GroupBy(o => o.StageName)
        .Select(g => new { Stage = g.Key, Count = g.Count(), Total = g.Sum(o => o.Amount) })
        .OrderByDescending(x => x.Total)
        .ToListAsync();
    foreach (var stage in pipeline)
    {
        Console.WriteLine($"  {stage.Stage}: {stage.Count} opportunities, {stage.Total:N0}");
    }

    Console.WriteLine("\nContacts at technology companies:");
    var contacts = await context.Contacts
        .Where(c => c.Account!.Industry == "Technology" && c.Email != null)
        .Select(c => new { c.FirstName, c.LastName, Company = c.Account!.Name })
        .Take(5)
        .ToListAsync();
    foreach (var contact in contacts)
    {
        Console.WriteLine($"  {contact.FirstName} {contact.LastName}, {contact.Company}");
    }

    if (args.Contains("--write"))
    {
        await WriteAsync(context);
    }
}
catch (OptionsValidationException e)
{
    Console.Error.WriteLine("Salesforce isn't configured. Set the connection with dotnet user-secrets (see Program.cs):");
    foreach (var failure in e.Failures)
    {
        Console.Error.WriteLine($"  {failure}");
    }

    return 1;
}
catch (Exception e) when (e is SalesforceException or DbUpdateException or TimeoutException or HttpRequestException)
{
    // A query's failure as it is, a save's inside a DbUpdateException.
    Console.Error.WriteLine($"A request to Salesforce failed: {e.Message}");
    return 1;
}

return 0;

static async Task WriteAsync(CrmContext context)
{
    var name = $"efcore-sample-{Guid.NewGuid():N}"[..26];

    Console.WriteLine($"\nCreating account '{name}' with a contact (one all-or-nothing request)...");
    var account = new Account { Name = name, Industry = "Technology", BillingAddress = new Address { City = "Paris", Country = "France" } };
    context.Contacts.Add(new Contact { FirstName = "Ada", LastName = "Lovelace", Account = account });
    await context.SaveChangesAsync();
    Console.WriteLine($"  Created {account.Id}");

    Console.WriteLine("Updating it (only the changed field is sent, checked with If-Unmodified-Since)...");
    account.NumberOfEmployees = 42;
    await context.SaveChangesAsync();

    Console.WriteLine("Deleting the sample records without loading them...");
    var contacts = await context.Contacts.Where(c => c.Account!.Name == name).ExecuteDeleteAsync();
    var accounts = await context.Accounts.Where(a => a.Name == name).ExecuteDeleteAsync();
    Console.WriteLine($"  Deleted {contacts} contact(s) and {accounts} account(s)");
}
