global using System.Text.Json;
global using System.Text.Json.Nodes;
global using Xunit;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Changes the flags served to the sample. Keys exclude any prefix used to isolate a run.</summary>
public interface IFlagController : IAsyncDisposable
{
    /// <summary>Creates the flag, or changes the value it serves to everyone.</summary>
    Task SetAsync(string key, JsonNode value, CancellationToken cancellationToken);

    Task DeleteAsync(string key, CancellationToken cancellationToken);
}
