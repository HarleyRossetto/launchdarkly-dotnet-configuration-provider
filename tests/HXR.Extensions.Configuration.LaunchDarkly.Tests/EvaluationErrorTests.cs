using System.Collections.Concurrent;
using LaunchDarkly.Sdk.Server.Subsystems;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class EvaluationErrorTests : IDisposable
{
    private readonly FlakyPersistentStore _store = new();
    private readonly FakeLogCollector _logs = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly LdClient _client;

    public EvaluationErrorTests()
    {
        _loggerFactory = new LoggerFactory([new FakeLoggerProvider(_logs)]);

        // Daemon mode: flags are read straight from a persistent store, with no SDK cache.
        _client = new LdClient(LdConfiguration.Builder("test-key")
            .DataSource(Components.ExternalUpdatesOnly)
            .DataStore(Components.PersistentDataStore(_store).NoCaching())
            .Events(Components.NoEvents)
            .Logging(Components.NoLogging)
            .Build());
    }

    public void Dispose()
    {
        _client.Dispose();
        _loggerFactory.Dispose();
    }

    [Fact]
    public void Store_outage_after_a_load_keeps_previous_values_without_reloading()
    {
        _store.Set("i", LdValue.Of(42));
        _store.Set("s", LdValue.Of("live"));
        _store.Set("limits", LdValue.Parse("""{"Limit":10}"""));
        _store.Set("config-Mode", LdValue.Of("fast"));
        var config = Build();
        Assert.Equal("42", config["I"]);
        Assert.Equal("live", config["S"]);
        Assert.Equal("10", config["Limits:Limit"]);
        Assert.Equal("fast", config["Mode"]);

        var reloads = 0;
        using var registration = config.GetReloadToken().RegisterChangeCallback(_ => reloads++, null);
        _store.Failing = true;
        config.Reload();

        Assert.Equal("42", config["I"]);
        Assert.Equal("live", config["S"]);
        Assert.Equal("10", config["Limits:Limit"]);
        Assert.Equal("fast", config["Mode"]);
        Assert.Equal(1, reloads); // Only the root's own Reload notification.
        Assert.Contains(_logs.GetSnapshot(), r => r.Level == LogLevel.Warning
            && r.Message.Contains("'i' could not be evaluated", StringComparison.Ordinal));
    }

    [Fact]
    public void Store_outage_before_any_load_uses_defaults()
    {
        _store.Set("i", LdValue.Of(42));
        _store.Failing = true;

        var config = Build();

        Assert.Equal("7", config["I"]);
        Assert.Null(config["S"]);
        Assert.Null(config["Limits:Limit"]);
    }

    [Fact]
    public void Recovered_store_applies_new_values()
    {
        _store.Set("i", LdValue.Of(42));
        var config = Build();
        _store.Failing = true;
        config.Reload();

        _store.Set("i", LdValue.Of(43));
        _store.Failing = false;
        config.Reload();

        Assert.Equal("43", config["I"]);
    }

    [Fact]
    public void Deleted_flags_still_fall_back()
    {
        _store.Set("i", LdValue.Of(42));
        _store.Set("s", LdValue.Of("live"));
        _store.Set("config-Mode", LdValue.Of("fast"));
        var config = Build();

        _store.Delete("i");
        _store.Delete("s");
        _store.Delete("config-Mode");
        config.Reload();

        Assert.Equal("7", config["I"]);
        Assert.Null(config["S"]);
        Assert.Null(config["Mode"]);
    }

    [Fact]
    public void Malformed_flags_keep_previous_values()
    {
        _store.Set("i", LdValue.Of(42));
        _store.Set("config-Mode", LdValue.Of("fast"));
        var config = Build();

        _store.SetMalformed("i");
        _store.SetMalformed("config-Mode");
        config.Reload();

        Assert.Equal("42", config["I"]);
        Assert.Equal("fast", config["Mode"]);
    }

    private IConfigurationRoot Build() => new ConfigurationBuilder()
        .AddLaunchDarkly(_client, static s => s
            .AddIntFlag("i", configKey: "I", defaultValue: 7)
            .AddStringFlag("s", configKey: "S")
            .AddJsonFlag<Limits>("limits", sectionPrefix: "Limits")
            .AdoptFlags("config-"), loggerFactory: _loggerFactory)
        .Build();

    private sealed class Limits
    {
        public int Limit { get; set; }
    }
}

/// <summary>An in-memory persistent store that can be made to fail, like a store during an outage.</summary>
internal sealed class FlakyPersistentStore : IPersistentDataStore, IComponentConfigurer<IPersistentDataStore>
{
    private readonly ConcurrentDictionary<string, SerializedItemDescriptor> _flags = new();
    private int _version;

    public volatile bool Failing;

    public void Set(string key, LdValue value) => Put(key, $$$"""
        {"key":"{{{key}}}","version":{{{Interlocked.Increment(ref _version)}}},"on":true,"salt":"",
         "variations":[{{{value.ToJsonString()}}}],"fallthrough":{"variation":0}}
        """);

    /// <summary>Stores a flag whose fallthrough names a variation that does not exist.</summary>
    public void SetMalformed(string key) => Put(key, $$$"""
        {"key":"{{{key}}}","version":{{{Interlocked.Increment(ref _version)}}},"on":true,"salt":"",
         "variations":[1],"fallthrough":{"variation":5}}
        """);

    public void Delete(string key) =>
        _flags[key] = new SerializedItemDescriptor(Interlocked.Increment(ref _version), true, null);

    private void Put(string key, string json) =>
        _flags[key] = new SerializedItemDescriptor(_version, false, json);

    public IPersistentDataStore Build(LdClientContext context) => this;

    public void Init(FullDataSet<SerializedItemDescriptor> allData) => ThrowIfFailing();

    public SerializedItemDescriptor? Get(DataKind kind, string key)
    {
        ThrowIfFailing();
        return kind == DataModel.Features && _flags.TryGetValue(key, out var item) ? item : null;
    }

    public KeyedItems<SerializedItemDescriptor> GetAll(DataKind kind)
    {
        ThrowIfFailing();
        return new KeyedItems<SerializedItemDescriptor>(kind == DataModel.Features
            ? _flags.Select(static pair => new KeyValuePair<string, SerializedItemDescriptor>(pair.Key, pair.Value))
            : []);
    }

    public bool Upsert(DataKind kind, string key, SerializedItemDescriptor item) => throw new NotSupportedException();

    public bool Initialized()
    {
        ThrowIfFailing();
        return true;
    }

    public bool IsStoreAvailable() => !Failing;

    public void Dispose()
    {
    }

    private void ThrowIfFailing()
    {
        if (Failing)
        {
            throw new IOException("The store is unavailable.");
        }
    }
}
