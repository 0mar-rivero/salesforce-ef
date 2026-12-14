// A small web API over Salesforce Accounts and Contacts with the EF Core provider.
//
// Configure the connection with user secrets (never commit them), e.g. for the client credentials flow (or run it from
// the Aspire AppHost sample, which passes the connection):
//   dotnet user-secrets set "Salesforce:DomainUrl" "https://yourdomain.my.salesforce.com"
//   dotnet user-secrets set "Salesforce:Authentication:ClientId" "<consumer key>"
//   dotnet user-secrets set "Salesforce:Authentication:ClientSecret" "<consumer secret>"
//
// Then `dotnet run` and try (use a sandbox or developer org for the writes):
//   GET    /accounts?search=Acme&page=1        accounts by name, 20 per page
//   GET    /accounts/{id}                      an account with its contacts
//   POST   /accounts                           {"name":"Acme","industry":"Energy"}
//   PUT    /accounts/{id}                      {"name":"Acme Corp","lastModifiedDate":"<as read>"}: 409 if changed since
//   DELETE /accounts/{id}
//   POST   /accounts/{id}/contacts             {"lastName":"Smith","email":"smith@example.com"}
//   GET    /health                             whether Salesforce is reachable

using Microsoft.EntityFrameworkCore;
using Salesforce;
using Salesforce.EntityFrameworkCore;
using Salesforce.EntityFrameworkCore.Aspire;
using Salesforce.EntityFrameworkCore.WebApi.Sample;

var builder = WebApplication.CreateBuilder(args);

// The context over the "salesforce" connection: the connection string an Aspire AppHost passes (see
// samples/Salesforce.Aspire.AppHost.Sample), or else the "Salesforce" configuration section. With a health check, and
// the Salesforce requests' traces and metrics in OpenTelemetry.
builder.AddSalesforceDbContext<CrmContext>("salesforce");
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<SalesforceProblems>();

var app = builder.Build();
app.UseExceptionHandler();

// In development, compare the model with the org at startup: a mapping mistake shows up here, not at the first request.
if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var validation = await scope.ServiceProvider.GetRequiredService<CrmContext>().Database.ValidateSalesforceModelAsync();
    if (validation.Issues.Count > 0)
    {
        app.Logger.LogWarning("The model doesn't match the org:\n{Issues}", validation);
    }
}

app.MapHealthChecks("/health");

// A malformed Id is a record that doesn't exist (Salesforce would reject the query).
var accounts = app.MapGroup("/accounts").AddEndpointFilter(async (context, next) =>
    context.HttpContext.Request.RouteValues.TryGetValue("id", out var id) && !IsSalesforceId(id as string)
        ? Results.NotFound()
        : await next(context));

accounts.MapGet("/", async (CrmContext context, string? search, int page = 1) =>
{
    // SOQL's OFFSET goes up to 2,000: pages 1 to 100.
    const int pageSize = 20;
    if (page is < 1 or > 2000 / pageSize)
    {
        return Results.BadRequest($"page must be 1 to {2000 / pageSize}.");
    }

    var query = context.Accounts.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(search))
    {
        query = query.Where(a => a.Name!.Contains(search));     // Name LIKE '%...%', escaped
    }

    return Results.Ok(await query
        .OrderBy(a => a.Name)
        .Skip((page - 1) * pageSize)
        .Take(pageSize)
        .Select(a => new AccountSummary(a.Id, a.Name, a.Industry, a.Contacts.Count()))
        .ToListAsync());
});

// One query: the account and its contacts (a SOQL subquery), straight into the response's shape.
accounts.MapGet("/{id}", async (CrmContext context, string id) =>
    await context.Accounts
            .Where(a => a.Id == id)
            .Select(a => new AccountDetails(a.Id, a.Name, a.Industry, a.Phone, a.LastModifiedDate,
                a.Contacts.Select(c => new ContactSummary(c.Id, c.FirstName, c.LastName, c.Email)).ToList()))
            .SingleOrDefaultAsync() is { } account
        ? Results.Ok(account)
        : Results.NotFound());

accounts.MapPost("/", async (CrmContext context, AccountInput input) =>
{
    var account = new Account { Name = input.Name, Industry = input.Industry, Phone = input.Phone };
    context.Accounts.Add(account);
    await context.SaveChangesAsync();                           // the new Id and LastModifiedDate are read back
    return Results.Created($"/accounts/{account.Id}", Details(account));
});

accounts.MapPut("/{id}", async (CrmContext context, string id, AccountInput input) =>
{
    if (await context.Accounts.SingleOrDefaultAsync(a => a.Id == id) is not { } account)
    {
        return Results.NotFound();
    }

    // The version the client read: saving sends If-Unmodified-Since with it, so a change made since is a 409.
    if (input.LastModifiedDate is { } version)
    {
        context.Entry(account).Property(a => a.LastModifiedDate).OriginalValue = version;
    }

    (account.Name, account.Industry, account.Phone) = (input.Name, input.Industry, input.Phone);
    await context.SaveChangesAsync();                           // only the changed fields are sent
    return Results.Ok(Details(account));
});

accounts.MapDelete("/{id}", async (CrmContext context, string id) =>
    await context.Accounts.Where(a => a.Id == id).ExecuteDeleteAsync() == 0 ? Results.NotFound() : Results.NoContent());

accounts.MapPost("/{id}/contacts", async (CrmContext context, string id, ContactInput input) =>
{
    var contact = new Contact { AccountId = id, FirstName = input.FirstName, LastName = input.LastName, Email = input.Email };
    context.Contacts.Add(contact);
    await context.SaveChangesAsync();
    return Results.Created($"/accounts/{id}", new ContactSummary(contact.Id, contact.FirstName, contact.LastName, contact.Email));
});

app.Run();

static bool IsSalesforceId(string? id) => id is { Length: 15 or 18 } && id.All(char.IsAsciiLetterOrDigit);

static AccountDetails Details(Account a) => new(a.Id, a.Name, a.Industry, a.Phone, a.LastModifiedDate, []);

public record AccountSummary(string Id, string? Name, string? Industry, int Contacts);

public record AccountDetails(string Id, string? Name, string? Industry, string? Phone, DateTime LastModifiedDate, List<ContactSummary> Contacts);

public record ContactSummary(string Id, string? FirstName, string? LastName, string? Email);

public record AccountInput(string? Name, string? Industry, string? Phone, DateTime? LastModifiedDate);

public record ContactInput(string? FirstName, string LastName, string? Email);
