using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MailLabs;

/// <summary>
/// Companies' logos (BIMI, as Gmail and Apple Mail show them), only with Settings.BimiLogos and only for mail that
/// passed DMARC (Msg.Verified). A domain's record (default._bimi.&lt;domain&gt; in DNS, else its base domain's) names
/// an SVG on the company's server: fetched once, kept under avatars\bimi\ for a month (a domain without one is asked
/// again after a week). The windows draw the SVG; one that could reach outside itself (scripts, links, images) is refused.
/// With Settings.SiteIcons, a domain without a BIMI logo gets its site's icon instead (a PNG from twenty-icons.com, for
/// the base domain: mail.github.com → github.com), kept as &lt;domain&gt;.site.png and drawn on a white plate.
/// </summary>
public static class Bimi
{
    /// <summary>A domain's logo is on disk now: rows from it can show it.</summary>
    public static event Action<string>? Arrived;

    static readonly string Dir = Path.Combine(Settings.Folder, "avatars", "bimi");
    static readonly ConcurrentDictionary<string, string?> known = new();
    static readonly ConcurrentDictionary<string, byte> asked = new();
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    const int MaxSvg = 64 * 1024;   // BIMI's own limit is 32 KB

    /// <summary>The logo file for this sender's domain, or null (none, or not here yet: Arrived says when). A BIMI logo
    /// only for verified mail; a site icon for any (many servers never say whether mail passed the sender check).</summary>
    public static string? Logo(string address, bool verified) =>
        Find(address) is { } f && (verified || f.EndsWith(".site.png", StringComparison.Ordinal))
        && !(f.EndsWith(".site.png", StringComparison.Ordinal) && Personal(address)) ? f : null;   // ponytail: unverified mail from a BIMI domain gets initials, not its site icon

    /// <summary>A person's own mailbox at a big provider (gmail.com, outlook.com…): their initials, not the provider's icon.</summary>
    internal static bool Personal(string address) => Safety.FreeMail.Contains(Safety.BaseDomain(address[(address.LastIndexOf('@') + 1)..].Trim().ToLowerInvariant()));

