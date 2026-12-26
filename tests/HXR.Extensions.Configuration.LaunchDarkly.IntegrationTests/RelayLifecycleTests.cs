namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>What the sample does when relay is late or goes away.</summary>
[Trait("Category", "Offline")]
public sealed class RelayLifecycleTests : IAsyncLifetime
{
    private readonly OfflineFlagController _flags = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var reason = await Docker.GetSkipReasonAsync();
        Assert.SkipWhen(reason is not null, reason ?? "");
        await Baseline.ApplyAsync(_flags, Token);
    }

    public ValueTask DisposeAsync() => _flags.DisposeAsync();

    [Fact]
    public async Task Values_survive_an_outage_and_missed_changes_arrive_afterwards()
    {
        await using var app = await SampleApplication.StartAsync(
            new() { ["Offline:FlagsFile"] = _flags.FlagFile }, sdkKey: null, Token);
        await app.WaitForAsync(Baseline.Matches, Token);

        await app.StopRelayAsync(Token);
        await _flags.SetAsync("checkout-options", Baseline.Checkout("Missed", 25), Token);
        Assert.True(Baseline.Matches(await app.ReadAsync(Token)));

        await app.StartRelayAsync(Token);
        await app.WaitForAsync(state => state.Checkout is { Title: "Missed", MaxItems: 25 }, Token);
    }

    [Fact]
    public async Task Sample_starts_on_defaults_and_catches_up_when_relay_appears()
    {
        await using var app = await SampleApplication.StartAsync(
            new()
            {
                ["Offline:FlagsFile"] = _flags.FlagFile,
                ["Sample:WaitForRelay"] = "false",
                ["Sample:StartWaitSeconds"] = "0",
                ["Relay:ManualStart"] = "true",
            },
            sdkKey: null,
            Token);

        var initial = await app.ReadAsync(Token);
        Assert.Equal(new CheckoutState("", 1, false), initial.Checkout);
        Assert.Empty(initial.Banner);

        await app.StartRelayAsync(Token);
        await app.WaitForAsync(Baseline.Matches, Token);
    }
}
