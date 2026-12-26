namespace HXR.Extensions.Configuration.LaunchDarkly.Tests;

public sealed class ContextTests : IDisposable
{
    private readonly TestEnvironment _env = new();

    public void Dispose() => _env.Dispose();

    private Context Evaluate(ContextBuilder? shared, ContextBuilder? own)
    {
        _env.Build(s => s.AddStringFlag("flag", own), shared);
        return _env.Evaluations.ContextFor("flag");
    }

    [Fact]
    public void No_context_uses_one_shared_anonymous_context()
    {
        _env.Build(static s => s.AddStringFlag("a").AddStringFlag("b"));

        var context = _env.Evaluations.ContextFor("a");
        Assert.True(context.Anonymous);
        Assert.True(Guid.TryParse(context.Key, out _));
        Assert.Equal(context, _env.Evaluations.ContextFor("b"));
    }

    [Fact]
    public void Anonymous_context_survives_rebuilding_the_provider()
    {
        var builder = new ConfigurationBuilder().AddLaunchDarkly(_env.Client, static s => s.AddStringFlag("a"));
        using var first = (IDisposable)builder.Build();
        using var second = (IDisposable)builder.Build();

        Assert.Equal(2, _env.Evaluations.Items.Count);
        Assert.Single(_env.Evaluations.Items.Select(static i => i.Context.Key).Distinct());
    }

    [Fact]
    public void Default_context_applies_when_the_flag_has_none() =>
        Assert.Equal(Context.New("app"), Evaluate(Context.Builder("app"), null));

    [Fact]
    public void Flag_context_is_used_alone_without_a_default() =>
        Assert.Equal(Context.New("mine"), Evaluate(null, Context.Builder("mine")));

    [Fact]
    public void Different_kinds_become_a_multi_context()
    {
        var context = Evaluate(Context.Builder(ContextKind.Of("service"), "api"), Context.Builder("bob"));

        Assert.Equal(Context.NewMulti(Context.New(ContextKind.Of("service"), "api"), Context.New("bob")), context);
    }

    [Fact]
    public void Same_kind_is_merged_with_the_flag_taking_precedence()
    {
        var context = Evaluate(
            Context.Builder("app").Name("App").Anonymous(true).Set("region", "au").Set("tier", "free").Private("region"),
            Context.Builder("bob").Set("tier", "paid").Set("beta", true).Private("beta"));

        Assert.True(context.Valid);
        Assert.False(context.Multiple);
        Assert.Equal("bob", context.Key);
        Assert.Equal("App", context.Name);
        Assert.False(context.Anonymous);
        Assert.Equal("au", context.GetValue("region").AsString);
        Assert.Equal("paid", context.GetValue("tier").AsString);
        Assert.True(context.GetValue("beta").AsBool);
        Assert.Equal(["beta", "region"], context.PrivateAttributes.Select(static a => a.ToString()).Order());
    }

    [Fact]
    public void Default_context_is_captured_at_registration()
    {
        var shared = Context.Builder("before");
        _env.Build(s =>
        {
            shared.Key("after");
            s.AddStringFlag("flag");
        }, shared);

        Assert.Equal("before", _env.Evaluations.ContextFor("flag").Key);
    }

    [Fact]
    public void Multi_context_inputs_merge_kind_by_kind()
    {
        var service = ContextKind.Of("service");
        var resolver = new Internal.ContextResolver(Context.Builder(service, "api").Set("env", "prod"));
        var single = resolver.Resolve(Context.Builder(service, "worker"));
        var multi = resolver.Resolve(Context.Builder("bob"));

        Assert.Equal("prod", single.GetValue("env").AsString);
        Assert.Equal("worker", single.Key);
        Assert.True(multi.TryGetContextByKind(service, out var kept));
        Assert.Equal("api", kept.Key);
    }

    [Fact]
    public void Invalid_contexts_are_rejected_up_front()
    {
        Assert.Throws<ArgumentException>(() => Evaluate(null, Context.Builder("")));
        Assert.Throws<ArgumentException>(() => Evaluate(Context.Builder(""), null));
    }
}
