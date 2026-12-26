using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sample.AppHost;

/// <summary>Converts a flag file into the archive that the Relay Proxy reads in offline mode.</summary>
/// <remarks>
/// Keep one instance for the life of a relay: it tracks what was sent before, because the SDK ignores
/// a changed flag unless its version increases, and relay ignores an archive unless its data ID changes.
/// </remarks>
public sealed class OfflineArchive(string sdkKey)
{
    public const string EnvironmentId = "offline-sample";

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<string, (string Json, int Version)> _sent = [with(StringComparer.Ordinal)];
    private int _revision;

    /// <summary>Builds an archive from JSON containing <c>flagValues</c>, <c>flags</c> and <c>segments</c>.</summary>
    /// <exception cref="JsonException">The content is not valid JSON, or is not laid out as expected.</exception>
    public byte[] Pack(string flagFile)
    {
        var root = JsonNode.Parse(flagFile, documentOptions: ReadOptions) as JsonObject
            ?? throw new JsonException("The flag file must contain a JSON object.");

        var flags = Definitions(root, "flags");
        foreach (var (key, value) in Section(root, "flagValues"))
        {
            if (!flags.TryAdd(key, SingleValueFlag(value)))
            {
                throw new JsonException($"Flag '{key}' is in both 'flags' and 'flagValues'.");
            }
        }

        var segments = Definitions(root, "segments");
        _revision++;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"{EnvironmentId}.json"] = Bytes(new JsonObject
            {
                ["env"] = new JsonObject
                {
                    ["envID"] = EnvironmentId,
                    ["envKey"] = "offline",
                    ["envName"] = "Offline",
                    ["projKey"] = "sample",
                    ["projName"] = "Sample",
                    ["sdkKey"] = new JsonObject { ["value"] = sdkKey },
                    ["mobKey"] = "mob-offline-sample",
                    ["version"] = 1,
                },
                ["dataId"] = _revision.ToString(),
            }),
            [$"{EnvironmentId}-data.json"] = Bytes(new JsonObject
            {
                ["flags"] = Versioned("flags", flags),
                ["segments"] = Versioned("segments", segments),
            }),
        };

        using var archive = new MemoryStream();
        using (var tar = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
        {
            // Relay checks an MD5 of the JSON files in filename order.
            var checksum = MD5.HashData([.. files.Values.SelectMany(content => content)]);
            foreach (var (name, content) in files.Append(new("checksum.md5", checksum)))
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
            }
        }

        return archive.ToArray();
    }

    private static JsonObject Section(JsonObject root, string name) => root[name] switch
    {
        null => [],
        JsonObject section => section,
        _ => throw new JsonException($"'{name}' must be a JSON object."),
    };

    private static Dictionary<string, JsonObject> Definitions(JsonObject root, string name) =>
        Section(root, name).ToDictionary(
            item => item.Key,
            item => item.Value?.DeepClone() as JsonObject
                ?? throw new JsonException($"'{name}.{item.Key}' must be a JSON object."),
            StringComparer.Ordinal);

    private static JsonObject SingleValueFlag(JsonNode? value) => new()
    {
        ["on"] = true,
        ["variations"] = new JsonArray(value?.DeepClone()),
        ["fallthrough"] = new JsonObject { ["variation"] = 0 },
        ["offVariation"] = 0,
        ["salt"] = "",
    };

    private JsonObject Versioned(string kind, Dictionary<string, JsonObject> definitions)
    {
        var result = new JsonObject();
        foreach (var (key, definition) in definitions)
        {
            definition["key"] = key;
            definition.Remove("version");
            var json = definition.ToJsonString();
            var id = $"{kind}/{key}";
            if (!_sent.TryGetValue(id, out var sent) || sent.Json != json)
            {
                // The revision only ever increases, so it is safe even for a flag removed and added back.
                _sent[id] = sent = (json, _revision);
            }

            definition["version"] = sent.Version;
            result[key] = definition;
        }

        return result;
    }

    private static byte[] Bytes(JsonObject json) => Encoding.UTF8.GetBytes(json.ToJsonString());
}
