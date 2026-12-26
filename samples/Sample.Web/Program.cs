using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server;
using LaunchDarkly.Sdk.Server.Integrations;
using Microsoft.Extensions.Options;
using LdConfiguration = LaunchDarkly.Sdk.Server.Configuration;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("LaunchDarkly").Get<LaunchDarklySettings>() ?? new();

// Added to the start of every flag key, so that several runs can share a LaunchDarkly project.
var prefix = builder.Configuration["Sample:FlagPrefix"] ?? "";

// Used only when no SDK key is configured, so the sample runs without a LaunchDarkly account.
var inMemoryFlags = string.IsNullOrEmpty(settings.SdkKey) ? CreateInMemoryFlags() : null;

using var client = new LdClient(inMemoryFlags is null ? Connect(settings) : InMemory(inMemoryFlags));
using var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole());

builder.Configuration.AddLaunchDarkly(
    client,
    source => source
        .AddJsonFlag<CheckoutOptions>(prefix + "checkout-options", sectionPrefix: "Checkout")
        .AddBoolFlag(prefix + "enable-express", configKey: "Checkout:Express", defaultValue: false)
        .AdoptFlags(prefix + "config-", filter: key => key.StartsWith(prefix + "config-Banner", StringComparison.Ordinal)),
    Context.Builder(ContextKind.Of("service"), "sample-web"),
    loggerFactory);

builder.Services.AddLaunchDarklyOptions<CheckoutOptions>(builder.Configuration);

var app = builder.Build();

var changes = 0;
using var subscription = app.Services.GetRequiredService<IOptionsMonitor<CheckoutOptions>>()
    .OnChange(_ => Interlocked.Increment(ref changes));

app.MapGet("/health", () => Results.Ok());

app.MapGet("/", (IOptionsMonitor<CheckoutOptions> checkout, IConfiguration configuration) => new
{
    Checkout = checkout.CurrentValue,
    Banner = configuration.GetSection("Banner").Get<Dictionary<string, string>>() ?? [],
    Unapproved = configuration["Unapproved:Setting"], // The adoption filter keeps this empty.
    Changes = Volatile.Read(ref changes),
});

if (inMemoryFlags is not null)
{
    // Stands in for editing a flag in the LaunchDarkly UI.
    app.MapPut("/flags/{key}", (string key, JsonElement value) =>
    {
        SetFlag(inMemoryFlags, key, value.GetRawText());
        return Results.NoContent();
    });
}

app.Run();

static LdConfiguration Connect(LaunchDarklySettings settings)
{
    var configuration = LdConfiguration.Builder(settings.SdkKey)
        .StartWaitTime(TimeSpan.FromSeconds(settings.StartWaitSeconds));
    if (settings.RelayUri is not null)
    {
        configuration.ServiceEndpoints(Components.ServiceEndpoints().RelayProxy(settings.RelayUri));
    }

    if (!settings.SendEvents)
    {
        configuration.Events(Components.NoEvents);
    }

    return configuration.Build();
}

static LdConfiguration InMemory(TestData flags) => LdConfiguration.Builder("sample")
    .DataSource(flags)
    .Events(Components.NoEvents)
    .Logging(Components.NoLogging)
    .Build();

TestData CreateInMemoryFlags()
{
    var flags = TestData.DataSource();
    SetFlag(flags, prefix + "checkout-options", """{"title":"Checkout","maxItems":10}""");
    SetFlag(flags, prefix + "enable-express", "false");
    SetFlag(flags, prefix + "config-Banner__Text", "\"Welcome\"");
    return flags;
}

static void SetFlag(TestData flags, string key, string json)
{
    var value = LdValue.Parse(json);
    flags.Update(flags.Flag(key).Variations(value).ValueForAll(value));
}

internal sealed class LaunchDarklySettings
{
    /// <summary>Uses in-memory flags when empty.</summary>
    public string? SdkKey { get; set; }

    /// <summary>Connects through a Relay Proxy instead of directly to LaunchDarkly.</summary>
    public Uri? RelayUri { get; set; }

    public bool SendEvents { get; set; } = true;

    public double StartWaitSeconds { get; set; } = 5;
}

internal sealed class CheckoutOptions
{
    [Required]
    public string Title { get; set; } = "";

    [Range(1, 100)]
    public int MaxItems { get; set; } = 1;

    public bool Express { get; set; }
}
