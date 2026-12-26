namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Edits the flag file that the AppHost publishes to relay.</summary>
public sealed class OfflineFlagController : IFlagController
{
    private readonly string _directory = Directory.CreateTempSubdirectory("flag-file-").FullName;
    private readonly JsonObject _content = new()
    {
        ["flagValues"] = new JsonObject(),
        ["flags"] = new JsonObject(),
    };

    public OfflineFlagController() => Save();

    public string FlagFile => Path.Combine(_directory, "flags.json");

    public Task SetAsync(string key, JsonNode value, CancellationToken cancellationToken)
    {
        Update(values => values[key] = value.DeepClone());
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Update(values => values.Remove(key));
        return Task.CompletedTask;
    }

    /// <summary>Applies several changes that reach relay together.</summary>
    public void Update(Action<JsonObject> changeValues)
    {
        changeValues(_content["flagValues"]!.AsObject());
        Save();
    }

    /// <summary>Serves a full flag definition in place of a simple value.</summary>
    public void Define(string key, JsonObject definition)
    {
        _content["flagValues"]!.AsObject().Remove(key);
        _content["flags"]![key] = definition;
        Save();
    }

    public void RemoveDefinition(string key)
    {
        _content["flags"]!.AsObject().Remove(key);
        Save();
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    private void Save()
    {
        var temporary = FlagFile + ".tmp";
        File.WriteAllText(temporary, _content.ToJsonString());
        File.Move(temporary, FlagFile, overwrite: true);
    }
}
