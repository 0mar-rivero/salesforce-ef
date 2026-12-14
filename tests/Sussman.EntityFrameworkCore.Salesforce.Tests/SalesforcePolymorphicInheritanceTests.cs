using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.Rest;
using Sussman.EntityFrameworkCore.Salesforce.Metadata.Internal;

namespace Sussman.EntityFrameworkCore.Salesforce.Tests;

/// <summary>A polymorphic lookup declared on the base class of a record type hierarchy applies to its derived types.</summary>
public class SalesforcePolymorphicInheritanceTests
{
    [Fact]
    public void Derived_types_have_the_base_types_polymorphic_lookups()
    {
        using var context = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSalesforce(Substitute.For<ISalesforceClient>()).Options);

        var call = context.Model.FindEntityType(typeof(CallTask))!;

        Assert.Equal(["What"], SalesforcePolymorphicProperty.For(call).Select(p => p.Property.Name));
        Assert.Same(SalesforcePolymorphicProperty.For(call), SalesforcePolymorphicProperty.For(call)); // cached
    }

    private class CrmContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<ActivityTask> Tasks => Set<ActivityTask>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ActivityTask>().ToSalesforceObject("Task");
            modelBuilder.Entity<CallTask>().HasSalesforceRecordType("Call");
        }
    }

    [SalesforcePolymorphic(typeof(Account))]
    public readonly struct TaskWhat
    {
        public object? Value { get; }
        public TaskWhat(Account value) => Value = value;
    }

    public class Account
    {
        public string Id { get; set; } = null!;
    }

    public class ActivityTask
    {
        public string Id { get; set; } = null!;
        public string? WhatId { get; set; }
        public TaskWhat What { get; set; }
    }

    public class CallTask : ActivityTask;
}
