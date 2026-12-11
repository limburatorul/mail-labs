using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using static MailLabs.Strings;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MailLabs.Check")]   // DavCheck drives the sync's store side without a server

namespace MailLabs;

/// <summary>A calendar and contacts account (CalDAV / CardDAV), kept in settings next to the mail accounts.</summary>
public sealed class DavAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>The calendar server (https://caldav.fastmail.com), any address on it, or just the email address: the rest is found.</summary>
    public string Url { get; set; } = "";
    /// <summary>The contacts server when it isn't the same one (iCloud: https://contacts.icloud.com); "" = <see cref="Url"/>.</summary>
    public string CardUrl { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>A calendar subscription: <see cref="Url"/> is an .ics feed (webcal:// or https://), read-only, no sign-in.</summary>
    public bool Feed { get; set; }
    /// <summary>Signed in with Google: <see cref="Password"/> holds Google's refresh token, sent as a bearer token.</summary>
    public bool Google { get; set; }
    /// <summary>As <see cref="Account.Secret"/>: what <see cref="Secrets"/> keeps for the password.</summary>
    public string? Secret { get; set; }

    [JsonIgnore]
    public string? Password
    {
        get => Secret is null ? null : Secrets.Load(Id, Secret);
        set => Secret = string.IsNullOrEmpty(value) ? null : Secrets.Save(Id, User, value);
    }

    [JsonIgnore] public string Title => Name.Length > 0 ? Name : User;
}

public sealed partial class Settings
{
    public List<DavAccount> DavAccounts { get; set; } = [];
}

/// <summary>A calendar or address book on a server, as the settings list it. Kind is "calendar" or "contacts"; Id "local" is this computer.</summary>
public sealed record DavCollection(string Id, string Account, string Kind, string Url, string Name, string Color, bool ReadOnly, bool Enabled,
    string Components, string CTag, string Token, DateTime? Synced, string Error);

/// <summary>A provider whose servers are known, for the account form.</summary>
public sealed class DavPreset(string name, string calDav, string cardDav, string note, string[] domains, bool supported = true)
{
    public string Name { get; } = name;
    /// <summary>The calendar server; "" when it is the user's own (Nextcloud). {local} is the address' part before the @.</summary>
    public string CalDav { get; } = calDav;
    public string CardDav { get; } = cardDav;
    /// <summary>What to tell the user (app passwords), in the app's language.</summary>
    public string[] Domains { get; } = domains;
    /// <summary>False: Mail Labs can't sign in there yet (Google needs OAuth).</summary>
    public bool Supported => supported || Name == "Google" && GoogleAuth.ClientId.Length > 0;
    public string Note => Name == "Google" && Supported ? T("Sign in with Google: Mail Labs never sees your password.") : T(note);

    public string CalDavFor(string address) => Fill(CalDav, address);
    public string CardDavFor(string address) => Fill(CardDav, address);
    static string Fill(string url, string address) => url.Replace("{local}", (address.Contains('@') ? address[..address.IndexOf('@')] : address).ToLowerInvariant());
}

public static class DavPresets
{
    // Each from the provider's own pages (checked November 2026):
    // iCloud: Apple account email + app-specific password: https://support.apple.com/en-us/102654, https://support.apple.com/en-us/121539.
    //   Apple doesn't publish the host names; caldav.icloud.com / contacts.icloud.com are the ones clients use, and discovery finds the rest.
    // Fastmail: https://www.fastmail.help/hc/en-us/articles/1500000278342-Server-names-and-ports (app password required; not on Basic plans).
    // Nextcloud: https://docs.nextcloud.com/server/stable/admin_manual/issues/general_troubleshooting.html (/remote.php/dav, .well-known),
    //   https://docs.nextcloud.com/server/stable/user_manual/en/user_2fa.html (app passwords with two-factor sign-in).
    // Yahoo: CalDAV https://help.yahoo.com/kb/SLN4707.html (Yahoo ID + app password); CardDAV only in https://uk.help.yahoo.com/kb/SLN3710.html.
    // Zoho: https://help.zoho.com/portal/en/kb/calendar/syncing-other-calendars/articles/setting-up-caldav-sync-in-zoho-calendar,
    //   https://help.zoho.com/portal/en/kb/zoho-contacts/articles/carddav (regional hosts .eu .in .com.au .com.cn).
    // mailbox.org: https://kb.mailbox.org/en/private/addressbook-and-calendar/caldav-and-carddav-for-mac-os-and-ios/ (dav.mailbox.org).
    // Posteo: https://posteo.de/en/help/how-do-i-set-up-synchronisation-of-calendar-entries-from-other-calendars-in-other-programs-or-devices
    //   and https://posteo.de/en/help/how-do-i-synchronise-my-posteo-address-book-with-other-programs-or-devices (ports 8443 and 8843).
    // Google: OAuth 2.0 only: https://developers.google.com/workspace/calendar/caldav/v2/guide, https://developers.google.com/contacts/carddav.
    public static IReadOnlyList<DavPreset> All { get; } =
    [
        new("iCloud", "https://caldav.icloud.com", "https://contacts.icloud.com",
            /*T*/ "Use your Apple Account email and an app-specific password (account.apple.com › Sign-In and Security › App-Specific Passwords).",
            ["icloud.com", "me.com", "mac.com"]),
        new("Fastmail", "https://caldav.fastmail.com", "https://carddav.fastmail.com",
            /*T*/ "Use your full email address and an app password (Settings › Privacy & Security › App passwords). Basic plans don't include calendar and contacts sync.",
            ["fastmail.com", "fastmail.fm"]),
        new("Nextcloud", "", "",
            /*T*/ "Enter your Nextcloud address (https://cloud.example.com) and your user name. With two-factor sign-in, use an app password (Settings › Security).",
            []),
        new("Yahoo", "https://caldav.calendar.yahoo.com", "https://carddav.address.ymail.com",
            /*T*/ "Use your Yahoo address and an app password (Account security › Generate app password). Yahoo no longer documents contacts sync, so it may not work.",
            ["yahoo.com", "ymail.com", "rocketmail.com"]),
        new("Zoho", "https://calendar.zoho.com", "https://contacts.zoho.com/carddav",
            /*T*/ "Use your Zoho address and, with two-factor sign-in, an application-specific password. Only the calendars chosen in Zoho Calendar › Settings › Synchronize are shared.",
            ["zoho.com", "zohomail.com"]),
        new("Zoho (EU)", "https://calendar.zoho.eu", "https://contacts.zoho.eu/carddav",
            /*T*/ "Use your Zoho address and, with two-factor sign-in, an application-specific password. Only the calendars chosen in Zoho Calendar › Settings › Synchronize are shared.",
            ["zoho.eu", "zohomail.eu"]),
        new("mailbox.org", "https://dav.mailbox.org", "https://dav.mailbox.org",
            /*T*/ "Use your full address and your password, or an application password if two-factor sign-in is on.",
            ["mailbox.org"]),
        new("Posteo", "https://posteo.de:8443/calendars/{local}/default", "https://posteo.de:8843/addressbooks/{local}/default",
            /*T*/ "Use your full Posteo address and an app password.",
            ["posteo.de", "posteo.net", "posteo.eu", "posteo.org", "posteo.at", "posteo.ch", "posteo.com"]),
        new("Google", "https://apidata.googleusercontent.com/caldav/v2/", "https://www.googleapis.com/.well-known/carddav",
            /*T*/ "Google Calendar and Contacts need a Google sign-in (OAuth), which Mail Labs doesn't support yet.",
            ["gmail.com", "googlemail.com"], supported: false),
    ];

    public static DavPreset? ForAddress(string address)
    {
        int at = address.LastIndexOf('@');
        var domain = at < 0 ? "" : address[(at + 1)..].Trim().ToLowerInvariant();
        return All.FirstOrDefault(p => p.Domains.Contains(domain));
    }

    /// <summary>A Google server (or a Gmail address): it only takes OAuth.</summary>
    public static bool IsGoogle(string urlOrAddress)
    {
        if (ForAddress(urlOrAddress) is { Name: "Google" }) return true;
        var host = Uri.TryCreate(urlOrAddress.Contains("://") ? urlOrAddress : "https://" + urlOrAddress, UriKind.Absolute, out var u) ? u.Host : "";
        return host is "google.com" or "googleapis.com" or "googleusercontent.com" || host.EndsWith(".google.com") || host.EndsWith(".googleapis.com") || host.EndsWith(".googleusercontent.com");
    }
}

/// <summary>Thrown when the server turns the user name or password down.</summary>
public sealed class DavAuthException() : Exception("401");

/// <summary>A server answer Mail Labs can't go on with; the message is for the user.</summary>
public sealed class DavException(string message) : Exception(message);

/// <summary>WebDAV, CalDAV and CardDAV on the wire: request bodies, and reading multistatus answers. No network here.</summary>
public static class Dav
{
    public static readonly XNamespace D = "DAV:", C = "urn:ietf:params:xml:ns:caldav", R = "urn:ietf:params:xml:ns:carddav",
        CS = "http://calendarserver.org/ns/", A = "http://apple.com/ns/ical/";

    const string Head = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    const string Ns = "xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\" xmlns:r=\"urn:ietf:params:xml:ns:carddav\" xmlns:cs=\"http://calendarserver.org/ns/\" xmlns:a=\"http://apple.com/ns/ical/\"";

    /// <summary>PROPFIND (Depth 0) for discovery: who the user is (RFC 5397) and where their calendars or address books are (RFC 4791 6.2.1, RFC 6352 7.1.1).</summary>
    public static string FindBody(bool card) =>
        Head + $"<d:propfind {Ns}><d:prop><d:current-user-principal/><d:resourcetype/>{(card ? "<r:addressbook-home-set/>" : "<c:calendar-home-set/>")}</d:prop></d:propfind>";

    /// <summary>PROPFIND (Depth 1) of a home: its calendars or address books with what the settings show.</summary>
    public static string ListBody(bool card) =>
        Head + $"<d:propfind {Ns}><d:prop><d:resourcetype/><d:displayname/><d:current-user-privilege-set/><d:sync-token/><cs:getctag/>"
             + (card ? "" : "<a:calendar-color/><c:supported-calendar-component-set/>") + "</d:prop></d:propfind>";

    /// <summary>What is in a collection and its versions: calendar-query for events (RFC 4791 7.8), PROPFIND Depth 1 for an address book.</summary>
    public static string ETagsBody(bool card) => card
        ? Head + $"<d:propfind {Ns}><d:prop><d:getetag/><d:resourcetype/></d:prop></d:propfind>"
        : Head + $"<c:calendar-query {Ns}><d:prop><d:getetag/></d:prop><c:filter><c:comp-filter name=\"VCALENDAR\"/></c:filter></c:calendar-query>";

    /// <summary>RFC 6578 sync-collection: what changed since the token ("" the first time: everything).</summary>
    public static string SyncBody(string token) =>
        Head + $"<d:sync-collection {Ns}><d:sync-token>{SecurityElement.Escape(token)}</d:sync-token><d:sync-level>1</d:sync-level><d:prop><d:getetag/></d:prop></d:sync-collection>";

    /// <summary>calendar-multiget / addressbook-multiget: these resources, with their data.</summary>
    public static string MultigetBody(bool card, IEnumerable<string> hrefs) =>
        Head + (card ? $"<r:addressbook-multiget {Ns}><d:prop><d:getetag/><r:address-data/></d:prop>" : $"<c:calendar-multiget {Ns}><d:prop><d:getetag/><c:calendar-data/></d:prop>")
             + string.Concat(hrefs.Select(h => "<d:href>" + SecurityElement.Escape(EscapePath(h)) + "</d:href>"))
             + (card ? "</r:addressbook-multiget>" : "</c:calendar-multiget>");

    /// <summary>One &lt;response&gt;: its href as sent, the response's own status (0 when it only has propstats), and the properties found (2xx).</summary>
    public sealed record Response(string Href, int Status, Dictionary<XName, XElement> Props)
    {
        public string? Text(XName prop) => Props.TryGetValue(prop, out var e) ? e.Value.Trim() : null;
    }

    public static (List<Response> Responses, string? SyncToken) Multistatus(string xml)
    {
        // no DTD: no entity tricks (billion laughs, external files) from a server
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        var doc = XDocument.Load(reader);
        var list = new List<Response>();
        foreach (var r in doc.Root?.Elements(D + "response") ?? [])
        {
            var props = new Dictionary<XName, XElement>();
            foreach (var ps in r.Elements(D + "propstat"))
                if (StatusCode(ps.Element(D + "status")?.Value) is >= 200 and < 300)
                    foreach (var p in ps.Element(D + "prop")?.Elements() ?? []) props[p.Name] = p;
            list.Add(new(r.Element(D + "href")?.Value.Trim() ?? "", StatusCode(r.Element(D + "status")?.Value), props));
        }
        return (list, doc.Root?.Element(D + "sync-token")?.Value.Trim());
    }

    /// <summary>"HTTP/1.1 404 Not Found" → 404; 0 when absent.</summary>
    static int StatusCode(string? line) => line?.Trim().Split(' ') is [_, var code, ..] && int.TryParse(code, out int n) ? n : 0;

    static Uri? HrefIn(Response r, XName prop, Uri baseUrl) =>
        r.Props.TryGetValue(prop, out var e) && e.Element(D + "href")?.Value.Trim() is { Length: > 0 } h ? new Uri(baseUrl, h) : null;

    static bool IsKind(Response r, bool card) =>
        r.Props.TryGetValue(D + "resourcetype", out var t) && t.Element(card ? R + "addressbook" : C + "calendar") is not null;

    /// <summary>From a discovery PROPFIND: the principal, the home (when the server said it already), and whether this address is itself a calendar or address book.</summary>
    public static (Uri? Principal, Uri? Home, bool IsCollection) Discovery(string xml, Uri baseUrl, bool card)
    {
        var r = Multistatus(xml).Responses.FirstOrDefault(x => x.Props.Count > 0);
        if (r is null) return (null, null, false);
        return (HrefIn(r, D + "current-user-principal", baseUrl), HrefIn(r, card ? R + "addressbook-home-set" : C + "calendar-home-set", baseUrl), IsKind(r, card));
    }

    /// <summary>A calendar or address book found in a home.</summary>
    public sealed record Found(string Url, string Name, string Color, bool ReadOnly, string Components, string CTag, string Token);

    /// <summary>The calendars (with events, tasks or both) or address books in a home listing.</summary>
    public static List<Found> Collections(string xml, Uri baseUrl, bool card)
    {
        var found = new List<Found>();
        foreach (var r in Multistatus(xml).Responses)
        {
            if (!IsKind(r, card)) continue;
            var comps = r.Props.TryGetValue(C + "supported-calendar-component-set", out var set)
                ? string.Join(",", set.Elements(C + "comp").Select(e => (string?)e.Attribute("name") ?? "").Where(n => n.Length > 0)) : "";
            if (!card && comps.Length > 0 && !comps.Split(',').Intersect(["VEVENT", "VTODO"]).Any()) continue;   // events or tasks
            // no privilege list: assume it can be written, the server says no at the first upload if not
            bool readOnly = r.Props.TryGetValue(D + "current-user-privilege-set", out var privs)
                && !privs.Descendants(D + "privilege").Elements().Any(p => p.Name == D + "write" || p.Name == D + "write-content" || p.Name == D + "all");
            var url = new Uri(baseUrl, r.Href);
            var name = r.Text(D + "displayname") is { Length: > 0 } dn ? dn : Uri.UnescapeDataString(url.AbsolutePath.TrimEnd('/').Split('/')[^1]);
            found.Add(new(url.AbsoluteUri, name, Color(r.Text(A + "calendar-color")), readOnly, comps, r.Text(CS + "getctag") ?? "", r.Text(D + "sync-token") ?? ""));
        }
        return found;
    }

    /// <summary>Apple's #RRGGBBAA (or #RRGGBB) as #RRGGBB; "" when it isn't a colour.</summary>
    public static string Color(string? c) =>
        c is { Length: 7 or 9 } && c[0] == '#' && c[1..].All(Uri.IsHexDigit) ? c[..7].ToUpperInvariant() : "";

    /// <summary>The resources a listing or calendar-query gives, with their versions (collections in it left out).</summary>
    public static List<(string Href, string ETag)> ETags(string xml, Uri baseUrl) =>
        Multistatus(xml).Responses
            .Where(r => r.Status is 0 or (>= 200 and < 300) && !(r.Props.TryGetValue(D + "resourcetype", out var t) && t.Element(D + "collection") is not null))
            .Where(r => r.Props.ContainsKey(D + "getetag"))
            .Select(r => (Key(baseUrl, r.Href), ETag(r.Text(D + "getetag")))).ToList();

    /// <summary>
    /// A sync-collection answer: resources changed or added (with their version, "" when not given), those deleted
    /// (404), the new token, and whether the server stopped early (507 on the collection: ask again with the new token).
    /// </summary>
    public static (List<(string Href, string ETag)> Changed, List<string> Deleted, string Token, bool Truncated) Changes(string xml, Uri collection)
    {
        var (responses, token) = Multistatus(xml);
        var self = Key(collection, collection.AbsoluteUri).TrimEnd('/');
        var changed = new List<(string, string)>();
        var deleted = new List<string>();
        bool truncated = false;
        foreach (var r in responses)
        {
            var key = Key(collection, r.Href);
            if (key.TrimEnd('/') == self) { truncated |= r.Status == 507; continue; }
            if (r.Status is 404 or 410) deleted.Add(key);
            else if (r.Status is 0 or (>= 200 and < 300) && !key.EndsWith('/')) changed.Add((key, ETag(r.Text(D + "getetag"))));
        }
        return (changed, deleted, token ?? "", truncated);
    }

    /// <summary>A multiget answer: each resource's href, version and text, and the hrefs the server no longer has.</summary>
    public static (List<(string Href, string ETag, string Data)> Found, List<string> Missing) Resources(string xml, Uri baseUrl, bool card)
    {
        var found = new List<(string, string, string)>();
        var missing = new List<string>();
        foreach (var r in Multistatus(xml).Responses)
        {
            var key = Key(baseUrl, r.Href);
            if (r.Status is 404 or 410) missing.Add(key);
            else if (r.Props.TryGetValue(card ? R + "address-data" : C + "calendar-data", out var data))
                found.Add((key, ETag(r.Text(D + "getetag")), data.Value));
        }
        return (found, missing);
    }

    /// <summary>The same resource can be written "/a%40b/x.ics" or "https://host/a@b/x.ics": compared by its unescaped path.</summary>
    public static string Key(Uri baseUrl, string href) => Uri.UnescapeDataString(new Uri(baseUrl, href).AbsolutePath);

    /// <summary>A stored path back to what goes on the wire, a segment at a time.</summary>
    public static string EscapePath(string path) => string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>An ETag as If-Match wants it: quoted. Some servers send it bare in XML.</summary>
    public static string ETag(string? e) => e is not { Length: > 0 } ? "" : e.StartsWith('"') || e.StartsWith("W/") ? e : "\"" + e + "\"";
}

/// <summary>An answer from a DAV server: its status, body, the address it came from after redirects, and the ETag header.</summary>
sealed record DavReply(int Status, string Body, Uri Url, string ETag)
{
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>
/// One account's HTTP connection. Basic or Digest sign-in as the server asks (HttpClient answers the challenge, then
/// sends it up front); redirects followed by hand so WebDAV methods and bodies survive them, never from https to http.
/// </summary>
sealed class DavHttp : IDisposable
{
    readonly HttpClient http;

    readonly Func<CancellationToken, Task<string>>? bearer;

    /// <summary>With <paramref name="bearer"/>: OAuth (Google), a fresh access token on every request; else the user name and password.</summary>
    public DavHttp(string user, string password, Func<CancellationToken, Task<string>>? bearer = null)
    {
        this.bearer = bearer;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, Credentials = bearer is null ? new NetworkCredential(user, password) : null, PreAuthenticate = bearer is null,
            AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 100 * 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MailLabs/1.0");
    }

    public async Task<DavReply> Send(string method, Uri url, string? body, string? depth, CancellationToken ct,
        string contentType = "application/xml; charset=utf-8", string? ifMatch = null, bool ifNoneMatch = false)
    {
        for (int hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), url);
            if (body is not null) req.Content = new StringContent(body, Encoding.UTF8) { Headers = { ContentType = MediaTypeHeaderValue.Parse(contentType) } };
            if (depth is not null) req.Headers.TryAddWithoutValidation("Depth", depth);
            if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await bearer(ct));
            if (ifMatch is { Length: > 0 } && !ifMatch.StartsWith("W/")) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);   // a weak tag can never match: send none
            if (ifNoneMatch) req.Headers.TryAddWithoutValidation("If-None-Match", "*");
            using var res = await http.SendAsync(req, ct);
            int code = (int)res.StatusCode;
            if (code is 301 or 302 or 307 or 308 && res.Headers.Location is { } loc && hop < 5)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
                if (url.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps) throw new DavException(T("The server sent Mail Labs to an address that isn't secure (http)."));
                url = next;
                continue;
            }
            if (code == 401) throw new DavAuthException();
            var text = await res.Content.ReadAsStringAsync(ct);
            return new DavReply(code, text, url, res.Headers.TryGetValues("ETag", out var tags) ? Dav.ETag(tags.First()) : "");
        }
    }

    public void Dispose() => http.Dispose();
}
