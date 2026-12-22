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
        $"vacation :days {Math.Clamp(days, 1, 30)} :subject {Quote(subject)} :addresses [{string.Join(", ", addresses.Select(Quote))}] {Quote(text.Replace("\r\n", "\n").Replace("\n", "\r\n"))};\r\n";

    /// <summary>
    /// The account's whole script: its out-of-office reply when on, then the filters that Sieve can say, when they run on
    /// the server. Null when there is neither. A filter with anything Sieve can't do here (body, regex, tags, spam, another
    /// account's folder) stays on this computer only.
    /// </summary>
    public static string? Script(Settings s, Account a)
    {
        var need = new SortedSet<string>(StringComparer.Ordinal);
        var body = new StringBuilder();
        if (s.VacationOn.Contains(a.Id) && s.VacationText.Trim().Length > 0)
        {
            need.Add("vacation");
            body.Append(Vacation(s.VacationSubject, s.VacationText, 7, a.Aliases.Select(x => x.Email).Prepend(a.Email)));
        }
        if (s.ServerFilters.Contains(a.Id))
            foreach (var r in s.Rules.Where(r => r.Enabled && (r.AccountId is null || r.AccountId == a.Id)))
                if (Filter(r, a, need) is { } text) body.Append(text);
        return body.Length == 0 ? null : $"require [{string.Join(", ", need.Select(Quote))}];\r\n" + body;
    }

    /// <summary>
    /// The filters as this computer runs them on new mail: a copy the server already made (its script is up to date) isn't
    /// made again. The other actions change nothing the second time.
    /// </summary>
    public static IEnumerable<Rule> Here(Settings s, Account a)
    {
        if (!s.ServerFilters.Contains(a.Id) || Stale(s, a)) return s.Rules;
        return s.Rules.Select(r => r.Actions.Any(x => x.Kind == Act.Copy) && Filter(r, a, new HashSet<string>()) is not null
            ? new Rule { Name = r.Name, Enabled = r.Enabled, MatchAll = r.MatchAll, AccountId = r.AccountId, Conds = r.Conds, Actions = [.. r.Actions.Where(x => x.Kind != Act.Copy)] } : r);
    }

    /// <summary>One filter as "if …{ … }", or null when Sieve can't say all of it.</summary>
    internal static string? Filter(Rule r, Account a, ISet<string> need)
    {
        var tests = new List<string>();
        foreach (var c in r.Conds)
        {
            string? header = c.Field switch { Field.From => "\"from\"", Field.To => "\"to\"", Field.Cc => "\"cc\"", Field.AnyRecipient => "[\"to\", \"cc\"]", Field.Subject => "\"subject\"", _ => null };
            string v = c.Value.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?");   // literal in :matches
            string? t = c.Field == Field.Size && long.TryParse(c.Value, out var kb)
                ? c.Op switch { Op.GreaterThan => $"size :over {kb}K", Op.LessThan => $"size :under {kb}K", _ => null }
                : header is null ? null : c.Op switch
                {
                    Op.Contains => $"header :contains {header} {Quote(c.Value)}",
                    Op.NotContains => $"not header :contains {header} {Quote(c.Value)}",
                    Op.Is => $"header :is {header} {Quote(c.Value)}",
                    Op.IsNot => $"not header :is {header} {Quote(c.Value)}",
                    Op.StartsWith => $"header :matches {header} {Quote(v + "*")}",
                    Op.EndsWith => $"header :matches {header} {Quote("*" + v)}",
                    _ => null,
                };
            if (t is null) return null;
            if (header is not null && c.Op is Op.Is or Op.IsNot or Op.StartsWith or Op.EndsWith && c.Field != Field.Subject)
                t = t.Replace("header :", "address :");   // "is ana@x.com" means the address, not "Ana <ana@x.com>"
            tests.Add(t);
        }
        var acts = new List<string>();
        bool moved = false;
        foreach (var x in r.Actions)
        {
            if (moved && x.Kind is Act.Move or Act.Delete) continue;   // it left already, as here
            string? folder = x.Kind is Act.Move or Act.Copy ? Mailer.ResolveFolder(x.Value) is { } f && f.Account == a.Id ? f.Path : null
                : x.Kind == Act.Delete ? Store.Folders(a.Id).FirstOrDefault(f => f.Role == "trash")?.Path : null;
            string? act = x.Kind switch
            {
                Act.Move or Act.Delete when folder is not null => $"fileinto {Quote(folder)};",
                Act.Copy when folder is not null => $"fileinto :copy {Quote(folder)};",
                Act.MarkRead => "addflag \"\\\\Seen\";",
                Act.Flag => "addflag \"\\\\Flagged\";",
                Act.Stop => "stop;",
                _ => null,
            };
            if (act is null) return null;
            if (act.StartsWith("fileinto")) need.Add("fileinto");
            if (act.StartsWith("fileinto :copy")) need.Add("copy");
            if (act.StartsWith("addflag")) need.Add("imap4flags");
            moved |= x.Kind is Act.Move or Act.Delete;
            acts.Add(act);
        }
        if (moved && acts[^1] != "stop;") acts.Add("stop;");   // here a moved message goes through no other filter; Sieve would file it again
        if (tests.Count == 0 || acts.Count == 0) return null;
        var test = tests.Count == 1 ? tests[0] : (r.MatchAll ? "allof" : "anyof") + " (" + string.Join(", ", tests) + ")";
        return $"# {r.Name.Replace("\r", " ").Replace("\n", " ")}\r\nif {test} {{\r\n  {string.Join("\r\n  ", acts)}\r\n}}\r\n";
    }

    /// <summary>Puts the account's script (<see cref="Script"/>) on its server, or switches ours off when it is empty: what went wrong, or null.</summary>
    public static async Task<string?> Update(Settings s, Account a, CancellationToken ct = default)
    {
        var script = Script(s, a);
        var why = await Set(a, script, ct);
        if (why is null) Store.Set("sieve." + a.Id, script ?? "");
        return why;
    }

    /// <summary>The filters changed since the server got them (for <see cref="Settings.ServerFilters"/> accounts, after Settings).</summary>
    public static bool Stale(Settings s, Account a) => s.ServerFilters.Contains(a.Id) && (Script(s, a) ?? "") != (Store.Get("sieve." + a.Id) ?? "");

    /// <summary>Whether the account can have a script at all: IMAP, signed in with a password.</summary>
    public static bool Possible(Account a) => a.Kind == "imap" && a.Auth.Length == 0;

    /// <summary>Turns the reply on (with a script) or off (null). Returns what went wrong, or null.</summary>
    public static async Task<string?> Set(Account a, string? script, CancellationToken ct = default)
    {
        if (!Possible(a)) return T("Server filters and the out-of-office reply need an IMAP account signed in with a password.");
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
            if (other is not null) return T("The server already runs its own filters ({0}); ours weren't put there, so they keep working.", other[..other.LastIndexOf(' ')].Trim('"'));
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
