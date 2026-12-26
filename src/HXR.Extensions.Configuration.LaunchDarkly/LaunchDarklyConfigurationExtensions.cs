using HXR.Extensions.Configuration.LaunchDarkly;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.Configuration;

/// <summary>Adds LaunchDarkly flags as a configuration source.</summary>
public static class LaunchDarklyConfigurationExtensions
{
    /// <summary>Exposes selected LaunchDarkly flags as configuration keys and keeps them up to date.</summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="client">The client to read from. The caller owns it and must dispose it.</param>
    /// <param name="configure">Registers the flags to expose.</param>
    /// <param name="defaultContext">
    /// Context for flags that do not specify one, and combined with the context of flags that do.
    /// When neither is given, a generated anonymous context is used.
    /// </param>
    /// <param name="loggerFactory">Receives diagnostics. Nothing is logged when omitted.</param>
    /// <returns>The same <paramref name="builder"/>.</returns>
    public static IConfigurationBuilder AddLaunchDarkly(
        this IConfigurationBuilder builder,
        ILdClient client,
        Action<LaunchDarklyConfigurationSource> configure,
        ContextBuilder? defaultContext = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(configure);

        var source = new LaunchDarklyConfigurationSource(client, defaultContext, loggerFactory);
        configure(source);
        return builder.Add(source);
    }
}
