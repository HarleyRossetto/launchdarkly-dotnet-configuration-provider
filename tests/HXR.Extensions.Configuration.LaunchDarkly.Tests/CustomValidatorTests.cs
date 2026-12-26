using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class CustomValidatorTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    private static string? BurstAtLeastLimit(Limits value) =>
        value.Burst >= value.Limit ? null : "Burst must be at least Limit.";

    private static string? IntInRange(int value) => value is >= 1 and <= 10 ? null : $"{value} is outside 1-10.";

    [Fact]
    public async Task Json_rejection_keeps_previous_values_without_reloading()
    {
        _env.SetJson("limits", """{"limit":5,"burst":10}""");
        var config = _env.Build(s => s.AddJsonFlag<Limits>("limits", validate: BurstAtLeastLimit));
        Assert.Equal("10", config["limits:Burst"]);
        var token = config.GetReloadToken();

        _env.SetJson("limits", """{"limit":5,"burst":1}""");
        await Wait.Until(() => _env.Logged(LogLevel.Error, "Burst must be at least Limit."));
        Reload(config);

        Assert.False(token.HasChanged);
        Assert.Equal("10", config["limits:Burst"]);
    }

    [Fact]
    public void Json_rejection_on_first_load_leaves_other_sources_in_place()
    {
        _env.SetJson("limits", """{"limit":5,"burst":1}""");
        var config = _env.Build(
            static s => s.AddJsonFlag<Limits>("limits", validate: BurstAtLeastLimit),
            baseJson: """{"limits":{"Limit":2,"Burst":3}}""");

        Assert.Equal("2", config["limits:Limit"]);
        Assert.Equal("3", config["limits:Burst"]);
        Assert.True(_env.Logged(LogLevel.Error, "failed validation"));
    }

    [Theory]
    [InlineData(JsonFlagValidation.Full)]
    [InlineData(JsonFlagValidation.Partial)]
    public void Custom_validator_runs_only_after_annotations_pass(JsonFlagValidation validation)
    {
        var calls = 0;
        _env.SetJson("limits", """{"limit":500,"burst":1000}""");
        var config = _env.Build(s => s.AddJsonFlag<Limits>("limits", validation: validation, validate: v =>
        {
            calls++;
            return BurstAtLeastLimit(v);
        }));

        Assert.Null(config["limits:Limit"]);
        Assert.Equal(0, calls);
        Assert.True(_env.Logged(LogLevel.Error, "Limit:"));
    }

    [Theory]
    [InlineData(JsonFlagValidation.Full, null)]
    [InlineData(JsonFlagValidation.Partial, null)]
    [InlineData(JsonFlagValidation.None, "1")]
    public void Custom_validator_combines_with_each_mode(JsonFlagValidation validation, string? expected)
    {
        // Burst is out of range for the annotations but satisfies the custom rule.
        _env.SetJson("limits", """{"limit":1,"burst":1000}""");
        Assert.Equal(expected, _env.Build(s => s.AddJsonFlag<Limits>(
            "limits", validation: validation, validate: BurstAtLeastLimit))["limits:Limit"]);

        // Satisfies the annotations but not the custom rule: rejected in every mode.
        _env.SetJson("other", """{"limit":5,"burst":1}""");
        Assert.Null(_env.Build(s => s.AddJsonFlag<Limits>(
            "other", validation: validation, validate: BurstAtLeastLimit))["other:Limit"]);
    }

    [Theory]
    [InlineData("skip", "5")]
    [InlineData("success", "5")]
    [InlineData("fail", null)]
    public void Options_validator_results_are_respected(string outcome, string? expected)
    {
        var validator = new RecordingValidator(outcome);
        _env.SetJson("limits", """{"limit":5,"burst":10}""");

        var config = _env.Build(s => s.AddJsonFlag("limits", validator));

        Assert.Equal(expected, config["limits:Limit"]);
        Assert.Equal([null], validator.Names);
        Assert.Equal(outcome == "fail", _env.Logged(LogLevel.Error, "Rejected by the options validator."));
    }

    [Fact]
    public void Options_validator_class_is_shared_with_the_options_system()
    {
        _env.SetJson("limits", """{"limit":5,"burst":10}""");
        using var manager = new ConfigurationManager();
        manager.AddLaunchDarkly(
            _env.Client, static s => s.AddJsonFlag("limits", new LimitsValidator()), loggerFactory: _env.LoggerFactory);
        var services = new ServiceCollection();
        services.AddLaunchDarklyOptions<Limits>(manager);
        services.AddSingleton<IValidateOptions<Limits>, LimitsValidator>();
        using var provider = services.BuildServiceProvider();

        Assert.Equal(10, provider.GetRequiredService<IOptions<Limits>>().Value.Burst);
    }

    [Fact]
    public void Null_options_validator_is_rejected() =>
        Assert.Throws<ArgumentNullException>(() =>
            _env.Build(s => s.AddJsonFlag("limits", (IValidateOptions<Limits>)null!)));

    [Fact]
    public void Throwing_json_validator_is_a_rejection()
    {
        _env.SetJson("limits", """{"limit":5,"burst":10}""");
        var config = _env.Build(static s => s.AddJsonFlag<Limits>(
            "limits", validate: static _ => throw new InvalidOperationException("boom")));

        Assert.Null(config["limits:Limit"]);
        Assert.True(_env.Logged(LogLevel.Error, "The validator for flag 'limits' failed"));
        Assert.False(_env.Logged(LogLevel.Error, "could not be read"));
    }

    [Fact]
    public async Task Primitive_rejection_keeps_previous_value_without_reloading()
    {
        _env.Set("i", LdValue.Of(5));
        var config = _env.Build(s => s.AddIntFlag("i", defaultValue: 1, validate: IntInRange));
        Assert.Equal("5", config["i"]);
        var token = config.GetReloadToken();

        _env.Set("i", LdValue.Of(50));
        await Wait.Until(() => _env.Logged(LogLevel.Error, "50 is outside 1-10."));
        Reload(config);

        Assert.False(token.HasChanged);
        Assert.Equal("5", config["i"]);

        _env.Set("i", LdValue.Of(7));
        await Wait.ForValue(config, "i", "7");
    }

    [Fact]
    public void Primitive_rejection_on_first_load_uses_the_default_or_omits()
    {
        _env.Set("i", LdValue.Of(50));
        _env.Set("j", LdValue.Of(50));

        var config = _env.Build(static s => s
            .AddIntFlag("i", defaultValue: 3, validate: IntInRange)
            .AddIntFlag("j", validate: IntInRange));

        Assert.Equal("3", config["i"]);
        Assert.Null(config["j"]);
    }

    [Fact]
    public void Double_and_string_validators_receive_typed_values()
    {
        double? seenDouble = null;
        string? seenString = null;
        _env.Set("d", LdValue.Of(2.5));
        _env.Set("s", LdValue.Of("hello"));

        var config = _env.Build(s => s
            .AddDoubleFlag("d", validate: v => { seenDouble = v; return null; })
            .AddStringFlag("s", validate: v => { seenString = v; return v.Length > 3 ? "Too long." : null; }));

        Assert.Equal(2.5, seenDouble);
        Assert.Equal("hello", seenString);
        Assert.Equal("2.5", config["d"]);
        Assert.Null(config["s"]);
        Assert.True(_env.Logged(LogLevel.Error, "Too long."));
    }

    [Fact]
    public void Throwing_primitive_validator_is_a_rejection()
    {
        _env.Set("i", LdValue.Of(5));
        var config = _env.Build(static s => s.AddIntFlag(
            "i", defaultValue: 1, validate: static _ => throw new InvalidOperationException("boom")));

        Assert.Equal("1", config["i"]);
        Assert.True(_env.Logged(LogLevel.Error, "The validator for flag 'i' failed"));
    }

    [Fact]
    public void Wrong_type_still_uses_the_default_without_calling_the_validator()
    {
        var calls = 0;
        _env.Set("i", LdValue.Of("five"));

        var config = _env.Build(s => s.AddIntFlag("i", defaultValue: 1, validate: _ =>
        {
            calls++;
            return null;
        }));

        Assert.Equal("1", config["i"]);
        Assert.Equal(0, calls);
    }

    private static void Reload(IConfigurationRoot config) =>
        config.Providers.OfType<LaunchDarklyConfigurationProvider>().Single().Load();

    internal sealed class Limits
    {
        [Range(0, 100)]
        public int Limit { get; set; }

        [Range(0, 100)]
        public int Burst { get; set; }
    }

    internal sealed class LimitsValidator : IValidateOptions<Limits>
    {
        public ValidateOptionsResult Validate(string? name, Limits options) =>
            BurstAtLeastLimit(options) is { } error ? ValidateOptionsResult.Fail(error) : ValidateOptionsResult.Success;
    }

    private sealed class RecordingValidator(string outcome) : IValidateOptions<Limits>
    {
        public List<string?> Names { get; } = [];

        public ValidateOptionsResult Validate(string? name, Limits options)
        {
            Names.Add(name);
            return outcome switch
            {
                "skip" => ValidateOptionsResult.Skip,
                "success" => ValidateOptionsResult.Success,
                _ => ValidateOptionsResult.Fail("Rejected by the options validator."),
            };
        }
    }
}
