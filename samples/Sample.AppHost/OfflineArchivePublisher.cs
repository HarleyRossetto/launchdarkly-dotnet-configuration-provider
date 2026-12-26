using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sample.AppHost;

/// <summary>Keeps relay's offline archive in step with a flag file.</summary>
public sealed class OfflineArchivePublisher : IDisposable
{
    public const string ArchiveName = "flags.tar";

    private readonly string _flagFile;
    private readonly OfflineArchive _archive;
    private string? _content;

    public OfflineArchivePublisher(string flagFile, string sdkKey)
    {
        _flagFile = flagFile;
        _archive = new OfflineArchive(sdkKey);
        ArchiveDirectory = Directory.CreateTempSubdirectory("ld-relay-offline-").FullName;

        // Relay runs as another user, and temporary directories are private by default.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ArchiveDirectory, (UnixFileMode)0b111_101_101);
        }
    }

    /// <summary>
    /// The directory to mount. Mounting the archive itself would pin the original file, hiding updates.
    /// </summary>
    public string ArchiveDirectory { get; }

    /// <summary>Publishes the flag file if its content changed since the last attempt.</summary>
    /// <returns>Whether a new archive was written.</returns>
    /// <exception cref="JsonException">The content is invalid. It is not retried until it changes.</exception>
    public bool Publish()
    {
        var content = File.ReadAllText(_flagFile);
        if (content == _content)
        {
            return false;
        }

        _content = content;
        var temporary = Path.Combine(ArchiveDirectory, ArchiveName + ".tmp");
        File.WriteAllBytes(temporary, _archive.Pack(content));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, (UnixFileMode)0b110_100_100);
        }

        // A rename is atomic, so relay never reads a partly written archive.
        File.Move(temporary, Path.Combine(ArchiveDirectory, ArchiveName), overwrite: true);
        return true;
    }

    public void Dispose()
    {
        if (Directory.Exists(ArchiveDirectory))
        {
            Directory.Delete(ArchiveDirectory, recursive: true);
        }
    }
}

/// <summary>Republishes the flag file while the AppHost runs.</summary>
internal sealed class OfflineArchiveWatcher(OfflineArchivePublisher publisher, ILogger<OfflineArchiveWatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Polling is used because editors save files in ways that file system events often miss.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (publisher.Publish())
                {
                    logger.LogInformation("Published the updated flag file to relay.");
                }
            }
            catch (JsonException exception)
            {
                logger.LogError("The flag file is invalid, so relay keeps the previous flags. {Reason}", exception.Message);
            }
            catch (IOException)
            {
                // The file is being replaced. The next tick reads it.
            }
        }
    }
}
