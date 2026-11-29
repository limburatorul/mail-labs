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
    [GeneratedRegex(@"\son\w+\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)] private static partial Regex Handlers();
    [GeneratedRegex(@"\b(https?://[^\s<>""']+)", RegexOptions.IgnoreCase)] private static partial Regex Urls();
    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Images();
    // Invisible pictures: 0 or 1 pixel in either direction, or hidden.
    [GeneratedRegex(@"\b(width|height)\s*=\s*[""']?[01](px)?[""'\s/>]|(width|height)\s*:\s*[01]px|display\s*:\s*none|visibility\s*:\s*hidden", RegexOptions.IgnoreCase)] private static partial Regex Invisible();
    // ponytail: the common open-tracking services by address; a full blocklist (like a browser's) would catch the long tail.
    [GeneratedRegex(@"src\s*=\s*[""']?[^""'\s>]*(mailtrack\.io|list-manage\.com/track|/track/open|/wf/open|mandrillapp\.com/track|sendgrid\.net/(wf|trk)|hubspot\w*\.(com|net)/[^""'\s>]*(open|track)|mailchimp\.com/track|/e/o/|emltrk|mailstat|/pixel[./?]|/open\.(gif|png)|/o\.gif|beacon|getnotify|yesware|bananatag|mixmax\.com/api/track|superhuman\.com/[^""'\s>]*track|streak\.com/[^""'\s>]*track|cirrusinsight|/opened?/)", RegexOptions.IgnoreCase)] private static partial Regex TrackerSrc();

    static bool IsTracker(string img) => TrackerSrc().IsMatch(img) || (Invisible().IsMatch(img) && Remote().IsMatch(img));

    /// <summary>How many open-tracking pictures a message carries: they report when, where and whether you read it.</summary>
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

    public static string Encode(string s) => WebUtility.HtmlEncode(s);

    public static bool HasRemote(string html) => Remote().IsMatch(html);

    const string Base = "<meta charset=\"utf-8\"><style>html{color-scheme:light}body{font:14px/1.5 'Segoe UI Variable Text','Segoe UI',sans-serif;color:#1d1d1f;margin:18px 22px;word-wrap:break-word}img{max-width:100%;height:auto}pre.plain{white-space:pre-wrap;font:inherit;margin:0}blockquote{margin:0 0 0 4px;padding-left:12px;border-left:3px solid #c8d3e0;color:#555}a{color:#0068d9}</style>";

    /// <summary>
    /// The page for the reader. Inline (cid:) images are served by the window from the message itself. Notices (Safety's
    /// warnings, later the signature's state) are banners above the message, coloured by level like the window's own:
    /// blue for info, amber for a warning, red for danger. Styled inline, so the message's CSS can't hide them.
    /// </summary>
    public static string ReaderPage(MimeMessage m, bool remote, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null)
    {
        var top = Base + Notices(notices);
        if (m.HtmlBody is { } h) return top + (remote ? WithoutTrackers(h) : h).Replace("cid:", "https://mail.local/cid/", StringComparison.OrdinalIgnoreCase);
        return top + "<pre class=\"plain\">" + Linkify(Encode(m.TextBody ?? "")) + "</pre>";
    }

    static string Notices(IReadOnlyList<(Safety.Level Level, string Text)>? notices)
    {
        if (notices is not { Count: > 0 }) return "";
        var sb = new StringBuilder();
        foreach (var (level, text) in notices)
        {
            var (tint, edge) = level switch { Safety.Level.Danger => ("rgba(215,0,21,.08)", "#D70015"), Safety.Level.Warning => ("rgba(224,138,0,.08)", "#E08A00"), _ => ("rgba(0,104,217,.08)", "#0068D9") };
            sb.Append($"<div role=\"{(level == Safety.Level.Info ? "note" : "alert")}\" style=\"display:block!important;visibility:visible!important;position:static!important;background:{tint};border-left:3px solid {edge};border-radius:10px;padding:8px 12px;margin:0 0 8px;font:13px/1.4 'Segoe UI Variable Text','Segoe UI',sans-serif;color:#1d1d1f\">")
              .Append(Encode(text)).Append("</div>");
        }
        return sb.ToString();
    }

    /// <summary>
    /// The reader page as one self-contained document, for a browser with no server behind it (the Linux app): inline
    /// pictures as data: URIs and the security rules as a meta tag, so nothing runs and nothing is fetched unless allowed.
    /// </summary>
    public static string StandalonePage(MimeMessage m, bool remote, IReadOnlyList<(Safety.Level Level, string Text)>? notices = null) =>
        "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"" + Csp(remote).Replace("https://mail.local", "") + "\">" +
        WithDataImages(m, ReaderPage(m, remote, notices).Replace("https://mail.local/cid/", "cid:")) + "</html>";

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
    public static string Csp(bool remote) => remote
        ? "default-src 'none'; img-src https://mail.local data: https: http:; style-src 'unsafe-inline' https://mail.local https: http:; font-src data: https:; media-src https://mail.local https:"
        : "default-src 'none'; img-src https://mail.local data:; style-src 'unsafe-inline' https://mail.local; font-src data:; media-src https://mail.local";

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
    public static string ComposePage(string bodyHtml) =>
        "<!doctype html><html><head>" + Base.Replace("margin:18px 22px", "margin:0") +
        "<style>#ed{min-height:calc(100vh - 32px);padding:16px 20px;outline:none}</style></head><body><div id=\"ed\" contenteditable=\"true\" spellcheck=\"true\">" +
        bodyHtml + "</div></body></html>";
}
