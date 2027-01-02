using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A named signature in the library (Settings, Signatures). HTML as the editor holds it; its pictures are inside, as data: URIs.</summary>
public sealed class MailSignature
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = T("New signature");
    public string Html { get; set; } = "";
    public override string ToString() => Name;
}

public sealed partial class Settings
{
    public List<MailSignature> Signatures { get; set; } = [];
    /// <summary>The old one-per-account signatures were moved into the library (<see cref="Sig.Migrate"/>).</summary>
    public bool SignaturesMigrated { get; set; }
}

public sealed partial class Account
{
    /// <summary>The library signature (its Id) a new message from the account's own address starts with; "" for none.</summary>
    public string SignatureNew { get; set; } = "";
    /// <summary>The same for replies and forwards.</summary>
    public string SignatureReply { get; set; } = "";
}

/// <summary>
/// Signatures the way Outlook has them: a library of named ones, a default for new messages and one for replies and
/// forwards per address, and in the message a marked block that is swapped in place.
/// </summary>
public static partial class Sig
{
    /// <summary>The id of the block that holds the signature in a message being written.</summary>
    public const string Marker = "ml-signature";
    /// <summary>The largest picture a signature takes: it travels with every message.</summary>
    public const int MaxPicture = 1024 * 1024;

    // ---------- the library ----------

    public static MailSignature? Find(Settings s, string id) => id.Length == 0 ? null : s.Signatures.FirstOrDefault(x => x.Id == id);
    public static MailSignature? ByName(Settings s, string name) => s.Signatures.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The signature an address starts a message with: one for new messages, one for replies and forwards. Null for none.</summary>
    public static MailSignature? Default(Settings s, Identity? id, bool reply) => id is null ? null : Find(s, reply ? id.SignatureReply : id.SignatureNew);

    /// <summary>"Work", then "Work (2)", "Work (3)".</summary>
    public static string UniqueName(Settings s, string wanted)
    {
        wanted = wanted.Trim().Length > 0 ? wanted.Trim() : T("New signature");
        var name = wanted;
        for (int n = 2; ByName(s, name) is not null; n++) name = $"{wanted} ({n})";
        return name;
    }

    public static MailSignature Add(Settings s, string name, string html)
    {
        var sig = new MailSignature { Name = UniqueName(s, name), Html = html };
        s.Signatures.Add(sig);
        return sig;
    }

    /// <summary>Out of the library, and no longer anyone's default.</summary>
    public static void Remove(Settings s, MailSignature sig)
    {
        s.Signatures.Remove(sig);
        foreach (var a in s.Accounts)
        {
            if (a.SignatureNew == sig.Id) a.SignatureNew = "";
            if (a.SignatureReply == sig.Id) a.SignatureReply = "";
            foreach (var x in a.Aliases)
            {
                if (x.SignatureNew == sig.Id) x.SignatureNew = "";
                if (x.SignatureReply == sig.Id) x.SignatureReply = "";
            }
        }
    }

    /// <summary>
    /// Once, at the first start with a library: every account's and identity's old signature becomes an entry named
    /// after it (one entry for those that are the same) and both of its defaults. The old fields stay as they were,
    /// for a Mail Labs from before the library.
    /// </summary>
    public static void Migrate(Settings s)
    {
        if (s.SignaturesMigrated) return;
        foreach (var a in s.Accounts) Adopt(s, a);
        s.SignaturesMigrated = true;
    }

    /// <summary>An account's old-style signatures (its own and its identities') into the library, as its defaults. <paramref name="clear"/> empties the old fields: for an account that is new here.</summary>
    public static void Adopt(Settings s, Account a, bool clear = false)
    {
        string? Entry(string html, string name) =>
            string.IsNullOrWhiteSpace(html) ? null : (s.Signatures.FirstOrDefault(x => x.Html == html) ?? Add(s, name, html)).Id;
        if (Entry(a.Signature, a.Title) is { } own) a.SignatureNew = a.SignatureReply = own;
        foreach (var x in a.Aliases)
            if (Entry(x.Signature, x.Email.Length > 0 ? x.Email : x.Name) is { } id) x.SignatureNew = x.SignatureReply = id;
        if (!clear) return;
        a.Signature = "";
        foreach (var x in a.Aliases) x.Signature = "";
    }

