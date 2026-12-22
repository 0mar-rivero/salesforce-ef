using System.Reflection;
using Sussman.Salesforce.Bulk;
using Sussman.Salesforce.GraphQL;
using Sussman.Salesforce.PubSub;
using Sussman.Salesforce.Reports;
using Sussman.Salesforce.Rest;
using Sussman.Salesforce.Soap;
using Sussman.Salesforce.Tooling;

namespace Sussman.Salesforce.Tests;

/// <summary>Rules the client packages' public types follow (see AGENTS.md).</summary>
public class PublicApiTests
{
    private static readonly Assembly[] Clients =
    [
        typeof(SalesforceBuilder).Assembly, typeof(ISalesforceClient).Assembly, typeof(ISalesforceBulkClient).Assembly,
        typeof(ISalesforceToolingClient).Assembly, typeof(ISalesforceGraphQLClient).Assembly, typeof(ISalesforcePubSubClient).Assembly,
        typeof(ISalesforceSoapClient).Assembly, typeof(ISalesforceReportsClient).Assembly
    ];

    private static IEnumerable<Type> PublicTypes => Clients.SelectMany(a => a.GetExportedTypes());

    [Fact]
    public void Results_name_their_success_IsSuccess()
        => Assert.Empty(PublicTypes.SelectMany(t => t.GetProperties())
            .Where(p => p.Name is "Success" or "Succeeded" or "IsSuccessful")
            .Select(p => $"{p.DeclaringType!.Name}.{p.Name}"));

    [Fact]
    public void Error_lists_are_never_null()
    {
        var nullability = new NullabilityInfoContext();
        Assert.Empty(PublicTypes.SelectMany(t => t.GetProperties())
            .Where(p => p.Name == "Errors" && nullability.Create(p).ReadState != NullabilityState.NotNull)
            .Select(p => $"{p.DeclaringType!.Name}.{p.Name}"));
    }

    [Fact]
    public void Signatures_have_no_tuples()
    {
        static bool HasTuple(Type type) => type.FullName?.Contains("System.ValueTuple`") == true
                                           || type.IsGenericType && type.GetGenericArguments().Any(HasTuple);

        Assert.Empty(PublicTypes.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => HasTuple(m.ReturnType) || m.GetParameters().Any(p => HasTuple(p.ParameterType)))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}"));
    }
}
