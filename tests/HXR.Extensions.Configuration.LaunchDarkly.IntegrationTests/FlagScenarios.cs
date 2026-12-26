namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Behaviour that must hold however the sample reaches its flags.</summary>
public abstract class FlagScenarios<TFixture>(TFixture fixture) : IClassFixture<TFixture>, IAsyncLifetime
    where TFixture : SampleFixture
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected TFixture Fixture => fixture;

    protected SampleApplication App => fixture.Application;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(fixture.SkipReason is not null, fixture.SkipReason ?? "");
        await Baseline.ApplyAsync(fixture.Flags, Token);
        await App.WaitForAsync(Baseline.Matches, Token);
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Changing_a_json_flag_updates_options_without_a_restart()
    {
        var before = await App.ReadAsync(Token);

        await fixture.Flags.SetAsync("checkout-options", Baseline.Checkout("Sale", 50), Token);

        var after = await App.WaitForAsync(state => state.Checkout.Title == "Sale", Token);
        Assert.Equal(new CheckoutState("Sale", 50, true), after.Checkout);
        Assert.True(after.Changes > before.Changes);
    }

    [Fact]
    public async Task An_invalid_value_is_rejected_until_a_valid_one_arrives()
    {
        const string rejection = "failed validation";
        var before = await App.ReadAsync(Token);
        var rejections = App.CountLogs(rejection);

        await fixture.Flags.SetAsync("checkout-options", Baseline.Checkout("Broken", 5000), Token);
        await App.WaitForLogAsync(rejection, moreThan: rejections, Token);

        var rejected = await App.ReadAsync(Token);
        Assert.Equal(before.Checkout, rejected.Checkout);
        Assert.Equal(before.Changes, rejected.Changes);

        await fixture.Flags.SetAsync("checkout-options", Baseline.Checkout("Fixed", 20), Token);
        await App.WaitForAsync(state => state.Checkout is { Title: "Fixed", MaxItems: 20 }, Token);
    }

    [Fact]
    public async Task An_adopted_flag_can_be_created_changed_and_deleted_while_running()
    {
        // A new name each time, because LaunchDarkly treats a reused key as the same flag.
        var name = $"Extra{Guid.NewGuid():N}";
        var key = $"config-Banner__{name}";
        Assert.DoesNotContain(name, (await App.ReadAsync(Token)).Banner);

        await fixture.Flags.SetAsync(key, "one", Token);
        await App.WaitForAsync(state => state.Banner.GetValueOrDefault(name) == "one", Token);

        await fixture.Flags.SetAsync(key, "two", Token);
        await App.WaitForAsync(state => state.Banner.GetValueOrDefault(name) == "two", Token);

        await fixture.Flags.DeleteAsync(key, Token);
        var final = await App.WaitForAsync(state => !state.Banner.ContainsKey(name), Token);
        Assert.Equal("Welcome", final.Banner["Text"]);
    }

    [Fact]
    public async Task A_flag_blocked_by_the_filter_never_reaches_configuration()
    {
        await fixture.Flags.SetAsync("config-Unapproved__Setting", "blocked", Token);

        // A later change that does arrive shows that the blocked flag has been and gone.
        var text = $"After {Guid.NewGuid():N}";
        await fixture.Flags.SetAsync("config-Banner__Text", text, Token);
        var state = await App.WaitForAsync(current => current.Banner["Text"] == text, Token);

        Assert.Null(state.Unapproved);
    }
}

[Trait("Category", "Live")]
public sealed class LiveDirectScenarioTests(LiveDirectFixture fixture) : FlagScenarios<LiveDirectFixture>(fixture);

[Trait("Category", "Live")]
public sealed class LiveRelayScenarioTests(LiveRelayFixture fixture) : FlagScenarios<LiveRelayFixture>(fixture);

[Trait("Category", "Offline")]
public sealed class OfflineScenarioTests(OfflineFixture fixture) : FlagScenarios<OfflineFixture>(fixture)
{
    private OfflineFlagController Flags => (OfflineFlagController)Fixture.Flags;

    [Fact]
    public async Task Several_flags_changed_together_all_arrive()
    {
        Flags.Update(values =>
        {
            values["checkout-options"] = Baseline.Checkout("Together", 33);
            values["enable-express"] = false;
            values["config-Banner__Text"] = "Together";
        });

        await App.WaitForAsync(
            state => state.Checkout == new CheckoutState("Together", 33, false) && state.Banner["Text"] == "Together", Token);
    }

    [Theory]
    [InlineData("sample-web", "Targeted")]
    [InlineData("another-service", "Everyone")]
    public async Task Targeting_uses_the_context_configured_in_the_sample(string serviceKey, string expected)
    {
        const string key = "config-Banner__Audience";
        Flags.Define(key, JsonNode.Parse($$"""
            {
              "on": true,
              "variations": ["Targeted", "Everyone"],
              "rules": [{
                "id": "service-rule",
                "variation": 0,
                "clauses": [{ "contextKind": "service", "attribute": "key", "op": "in", "values": ["{{serviceKey}}"], "negate": false }]
              }],
              "fallthrough": { "variation": 1 },
              "offVariation": 1,
              "salt": ""
            }
            """)!.AsObject());

        await App.WaitForAsync(state => state.Banner.GetValueOrDefault("Audience") == expected, Token);

        Flags.RemoveDefinition(key);
        await App.WaitForAsync(state => !state.Banner.ContainsKey("Audience"), Token);
    }
}
