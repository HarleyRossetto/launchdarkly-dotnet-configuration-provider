using HXR.Extensions.Configuration.LaunchDarkly.Internal;
using LaunchDarkly.Sdk.Server.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly;

/// <summary>Supplies configuration values from LaunchDarkly flags and reloads when they change.</summary>
public sealed class LaunchDarklyConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly ILdClient _client;
    private readonly ILogger _logger;
    private readonly FlagLog _log;
    private readonly RefreshSchedule? _refresh;
    private readonly FlagRegistration[] _registrations;
    private readonly IReadOnlyDictionary<string, string?>[] _slices;
    private readonly AdoptedFlagSet[] _adopted;
    private readonly HashSet<string> _reportedConflicts = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Lock _lock = new();
    private ITimer? _timer;
    private int _ticking;
    private int _warnedAboutEvents;
    private bool _subscribed;
    private bool _disposed;

    internal LaunchDarklyConfigurationProvider(
        ILdClient client, IEnumerable<FlagRegistration> registrations, IEnumerable<AdoptionRule> adoptionRules,
        ILogger logger, RefreshSchedule? refresh = null)
    {
        _client = client;
        _logger = logger;
        _log = new FlagLog(logger);
        _refresh = refresh;
        _registrations = [.. registrations];
        _slices = new IReadOnlyDictionary<string, string?>[_registrations.Length];
        for (var i = 0; i < _registrations.Length; i++)
        {
            _slices[i] = _registrations[i].InitialValues;
        }

        var explicitKeys = _registrations.Select(r => r.FlagKey).ToHashSet(StringComparer.Ordinal);
        _adopted = [.. adoptionRules.Select(rule => new AdoptedFlagSet(rule, explicitKeys))];
    }

    /// <inheritdoc/>
    public override void Load()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Subscribe before evaluating so that an update arriving in between is not lost.
            if (!_subscribed)
            {
                _client.FlagTracker.FlagChanged += OnFlagChanged;
                _client.DataSourceStatusProvider.StatusChanged += OnStatusChanged;
                _subscribed = true;
            }

            RefreshAll();
            Publish();

            // Started after the first load, so the first tick comes one interval later.
            if (_refresh is { } refresh && _timer is null)
            {
                _timer = refresh.TimeProvider.CreateTimer(
                    static state => ((LaunchDarklyConfigurationProvider)state!).OnTick(),
                    this, refresh.Interval, refresh.Interval);
                Log.RefreshStarted(_logger, refresh.Interval);
            }
        }
    }

    /// <summary>Stops listening for changes. The LaunchDarkly client is left running.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_subscribed)
            {
                _client.FlagTracker.FlagChanged -= OnFlagChanged;
                _client.DataSourceStatusProvider.StatusChanged -= OnStatusChanged;
                _subscribed = false;
            }

            // A tick already waiting for the lock sees _disposed and does nothing.
            _timer?.Dispose();
            _timer = null;
            _disposed = true;
        }
    }

    private void OnFlagChanged(object? sender, FlagChangeEvent change)
    {
        // Daemon mode never raises change events, so a client that does has no need of the timer.
        if (_refresh is not null && Interlocked.Exchange(ref _warnedAboutEvents, 1) == 0)
        {
            Log.RefreshUnnecessary(_logger);
        }

        Update(() => RefreshFlag(change.Key));
    }

    internal void OnTick()
    {
        // Skips a tick while the previous refresh is still running, for example against a slow store.
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            Update(RefreshAll);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private void OnStatusChanged(object? sender, DataSourceStatus status)
    {
        // Covers a client that finishes connecting around the time of the initial load.
        if (status.State == DataSourceState.Valid)
        {
            Update(RefreshAll);
        }
    }

    private void Update(Action refresh)
    {
        try
        {
            bool changed;

            // The SDK may deliver events concurrently and out of order. Reading current values
            // inside the lock means the last update to finish always reflects the latest state.
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                refresh();
                changed = Publish();
            }

            // Outside the lock because this runs application callbacks.
            if (changed)
            {
                OnReload();
            }
        }
        catch (Exception exception)
        {
            Log.UpdateFailed(_logger, exception);
        }
    }

    private void RefreshAll()
    {
        for (var i = 0; i < _registrations.Length; i++)
        {
            Refresh(i);
        }

        foreach (var set in _adopted)
        {
            set.RefreshAll(_client, _log);
        }
    }

    private void RefreshFlag(string flagKey)
    {
        for (var i = 0; i < _registrations.Length; i++)
        {
            if (string.Equals(_registrations[i].FlagKey, flagKey, StringComparison.Ordinal))
            {
                Refresh(i);
            }
        }

        foreach (var set in _adopted)
        {
            set.RefreshFlag(flagKey, _client, _log);
        }
    }

    private void Refresh(int index) =>
        _slices[index] = _registrations[index].Evaluate(_client, _log) ?? _slices[index];

    /// <summary>Combines all values and returns whether anything changed.</summary>
    private bool Publish()
    {
        var merged = Merge(_adopted.SelectMany(set => set.Slices));
        foreach (var (key, value) in Merge(_slices))
        {
            merged[key] = value;
        }

        if (merged.Count == Data.Count &&
            merged.All(pair => Data.TryGetValue(pair.Key, out var current) && current == pair.Value))
        {
            return false;
        }

        Data = merged;
        return true;
    }

    private Dictionary<string, string?> Merge(IEnumerable<IReadOnlyDictionary<string, string?>> slices)
    {
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in slices.SelectMany(static slice => slice))
        {
            if (!merged.TryAdd(key, value))
            {
                merged[key] = value;
                if (_reportedConflicts.Add(key))
                {
                    Log.DuplicateConfigurationKey(_logger, key);
                }
            }
        }

        return merged;
    }
}
