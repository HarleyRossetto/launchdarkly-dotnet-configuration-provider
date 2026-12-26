using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HXR.Extensions.Configuration.LaunchDarkly.Internal;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HXR.Extensions.Configuration.LaunchDarkly;

/// <summary>Describes which LaunchDarkly flags are exposed as configuration, and how.</summary>
/// <remarks>
/// Contexts are built when a flag is registered and reused for the life of the source, so later
/// changes to a <see cref="ContextBuilder"/> have no effect.
/// </remarks>
public sealed class LaunchDarklyConfigurationSource : IConfigurationSource
{
    private readonly ILdClient _client;
    private readonly ILogger _logger;
    private readonly ContextResolver _contexts;
    private readonly List<FlagRegistration> _registrations = [];
    private readonly List<AdoptionRule> _adoptionRules = [];

    internal LaunchDarklyConfigurationSource(ILdClient client, ContextBuilder? defaultContext, ILoggerFactory? loggerFactory)
    {
        _client = client;
        _contexts = new ContextResolver(defaultContext);
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<LaunchDarklyConfigurationProvider>();
    }

    internal IEnumerable<IJsonSection> JsonSections => _registrations.OfType<IJsonSection>();

    /// <summary>Exposes a boolean flag.</summary>
    /// <param name="flagKey">The LaunchDarkly flag key.</param>
    /// <param name="contextBuilder">Context for this flag, combined with the default context if there is one.</param>
    /// <param name="configKey">The configuration key to write. Defaults to <paramref name="flagKey"/>.</param>
    /// <param name="defaultValue">Written when the flag cannot be evaluated. When null, the key is omitted instead.</param>
    /// <returns>This source.</returns>
    public LaunchDarklyConfigurationSource AddBoolFlag(
        string flagKey, ContextBuilder? contextBuilder = null, string? configKey = null, bool? defaultValue = null) =>
        AddPrimitive(FlagValueKind.Bool, flagKey, contextBuilder, configKey,
            defaultValue is { } value ? LdValue.Of(value) : LdValue.Null);

    /// <summary>Exposes a whole-number flag. Fractional or out-of-range values are rejected, not rounded.</summary>
    /// <inheritdoc cref="AddBoolFlag"/>
    public LaunchDarklyConfigurationSource AddIntFlag(
        string flagKey, ContextBuilder? contextBuilder = null, string? configKey = null, int? defaultValue = null) =>
        AddPrimitive(FlagValueKind.Int, flagKey, contextBuilder, configKey,
            defaultValue is { } value ? LdValue.Of(value) : LdValue.Null);

    /// <summary>Exposes a numeric flag, formatted with the invariant culture and full precision.</summary>
    /// <inheritdoc cref="AddBoolFlag"/>
    public LaunchDarklyConfigurationSource AddDoubleFlag(
        string flagKey, ContextBuilder? contextBuilder = null, string? configKey = null, double? defaultValue = null) =>
        AddPrimitive(FlagValueKind.Double, flagKey, contextBuilder, configKey,
            defaultValue is { } value ? LdValue.Of(value) : LdValue.Null);

    /// <summary>Exposes a string flag.</summary>
    /// <inheritdoc cref="AddBoolFlag"/>
    public LaunchDarklyConfigurationSource AddStringFlag(
        string flagKey, ContextBuilder? contextBuilder = null, string? configKey = null, string? defaultValue = null) =>
        AddPrimitive(FlagValueKind.String, flagKey, contextBuilder, configKey, LdValue.Of(defaultValue));

    /// <summary>
    /// Exposes a JSON flag as a configuration section. The value must deserialise to <typeparamref name="T"/>
    /// and pass <paramref name="validation"/>; otherwise the previous valid values stay in place.
    /// </summary>
    /// <typeparam name="T">The type describing the flag's shape. Properties it does not define are ignored.</typeparam>
    /// <param name="flagKey">The LaunchDarkly flag key.</param>
    /// <param name="contextBuilder">Context for this flag, combined with the default context if there is one.</param>
    /// <param name="sectionPrefix">
    /// The section to write to. Defaults to <paramref name="flagKey"/>; an empty string writes to the root.
    /// </param>
    /// <param name="jsonOptions">Deserialisation options. Defaults to <see cref="JsonSerializerDefaults.Web"/>.</param>
    /// <param name="validation">
    /// How strictly to check the value. Use <see cref="JsonFlagValidation.Partial"/> when other configuration
    /// sources supply some of the section.
    /// </param>
    /// <returns>This source.</returns>
    [RequiresUnreferencedCode("JSON flags use reflection to deserialise and validate T.")]
    [RequiresDynamicCode("JSON flags use reflection to deserialise and validate T.")]
    public LaunchDarklyConfigurationSource AddJsonFlag<T>(
        string flagKey, ContextBuilder? contextBuilder = null, string? sectionPrefix = null,
        JsonSerializerOptions? jsonOptions = null, JsonFlagValidation validation = JsonFlagValidation.Full)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flagKey);
        if (!Enum.IsDefined(validation))
        {
            throw new ArgumentOutOfRangeException(nameof(validation), validation, "Unknown validation mode.");
        }

        _registrations.Add(new JsonFlagRegistration<T>(
            flagKey, _contexts.Resolve(contextBuilder), sectionPrefix ?? flagKey, jsonOptions, validation));
        return this;
    }

    /// <summary>
    /// Exposes every flag whose key starts with <paramref name="keyPrefix"/>, including flags created later.
    /// For example, with prefix <c>config-</c>, flag <c>config-Payments__Retry__Count</c> becomes
    /// <c>Payments:Retry:Count</c>.
    /// </summary>
    /// <remarks>
    /// Anyone able to edit a matching flag can set the corresponding configuration. Use
    /// <paramref name="sectionPrefix"/> or <paramref name="filter"/> to restrict what can be written.
    /// Flags registered explicitly are never adopted, and explicit configuration keys take precedence.
    /// </remarks>
    /// <param name="keyPrefix">The case-sensitive flag key prefix, removed from the resulting configuration key.</param>
    /// <param name="contextBuilder">Context for these flags, combined with the default context if there is one.</param>
    /// <param name="sectionPrefix">A section to place all adopted keys beneath. Defaults to the root.</param>
    /// <param name="separator">The text in flag keys that separates configuration sections.</param>
    /// <param name="filter">Receives the full flag key and returns whether to adopt it.</param>
    /// <returns>This source.</returns>
    public LaunchDarklyConfigurationSource AdoptFlags(
        string keyPrefix, ContextBuilder? contextBuilder = null, string? sectionPrefix = null,
        string separator = "__", Func<string, bool>? filter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(separator);
        _adoptionRules.Add(new AdoptionRule(
            keyPrefix, _contexts.Resolve(contextBuilder), sectionPrefix ?? "", separator, filter));
        return this;
    }

    /// <inheritdoc/>
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new LaunchDarklyConfigurationProvider(_client, _registrations, _adoptionRules, _logger);

    private LaunchDarklyConfigurationSource AddPrimitive(
        FlagValueKind kind, string flagKey, ContextBuilder? contextBuilder, string? configKey, LdValue defaultValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flagKey);
        configKey ??= flagKey;
        ArgumentException.ThrowIfNullOrWhiteSpace(configKey);
        _registrations.Add(new PrimitiveFlagRegistration(
            flagKey, _contexts.Resolve(contextBuilder), configKey, kind, defaultValue));
        return this;
    }
}
