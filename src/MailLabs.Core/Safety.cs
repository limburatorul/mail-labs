using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Cryptography;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Phishing and misdirection warnings, worked out on this computer from the message and the address book: nothing is
/// looked up on the internet. The reader shows them as banners (Html.ReaderPage's notices); compose checks its
/// recipients before sending.
/// </summary>
public static partial class Safety
{
    public enum Level { Info, Warning, Danger }
    public enum Kind { NameAddress, Impersonation, Lookalike, ReplyTo, AuthFailed, Attachment, Link, FirstTime, Recipient, External }
    public sealed record Warning(Kind Kind, Level Level, string Text);

    /// <summary>What the checks compare against: the people known here, their domains, and how often the sender wrote.</summary>
    public sealed class Context
    {
        public HashSet<string> Addresses { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>A contact's name (trimmed, any case) → the addresses it goes with.</summary>
        public Dictionary<string, HashSet<string>> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Registrable domains of the known addresses and of <see cref="Common"/>.</summary>
        public HashSet<string> Domains { get; } = new(Common, StringComparer.OrdinalIgnoreCase);
        /// <summary>Earlier messages from the sender (not counting this one); null: unknown, so no first-time note.</summary>
        public int? Received { get; set; }

        public Context Add(string email, string name = "")
        {
            email = email.Trim();
            if (email.Length == 0) return this;
            Addresses.Add(email);
            if (DomainOf(email) is { Length: > 0 } d) Domains.Add(BaseDomain(Forms(d).Unicode));
            var n = Name(name);
            if (n.Length > 0) { if (!Names.TryGetValue(n, out var set)) Names[n] = set = new(StringComparer.OrdinalIgnoreCase); set.Add(email); }
            return this;
        }

        /// <summary>From the cache: contacts (which hold everyone written to from here), this computer's accounts, and the sender's count.</summary>
        public static Context Load(string? sender = null, long messageId = 0)
        {
            var c = new Context();
            foreach (var (name, email) in Store.Query("SELECT name, email FROM contacts", r => (r.GetString(0), r.GetString(1)))) c.Add(email, name);
            foreach (var a in Mailer.S.Accounts.ToArray()) c.Add(a.Email, a.DisplayName);
            if (sender is { Length: > 0 })
                c.Received = Store.Scalar("SELECT count(*) FROM messages WHERE from_addr=$1 COLLATE NOCASE AND id<>$2", sender, messageId) is long n ? (int)n : 0;
            return c;
        }
    }

    /// <summary>
    /// Domains every lookalike is compared with besides the user's own: the big mail providers (people write from them,
    /// and the internal/external check must not take them for a company), and the brands phishing imitates most in the
    /// yearly brand-phishing reports (APWG, Check Point): Microsoft, Google, Apple, Amazon, PayPal, the parcel services,
    /// Meta's, LinkedIn, Netflix, DocuSign, Dropbox, big banks and payment apps.
    /// </summary>
    public static readonly string[] FreeMail =
    [
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com", "yahoo.com", "icloud.com", "me.com", "aol.com",
        "gmx.com", "gmx.de", "gmx.net", "web.de", "yandex.ru", "mail.ru", "proton.me", "protonmail.com", "zoho.com", "fastmail.com", "qq.com", "163.com",
    ];
    public static readonly string[] Common =
    [
        .. FreeMail, "microsoft.com", "office.com", "google.com", "apple.com", "amazon.com", "paypal.com", "ebay.com", "netflix.com", "facebook.com",
        "instagram.com", "whatsapp.com", "linkedin.com", "dropbox.com", "docusign.com", "adobe.com", "dhl.com", "fedex.com", "ups.com", "usps.com",
        "chase.com", "wellsfargo.com", "bankofamerica.com", "hsbc.com", "ing.com", "revolut.com", "wise.com", "binance.com", "coinbase.com",
    ];

    // ---------- the reader ----------

