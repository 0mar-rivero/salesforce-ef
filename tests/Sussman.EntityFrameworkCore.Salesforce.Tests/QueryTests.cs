using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Query.Internal;
using Sussman.EntityFrameworkCore.Salesforce.Query.Expressions.Internal;
using Sussman.Salesforce;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

public class QueryTests
{
    [Fact]
    public void Simple_select_all_generates_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.AsQueryable();
        
        var entityType = context.Model.FindEntityType(typeof(Account))!;
        var soqlExpression = new SoqlExpression(entityType);
        var generator = new SalesforceQuerySqlGenerator();
        
        var soql = generator.Generate(soqlExpression);
        
        Assert.Equal("SELECT Id, Name FROM Account", soql);
    }

    [Fact]
    public void ToQueryString_returns_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.AsQueryable();
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Id, Name FROM Account", soql);
    }

    [Fact]
    public async Task A_field_the_org_doesn_t_have_points_to_the_mapping()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<SalesforceQueryResult>(_ => throw new SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
                [new SalesforceError("INVALID_FIELD", "No such column 'Nme' on entity 'Account'.")], null));
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(new ServiceCollection().AddEntityFrameworkSalesforce().AddScoped(_ => mockClient).BuildServiceProvider())
            .UseSalesforce()
            .Options;
        using var context = new TestContext(options);

        // Still a SalesforceApiException, with what to check.
        var exception = await Assert.ThrowsAnyAsync<SalesforceApiException>(() => context.Accounts.ToListAsync());

        Assert.Equal("INVALID_FIELD", exception.ErrorCode);
        Assert.Contains("No such column 'Nme'", exception.Message);
        Assert.Contains("ValidateSalesforceModelAsync()", exception.Message);
    }

    [Fact]
    public async Task An_offset_over_Salesforce_s_limit_says_how_to_page_instead()
    {
        // Salesforce's error for OFFSET 2500, checked in an org.
        var mockClient = Substitute.For<ISalesforceClient>();
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<SalesforceQueryResult>(_ => throw new SalesforceApiException(System.Net.HttpStatusCode.BadRequest,
                [new SalesforceError("NUMBER_OUTSIDE_VALID_RANGE", "Maximum SOQL offset allowed for apiName Account is 2000")], null));
        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(new ServiceCollection().AddEntityFrameworkSalesforce().AddScoped(_ => mockClient).BuildServiceProvider())
            .UseSalesforce()
            .Options;
        using var context = new TestContext(options);

        var exception = await Assert.ThrowsAnyAsync<SalesforceApiException>(() => context.Accounts.OrderBy(a => a.Name).Skip(2500).Take(10).ToListAsync());

        Assert.Equal("NUMBER_OUTSIDE_VALID_RANGE", exception.ErrorCode);
        Assert.Contains("Maximum SOQL offset allowed", exception.Message);
        Assert.Contains("keyset paging", exception.Message);
        Assert.DoesNotContain("ValidateSalesforceModelAsync()", exception.Message);
    }

    [Fact]
    public async Task Query_execution_works_with_mocked_client()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var json = "{\"totalSize\":1,\"done\":true,\"records\":[{\"Id\":\"001\",\"Name\":\"Test Account\"}]}";
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JsonSerializer.Deserialize<SalesforceQueryResult>(json)!));

        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var accounts = await context.Accounts.ToListAsync();
        
        Assert.Single(accounts);
        Assert.Equal("001", accounts[0].Id);
        Assert.Equal("Test Account", accounts[0].Name);
        
        await mockClient.Received(1).ExecuteSoqlAsync("SELECT Id, Name FROM Account", Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Take_generates_limit()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Take(10);
        
        var soql = query.ToQueryString();
        
        // EF Core 10 might parameterize this even if it's a literal
        Assert.Contains("LIMIT", soql);
    }

    [Fact]
    public void Skip_generates_offset()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Skip(20);
        
        var soql = query.ToQueryString();
        
        Assert.Contains("OFFSET", soql);
    }

    [Fact]
    public async Task Query_execution_with_Take_and_Skip_works()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var json = "{\"totalSize\":0,\"done\":true,\"records\":[]}";
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JsonSerializer.Deserialize<SalesforceQueryResult>(json)!));

        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var accounts = await context.Accounts.Skip(20).Take(10).ToListAsync();
        
        await mockClient.Received(1).ExecuteSoqlAsync("SELECT Id, Name FROM Account LIMIT 10 OFFSET 20", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Query_execution_with_pagination_works()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        
        var json1 = "{\"totalSize\":2,\"done\":false,\"nextRecordsUrl\":\"/next\",\"records\":[{\"Id\":\"001\",\"Name\":\"Account 1\"}]}";
        var json2 = "{\"totalSize\":2,\"done\":true,\"records\":[{\"Id\":\"002\",\"Name\":\"Account 2\"}]}";
        
        mockClient.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JsonSerializer.Deserialize<SalesforceQueryResult>(json1)!));
            
        mockClient.GetNextRecordsAsync("/next", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JsonSerializer.Deserialize<SalesforceQueryResult>(json2)!));

        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var accounts = await context.Accounts.ToListAsync();
        
        Assert.Equal(2, accounts.Count);
        Assert.Equal("001", accounts[0].Id);
        Assert.Equal("002", accounts[1].Id);
        
        await mockClient.Received(1).ExecuteSoqlAsync("SELECT Id, Name FROM Account", Arg.Any<CancellationToken>());
        await mockClient.Received(1).GetNextRecordsAsync("/next", Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Select_specific_property_generates_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Select(a => a.Name);
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Name FROM Account", soql);
    }

    [Fact]
    public void Select_anonymous_type_generates_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Select(a => new { a.Name, a.Id });
        
        var soql = query.ToQueryString();
        
        // Fields are selected in model order; the order doesn't matter to SOQL.
        Assert.Equal("SELECT Id, Name FROM Account", soql);
    }

    [Fact]
    public void Select_identity_generates_select_all_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Select(a => a);
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Id, Name FROM Account", soql);
    }

    [Fact]
    public void Select_duplicate_property_generates_single_field_in_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Select(a => new { a.Name, Name2 = a.Name });
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Name FROM Account", soql);
    }

    [Fact]
    public void Select_constant_generates_default_soql()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Select(a => 1);
        
        var soql = query.ToQueryString();
        
        // Nothing is read from the record, so only the Id is selected.
        Assert.Equal("SELECT Id FROM Account", soql);
    }

    [Fact]
    public void Where_generates_soql_where_clause()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.Where(a => a.Name == "Test Account");
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Id, Name FROM Account WHERE (Name = 'Test Account')", soql);
    }

    [Fact]
    public void Where_with_parameter_generates_soql_where_clause()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var name = "Test Account";
        var query = context.Accounts.Where(a => a.Name == name);
        
        var soql = query.ToQueryString();
        
        // Note: query.ToQueryString() will show the parameter name, but actual execution will use the literal
        Assert.Contains("WHERE (Name = :", soql);
    }

    [Fact]
    public void OrderBy_generates_soql_order_by_clause()
    {
        var mockClient = Substitute.For<ISalesforceClient>();
        var serviceProvider = new ServiceCollection()
            .AddEntityFrameworkSalesforce()
            .AddScoped(_ => mockClient)
            .BuildServiceProvider();

        var options = new DbContextOptionsBuilder<TestContext>()
            .UseInternalServiceProvider(serviceProvider)
            .UseSalesforce()
            .Options;

        using var context = new TestContext(options);
        
        var query = context.Accounts.OrderBy(a => a.Name).ThenByDescending(a => a.Id);
        
        var soql = query.ToQueryString();
        
        Assert.Equal("SELECT Id, Name FROM Account ORDER BY Name ASC, Id DESC", soql);
    }

    private class TestContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Account> Accounts { get; set; }
    }

    private class Account
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }
}
