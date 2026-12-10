namespace Salesforce.EntityFrameworkCore;

/// <summary>
/// Marks a struct as the type of a polymorphic lookup: a field such as <c>Task.WhatId</c> that can point to records of
/// several objects. The struct holds the parent record, which can only be one of <see cref="Types"/>.
/// </summary>
/// <remarks>
/// <para>
/// An entity property of this type (e.g. <c>What</c>) is paired with the string foreign key property named after it
/// plus <c>Id</c> (<c>WhatId</c>), and the provider maps one relationship per allowed type on that field:
/// <c>Include(t =&gt; t.What)</c> selects the parent with <c>TYPEOF</c>, and assigning the property sets the field when
/// saving. Filter with <c>t.What.Value is Account</c> or <c>((Account)t.What.Value).Name == "Acme"</c>.
/// </para>
/// <para>
/// The struct needs a public <c>object? Value</c> property and a public constructor per allowed type taking that type.
/// Implicit conversions from each type make <c>task.What = account</c> compile (and reject other types). On .NET 11,
/// also mark it <c>[System.Runtime.CompilerServices.Union]</c>: C# 15 then treats it as a union, with exhaustive
/// <c>switch</c> over the allowed types. A C# 15 <c>union</c> declaration over entity types works too, without this
/// attribute.
/// </para>
/// <code>
/// [SalesforcePolymorphic(typeof(Account), typeof(Opportunity))]
/// #if NET11_0_OR_GREATER
/// [System.Runtime.CompilerServices.Union]
/// #endif
/// public readonly struct TaskWhat
/// {
///     public object? Value { get; }
///     public TaskWhat(Account value) =&gt; Value = value;
///     public TaskWhat(Opportunity value) =&gt; Value = value;
///     public static implicit operator TaskWhat(Account value) =&gt; new(value);
///     public static implicit operator TaskWhat(Opportunity value) =&gt; new(value);
/// }
/// </code>
/// </remarks>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SalesforcePolymorphicAttribute(params Type[] types) : Attribute
{
    /// <summary>The entity types the lookup can point to.</summary>
    public IReadOnlyList<Type> Types { get; } = types;
}
