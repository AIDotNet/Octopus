using System.Diagnostics.CodeAnalysis;

namespace Octopus.Mobile.Localization;

/// <summary>
/// Texts whose first value is a text itself (a name, a path). The generated <c>Format(key, language, args)</c> would
/// take that one for the language, fill the text with what is left, and mostly throw; these overloads are the better
/// match. For a certain language call it with the values in an array.
/// </summary>
public static partial class MobileLangResources
{
    public static string Format(MobileLangResourceKind key, string? value) => Format(key, [value]);

    public static string Format(MobileLangResourceKind key, string? value, object? second) => Format(key, [value, second]);

    public static string Format(MobileLangResourceKind key, string? value, object? second, object? third) => Format(key, [value, second, third]);

    [SuppressMessage("Design", "CA1025:Replace repetitive arguments with params array", Justification = "That overload is the one these keep calls away from.")]
    public static string Format(MobileLangResourceKind key, string? value, object? second, object? third, object? fourth) =>
        Format(key, [value, second, third, fourth]);
}
