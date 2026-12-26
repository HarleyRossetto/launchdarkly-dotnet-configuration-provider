using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class OptionsRegistrationTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    private readonly ConfigurationManager _configuration = new();
    private readonly ServiceCollection _services = new();

    public OptionsRegistrationTests()
    {
        _env.SetJson("store-au", """{"city":"Sydney","tags":["a","b"]}""");
        _env.SetJson("store-nz", """{"city":"Auckland"}""");
    }

    public void Dispose()
    {
        _configuration.Dispose();
        _env.Dispose();
    }

    private void Add(Action<LaunchDarklyConfigurationSource> configure) =>
        _configuration.AddLaunchDarkly(_env.Client, configure, loggerFactory: _env.LoggerFactory);

    private T Read<T>(Func<IServiceProvider, T> read)
    {
        using var provider = _services.BuildServiceProvider();
        return read(provider);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Shops:Main")]
    [InlineData("")]
    public void Options_bind_to_the_section_the_flag_uses(string? sectionPrefix)
    {
        Add(s => s.AddJsonFlag<Store>("store-au", sectionPrefix: sectionPrefix));

        _services.AddLaunchDarklyOptions<Store>(_configuration);

        var store = Read(p => p.GetRequiredService<IOptions<Store>>().Value);
        Assert.Equal("Sydney", store.City);
        Assert.Equal(["a", "b"], store.Tags);
    }

    [Fact]
    public async Task Bound_options_hot_reload()
    {
        Add(s => s.AddJsonFlag<Store>("store-au"));
        _services.AddLaunchDarklyOptions<Store>(_configuration);
        using var provider = _services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<Store>>();
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = monitor.OnChange(store => changed.TrySetResult(store.City));
        Assert.Equal("Sydney", monitor.CurrentValue.City);

        _env.SetJson("store-au", """{"city":"Perth"}""");

        Assert.Equal("Perth", await changed.Task.WaitAsync(
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("Perth", monitor.CurrentValue.City);
    }

    [Fact]
    public void Returned_builder_supports_validation()
    {
        Add(s => s.AddJsonFlag<Store>("store-au"));
        _services.AddLaunchDarklyOptions<Store>(_configuration).Validate(store => store.City != "Sydney", "Not Sydney");

        var error = Assert.Throws<OptionsValidationException>(
            () => Read(p => p.GetRequiredService<IOptions<Store>>().Value));
        Assert.Equal(["Not Sydney"], error.Failures);
    }

    [Fact]
    public void Flags_sharing_a_type_are_selected_by_key_and_name()
    {
        Add(s => s.AddJsonFlag<Store>("store-au"));
        Add(s => s.AddJsonFlag<Store>("store-nz"));
        _services.AddLaunchDarklyOptions<Store>(_configuration, "store-au", "au");
        _services.AddLaunchDarklyOptions<Store>(_configuration, "store-nz", "nz");

        var cities = Read(p =>
        {
            var monitor = p.GetRequiredService<IOptionsMonitor<Store>>();
            return new[] { monitor.Get("au").City, monitor.Get("nz").City, monitor.CurrentValue.City };
        });

        Assert.Equal(["Sydney", "Auckland", ""], cities);
    }

    [Fact]
    public void Ambiguous_flags_are_rejected()
    {
        Add(s => s.AddJsonFlag<Store>("store-au").AddJsonFlag<Store>("store-nz"));

        var error = Assert.Throws<InvalidOperationException>(
            () => _services.AddLaunchDarklyOptions<Store>(_configuration));

        Assert.Contains("'store-au'", error.Message);
        Assert.Contains("'store-nz'", error.Message);
        Assert.Contains("flagKey", error.Message);
    }

    [Fact]
    public void Flags_layered_onto_one_section_are_not_ambiguous()
    {
        Add(s => s
            .AddJsonFlag<Store>("store-au", sectionPrefix: "Store")
            .AddJsonFlag<Store>("store-nz", sectionPrefix: "store"));
        _services.AddLaunchDarklyOptions<Store>(_configuration);

        Assert.Equal("Auckland", Read(p => p.GetRequiredService<IOptions<Store>>().Value.City));
    }

    [Fact]
    public void Unregistered_types_and_flags_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => _services.AddLaunchDarklyOptions<Store>(_configuration));

        Add(s => s.AddJsonFlag<Store>("store-au").AddStringFlag("text"));

        var wrongType = Assert.Throws<InvalidOperationException>(
            () => _services.AddLaunchDarklyOptions<Other>(_configuration));
        Assert.Contains("AddJsonFlag<Other>", wrongType.Message);
        Assert.Throws<InvalidOperationException>(
            () => _services.AddLaunchDarklyOptions<Store>(_configuration, "text"));
        Assert.Empty(_services);
    }

    [Fact]
    public void The_usual_registration_gives_the_same_result()
    {
        Add(s => s.AddJsonFlag<Store>("store-au", sectionPrefix: "Store"));
        _services.AddLaunchDarklyOptions<Store>(_configuration, name: "helper");
        _services.Configure<Store>("usual", _configuration.GetSection("Store"));

        var (helper, usual) = Read(p =>
        {
            var monitor = p.GetRequiredService<IOptionsMonitor<Store>>();
            return (monitor.Get("helper"), monitor.Get("usual"));
        });

        Assert.Equal(usual.City, helper.City);
        Assert.Equal(usual.Tags, helper.Tags);
    }

    [Fact]
    public void Partial_values_missing_a_required_property_are_rejected_even_if_another_source_has_it()
    {
        _env.SetJson("other", """{"count":2}""");
        _configuration.AddInMemoryCollection([new("other:Name", "from settings"), new("other:Count", "1")]);
        Add(s => s.AddJsonFlag<Other>("other"));

        Assert.Equal("1", _configuration["other:Count"]);
    }

    [Fact]
    public void Null_arguments_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => _services.AddLaunchDarklyOptions<Store>(null!));
        Assert.Throws<ArgumentNullException>(
            () => ((IServiceCollection)null!).AddLaunchDarklyOptions<Store>(_configuration));
    }

    private sealed class Store
    {
        public string City { get; set; } = "";

        public List<string> Tags { get; set; } = [];
    }

    private sealed class Other
    {
        [Required]
        public string? Name { get; set; }

        public int Count { get; set; }
    }
}