    /// <summary>
    /// Every warning for a message, most serious first. Without a context it is loaded from the cache, counting the
    /// sender's earlier mail without <paramref name="messageId"/> (the message itself). Reuse one context for many messages.
    /// </summary>
    public static List<Warning> Check(MimeMessage m, Context? ctx = null, long messageId = 0)
    {
        var from = m.From.Mailboxes.FirstOrDefault();
        var addr = from?.Address?.Trim() ?? "";
        ctx ??= Context.Load(addr, messageId);
        var list = new List<Warning>();
        bool isList = m.Headers.Contains("List-Id") || m.Headers.Contains("List-Unsubscribe");
        var fromDomain = DomainOf(addr) is { Length: > 0 } fd ? Forms(fd) : default;
        var fromBase = fromDomain.Unicode is { } u ? BaseDomain(u) : "";

        if (from is not null && addr.Length > 0)
        {
            var name = from.Name ?? "";
            if (EmailIn().Match(name) is { Success: true } inName && !inName.Value.Equals(addr, StringComparison.OrdinalIgnoreCase))
                list.Add(new(Kind.NameAddress, Level.Danger, T("The sender's name shows {0}, but the message comes from {1}.", inName.Value, addr)));
            if (!ctx.Addresses.Contains(addr) && ctx.Names.TryGetValue(Name(name), out var known) && !known.Contains(addr))
                list.Add(new(Kind.Impersonation, Level.Warning, T("{0} is in your contacts with another address; this message comes from {1}.", from.Name, addr)));
            if (fromBase.Length > 0 && !ctx.Domains.Contains(fromBase) && DomainWarning(fromDomain, fromBase, ctx) is { } dw) list.Add(dw);
        }

        foreach (var reply in m.ReplyTo.Mailboxes)
            if (!isList && fromBase.Length > 0 && DomainOf(reply.Address) is { Length: > 0 } rd && BaseDomain(Forms(rd).Unicode) != fromBase)
            {
                list.Add(new(Kind.ReplyTo, Level.Warning, T("Replies will go to {0}, not to {1}.", reply.Address, fromBase)));
                break;
            }

        // Only the topmost result counts: it is the one this mailbox's own server added; lower ones can be written by anyone.
        if (m.Headers.FirstOrDefault(h => h.Field.Equals("Authentication-Results", StringComparison.OrdinalIgnoreCase)) is { } ar)
        {
            var failed = AuthFail().Matches(ar.Value).Select(x => x.Groups[1].Value.ToUpperInvariant()).Distinct().ToList();
            if (failed.Count > 0)
                list.Add(new(Kind.AuthFailed, failed.Contains("DMARC") ? Level.Danger : Level.Warning,
                    T("This message failed the sender checks ({0}): it may not really come from {1}.", string.Join(", ", failed), fromBase.Length > 0 ? fromBase : addr)));
        }

        foreach (var p in m.BodyParts.OfType<MimePart>())
            if (p.FileName is { Length: > 0 } file && AttachmentWarning(p, file) is { } aw) list.Add(aw);

        if (m.HtmlBody is { } html)
        {
            var seen = new HashSet<string>();
            foreach (Match a in Anchors().Matches(html))
            {
                var href = System.Net.WebUtility.HtmlDecode(a.Groups[1].Success ? a.Groups[1].Value : a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Value).Trim();
                var text = Html.ToText(a.Groups[4].Value).Trim();
                if (!Uri.TryCreate(href, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")) continue;
                bool number = target.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
                string goesBase = number ? target.Host : BaseDomain(Forms(target.Host).Unicode);
                // "https://paypal.com@evil.example": everything before the @ is a user name the site ignores, there to be read as the address.
                if (target.UserInfo.Contains('.') && seen.Add("@ " + goesBase))
                    list.Add(new(Kind.Link, Level.Danger, T("A link is written to look like {0} but leads to {1}.", Uri.UnescapeDataString(target.UserInfo.Split(':')[0]), target.Host)));
                else if (number && seen.Add(goesBase))
                    list.Add(new(Kind.Link, Level.Warning, T("A link leads to a numeric address ({0}) instead of a site's name.", target.Host)));
                else if (!number && !ctx.Domains.Contains(goesBase) && Imitates(goesBase, ctx.Domains) is { } real && seen.Add(goesBase))
                    list.Add(new(Kind.Link, isList ? Level.Warning : Level.Danger, T("A link leads to {0}, which looks like {1} but is a different site.", target.Host, real)));
                else if (UrlText().Match(text) is { Success: true } shown && BaseDomain(Forms(shown.Groups[1].Value).Unicode) is var shownBase && shownBase != goesBase && seen.Add(shownBase + " " + goesBase))
                    list.Add(new(Kind.Link, isList ? Level.Warning : Level.Danger, T("A link shows {0} but leads to {1}.", shown.Groups[1].Value, target.Host)));
                if (seen.Count == 3) break;
            }
        }

        if (addr.Length > 0 && ctx.Received == 0 && !ctx.Addresses.Contains(addr))
            list.Add(new(Kind.FirstTime, Level.Info, T("This is the first message from {0}.", addr)));
        return [.. list.OrderByDescending(w => w.Level)];
    }

    static Warning? DomainWarning((string Ascii, string Unicode) d, string baseDomain, Context ctx)
    {
        if (MixedScripts(d.Unicode)) return new(Kind.Lookalike, Level.Danger, T("The sender's domain {0} mixes letters from different alphabets.", d.Unicode));
        if (Imitates(baseDomain, ctx.Domains) is { } real) return new(Kind.Lookalike, Level.Danger, T("The sender's domain {0} looks like {1}, but it is a different one.", baseDomain, real));
        if (d.Ascii.Split('.').Any(l => l.StartsWith("xn--", StringComparison.Ordinal)))
            return new(Kind.Lookalike, Level.Warning, T("The sender's domain {0} is written with international letters.", d.Unicode + " (" + d.Ascii + ")"));
        return null;
    }

    static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".scr", ".com", ".bat", ".cmd", ".pif", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".ps1", ".psm1", ".hta", ".cpl",
        ".jar", ".lnk", ".reg", ".iso", ".img", ".vhd", ".vhdx", ".appx", ".msix", ".appinstaller", ".application", ".gadget", ".scf", ".sh", ".apk",
        ".dll", ".xll", ".chm", ".url", ".library-ms", ".msc", ".rdp", ".wsc", ".sct", ".jnlp", ".diagcab", ".settingcontent-ms", ".search-ms",
        ".website", ".desktop", ".appimage", ".py", ".one",
    };
    static readonly HashSet<string> Macros = new(StringComparer.OrdinalIgnoreCase) { ".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".xlsb", ".pptm", ".potm", ".ppsm", ".ppam" };
    // A web page as a file opens in the browser from this computer, past every mail filter: the usual carrier of fake sign-in pages.
    static readonly HashSet<string> Pages = new(StringComparer.OrdinalIgnoreCase) { ".htm", ".html", ".shtml", ".xhtml", ".mht", ".mhtml", ".svg" };
    static readonly HashSet<string> LooksLikeDocument = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".rtf", ".odt", ".csv", ".jpg", ".jpeg", ".png", ".gif", ".mp3", ".mp4", ".zip", ".htm", ".html",
    };

    /// <summary>What to ask before a file is opened straight from a message (and whether it is the red kind), or null for an ordinary file.</summary>
    public static (string Text, bool Danger)? BeforeOpening(MimeEntity part, string file) =>
        part is MimePart p && AttachmentWarning(p, file) is { } w ? (w.Text, w.Level == Level.Danger) : null;

    static Warning? AttachmentWarning(MimePart p, string file)
    {
        var ext = Path.GetExtension(file.TrimEnd(' ', '.'));
        // A right-to-left override turns "invoice‮fdp.exe" into "invoiceexe.pdf" on screen.
        bool hidden = file.Contains('‮') || (Programs.Contains(ext) && LooksLikeDocument.Contains(Path.GetExtension(Path.GetFileNameWithoutExtension(file.TrimEnd(' ', '.')).TrimEnd())));
        if (hidden) return new(Kind.Attachment, Level.Danger, T("{0} hides a program behind a document's name.", file));
        if (Programs.Contains(ext)) return new(Kind.Attachment, Level.Danger, T("{0} is a program or script. Open it only if you expected it.", file));
        if (Macros.Contains(ext)) return new(Kind.Attachment, Level.Warning, T("{0} can run macros. Open it only if you expected it, and don't enable them.", file));
        if (Pages.Contains(ext) && string.IsNullOrEmpty(p.ContentId)) return new(Kind.Attachment, Level.Warning, T("{0} is a web page saved as a file. Don't type a password into it.", file));
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) && p.Content is { } content)
        {
            // A zip's first entry header: "PK\3\4", then bit 0 of the flags at byte 6 says it is encrypted.
            using var s = content.Open();
            var b = new byte[8];
            if (s.ReadAtLeast(b, 8, throwOnEndOfStream: false) == 8 && b[0] == 'P' && b[1] == 'K' && b[2] == 3 && b[3] == 4 && (b[6] & 1) != 0)
                return new(Kind.Attachment, Level.Warning, T("{0} is password-protected, so it couldn't be checked.", file));
            if (ProgramInZip(content) is { } inside) return new(Kind.Attachment, Level.Danger, T("{0} contains a program or script: {1}.", file, inside));
        }
        return null;
    }

