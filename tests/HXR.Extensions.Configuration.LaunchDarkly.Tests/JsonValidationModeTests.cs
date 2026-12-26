using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class JsonValidationModeTests : IDisposable
{
    private const string Settings = """
        {"shop":{"Name":"From settings","Size":1,"Owner":{"Email":"a@example.com","Age":30},"Tags":["x","y"]}}
        """;

    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    private IConfigurationRoot Build<T>(string json, JsonFlagValidation validation, JsonSerializerOptions? options = null)
        where T : class
    {
        _env.SetJson("shop", json);
        return _env.Build(s => s.AddJsonFlag<T>("shop", jsonOptions: options, validation: validation), baseJson: Settings);
    }

    [Theory]
    [InlineData(JsonFlagValidation.Full, "1")]
    [InlineData(JsonFlagValidation.Partial, "5")]
    [InlineData(JsonFlagValidation.None, "5")]
    public void Missing_required_properties_are_rejected_only_in_full_mode(JsonFlagValidation validation, string size) =>
        Assert.Equal(size, Build<Shop>("""{"size":5}""", validation)["shop:Size"]);

    [Theory]
    [InlineData("""{"size":500}""", "Size")]
    [InlineData("""{"name":null}""", "Name")]
    [InlineData("""{"owner":{"age":500}}""", "Owner:Age")]
    [InlineData("""{"branches":[{"age":1},{"age":500}]}""", "Branches:1:Age")]
    [InlineData("""{"people":{"bob":{"age":500}}}""", "People:bob:Age")]
    [InlineData("""{"alias":"too long"}""", "short-name")]
    [InlineData("""{"code":"bad"}""", "Code:Text")]
    public void Partial_mode_still_checks_supplied_properties(string json, string errorPath)
    {
        var config = Build<Shop>(json, JsonFlagValidation.Partial);

        Assert.True(_env.Logged(LogLevel.Error, errorPath + ":"));
        Assert.Equal("From settings", config["shop:Name"]);
        Assert.Equal("1", config["shop:Size"]);
        Assert.Equal("30", config["shop:Owner:Age"]);
    }

    [Fact]
    public void Partial_nested_values_layer_over_other_sources()
    {
        var config = Build<Shop>("""{"owner":{"age":40},"tags":["new"]}""", JsonFlagValidation.Partial);

        var shop = config.GetSection("shop").Get<Shop>()!;
        Assert.Equal("From settings", shop.Name);
        Assert.Equal("a@example.com", shop.Owner!.Email);
        Assert.Equal(40, shop.Owner.Age);
        Assert.Equal(["new", "y"], shop.Tags);
    }

    [Fact]
    public void None_mode_skips_annotations_but_not_types()
    {
        Assert.Equal("500", Build<Shop>("""{"size":500}""", JsonFlagValidation.None)["shop:Size"]);
        Assert.Equal("1", Build<Shop>("""{"size":"many"}""", JsonFlagValidation.None)["shop:Size"]);
        Assert.True(_env.Logged(LogLevel.Error, "could not be read"));
    }

    [Theory]
    [InlineData(JsonFlagValidation.Full, "1")]
    [InlineData(JsonFlagValidation.Partial, "5")]
    [InlineData(JsonFlagValidation.None, "5")]
    public void Members_the_serialiser_requires_are_optional_outside_full_mode(JsonFlagValidation validation, string size)
    {
        var strict = new JsonSerializerOptions(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true };

        Assert.Equal(size, Build<Strict>("""{"size":5}""", validation)["shop:Size"]);
        Assert.Equal(size, Build<Positional>("""{"size":5}""", validation, strict)["shop:Size"]);
        Assert.True(strict.RespectRequiredConstructorParameters);
    }

    [Theory]
    [InlineData(JsonFlagValidation.Full, "1")]
    [InlineData(JsonFlagValidation.Partial, "5")]
    public void Whole_object_checks_run_only_in_full_mode(JsonFlagValidation validation, string size) =>
        Assert.Equal(size, Build<Whole>("""{"size":5}""", validation)["shop:Size"]);

    [Fact]
    public async Task Rejected_partial_update_keeps_the_previous_values()
    {
        var config = Build<Shop>("""{"size":5}""", JsonFlagValidation.Partial);
        var token = config.GetReloadToken();

        _env.SetJson("shop", """{"size":500}""");
        await Wait.Until(() => _env.Logged(LogLevel.Error, "failed validation"));
        config.Providers.OfType<LaunchDarklyConfigurationProvider>().Single().Load();

        Assert.False(token.HasChanged);
        Assert.Equal("5", config["shop:Size"]);
    }

    [Fact]
    public async Task Combined_options_can_be_validated_and_recover()
    {
        _env.SetJson("shop", """{"size":5}""");
        using var manager = new ConfigurationManager();
        manager.AddInMemoryCollection([new("shop:Name", "From settings")]);
        manager.AddLaunchDarkly(
            _env.Client,
            s => s.AddJsonFlag<Shop>("shop", validation: JsonFlagValidation.None),
            loggerFactory: _env.LoggerFactory);
        var services = new ServiceCollection();
        services.AddLaunchDarklyOptions<Shop>(manager).ValidateDataAnnotations();
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<Shop>>();
        Assert.Equal(5, monitor.CurrentValue.Size);
        Assert.Equal("From settings", monitor.CurrentValue.Name);

        _env.SetJson("shop", """{"size":500}""");
        await Wait.Until(() => _env.Logged(LogLevel.Error, "Applying a LaunchDarkly update failed"));
        Assert.Throws<OptionsValidationException>(() => monitor.CurrentValue);

        _env.SetJson("shop", """{"size":6}""");
        await Wait.ForValue(manager, "shop:Size", "6");
        await Wait.Until(() => ReadSize(monitor) == 6);
    }

    [Fact]
    public void Unknown_modes_are_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Build<Shop>("{}", (JsonFlagValidation)99));

    private static int? ReadSize(IOptionsMonitor<Shop> monitor)
    {
        try
        {
            return monitor.CurrentValue.Size;
        }
        catch (OptionsValidationException)
        {
            return null;
        }
    }

    internal sealed class Shop
    {
        [Required]
        public string? Name { get; set; }

        [Range(0, 100)]
        public int Size { get; set; }

        public Person? Owner { get; set; }

        public List<Person> Branches { get; set; } = [];

        public Dictionary<string, Person> People { get; set; } = [];

        public string[] Tags { get; set; } = [];

        [MaxLength(3)]
        [ConfigurationKeyName("short-name")]
        public string? Alias { get; set; }

        public Code? Code { get; set; }
    }

    internal sealed class Person
    {
        [Required]
        public string? Email { get; set; }

        [Range(0, 150)]
        public int Age { get; set; }
    }

    /// <summary>Written as a single JSON string, so its property never appears in the payload.</summary>
    [JsonConverter(typeof(CodeConverter))]
    internal sealed class Code
    {
        [RegularExpression("[A-Z]+")]
        public string Text { get; set; } = "";
    }

    internal sealed class CodeConverter : JsonConverter<Code>
    {
        public override Code Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new() { Text = reader.GetString()! };

        public override void Write(Utf8JsonWriter writer, Code value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Text);
    }

    internal sealed class Strict
    {
        public required string Name { get; set; }

        [JsonRequired]
        public string? Label { get; set; }

        public int Size { get; set; }
    }

    internal sealed record Positional(string Name, int Size);

    internal sealed class Whole : IValidatableObject
    {
        public string? Name { get; set; }

        public int Size { get; set; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
            Name is null ? [new ValidationResult("Name is needed.", [nameof(Name)])] : [];
    }
}
