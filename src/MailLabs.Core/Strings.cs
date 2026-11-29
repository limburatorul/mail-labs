using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace MailLabs;

/// <summary>
/// The interface's words in the language the user picked, as in Event Labs.
///
/// English is both the source text and the key: a translation is a file mapping each English string to its own,
/// shipped inside MailLabs.Core as <c>Lang/&lt;code&gt;.json</c>, so the Windows and Linux apps share them. Anything a
/// translation lacks stays in English, so a new string is never shown blank, at worst untranslated. The check program
/// fails when a language misses a string or changes its <c>{0}</c> places.
/// </summary>
public static class Strings
{
    const string Prefix = "MailLabs.Lang.";
    /// <summary>The entry a translation names its own language under, as the language list shows it.</summary>
    public const string NameKey = "_language";

    static Dictionary<string, string> words = new();

    /// <summary>The setting the current words were loaded for: <c>auto</c> or a language code.</summary>
    public static string Setting { get; private set; } = "auto";
    /// <summary>The language shown: "en" when there is no translation for the one asked for.</summary>
    public static string Code { get; private set; } = "en";

    /// <summary>Every language the app can show, English first, as (code, name in that language).</summary>
    public static IReadOnlyList<(string Code, string Name)> Available { get; } = FindLanguages();

    public static void Use(string? setting)
    {
        Setting = string.IsNullOrEmpty(setting) ? "auto" : setting;
        string code = Setting == "auto" ? CodeFor(CultureInfo.CurrentUICulture) : Setting;
        var read = Read(code);
        words = read ?? new();
        Code = read is null ? "en" : code;
    }

    /// <summary>The translation a system language takes: its two letters, except Traditional Chinese (Taiwan, Hong Kong, Macao, or any zh-Hant).</summary>
    public static string CodeFor(CultureInfo culture)
    {
        for (var c = culture; !string.IsNullOrEmpty(c.Name); c = c.Parent)
            if (c.Name.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-Hant";
        return culture.TwoLetterISOLanguageName;
    }

    /// <summary>The culture name text is drawn for, so Chinese gets Chinese glyph shapes rather than Japanese ones.</summary>
    public static string TextLanguage => Code switch { "zh" => "zh-CN", "zh-Hant" => "zh-TW", var c => c };

    /// <summary>The culture a chosen language writes dates, times and numbers in: its main country's; Chinese by its script.</summary>
    public static string CultureFor(string code) => code switch
    {
        "en" => "en-US", "de" => "de-DE", "es" => "es-ES", "fr" => "fr-FR", "it" => "it-IT", "ja" => "ja-JP", "pl" => "pl-PL", "ru" => "ru-RU", "tr" => "tr-TR",
        "zh" => "zh-CN", "zh-Hant" => "zh-TW", _ => code,
    };

    /// <summary>
    /// With a language chosen in Settings, dates and times follow it ("ddd d MMM", the clock), on every thread: called
    /// once at startup, after <see cref="Use"/>. "auto" leaves the system's regional settings alone. So does a choice
    /// that is already the language of those settings: German on an Austrian system keeps Austria's formats.
    /// </summary>
    public static void UseCulture()
    {
        if (Setting == "auto") return;
        var culture = CultureInfo.GetCultureInfo(CultureFor(Code));
        CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
        if (CodeFor(CultureInfo.CurrentCulture) != Code) CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = culture;
    }

    /// <summary>"Sat 28 Nov, 5:30 PM": the day, then the clock as the culture writes it. (A "t" inside a longer format is only the first letter of AM/PM.)</summary>
    public static string DayAndTime(DateTime d, string day = "ddd d MMM") => d.ToString(day, CultureInfo.CurrentCulture) + ", " + d.ToString("t", CultureInfo.CurrentCulture);

    public static string T(string english) => words.TryGetValue(english, out string? word) ? word : english;

    /// <summary>A sentence with values in it: the translation keeps the <c>{0}</c> places of the English.</summary>
    public static string T(string english, params object?[] values) => string.Format(CultureInfo.CurrentCulture, T(english), values);

    /// <summary>
    /// A count with its noun: "1 message", "5 messages". The plural English is the key; a translation gives its forms
    /// separated by | in the order its language needs: two for German, Italian, Spanish and French (one | many), three
    /// for Russian and Polish (1 | 2-4 | 5 and more), one for Japanese, Chinese and Turkish. {0} is the count.
    /// </summary>
    public static string N(long count, string one, string many)
    {
        if (!words.TryGetValue(many, out string? forms)) return string.Format(CultureInfo.CurrentCulture, count == 1 ? one : many, count);
        string[] f = forms.Split('|');
        return string.Format(CultureInfo.CurrentCulture, f[Math.Min(PluralForm(Code, count), f.Length - 1)], count);
    }

    /// <summary>Which of a language's plural forms a number takes (CLDR's rules for the languages shipped).</summary>
    public static int PluralForm(string code, long n)
    {
        n = Math.Abs(n);
        return code switch
        {
            "ja" or "zh" or "zh-Hant" or "ko" or "tr" => 0,
            "ru" or "uk" => n % 10 == 1 && n % 100 != 11 ? 0 : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? 1 : 2,
            "pl" => n == 1 ? 0 : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? 1 : 2,
            "fr" or "pt" => n <= 1 ? 0 : 1,
            _ => n == 1 ? 0 : 1,
        };
    }

    static IReadOnlyList<(string, string)> FindLanguages()
    {
        var found = new List<(string, string)>();
        foreach (string resource in Assembly.GetExecutingAssembly().GetManifestResourceNames())
        {
            if (!resource.StartsWith(Prefix, StringComparison.Ordinal) || !resource.EndsWith(".json", StringComparison.Ordinal)) continue;
            string code = resource[Prefix.Length..^".json".Length];
            if (Read(code) is { } read && read.TryGetValue(NameKey, out string? name)) found.Add((code, name));
        }
        return found.OrderBy(l => l.Item1, StringComparer.Ordinal).Prepend(("en", "English")).ToList();
    }

    /// <summary>A language's words as shipped; null when there is no such translation.</summary>
    public static Dictionary<string, string>? Read(string code)
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Prefix + code + ".json");
        return stream is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
    }
}
