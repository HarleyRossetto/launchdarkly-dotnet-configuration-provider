global using LaunchDarkly.Sdk;
global using LaunchDarkly.Sdk.Server;
global using LaunchDarkly.Sdk.Server.Integrations;
global using Microsoft.Extensions.Configuration;
global using Xunit;
global using ConfigurationBuilder = Microsoft.Extensions.Configuration.ConfigurationBuilder;
global using LdConfiguration = LaunchDarkly.Sdk.Server.Configuration;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using LaunchDarkly.Sdk.Server.Hooks;
using LaunchDarkly.Sdk.Server.Subsystems;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Primitives;
using static LaunchDarkly.Sdk.Server.Subsystems.DataStoreTypes;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

/// <summary>A real client fed by in-memory flags, optionally held back from initialising.</summary>
internal sealed class TestEnvironment : IDisposable
{
    private readonly TestDataSource _source;
    private readonly List<IDisposable> _roots = [];

    public TestEnvironment(bool ready = true)
    {
        _source = new TestDataSource(Flags);
        if (ready)
        {
            _source.Release();
        }

        Client = new LdClient(LdConfiguration.Builder("test-key")
            .DataSource(_source)
            .Events(Components.NoEvents)
            .Hooks(Components.Hooks([Evaluations]))
            .Logging(Components.NoLogging)
            .StartWaitTime(ready ? TimeSpan.FromSeconds(5) : TimeSpan.Zero)
            .Build());
        LoggerFactory = new LoggerFactory([new FakeLoggerProvider(Logs)]);
    }

    public TestData Flags { get; } = TestData.DataSource();

    public LdClient Client { get; }

    public EvaluationRecorder Evaluations { get; } = new();

    public FakeLogCollector Logs { get; } = new();

    public ILoggerFactory LoggerFactory { get; }

    public void Set(string key, LdValue value) =>
        Flags.Update(Flags.Flag(key).Variations(value).ValueForAll(value));

    public void SetJson(string key, string json) => Set(key, LdValue.Parse(json));

    public void SetOffWithoutVariation(string key) => _source.Upsert(key, $$"""
        {"key":"{{key}}","version":1000,"on":false,"variations":["unused"],"salt":""}
        """);

    public void Delete(string key) => _source.Upsert(key, null);

    public void Connect() => _source.Release();

    public IConfigurationRoot Build(
        Action<LaunchDarklyConfigurationSource> configure, ContextBuilder? context = null, string? baseJson = null)
    {
        var builder = new ConfigurationBuilder();
        if (baseJson is not null)
        {
            builder.AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(baseJson)));
        }

        var root = builder.AddLaunchDarkly(Client, configure, context, LoggerFactory).Build();
        _roots.Add((IDisposable)root);
        return root;
    }

    public bool Logged(LogLevel level, string text) =>
        Logs.GetSnapshot().Any(r => r.Level == level && r.Message.Contains(text, StringComparison.Ordinal));

    public void Dispose()
    {
        _roots.ForEach(static root => root.Dispose());
        Client.Dispose();
        LoggerFactory.Dispose();
    }
}

internal sealed class EvaluationRecorder() : Hook("recorder")
{
    private readonly ConcurrentQueue<(string FlagKey, Context Context)> _items = new();

    public IReadOnlyList<(string FlagKey, Context Context)> Items => [.. _items];

    public Context ContextFor(string flagKey) => Items.Last(item => item.FlagKey == flagKey).Context;

    public int CountFor(string flagKey) => Items.Count(item => item.FlagKey == flagKey);

    public override ImmutableDictionary<string, object> BeforeEvaluation(
        EvaluationSeriesContext context, ImmutableDictionary<string, object> data)
    {
        _items.Enqueue((context.FlagKey, context.Context));
        return data;
    }
}

