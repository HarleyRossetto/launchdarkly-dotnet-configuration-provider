using System.Diagnostics.CodeAnalysis;
using HXR.Extensions.Configuration.LaunchDarkly;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers options classes for LaunchDarkly JSON flags.</summary>
public static class LaunchDarklyOptionsExtensions
{
    /// <summary>
    /// Binds <typeparamref name="T"/> to the section its JSON flag writes to, so that the section name
    /// is declared only once.
    /// </summary>
    /// <remarks>
    /// This is optional: the section can also be bound with the usual options methods. Do not do both for
    /// the same type and name, because binding a section twice duplicates items in list properties.
    /// </remarks>
    /// <typeparam name="T">
    /// The type passed to <see cref="LaunchDarklyConfigurationSource.AddJsonFlag{T}(string, LaunchDarkly.Sdk.ContextBuilder?, string?, System.Text.Json.JsonSerializerOptions?, JsonFlagValidation, Func{T, string?}?)"/>.
    /// </typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The configuration that LaunchDarkly was added to, such as <c>builder.Configuration</c>.
    /// </param>
    /// <param name="flagKey">Selects a flag when several use <typeparamref name="T"/>.</param>
    /// <param name="name">The options name. Defaults to the unnamed instance.</param>
    /// <returns>An options builder, for adding validation or further configuration.</returns>
    /// <exception cref="InvalidOperationException">
    /// No JSON flag matches, or the matching flags write to different sections.
    /// </exception>
    [RequiresUnreferencedCode("Options binding uses reflection.")]
    [RequiresDynamicCode("Options binding uses reflection.")]
    public static OptionsBuilder<T> AddLaunchDarklyOptions<T>(
        this IServiceCollection services, IConfigurationManager configuration, string? flagKey = null, string? name = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = FindSection(configuration, typeof(T), flagKey);
        return services
            .AddOptions<T>(name)
            .Bind(section.Length == 0 ? configuration : configuration.GetSection(section));
    }

    private static string FindSection(IConfigurationManager configuration, Type type, string? flagKey)
    {
        var matches = configuration.Sources
            .OfType<LaunchDarklyConfigurationSource>()
            .SelectMany(source => source.JsonSections)
            .Where(flag => flag.ValueType == type && (flagKey is null || flag.FlagKey == flagKey))
            .ToList();
        var sections = matches.Select(flag => flag.Section).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var description = flagKey is null ? $"'{type.Name}'" : $"'{type.Name}' and flag '{flagKey}'";

        return sections.Count switch
        {
            1 => sections[0],
            0 => throw new InvalidOperationException(
                $"No LaunchDarkly JSON flag is registered for {description}. " +
                $"Call AddLaunchDarkly with AddJsonFlag<{type.Name}>(...) on this configuration first."),
            _ => throw new InvalidOperationException(
                $"LaunchDarkly JSON flags for {description} write to different sections: " +
                $"{string.Join(", ", matches.Select(flag => $"'{flag.Section}' (flag '{flag.FlagKey}')"))}. " +
                "Pass flagKey to choose one, or bind the section directly."),
        };
    }
}