    static string? Find(string address)
    {
        if (!Mailer.S.Logos || Personal(address) && !Mailer.S.BimiLogos) return null;   // not even asked: nothing to show
        int at = address.LastIndexOf('@');
        var domain = at < 0 ? "" : address[(at + 1)..].Trim().ToLowerInvariant();
        if (domain.Length == 0 || domain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))) return null;
        if (known.TryGetValue(domain, out var file)) return file;
        var none = Path.Combine(Dir, domain + ".none");
        var have = new[] { domain + ".svg", domain + ".site.png" }.Select(f => Path.Combine(Dir, f)).FirstOrDefault(File.Exists);
        if (have is not null && !Wanted(have)) have = null;   // its setting was turned off since
        bool fresh = have is not null ? Age(have) < TimeSpan.FromDays(30) : File.Exists(none) && Age(none) < TimeSpan.FromDays(7) && File.ReadAllText(none) == Tried();
        if (fresh) return known[domain] = have;
        if (asked.TryAdd(domain, 0)) _ = Task.Run(() => Fetch(domain));
        return have;   // an old logo until the new answer comes
    }

    /// <summary>What a .none says was looked for: a domain asked only for BIMI is asked again once site icons are on.</summary>
    static string Tried() => (Mailer.S.BimiLogos ? "bimi " : "") + (Mailer.S.SiteIcons ? "site" : "");

    static bool Wanted(string file) => file.EndsWith(".svg") ? Mailer.S.BimiLogos : Mailer.S.SiteIcons;

    /// <summary>The settings changed: look again, with the ones now on.</summary>
    public static void Forget() { known.Clear(); asked.Clear(); }

    static TimeSpan Age(string file) => DateTime.UtcNow - File.GetLastWriteTimeUtc(file);

    static async Task Fetch(string domain)
    {
        try
        {
            Uri? url = null;
            foreach (var d in Mailer.S.BimiLogos ? new[] { domain, Safety.BaseDomain(domain) }.Distinct() : [])
            {
                if (await DnsTxt.Ask("default._bimi." + d) is not { } answer) return;   // no DNS server answered (offline): ask again next start
                var record = answer.FirstOrDefault(t => t.TrimStart().StartsWith("v=BIMI1", StringComparison.OrdinalIgnoreCase));
                if (record is null) continue;
                url = LogoUrl(record);
                break;
            }
            Directory.CreateDirectory(Dir);
            string svg = Path.Combine(Dir, domain + ".svg"), site = Path.Combine(Dir, domain + ".site.png");
            string? got = null;
            if (url is not null && await Download(url, MaxSvg) is { } bytes && Clean(Encoding.UTF8.GetString(bytes)) is { } safe)
                await File.WriteAllTextAsync(got = svg, safe);
            else if (Mailer.S.SiteIcons && await Download(new Uri($"https://twenty-icons.com/{Safety.BaseDomain(domain)}/64"), MaxIcon) is { } png && IsPng(png))
                await File.WriteAllBytesAsync(got = site, png);
            foreach (var f in new[] { svg, site }) if (f != got) File.Delete(f);
            if (got is null) await File.WriteAllTextAsync(Path.Combine(Dir, domain + ".none"), Tried());
            else File.Delete(Path.Combine(Dir, domain + ".none"));
            known[domain] = got;
            if (got is not null) Arrived?.Invoke(domain);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException or SocketException or UnauthorizedAccessException)
        {
            // offline, or the company's server didn't answer: nothing cached, asked again next start
        }
    }

    /// <summary>The l= of a BIMI record when it is an https address; null for none ("l=" declines a logo).</summary>
    public static Uri? LogoUrl(string record)
    {
        foreach (var tag in record.Split(';'))
        {
            var kv = tag.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals("l", StringComparison.OrdinalIgnoreCase))
                return Uri.TryCreate(kv[1].Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u : null;
        }
        return null;
    }

    const int MaxIcon = 256 * 1024;

    static async Task<byte[]?> Download(Uri url, int max)
    {
        using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!r.IsSuccessStatusCode || r.Content.Headers.ContentLength > max) return null;
        await using var s = await r.Content.ReadAsStreamAsync();
        var buf = new byte[max + 1];
        int n = 0, k;
        while (n < buf.Length && (k = await s.ReadAsync(buf.AsMemory(n))) > 0) n += k;
        return n > max ? null : buf[..n];
    }

    /// <summary>
    /// Where a site icon's mark is in its pixels (4 bytes each, alpha last): the square around what isn't see-through or
    /// near white, so an icon with its own wide margins isn't drawn tiny. The whole picture when it is all margin.
    /// </summary>
    public static (double X, double Y, double Side) Mark(byte[] px, int w, int h)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                if (px[i + 3] < 32 || (px[i] > 235 && px[i + 1] > 235 && px[i + 2] > 235)) continue;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        if (x1 < 0) return (0, 0, Math.Max(w, h));
        double side = Math.Max(x1 - x0 + 1, y1 - y0 + 1);
        return ((x0 + x1 + 1) / 2.0 - side / 2, (y0 + y1 + 1) / 2.0 - side / 2, side);
    }

    /// <summary>Only a PNG is kept: anything else the service answers (a page, an error) is no icon.</summary>
    internal static bool IsPng(byte[] b) => b.Length > 8 && b.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

    /// <summary>
    /// An SVG to draw, not a page: BIMI's profile (SVG Tiny PS) has no scripts, links, outside images or styles, so one
    /// that has them is refused rather than cleaned, and nothing it names is ever fetched. A plain DOCTYPE line (which
    /// would send the renderer for the DTD) is dropped; one with entities in it is refused. Null: not drawn.
    /// </summary>
    public static string? Clean(string svg)
    {
        svg = System.Text.RegularExpressions.Regex.Replace(svg, @"<!DOCTYPE[^>\[]*>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var s = svg.ToLowerInvariant();
        string[] bad = ["<!doctype", "<!entity", "<script", "<foreignobject", "<image", "<iframe", "<a ", "<a>", "<?xml-stylesheet", "@import", "url(http", "href=\"http", "href='http", "javascript:"];
        if (!s.Contains("<svg") || bad.Any(s.Contains) || System.Text.RegularExpressions.Regex.IsMatch(s, @"\son[a-z]+\s*=")) return null;
        return Inside(svg) ? svg : null;
    }

    /// <summary>
    /// Read as XML, the way the renderer will (spaces round the "=", characters written as &amp;#104;): no link and no
    /// url() goes anywhere but to a part of the picture itself.
    /// </summary>
    static bool Inside(string svg)
    {
        try
        {
            var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null };
            using var r = System.Xml.XmlReader.Create(new StringReader(svg), settings);
            bool Css(string v) => !v.Contains('\\') && !v.Contains("@import", StringComparison.OrdinalIgnoreCase)   // a backslash can spell url( another way
                && !System.Text.RegularExpressions.Regex.IsMatch(v, @"url\(\s*[""']?\s*(?![\s""'#])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            while (r.Read())
            {
                if (r.NodeType is System.Xml.XmlNodeType.Text or System.Xml.XmlNodeType.CDATA && !Css(r.Value)) return false;
                if (r.NodeType == System.Xml.XmlNodeType.ProcessingInstruction) return false;
                if (r.NodeType != System.Xml.XmlNodeType.Element) continue;
                if (r.LocalName.ToLowerInvariant() is "script" or "foreignobject" or "image" or "iframe" or "a") return false;   // under any prefix
                while (r.MoveToNextAttribute())
                    if (r.LocalName is "base" or "src" || r.LocalName == "href" && !r.Value.TrimStart().StartsWith('#') || !Css(r.Value)) return false;
            }
            return true;
        }
        catch (System.Xml.XmlException) { return false; }
    }
}

