namespace HXR.Extensions.Configuration.LaunchDarkly;

/// <summary>How strictly a JSON flag's value is checked before it is applied.</summary>
/// <remarks>In every mode the value must still deserialise to the flag's type.</remarks>
public enum JsonFlagValidation
{
    /// <summary>The value must be complete and satisfy every data annotation.</summary>
    Full,

    /// <summary>
    /// The value may be incomplete, so that other configuration sources can supply the rest. Annotations
    /// are checked only on properties that are present. Checks that need the whole object, meaning
    /// type-level attributes and <see cref="System.ComponentModel.DataAnnotations.IValidatableObject"/>,
    /// are skipped.
    /// </summary>
    Partial,

    /// <summary>The value may be incomplete and data annotations are not checked.</summary>
    None,
}
