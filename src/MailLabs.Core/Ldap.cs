using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using static MailLabs.Strings;

namespace MailLabs;

public sealed partial class Settings
{
    /// <summary>A company directory searched for addresses while writing: ldaps://host[:636] (ldap:// only without a password).</summary>
    public string LdapUrl { get; set; } = "";
    /// <summary>Where the search starts, e.g. dc=example,dc=com.</summary>
    public string LdapBase { get; set; } = "";
    /// <summary>The DN signed in as; "" = anonymous.</summary>
    public string LdapUser { get; set; } = "";
    /// <summary>As <see cref="Account.Secret"/>.</summary>
    public string? LdapSecret { get; set; }
}

/// <summary>
/// The smallest LDAPv3 client that finds people: a simple bind, then one search for names or addresses containing
/// what was typed (cn, displayName, mail), BER encoded by hand. The password only goes over TLS (ldaps://).
/// </summary>
public static class Ldap
{
    public static string? Password(Settings s) => s.LdapSecret is null ? null : Secrets.Load("ldap", s.LdapSecret);
    public static void SetPassword(Settings s, string password) => s.LdapSecret = password.Length == 0 ? null : Secrets.Save("ldap", s.LdapUser, password);

    /// <summary>People whose name or address contains <paramref name="text"/>, at most <paramref name="max"/>. Throws <see cref="IOException"/> with the reason.</summary>
    public static async Task<List<(string Name, string Email)>> Search(Settings s, string text, int max = 10, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(s.LdapUrl, UriKind.Absolute, out var url) || url.Scheme is not ("ldap" or "ldaps")) throw new IOException(T("The directory's address should start with ldaps://"));
        bool tls = url.Scheme == "ldaps";
        var password = Password(s) ?? "";
        if (!tls && password.Length > 0) throw new IOException(T("The password is only sent over ldaps://"));
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(15_000);
        await tcp.ConnectAsync(url.Host, url.Port > 0 ? url.Port : tls ? 636 : 389, timeout.Token);
        Stream stream = tcp.GetStream();
        if (tls)
        {
            var ssl = new SslStream(stream);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.Host }, timeout.Token);
            stream = ssl;
        }
        // BindRequest [APPLICATION 0] { version 3, name, simple [0] password }
        await Send(stream, 1, Tlv(0x60, Int(3), Str(0x04, s.LdapUser), Str(0x80, password)), timeout.Token);
        var (op, body) = await Read(stream, timeout.Token);
        if (op != 0x61 || Result(body) is { } bad and not 0) throw new IOException(T("The directory refused the sign-in ({0}).", op == 0x61 ? Result(body)!.Value : op));
        // SearchRequest [APPLICATION 3]: base, wholeSubtree, neverDeref, sizeLimit, timeLimit 10 s, typesOnly false, filter, attributes
        var safe = new string(text.Where(c => c is not ('*' or '(' or ')' or '\\' or '\0')).ToArray());
        var filter = Tlv(0xA1, Sub("cn", safe), Sub("displayName", safe), Sub("mail", safe));   // (|(cn=*x*)(displayName=*x*)(mail=*x*))
        var attrs = Tlv(0x30, Str(0x04, "cn"), Str(0x04, "displayName"), Str(0x04, "mail"));
        await Send(stream, 2, Tlv(0x63, Str(0x04, s.LdapBase), Enum(2), Enum(0), Int(max), Int(10), [0x01, 0x01, 0x00], filter, attrs), timeout.Token);
        var found = new List<(string, string)>();
        while (true)
        {
            (op, body) = await Read(stream, timeout.Token);
            if (op == 0x64) { if (Entry(body) is { } e) found.Add(e); continue; }   // SearchResultEntry
            if (op == 0x65) break;   // SearchResultDone (a size limit reached is fine: what came is kept)
        }
        await Send(stream, 3, [0x42, 0x00], timeout.Token);   // UnbindRequest
        return found;
    }

    /// <summary>For address completion: the directory's people not already in <paramref name="known"/>; nothing (no error) when there is no directory or it can't be reached.</summary>
    public static async Task<List<Contact>> Complete(string text, IEnumerable<Contact> known)
    {
        if (Mailer.S.LdapUrl.Length == 0 || text.Length < 3) return [];
        try
        {
            var have = known.Select(k => k.Email.ToLowerInvariant()).ToHashSet();
            return [.. (await Search(Mailer.S, text, 8)).Where(p => have.Add(p.Email.ToLowerInvariant())).Select(p => new Contact { Name = p.Name, Email = p.Email })];
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return []; }
    }

    // ---------- BER ----------

    static byte[] Len(int n) => n < 128 ? [(byte)n] : n < 256 ? [0x81, (byte)n] : n < 65536 ? [0x82, (byte)(n >> 8), (byte)n] : [0x83, (byte)(n >> 16), (byte)(n >> 8), (byte)n];
    internal static byte[] Tlv(byte tag, params byte[][] parts) { var v = parts.SelectMany(p => p).ToArray(); return [tag, .. Len(v.Length), .. v]; }
    internal static byte[] Str(byte tag, string s) => Tlv(tag, Encoding.UTF8.GetBytes(s));
    internal static byte[] Int(int n) => n < 128 ? [0x02, 0x01, (byte)n] : [0x02, 0x02, (byte)(n >> 8), (byte)n];
    internal static byte[] Enum(int n) => [0x0A, 0x01, (byte)n];
    static byte[] Sub(string attr, string any) => Tlv(0xA4, Str(0x04, attr), Tlv(0x30, Str(0x81, any)));

    static Task Send(Stream s, int id, byte[] op, CancellationToken ct) => s.WriteAsync(Tlv(0x30, Int(id), op), ct).AsTask();

    /// <summary>One LDAPMessage: its protocol op's tag and contents.</summary>
    static async Task<(byte Op, byte[] Body)> Read(Stream s, CancellationToken ct)
    {
        var msg = await Element(s, ct);
        int i = 0;
        Skip(msg.Value, ref i);   // messageID
        var (tag, body) = Next(msg.Value, ref i);
        return (tag, body);
    }

    static async Task<(byte Tag, byte[] Value)> Element(Stream s, CancellationToken ct)
    {
        var head = new byte[2];
        await s.ReadExactlyAsync(head, ct);
        int len = head[1];
        if ((len & 0x80) != 0)
        {
            int n = len & 0x7F;
            if (n is 0 or > 3) throw new IOException(T("The directory's answer couldn't be read."));
            var more = new byte[n];
            await s.ReadExactlyAsync(more, ct);
            len = more.Aggregate(0, (a, b) => (a << 8) | b);
        }
        if (len > 1 << 20) throw new IOException(T("The directory's answer couldn't be read."));
        var value = new byte[len];
        await s.ReadExactlyAsync(value, ct);
        return (head[0], value);
    }

    static (byte Tag, byte[] Value) Next(byte[] b, ref int i)
    {
        byte tag = b[i++];
        int len = b[i++];
        if ((len & 0x80) != 0) { int n = len & 0x7F; len = 0; for (int k = 0; k < n; k++) len = (len << 8) | b[i++]; }
        var v = b[i..(i + len)];
        i += len;
        return (tag, v);
    }

    static void Skip(byte[] b, ref int i) => Next(b, ref i);

    static int? Result(byte[] body) { int i = 0; var (tag, v) = Next(body, ref i); return tag == 0x0A && v.Length > 0 ? v[0] : null; }

    /// <summary>A SearchResultEntry's display name and first address; null without an address.</summary>
    static (string, string)? Entry(byte[] body)
    {
        int i = 0;
        Skip(body, ref i);   // objectName
        var (_, list) = Next(body, ref i);
        string name = "", display = "", mail = "";
        for (int j = 0; j < list.Length;)
        {
            var (_, attr) = Next(list, ref j);
            int k = 0;
            var type = Encoding.UTF8.GetString(Next(attr, ref k).Value);
            var (_, vals) = Next(attr, ref k);
            if (vals.Length == 0) continue;
            int m = 0;
            var first = Encoding.UTF8.GetString(Next(vals, ref m).Value);
            if (type.Equals("mail", StringComparison.OrdinalIgnoreCase)) mail = first;
            else if (type.Equals("displayName", StringComparison.OrdinalIgnoreCase)) display = first;
            else if (type.Equals("cn", StringComparison.OrdinalIgnoreCase)) name = first;
        }
        return mail.Contains('@') ? (display.Length > 0 ? display : name, mail) : null;
    }
}
