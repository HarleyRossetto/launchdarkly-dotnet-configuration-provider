using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class ReloadTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Options_monitor_sees_valid_changes_only()
    {
        _env.SetJson("my-options", """{"size":1}""");
        var config = _env.Build(s => s.AddJsonFlag<MyOptions>("my-options"));
        using var services = new ServiceCollection()
            .Configure<MyOptions>(config.GetSection("my-options"))
            .BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<MyOptions>>();
        var seen = new List<int>();
        var changed = new SemaphoreSlim(0);
        using var subscription = monitor.OnChange(options =>
        {
            lock (seen)
            {
                seen.Add(options.Size);
            }

            changed.Release();
        });
        Assert.Equal(1, monitor.CurrentValue.Size);

        _env.SetJson("my-options", """{"size":5000}""");
        await Wait.Until(() => _env.Logged(LogLevel.Error, "failed validation"));
        _env.SetJson("my-options", """{"size":2}""");
        Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(2, monitor.CurrentValue.Size);
        Assert.Equal([2], seen);
    }

    [Fact]
    public async Task Unrelated_and_equivalent_changes_do_not_reload()
    {
        _env.Set("used", LdValue.Of("same"));
        var config = _env.Build(s => s.AddStringFlag("used"));
        var token = config.GetReloadToken();

        _env.Set("unrelated", LdValue.Of(1));
        _env.Set("used", LdValue.Of("same"));
        await Wait.Until(() => _env.Evaluations.CountFor("used") >= 2);
        // The evaluation above happens inside the update; a full reload waits for that update to finish.
        config.Providers.Single().Load();

        Assert.False(token.HasChanged);
        Assert.Equal(0, _env.Evaluations.CountFor("unrelated"));
    }

    [Fact]
    public async Task Values_arrive_when_the_client_connects_late()
    {
        using var env = new TestEnvironment(ready: false);
        env.Set("s", LdValue.Of("live"));
        env.SetJson("my-options", """{"size":3}""");
        env.Set("config-Late", LdValue.Of(true));
        var config = env.Build(s => s
            .AddStringFlag("s", defaultValue: "fallback").AddJsonFlag<MyOptions>("my-options").AdoptFlags("config-"));
        Assert.Equal("fallback", config["s"]);
        Assert.Null(config["my-options:Size"]);

        env.Connect();

        await Wait.For(config, () =>
            config["s"] == "live" && config["my-options:Size"] == "3" && config["Late"] == "True");
    }

    [Fact]
    public async Task Rapid_updates_settle_on_the_latest_value()
    {
        _env.Set("n", LdValue.Of(0));
        var config = _env.Build(s => s.AddIntFlag("n"));

        for (var i = 1; i <= 200; i++)
        {
            _env.Set("n", LdValue.Of(i));
        }

        await Wait.ForValue(config, "n", "200");
        await Wait.Until(() => _env.Evaluations.CountFor("n") >= 201);
        Assert.Equal("200", config["n"]);
    }

    [Fact]
    public async Task Disposed_provider_stops_evaluating_and_leaves_the_client_running()
    {
        _env.Set("s", LdValue.Of("one"));
        var disposed = _env.Build(static s => s.AddStringFlag("s", Context.Builder("disposed")));
        var live = _env.Build(static s => s.AddStringFlag("s", Context.Builder("live")));
        ((IDisposable)disposed).Dispose();

        _env.Set("s", LdValue.Of("two"));
        await Wait.ForValue(live, "s", "two");

        Assert.Equal("one", disposed["s"]);
        Assert.Single(_env.Evaluations.Items, static item => item.Context.Key == "disposed");
        Assert.Equal("two", _env.Client.StringVariation("s", Context.New("x"), ""));
    }

    [Fact]
    public async Task Configuration_manager_rebuilds_keep_working()
    {
        _env.Set("s", LdValue.Of("one"));
        using var manager = new ConfigurationManager();
        ((IConfigurationBuilder)manager).Sources.Clear();
        manager.AddLaunchDarkly(_env.Client, static s => s.AddStringFlag("s"));
        ((IConfigurationBuilder)manager).Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource());
        Assert.Equal("one", manager["s"]);

        _env.Set("s", LdValue.Of("two"));
        await Wait.ForValue(manager, "s", "two");
    }

    [Fact]
    public void Documented_registration_produces_the_expected_keys()
    {
        _env.SetJson("section-name", """{"size":4}""");
        _env.Set("enable-xyz-feature", LdValue.Of(true));

        var config = new ConfigurationManager();
        config.AddLaunchDarkly(
            _env.Client,
            static source => source
                .AddJsonFlag<MyOptions>("section-name")
                .AddBoolFlag("enable-xyz-feature", configKey: "Feature:FeatureXYZ")
                .AddIntFlag("somefeature", configKey: "Settings:SomeConfigValue", defaultValue: 1337)
                .AddStringFlag("stringFlag", Context.Builder(ContextKind.Of("user"), "key"),
                    configKey: "Settings:SomeStringValue", defaultValue: "helloworld"),
            Context.Builder("context-key-here"),
            _env.LoggerFactory);

        Assert.Equal("4", config["section-name:Size"]);
        Assert.Equal("True", config["Feature:FeatureXYZ"]);
        Assert.Equal("1337", config["Settings:SomeConfigValue"]);
        Assert.Equal("helloworld", config["Settings:SomeStringValue"]);
        config.Dispose();
    }

    internal sealed class MyOptions
    {
        [Range(0, 100)]
        public int Size { get; set; }
    }
}