/// <summary>A TXT lookup from this computer's own DNS servers (.NET has none built in): the records (empty for
/// none), or null when no server answered.</summary>
static class DnsTxt
{
    public static async Task<List<string>?> Ask(string name)
    {
        foreach (var server in Servers())
        {
            try { return await Query(server, name); }
            catch (Exception e) when (e is SocketException or IOException or TimeoutException or OperationCanceledException or IndexOutOfRangeException or ArgumentException) { }
        }
        return null;
    }

    static IEnumerable<IPAddress> Servers() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().DnsAddresses)
            .Where(a => !(a.IsIPv6LinkLocal || a.IsIPv6SiteLocal))
            .Distinct()
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Take(3);

    static async Task<List<string>> Query(IPAddress server, string name)
    {
        var q = new List<byte>();
        var id = (ushort)Random.Shared.Next(ushort.MaxValue);
        q.AddRange([(byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0]);   // recursion wanted, one question
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(label);
            if (b.Length is 0 or > 63) throw new ArgumentException("bad name");
            q.Add((byte)b.Length);
            q.AddRange(b);
        }
        q.AddRange([0, 0, 16, 0, 1]);   // TXT, IN

        using var udp = new UdpClient(server.AddressFamily);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await udp.SendAsync(q.ToArray(), new IPEndPoint(server, 53), cts.Token);
        var r = (await udp.ReceiveAsync(cts.Token)).Buffer;
        if (r.Length > 2 && (r[2] & 0x02) != 0)   // cut short to fit the packet (a DKIM key often is): the same question over TCP, each side's length first
        {
            using var tcp = new TcpClient(server.AddressFamily);
            await tcp.ConnectAsync(server, 53, cts.Token);
            var s = tcp.GetStream();
            await s.WriteAsync((byte[])[(byte)(q.Count >> 8), (byte)q.Count, .. q], cts.Token);
            var size = new byte[2];
            await s.ReadExactlyAsync(size, cts.Token);
            r = new byte[size[0] << 8 | size[1]];
            await s.ReadExactlyAsync(r, cts.Token);
        }
        return Parse(r, id);
    }

    /// <summary>The TXT strings of a DNS answer (each record's pieces joined), checked against the question's id.</summary>
    internal static List<string> Parse(byte[] r, ushort id)
    {
        var list = new List<string>();
        if (r.Length < 12 || (r[0] << 8 | r[1]) != id || (r[3] & 0x0F) != 0) return list;   // another answer, or an error (3: no such name)
        int qd = r[4] << 8 | r[5], an = r[6] << 8 | r[7], p = 12;
        for (int i = 0; i < qd; i++) p = SkipName(r, p) + 4;
        for (int i = 0; i < an; i++)
        {
            p = SkipName(r, p);
            int type = r[p] << 8 | r[p + 1], len = r[p + 8] << 8 | r[p + 9];
            p += 10;
            if (p + len > r.Length) break;
            if (type == 16)
            {
                var sb = new StringBuilder();
                for (int q = p; q < p + len;) { int n = r[q]; sb.Append(Encoding.UTF8.GetString(r, q + 1, Math.Min(n, p + len - q - 1))); q += n + 1; }
                list.Add(sb.ToString());
            }
            p += len;
        }
        return list;
    }

    static int SkipName(byte[] r, int p)
    {
        while (true)
        {
            int n = r[p];
            if (n == 0) return p + 1;
            if ((n & 0xC0) == 0xC0) return p + 2;   // a pointer ends the name
            p += n + 1;
        }
    }
}
