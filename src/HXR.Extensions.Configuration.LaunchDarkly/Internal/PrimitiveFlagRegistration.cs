using System.Globalization;
using LaunchDarkly.Sdk;
using LaunchDarkly.Sdk.Server.Interfaces;

namespace HXR.Extensions.Configuration.LaunchDarkly.Internal;

internal enum FlagValueKind
{
    Bool,
    Int,
    Double,
    String,
}

/// <summary>A flag that maps to a single configuration key.</summary>
internal sealed class PrimitiveFlagRegistration(
    string flagKey, Context context, string configKey, FlagValueKind kind, LdValue defaultValue,
    Func<LdValue, string?>? validate = null)
    : FlagRegistration(flagKey, context)
{
    public override IReadOnlyDictionary<string, string?> InitialValues =>
        defaultValue.IsNull ? NoValues : Single(defaultValue);

    public override IReadOnlyDictionary<string, string?>? Evaluate(ILdClient client, FlagLog log)
    {
        var read = TryGetValue(client, log, defaultValue, out var value);
        if (read is FlagRead.Failed)
        {
            // An outage keeps the last value: the default only before any value was accepted.
            return null;
        }

        if (read is FlagRead.Value)
        {
            if (Matches(value))
            {
                // A rejected value keeps the previous one: the default only before any value was accepted.
                if (!RunValidator(validate, value, log))
                {
                    return null;
                }

                log.Applied(FlagKey);
                return Single(value);
            }

            log.WrongType(FlagKey, kind.ToString(), value.Type.ToString());
        }

        return defaultValue.IsNull ? NoValues : Single(defaultValue);
    }

    private Dictionary<string, string?> Single(LdValue value) => new() { [configKey] = Format(value) };

    private bool Matches(LdValue value) => kind switch
    {
        FlagValueKind.Bool => value.Type is LdValueType.Bool,
        FlagValueKind.Int => value.IsNumber && double.IsInteger(value.AsDouble)
            && value.AsDouble is >= int.MinValue and <= int.MaxValue,
        FlagValueKind.Double => value.IsNumber,
        _ => value.IsString,
    };

    private static string Format(LdValue value) => value.Type switch
    {
        LdValueType.Bool => value.AsBool.ToString(),
        LdValueType.Number => FormatNumber(value.AsDouble),
        _ => value.AsString,
    };

    /// <summary>Formats a number so that it round-trips and exact integers never use exponents.</summary>
    internal static string FormatNumber(double number)
    {
        const double maxExactInteger = 1L << 53;
        return double.IsInteger(number) && Math.Abs(number) <= maxExactInteger
            ? ((long)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString("R", CultureInfo.InvariantCulture);
    }
}