    /// <summary>The first program among a zip's file names, or null (also for a broken zip, or one over 30 MB: not unpacked here).</summary>
    static string? ProgramInZip(IMimeContent content)
    {
        using var ms = new MemoryStream();
        using (var s = content.Open())
        {
            var buf = new byte[81920];
            for (int n; (n = s.Read(buf)) > 0;) { if (ms.Length + n > 30_000_000) return null; ms.Write(buf, 0, n); }
        }
        try
        {
            using var zip = new System.IO.Compression.ZipArchive(ms);   // reads only the list of names at the end
            return zip.Entries.Select(e => e.Name).FirstOrDefault(n => Programs.Contains(Path.GetExtension(n.TrimEnd(' ', '.'))));
        }
        catch (InvalidDataException) { return null; }
    }

    // ---------- compose ----------

    /// <summary>
    /// Before sending: an address never written to whose domain imitates a known one, and (for a company domain, not a
    /// mail provider) recipients outside the sender's domain mixed with ones inside it.
    /// </summary>
    public static List<Warning> CheckRecipients(IEnumerable<string> recipients, string? fromAddress = null, Context? ctx = null)
    {
        ctx ??= Context.Load();
        var addrs = recipients.Select(r => MailboxAddress.TryParse(r, out var mb) ? mb.Address : r.Trim()).Where(a => a.Contains('@')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var list = new List<Warning>();
        foreach (var a in addrs)
        {
            if (ctx.Addresses.Contains(a) || DomainOf(a) is not { Length: > 0 } d) continue;
            var b = BaseDomain(Forms(d).Unicode);
            if (!ctx.Domains.Contains(b) && Imitates(b, ctx.Domains) is { } real)
                list.Add(new(Kind.Recipient, Level.Warning, T("You haven't written to {0} before, and its domain looks like {1}.", a, real)));
        }
        if (fromAddress is { Length: > 0 } && DomainOf(fromAddress) is { Length: > 0 } md && BaseDomain(Forms(md).Unicode) is var mine && !FreeMail.Contains(mine))
        {
            var outside = addrs.Where(a => DomainOf(a) is { } d && BaseDomain(Forms(d).Unicode) != mine).ToList();
            if (outside.Count > 0 && outside.Count < addrs.Count)
                list.Add(new(Kind.External, Level.Info, T("Some recipients are outside {0}: {1}.", mine, string.Join(", ", outside.Take(3)) + (outside.Count > 3 ? ", …" : ""))));
        }
        return list;
    }

    /// <summary>Warnings as the reader page's banners (Html.ReaderPage notices).</summary>
    public static List<(Level Level, string Text)> Notices(IEnumerable<Warning> warnings) => [.. warnings.Select(w => (w.Level, w.Text))];

    // ---------- domains ----------

    static string? DomainOf(string addr) => addr.LastIndexOf('@') is var at and > 0 && at < addr.Length - 1 ? addr[(at + 1)..].Trim().TrimEnd('.') : null;
    static string Name(string s) => Regex.Replace(s.Trim().Trim('"', '\''), @"\s+", " ");

    /// <summary>A domain as it travels (punycode) and as it reads; both lower case. Unparseable ones stay as they are.</summary>
    static (string Ascii, string Unicode) Forms(string d)
    {
        try
        {
            var idn = new IdnMapping();
            var ascii = idn.GetAscii(d.Trim().TrimEnd('.'));
            return (ascii.ToLowerInvariant(), idn.GetUnicode(ascii).ToLowerInvariant());
        }
        catch (ArgumentException) { return (d.ToLowerInvariant(), d.ToLowerInvariant()); }
    }

    /// <summary>
    /// Whether this mailbox's own server (the topmost Authentication-Results, as in Check) saw DMARC pass for the From
    /// domain. Only then may a company's logo (Bimi) stand beside the mail: a forged sender must never get one.
    /// </summary>
    public static bool DmarcPassed(HeaderList headers)
    {
        if (headers.FirstOrDefault(h => h.Field.Equals("Authentication-Results", StringComparison.OrdinalIgnoreCase)) is not { } ar) return false;
        var from = InternetAddressList.TryParse(headers[HeaderId.From] ?? "", out var list) ? list.Mailboxes.FirstOrDefault()?.Domain : null;
        var pass = DmarcPass().Match(ar.Value);
        return from is { Length: > 0 } && pass.Success && from.Equals(pass.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\bdmarc\s*=\s*pass\b[^;]*?\bheader\.from\s*=\s*""?([A-Za-z0-9.-]+)", RegexOptions.IgnoreCase)] private static partial Regex DmarcPass();

    /// <summary>
    /// Whether the message carries a valid DKIM signature of its From domain (or of its parent or a part of it), checked here
    /// with the key in the domain's DNS: many servers don't say what they found, and a sender could write that header.
    /// A signature over only the start of the text (l=) doesn't count: anything could follow it.
    /// </summary>
    internal static async Task<bool> Signed(MimeMessage m, Func<string, Task<List<string>?>>? dns = null)
    {
        if (m.Headers.Count(h => h.Id == HeaderId.From) != 1 || m.From.Count != 1 || m.From.Mailboxes.FirstOrDefault()?.Domain is not { Length: > 0 } from) return false;
        // The user's server writes its verdict into the subject ("***SPAM*** Hello"), which breaks the signature: checked as it was sent.
        if (m.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject) is { } subject && Encoding.Latin1.GetString(subject.RawValue) is var written && SpamMark().Replace(written, " ", 1) is var sent && sent != written)
        {
            using var copy = new MemoryStream(Html.Bytes(m));
            m = await MimeMessage.LoadAsync(copy);
            m.Headers[m.Headers.IndexOf(HeaderId.Subject)].SetRawValue(Encoding.Latin1.GetBytes(sent));
        }
        var verifier = new DkimVerifier(new TxtResolver(dns ?? DnsTxt.Ask));
        foreach (var h in m.Headers.Where(h => h.Id == HeaderId.DkimSignature).Take(5))
        {
            var tags = h.Value.Split(';').Select(t => t.Split('=', 2)).Where(t => t.Length == 2).ToLookup(t => t[0].Trim(), t => t[1].Trim());
            if (tags.Contains("l") || tags["d"].FirstOrDefault() is not { Length: > 0 } d || BaseDomain(d) != BaseDomain(from)) continue;
            if ((await verifier.VerifyAsync(m, h)).Status == DkimSignatureStatus.Pass) return true;
        }
        return false;
    }

    [GeneratedRegex(@"^\s*(?:\*{2,}\s*SPAM\s*\*{2,}|\[SPAM\])\s*", RegexOptions.IgnoreCase)] private static partial Regex SpamMark();

    sealed class TxtResolver(Func<string, Task<List<string>?>> ask) : IDnsResolver
    {
        public DnsTxtResponse QueryTxt(string name, CancellationToken ct = default) => QueryTxtAsync(name, ct).GetAwaiter().GetResult();
        public async Task<DnsTxtResponse> QueryTxtAsync(string name, CancellationToken ct = default) =>
            await ask(name) is { } records ? new(records) : new(DnsQueryStatus.TemporaryFailure);
    }

    static readonly HashSet<string> SecondLevel = ["co", "com", "net", "org", "gov", "edu", "ac", "or", "ne", "go", "gob", "mil", "nom"];

    /// <summary>The part a company registers: example.com for mail.example.com, example.co.uk for a.example.co.uk.</summary>
    public static string BaseDomain(string domain)
    {
        var l = domain.ToLowerInvariant().Trim().TrimEnd('.').Split('.');
        if (l.Length <= 2) return string.Join('.', l);
        int take = l[^1].Length == 2 && SecondLevel.Contains(l[^2]) ? 3 : 2;
        return string.Join('.', l[^take..]);
    }

    /// <summary>
    /// The known domain this one passes for, or null: the same once look-alike letters are made equal (Cyrillic а, 0 for o,
    /// rn for m…), or one letter off (two for long names). Short names need the exact match, or every 5-letter domain
    /// would look like another.
    /// </summary>
    public static string? Imitates(string domain, IEnumerable<string> known)
    {
        domain = domain.ToLowerInvariant();
        var sk = Skeleton(domain);
        foreach (var k in known)
        {
            if (k.Equals(domain, StringComparison.OrdinalIgnoreCase)) return null;
            int min = Math.Min(domain.Length, k.Length);
            if (Skeleton(k) == sk) return k;
            if (Math.Abs(domain.Length - k.Length) > 2 || min < 6) continue;
            int d = Distance(domain, k);
            if (d == 1 || (d == 2 && min >= 10)) return k;
        }
        return null;
    }

    static readonly Dictionary<char, char> Confusable = new()
    {
        ['а'] = 'a', ['е'] = 'e', ['о'] = 'o', ['р'] = 'p', ['с'] = 'c', ['у'] = 'y', ['х'] = 'x', ['і'] = 'l', ['ј'] = 'j', ['ѕ'] = 's', ['ԁ'] = 'd',
        ['һ'] = 'h', ['ӏ'] = 'l', ['ԛ'] = 'q', ['ԝ'] = 'w', ['ο'] = 'o', ['α'] = 'a', ['ν'] = 'v', ['ρ'] = 'p', ['ι'] = 'l', ['τ'] = 't', ['υ'] = 'u',
        ['χ'] = 'x', ['ε'] = 'e', ['κ'] = 'k', ['η'] = 'n', ['0'] = 'o', ['1'] = 'l', ['i'] = 'l', ['ı'] = 'l', ['|'] = 'l',
    };

    static string Skeleton(string s)
    {
        var folded = Store.Fold(s.ToLowerInvariant());
        var chars = folded.Select(ch => Confusable.TryGetValue(ch, out var r) ? r : ch).ToArray();
        return new string(chars).Replace("rn", "m").Replace("vv", "w").Replace("cl", "d");
    }

    /// <summary>Edits between two names, a swap of neighbours counting as one (Damerau, restricted).</summary>
    static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    /// <summary>A label mixing Latin, Cyrillic and Greek letters: the homoglyph trick ("pаypal" with a Cyrillic а).</summary>
    static bool MixedScripts(string domain) => domain.Split('.').Any(label =>
        label.Where(char.IsLetter).Select(ch => ch switch
        {
            <= 'ɏ' => 1,
            >= 'Ͱ' and <= 'Ͽ' => 2,
            >= 'Ѐ' and <= 'ԯ' => 3,
            _ => 0,
        }).Where(s => s > 0).Distinct().Count() > 1);

    [GeneratedRegex(@"[^\s<>""'@(),;:]+@[^\s<>""'@(),;:]+\.[^\s<>""'@(),;:]+")] private static partial Regex EmailIn();
    [GeneratedRegex(@"\b(spf|dkim|dmarc)\s*=\s*fail\b", RegexOptions.IgnoreCase)] private static partial Regex AuthFail();
    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))[^>]*>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex Anchors();
    [GeneratedRegex(@"^(?:https?://)?(?:www\.)?((?:[\p{L}\p{N}-]+\.)+\p{L}{2,})(?:[:/?#]\S*)?$", RegexOptions.IgnoreCase)] private static partial Regex UrlText();
}
