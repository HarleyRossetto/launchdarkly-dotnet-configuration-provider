using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Sample.AppHost;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

public sealed class AppHostModeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Direct", false)]
    [InlineData("Relay", true)]
    public async Task Live_modes_use_relay_only_when_asked_and_never_mount_offline_flags(string mode, bool usesRelay)
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Sample_AppHost>(
            [$"--LaunchDarkly:Mode={mode}"], Token);

        var relay = builder.Resources.SingleOrDefault(resource => resource.Name == "relay");
        Assert.Equal(usesRelay, relay is not null);
        Assert.Empty(relay?.Annotations.OfType<ContainerMountAnnotation>() ?? []);
        Assert.Contains(builder.Resources, resource => resource.Name == "sample");
        await using var app = await builder.BuildAsync(Token);
    }

    [Fact]
    [Trait("Category", "Offline")]
    public async Task A_supplied_archive_is_served_with_its_own_sdk_key()
    {
        var reason = await Docker.GetSkipReasonAsync();
        Assert.SkipWhen(reason is not null, reason ?? "");
        const string sdkKey = "sdk-from-a-downloaded-archive";
        await using var flags = new OfflineFlagController();
        await Baseline.ApplyAsync(flags, Token);
        using var publisher = new OfflineArchivePublisher(flags.FlagFile, sdkKey);
        publisher.Publish();

        await using var app = await SampleApplication.StartAsync(
            new() { ["Offline:ArchivePath"] = Path.Combine(publisher.ArchiveDirectory, OfflineArchivePublisher.ArchiveName) },
            sdkKey,
            Token);

        await app.WaitForAsync(Baseline.Matches, Token);
    }
}
