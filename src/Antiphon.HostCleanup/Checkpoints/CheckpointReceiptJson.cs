using Antiphon.HostCleanup.Checkpoints;
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Antiphon.Checkpoints;

/// <summary>Validate serialized facts and deserialized shapes before any verb uses them.</summary>
public static class CheckpointReceiptJson
{
    public static T Read<T>(string path, JsonSerializerOptions options) where T : class =>
        Read<T>(CheckpointCleanupDefaults.Context, path, options);

    public static T Read<T>(CheckpointCleanupContext context, string path, JsonSerializerOptions options,
        CancellationToken cancellationToken = default) where T : class =>
        Parse<T>(ReceiptFile.ReadText(context, path, cancellationToken), options);

    // The strict options for each caller options instance. A fresh resolver per parse rebuilt every type's
    // metadata on each read; the strict options are a pure function of the caller's (read-only) options.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> StrictOptions = new();

    // NullabilityInfoContext is not thread-safe; a property's annotation never changes, so its read state is cached.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<PropertyInfo, NullabilityState> ReadStates = new();

    public static T Parse<T>(string text, JsonSerializerOptions options) where T : class
    {
        // Options still open to mutation are not cached: a later change must still apply to the next parse.
        var strict = options.IsReadOnly ? StrictOptions.GetValue(options, Strict) : Strict(options);
        T value;
        try { value = JsonSerializer.Deserialize<T>(text, strict) ?? throw new JsonException("receipt-shape: empty object"); }
        catch (JsonException ex) when (ex.Path?.EndsWith(".id", StringComparison.OrdinalIgnoreCase) == true
            || ex.Message.Contains("'id'", StringComparison.Ordinal))
        { throw new JsonException("receipt-identity: invalid id at " + ex.Path, ex); }
        Validate(value);
        return value;
    }

    private static JsonSerializerOptions Strict(JsonSerializerOptions options)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Kind != JsonTypeInfoKind.Object) return;
            foreach (var property in info.Properties)
            {
                if (property.Set is null || property.PropertyType.IsValueType) continue;
                // A field the writer intentionally omits when null may also be absent in an older receipt.
                var omittedWhenNull = property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), false)
                    .OfType<JsonIgnoreAttribute>().Any(attribute => attribute.Condition == JsonIgnoreCondition.WhenWritingNull) == true;
                if (!omittedWhenNull)
                    property.IsRequired = true;
            }
        });
        var strict = new JsonSerializerOptions(options)
        { RespectNullableAnnotations = true, TypeInfoResolver = resolver };
        strict.MakeReadOnly();
        return strict;
    }

    public static void Validate(object value)
    {
        Walk(value, "$", 0);
    }

    private static NullabilityState ReadState(PropertyInfo property) =>
        ReadStates.GetOrAdd(property, static key => new NullabilityInfoContext().Create(key).ReadState);

    private static void Walk(object value, string path, int depth)
    {
        if (depth > 64) throw new JsonException("receipt-shape: depth limit");
        if (value is string || value.GetType().IsValueType) return;
        if (value is IEnumerable items)
        {
            foreach (var item in items)
            {
                if (item is null || item is string text && string.IsNullOrWhiteSpace(text))
                    throw new JsonException("receipt-shape: invalid collection element at " + path);
                Walk(item, path + "[]", depth + 1);
            }
            return;
        }
        foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.SetMethod is null || property.GetIndexParameters().Length != 0) continue;
            var item = property.GetValue(value);
            var name = path + "." + property.Name;
            if (property.Name == "Id" && (item is null || item is string identity && string.IsNullOrWhiteSpace(identity)))
                throw new JsonException("receipt-identity: empty " + name);
            if (item is null)
            {
                if (ReadState(property) == NullabilityState.NotNull)
                    throw new JsonException("receipt-shape: null " + name);
                continue;
            }
            if (item is string text && property.Name is "RunId" or "ToolOwner" or "Phase" or "Verdict" or "State" or "BuildSource" or "CaptureStatus"
                && string.IsNullOrWhiteSpace(text)) throw new JsonException("receipt-shape: empty " + name);
            Walk(item, name, depth + 1);
        }
    }
}
