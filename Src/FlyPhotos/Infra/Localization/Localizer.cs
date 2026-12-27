using FlyPhotos.Core;
using Microsoft.Windows.Globalization;
using NLog;
using System;
using System.Linq;

namespace FlyPhotos.Infra.Localization;

internal class Localizer
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private const string DefaultLang = "en-US";

    public static bool IsRtl(string language) =>
        !string.IsNullOrEmpty(language) && language.StartsWith("ar", StringComparison.OrdinalIgnoreCase);

    public static string ApplyLanguage(string currentLang)
    {
        try
        {
            // 1. If a valid, non-default setting exists, use it.
            if (!string.IsNullOrEmpty(currentLang) && currentLang != "Default" && Constants.SupportedLanguages.Contains(currentLang))
            {
                ApplicationLanguages.PrimaryLanguageOverride = currentLang;
                return currentLang;
            }
            // 2. Get the language the Framework decided to use (Result of OS preferences + App Resources)
            // ApplicationLanguages.Languages[0] is the "winner" determined by Windows.
            var resolved = ApplicationLanguages.Languages[0];
            // 3. Match it to a supported language; en-US if none is close
            var finalLanguage = Match(resolved) ?? DefaultLang;
            // 4. Apply and Save
            ApplicationLanguages.PrimaryLanguageOverride = finalLanguage;
            return finalLanguage;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error applying language settings. Defaulting to en-US");
            ApplicationLanguages.PrimaryLanguageOverride = DefaultLang;
            return DefaultLang;
        }
    }

    /// <summary>The supported language closest to <paramref name="language"/> (a BCP-47 tag), or null.</summary>
    internal static string Match(string language)
    {
        var exact = Constants.SupportedLanguages.FirstOrDefault(l => l.Equals(language, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        var parts = language.Split('-');
        bool Has(string part) => parts.Contains(part, StringComparer.OrdinalIgnoreCase);
        // The whole language code is compared, so "fil" doesn't match "fi".
        bool IsLanguage(string code) => parts[0].Equals(code, StringComparison.OrdinalIgnoreCase);
        // Traditional Chinese: by script, or by region when Windows gives no script (zh-HK).
        if (IsLanguage("zh") && !Has("Hans") && (Has("Hant") || Has("TW") || Has("HK") || Has("MO"))) return "zh-TW";
        return Constants.SupportedLanguages.FirstOrDefault(l => IsLanguage(l.Split('-')[0]));
    }
}