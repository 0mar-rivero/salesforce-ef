#if NET11_0_OR_GREATER
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>.NET 11 / C# 15: polymorphic lookups as unions, with exhaustive switches.</summary>
public class SalesforcePolymorphicUnionTests
{
    private readonly ISalesforceClient _client = Substitute.For<ISalesforceClient>();
    private readonly List<string> _executedSoql = [];

    public SalesforcePolymorphicUnionTests()
    {
        _client.When(c => c.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _executedSoql.Add(call.Arg<string>()));
        _client.ExecuteSoqlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.Deserialize<SalesforceQueryResult>("""
                {"totalSize":2,"done":true,"records":[
                  {"Id":"00U1","Subject":"Lunch","WhatId":"001A","WhoId":"003A",
                   "What":{"attributes":{"type":"Account"},"Id":"001A","Name":"Acme"},
                   "Who":{"attributes":{"type":"Contact"},"Id":"003A","LastName":"Lovelace"}},
                  {"Id":"00U2","Subject":"Demo","WhatId":"006A","WhoId":"00QA",
                   "What":{"attributes":{"type":"Opportunity"},"Id":"006A","Name":"Deal"},
                   "Who":{"attributes":{"type":"Lead"},"Id":"00QA","Company":"Navy"}}]}
                """)!);
    }

    // Exhaustive: no _ branch, and a missing case would be a compiler warning.
    private static string DescribeWhat(EventWhat what) => what switch
    {
        Account a => "Account " + a.Name,
        Opportunity o => "Opportunity " + o.Name,
        null => "none",
    };

    private static string DescribeWho(EventWho who) => who switch
    {
        Contact c => "Contact " + c.LastName,
        Lead l => "Lead " + l.Company,
        null => "none",
    };

    [Fact]
    public async Task Unions_are_filled_and_switched_over_exhaustively()
    {
        await using var context = new EventContext(new DbContextOptionsBuilder<EventContext>().UseSalesforce(_client).Options);

        var events = await context.Events.Include(e => e.What).Include(e => e.Who).ToListAsync();

        Assert.Contains("TYPEOF What WHEN Account THEN Id, Name WHEN Opportunity THEN Id, Name END", _executedSoql.Single());
        Assert.Contains("TYPEOF Who WHEN Contact THEN Id, LastName WHEN Lead THEN Id, Company END", _executedSoql.Single());
        Assert.Equal(["Account Acme / Contact Lovelace", "Opportunity Deal / Lead Navy"],
            events.Select(e => DescribeWhat(e.What) + " / " + DescribeWho(e.Who)));
    }

    [Fact]
    public void A_native_union_declaration_maps_like_the_attribute()
    {
        using var context = new EventContext(new DbContextOptionsBuilder<EventContext>().UseSalesforce(_client).Options);

        Assert.Equal(
            ["WhatId -> Account", "WhatId -> Opportunity", "WhoId -> Contact", "WhoId -> Lead"],
            context.Model.FindEntityType(typeof(SalesforceEvent))!.GetForeignKeys()
                .Select(fk => $"{fk.Properties.Single().Name} -> {fk.PrincipalEntityType.ClrType.Name}").Order());

        Event_assignments_only_accept_allowed_types(new SalesforceEvent { });
    }

    private static void Event_assignments_only_accept_allowed_types(SalesforceEvent e)
    {
        e.Who = new Contact();
        e.Who = new Lead();
        // e.Who = new Account(); // CS0029: only Contact or Lead
    }

    private class EventContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<SalesforceEvent> Events => Set<SalesforceEvent>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<SalesforceEvent>().ToSalesforceObject("Event");
    }

    /// <summary>The attribute form, which is also a C# 15 union.</summary>
    [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
    [System.Runtime.CompilerServices.Union]
    public readonly struct EventWhat
    {
        public object? Value { get; }
        public EventWhat(Account value) => Value = value;
        public EventWhat(Opportunity value) => Value = value;
    }

    public class SalesforceEvent
    {
        public string Id { get; set; } = null!;
        public string? Subject { get; set; }
        public string? WhatId { get; set; }
        public EventWhat What { get; set; }
        public string? WhoId { get; set; }
        public EventWho Who { get; set; }
    }

    public class Account { public string Id { get; set; } = null!; public string? Name { get; set; } }
    public class Opportunity { public string Id { get; set; } = null!; public string? Name { get; set; } }
    public class Contact { public string Id { get; set; } = null!; public string? LastName { get; set; } }
    public class Lead { public string Id { get; set; } = null!; public string? Company { get; set; } }
}

/// <summary>A native C# 15 union over entity types.</summary>
public union EventWho(SalesforcePolymorphicUnionTests.Contact, SalesforcePolymorphicUnionTests.Lead);
#endif
