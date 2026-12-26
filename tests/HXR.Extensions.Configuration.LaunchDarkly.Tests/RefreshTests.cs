using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class RefreshTests : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly FlakyPersistentStore _store = new();
    private readonly FakeTimeProvider _time = new();
    private readonly EvaluationRecorder _evaluations = new();
    private readonly FakeLogCollector _logs = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly LdClient _client;
    private readonly List<IDisposable> _disposables = [];

    public RefreshTests()
    {
        _loggerFactory = new LoggerFactory([new FakeLoggerProvider(_logs)]);

        // Daemon mode with no SDK cache, so that every evaluation reads the store.
        _client = new LdClient(LdConfiguration.Builder("test-key")
            .DataSource(Components.ExternalUpdatesOnly)
            .DataStore(Components.PersistentDataStore(_store).NoCaching())
            .Events(Components.NoEvents)
            .Hooks(Components.Hooks([_evaluations]))
            .Logging(Components.NoLogging)
            .Build());
    }

    public void Dispose()
    {
        _disposables.ForEach(static d => d.Dispose());
        _client.Dispose();
        _loggerFactory.Dispose();
    }

    [Fact]
    public void A_changed_value_appears_after_one_interval_with_one_reload()
    {
        _store.Set("i", LdValue.Of(1));
        var config = Build(s => s.AddIntFlag("i"));
        var reloads = CountReloads(config);

        _store.Set("i", LdValue.Of(2));
        _time.Advance(Interval - TimeSpan.FromMilliseconds(1));
        Assert.Equal("1", config["i"]);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("2", config["i"]);
        Assert.Equal(1, reloads());
    }

    [Fact]
    public void Unchanged_values_do_not_reload()
    {
        _store.Set("i", LdValue.Of(1));
        _store.Set("limits", LdValue.Parse("""{"Limit":10}"""));
        _store.Set("config-Mode", LdValue.Of("fast"));
        var config = Build(s => s.AddIntFlag("i").AddJsonFlag<Limits>("limits").AdoptFlags("config-"));
        var reloads = CountReloads(config);

        for (var tick = 0; tick < 3; tick++)
        {
            _time.Advance(Interval);
        }

        Assert.Equal(0, reloads());
        Assert.Equal(4, _evaluations.CountFor("i")); // The load, then one per tick.
    }

    [Fact]
    public void Nothing_is_evaluated_before_the_first_interval()
    {
        _store.Set("i", LdValue.Of(1));
        Build(s => s.AddIntFlag("i"));

        _time.Advance(Interval / 2);

        Assert.Equal(1, _evaluations.CountFor("i"));
    }

    [Fact]
    public void Disposing_stops_the_timer()
    {
        _store.Set("i", LdValue.Of(1));
        var config = Build(s => s.AddIntFlag("i"));

        ((IDisposable)config).Dispose();
        _time.Advance(Interval * 3);

        Assert.Equal(1, _evaluations.CountFor("i"));
    }

    [Fact]
    public async Task A_tick_is_skipped_while_the_previous_one_runs()
    {
        _store.Set("i", LdValue.Of(1));
        var provider = (LaunchDarklyConfigurationProvider)Build(s => s.AddIntFlag("i")).Providers.Single();
        using var reading = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        _store.OnGet = _ =>
        {
            reading.Release();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        // Called directly: the fake clock never starts a tick while another is running.
        var slowTick = Task.Run(provider.OnTick, TestContext.Current.CancellationToken);
        Assert.True(await reading.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        provider.OnTick();
        release.Set();
        await slowTick;

        Assert.Equal(2, _evaluations.CountFor("i")); // The load and the slow tick only.
    }

    [Fact]
    public void A_store_outage_is_logged_once_and_its_recovery_once()
    {
        _store.Set("i", LdValue.Of(1));
        var config = Build(s => s.AddIntFlag("i"));

        _store.Failing = true;
        for (var tick = 0; tick < 3; tick++)
        {
            _time.Advance(Interval);
        }

        Assert.Equal("1", config["i"]);
        Assert.Equal(1, CountLogs(LogLevel.Warning, "'i' could not be evaluated"));

        _store.Failing = false;
        _time.Advance(Interval);
        _time.Advance(Interval);
        Assert.Equal(1, CountLogs(LogLevel.Information, "'i' is being applied again"));

        // A later outage is reported again.
        _store.Failing = true;
        _time.Advance(Interval);
        Assert.Equal(2, CountLogs(LogLevel.Warning, "'i' could not be evaluated"));
    }

    [Fact]
    public void A_rejected_value_is_logged_once_until_it_changes()
    {
        _store.Set("i", LdValue.Of(1));
        _store.Set("limits", LdValue.Parse("""{"Limit":10}"""));
        var config = Build(s => s
            .AddIntFlag("i", validate: v => v < 10 ? null : $"{v} is too large.")
            .AddJsonFlag<Limits>("limits", validate: l => l.Limit < 100 ? null : "Limit is too large."));

        _store.Set("i", LdValue.Of(50));
        _store.Set("limits", LdValue.Parse("""{"Limit":500}"""));
        _time.Advance(Interval);
        _time.Advance(Interval);
        Assert.Equal(1, CountLogs(LogLevel.Error, "50 is too large."));
        Assert.Equal(1, CountLogs(LogLevel.Error, "Limit is too large."));

        // A different problem is reported straight away.
        _store.Set("i", LdValue.Of(60));
        _time.Advance(Interval);
        Assert.Equal(1, CountLogs(LogLevel.Error, "60 is too large."));
        Assert.Equal("1", config["i"]);
        Assert.Equal("10", config["limits:Limit"]);
    }

    [Fact]
    public void Adoption_problems_are_logged_once()
    {
        _store.Set("config-Bad", LdValue.Of(1));
        _store.Set("config-Empty____Segment", LdValue.Of(1));
        Build(s => s.AdoptFlags("config-", filter: key => key == "config-Bad"
            ? throw new InvalidOperationException("Filter failed.")
            : true));

        _time.Advance(Interval);
        _time.Advance(Interval);

        Assert.Equal(1, CountLogs(LogLevel.Error, "'config-Bad'"));
        Assert.Equal(1, CountLogs(LogLevel.Warning, "'config-Empty____Segment'"));
    }

    [Fact]
    public async Task A_client_with_change_events_logs_that_the_interval_is_not_needed()
    {
        using var env = new TestEnvironment();
        env.Set("s", LdValue.Of("a"));
        var config = env.Build(s => s.RefreshEvery(Interval, _time).AddStringFlag("s"));
        var reloads = CountReloads(config);

        env.Set("s", LdValue.Of("b"));
        await Wait.ForValue(config, "s", "b");
        env.Set("s", LdValue.Of("c"));
        await Wait.ForValue(config, "s", "c");
        _time.Advance(Interval);

        Assert.Equal(2, reloads()); // One per change; the tick finds nothing new.
        Assert.Single(env.Logs.GetSnapshot(), r => r.Level == LogLevel.Warning
            && r.Message.Contains("only useful in daemon mode", StringComparison.Ordinal));
    }

    [Fact]
    public void A_rebuilt_provider_replaces_the_old_timer()
    {
        _store.Set("i", LdValue.Of(1));
        using var manager = new ConfigurationManager();
        manager.AddLaunchDarkly(_client, s => s.RefreshEvery(Interval, _time).AddIntFlag("i"),
            loggerFactory: _loggerFactory);

        // Adding a source rebuilds every provider and disposes the old ones.
        manager.AddInMemoryCollection([]);
        var loads = _evaluations.CountFor("i");

        _store.Set("i", LdValue.Of(2));
        _time.Advance(Interval);

        Assert.Equal("2", manager["i"]);
        Assert.Equal(loads + 1, _evaluations.CountFor("i"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    [InlineData(999)]
    public void Intervals_under_one_second_are_rejected(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Build(s => s.RefreshEvery(TimeSpan.FromMilliseconds(milliseconds))));
    }

    [Fact]
    public void Logs_the_interval_when_started()
    {
        Build(s => s.AddIntFlag("i"));

        Assert.Equal(1, CountLogs(LogLevel.Information, "every 00:00:10"));
    }

    private IConfigurationRoot Build(Action<LaunchDarklyConfigurationSource> configure)
    {
        var root = new ConfigurationBuilder()
            .AddLaunchDarkly(_client, s => configure(s.RefreshEvery(Interval, _time)), loggerFactory: _loggerFactory)
            .Build();
        _disposables.Add((IDisposable)root);
        return root;
    }

    private Func<int> CountReloads(IConfiguration config)
    {
        var reloads = 0;
        _disposables.Add(ChangeToken.OnChange(config.GetReloadToken, () => Interlocked.Increment(ref reloads)));
        return () => Volatile.Read(ref reloads);
    }

    private int CountLogs(LogLevel level, string text) =>
        _logs.GetSnapshot().Count(r => r.Level == level && r.Message.Contains(text, StringComparison.Ordinal));

    private sealed class Limits
    {
        public int Limit { get; set; }
    }
}
