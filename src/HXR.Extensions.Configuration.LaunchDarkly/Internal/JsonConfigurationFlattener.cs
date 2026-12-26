using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>
/// Converts JSON to configuration keys. Only properties present in the JSON are written, so a partial
/// value can be layered over other configuration sources.
/// </summary>
internal static class JsonConfigurationFlattener
{
    /// <summary>Flattens JSON of unknown shape, using its own property names.</summary>
    public static Dictionary<string, string?> Flatten(JsonElement element, string path)
    {
        var values = NewValues();
        Visit(element, path, values, null);
        return values;
    }

    /// <summary>
    /// Flattens JSON described by <paramref name="type"/>, translating JSON names to the names the
    /// configuration binder expects and dropping properties the type does not define.
    /// </summary>
    [RequiresUnreferencedCode("Uses reflection-based JSON metadata.")]
    [RequiresDynamicCode("Uses reflection-based JSON metadata.")]
    public static Dictionary<string, string?> Flatten(
        JsonElement element, string path, Type type, JsonSerializerOptions options)
    {
        var values = NewValues();
        Visit(element, path, values, new TypedShape(type, options));
        return values;
    }

    private static Dictionary<string, string?> NewValues() => [with(StringComparer.OrdinalIgnoreCase)];

    private static void Visit(JsonElement element, string path, Dictionary<string, string?> values, IShape? shape)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var hasProperties = false;
                foreach (var property in element.EnumerateObject())
                {
                    hasProperties = true;
                    var name = property.Name;
                    IShape? child = null;
                    if (shape is null || shape.TryGetProperty(property.Name, out name, out child))
                    {
                        Visit(property.Value, Combine(path, name), values, child);
                    }
                }

                if (!hasProperties)
                {
                    Write(path, null, values);
                }

                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Visit(item, Combine(path, PrimitiveFlagRegistration.FormatNumber(index++)), values, shape?.Element);
                }

                if (index == 0)
                {
                    Write(path, "", values);
                }

                break;

            case JsonValueKind.Null:
                Write(path, null, values);
                break;

            case JsonValueKind.Number:
                Write(path, shape?.FormatScalar(element) ?? PrimitiveFlagRegistration.FormatNumber(element.GetDouble()), values);
                break;

            default:
                Write(path, shape?.FormatScalar(element) ?? element.ToString(), values);
                break;
        }
    }

    public static string Combine(string path, string name) =>
        path.Length == 0 ? name : ConfigurationPath.Combine(path, name);

    private static void Write(string path, string? value, Dictionary<string, string?> values)
    {
        if (path.Length > 0)
        {
            values[path] = value;
        }
    }

    /// <summary>What is known about the type behind a JSON node.</summary>
    private interface IShape
    {
        IShape? Element { get; }

        bool TryGetProperty(string jsonName, out string configName, out IShape? shape);

        string? FormatScalar(JsonElement element);
    }

    [RequiresUnreferencedCode("Uses reflection-based JSON metadata.")]
    [RequiresDynamicCode("Uses reflection-based JSON metadata.")]
    private sealed class TypedShape : IShape
    {
        private readonly Type _type;
        private readonly JsonSerializerOptions _options;
        private readonly JsonConverter? _converter;
        private readonly JsonTypeInfo? _info;

        public TypedShape(Type type, JsonSerializerOptions options, JsonConverter? converter = null)
        {
            _type = Nullable.GetUnderlyingType(type) ?? type;
            _options = options;
            _converter = converter;

            // A custom converter defines its own JSON layout, so the type's metadata does not apply.
            _info = converter is null ? options.GetTypeInfo(_type) : null;
        }

        public IShape? Element =>
            _info?.ElementType is { } elementType ? new TypedShape(elementType, _options) : null;

        public bool TryGetProperty(string jsonName, out string configName, out IShape? shape)
        {
            configName = jsonName;
            shape = Element;
            if (_info?.Kind != JsonTypeInfoKind.Object)
            {
                return true;
            }

            var property = _info.Properties.FirstOrDefault(p => p.Name == jsonName);
            if (property is null && _options.PropertyNameCaseInsensitive)
            {
                property = _info.Properties.FirstOrDefault(
                    p => string.Equals(p.Name, jsonName, StringComparison.OrdinalIgnoreCase));
            }

            // Ignored properties have neither accessor. They were not validated, so must not be written.
            if (property is null or { Get: null, Set: null } or { IsExtensionData: true })
            {
                return false;
            }

            if (property.AttributeProvider is MemberInfo member)
            {
                configName = member.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name ?? member.Name;
            }

            shape = new TypedShape(property.PropertyType, _options, property.CustomConverter);
            return true;
        }

        /// <summary>Enums are written by CLR name, because the binder does not know JSON naming policies.</summary>
        public string? FormatScalar(JsonElement element)
        {
            if (!_type.IsEnum)
            {
                return null;
            }

            var options = _options;
            if (_converter is not null)
            {
                options = new JsonSerializerOptions(_options);
                options.Converters.Insert(0, _converter);
            }

            return element.Deserialize(_type, options)?.ToString();
        }
    }
}
