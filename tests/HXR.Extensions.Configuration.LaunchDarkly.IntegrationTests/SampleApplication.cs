using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>The sample's response, as described in Sample.Web.</summary>
public sealed record SampleState(CheckoutState Checkout, Dictionary<string, string> Banner, string? Unapproved, int Changes);

public sealed record CheckoutState(string Title, int MaxItems, bool Express);

/// <summary>A running copy of the AppHost.</summary>
public sealed class SampleApplication : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(30);

    private readonly DistributedApplication _app;
    private readonly string? _secret;
    private readonly CancellationTokenSource _logCancellation = new();
    private readonly ConcurrentQueue<string> _sampleLogs = new();
    private Task _logReader = Task.CompletedTask;

    private SampleApplication(DistributedApplication app, string? secret)
    {
        _app = app;
        _secret = secret;
    }

    /// <param name="settings">AppHost settings, as listed in its Program.cs.</param>
    /// <param name="sdkKey">A real SDK key, passed without using command-line arguments.</param>
    /// <param name="cancellationToken">Cancels startup.</param>
    public static async Task<SampleApplication> StartAsync(
        Dictionary<string, string> settings, string? sdkKey, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StartTimeout);
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Sample_AppHost>(
            [.. settings.Select(setting => $"--{setting.Key}={setting.Value}")], timeout.Token);
        if (sdkKey is not null)
        {
            builder.Configuration["Parameters:launchdarkly-sdk-key"] = sdkKey;
        }

        // Otherwise every poll of the sample is logged.
        builder.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));

        var app = await builder.BuildAsync(timeout.Token);
        var application = new SampleApplication(app, sdkKey);
        try
        {
            await app.StartAsync(timeout.Token);

            // Logs are stored under an instance name that exists only once the resource has started.
            var started = await app.ResourceNotifications.WaitForResourceAsync(
                "sample",
                resource => resource.Snapshot.State?.Text is { } state
                    && (state == KnownResourceStates.Running || KnownResourceStates.TerminalStates.Contains(state)),
                timeout.Token);
            application._logReader = application.ReadLogsAsync(started.ResourceId);
            await app.ResourceNotifications.WaitForResourceHealthyAsync("sample", timeout.Token);
            return application;
        }
        catch (Exception exception)
        {
            var details = await application.DescribeAsync();
            await application.DisposeAsync();
            throw new InvalidOperationException($"The sample application did not start.{details}", exception);
        }
    }

    public async Task<SampleState> ReadAsync(CancellationToken cancellationToken)
    {
        using var http = _app.CreateHttpClient("sample");
        return (await http.GetFromJsonAsync<SampleState>("/", cancellationToken))!;
    }

    public Task<SampleState> WaitForAsync(Func<SampleState, bool> condition, CancellationToken cancellationToken) =>
        PollAsync(() => ReadAsync(cancellationToken), condition, cancellationToken);

    public int CountLogs(string text) => _sampleLogs.Count(line => line.Contains(text, StringComparison.Ordinal));

    public Task WaitForLogAsync(string text, int moreThan, CancellationToken cancellationToken) =>
        PollAsync(() => Task.FromResult(CountLogs(text)), count => count > moreThan, cancellationToken);

    public Task StopRelayAsync(CancellationToken cancellationToken) =>
        RunCommandAsync(KnownResourceCommands.StopCommand, KnownResourceStates.TerminalStates, cancellationToken);

    public async Task StartRelayAsync(CancellationToken cancellationToken)
    {
        await RunCommandAsync(KnownResourceCommands.StartCommand, [KnownResourceStates.Running], cancellationToken);
        await _app.ResourceNotifications.WaitForResourceHealthyAsync("relay", cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _logCancellation.CancelAsync();
        await _app.DisposeAsync();
        await _logReader;
        _logCancellation.Dispose();
    }

    private async Task RunCommandAsync(string command, IEnumerable<string> states, CancellationToken cancellationToken)
    {
        var result = await _app.Services.GetRequiredService<ResourceCommandService>()
            .ExecuteCommandAsync("relay", command, cancellationToken);
        Assert.True(result.Success, $"Relay command '{command}' failed.");
        await _app.ResourceNotifications.WaitForResourceAsync("relay", states, cancellationToken);
    }

    private async Task<T> PollAsync<T>(Func<Task<T>> read, Func<T, bool> condition, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var current = await read();
            if (condition(current))
            {
                return current;
            }

            if (elapsed.Elapsed > ChangeTimeout)
            {
                throw new TimeoutException(
                    $"The expected change did not arrive. Last seen: {JsonSerializer.Serialize(current)}{await DescribeAsync()}");
            }

            await Task.Delay(25, cancellationToken);
        }
    }

    private async Task ReadLogsAsync(string resourceId)
    {
        try
        {
            await foreach (var batch in _app.Services.GetRequiredService<ResourceLoggerService>()
                .WatchAsync(resourceId).WithCancellation(_logCancellation.Token))
            {
                foreach (var line in batch)
                {
                    _sampleLogs.Enqueue(line.Content);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The application is shutting down.
        }
    }

    /// <summary>Gathers logs and relay status for failure messages, with the SDK key removed.</summary>
    private async Task<string> DescribeAsync()
    {
        var text = $"\n--- sample logs\n{string.Join('\n', _sampleLogs.TakeLast(40))}";
        try
        {
            if (_app.Services.GetRequiredService<DistributedApplicationModel>().Resources.Any(r => r.Name == "relay"))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var http = _app.CreateHttpClient("relay", "http");
                text += $"\n--- relay status\n{await http.GetStringAsync("/status", timeout.Token)}";
            }
        }
        catch (Exception exception)
        {
            // The application may already have stopped. Never let that hide the original failure.
            text += $"\n--- relay status unavailable: {exception.Message}";
        }

        return string.IsNullOrEmpty(_secret) ? text : text.Replace(_secret, "(redacted)", StringComparison.Ordinal);
    }
}
