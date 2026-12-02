using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailLabs;

/// <summary>
/// Every word the app shows is English in the source and looked up at run time. This reads the source for those
/// strings, the same way the app marks them, and holds every translation to them:
///
///   T("…")  T("… {0}", x)        in code
///   N(count, "one", "many")      a count with its noun; "many" is the key, a translation gives its plural forms with |
///   /*T*/ "…"                    a constant that is shown translated somewhere else
///   {local:T '…'}                in XAML
///
/// in the Windows app (src/MailLabs), the Linux app (src/MailLabs.Linux), the Android app (src/MailLabs.Android) and the core they share; one key per English string.
///
///   dotnet run --project tests/MailLabs.Check -- --strings out.json    writes the list, for a translator
/// </summary>
static class StringsCheck
{
    const string Literal = @"""((?:[^""\\]|\\.)*)""";

    public static string[] SourceFolders()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "MailLabs.slnx")))
                return new[] { "MailLabs", "MailLabs.Linux", "MailLabs.Android", "MailLabs.Core" }.Select(p => Path.Combine(dir.FullName, "src", p)).ToArray();
        throw new DirectoryNotFoundException("MailLabs.slnx not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The app's strings: the plain ones, and the plural keys (which a translation answers with forms).</summary>
    public static (SortedSet<string> Plain, SortedSet<string> Plural, List<string> Problems) Collect()
    {
        var plain = new SortedSet<string>(StringComparer.Ordinal);
        var plural = new SortedSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        string[] folders = SourceFolders();

        foreach (string file in folders.SelectMany(f => Directory.GetFiles(f, "*.cs")))
        {
            string code = File.ReadAllText(file), name = Path.GetFileName(file);
            if (name == "Strings.cs") continue;   // its own T and N are the definitions
            foreach (Match m in Regex.Matches(code, @"\bT\(\s*" + Literal)) plain.Add(Regex.Unescape(m.Groups[1].Value));
            foreach (Match m in Regex.Matches(code, @"/\*T\*/\s*" + Literal)) plain.Add(Regex.Unescape(m.Groups[1].Value));
            foreach (Match m in Regex.Matches(code, @"\bN\([^;]*?,\s*" + Literal + @"\s*,\s*" + Literal + @"\s*\)")) plural.Add(Regex.Unescape(m.Groups[2].Value));
            // a string built before it reaches T can't be found here, so it could never be translated
            foreach (Match m in Regex.Matches(code, @"\b[TN]\(\s*\$""")) problems.Add($"{name}: an interpolated string is passed to T or N: use T(\"… {{0}}\", value)");
        }
        foreach (string file in folders.SelectMany(f => Directory.GetFiles(f, "*.xaml").Concat(Directory.GetFiles(f, "*.axaml"))))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{local:T '((?:[^'\\]|\\.)*)'\}"))
                plain.Add(WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1")));
        return (plain, plural, problems);
    }

    public static int Export(string path)
    {
        var (plain, plural, problems) = Collect();
        foreach (string p in problems) Console.WriteLine("PROBLEM  " + p);
        var skeleton = new Dictionary<string, string> { [Strings.NameKey] = "" };
        foreach (string key in plural) skeleton[key] = "<plural forms, separated by |>";
        foreach (string key in plain) skeleton.TryAdd(key, "");
        File.WriteAllText(path, JsonSerializer.Serialize(skeleton, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Console.WriteLine($"{plain.Count} strings and {plural.Count} plural ones written to {path}");
        return problems.Count == 0 ? 0 : 1;
    }

    // Placeholders take numbers ({0:N0}, {0:0}) or dates ({0:t}, {0:f}): a translation is broken only if it fails with both.
    static readonly DateTime Sample = new(2026, 11, 29, 14, 30, 0);

    static readonly Dictionary<string, int> PluralForms = new() { ["ja"] = 1, ["zh"] = 1, ["zh-Hant"] = 1, ["ko"] = 1, ["tr"] = 1, ["ru"] = 3, ["uk"] = 3, ["pl"] = 3 };

    static string Places(string s) => string.Join(",", Regex.Matches(s, @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).Distinct().Order());

    public static void Run(Action<bool, string> check)
    {
        var (plain, plural, problems) = Collect();
        check(problems.Count == 0, problems.Count == 0 ? $"strings: {plain.Count} strings and {plural.Count} plural ones found in the source" : "strings: " + string.Join("; ", problems));

        var languages = Strings.Available.Where(l => l.Code != "en").ToList();
        check(languages.Count > 0, $"strings: translations shipped: {string.Join(", ", languages.Select(l => $"{l.Name} ({l.Code})"))}");
        foreach (var (code, name) in languages)
        {
            var words = Strings.Read(code)!;
            string Some(IEnumerable<string> keys) => string.Join(" | ", keys.Take(4).Select(k => k.Length > 50 ? k[..50] + "…" : k));

            var missing = plain.Concat(plural).Where(k => !words.TryGetValue(k, out string? w) || string.IsNullOrWhiteSpace(w)).ToList();
            check(missing.Count == 0, missing.Count == 0 ? $"strings {code}: every string is translated" : $"strings {code}: {missing.Count} not translated: {Some(missing)}");

            var stale = words.Keys.Where(k => !k.StartsWith('_') && !plain.Contains(k) && !plural.Contains(k)).ToList();
            check(stale.Count == 0, stale.Count == 0 ? $"strings {code}: nothing left over from strings the app no longer has" : $"strings {code}: {stale.Count} for strings that are gone: {Some(stale)}");

            // a translation that drops or invents a {0} would crash string.Format, or show the wrong value
            var wrongPlaces = plain.Where(k => words.TryGetValue(k, out string? w) && Places(w) != Places(k))
                .Concat(plural.Where(k => words.TryGetValue(k, out string? w) && w.Split('|').Any(form => Places(form) != Places(k)))).ToList();
            check(wrongPlaces.Count == 0, wrongPlaces.Count == 0 ? $"strings {code}: every translation keeps the {{0}} places of the English" : $"strings {code}: {wrongPlaces.Count} change the {{0}} places: {Some(wrongPlaces)}");

            int forms = PluralForms.GetValueOrDefault(code, 2);
            var wrongForms = plural.Where(k => words.TryGetValue(k, out string? w) && w.Split('|').Length != forms).ToList();
            check(wrongForms.Count == 0, wrongForms.Count == 0 ? $"strings {code}: plural strings have the {forms} form(s) the language needs" : $"strings {code}: {wrongForms.Count} without {forms} plural form(s): {Some(wrongForms)}");

            var broken = plain.Where(k => words.TryGetValue(k, out string? w) && Throws(() => string.Format(w, 1, 2, 3, 4)) && Throws(() => string.Format(w, Sample, Sample, Sample, Sample))).ToList();
            check(broken.Count == 0, broken.Count == 0 ? $"strings {code}: every translation is a valid format" : $"strings {code}: {broken.Count} are not a valid format (a stray brace?): {Some(broken)}");
        }

        // plural rules, on the languages that have more than "one, many"
        check(new long[] { 1, 21, 101 }.All(n => Strings.PluralForm("ru", n) == 0) && new long[] { 2, 3, 4, 22, 104 }.All(n => Strings.PluralForm("ru", n) == 1)
           && new long[] { 0, 5, 11, 12, 14, 20, 111, 112 }.All(n => Strings.PluralForm("ru", n) == 2), "plurals: Russian takes 1, 2-4 and 5+ by the last digits, with 11-14 apart");
        check(Strings.PluralForm("ja", 1) == 0 && Strings.PluralForm("ja", 7) == 0 && Strings.PluralForm("de", 1) == 0 && Strings.PluralForm("de", 0) == 1 && Strings.PluralForm("it", 2) == 1,
              "plurals: Japanese has one form, German and Italian two");
        check(new long[] { 2, 3, 4, 22 }.All(n => Strings.PluralForm("pl", n) == 1) && new long[] { 0, 5, 12, 13, 21, 112 }.All(n => Strings.PluralForm("pl", n) == 2) && Strings.PluralForm("pl", 1) == 0
           && Strings.PluralForm("fr", 0) == 0 && Strings.PluralForm("fr", 2) == 1 && Strings.PluralForm("es", 0) == 1 && Strings.PluralForm("zh-Hant", 5) == 0,
              "plurals: Polish 1, 2-4 and the rest (21 too), French puts 0 with 1, Spanish doesn't, Chinese has one form");
        check(Strings.CodeFor(new System.Globalization.CultureInfo("zh-TW")) == "zh-Hant" && Strings.CodeFor(new System.Globalization.CultureInfo("zh-HK")) == "zh-Hant"
           && Strings.CodeFor(new System.Globalization.CultureInfo("zh-CN")) == "zh" && Strings.CodeFor(new System.Globalization.CultureInfo("pt-BR")) == "pt",
              "strings: Taiwan and Hong Kong get Traditional Chinese, China Simplified");
        // dates and times follow a chosen language
        var cultures = Strings.Available.Select(l => (l.Code, Culture: System.Globalization.CultureInfo.GetCultureInfo(Strings.CultureFor(l.Code)))).ToList();
        check(cultures.All(c => !c.Culture.IsNeutralCulture && Strings.CodeFor(c.Culture) == c.Code) && Strings.CultureFor("zh") == "zh-CN" && Strings.CultureFor("zh-Hant") == "zh-TW" && Strings.CultureFor("de") == "de-DE",
              "culture: every language shipped has a country's culture of its own for dates and times: " + string.Join(" ", cultures.Select(c => c.Culture.Name)));
        var (was, wasUi) = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        var day = new DateTime(2026, 11, 29, 14, 30, 0);
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ro-RO");
        Strings.Use("de"); Strings.UseCulture();
        bool german = System.Globalization.CultureInfo.CurrentCulture.Name == "de-DE" && System.Globalization.CultureInfo.DefaultThreadCurrentCulture?.Name == "de-DE" && day.ToString("ddd d MMM").StartsWith("So") && day.ToString("dddd") == "Sonntag" && day.ToString("t") == "14:30";   // "So 29 Nov", with or without dots by the system's data
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-AT");
        Strings.UseCulture();
        bool austrian = System.Globalization.CultureInfo.CurrentCulture.Name == "de-AT" && System.Globalization.CultureInfo.CurrentUICulture.Name == "de-DE";
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ro-RO");
        Strings.Use("zh-Hant"); Strings.UseCulture();
        bool taiwan = System.Globalization.CultureInfo.CurrentCulture.Name == "zh-TW";
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ro-RO");
        System.Globalization.CultureInfo.CurrentUICulture = wasUi;
        Strings.Use("auto"); Strings.UseCulture();
        bool alone = System.Globalization.CultureInfo.CurrentCulture.Name == "ro-RO";
        (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (was, wasUi);
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = null;
        Strings.Use("auto");
        check(german && austrian && taiwan && alone, $"culture: a chosen language brings its dates and times (German {german}, Traditional Chinese {taiwan}), keeps the region when the system already speaks it ({austrian}); auto leaves the system's alone ({alone})");
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        var when = Strings.DayAndTime(new DateTime(2026, 11, 28, 17, 0, 0));
        System.Globalization.CultureInfo.CurrentCulture = was;
        check(when == "Sat 28 Nov, 5:00 PM" || when == "Sat 28 Nov, 5:00 PM", $"dates: a day with its time has the whole time, not the first letter of PM ({when})");
        check(Strings.N(1, "{0:N0} message", "{0:N0} messages") == "1 message" && Strings.N(5, "{0:N0} message", "{0:N0} messages") == "5 messages" && Strings.T("no such string") == "no such string",
              "strings: with no translation loaded the English shows, singular and plural");

        static bool Throws(Action act)
        {
            try { act(); return false; } catch (FormatException) { return true; }
        }
    }
}
