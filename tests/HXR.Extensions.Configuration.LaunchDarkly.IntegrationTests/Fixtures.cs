using System.Diagnostics;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Starts one application for a test class, or records why it cannot run.</summary>
public abstract class SampleFixture : IAsyncLifetime
{
    private SampleApplication? _application;
    private IFlagController? _flags;

    public string? SkipReason { get; private set; }

    public SampleApplication Application => _application ?? throw new InvalidOperationException("The application is not running.");

    public IFlagController Flags => _flags ?? throw new InvalidOperationException("The application is not running.");

    public async ValueTask InitializeAsync()
    {
        SkipReason = await GetSkipReasonAsync();
        if (SkipReason is not null)
        {
            return;
        }

        try
        {
            _flags = await CreateFlagsAsync(TestContext.Current.CancellationToken);
            await Baseline.ApplyAsync(_flags, TestContext.Current.CancellationToken);
            _application = await StartAsync(TestContext.Current.CancellationToken);
        }
        catch
        {
            // xunit does not dispose a fixture that failed to initialise, which would leave live flags behind.
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_application is not null)
            {
                await _application.DisposeAsync();
            }
        }
        finally
        {
            // Runs even if shutdown fails, because live flags would otherwise be left behind.
            if (_flags is not null)
            {
                await _flags.DisposeAsync();
            }

            GC.SuppressFinalize(this);
        }
    }

    protected abstract Task<string?> GetSkipReasonAsync();

    protected abstract Task<IFlagController> CreateFlagsAsync(CancellationToken cancellationToken);

    protected abstract Task<SampleApplication> StartAsync(CancellationToken cancellationToken);
}

/// <summary>Flags that every test starts from.</summary>
public static class Baseline
{
    public static async Task ApplyAsync(IFlagController flags, CancellationToken cancellationToken)
    {
        await flags.SetAsync("checkout-options", Checkout("Checkout", 10), cancellationToken);
        await flags.SetAsync("enable-express", true, cancellationToken);
        await flags.SetAsync("config-Banner__Text", "Welcome", cancellationToken);
    }

    public static JsonObject Checkout(string title, int maxItems) => new() { ["title"] = title, ["maxItems"] = maxItems };

    public static bool Matches(SampleState state) =>
        state.Checkout == new CheckoutState("Checkout", 10, true) && state.Banner.GetValueOrDefault("Text") == "Welcome";
}

public sealed class OfflineFixture : SampleFixture
{
    protected override Task<string?> GetSkipReasonAsync() => Docker.GetSkipReasonAsync();

    protected override Task<IFlagController> CreateFlagsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IFlagController>(new OfflineFlagController());

    protected override Task<SampleApplication> StartAsync(CancellationToken cancellationToken) =>
        SampleApplication.StartAsync(
            new() { ["Offline:FlagsFile"] = ((OfflineFlagController)Flags).FlagFile }, sdkKey: null, cancellationToken);
}

public abstract class LiveFixture(string mode) : SampleFixture
{
    private static readonly string? SdkKey = Environment.GetEnvironmentVariable("LD_TEST_SDK_KEY");
    private static readonly string? ApiToken = Environment.GetEnvironmentVariable("LD_TEST_API_TOKEN");
    private static readonly string? Project = Environment.GetEnvironmentVariable("LD_TEST_PROJECT");

    protected override Task<string?> GetSkipReasonAsync() => Task.FromResult(
        string.IsNullOrEmpty(SdkKey) || string.IsNullOrEmpty(ApiToken) || string.IsNullOrEmpty(Project)
            ? "Live tests need LD_TEST_SDK_KEY, LD_TEST_API_TOKEN and LD_TEST_PROJECT."
            : null);

    protected override async Task<IFlagController> CreateFlagsAsync(CancellationToken cancellationToken)
    {
        var flags = new LiveFlagController(ApiToken!, Project!);
        await flags.DeleteStaleFlagsAsync(cancellationToken);
        return flags;
    }

    protected override Task<SampleApplication> StartAsync(CancellationToken cancellationToken) =>
        SampleApplication.StartAsync(
            new() { ["LaunchDarkly:Mode"] = mode, ["Sample:FlagPrefix"] = ((LiveFlagController)Flags).Prefix },
            SdkKey,
            cancellationToken);
}

public sealed class LiveDirectFixture() : LiveFixture("Direct");

public sealed class LiveRelayFixture() : LiveFixture("Relay")
{
    protected override async Task<string?> GetSkipReasonAsync() =>
        await base.GetSkipReasonAsync() ?? await Docker.GetSkipReasonAsync();
}

internal static class Docker
{
    private static readonly Lazy<Task<bool>> Available = new(CheckAsync);

    /// <summary>Allows skipping on a developer's machine, but never in CI, where it would hide missing coverage.</summary>
    public static async Task<string?> GetSkipReasonAsync()
    {
        if (await Available.Value)
        {
            return null;
        }

        return string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidOperationException("Docker is required to run the integration tests in CI.")
            : "Docker is not available.";
    }

    private static async Task<bool> CheckAsync()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", ["info", "--format", "{{.ServerVersion}}"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
