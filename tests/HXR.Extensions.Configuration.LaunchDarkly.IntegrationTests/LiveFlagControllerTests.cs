using System.Net;
using System.Net.Http.Headers;

namespace HXR.Extensions.Configuration.LaunchDarkly.IntegrationTests;

/// <summary>Checks the REST requests against a stand-in for LaunchDarkly.</summary>
public sealed class LiveFlagControllerTests : IAsyncDisposable
{
    private readonly FakeLaunchDarkly _server = new();
    private readonly LiveFlagController _flags;

    public LiveFlagControllerTests() => _flags = new LiveFlagController("api-token", "my project", _server);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _flags.DisposeAsync();

    [Fact]
    public async Task Creates_a_tagged_flag_that_serves_the_value_when_on_or_off()
    {
        await _flags.SetAsync("a", "one", Token);

        var request = Assert.Single(_server.Requests);
        Assert.Equal("POST /api/v2/flags/my%20project", request.Line);
        Assert.Equal("api-token", request.Authorization);
        Assert.Equal(_flags.Prefix + "a", request.Body!["key"]!.GetValue<string>());
        Assert.StartsWith("cfgtest-", _flags.Prefix);
        Assert.Equal("cfgtest-temporary", request.Body["tags"]![0]!.GetValue<string>());
        Assert.Equal("one", request.Body["variations"]![0]!["value"]!.GetValue<string>());
        Assert.Equal(2, request.Body["variations"]!.AsArray().Count);
        Assert.Equal(0, request.Body["defaults"]!["onVariation"]!.GetValue<int>());
        Assert.Equal(0, request.Body["defaults"]!["offVariation"]!.GetValue<int>());
    }

    [Fact]
    public async Task Changes_a_value_with_a_semantic_patch_and_skips_unchanged_values()
    {
        await _flags.SetAsync("a", "one", Token);
        await _flags.SetAsync("a", "one", Token);
        await _flags.SetAsync("a", "two", Token);

        Assert.Equal(2, _server.Requests.Count);
        var request = _server.Requests[1];
        Assert.Equal($"PATCH /api/v2/flags/my%20project/{_flags.Prefix}a", request.Line);
        Assert.Contains("domain-model=launchdarkly.semanticpatch", request.ContentType);
        var instruction = request.Body!["instructions"]![0]!;
        Assert.Equal("updateVariation", instruction["kind"]!.GetValue<string>());
        Assert.Equal("variation-id", instruction["variationId"]!.GetValue<string>());
        Assert.Equal("two", instruction["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Deletes_only_its_own_flags_when_disposed()
    {
        await _flags.SetAsync("a", 1, Token);
        await _flags.SetAsync("b", 1, Token);
        await _flags.DeleteAsync("a", Token);
        await _flags.DeleteAsync("not-created", Token);
        await _flags.DisposeAsync();

        Assert.Equal(
            [$"DELETE /api/v2/flags/my%20project/{_flags.Prefix}a", $"DELETE /api/v2/flags/my%20project/{_flags.Prefix}b"],
            _server.Requests.Where(r => r.Line.StartsWith("DELETE", StringComparison.Ordinal)).Select(r => r.Line));
    }

    [Fact]
    public async Task Stale_cleanup_leaves_recent_and_unrelated_flags()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds();
        var recent = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        _server.ListResponse = $$"""
            {"items":[
              {"key":"cfgtest-old","creationDate":{{old}}},
              {"key":"cfgtest-recent","creationDate":{{recent}}},
              {"key":"someone-elses","creationDate":{{old}}}
            ]}
            """;

        await _flags.DeleteStaleFlagsAsync(Token);

        Assert.Equal(
            ["GET /api/v2/flags/my%20project?filter=tags:cfgtest-temporary&limit=100", "DELETE /api/v2/flags/my%20project/cfgtest-old"],
            _server.Requests.Select(r => r.Line));
    }

    [Fact]
    public async Task Retries_when_rate_limited_and_reports_other_errors()
    {
        _server.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        await _flags.SetAsync("a", 1, Token);
        Assert.Equal(2, _server.Requests.Count);

        _server.Failures.Enqueue(HttpStatusCode.Forbidden);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => _flags.SetAsync("b", 1, Token));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain("api-token", error.ToString());
    }

    private sealed record Recorded(string Line, string? Authorization, string ContentType, JsonNode? Body);

    private sealed class FakeLaunchDarkly : HttpMessageHandler
    {
        public List<Recorded> Requests { get; } = [];

        public Queue<HttpStatusCode> Failures { get; } = new();

        public string ListResponse { get; set; } = """{"items":[]}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Recorded(
                $"{request.Method} {request.RequestUri!.PathAndQuery}",
                request.Headers.GetValues("Authorization").Single(),
                request.Content?.Headers.ContentType?.ToString() ?? "",
                body is null ? null : JsonNode.Parse(body)));

            if (Failures.TryDequeue(out var failure))
            {
                var failed = new HttpResponseMessage(failure) { Content = new StringContent("{}") };
                failed.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return failed;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.Method == HttpMethod.Get ? ListResponse : """{"variations":[{"_id":"variation-id"}]}"""),
            };
        }
    }
}
