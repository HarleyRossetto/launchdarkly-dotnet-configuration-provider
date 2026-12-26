using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Describes where a typed JSON flag is written.</summary>
internal interface IJsonSection
{
    string FlagKey { get; }

    string Section { get; }

    Type ValueType { get; }
}

/// <summary>A flag that maps to a validated configuration section.</summary>
[RequiresUnreferencedCode("Uses reflection to deserialise and validate T.")]
[RequiresDynamicCode("Uses reflection to deserialise and validate T.")]
internal sealed class JsonFlagRegistration<T> : FlagRegistration, IJsonSection
    where T : class
{
    private readonly JsonSerializerOptions _options;
    private readonly JsonFlagValidation _validation;
    private readonly Func<T, string?>? _validate;

    public JsonFlagRegistration(
        string flagKey, Context context, string section, JsonSerializerOptions? options, JsonFlagValidation validation,
        Func<T, string?>? validate = null)
        : base(flagKey, context)
    {
        Section = section;
        _validation = validation;
        _validate = validate;

        // Copied so that the caller's instance is neither frozen nor able to change later.
        _options = options is null
            ? new JsonSerializerOptions(JsonSerializerDefaults.Web)
            : new JsonSerializerOptions(options);
        if (validation != JsonFlagValidation.Full)
        {
            // Otherwise the serialiser itself rejects a value that omits required members.
            _options.RespectRequiredConstructorParameters = false;
            _options.TypeInfoResolver = (_options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
                .WithAddedModifier(AllowMissingMembers);
        }

        _options.MakeReadOnly(populateMissingResolver: true);
    }

    public string Section { get; }

    public Type ValueType => typeof(T);

    public override IReadOnlyDictionary<string, string?>? Evaluate(ILdClient client, ILogger logger)
    {
        if (TryGetValue(client, logger, LdValue.Null, out var value) is not FlagRead.Value)
        {
            return null;
        }

        if (value.Type is not (LdValueType.Object or LdValueType.Array))
        {
            Log.WrongType(logger, FlagKey, "a JSON object or array", value.Type.ToString());
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(value.ToJsonString());
            var instance = document.RootElement.Deserialize<T>(_options)
                ?? throw new JsonException("The value deserialised to null.");

            var errors = Validate(instance, document.RootElement);
            if (errors.Count > 0)
            {
                Log.ValidationFailed(logger, FlagKey, string.Join(" ", errors));
                return null;
            }

            // Runs only once annotations pass, so it never sees a value they rejected.
            // It logs its own rejections and exceptions.
            if (!RunValidator(_validate, instance, logger))
            {
                return null;
            }

            return JsonConfigurationFlattener.Flatten(document.RootElement, Section, typeof(T), _options);
        }
        catch (Exception exception)
        {
            // Converters, constructors and annotation validators are application code and can throw anything.
            Log.InvalidJson(logger, exception, FlagKey, typeof(T).Name);
            return null;
        }
    }

    private IReadOnlyList<string> Validate(T instance, JsonElement payload) => _validation switch
    {
        JsonFlagValidation.None => [],
        JsonFlagValidation.Partial => ObjectGraphValidator.Validate(
            instance, new PayloadPresence(JsonConfigurationFlattener.Flatten(payload, "", typeof(T), _options))),
        _ => ObjectGraphValidator.Validate(instance),
    };

    private static void AllowMissingMembers(JsonTypeInfo type)
    {
        if (type.Kind == JsonTypeInfoKind.Object)
        {
            foreach (var property in type.Properties)
            {
                property.IsRequired = false;
            }
        }
    }
}
