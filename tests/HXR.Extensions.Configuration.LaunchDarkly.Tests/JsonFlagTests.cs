using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class JsonFlagTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    private IConfigurationRoot BuildShop(string json, string? baseJson = null, JsonSerializerOptions? options = null)
    {
        _env.SetJson("shop", json);
        return _env.Build(s => s.AddJsonFlag<Shop>("shop", jsonOptions: options), baseJson: baseJson);
    }

    [Fact]
    public void Nested_values_flatten_and_bind_back()
    {
        var config = BuildShop("""
            {"name":"Corner","retry":{"count":3,"delay":"00:00:05"},"tags":["a","b"],
             "limits":{"small":1,"large":2},"level":"High","site":"/relative","retries":[{"count":4}]}
            """);

        Assert.Equal("Corner", config["shop:Name"]);
        Assert.Equal("b", config["shop:Tags:1"]);
        var shop = config.GetSection("shop").Get<Shop>()!;
        Assert.Equal(3, shop.Retry!.Count);
        Assert.Equal(TimeSpan.FromSeconds(5), shop.Retry.Delay);
        Assert.Equal(["a", "b"], shop.Tags);
        Assert.Equal(2, shop.Limits["large"]);
        Assert.Equal(Level.High, shop.Level);
        Assert.Equal(4, shop.Retries[0].Count);
    }

    [Fact]
    public void Section_prefix_can_be_custom_or_root()
    {
        _env.SetJson("shop", """{"name":"Corner"}""");

        var config = _env.Build(static s => s
            .AddJsonFlag<Shop>("shop", sectionPrefix: "Custom:Place")
            .AddJsonFlag<Shop>("shop", sectionPrefix: ""));

        Assert.Equal("Corner", config["Custom:Place:Name"]);
        Assert.Equal("Corner", config["Name"]);
    }

    [Fact]
    public void Renamed_properties_are_written_under_the_name_the_binder_uses()
    {
        var config = BuildShop("""{"name":"x","display_label":"Label","other":"Bound"}""");

        Assert.Equal("Label", config["shop:Label"]);
        Assert.Equal("Bound", config["shop:bound-name"]);
        Assert.Equal("Bound", config.GetSection("shop").Get<Shop>()!.Other);
    }

    [Fact]
    public void Custom_options_control_names_and_enums()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        };

        var config = BuildShop("""{"name":"x","backup_level":"very_high"}""", options: options);

        Assert.Equal("VeryHigh", config["shop:BackupLevel"]);
        Assert.False(options.IsReadOnly);
    }

    [Fact]
    public void Partial_values_layer_over_other_sources()
    {
        var config = BuildShop("""{"name":"x","retry":{"count":9}}""", """{"shop":{"Retry":{"Count":1,"Delay":"00:01:00"}}}""");

        Assert.Equal("9", config["shop:Retry:Count"]);
        Assert.Equal("00:01:00", config["shop:Retry:Delay"]);
    }

    [Fact]
    public void Unknown_and_ignored_properties_are_not_written()
    {
        var config = BuildShop("""{"name":"x","unknown":1,"secret":"y"}""");

        Assert.Equal(["shop", "shop:Name"], config.AsEnumerable().Select(static p => p.Key).Order());
    }

    [Fact]
    public void Untyped_flattening_matches_the_built_in_json_provider()
    {
        const string json = """{"a":{"b":[1,2.5,true,null,"x"],"empty":[],"none":{}},"n":null,"big":1e15}""";
        var expected = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json.Replace("1e15", "1000000000000000")))).Build();

        using var document = JsonDocument.Parse(json);
        var actual = new ConfigurationBuilder()
            .AddInMemoryCollection(Internal.JsonConfigurationFlattener.Flatten(document.RootElement, "")).Build();

        Assert.Equal(
            expected.AsEnumerable().OrderBy(static p => p.Key, StringComparer.Ordinal),
            actual.AsEnumerable().OrderBy(static p => p.Key, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{"name":"new","retry":{"count":"many"}}""", "could not be read")]
    [InlineData("""{"name":"new","retry":{"count":500}}""", "Retry:Count")]
    [InlineData("""{"name":"new","retries":[{"count":1},{"count":500}]}""", "Retries:1:Count")]
    [InlineData("""{"retry":{"count":1}}""", "Name")]
    [InlineData("\"text\"", "JSON object or array")]
    public async Task Bad_updates_keep_the_previous_values_without_reloading(string json, string logText)
    {
        var config = BuildShop("""{"name":"old","retry":{"count":3}}""");
        var token = config.GetReloadToken();

        _env.SetJson("shop", json);
        await Wait.Until(() => _env.Logged(LogLevel.Error, logText));

        // Load waits for the in-progress update to release the provider's lock.
        config.Providers.Single().Load();
        Assert.False(token.HasChanged);
        Assert.Equal("old", config["shop:Name"]);
        Assert.Equal("3", config["shop:Retry:Count"]);
    }

    [Fact]
    public async Task Deleted_flag_keeps_the_previous_values()
    {
        var config = BuildShop("""{"name":"old"}""");
        var token = config.GetReloadToken();

        _env.Delete("shop");
        await Wait.Until(() => _env.Logged(LogLevel.Warning, "returned no value"));

        // Load waits for the in-progress update to release the provider's lock.
        config.Providers.Single().Load();
        Assert.False(token.HasChanged);
        Assert.Equal("old", config["shop:Name"]);
    }

    [Fact]
    public void Invalid_first_value_writes_nothing()
    {
        Assert.Empty(BuildShop("""{"name":""}""").AsEnumerable());
        Assert.True(_env.Logged(LogLevel.Error, "failed validation"));
    }

    [Fact]
    public async Task Shrinking_an_array_removes_stale_entries()
    {
        var config = BuildShop("""{"name":"x","tags":["a","b","c"]}""");

        _env.SetJson("shop", """{"name":"x","tags":["z"]}""");
        await Wait.ForValue(config, "shop:Tags:0", "z");

        Assert.Null(config["shop:Tags:1"]);
    }

    [Fact]
    public void Validation_handles_cycles_and_endless_computed_properties()
    {
        var node = new Node();
        node.Self = node;
        Assert.NotEmpty(Internal.ObjectGraphValidator.Validate(node));
    }

    internal enum Level
    {
        Low,
        High,
        VeryHigh,
    }

    internal sealed class Shop
    {
        [Required]
        public string Name { get; set; } = "";

        public Retry? Retry { get; set; }

        public List<Retry> Retries { get; set; } = [];

        public string[] Tags { get; set; } = [];

        public Dictionary<string, int> Limits { get; set; } = [];

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public Level Level { get; set; }

        public Level? BackupLevel { get; set; }

        public Uri? Site { get; set; }

        [JsonPropertyName("display_label")]
        public string? Label { get; set; }

        [ConfigurationKeyName("bound-name")]
        public string? Other { get; set; }

        [JsonIgnore]
        public string? Secret { get; set; }
    }

    internal sealed class Retry
    {
        [Range(0, 10)]
        public int Count { get; set; }

        public TimeSpan Delay { get; set; }
    }

    private sealed class Node
    {
        [Required]
        public string? Missing { get; set; }

        public Node? Self { get; set; }

    }
}
