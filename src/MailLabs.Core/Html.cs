using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace MailLabs;

/// <summary>Turning mail into what is shown: previews, search text, the reader page, quoting for replies.</summary>
public static partial class Html
{
    [GeneratedRegex(@"<(script|style|head|title)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex Blocks();
    [GeneratedRegex(@"<br\s*/?>|</(p|div|tr|li|h\d|blockquote)>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex(@"</t[dh]>", RegexOptions.IgnoreCase)] private static partial Regex Cells();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"src=""data:(image/[\w.+-]+);base64,([A-Za-z0-9+/=]+)""")] private static partial Regex DataImage();
    [GeneratedRegex(@"[ \t ]+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\n\s*\n\s*\n+")] private static partial Regex ManyLines();
    [GeneratedRegex(@"\s+")] private static partial Regex AnySpace();
    [GeneratedRegex(@"(src|background|poster)\s*=\s*[""']?\s*(https?:)?//|url\(\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase)] private static partial Regex Remote();
    [GeneratedRegex(@"<\s*/?\s*(html|body|head|meta|link|base|script|style|iframe|object|embed|form)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Unsafe();
    // An attribute also starts after a slash or right after a closing quote. What stands before it stays: taken out too, it could join its neighbours into a new handler.
    [GeneratedRegex(@"on(?<=([\s""']/*|<[a-z][^\s/>""']*/+)on)\w+\s*=\s*(""[^""]*""|'[^']*'|[^\s>""']*)", RegexOptions.IgnoreCase)] private static partial Regex Handlers();
    [GeneratedRegex(@"\b(https?://[^\s<>""']+)", RegexOptions.IgnoreCase)] private static partial Regex Urls();
    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Images();
    // A page that sends itself elsewhere needs no script and no click: the reader would open that address in the browser just for showing the mail.
    [GeneratedRegex(@"<meta\b[^>]*\bhttp-equiv\s*=\s*[""']?\s*refresh\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Redirects();
    // Invisible pictures: 0 or 1 pixel in either direction, or hidden.
    [GeneratedRegex(@"\b(width|height)\s*=\s*[""']?[01](px)?[""'\s/>]|(width|height)\s*:\s*[01]px|display\s*:\s*none|visibility\s*:\s*hidden", RegexOptions.IgnoreCase)] private static partial Regex Invisible();
    // ponytail: the common open-tracking services by address; a full blocklist (like a browser's) would catch the long tail.
    [GeneratedRegex(@"src\s*=\s*[""']?[^""'\s>]*(mailtrack\.io|list-manage\.com/track|/track/open|/wf/open|mandrillapp\.com/track|sendgrid\.net/(wf|trk)|hubspot\w*\.(com|net)/[^""'\s>]*(open|track)|mailchimp\.com/track|/e/o/|emltrk|mailstat|/pixel[./?]|/open\.(gif|png)|/o\.gif|beacon|getnotify|yesware|bananatag|mixmax\.com/api/track|superhuman\.com/[^""'\s>]*track|streak\.com/[^""'\s>]*track|cirrusinsight|/opened?/)", RegexOptions.IgnoreCase)] private static partial Regex TrackerSrc();

    static bool IsTracker(string img) => TrackerSrc().IsMatch(img) || (Invisible().IsMatch(img) && Remote().IsMatch(img));

    /// <summary>How many open-tracking pictures a message carries: they report when, where and whether you read it.</summary>
    /// <summary>A link without the query parameters that only tell the sender who clicked (utm_*, fbclid, gclid…).</summary>
    public static string CleanLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Query.Length < 2) return url;
        var kept = u.Query[1..].Split('&').Where(p =>
        {
            var k = Uri.UnescapeDataString(p.Split('=')[0]).ToLowerInvariant();
            return !(k.StartsWith("utm_") || k.StartsWith("mc_") || k.StartsWith("_hs") || k.StartsWith("oly_") || TrackingKeys.Contains(k));
        }).ToList();
        if (kept.Count == u.Query[1..].Split('&').Length) return url;
        return new UriBuilder(u) { Query = string.Join('&', kept) }.Uri.AbsoluteUri;
    }
    static readonly HashSet<string> TrackingKeys = ["fbclid", "gclid", "dclid", "gbraid", "wbraid", "msclkid", "yclid", "igshid", "mkt_tok", "vero_id", "vero_conv", "_openstat", "trk", "trkcampaign", "sc_cid", "ttclid", "twclid", "li_fat_id"];

    public static int Trackers(string html) => Images().Matches(html).Count(m => IsTracker(m.Value));

    /// <summary>Tracking pictures taken out, so they stay blocked even when the sender's other pictures are allowed.</summary>
    public static string WithoutTrackers(string html) => Images().Replace(html, m => IsTracker(m.Value) ? "" : m.Value);

    public static string ToText(string html)
    {
        var s = Blocks().Replace(html, "");
        s = Cells().Replace(s, " ");   // a table's columns don't run together
        s = Breaks().Replace(s, "\n");
        s = WebUtility.HtmlDecode(Tags().Replace(s, ""));
        s = Spaces().Replace(s, " ");
        return ManyLines().Replace(s, "\n\n").Trim();
    }

    public static string BodyText(MimeMessage m) => m.TextBody ?? (m.HtmlBody is { } h ? ToText(h) : "");

    public static string Preview(MimeMessage m)
    {
        var s = AnySpace().Replace(BodyText(m), " ").Trim();
        return s.Length > 220 ? s[..220] : s;
    }

    /// <summary>What full-text search indexes for a whole message: its text, capped so one huge newsletter can't bloat the index.</summary>
    public static string TextOf(byte[] raw) => TryParse(raw) is { } m ? TextOf(m) : "";

    public static string TextOf(MimeMessage m)
    {
        var t = BodyText(m);
        return t.Length > 100_000 ? t[..100_000] : t;
    }

    public static MimeMessage Parse(byte[] raw)
    {
        using var s = new MemoryStream(raw);
        return MimeMessage.Load(s);
    }

    /// <summary>Null when it isn't MIME at all.</summary>
    public static MimeMessage? TryParse(byte[]? raw)
    {
        if (raw is null) return null;
        try { return Parse(raw); }
        catch (FormatException) { return null; }
    }

    public static byte[] Bytes(MimeMessage m)
    {
        using var s = new MemoryStream();
        m.WriteTo(s);
        return s.ToArray();
    }

    public static string Initials(string name)
    {
        var parts = name.Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "?",
            1 => char.ToUpperInvariant(parts[0][0]).ToString(),
            _ => $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}",
        };
    }

    static readonly string[] AvatarColors = ["#C4544A", "#D07A2A", "#A88A1E", "#4A944D", "#2B8A86", "#3A73BE", "#6A5CC0", "#A24F9C"];

    /// <summary>The same colour for an address every time, on every run (string.GetHashCode changes per process).</summary>
    public static string AvatarColor(string address)
    {
        uint h = 2166136261;
        foreach (var c in address.ToLowerInvariant()) h = (h ^ c) * 16777619;
        return AvatarColors[h % (uint)AvatarColors.Length];
    }

    public static string Encode(string s) => WebUtility.HtmlEncode(s);

    public static bool HasRemote(string html) => Remote().IsMatch(html);

    // The reading surface (docs/design.md): the system font of either platform, comfortable margins, plain text kept to a
    // readable line length, quotes as a quiet tinted block (no side rule), links in the app's blue.
    const string Font = "'Segoe UI Variable Text','Segoe UI',system-ui,Cantarell,'Noto Sans',sans-serif";
    const string Base = "<meta charset=\"utf-8\"><style>html{color-scheme:light}body{font:14px/1.55 " + Font + ";color:#1d1d1f;margin:20px 28px 32px;word-wrap:break-word;-webkit-font-smoothing:antialiased}img{max-width:100%;height:auto}pre.plain{white-space:pre-wrap;font:inherit;margin:0;max-width:46em}blockquote{margin:10px 0;padding:8px 14px;border:0;border-radius:10px;background:rgba(0,0,0,.04);color:#48484a}blockquote blockquote{padding:6px 8px}blockquote blockquote blockquote{padding:8px 0 0;margin:8px 0 0;background:none;border-radius:0;border-top:1px solid rgba(0,0,0,.12)}a{color:#0068d9}</style>";

    /// <summary>
    /// The page for the reader. Inline (cid:) images are served by the window from the message itself. Notices (Safety's
    /// warnings, later the signature's state) are tinted rounded blocks above the message with an icon, the level shown
    /// by the tint and the icon's colour, like the window's own: blue for info, amber for a warning, red for danger.
    /// Styled inline, so the message's CSS can't hide them. <paramref name="fadeIn"/>: it takes the place of
    /// <see cref="LoadingPage"/>, so it fades in (not when the system turns animations off).
    /// </summary>
    public static string ReaderPage(MimeMessage m, bool remote, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null, bool fadeIn = false)
    {
        var top = Top(notices, fadeIn);
        if (m.HtmlBody is { } h) return top + Redirects().Replace(remote ? WithoutTrackers(h) : h, "").Replace("cid:", "https://mail.local/cid/", StringComparison.OrdinalIgnoreCase);
        return top + "<pre class=\"plain\">" + Linkify(Encode(m.TextBody ?? "")) + "</pre>";
    }

    static string Top(IReadOnlyList<(Safety.Level Level, string Text)>? notices, bool fadeIn) =>
        Base + (Dark ? DarkStyle : "") + (fadeIn ? FadeIn : "") + (Zoom != 100 ? $"<style>html{{zoom:{Zoom}%}}</style>" : "") + Notices(notices);

    /// <summary>A message's text alone (a translation), as the reader shows plain-text mail.</summary>
    public static string TextPage(string text, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null, bool fadeIn = false) =>
        Top(notices, fadeIn) + "<pre class=\"plain\">" + Linkify(Encode(text)) + "</pre>";

    /// <summary><see cref="TextPage"/> as one self-contained document with its security rules, for the Linux app.</summary>
    public static string StandaloneTextPage(string text, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null, bool fadeIn = false) =>
        "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"" + Csp(false).Replace("https://mail.local", "") + "\">" + TextPage(text, notices, fadeIn) + "</html>";

    /// <summary>The message on a dark background (Settings.ReaderDark); the window sets it.</summary>
    public static bool Dark { get; set; }

    // Dark: the whole page turned over (white to black, dark text to light), pictures turned back so they look exactly as
    // sent: invert twice is the picture itself. It works the same on mail that sets its own colours, which a dark stylesheet
    // of our own could not override. Coloured text changes hue (red to cyan); keeping hues with hue-rotate cost the
    // pictures their colours (230,30,30 came back 181,66,66), and pictures were chosen.
    // A picture inside one already turned back (an img in a block with a background picture, an image in an svg) is left
    // alone: turned back twice it would be negative again.
    // ponytail: a picture set as a CSS class's background stays turned over; only inline ones are caught.
    const string Pictures = "img,video,svg,canvas,[background],[style*=background-image],[style*=\"url(\"]";
    const string DarkStyle = "<style>html{filter:invert(1);background:#ececec}" + Pictures + "{filter:invert(1)}:is(" + Pictures + ") :is(" + Pictures + "){filter:none}</style>";

    /// <summary>For the compose editor: puts the dark look on its page or takes it off, without touching what is written.</summary>
    public static string DarkScript(bool dark) =>
        "document.getElementById('ml-dark')?.remove();" + (dark ? "document.head.insertAdjacentHTML('beforeend'," + System.Text.Json.JsonSerializer.Serialize(DarkStyle.Replace("<style>", "<style id=\"ml-dark\">")) + ");" : "");

    /// <summary>The reader's text size in percent (Settings.ReaderZoom); the window sets it.</summary>
    public static int Zoom { get; set; } = 100;

    const string FadeIn = "<style>@keyframes ml-in{from{opacity:0}}@media (prefers-reduced-motion:no-preference){:root{animation:ml-in .16s ease-out}}</style>";

    /// <summary>
    /// The reader's skeleton (docs/design.md), shown when a message is slow to come: a few lines of text as soft grey
    /// capsules with a light band drifting across, still when the system turns animations off. Screen readers hear
    /// <paramref name="label"/>. Nothing in it runs or is fetched (its rules are in the page, for the Linux app's browser).
    /// </summary>
    public static string LoadingPage(string label)
    {
        var sb = new StringBuilder("<!doctype html><meta http-equiv=\"Content-Security-Policy\" content=\"" + LoadingCsp + "\">").Append(Base).Append(Dark ? DarkStyle : "");
        sb.Append("<style>.l{height:10px;border-radius:5px;margin:12px 0;background:linear-gradient(100deg,rgba(0,0,0,.09) 40%,rgba(0,0,0,.045) 50%,rgba(0,0,0,.09) 60%) fixed 0 0/200% 100%}")
          .Append(".g{height:14px}@keyframes ml-shine{from{background-position:100% 0}to{background-position:0 0}}@keyframes ml-in{from{opacity:0}}")
          .Append("@media (prefers-reduced-motion:no-preference){.l{animation:ml-shine 1.6s linear infinite}:root{animation:ml-in .12s ease-out}}</style>")
          .Append("<div role=\"status\" aria-busy=\"true\" aria-label=\"").Append(Encode(label)).Append("\" style=\"margin-top:6px\">");
        foreach (var w in new[] { 34, 0, 96, 100, 90, 62, 0, 98, 86, 44 })
            sb.Append(w == 0 ? "<div class=\"g\"></div>" : $"<div class=\"l\" style=\"width:{w}%\"></div>");
        return sb.Append("</div>").ToString();
    }

    public const string LoadingCsp = "default-src 'none'; style-src 'unsafe-inline'";

    static string Notices(IReadOnlyList<(Safety.Level Level, string Text)>? notices)
    {
        if (notices is not { Count: > 0 }) return "";
        var sb = new StringBuilder();
        foreach (var (level, text) in notices)
        {
            var (tint, ink) = level switch { Safety.Level.Danger => ("rgba(215,0,21,.08)", "#D70015"), Safety.Level.Warning => ("rgba(224,138,0,.11)", "#B86E00"), _ => ("rgba(0,104,217,.08)", "#0068D9") };
            sb.Append($"<div role=\"{(level == Safety.Level.Info ? "note" : "alert")}\" style=\"display:flex!important;visibility:visible!important;position:static!important;align-items:flex-start;gap:10px;background:{tint};border:0;border-radius:12px;padding:10px 14px;margin:0 0 8px;font:13px/1.45 {Font};color:#1d1d1f\">")
              .Append(NoticeIcon(level, ink))
              .Append("<span style=\"flex:1;min-width:0\">").Append(Encode(text)).Append("</span></div>");
        }
        return sb.ToString();
    }

    // The level's symbol, drawn inline (no font needed, so the Linux app shows the same): an i in a circle, an exclamation
    // in a triangle, an exclamation in a circle.
    static string NoticeIcon(Safety.Level level, string ink)
    {
        var shape = level switch
        {
            Safety.Level.Danger => $"<circle cx=\"8\" cy=\"8\" r=\"7\" fill=\"{ink}\"/><rect x=\"7.1\" y=\"3.6\" width=\"1.8\" height=\"5.6\" rx=\".9\" fill=\"#fff\"/><circle cx=\"8\" cy=\"11.6\" r=\"1.05\" fill=\"#fff\"/>",
            Safety.Level.Warning => $"<path d=\"M6.7 1.9a1.5 1.5 0 0 1 2.6 0l5.9 10.4a1.5 1.5 0 0 1-1.3 2.2H2.1a1.5 1.5 0 0 1-1.3-2.2z\" fill=\"{ink}\"/><rect x=\"7.15\" y=\"5.2\" width=\"1.7\" height=\"4.8\" rx=\".85\" fill=\"#fff\"/><circle cx=\"8\" cy=\"12\" r=\"1\" fill=\"#fff\"/>",
            _ => $"<circle cx=\"8\" cy=\"8\" r=\"7\" fill=\"{ink}\"/><rect x=\"7.1\" y=\"6.8\" width=\"1.8\" height=\"5.6\" rx=\".9\" fill=\"#fff\"/><circle cx=\"8\" cy=\"4.5\" r=\"1.05\" fill=\"#fff\"/>",
        };
        return $"<svg width=\"16\" height=\"16\" viewBox=\"0 0 16 16\" aria-hidden=\"true\" style=\"flex:none;margin-top:1px\">{shape}</svg>";
    }

    /// <summary>
    /// The reader page as one self-contained document, for a browser with no server behind it (the Linux app): inline
    /// pictures as data: URIs and the security rules as a meta tag, so nothing runs and nothing is fetched unless allowed.
    /// </summary>
    public static string StandalonePage(MimeMessage m, bool remote, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null, bool fadeIn = false) =>
        "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"" + Csp(remote).Replace("https://mail.local", "") + "\">" +
        WithDataImages(m, ReaderPage(m, remote, notices, fadeIn).Replace("https://mail.local/cid/", "cid:")) + "</html>";

    /// <summary>cid: pictures of the message as data: URIs.</summary>
    public static string WithDataImages(MimeMessage m, string html)
    {
        foreach (var p in m.BodyParts.OfType<MimePart>().Where(p => p.ContentId is not null && p.Content is not null))
        {
            using var ms = new MemoryStream();
            p.Content!.DecodeTo(ms);
            html = html.Replace("cid:" + p.ContentId!.Trim('<', '>'), $"data:{p.ContentType.MimeType};base64,{Convert.ToBase64String(ms.ToArray())}", StringComparison.OrdinalIgnoreCase);
        }
        return html;
    }

    static string Linkify(string encoded) => Urls().Replace(encoded, "<a href=\"$1\">$1</a>");

    /// <summary>
    /// The browser rules for a message: no scripts at all, nothing fetched from the internet unless the reader allowed
    /// remote content for it (tracking pixels are how senders learn you opened their mail).
    /// </summary>
    public static string Csp(bool remote) => (remote
        ? "default-src 'none'; img-src https://mail.local data: https: http:; style-src 'unsafe-inline' https://mail.local https: http:; font-src data: https:; media-src https://mail.local https:"
        : "default-src 'none'; img-src https://mail.local data:; style-src 'unsafe-inline' https://mail.local; font-src data:; media-src https://mail.local")
        + "; form-action 'none'";   // a sign-in form inside a mail sends nothing anywhere: default-src doesn't cover forms

    /// <summary>A message's body as HTML that is safe to paste into the compose editor: no document tags, styles, scripts or handlers.</summary>
    public static string Quotable(MimeMessage m)
    {
        if (m.HtmlBody is { } h) return Safe(h);
        return "<div style=\"white-space:pre-wrap\">" + Linkify(Encode(m.TextBody ?? "")) + "</div>";
    }

    /// <summary>HTML from somewhere else as something the compose editor can hold: no document tags, styles, scripts or handlers.</summary>
    public static string Safe(string html) => Handlers().Replace(Unsafe().Replace(Blocks().Replace(html, ""), ""), "");

    /// <summary>
    /// What the editor holds as a message body: its pictures (pasted, inserted, the signature's logo), kept as data:
    /// URIs while writing, travel as inline parts (cid:), which every mail app shows; data: URIs many don't. The plain
    /// text copy is made from the same HTML.
    /// </summary>
    public static void SetBody(BodyBuilder bb, string html, string font = "'Segoe UI',sans-serif")
    {
        int n = 0;
        html = DataImage().Replace(html, match =>
        {
            var type = ContentType.Parse(match.Groups[1].Value);
            var res = bb.LinkedResources.Add($"image{++n}.{type.MediaSubtype}", Convert.FromBase64String(match.Groups[2].Value), type);
            res.ContentId = MimeKit.Utils.MimeUtils.GenerateMessageId();
            return $"src=\"cid:{res.ContentId}\"";
        });
        bb.HtmlBody = $"<!doctype html><html><head><meta charset=\"utf-8\"></head><body style=\"font-family:{font};font-size:14px\">" + html + "</body></html>";
        bb.TextBody = ToText(html);
    }

    /// <summary>The compose editor: an editable page; the window drives formatting through ExecuteScriptAsync.</summary>
    public static string ComposePage(string bodyHtml, bool dark = false) =>
        "<!doctype html><html><head>" + Base.Replace("margin:20px 28px 32px", "margin:0") +
        (dark ? DarkStyle.Replace("<style>", "<style id=\"ml-dark\">") : "") +   // dark from its first frame, no white flash before DarkScript
        "<style>#ed{min-height:calc(100vh - 32px);padding:16px 20px;outline:none}</style></head><body><div id=\"ed\" contenteditable=\"true\" spellcheck=\"true\">" +
        bodyHtml + "</div></body></html>";
}
