using System.Text.Json;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Logging;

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

    public void RefreshAll(ILdClient client, ILogger logger)
    {
        // Used only to discover keys. It sends no evaluation events, so relying on its values
        // would make adopted flags look unused in LaunchDarkly.
        var state = client.AllFlagsState(rule.Context);
        if (!state.Valid)
        {
            Log.AdoptionNotReady(logger, rule.KeyPrefix);
            return;
        }

        var flagKeys = state.ToValuesJsonMap().Keys.Where(IsCandidate).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _slices.Keys.Where(key => !flagKeys.Contains(key)).ToList())
        {
            _slices.Remove(removed);
        }

        foreach (var flagKey in flagKeys)
        {
            Refresh(flagKey, client, logger);
        }
    }

    public void RefreshFlag(string flagKey, ILdClient client, ILogger logger)
    {
        if (IsCandidate(flagKey))
        {
            Refresh(flagKey, client, logger);
        }
    }

    private bool IsCandidate(string flagKey) =>
        flagKey.StartsWith(rule.KeyPrefix, StringComparison.Ordinal) && !explicitKeys.Contains(flagKey);

    private void Refresh(string flagKey, ILdClient client, ILogger logger)
    {
        if (!PassesFilter(flagKey, logger))
        {
            _slices.Remove(flagKey);
            return;
        }

        if (rule.MapKey(flagKey) is not { } configKey)
        {
            Log.InvalidAdoptedKey(logger, flagKey);
            return;
        }

        var detail = client.JsonVariationDetail(flagKey, rule.Context, LdValue.Null);
        if (detail.Reason.ErrorKind is { } error and not EvaluationErrorKind.FlagNotFound)
        {
            // The flag still exists but could not be read, so keep its last known values.
            Log.NoValue(logger, flagKey, EvaluationReason.ErrorReason(error));
            return;
        }

        if (detail.IsDefaultValue || detail.Value.IsNull)
        {
            _slices.Remove(flagKey);
            return;
        }

        using var document = JsonDocument.Parse(detail.Value.ToJsonString());
        if (!_slices.ContainsKey(flagKey))
        {
            Log.FlagAdopted(logger, flagKey, configKey);
        }

        _slices[flagKey] = JsonConfigurationFlattener.Flatten(document.RootElement, configKey);
    }

    private bool PassesFilter(string flagKey, ILogger logger)
    {
        try
        {
            return rule.Filter?.Invoke(flagKey) ?? true;
        }
        catch (Exception exception)
        {
            Log.AdoptionFilterFailed(logger, exception, flagKey);
            return false;
        }
    }
}