    // ---------- the block in a message ----------

    [GeneratedRegex(@"<div\b[^>]*\bid=""ml-signature""[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Marked();
    [GeneratedRegex(@"<div class=""sig"">", RegexOptions.IgnoreCase)] private static partial Regex Legacy();   // what Mail Labs wrote before the library
    [GeneratedRegex(@"<(/?)div\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex DivTag();
    [GeneratedRegex(@"\bdata-sig=""([^""]*)""", RegexOptions.IgnoreCase)] private static partial Regex DataSig();
    [GeneratedRegex(@"<div\b[^>]*\bid=""ml-quote""[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex QuoteStart();

    /// <summary>The signature in its marked block; none is an empty block, so one chosen later lands in the same place.</summary>
    public static string Block(MailSignature? sig) => $"<div id=\"{Marker}\" data-sig=\"{sig?.Id}\">{sig?.Html}</div>";

    /// <summary>How a message starts, as in Outlook: the line to write on, a blank line, then the signature.</summary>
    public static string Start(MailSignature? sig) => "<div><br></div><div><br></div>" + Block(sig);

    /// <summary>The original under a reply or a forward. Its own signature block (mail from another Mail Labs) is no longer one: only this message's is swapped.</summary>
    public static string Quote(string html) => "<div id=\"ml-quote\">" + Unmark(html) + "</div>";

    static string Unmark(string html) => html.Replace($" id=\"{Marker}\"", "", StringComparison.OrdinalIgnoreCase).Replace(" id=\"ml-quote\"", "", StringComparison.OrdinalIgnoreCase)
        .Replace("<div class=\"sig\">", "<div>", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the signature block is in a message's HTML: from its opening tag to its closing one (divs inside it counted). Null when there is none.</summary>
    public static (int Start, int End, bool Legacy)? FindBlock(string html)
    {
        var m = Marked().Match(html);
        bool legacy = !m.Success;
        if (legacy) m = Legacy().Match(html);
        if (!m.Success) return null;
        int depth = 0;
        for (var t = DivTag().Match(html, m.Index); t.Success; t = t.NextMatch())
        {
            depth += t.Groups[1].Length == 0 ? 1 : -1;
            if (depth == 0) return (m.Index, t.Index + t.Length, legacy);
        }
        return (m.Index, html.Length, legacy);   // never closed: a browser would put the rest inside it too
    }

    /// <summary>The Id of the signature a message carries: "" for none or one from before the library, null when it has no block.</summary>
    public static string? Current(string html) =>
        FindBlock(html) is not { } b ? null : DataSig().Match(html, b.Start, html.IndexOf('>', b.Start) - b.Start) is { Success: true } m ? m.Groups[1].Value : "";

    /// <summary>
    /// Another signature (or none) in the place of the one the message has: only the block changes, whatever was
    /// typed inside it goes with it, the text around it stays. With no block left (deleted by hand), the new one goes
    /// above the quoted original, or at the end of a new message.
    /// </summary>
    public static string Swap(string html, MailSignature? sig)
    {
        if (FindBlock(html) is { } b) return html[..b.Start] + Block(sig) + html[b.End..];
        return QuoteStart().Match(html) is { Success: true } q ? html[..q.Index] + Block(sig) + html[q.Index..] : html + Block(sig);
    }

    /// <summary>A message's HTML without its signature block: what a template keeps, since each message brings its own.</summary>
    public static string Strip(string html) => FindBlock(html) is { } b ? html[..b.Start] + html[b.End..] : html;

    /// <summary>
    /// <see cref="Swap"/> for the compose editor (the page's #ed), given the HTML it holds now: the block's element is
    /// replaced where it stands, so the cursor and the text stay; with no block the whole text is set anew.
    /// </summary>
    public static string SwapScript(string html, MailSignature? sig) => FindBlock(html) is { } b
        ? $"document.querySelector('#ed {(b.Legacy ? "div.sig" : "#" + Marker)}').outerHTML={JsonSerializer.Serialize(Block(sig))}"
        : $"document.getElementById('ed').innerHTML={JsonSerializer.Serialize(Swap(html, sig))}";

    // ---------- pictures ----------

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Img();
    [GeneratedRegex(@"\bsrc\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase)] private static partial Regex Src();
    [GeneratedRegex(@"^data:image/[\w.+-]+;base64,([A-Za-z0-9+/=]+)$")] private static partial Regex DataUri();

    static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
        { [".png"] = "png", [".jpg"] = "jpeg", [".jpeg"] = "jpeg", [".gif"] = "gif", [".webp"] = "webp", [".bmp"] = "bmp" };

    /// <summary>A picture file as the data: URI the editor and the library keep; null when it isn't a picture or is over <see cref="MaxPicture"/>.</summary>
    public static string? DataUri(string file)
    {
        if (!ImageTypes.TryGetValue(Path.GetExtension(file), out var type)) return null;
        var info = new FileInfo(file);
        return info.Exists && info.Length <= MaxPicture ? $"data:image/{type};base64,{Convert.ToBase64String(File.ReadAllBytes(file))}" : null;
    }

    /// <summary>Pasted pictures over <see cref="MaxPicture"/> taken out of a signature's HTML; <paramref name="dropped"/> says whether any was.</summary>
    public static string WithoutBigPictures(string html, out bool dropped)
    {
        bool any = false;
        html = Img().Replace(html, m =>
        {
            var src = Src().Match(m.Value);
            if (!src.Success || DataUri().Match(src.Groups[1].Value) is not { Success: true } d || d.Groups[1].Length * 3L / 4 <= MaxPicture) return m.Value;
            any = true;
            return "";
        });
        dropped = any;
        return html;
    }

    /// <summary>
    /// Pictures a signature file points to on this computer (Word's "name_files\image001.png", Thunderbird's file:///)
    /// brought inside as data: URIs. Relative ones are looked for under <paramref name="folder"/> only. Ones on the
    /// web or already inside stay; any other that is missing, too big or not a picture is left out.
    /// </summary>
    /// <paramref name="filesUnder"/>: a file: picture is taken only from there (a paste: Office's clip_image files are in the temp folder).
    internal static string EmbedLocalPictures(string html, string? folder, string? filesUnder = null) => Img().Replace(html, m =>
    {
        var s = Src().Match(m.Value);
        if (!s.Success) return "";
        var src = s.Groups[1].Success ? s.Groups[1].Value : s.Groups[2].Success ? s.Groups[2].Value : s.Groups[3].Value;
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || src.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || src.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return m.Value;
        string? file = null;
        try
        {
            if (src.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                file = Path.GetFullPath(new Uri(src).LocalPath);
                if (filesUnder is not null && !file.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(filesUnder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) file = null;
            }
            else if (folder is not null && !src.Contains(':'))
            {
                var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(src).Replace('/', Path.DirectorySeparatorChar)));
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) file = full;   // never above the signatures folder
            }
            return file is not null && DataUri(file) is { } data ? m.Value[..s.Index] + "src=\"" + data + "\"" + m.Value[(s.Index + s.Length)..] : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or UriFormatException or ArgumentException or NotSupportedException) { return ""; }
    });

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxPicture };

    /// <summary>The hosts a signature's pictures on the web come from (signature generators keep them on their own servers); none when all are inside.</summary>
    public static List<string> WebPictureHosts(string html) =>
        [.. Img().Matches(html).Select(m => Src().Match(m.Value)).Where(s => s.Success).Select(s => s.Groups[1].Success ? s.Groups[1].Value : s.Groups[2].Success ? s.Groups[2].Value : s.Groups[3].Value)
            .Select(src => Uri.TryCreate(System.Net.WebUtility.HtmlDecode(src), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.Host : null).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// A signature's pictures on the web downloaded once and kept inside, as data: URIs, so they show in the editor and
    /// go with every message instead of being fetched by each reader. Only real pictures (known by their first bytes,
    /// not by what the server says) up to <see cref="MaxPicture"/>; one that can't be had stays a link.
    /// <paramref name="fetch"/> is for the checks; null downloads.
    /// </summary>
    public static async Task<string> EmbedWebPictures(string html, Func<Uri, Task<byte[]?>>? fetch = null)
    {
        fetch ??= Download;
        var data = new Dictionary<string, string?>();
        foreach (Match m in Img().Matches(html))
            if (Src().Match(m.Value) is { Success: true } s && (s.Groups[1].Success ? s.Groups[1].Value : s.Groups[2].Success ? s.Groups[2].Value : s.Groups[3].Value) is var src && !data.ContainsKey(src)
                && Uri.TryCreate(System.Net.WebUtility.HtmlDecode(src), UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                data[src] = await fetch(u) is { Length: > 0 and <= MaxPicture } bytes && PictureType(bytes) is { } type ? $"data:image/{type};base64,{Convert.ToBase64String(bytes)}" : null;
        return Img().Replace(html, m =>
        {
            var s = Src().Match(m.Value);
            if (!s.Success || !data.TryGetValue(s.Groups[1].Success ? s.Groups[1].Value : s.Groups[2].Success ? s.Groups[2].Value : s.Groups[3].Value, out var d) || d is null) return m.Value;
            return m.Value[..s.Index] + "src=\"" + d + "\"" + m.Value[(s.Index + s.Length)..];
        });
    }

    static async Task<byte[]?> Download(Uri u)
    {
        try { return await http.GetByteArrayAsync(u); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }   // offline, gone, or over the limit
    }

    static string? PictureType(byte[] b) => b switch
    {
        [0x89, 0x50, 0x4E, 0x47, ..] => "png",
        [0xFF, 0xD8, 0xFF, ..] => "jpeg",
        [0x47, 0x49, 0x46, 0x38, ..] => "gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
        _ => null,
    };

    // ---------- Outlook's signatures (Word's HTML) ----------

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)] private static partial Regex Comments();
    [GeneratedRegex(@"<!\[[^\]]*\]>")] private static partial Regex Conditionals();   // <![if !vml]> and <![endif]> around the real <img>
    [GeneratedRegex(@"</?[a-z][\w]*:[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex OfficeTags();   // <o:p>, <v:shape>, <w:…>, <st1:…>
    [GeneratedRegex(@"\s(?:class|lang|xml:lang|v:shapes|xmlns(?::\w+)?)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)] private static partial Regex WordAttributes();
    [GeneratedRegex(@"\sstyle\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex StyleAttribute();
    [GeneratedRegex(@"<p\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Paragraph();
    [GeneratedRegex(@"\s*[\r\n]+\s*")] private static partial Regex LineBreaks();
    [GeneratedRegex(@"charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase)] private static partial Regex Charset();

    /// <summary>
    /// A signature Outlook saved (Word's HTML) as something a mail editor can hold: fonts, colours, links, pictures
    /// and tables stay; Word's own things go (conditional comments and the VML in them, mso-* styles, &lt;o:p&gt;, its
    /// classes). Paragraphs keep Word's "no space between lines" look, which came from the classes. Local pictures are
    /// taken from <paramref name="folder"/> (the .htm's own), where Word put them in a "name_files" folder whose suffix
    /// depends on Office's language; the HTML says where.
    /// </summary>
    public static string CleanWord(string html, string? folder, string? filesUnder = null)
    {
        html = Comments().Replace(html, "");
        html = Conditionals().Replace(html, "");
        html = Html.Safe(html);   // head, styles, scripts, the document's own tags
        html = OfficeTags().Replace(html, "");
        html = WordAttributes().Replace(html, "");
        html = StyleAttribute().Replace(html, m =>
        {
            var kept = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Replace("&quot;", "'").Replace('"', '\'')
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(d => !d.StartsWith("mso-", StringComparison.OrdinalIgnoreCase) && !d.StartsWith("tab-stops", StringComparison.OrdinalIgnoreCase)).Select(d => LineBreaks().Replace(d, " "));
            var style = string.Join(";", kept);
            return style.Length == 0 ? "" : $" style=\"{style}\"";
        });
        html = Paragraph().Replace(html, m => m.Value.Contains("margin", StringComparison.OrdinalIgnoreCase) ? m.Value
            : m.Value.Contains("style=\"", StringComparison.OrdinalIgnoreCase) ? m.Value.Replace("style=\"", "style=\"margin:0;", StringComparison.OrdinalIgnoreCase)
            : m.Value[..^1] + " style=\"margin:0\">");
        html = EmbedLocalPictures(html, folder, filesUnder);
        return LineBreaks().Replace(html, " ").Trim();   // Word wraps its lines at 80 columns, in the middle of sentences
    }

    [GeneratedRegex(@"<!--\s*StartFragment\s*-->(.*)<!--\s*EndFragment\s*-->", RegexOptions.Singleline | RegexOptions.IgnoreCase)] private static partial Regex Fragment();
    [GeneratedRegex(@"(\s(?:href|src)\s*=\s*[""']?\s*)(?:javascript|vbscript):", RegexOptions.IgnoreCase)] private static partial Regex ScriptLink();

    /// <summary>
    /// HTML pasted into an editor (a message's or a signature's), from the clipboard's text/html, as it may stay. The
    /// copied part only (between the clipboard's fragment markers). From Word or Outlook it is cleaned as
    /// <see cref="CleanWord"/> does: layout, fonts, colours and tables stay, Word's own things go. Its pictures, which
    /// Office puts in temp files (file:///…/clip_image001.png), come inside as data: URIs, from the temp folder only;
    /// cid: and blob: ones, which can't be reached, are left out; ones on the web stay links. No scripts, handlers or
    /// javascript: links.
    /// </summary>
    public static string Pasted(string html, string? tempFolder = null)
    {
        tempFolder ??= Path.GetTempPath();
        if (Fragment().Match(html) is { Success: true } f) html = f.Groups[1].Value;
        html = html.Contains("mso-", StringComparison.OrdinalIgnoreCase) || html.Contains("class=Mso", StringComparison.OrdinalIgnoreCase) || html.Contains("class=\"Mso", StringComparison.OrdinalIgnoreCase)
            ? CleanWord(html, null, tempFolder) : EmbedLocalPictures(Html.Safe(html), null, tempFolder);
        return ScriptLink().Replace(html, "$1#");
    }

    /// <summary>A signature file's text: by its byte order mark, else by the charset it names, else Windows-1252 as Word writes it.</summary>
    static string ReadHtml(string file)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes is [0xEF, 0xBB, 0xBF, ..] or [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..]) { using var r = new StreamReader(new MemoryStream(bytes), true); return r.ReadToEnd(); }
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding enc;
        try { enc = Charset().Match(Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096))) is { Success: true } m ? Encoding.GetEncoding(m.Groups[1].Value) : Encoding.GetEncoding(1252); }
        catch (ArgumentException) { enc = Encoding.GetEncoding(1252); }
        return enc.GetString(bytes);
    }

    /// <summary>Where Outlook keeps its signatures on this computer.</summary>
    public static string OutlookFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Signatures");

    /// <summary>
    /// Outlook's signatures (the *.htm in <paramref name="folder"/>) into the library, each under its file's name. One
    /// that is already there with the same name and content is skipped; the same name with other content gets a number.
    /// Returns how many were added.
    /// </summary>
    public static int ImportOutlook(Settings s, string? folder = null)
    {
        folder ??= OutlookFolder;
        if (!Directory.Exists(folder)) return 0;
        int added = 0;
        foreach (var file in Directory.GetFiles(folder, "*.htm").Order(StringComparer.OrdinalIgnoreCase))
        {
            string html;
            try { html = CleanWord(ReadHtml(file), folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            var name = Path.GetFileNameWithoutExtension(file);
            if (Html.ToText(html).Length == 0 && !html.Contains("<img", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Signatures.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && x.Html == html)) continue;
            Add(s, name, html);
            added++;
        }
        return added;
    }

    // ---------- a file of signatures, from one Mail Labs to another ----------

    const string FileFormat = "mail-labs-signatures";
    /// <summary>The largest signatures file read: every picture in it is at most <see cref="MaxPicture"/>, as data: URIs.</summary>
    public const int MaxFile = 32 * 1024 * 1024;

    [GeneratedRegex(@"url\((?!\s*(?:['""]|&quot;|&#39;)?\s*data:)[^)]*\)", RegexOptions.IgnoreCase)] private static partial Regex CssUrl();
    // srcset always goes: it can list addresses after a picture from inside, and src has the picture anyway.
    [GeneratedRegex(@"(?<=[\s/""'])(?:srcset\s*=|(?:src|background|poster)\s*=(?!\s*[""']?\s*data:))\s*(?:""[^""]*""|'[^']*'|[^\s>""']*)", RegexOptions.IgnoreCase)] private static partial Regex Fetched();
    // What loads inside a drawing. Dropped whole, as no other element needs it.
    [GeneratedRegex(@"<(?:image|use|feimage)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex SvgFetched();
    // The ways to write url( so that the patterns above don't see it: letters as entities, and CSS escapes in a function's name.
    [GeneratedRegex(@"&#(?:x([0-9a-f]+)|([0-9]+));?", RegexOptions.IgnoreCase)] private static partial Regex CharCode();
    [GeneratedRegex(@"\\(?=[^""'<>(]{0,200}\()")] private static partial Regex CssEscape();

    /// <summary>Letters and signs written as entities, as themselves; those that mean something to HTML stay, closed with ";" so that what follows can't become part of them.</summary>
    static string Plain(string html) => CharCode().Replace(html, m =>
            (m.Groups[1].Success ? uint.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var c) : uint.TryParse(m.Groups[2].Value, out c))
            && c is > ' ' and < 127 && !"<>&\"'#;".Contains((char)c) ? ((char)c).ToString() : m.Value.TrimEnd(';') + ";")
        .Replace("&lpar;", "(").Replace("&bsol;", "\\");

    /// <summary>Every address that sends, with the account it belongs to: an account's own address keeps its defaults on the account.</summary>
    static IEnumerable<Identity> Senders(Settings s) => s.Accounts.Where(a => a.Kind != "local").SelectMany(a => a.Identities);

    /// <summary>
    /// The library's signatures as a file another Mail Labs (Windows or Linux) imports: names and HTML, pictures
    /// inside, and the addresses that start with each one (by email address: account ids differ between computers).
    /// </summary>
    public static void Export(Settings s, string file)
    {
        var ids = Senders(s).ToList();
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            format = FileFormat, version = 1,
            signatures = s.Signatures.Select(x => new
            {
                name = x.Name, html = x.Html,
                newFor = ids.Where(i => i.SignatureNew == x.Id).Select(i => i.Email).Distinct(StringComparer.OrdinalIgnoreCase),
                replyFor = ids.Where(i => i.SignatureReply == x.Id).Select(i => i.Email).Distinct(StringComparer.OrdinalIgnoreCase),
            }),
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>An address here with the same email starts with <paramref name="sig"/>, unless it already has one chosen.</summary>
    static void Use(Settings s, string email, string sig, bool reply)
    {
        foreach (var i in Senders(s).Where(i => i.Email.Equals(email, StringComparison.OrdinalIgnoreCase) && (reply ? i.SignatureReply : i.SignatureNew).Length == 0))
        {
            if (reply) i.SignatureReply = sig; else i.SignatureNew = sig;
            // The account's own address is made anew from the account on every read: the account keeps its defaults.
            if (i.IsDefault) { if (reply) i.Account.SignatureReply = sig; else i.Account.SignatureNew = sig; }
        }
    }

    /// <summary>
    /// A signatures file into the library. It comes from outside, so its HTML is made safe as a paste is (no scripts,
    /// handlers or javascript: links) and keeps only pictures that are inside it, up to <see cref="MaxPicture"/>:
    /// nothing is fetched from the web or taken from this computer. One already there with the same name and content is
    /// skipped; the same name with other content is kept beside it, with a number. An address here with the same email
    /// as one that used it there starts with it too, when it has none chosen yet. Returns how many were added, null
    /// when the file isn't one or can't be read.
    /// </summary>
    public static int? Import(Settings s, string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaxFile) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.String || f.GetString() != FileFormat
                || !root.TryGetProperty("signatures", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var found = new List<(string Name, string Html, List<string> New, List<string> Reply)>();
            static List<string>? Emails(JsonElement x, string key)
            {
                if (!x.TryGetProperty(key, out var a)) return [];   // a file from before addresses were in it
                if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String)) return null;
                return [.. a.EnumerateArray().Select(e => e.GetString()!.Trim()).Where(e => e.Length is > 0 and < 320)];
            }
            foreach (var x in list.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
                    || !x.TryGetProperty("html", out var h) || h.ValueKind != JsonValueKind.String) return null;
                var name = n.GetString()!.Trim();
                if (Emails(x, "newFor") is not { } forNew || Emails(x, "replyFor") is not { } forReply) return null;
                found.Add((name.Length > 200 ? name[..200] : name, Clean(h.GetString()!), forNew, forReply));
            }
            int added = 0;
            foreach (var (name, html, forNew, forReply) in found)
            {
                var sig = s.Signatures.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && x.Html == html);
                if (sig is null) { sig = Add(s, name, html); added++; }
                foreach (var e in forNew) Use(s, e, sig.Id, reply: false);
                foreach (var e in forReply) Use(s, e, sig.Id, reply: true);
            }
            return added;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>A signature from a file: <see cref="Html.Safe"/>, no javascript: links, pictures only from inside, no CSS that fetches.</summary>
    static string Clean(string html)
    {
        html = CssEscape().Replace(Plain(html), "");
        html = ScriptLink().Replace(SvgFetched().Replace(Html.Safe(html), ""), "$1#");
        html = Img().Replace(html, m => Src().Match(m.Value) is { Success: true } s && DataUri().Match(s.Groups[1].Value) is { Success: true } d && d.Groups[1].Length * 3L / 4 <= MaxPicture ? m.Value : "");
        return CssUrl().Replace(Fetched().Replace(html, ""), "none").Replace("image-set(", "none(", StringComparison.OrdinalIgnoreCase);   // no such function: the browser skips the rule
    }

    /// <summary>Plain text as a signature's HTML: its lines stay lines.</summary>
    public static string FromText(string text) => Html.Encode(text.Trim()).Replace("\r\n", "\n").Replace("\n", "<br>");

    /// <summary>A signature file Thunderbird points to (sig_file): HTML by its extension, else text. "" when it can't be read or is too big to be one.</summary>
    internal static string FromFile(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > MaxPicture) return "";
            return Path.GetExtension(file).ToLowerInvariant() is ".htm" or ".html"
                ? EmbedLocalPictures(Html.Safe(Comments().Replace(ReadHtml(file), "")), Path.GetDirectoryName(file)).Trim()
                : ImageTypes.ContainsKey(Path.GetExtension(file)) ? (DataUri(file) is { } d ? $"<img src=\"{d}\">" : "") : FromText(ReadHtml(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }
}
