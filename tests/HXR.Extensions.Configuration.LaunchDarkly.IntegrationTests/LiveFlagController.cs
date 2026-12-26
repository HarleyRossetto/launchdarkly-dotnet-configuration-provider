using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Creates, changes and deletes temporary flags through the LaunchDarkly REST API.</summary>
/// <remarks>Only touches flags whose keys start with this run's prefix, or old ones left by earlier runs.</remarks>
public sealed class LiveFlagController : IFlagController
{
    public const string RunPrefix = "cfgtest-";
    private const string Tag = "cfgtest-temporary";
    private const int MaxAttempts = 5;

    private readonly HttpClient _http;
    private readonly string _flags;
    private readonly Dictionary<string, (string VariationId, JsonNode Value)> _created = [];

    public LiveFlagController(string apiToken, string project, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new HttpClientHandler())
        {
            BaseAddress = new Uri("https://app.launchdarkly.com"),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", apiToken);
        _flags = $"/api/v2/flags/{Uri.EscapeDataString(project)}";
        Prefix = $"{RunPrefix}{Guid.NewGuid():N}-";
    }

    public string Prefix { get; }

    public async Task SetAsync(string key, JsonNode value, CancellationToken cancellationToken)
    {
        if (_created.TryGetValue(key, out var flag))
        {
            if (JsonNode.DeepEquals(flag.Value, value))
            {
                return;
            }

            if (value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                throw new NotSupportedException("A boolean flag's variations are fixed, so its value cannot be edited.");
            }

            using var _ = await SendAsync(HttpMethod.Patch, FlagPath(key), () => JsonContent.Create(
                new JsonObject
                {
                    ["instructions"] = new JsonArray(new JsonObject
                    {
                        ["kind"] = "updateVariation",
                        ["variationId"] = flag.VariationId,
                        ["value"] = value.DeepClone(),
                    }),
                },
                MediaTypeHeaderValue.Parse("application/json; domain-model=launchdarkly.semanticpatch")), cancellationToken);
            _created[key] = (flag.VariationId, value.DeepClone());
            return;
        }

        // Serving the first variation whether targeting is on or off means that the state of each
        // environment does not matter. A flag needs two variations, so the second is never served.
        using var response = await SendAsync(HttpMethod.Post, _flags, () => JsonContent.Create(new JsonObject
        {
            ["key"] = Prefix + key,
            ["name"] = Prefix + key,
            ["description"] = "Temporary flag created by an automated test. Safe to delete.",
            ["temporary"] = true,
            ["tags"] = new JsonArray(Tag),
            ["variations"] = new JsonArray(
                new JsonObject { ["value"] = value.DeepClone() },
                new JsonObject { ["value"] = Unused(value) }),
            ["defaults"] = new JsonObject { ["onVariation"] = 0, ["offVariation"] = 0 },
        }), cancellationToken);

        // Recorded before reading the response so that the flag is cleaned up whatever happens next.
        _created[key] = ("", value.DeepClone());
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        _created[key] = (body!["variations"]![0]!["_id"]!.GetValue<string>(), value.DeepClone());
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        if (_created.ContainsKey(key))
        {
            await DeleteFlagAsync(Prefix + key, cancellationToken);
            _created.Remove(key);
        }
    }

    /// <summary>Deletes flags more than a day old that an interrupted run left behind.</summary>
    public async Task DeleteStaleFlagsAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Get, $"{_flags}?filter=tags:{Tag}&limit=100", null, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        foreach (var flag in body?["items"]?.AsArray() ?? [])
        {
            var key = flag!["key"]!.GetValue<string>();
            if (key.StartsWith(RunPrefix, StringComparison.Ordinal) && flag["creationDate"]!.GetValue<long>() < cutoff)
            {
                await DeleteFlagAsync(key, cancellationToken);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var failures = new List<Exception>();
        foreach (var key in _created.Keys.ToList())
        {
            try
            {
                await DeleteAsync(key, timeout.Token);
            }
            catch (Exception exception)
            {
                failures.Add(new InvalidOperationException($"Could not delete temporary flag '{Prefix + key}'.", exception));
            }
        }

        _http.Dispose();
        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

    private string FlagPath(string key) => $"{_flags}/{Uri.EscapeDataString(Prefix + key)}";

    private async Task DeleteFlagAsync(string fullKey, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(
            HttpMethod.Delete, $"{_flags}/{Uri.EscapeDataString(fullKey)}", null, cancellationToken);
    }

    private static JsonNode Unused(JsonNode value) => value.GetValueKind() switch
    {
        JsonValueKind.True => false,
        JsonValueKind.False => true,
        JsonValueKind.Number => -987654321,
        JsonValueKind.String => "cfgtest-unused",
        _ => new JsonObject { ["cfgtest-unused"] = true },
    };

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content?.Invoke() };
            var response = await _http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode || (method == HttpMethod.Delete && response.StatusCode == HttpStatusCode.NotFound))
            {
                return response;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxAttempts)
                {
                    await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt), cancellationToken);
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new HttpRequestException(
                    $"{method} {path} returned {(int)response.StatusCode}: {body}", null, response.StatusCode);
            }
        }
    }
}
