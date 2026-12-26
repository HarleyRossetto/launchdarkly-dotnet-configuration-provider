using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Configuration;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

/// <summary>Applies data annotations to an object and everything it contains.</summary>
/// <remarks>
/// The built-in <see cref="Validator"/> only checks the top-level object. Paths use the names the
/// configuration binder expects, so they match the resulting configuration keys.
/// </remarks>
[RequiresUnreferencedCode("Uses reflection to read properties and data annotations.")]
internal sealed class ObjectGraphValidator
{
    // Matches the serialiser's default limit; stops computed properties that endlessly create new objects.
    private const int MaxDepth = 64;

    private readonly PayloadPresence? _presence;
    private readonly List<string> _errors = [];
    private readonly HashSet<object> _visited = new(ReferenceEqualityComparer.Instance);

    private ObjectGraphValidator(PayloadPresence? presence) => _presence = presence;

    /// <summary>Returns the validation errors, limited to supplied properties if presence is given.</summary>
    public static IReadOnlyList<string> Validate(object instance, PayloadPresence? presence = null)
    {
        var validator = new ObjectGraphValidator(presence);
        validator.Visit(instance, "", 0);
        return validator._errors;
    }

    private void Visit(object? value, string path, int depth)
    {
        if (value is null or string || depth > MaxDepth || !_visited.Add(value))
        {
            return;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                Visit(entry.Value, Join(path, entry.Key.ToString()), depth + 1);
            }

            return;
        }

        if (value is IEnumerable items)
        {
            var index = 0;
            foreach (var item in items)
            {
                Visit(item, Join(path, index++.ToString()), depth + 1);
            }

            return;
        }

        // Framework types carry no annotations, and some (such as a relative Uri) have getters that throw.
        var type = value.GetType();
        if (type.IsEnum || type.Namespace is "System" || type.Namespace?.StartsWith("System.", StringComparison.Ordinal) == true)
        {
            return;
        }

        if (_presence is null)
        {
            var results = new List<ValidationResult>();
            Validator.TryValidateObject(value, new ValidationContext(value), results, validateAllProperties: true);
            Report(type, path, results);
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var propertyPath = Join(path, ConfigurationName(property));
            if (!property.CanRead || property.GetIndexParameters().Length > 0 || _presence?.Contains(propertyPath) == false)
            {
                continue;
            }

            var propertyValue = property.GetValue(value);
            if (_presence is not null)
            {
                var results = new List<ValidationResult>();
                Validator.TryValidateProperty(
                    propertyValue, new ValidationContext(value) { MemberName = property.Name }, results);
                Report(type, path, results);
            }

            Visit(propertyValue, propertyPath, depth + 1);
        }
    }

    private void Report(Type type, string path, List<ValidationResult> results) =>
        _errors.AddRange(results.Select(result =>
        {
            var members = string.Join(", ", result.MemberNames.Select(
                name => Join(path, type.GetProperty(name) is { } property ? ConfigurationName(property) : name)));
            return $"{(members.Length > 0 ? members : path)}: {result.ErrorMessage}";
        }));

    private static string ConfigurationName(PropertyInfo property) =>
        property.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name ?? property.Name;

    private static string Join(string path, string? name) => path.Length == 0 ? name ?? "" : $"{path}:{name}";
}
