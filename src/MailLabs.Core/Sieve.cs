using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// The out-of-office reply, kept on the mail server (Sieve "vacation", uploaded over ManageSieve, RFC 5804), so it
/// answers while this computer is off. Our script is named "maillabs"; a server that already runs another active
/// script is left alone (activating ours would switch that one off). Passwords only, over TLS (loopback aside, for the check).
/// </summary>
public static class Sieve
{
    public const string ScriptName = "maillabs";
    public static int Port = 4190;

    static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The script: answer each sender once every <paramref name="days"/> days, as any of the account's addresses.</summary>
    public static string Vacation(string subject, string text, int days, IEnumerable<string> addresses) =>
        "require [\"vacation\"];\r\n" +
        $"vacation :days {Math.Clamp(days, 1, 30)} :subject {Quote(subject)} :addresses [{string.Join(", ", addresses.Select(Quote))}] {Quote(text.Replace("\r\n", "\n").Replace("\n", "\r\n"))};\r\n";

    /// <summary>Turns the reply on (with a script) or off (null). Returns what went wrong, or null.</summary>
    public static async Task<string?> Set(Account a, string? script, CancellationToken ct = default)
    {
        if (a.Kind != "imap" || a.Auth.Length > 0) return T("The out-of-office reply needs an IMAP account signed in with a password.");
        try
        {
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(30_000);
            await tcp.ConnectAsync(a.InHost, Port, timeout.Token);
            Stream stream = tcp.GetStream();
            var c = new Conn(stream, timeout.Token);
            var caps = await c.Reply();
            if (caps.Contains("\"STARTTLS\"", StringComparison.OrdinalIgnoreCase))
            {
                await c.Send("STARTTLS\r\n");
                await c.Reply();
                if (!c.Ok) return T("The server refused: {0}", c.Last);
                var ssl = new SslStream(stream);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = a.InHost }, timeout.Token);
                c = new Conn(ssl, timeout.Token);
                caps = await c.Reply();   // capabilities again, now over TLS
            }
            else if (!System.Net.IPAddress.TryParse(a.InHost, out var ip) || !System.Net.IPAddress.IsLoopback(ip))
                return T("{0} doesn't offer ManageSieve over TLS, so the password isn't sent.", a.InHost);
            if (!caps.Contains("PLAIN", StringComparison.OrdinalIgnoreCase)) return T("{0} doesn't take a password over ManageSieve.", a.InHost);
            var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + a.User + "\0" + (a.Password ?? "")));
            await c.Send($"AUTHENTICATE \"PLAIN\" \"{plain}\"\r\n");
            await c.Reply();
            if (!c.Ok) return T("The server refused: {0}", c.Last);
            await c.Send("LISTSCRIPTS\r\n");
            var list = await c.Reply();
            var other = list.Split("\r\n").FirstOrDefault(l => l.EndsWith(" ACTIVE", StringComparison.OrdinalIgnoreCase) && !l.StartsWith(Quote(ScriptName), StringComparison.Ordinal));
            if (other is not null) return T("The server already runs its own filters ({0}); the out-of-office reply wasn't set so they keep working.", other[..other.LastIndexOf(' ')].Trim('"'));
            if (script is null) await c.Send("SETACTIVE \"\"\r\n");
            else
            {
                var bytes = Encoding.UTF8.GetByteCount(script);
                await c.Send($"PUTSCRIPT {Quote(ScriptName)} {{{bytes}+}}\r\n{script}\r\n");
                await c.Reply();
                if (!c.Ok) return T("The server refused: {0}", c.Last);
                await c.Send($"SETACTIVE {Quote(ScriptName)}\r\n");
            }
            await c.Reply();
            if (!c.Ok) return T("The server refused: {0}", c.Last);
            await c.Send("LOGOUT\r\n");
            return null;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        { return T("ManageSieve on {0} couldn't be reached: {1}", a.InHost, e.Message); }
    }

    /// <summary>Lines in, until the OK / NO / BYE that ends a reply.</summary>
    sealed class Conn(Stream s, CancellationToken ct)
    {
        readonly StreamReader reader = new(s, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        public bool Ok { get; private set; }
        public string Last { get; private set; } = "";

        public async Task Send(string text) { await s.WriteAsync(Encoding.UTF8.GetBytes(text), ct); await s.FlushAsync(ct); }

        public async Task<string> Reply()
        {
            var all = new StringBuilder();
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                all.Append(line).Append("\r\n");
                if (line.StartsWith("OK", StringComparison.OrdinalIgnoreCase) || line.StartsWith("NO", StringComparison.OrdinalIgnoreCase) || line.StartsWith("BYE", StringComparison.OrdinalIgnoreCase))
                {
                    Ok = line.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
                    Last = line;
                    return all.ToString().TrimEnd();
                }
            }
            throw new IOException(T("The connection closed."));
        }
    }
}
