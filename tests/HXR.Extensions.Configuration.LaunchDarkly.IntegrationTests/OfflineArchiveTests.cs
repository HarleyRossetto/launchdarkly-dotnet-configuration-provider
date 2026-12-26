using System.Formats.Tar;
using System.Security.Cryptography;
using Sample.AppHost;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

public sealed class OfflineArchiveTests
{
    private readonly OfflineArchive _archive = new("sdk-test");

    private Dictionary<string, byte[]> Pack(string json)
    {
        using var reader = new TarReader(new MemoryStream(_archive.Pack(json)));
        var files = new Dictionary<string, byte[]>();
        while (reader.GetNextEntry(copyData: true) is { } entry)
        {
            using var content = new MemoryStream();
            entry.DataStream!.CopyTo(content);
            files.Add(entry.Name, content.ToArray());
        }

        return files;
    }

    private static JsonNode Data(Dictionary<string, byte[]> files) => JsonNode.Parse(files["offline-sample-data.json"])!;

    private static string DataId(Dictionary<string, byte[]> files) =>
        JsonNode.Parse(files["offline-sample.json"])!["dataId"]!.GetValue<string>();

    [Fact]
    public void Contains_the_files_and_checksum_relay_expects()
    {
        var files = Pack("""{"flagValues":{"a":1}}""");

        Assert.Equal(["checksum.md5", "offline-sample-data.json", "offline-sample.json"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(MD5.HashData([.. files["offline-sample-data.json"], .. files["offline-sample.json"]]), files["checksum.md5"]);
        Assert.Equal("sdk-test", JsonNode.Parse(files["offline-sample.json"])!["env"]!["sdkKey"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public void Versions_rise_only_for_flags_that_changed()
    {
        var first = Pack("""{"flagValues":{"a":1,"b":1}}""");
        var second = Pack("""{"flagValues":{"a":2,"b":1}}""");

        int Version(Dictionary<string, byte[]> files, string key) => Data(files)["flags"]![key]!["version"]!.GetValue<int>();
        Assert.True(Version(second, "a") > Version(first, "a"));
        Assert.Equal(Version(first, "b"), Version(second, "b"));
        Assert.NotEqual(DataId(first), DataId(second));
    }

    [Fact]
    public void Full_definitions_and_segments_are_kept()
    {
        var data = Data(Pack("""
            {
              // Comments and trailing commas are allowed.
              "flags": { "a": { "on": false, "variations": [1, 2], "offVariation": 1 }, },
              "segments": { "s": { "included": ["x"] } }
            }
            """));

        Assert.Equal(1, data["flags"]!["a"]!["offVariation"]!.GetValue<int>());
        Assert.Equal("a", data["flags"]!["a"]!["key"]!.GetValue<string>());
        Assert.Equal("x", data["segments"]!["s"]!["included"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{ broken")]
    [InlineData("""{"flagValues":[]}""")]
    [InlineData("""{"flags":{"a":1}}""")]
    [InlineData("""{"flags":{"a":{}},"flagValues":{"a":1}}""")]
    public void Badly_formed_files_are_rejected(string json) => Assert.ThrowsAny<JsonException>(() => _archive.Pack(json));

    [Fact]
    public void Publisher_writes_only_changes_and_keeps_the_last_good_archive()
    {
        var directory = Directory.CreateTempSubdirectory("publisher-test-");
        try
        {
            var file = Path.Combine(directory.FullName, "flags.json");
            File.WriteAllText(file, """{"flagValues":{"a":1}}""");
            using var publisher = new OfflineArchivePublisher(file, "sdk-test");
            var archive = Path.Combine(publisher.ArchiveDirectory, OfflineArchivePublisher.ArchiveName);

            Assert.True(publisher.Publish());
            var original = File.ReadAllBytes(archive);
            Assert.False(publisher.Publish());

            File.WriteAllText(file, "{ broken");
            Assert.ThrowsAny<JsonException>(() => publisher.Publish());
            Assert.Equal(original, File.ReadAllBytes(archive));

            File.WriteAllText(file, """{"flagValues":{"a":2}}""");
            Assert.True(publisher.Publish());
            Assert.NotEqual(original, File.ReadAllBytes(archive));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
