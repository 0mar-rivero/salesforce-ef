using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Hybrid;
using Sussman.Salesforce.Authentication;

namespace Sussman.Salesforce;

/// <summary>
/// JSON for the Salesforce clients, trimming- and Native AOT-safe: the clients' own types come from source-generated
/// metadata (each package's <see cref="JsonSerializerContext"/>). Where reflection is enabled (not in a trimmed or AOT
/// app), other types (an app's own, e.g. an Apex REST endpoint's body) are serialized by reflection, as before.
/// </summary>
internal static class SalesforceJson
{
    /// <summary>
    /// Options that resolve types from <paramref name="context"/>, then the core's (values, dictionaries, JSON nodes),
    /// then (where enabled) by reflection.
    /// </summary>
    public static JsonSerializerOptions Options(IJsonTypeInfoResolver context, JsonSerializerOptions? template = null)
    {
        var options = template == null ? new JsonSerializerOptions() : new JsonSerializerOptions(template);
        options.TypeInfoResolver = JsonSerializer.IsReflectionEnabledByDefault
#pragma warning disable IL2026, IL3050 // Only where reflection is enabled: a trimmed or AOT app (where it isn't) uses the generated metadata alone.
            ? JsonTypeInfoResolver.Combine(context, CoreJsonContext.Default, new DefaultJsonTypeInfoResolver())
#pragma warning restore IL2026, IL3050
            : JsonTypeInfoResolver.Combine(context, CoreJsonContext.Default);
        options.TypeInfoResolver = options.TypeInfoResolver.WithAddedModifier(UseMetadataOnly);
        options.MakeReadOnly();
        return options;
    }

    /// <summary>
    /// Turns off the contexts' generated serialization code, leaving their metadata. System.Text.Json switches to that code
    /// after several small bodies, and it resolves nested values from its own context alone, not from the options: a value of
    /// an app's own type (<c>new { Name = "Acme" }</c> in a record) failed from then on. A type's metadata that was modified,
    /// even with the value it had, isn't written by it.
    /// </summary>
    private static void UseMetadataOnly(JsonTypeInfo info) => info.NumberHandling = info.NumberHandling;

    /// <summary>The metadata of <typeparamref name="T"/> in <paramref name="options"/>.</summary>
    public static JsonTypeInfo<T> Info<T>(this JsonSerializerOptions options) => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>Responses, as <c>ReadFromJsonAsync</c> reads them (web defaults: names matched case-insensitively).</summary>
    public static readonly JsonSerializerOptions Read = Options(JsonTypeInfoResolver.Combine(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>Requests, as serialized by default.</summary>
    public static readonly JsonSerializerOptions Write = Options(JsonTypeInfoResolver.Combine());

    /// <summary>The HybridCache serializer of tokens (which it copies as a mutable type), without reflection.</summary>
    internal sealed class TokenSerializer : IHybridCacheSerializer<SalesforceToken>
    {
        public SalesforceToken Deserialize(ReadOnlySequence<byte> source)
        {
            var reader = new Utf8JsonReader(source);
            return JsonSerializer.Deserialize(ref reader, CoreJsonContext.Default.SalesforceToken)!;
        }

        public void Serialize(SalesforceToken value, IBufferWriter<byte> target)
        {
            using var writer = new Utf8JsonWriter(target);
            JsonSerializer.Serialize(writer, value, CoreJsonContext.Default.SalesforceToken);
        }
    }
}

/// <summary>
/// The core's JSON types, and the values a client may send in a record's fields or a request's body (in a trimmed or AOT
/// app, only these: an enum or an app's own type there is converted first, e.g. with <c>ToString()</c>).
/// </summary>
[JsonSerializable(typeof(SalesforceToken))]
[JsonSerializable(typeof(SalesforceError))]
[JsonSerializable(typeof(List<SalesforceError>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(List<JsonElement>))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(List<Dictionary<string, object?>>))]
[JsonSerializable(typeof(IReadOnlyList<IReadOnlyDictionary<string, object?>>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonNode))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonArray))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(char))]
[JsonSerializable(typeof(Uri))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(decimal[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(bool[]))]
[JsonSerializable(typeof(Guid[]))]
[JsonSerializable(typeof(DateTime[]))]
[JsonSerializable(typeof(DateOnly[]))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(List<decimal>))]
[JsonSerializable(typeof(List<double>))]
[JsonSerializable(typeof(List<bool>))]
[JsonSerializable(typeof(List<Guid>))]
[JsonSerializable(typeof(List<DateTime>))]
[JsonSerializable(typeof(List<DateOnly>))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
[JsonSerializable(typeof(Dictionary<string, decimal>))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(Dictionary<string, DateTime>))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(List<Dictionary<string, string>>))]
[JsonSerializable(typeof(List<Dictionary<string, object>>))]
[JsonSerializable(typeof(DayOfWeek))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
