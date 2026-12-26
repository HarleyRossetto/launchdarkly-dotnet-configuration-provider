using LaunchDarkly.Sdk;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>
/// Logs problems with flags, each only once while it persists. A problem is logged again only when it
/// changes or after the flag has been applied in between, so that repeated refreshes of a broken flag,
/// such as during a store outage, do not log on every evaluation.
/// </summary>
/// <remarks>Not thread-safe: the provider calls it only while holding its lock.</remarks>
internal sealed class FlagLog(ILogger logger)
{
    // The last problem reported for each subject (a flag key, or an adoption prefix).
    private readonly Dictionary<string, string> _problems = new(StringComparer.Ordinal);

    public ILogger Logger => logger;

    public void NoValue(string flagKey, EvaluationReason reason)
    {
        if (IsNew(flagKey, $"{nameof(NoValue)}|{reason}"))
        {
            Log.NoValue(logger, flagKey, reason);
        }
    }

    public void EvaluationFailed(string flagKey, EvaluationReason reason)
    {
        if (IsNew(flagKey, $"{nameof(EvaluationFailed)}|{reason}"))
        {
            Log.EvaluationFailed(logger, flagKey, reason);
        }
    }

    public void WrongType(string flagKey, string expected, string actual)
    {
        if (IsNew(flagKey, $"{nameof(WrongType)}|{expected}|{actual}"))
        {
            Log.WrongType(logger, flagKey, expected, actual);
        }
    }

    public void InvalidJson(Exception exception, string flagKey, string typeName)
    {
        if (IsNew(flagKey, $"{nameof(InvalidJson)}|{exception.GetType().FullName}|{exception.Message}"))
        {
            Log.InvalidJson(logger, exception, flagKey, typeName);
        }
    }

    public void ValidationFailed(string flagKey, string errors)
    {
        if (IsNew(flagKey, $"{nameof(ValidationFailed)}|{errors}"))
        {
            Log.ValidationFailed(logger, flagKey, errors);
        }
    }

    public void ValidatorFailed(Exception exception, string flagKey)
    {
        if (IsNew(flagKey, $"{nameof(ValidatorFailed)}|{exception.GetType().FullName}|{exception.Message}"))
        {
            Log.ValidatorFailed(logger, exception, flagKey);
        }
    }

    public void InvalidAdoptedKey(string flagKey)
    {
        if (IsNew(flagKey, nameof(InvalidAdoptedKey)))
        {
            Log.InvalidAdoptedKey(logger, flagKey);
        }
    }

    public void AdoptionFilterFailed(Exception exception, string flagKey)
    {
        if (IsNew(flagKey, $"{nameof(AdoptionFilterFailed)}|{exception.GetType().FullName}|{exception.Message}"))
        {
            Log.AdoptionFilterFailed(logger, exception, flagKey);
        }
    }

    public void AdoptionNotReady(string keyPrefix)
    {
        if (IsNew(PrefixSubject(keyPrefix), nameof(AdoptionNotReady)))
        {
            Log.AdoptionNotReady(logger, keyPrefix);
        }
    }

    /// <summary>Records that a flag's value was applied, logging once if it had a problem before.</summary>
    public void Applied(string flagKey)
    {
        if (_problems.Remove(flagKey))
        {
            Log.FlagRecovered(logger, flagKey);
        }
    }

    /// <summary>Forgets a flag without logging, for example an adopted flag that no longer exists.</summary>
    public void Forget(string flagKey) => _problems.Remove(flagKey);

    /// <summary>Records that an adoption rule could list its flags again.</summary>
    public void AdoptionReady(string keyPrefix) => _problems.Remove(PrefixSubject(keyPrefix));

    private bool IsNew(string subject, string problem)
    {
        if (_problems.TryGetValue(subject, out var previous) && previous == problem)
        {
            return false;
        }

        _problems[subject] = problem;
        return true;
    }

    // Flag keys cannot contain a space, so these never collide with one.
    private static string PrefixSubject(string keyPrefix) => "adoption " + keyPrefix;
}
