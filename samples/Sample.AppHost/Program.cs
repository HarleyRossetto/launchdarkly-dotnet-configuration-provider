using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sample.AppHost;

// Settings, for example: dotnet run -- --LaunchDarkly:Mode=Direct
//   LaunchDarkly:Mode      Offline (default), Relay or Direct
//   Offline:FlagsFile      Flag file to serve in Offline mode; defaults to flags.json
//   Offline:ArchivePath    An offline archive downloaded from LaunchDarkly, used instead of a flag file
//   Sample:FlagPrefix      Text added to the start of every flag key the sample reads
//   Sample:WaitForRelay    Whether the sample waits for relay before starting; defaults to true
//   Relay:ManualStart      Leaves relay stopped until it is started from the dashboard; defaults to false
var builder = DistributedApplication.CreateBuilder(args);
var configuration = builder.Configuration;
var mode = configuration.GetValue("LaunchDarkly:Mode", LaunchDarklyMode.Offline);
var archivePath = configuration["Offline:ArchivePath"];
var usesFlagFile = mode == LaunchDarklyMode.Offline && archivePath is null;

// Aspire reads the key from Parameters:launchdarkly-sdk-key, or asks for it in the dashboard.
const string localSdkKey = "sdk-offline-sample";
var sdkKey = usesFlagFile
    ? builder.AddParameter("launchdarkly-sdk-key", localSdkKey, secret: true)
    : builder.AddParameter("launchdarkly-sdk-key", secret: true);

OfflineArchivePublisher? publisher = null;
var sample = builder.AddDotnetProject("sample", "../Sample.Web/Sample.Web.csproj")
    .WithHttpEndpoint()
    .WithHttpHealthCheck("/health")
    .WithEnvironment("LaunchDarkly__SdkKey", sdkKey)
    .WithEnvironment("LaunchDarkly__SendEvents", "false")
    .WithEnvironment("LaunchDarkly__StartWaitSeconds", configuration["Sample:StartWaitSeconds"] ?? "5")
    .WithEnvironment("Sample__FlagPrefix", configuration["Sample:FlagPrefix"] ?? "");

if (mode is not LaunchDarklyMode.Direct)
{
    var relay = builder.AddContainer("relay", "launchdarkly/ld-relay", "9.3.1-static-debian13-nonroot")
        .WithHttpEndpoint(targetPort: 8030, name: "http")
        .WithHttpHealthCheck("/status?expect=status=healthy")
        .WithEnvironment("USE_EVENTS", "false");

    if (configuration.GetValue("Relay:ManualStart", false))
    {
        relay.WithExplicitStart();
    }

    if (mode is LaunchDarklyMode.Relay)
    {
        relay.WithEnvironment("LD_ENV_Sample", sdkKey);
    }
    else
    {
        string directory, fileName;
        if (archivePath is not null)
        {
            var fullPath = Path.GetFullPath(archivePath, builder.AppHostDirectory);
            directory = Path.GetDirectoryName(fullPath)!;
            fileName = Path.GetFileName(fullPath);
        }
        else
        {
            var flagFile = Path.GetFullPath(configuration["Offline:FlagsFile"] ?? "flags.json", builder.AppHostDirectory);
            publisher = new OfflineArchivePublisher(flagFile, localSdkKey);
            publisher.Publish();
            builder.Services.AddSingleton(publisher);
            builder.Services.AddHostedService<OfflineArchiveWatcher>();
            directory = publisher.ArchiveDirectory;
            fileName = OfflineArchivePublisher.ArchiveName;
        }

        relay.WithBindMount(directory, "/offline", isReadOnly: true)
            .WithEnvironment("FILE_DATA_SOURCE", $"/offline/{fileName}")
            .WithEnvironment("FILE_DATA_SOURCE_MONITORING_INTERVAL", "100ms");
    }

    sample.WithEnvironment("LaunchDarkly__RelayUri", relay.GetEndpoint("http"));
    if (configuration.GetValue("Sample:WaitForRelay", true))
    {
        sample.WaitFor(relay);
    }
}

try
{
    await using var app = builder.Build();
    await app.RunAsync();
}
finally
{
    // Not left to the service container, which only disposes services it created.
    publisher?.Dispose();
}

internal enum LaunchDarklyMode
{
    /// <summary>A local relay serves flags from a file.</summary>
    Offline,

    /// <summary>A local relay connects to LaunchDarkly.</summary>
    Relay,

    /// <summary>The sample connects to LaunchDarkly itself.</summary>
    Direct,
}
