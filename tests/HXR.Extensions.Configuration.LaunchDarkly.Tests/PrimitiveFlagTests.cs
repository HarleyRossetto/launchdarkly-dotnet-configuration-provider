using System.Globalization;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class PrimitiveFlagTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    [Fact]
    public void Every_type_is_written_to_its_configured_key()
    {
        _env.Set("b", LdValue.Of(true));
        _env.Set("i", LdValue.Of(42));
        _env.Set("d", LdValue.Of(3.14159));
        _env.Set("s", LdValue.Of("hello"));

        var config = _env.Build(static s => s
            .AddBoolFlag("b", configKey: "Feature:B")
            .AddIntFlag("i", configKey: "Settings:I")
            .AddDoubleFlag("d", configKey: "Settings:D")
            .AddStringFlag("s"));

        Assert.True(config.GetValue<bool>("Feature:B"));
        Assert.Equal(42, config.GetValue<int>("Settings:I"));
        Assert.Equal(3.14159, config.GetValue<double>("Settings:D"));
        Assert.Equal("hello", config["s"]);
    }

    [Theory]
    [InlineData(3.14159, "3.14159")]
    [InlineData(0.1 + 0.2, "0.30000000000000004")]
    [InlineData(5.0, "5")]
    [InlineData(1e15, "1000000000000000")]
    [InlineData(double.MaxValue, "1.7976931348623157E+308")]
    public void Doubles_are_precise_and_culture_invariant(double value, string expected)
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            _env.Set("d", LdValue.Of(value));
            Assert.Equal(expected, _env.Build(static s => s.AddDoubleFlag("d"))["d"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Missing_flags_use_explicit_defaults()
    {
        var config = _env.Build(static s => s
            .AddBoolFlag("b", defaultValue: false)
            .AddIntFlag("i", defaultValue: 1337)
            .AddDoubleFlag("d", defaultValue: 0.5)
            .AddStringFlag("s", defaultValue: "fallback"));

        Assert.Equal("False", config["b"]);
        Assert.Equal("1337", config["i"]);
        Assert.Equal("0.5", config["d"]);
        Assert.Equal("fallback", config["s"]);
    }

    [Fact]
    public void Missing_flags_without_defaults_leave_lower_providers_and_poco_defaults_alone()
    {
        var config = _env.Build(
            static s => s.AddIntFlag("a", configKey: "Limits:FromJson").AddIntFlag("b", configKey: "Limits:FromPoco"),
            baseJson: """{"Limits":{"FromJson":5}}""");

        var limits = config.GetSection("Limits").Get<Limits>()!;
        Assert.Equal(5, limits.FromJson);
        Assert.Equal(99, limits.FromPoco);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("1.5")]
    [InlineData("3000000000")]
    [InlineData("null")]
    public void Unsuitable_int_values_fall_back_and_are_logged(string json)
    {
        _env.SetJson("i", json);

        var config = _env.Build(static s => s.AddIntFlag("i", defaultValue: 7).AddIntFlag("i", configKey: "omitted"));

        Assert.Equal("7", config["i"]);
        Assert.DoesNotContain(config.AsEnumerable(), static pair => pair.Key == "omitted");
        Assert.True(_env.Logged(LogLevel.Error, "'i'"));
    }

    [Fact]
    public void Wrong_type_is_rejected_even_without_a_default()
    {
        _env.Set("s", LdValue.Of(true));
        Assert.Empty(_env.Build(static s => s.AddStringFlag("s")).AsEnumerable());
    }

    [Fact]
    public void Off_flag_without_a_variation_uses_the_default()
    {
        _env.SetOffWithoutVariation("s");
        Assert.Equal("fallback", _env.Build(static s => s.AddStringFlag("s", defaultValue: "fallback"))["s"]);
    }

    [Fact]
    public void Unready_client_uses_defaults_and_warns()
    {
        using var env = new TestEnvironment(ready: false);

        var config = env.Build(static s => s.AddIntFlag("i", defaultValue: 7).AddIntFlag("j"));

        Assert.Equal("7", config["i"]);
        Assert.Single(config.AsEnumerable());
        Assert.True(env.Logged(LogLevel.Warning, "could not be evaluated"));
    }

    [Fact]
    public void Later_registration_wins_a_shared_key_with_a_warning()
    {
        _env.Set("a", LdValue.Of("first"));
        _env.Set("b", LdValue.Of("second"));

        var config = _env.Build(static s => s.AddStringFlag("a", configKey: "Key").AddStringFlag("b", configKey: "KEY"));

        Assert.Equal("second", config["Key"]);
        Assert.True(_env.Logged(LogLevel.Warning, "more than one flag"));
    }

    [Fact]
    public void Invalid_arguments_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => _env.Build(s => s.AddBoolFlag(" ")));
        Assert.Throws<ArgumentException>(() => _env.Build(s => s.AddBoolFlag("a", configKey: "")));
        Assert.Throws<ArgumentNullException>(() => new ConfigurationBuilder().AddLaunchDarkly(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new ConfigurationBuilder().AddLaunchDarkly(_env.Client, null!));
    }

    private sealed class Limits
    {
        public int FromJson { get; set; }

        public int FromPoco { get; set; } = 99;
    }
}
