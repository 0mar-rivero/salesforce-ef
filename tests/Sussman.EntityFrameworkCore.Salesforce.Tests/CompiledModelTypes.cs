using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

// Public types: a compiled model's generated code refers to them.
namespace Sussman.EntityFrameworkCore.Salesforce.Tests.CompiledModel;

public class CompiledContext(DbContextOptions<CompiledContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<SalesforceTask> Tasks => Set<SalesforceTask>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(b =>
        {
            b.Property(a => a.Interests).HasSalesforceFieldName("Interests__c");
            b.Property(a => a.Channels).HasSalesforceFieldName("Channels__c");
            b.Property(a => a.LastModifiedDate).IsConcurrencyToken();
            b.ComplexProperty(a => a.BillingAddress).HasSalesforceFieldPrefix("Billing");
        });
        modelBuilder.Entity<EnterpriseAccount>(b =>
        {
            b.HasSalesforceRecordType("Enterprise");
            b.Property(a => a.Tier).HasSalesforceFieldName("Tier__c");
        });
        modelBuilder.Entity<SalesforceTask>().ToSalesforceObject("Task");
    }
}

public class Account
{
    public string Id { get; set; } = null!;
    public string? Name { get; set; }
    public string[] Interests { get; set; } = [];
    public Channels Channels { get; set; }
    public AccountType? Type { get; set; }

    [SalesforcePicklist("Hot", "Warm", "Cold")]
    public string? Rating { get; set; }

    public Address BillingAddress { get; set; } = new();
    public DateTime? LastModifiedDate { get; set; }

    [SalesforceFilterable(false), SalesforceSortable(false)]
    public string? Description { get; set; }
}

public class EnterpriseAccount : Account
{
    public string? Tier { get; set; }
}

public class Address
{
    public string? Street { get; set; }
    public string? City { get; set; }
}

[Flags]
public enum Channels
{
    None = 0,
    Email = 1,
    Phone = 2
}

public enum AccountType
{
    [JsonStringEnumMemberName("Customer - Direct")] CustomerDirect,
    Partner
}

public class SalesforceTask
{
    public string Id { get; set; } = null!;
    public string? Subject { get; set; }
    public string? WhatId { get; set; }
    public TaskWhat What { get; set; }
}

[SalesforcePolymorphic(typeof(Account))]
public readonly struct TaskWhat
{
    public object? Value { get; }
    public TaskWhat(Account value) => Value = value;
}
