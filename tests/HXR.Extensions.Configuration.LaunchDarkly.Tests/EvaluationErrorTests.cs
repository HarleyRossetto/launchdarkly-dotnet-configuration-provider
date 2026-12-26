using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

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