internal sealed class TestDataSource(TestData flags) : IComponentConfigurer<IDataSource>
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDataSourceUpdates? _updates;

    public void Release() => _released.TrySetResult();

    public void Upsert(string key, string? json)
    {
        var item = json is null
            ? DataStoreTypes.ItemDescriptor.Deleted(1000)
            : DataModel.Features.Deserialize(json);
        _updates!.Upsert(DataModel.Features, key, item);
    }

    public IDataSource Build(LdClientContext context)
    {
        _updates = context.DataSourceUpdates;
        return new Gated(flags.Build(context), _released.Task);
    }

    private sealed class Gated(IDataSource inner, Task released) : IDataSource
    {
        private volatile bool _started;

        public bool Initialized => _started && inner.Initialized;

        public async Task<bool> Start()
        {
            await released;
            var result = await inner.Start();
            _started = true;
            return result;
        }

        public void Dispose() => inner.Dispose();
    }
}

internal static class Wait
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Waits for a configuration key to hold a value, waking on reload notifications.</summary>
    public static Task ForValue(IConfiguration configuration, string key, string? expected) =>
        For(configuration, () => configuration[key] == expected);

    public static async Task For(IConfiguration configuration, Func<bool> condition)
    {
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (condition())
            {
                met.TrySetResult();
            }
        }

        using var registration = ChangeToken.OnChange(configuration.GetReloadToken, Check);
        Check();
        await met.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    /// <summary>Waits for something that raises no reload, such as a log entry.</summary>
    public static async Task Until(Func<bool> condition)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await timer.WaitForNextTickAsync(timeout.Token);
        }
    }
}

/// <summary>An in-memory persistent store that can be made to fail, like a store during an outage.</summary>
internal sealed class FlakyPersistentStore : IPersistentDataStore, IComponentConfigurer<IPersistentDataStore>
{
    private readonly ConcurrentDictionary<string, SerializedItemDescriptor> _flags = new();
    private int _version;

    public volatile bool Failing;

    /// <summary>Called with the key of every flag read, before it is read.</summary>
    public Action<string>? OnGet;

    public void Set(string key, LdValue value) => Put(key, $$$"""
        {"key":"{{{key}}}","version":{{{Interlocked.Increment(ref _version)}}},"on":true,"salt":"",
         "variations":[{{{value.ToJsonString()}}}],"fallthrough":{"variation":0}}
        """);

    /// <summary>Stores a flag whose fallthrough names a variation that does not exist.</summary>
    public void SetMalformed(string key) => Put(key, $$$"""
        {"key":"{{{key}}}","version":{{{Interlocked.Increment(ref _version)}}},"on":true,"salt":"",
         "variations":[1],"fallthrough":{"variation":5}}
        """);

    public void Delete(string key) =>
        _flags[key] = new SerializedItemDescriptor(Interlocked.Increment(ref _version), true, null);

    private void Put(string key, string json) =>
        _flags[key] = new SerializedItemDescriptor(_version, false, json);

    public IPersistentDataStore Build(LdClientContext context) => this;

    public void Init(FullDataSet<SerializedItemDescriptor> allData) => ThrowIfFailing();

    public SerializedItemDescriptor? Get(DataKind kind, string key)
    {
        if (kind == DataModel.Features)
        {
            OnGet?.Invoke(key);
        }

        ThrowIfFailing();
        return kind == DataModel.Features && _flags.TryGetValue(key, out var item) ? item : null;
    }

    public KeyedItems<SerializedItemDescriptor> GetAll(DataKind kind)
    {
        ThrowIfFailing();
        return new KeyedItems<SerializedItemDescriptor>(kind == DataModel.Features
            ? _flags.Select(static pair => new KeyValuePair<string, SerializedItemDescriptor>(pair.Key, pair.Value))
            : []);
    }

    public bool Upsert(DataKind kind, string key, SerializedItemDescriptor item) => throw new NotSupportedException();

    public bool Initialized()
    {
        ThrowIfFailing();
        return true;
    }

    public bool IsStoreAvailable() => !Failing;

    public void Dispose()
    {
    }

    private void ThrowIfFailing()
    {
        if (Failing)
        {
            throw new IOException("The store is unavailable.");
        }
    }
}
