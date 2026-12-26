using System.Collections.ObjectModel;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>An explicitly registered flag.</summary>
internal abstract class FlagRegistration(string flagKey, Context context)
{
    public static IReadOnlyDictionary<string, string?> NoValues => ReadOnlyDictionary<string, string?>.Empty;

    public string FlagKey => flagKey;

    /// <summary>The values in place before any value has been accepted.</summary>
    public virtual IReadOnlyDictionary<string, string?> InitialValues => NoValues;

    /// <summary>Runs an application validator, returning false and logging when it rejects the value or throws.</summary>
    protected bool RunValidator<TValue>(Func<TValue, string?>? validate, TValue value, FlagLog log)
    {
        if (validate is null)
        {
            return true;
        }

        string? error;
        try
        {
            error = validate(value);
        }
        catch (Exception exception)
        {
            log.ValidatorFailed(exception, flagKey);
            return false;
        }

        if (error is null)
        {
            return true;
        }

        log.ValidationFailed(flagKey, error);
        return false;
    }

    /// <summary>Returns the flag's configuration values, or null to keep the previous ones.</summary>
    /// <remarks>Implementations call <see cref="FlagLog.Applied"/> when they accept a value.</remarks>
    public abstract IReadOnlyDictionary<string, string?>? Evaluate(ILdClient client, FlagLog log);

    /// <summary>Evaluates the flag, logging when no variation was served.</summary>
    protected FlagRead TryGetValue(ILdClient client, FlagLog log, LdValue defaultValue, out LdValue value)
    {
        // The untyped method is used for every flag: the typed ones round fractional integers
        // and skip type checks when the default is null.
        var detail = client.JsonVariationDetail(flagKey, context, defaultValue);
        value = detail.Value;
        if (!detail.IsDefaultValue)
        {
            return FlagRead.Value;
        }

        if (IsTransient(detail.Reason.ErrorKind))
        {
            log.EvaluationFailed(flagKey, detail.Reason);
            return FlagRead.Failed;
        }

        log.NoValue(flagKey, detail.Reason);
        return FlagRead.NoValue;
    }

    /// <summary>
    /// Whether an evaluation error means the flag could not be read (a store outage, a malformed flag,
    /// a client that is not ready) rather than that it deliberately has no value.
    /// </summary>
    internal static bool IsTransient(EvaluationErrorKind? kind) => kind is
        EvaluationErrorKind.Exception or EvaluationErrorKind.MalformedFlag or EvaluationErrorKind.ClientNotReady;
}

/// <summary>The outcome of evaluating a flag.</summary>
internal enum FlagRead
{
    /// <summary>A variation was served.</summary>
    Value,

    /// <summary>The flag deliberately has no value: it is missing, or off without an off variation.</summary>
    NoValue,

    /// <summary>The flag could not be evaluated; previous values should be kept.</summary>
    Failed,
}
