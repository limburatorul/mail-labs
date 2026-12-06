using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// A message translated by DeepL, with the user's own API key (Settings.DeepLKey; none ships with the app). Only when
/// the user presses Translate, and only the message's text: not its sender, recipients, pictures or attachments.
/// A free key (ending in ":fx") goes to DeepL's free server, any other to the Pro one.
/// </summary>
public static class DeepL
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>DeepL takes a request of 128 KiB at most; this leaves room for the JSON around the text.</summary>
    public const int MaxBytes = 120_000;

    /// <summary>DeepL's code for one of the app's languages (Strings.Code).</summary>
    public static string Target(string code) => code switch { "en" => "EN-US", "zh" => "ZH-HANS", "zh-Hant" => "ZH-HANT", var c => c.ToUpperInvariant() };

    public static Uri Endpoint(string key) => new(key.Trim().EndsWith(":fx", StringComparison.Ordinal)
        ? "https://api-free.deepl.com/v2/translate" : "https://api.deepl.com/v2/translate");

    /// <summary>A language DeepL names ("DE", "EN"), by its own name ("Deutsch", "English").</summary>
    public static string LanguageName(string code)
    {
        try { var c = CultureInfo.GetCultureInfo(code.ToLowerInvariant()); return c.NativeName.Length > 0 && !c.NativeName.StartsWith("Unknown", StringComparison.Ordinal) ? c.NativeName : code; }
        catch (CultureNotFoundException) { return code; }
    }

    sealed record Request([property: JsonPropertyName("text")] string[] Text, [property: JsonPropertyName("target_lang")] string TargetLang);
    sealed record Reply([property: JsonPropertyName("translations")] Item[]? Translations);
    sealed record Item([property: JsonPropertyName("text")] string? Text, [property: JsonPropertyName("detected_source_language")] string? From);

    /// <summary>The text in <paramref name="target"/> (DeepL's code) and the language it was in, or a sentence saying why not.</summary>
    public static async Task<(string? Text, string? From, string? Error)> Translate(string? key, string text, string target)
    {
        if (string.IsNullOrWhiteSpace(key)) return (null, null, T("To translate, add your DeepL API key in Settings, under Privacy."));
        if (text.Trim().Length == 0) return (null, null, T("This message has no text to translate."));
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) return (null, null, T("This message is too long for DeepL to translate in one go."));
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(key)) { Content = JsonContent.Create(new Request([text], target)) };
        req.Headers.TryAddWithoutValidation("Authorization", "DeepL-Auth-Key " + key.Trim());
        try
        {
            using var res = await http.SendAsync(req);
            if (!res.IsSuccessStatusCode) return (null, null, (int)res.StatusCode switch
            {
                401 or 403 => T("DeepL didn't accept the API key. Check it in Settings, under Privacy."),
                456 => T("Your DeepL character allowance is used up."),
                429 or 529 or 503 => T("DeepL is busy. Try again in a moment."),
                413 => T("This message is too long for DeepL to translate in one go."),
                var n => T("DeepL couldn't translate the message (error {0}).", n),
            });
            var reply = await res.Content.ReadFromJsonAsync<Reply>();
            return reply?.Translations is [{ Text: { } t } first, ..] ? (t, first.From, null) : (null, null, T("DeepL's answer had no translation in it."));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return (null, null, T("Couldn't reach DeepL. Check the connection and try again.")); }
        catch (System.Text.Json.JsonException) { return (null, null, T("DeepL's answer had no translation in it.")); }
    }
}
