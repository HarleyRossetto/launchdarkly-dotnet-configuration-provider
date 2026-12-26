using System.Collections.ObjectModel;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>An explicitly registered flag.</summary>
internal abstract class FlagRegistration(string flagKey, Context context)
{
    public static IReadOnlyDictionary<string, string?> NoValues => ReadOnlyDictionary<string, string?>.Empty;

    public string FlagKey => flagKey;

    /// <summary>Returns the flag's configuration values, or null to keep the previous ones.</summary>
    public abstract IReadOnlyDictionary<string, string?>? Evaluate(ILdClient client, ILogger logger);

    /// <summary>Evaluates the flag, logging and returning false when no variation was served.</summary>
    protected bool TryGetValue(ILdClient client, ILogger logger, LdValue defaultValue, out LdValue value)
    {
        // The untyped method is used for every flag: the typed ones round fractional integers
        // and skip type checks when the default is null.
        var detail = client.JsonVariationDetail(flagKey, context, defaultValue);
        value = detail.Value;
        if (!detail.IsDefaultValue)
        {
            return true;
        }

        if (detail.Reason.ErrorKind == EvaluationErrorKind.ClientNotReady)
        {
            Log.ClientNotReady(logger, flagKey);
        }
        else
        {
            Log.NoValue(logger, flagKey, detail.Reason);
        }

        return false;
    }
}
