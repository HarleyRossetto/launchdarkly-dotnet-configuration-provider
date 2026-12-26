using System.Text.Json;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Which flags to adopt and how their keys map to configuration.</summary>
internal sealed record AdoptionRule(
    string KeyPrefix, Context Context, string SectionPrefix, string Separator, Func<string, bool>? Filter)
{
    /// <summary>Maps a flag key to a configuration key, or returns null if it has an empty segment.</summary>
    public string? MapKey(string flagKey)
    {
        var segments = flagKey[KeyPrefix.Length..].Split(Separator);
        return segments.Any(string.IsNullOrEmpty)
            ? null
            : JsonConfigurationFlattener.Combine(SectionPrefix, string.Join(':', segments));
    }
}

/// <summary>The flags currently adopted under one rule.</summary>
internal sealed class AdoptedFlagSet(AdoptionRule rule, IReadOnlySet<string> explicitKeys)
{
    // Ordered so that conflicts between flags resolve the same way every time.
    private readonly SortedDictionary<string, IReadOnlyDictionary<string, string?>> _slices = [with(StringComparer.Ordinal)];

    public IEnumerable<IReadOnlyDictionary<string, string?>> Slices => _slices.Values;

    public void RefreshAll(ILdClient client, FlagLog log)
    {
        // Used only to discover keys. It sends no evaluation events, so relying on its values
        // would make adopted flags look unused in LaunchDarkly.
        var state = client.AllFlagsState(rule.Context);
        if (!state.Valid)
        {
            log.AdoptionNotReady(rule.KeyPrefix);
            return;
        }

        log.AdoptionReady(rule.KeyPrefix);

        var flagKeys = state.ToValuesJsonMap().Keys.Where(IsCandidate).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _slices.Keys.Where(key => !flagKeys.Contains(key)).ToList())
        {
            _slices.Remove(removed);
            log.Forget(removed);
        }

        foreach (var flagKey in flagKeys)
        {
            Refresh(flagKey, client, log);
        }
    }

    public void RefreshFlag(string flagKey, ILdClient client, FlagLog log)
    {
        if (IsCandidate(flagKey))
        {
            Refresh(flagKey, client, log);
        }
    }

    private bool IsCandidate(string flagKey) =>
        flagKey.StartsWith(rule.KeyPrefix, StringComparison.Ordinal) && !explicitKeys.Contains(flagKey);

    private void Refresh(string flagKey, ILdClient client, FlagLog log)
    {
        if (!PassesFilter(flagKey, log))
        {
            // Not forgotten: a filter that throws must not be logged again on every refresh.
            _slices.Remove(flagKey);
            return;
        }

        if (rule.MapKey(flagKey) is not { } configKey)
        {
            log.InvalidAdoptedKey(flagKey);
            return;
        }

        var detail = client.JsonVariationDetail(flagKey, rule.Context, LdValue.Null);
        if (FlagRegistration.IsTransient(detail.Reason.ErrorKind))
        {
            // The flag could not be read, so keep its last known values.
            log.EvaluationFailed(flagKey, detail.Reason);
            return;
        }

        if (detail.IsDefaultValue || detail.Value.IsNull)
        {
            _slices.Remove(flagKey);
            log.Forget(flagKey);
            return;
        }

        using var document = JsonDocument.Parse(detail.Value.ToJsonString());
        if (!_slices.ContainsKey(flagKey))
        {
            Log.FlagAdopted(log.Logger, flagKey, configKey);
        }

        _slices[flagKey] = JsonConfigurationFlattener.Flatten(document.RootElement, configKey);
        log.Applied(flagKey);
    }

    private bool PassesFilter(string flagKey, FlagLog log)
    {
        try
        {
            return rule.Filter?.Invoke(flagKey) ?? true;
        }
        catch (Exception exception)
        {
            log.AdoptionFilterFailed(exception, flagKey);
            return false;
        }
    }
}
