using System.Globalization;

namespace Octopus.Mobile.Localization;

/// <summary>The language the app shows and the notice pages and view models rebuild their texts on.</summary>
public static class MobileLanguage
{
    private static string s_current = "zh-CN";

    /// <summary>Raised on the UI thread after the texts of the new language are in place.</summary>
    public static event Action? Changed;

    public static string Current => s_current;

    /// <summary>For dates and numbers: the app's language, which may not be the system's.</summary>
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(s_current);

    public static bool IsChinese => s_current.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static void Set(string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        if (!MobileLangResources.TrySetLanguage(tag) || string.Equals(s_current, tag, StringComparison.OrdinalIgnoreCase)) return;
        s_current = tag;
        Changed?.Invoke();
    }
}
