using System.Collections.Immutable;
using LaunchDarkly.Sdk;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Works out which context a flag is evaluated with.</summary>
internal sealed class ContextResolver(ContextBuilder? defaultContext)
{
    private readonly Context? _default = Build(defaultContext, nameof(defaultContext));

    // Shared by every flag without a context so that percentage rollouts stay consistent.
    private readonly Lazy<Context> _anonymous =
        new(static () => Context.Builder(Guid.NewGuid().ToString()).Anonymous(true).Build());

    public Context Resolve(ContextBuilder? contextBuilder) =>
        (_default, Build(contextBuilder, nameof(contextBuilder))) switch
        {
            (null, null) => _anonymous.Value,
            ({ } shared, null) => shared,
            (null, { } own) => own,
            ({ } shared, { } own) => Combine(shared, own),
        };

    private static Context? Build(ContextBuilder? builder, string parameterName)
    {
        if (builder is null)
        {
            return null;
        }

        var context = builder.Build();
        return context.Valid
            ? context
            : throw new ArgumentException($"Invalid LaunchDarkly context: {context.Error}", parameterName);
    }

    private static Context Combine(Context shared, Context own)
    {
        // A multi-context may hold only one context per kind, so matching kinds are merged.
        var result = Context.MultiBuilder();
        foreach (var context in Split(shared))
        {
            result.Add(own.TryGetContextByKind(context.Kind, out var match) ? Merge(context, match) : context);
        }

        foreach (var context in Split(own))
        {
            if (!shared.TryGetContextByKind(context.Kind, out _))
            {
                result.Add(context);
            }
        }

        return result.Build();
    }

    private static Context Merge(Context shared, Context own)
    {
        var builder = Context.BuilderFromContext(shared).Key(own.Key).Anonymous(own.Anonymous);
        if (own.Name is not null)
        {
            builder.Name(own.Name);
        }

        foreach (var name in own.OptionalAttributeNames)
        {
            builder.Set(name, own.GetValue(name));
        }

        return builder.Private([.. own.PrivateAttributes.Except(shared.PrivateAttributes)]).Build();
    }

    private static ImmutableList<Context> Split(Context context) =>
        context.Multiple ? context.MultiKindContexts : [context];
}
