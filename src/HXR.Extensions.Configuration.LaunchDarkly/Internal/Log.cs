using LaunchDarkly.Sdk;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Log messages. Flag values are deliberately never included.</summary>
/// <remarks>Problems with individual flags are logged through <see cref="FlagLog"/>, which suppresses repeats.</remarks>
internal static partial class Log
{
    [LoggerMessage(2, LogLevel.Warning, "Flag '{FlagKey}' returned no value ({Reason}); using its fallback behaviour.")]
    public static partial void NoValue(ILogger logger, string flagKey, EvaluationReason reason);

    [LoggerMessage(3, LogLevel.Error, "Flag '{FlagKey}' should be {Expected} but returned {Actual}; the value was rejected.")]
    public static partial void WrongType(ILogger logger, string flagKey, string expected, string actual);

    [LoggerMessage(4, LogLevel.Error, "Flag '{FlagKey}' could not be read as {TypeName}; keeping the previous configuration.")]
    public static partial void InvalidJson(ILogger logger, Exception exception, string flagKey, string typeName);

    [LoggerMessage(5, LogLevel.Error, "Flag '{FlagKey}' failed validation; keeping the previous configuration. {Errors}")]
    public static partial void ValidationFailed(ILogger logger, string flagKey, string errors);

    [LoggerMessage(6, LogLevel.Warning, "Configuration key '{ConfigKey}' is written by more than one flag; the last one applied wins.")]
    public static partial void DuplicateConfigurationKey(ILogger logger, string configKey);

    [LoggerMessage(7, LogLevel.Information, "Adopted flag '{FlagKey}' as configuration '{ConfigKey}'.")]
    public static partial void FlagAdopted(ILogger logger, string flagKey, string configKey);

    [LoggerMessage(8, LogLevel.Warning, "Flag '{FlagKey}' matches an adoption prefix but does not form a valid configuration key; ignoring it.")]
    public static partial void InvalidAdoptedKey(ILogger logger, string flagKey);

    [LoggerMessage(9, LogLevel.Error, "The adoption filter failed for flag '{FlagKey}'; ignoring the flag.")]
    public static partial void AdoptionFilterFailed(ILogger logger, Exception exception, string flagKey);

    [LoggerMessage(10, LogLevel.Error, "Applying a LaunchDarkly update failed.")]
    public static partial void UpdateFailed(ILogger logger, Exception exception);

    [LoggerMessage(11, LogLevel.Warning, "LaunchDarkly client is not ready; flags with prefix '{KeyPrefix}' could not be listed.")]
    public static partial void AdoptionNotReady(ILogger logger, string keyPrefix);

    [LoggerMessage(12, LogLevel.Error, "The validator for flag '{FlagKey}' failed; keeping the previous configuration.")]
    public static partial void ValidatorFailed(ILogger logger, Exception exception, string flagKey);

    [LoggerMessage(13, LogLevel.Warning, "Flag '{FlagKey}' could not be evaluated ({Reason}); keeping the previous configuration.")]
    public static partial void EvaluationFailed(ILogger logger, string flagKey, EvaluationReason reason);

    [LoggerMessage(14, LogLevel.Information, "Flag '{FlagKey}' is being applied again.")]
    public static partial void FlagRecovered(ILogger logger, string flagKey);

    [LoggerMessage(15, LogLevel.Information, "Refreshing LaunchDarkly configuration every {Interval}.")]
    public static partial void RefreshStarted(ILogger logger, TimeSpan interval);

    [LoggerMessage(16, LogLevel.Warning, "The LaunchDarkly client raises flag change events, so the refresh interval is not needed. It is only useful in daemon mode (Components.ExternalUpdatesOnly), where the client cannot detect changes.")]
    public static partial void RefreshUnnecessary(ILogger logger);
}
