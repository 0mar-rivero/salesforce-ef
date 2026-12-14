using System.Text.Json;

namespace Sussman.Salesforce.Tests;

/// <summary>
/// A test of an app's own types serialized by reflection (an anonymous body, a DTO): skipped where reflection-based JSON
/// is disabled, as in trimmed and Native AOT apps (the client tests also run so: see the CI workflow).
/// </summary>
public sealed class ReflectionFactAttribute : FactAttribute
{
    public ReflectionFactAttribute()
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            Skip = "Reflection-based JSON is disabled (as in trimmed and Native AOT apps).";
        }
    }
}
