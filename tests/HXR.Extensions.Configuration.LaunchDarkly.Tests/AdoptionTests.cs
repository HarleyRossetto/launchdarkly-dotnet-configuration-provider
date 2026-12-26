using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class AdoptionTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public void Matching_flags_of_every_type_are_mapped()
    {
        _env.Set("config-Greeting", LdValue.Of("hi"));
        _env.Set("config-Payments__Enabled", LdValue.Of(true));
        _env.Set("config-Payments__Retry__Count", LdValue.Of(3));
        _env.Set("config-Rate", LdValue.Of(0.25));
        _env.SetJson("config-Shop", """{"Name":"Corner","Tags":["a"]}""");
        _env.Set("Config-CaseDiffers", LdValue.Of("no"));
        _env.Set("other", LdValue.Of("no"));

        var config = _env.Build(static s => s.AdoptFlags("config-"));

        Assert.Equal(
            ["Greeting=hi", "Payments:Enabled=True", "Payments:Retry:Count=3", "Rate=0.25", "Shop:Name=Corner", "Shop:Tags:0=a"],
            config.AsEnumerable().Where(static p => p.Value is not null).Select(static p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal));
        Assert.True(_env.Logged(LogLevel.Information, "'config-Greeting'"));
    }

    [Theory]
    [InlineData("config-")]
    [InlineData("config-A____B")]
    [InlineData("config-__A")]
    public void Keys_with_empty_segments_are_skipped_with_a_warning(string flagKey)
    {
        _env.Set(flagKey, LdValue.Of(1));
        Assert.Empty(_env.Build(static s => s.AdoptFlags("config-")).AsEnumerable());
        Assert.True(_env.Logged(LogLevel.Warning, $"'{flagKey}'"));
    }

    [Fact]
    public void Section_separator_filter_and_context_are_honoured()
    {
        _env.Set("cfg.A.B", LdValue.Of(1));
        _env.Set("cfg.Blocked", LdValue.Of(2));

        var config = _env.Build(static s => s.AdoptFlags(
            "cfg.", Context.Builder("adopter"), "Remote", ".", static key => key != "cfg.Blocked"));

        Assert.Equal("1", config["Remote:A:B"]);
        Assert.Null(config["Remote:Blocked"]);
        Assert.Equal("adopter", _env.Evaluations.ContextFor("cfg.A.B").Key);
        Assert.Equal(0, _env.Evaluations.CountFor("cfg.Blocked"));
    }

    [Fact]
    public void Throwing_filter_only_skips_the_flag()
    {
        _env.Set("config-Bad", LdValue.Of(1));
        _env.Set("config-Good", LdValue.Of(2));

        var config = _env.Build(static s => s.AdoptFlags(
            "config-", filter: static key => key == "config-Good" ? true : throw new InvalidOperationException()));

        Assert.Equal(["Good"], config.AsEnumerable().Select(static p => p.Key));
        Assert.True(_env.Logged(LogLevel.Error, "'config-Bad'"));
    }

    [Fact]
    public void Explicit_registrations_win_regardless_of_order()
    {
        _env.Set("config-Typed", LdValue.Of(1));
        _env.Set("config-Shared", LdValue.Of("adopted"));
        _env.Set("mine", LdValue.Of("explicit"));

        var config = _env.Build(static s => s
            .AddStringFlag("mine", configKey: "Shared")
            .AddIntFlag("config-Typed", configKey: "Elsewhere")
            .AdoptFlags("config-"));

        Assert.Equal("explicit", config["Shared"]);
        Assert.Equal("1", config["Elsewhere"]);
        Assert.Null(config["Typed"]);
        Assert.Equal(1, _env.Evaluations.CountFor("config-Typed"));
    }

    [Fact]
    public void Collisions_between_adopted_flags_are_deterministic()
    {
        _env.Set("config-key", LdValue.Of("lower"));
        _env.Set("config-KEY", LdValue.Of("upper"));

        Assert.Equal("lower", _env.Build(static s => s.AdoptFlags("config-"))["Key"]);
        Assert.True(_env.Logged(LogLevel.Warning, "more than one flag"));
    }

    [Fact]
    public async Task Flags_created_changed_and_deleted_at_runtime_are_followed()
    {
        var config = _env.Build(static s => s.AdoptFlags("config-"));
        Assert.Null(config["New"]);

        _env.Set("config-New", LdValue.Of("one"));
        await Wait.ForValue(config, "New", "one");
        _env.Set("config-New", LdValue.Of("two"));
        await Wait.ForValue(config, "New", "two");
        _env.Delete("config-New");
        await Wait.ForValue(config, "New", null);
    }

    [Fact]
    public async Task Flag_with_no_variation_is_removed()
    {
        _env.Set("config-A", LdValue.Of("one"));
        var config = _env.Build(static s => s.AdoptFlags("config-"));

        _env.SetOffWithoutVariation("config-A");

        await Wait.ForValue(config, "A", null);
    }

    [Fact]
    public void Adopted_flags_are_evaluated_individually_so_usage_is_recorded()
    {
        _env.Set("config-A", LdValue.Of(1));
        _env.Build(static s => s.AdoptFlags("config-"));
        Assert.Equal(1, _env.Evaluations.CountFor("config-A"));
    }

    [Fact]
    public void Nothing_is_adopted_unless_requested()
    {
        _env.Set("config-A", LdValue.Of(1));
        Assert.Empty(_env.Build(s => s.AddStringFlag("x")).AsEnumerable());
        Assert.Throws<ArgumentException>(() => _env.Build(s => s.AdoptFlags("")));
    }
}
