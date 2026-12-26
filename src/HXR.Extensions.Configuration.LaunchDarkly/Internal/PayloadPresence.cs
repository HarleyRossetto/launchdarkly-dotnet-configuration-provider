namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Answers whether a property was supplied by a flag's value, given its flattened keys.</summary>
internal sealed class PayloadPresence
{
    private readonly Dictionary<string, string?> _values;
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public PayloadPresence(Dictionary<string, string?> values)
    {
        _values = values;
        foreach (var key in values.Keys)
        {
            for (string? path = key; path is not null && _paths.Add(path); path = Parent(path))
            {
            }
        }
    }

    public bool Contains(string path)
    {
        if (_paths.Contains(path))
        {
            return true;
        }

        // An object written as a single value by a custom converter supplies all of its properties.
        for (var parent = Parent(path); parent is not null; parent = Parent(parent))
        {
            if (_values.TryGetValue(parent, out var value) && !string.IsNullOrEmpty(value))
            {
                return true;
            }
        }

        return false;
    }

    private static string? Parent(string path)
    {
        var end = path.LastIndexOf(':');
        return end < 0 ? null : path[..end];
    }
}
