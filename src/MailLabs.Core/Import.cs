using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>An account found in another mail app, with what else can come along (local mail folders, filters).</summary>
public sealed class Found
{
    public string Source { get; init; } = "";
    public Account Account { get; init; } = new();
    /// <summary>Thunderbird keeps POP and Local Folders mail here as mbox files.</summary>
    public string? MailDir { get; init; }
    public string? FiltersFile { get; init; }
    /// <summary>"user@host" as Thunderbird writes it in folder URIs, to map filter targets.</summary>
    public string ServerKey { get; init; } = "";
    public string Note { get; init; } = "";
    public bool Selected { get; set; } = true;
    public string Title => $"{Account.Title}   {Account.Where}" + (Note.Length > 0 ? $"  ({Note})" : "");
}

/// <summary>Reads accounts, mail, filters, contacts, calendars and spam training from Thunderbird, Outlook, eM Client and plain mbox/eml files.</summary>
public static partial class Import
{
    // ---------- Thunderbird ----------

    /// <summary>Where Thunderbird keeps profiles.ini: %APPDATA% on Windows; on Linux ~/.thunderbird, or inside Flatpak or Snap.</summary>
    static string TbRoot
    {
        get
        {
            if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Thunderbird");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new[] { ".thunderbird", ".var/app/org.mozilla.Thunderbird/.thunderbird", "snap/thunderbird/common/.thunderbird" }
                .Select(p => Path.Combine(home, p)).FirstOrDefault(p => File.Exists(Path.Combine(p, "profiles.ini"))) ?? Path.Combine(home, ".thunderbird");
        }
    }

    /// <summary>Profiles with a prefs.js, the one Thunderbird starts with first.</summary>
    public static List<string> ThunderbirdProfiles()
    {
        var ini = Path.Combine(TbRoot, "profiles.ini");
        if (!File.Exists(ini)) return [];
        var paths = new List<(string Path, bool Default)>();
        string? path = null; bool rel = true, isDefault = false; string section = "";
        var defaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Flush() { if (path is not null) paths.Add((rel ? Path.Combine(TbRoot, path.Replace('/', Path.DirectorySeparatorChar)) : path, isDefault)); path = null; rel = true; isDefault = false; }
        foreach (var line in File.ReadAllLines(ini))
        {
            if (line.StartsWith('[')) { Flush(); section = line; continue; }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            string k = line[..eq], v = line[(eq + 1)..];
            if (section.StartsWith("[Install", StringComparison.Ordinal) && k == "Default") defaults.Add(Path.Combine(TbRoot, v.Replace('/', Path.DirectorySeparatorChar)));
            else if (k == "Path") path = v;
            else if (k == "IsRelative") rel = v == "1";
            else if (k == "Default") isDefault = v == "1";
        }
        Flush();
        return [.. paths.Where(p => File.Exists(Path.Combine(p.Path, "prefs.js")))
            .OrderByDescending(p => defaults.Contains(p.Path)).ThenByDescending(p => new FileInfo(Path.Combine(p.Path, "prefs.js")).Length)
            .Select(p => p.Path)];
    }

    [GeneratedRegex(@"^user_pref\(""([^""]+)"",\s*(.*)\);\s*$")] private static partial Regex Pref();

    public static Dictionary<string, string> ReadPrefs(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var m = Pref().Match(line.TrimEnd('\r'));
            if (!m.Success) continue;
            var v = m.Groups[2].Value.Trim();
            if (v.Length >= 2 && v[0] == '"') v = Regex.Unescape(v[1..^1]);
            d[m.Groups[1].Value] = v;
        }
        return d;
    }

    static Sec SecOf(string? socketType) => socketType switch { "3" => Sec.Ssl, "2" => Sec.StartTls, _ => Sec.None };

    public static List<Found> Thunderbird(string profile) => Thunderbird(ReadPrefs(File.ReadAllText(Path.Combine(profile, "prefs.js"))), profile);

    public static List<Found> Thunderbird(Dictionary<string, string> p, string profile)
    {
        string? P(string k) => p.TryGetValue(k, out var v) ? v : null;
        var list = new List<Found>();
        foreach (var acc in (P("mail.accountmanager.accounts") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var server = P($"mail.account.{acc}.server");
            if (server is null) continue;
            string S(string k) => P($"mail.server.{server}.{k}") ?? "";
            var type = S("type");
            if (type is not ("imap" or "pop3" or "none")) continue;   // news and RSS aren't mail accounts here
            var identities = (P($"mail.account.{acc}.identities") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            var identity = identities.FirstOrDefault();
            string I(string k) => identity is null ? "" : P($"mail.identity.{identity}.{k}") ?? "";
            // An identity's signature: a file when it says so (sig_file), else the text typed in its settings, HTML or plain.
            string SigOf(string id)
            {
                string V(string k) => P($"mail.identity.{id}.{k}") ?? "";
                if (V("attach_signature") == "true")
                    return Sig.FromFile(V("sig_file-rel") is { Length: > 0 } r && r.StartsWith("[ProfD]") ? Path.Combine(profile, r[7..].Replace('/', Path.DirectorySeparatorChar)) : V("sig_file"));
                var text = V("htmlSigText");
                return text.Trim().Length == 0 ? "" : V("htmlSigFormat") == "true" ? Sig.EmbedLocalPictures(Html.Safe(text), null).Trim() : Sig.FromText(text);
            }
            var smtp = identity is not null && P($"mail.identity.{identity}.smtpServer") is { } s1 ? s1 : P("mail.smtp.defaultserver");
            string O(string k) => smtp is null ? "" : P($"mail.smtpserver.{smtp}.{k}") ?? "";

            var dir = S("directory-rel") is { Length: > 0 } rel ? Path.Combine(profile, rel.Replace("[ProfD]", "").Replace('/', Path.DirectorySeparatorChar)) : S("directory");
            var a = new Account
            {
                Kind = type == "none" ? "local" : type,
                Name = type == "none" ? "Local Folders (Thunderbird)" : S("name"),
                Email = I("useremail"),
                DisplayName = I("fullName"),
                // The window that adds the account moves these into the signature library (Sig.Adopt).
                Signature = identity is null ? "" : SigOf(identity),
                Aliases = [.. identities.Skip(1).Select(id => new Identity
                {
                    Name = P($"mail.identity.{id}.fullName") ?? "", Email = P($"mail.identity.{id}.useremail") ?? "",
                    ReplyTo = P($"mail.identity.{id}.reply_to") ?? "", Signature = SigOf(id),
                }).Where(x => x.Email.Contains('@'))],
                InHost = type == "none" ? "" : S("hostname"),
                User = S("userName"),
                InSec = SecOf(S("socketType")),
                LeaveOnServer = S("leave_on_server") != "false",
                OutHost = O("hostname"),
                OutSec = SecOf(O("try_ssl")),
            };
            a.InPort = int.TryParse(S("port"), out var ip) ? ip : (type, a.InSec) switch { ("imap", Sec.Ssl) => 993, ("imap", _) => 143, ("pop3", Sec.Ssl) => 995, _ => 110 };
            a.OutPort = int.TryParse(O("port"), out var op) ? op : a.OutSec == Sec.Ssl ? 465 : 587;
            a.OutUser = O("username") is { } ou && ou != a.User ? ou : "";
            if (a.Email.Length == 0 && a.User.Contains('@')) a.Email = a.User;
            var filters = dir.Length > 0 ? Path.Combine(dir, "msgFilterRules.dat") : null;
            list.Add(new Found
            {
                Source = "Thunderbird", Account = a,
                MailDir = type is "pop3" or "none" && Directory.Exists(dir) ? dir : null,
                FiltersFile = filters is not null && File.Exists(filters) ? filters : null,
                ServerKey = (type == "none" ? "nobody@Local Folders" : $"{a.User}@{a.InHost}").ToLowerInvariant(),
                Note = S("authMethod") == "10" ? T("used OAuth in Thunderbird: enter an app password") : "",
            });
        }
        return list;
    }

    /// <summary>The same account, in another mail app and here.</summary>
    public static bool Same(Account a, Account b) =>
        a.Email.Equals(b.Email, StringComparison.OrdinalIgnoreCase) && a.InHost.Equals(b.InHost, StringComparison.OrdinalIgnoreCase) && a.Kind == b.Kind;

    /// <summary>The Thunderbird accounts on this computer that have a filter file, over every profile.</summary>
    public static List<Found> ThunderbirdFilterFiles() => [.. ThunderbirdProfiles().SelectMany(p => Thunderbird(p)).Where(f => f.FiltersFile is not null)];

    /// <summary>
    /// The filters' "uri:imap://user%40host@host/INBOX/Sub" targets become "accountId|path" in the account the filters are
    /// for (a filter here moves only inside its own account). A filter whose folder is somewhere else, or isn't
    /// there by <paramref name="exists"/>, goes to <paramref name="skipped"/>.
    /// </summary>
    public static void MapFilterFolders(List<Rule> rules, Account target, List<string>? skipped = null, Func<string, bool>? exists = null)
    {
        var own = (target.Kind == "local" ? "nobody@Local Folders" : $"{target.User}@{target.InHost}").ToLowerInvariant();   // as Found.ServerKey
        rules.RemoveAll(r =>
        {
            foreach (var act in r.Actions.Where(a => a.Value.StartsWith("uri:", StringComparison.Ordinal)))
            {
                var uri = act.Value[4..];
                act.Value = "";
                // scheme://user@host/path, split by hand: System.Uri doesn't take "Local%20Folders" for a host.
                int start = uri.IndexOf("://", StringComparison.Ordinal) + 3, slash = start < 3 ? -1 : uri.IndexOf('/', start);
                if (slash > 0)
                {
                    var value = target.Id + "|" + Uri.UnescapeDataString(uri[(slash + 1)..]);
                    if (Uri.UnescapeDataString(uri[start..slash]).ToLowerInvariant() == own && (exists is null || exists(value))) act.Value = value;
                }
                if (act.Value.Length > 0) continue;
                skipped?.Add($"{r.Name}: " + T("the folder isn't here: {0}", Uri.UnescapeDataString(uri)));
                return true;
            }
            return false;
        });
    }

    /// <summary>
    /// A msgFilterRules.dat read for an account here: the filters that can come over as they are, and "name: why" for
    /// each that can't. Nothing is added to the settings: the list is shown first (<see cref="FilterReport"/>).
    /// <paramref name="fresh"/>: accounts added a moment ago, whose folders haven't arrived yet and are taken on trust.
    /// </summary>
    public static (List<Rule> Rules, List<string> Skipped) ThunderbirdFilters(string file, Account target, Settings s, IReadOnlyCollection<Account>? fresh = null)
    {
        string text;
        try
        {
            if (new FileInfo(file).Length > 1 << 20) return ([], [T("The file is too big to be a filter file.")]);
            text = File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ([], [e.Message]); }
        var skipped = new List<string>();
        var rules = Filters.ParseThunderbird(text, skipped);
        MapFilterFolders(rules, target, skipped, fresh?.Contains(target) == true ? null : v => Mailer.ResolveFolder(v) is not null);
        rules.RemoveAll(r =>
        {
            if (!s.Rules.Any(x => x.Name == r.Name && x.AccountId == target.Id)) return false;
            skipped.Add($"{r.Name}: " + T("a filter with this name is already here"));
            return true;
        });
        foreach (var r in rules) r.AccountId = target.Id;
        return (rules, skipped);
    }

    /// <summary>What an import of filters would do, to read before saying yes.</summary>
    public static string FilterReport(IReadOnlyList<Rule> rules, IReadOnlyList<string> skipped)
    {
        var lines = new List<string> { rules.Count == 0 ? T("No filters to import.") : N(rules.Count, "{0} filter to import:", "{0} filters to import:") };
        lines.AddRange(rules.Select(r => "    " + r.Name + (r.Enabled ? "" : "  (" + T("switched off") + ")")));
        if (skipped.Count > 0) lines.AddRange(["", T("Not imported:"), .. skipped.Select(x => "    " + x)]);
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Copies a SQLite file Thunderbird may hold open, then reads the copy.</summary>
    static T WithCopy<T>(string file, Func<SqliteConnection, T> read)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "maillabs-" + Guid.NewGuid().ToString("N") + ".sqlite");
        File.Copy(file, tmp);
        try
        {
            using var c = new SqliteConnection($"Data Source={tmp};Mode=ReadOnly;Pooling=False");
            c.Open();
            return read(c);
        }
        finally { File.Delete(tmp); }
    }

    public static List<Contact> ThunderbirdContacts(string profile)
    {
        var all = new List<Contact>();
        foreach (var file in Directory.GetFiles(profile, "*.sqlite").Where(f => Path.GetFileName(f) is var n && (n.StartsWith("abook", StringComparison.OrdinalIgnoreCase) || n == "history.sqlite")))
        {
            all.AddRange(WithCopy(file, c =>
            {
                var cards = new Dictionary<string, Dictionary<string, string>>();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT card, name, value FROM properties";
                try
                {
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        if (r.IsDBNull(2)) continue;
                        var card = r.GetString(0);
                        if (!cards.TryGetValue(card, out var d)) cards[card] = d = [];
                        d[r.GetString(1)] = r.GetString(2);
                    }
                }
                catch (SqliteException) { return new List<Contact>(); }   // not an address book after all
                var list = new List<Contact>();
                foreach (var d in cards.Values)
                {
                    if (d.TryGetValue("_vCard", out var vcard) && Pim.ReadVcf(vcard).FirstOrDefault() is { } fromCard) { list.Add(fromCard); continue; }
                    if (!d.TryGetValue("PrimaryEmail", out var email) || email.Length == 0) continue;
                    var name = d.GetValueOrDefault("DisplayName") ?? $"{d.GetValueOrDefault("FirstName")} {d.GetValueOrDefault("LastName")}".Trim();
                    list.Add(new Contact { Name = name, Email = email, Phone = d.GetValueOrDefault("CellularNumber") ?? d.GetValueOrDefault("WorkPhone") ?? "", Notes = d.GetValueOrDefault("Notes") ?? "" });
                }
                return list;
            }));
        }
        return [.. all.GroupBy(c => c.Email.ToLowerInvariant()).Select(g => g.First())];
    }

    public static List<CalEvent> ThunderbirdCalendar(string profile)
    {
        var file = Path.Combine(profile, "calendar-data", "local.sqlite");
        if (!File.Exists(file)) return [];
        return WithCopy(file, c =>
        {
            var list = new List<CalEvent>();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT e.id, e.title, e.event_start, e.event_end, e.event_start_tz,
                       (SELECT value FROM cal_properties p WHERE p.item_id=e.id AND p.key='LOCATION' LIMIT 1),
                       (SELECT value FROM cal_properties p WHERE p.item_id=e.id AND p.key='DESCRIPTION' LIMIT 1)
                FROM cal_events e
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                // PRTime: microseconds since 1970 UTC. "floating" times are wall-clock times written as if they were UTC.
                bool floating = !r.IsDBNull(4) && r.GetString(4) == "floating";
                DateTime T(int i) { var u = DateTime.UnixEpoch.AddTicks(r.GetInt64(i) * 10); return floating ? u : u.ToLocalTime(); }
                var e = new CalEvent { Uid = r.GetString(0), Title = r.IsDBNull(1) ? "" : r.GetString(1), Start = T(2), End = T(3) };
                e.AllDay = floating && e.Start.TimeOfDay == TimeSpan.Zero && e.End.TimeOfDay == TimeSpan.Zero && e.End > e.Start;
                e.Location = r.IsDBNull(5) ? "" : Convert.ToString(r.GetValue(5), CultureInfo.InvariantCulture) ?? "";
                e.Notes = r.IsDBNull(6) ? "" : Convert.ToString(r.GetValue(6), CultureInfo.InvariantCulture) ?? "";
                list.Add(e);
            }
            return list;
        });
    }

    /// <summary>Thunderbird's adaptive junk filter training, merged into this one's.</summary>
    public static bool ThunderbirdTraining(string profile)
    {
        var file = Path.Combine(profile, "training.dat");
        if (!File.Exists(file) || Store.Get("imported.training." + profile) is not null) return false;
        using var s = File.OpenRead(file);
        var (g, b, tokens) = Spam.ReadThunderbird(s);
        Spam.Merge(g, b, tokens);
        Store.Set("imported.training." + profile, "1");
        return true;
    }

    /// <summary>Thunderbird's mail directory: mbox files (no extension) and "Name.sbd" folders for their subfolders.</summary>
    public static IEnumerable<(string File, string Path)> MboxFiles(string dir, string prefix = "")
    {
        foreach (var f in Directory.GetFiles(dir).Where(f => Path.GetExtension(f).Length == 0 && new FileInfo(f).Length > 0))
            yield return (f, prefix + Path.GetFileName(f));
        foreach (var sub in Directory.GetDirectories(dir, "*.sbd"))
            foreach (var x in MboxFiles(sub, prefix + Path.GetFileNameWithoutExtension(sub) + "/")) yield return x;
    }

    static string RoleOfName(string name) => name.ToLowerInvariant() switch
    {
        "inbox" => "inbox", "sent" or "sent items" => "sent", "drafts" => "drafts", "trash" or "deleted items" => "trash",
        "junk" or "spam" => "spam", "archives" or "archive" => "archive", _ => "",
    };

    /// <summary>Every message of an mbox file into a local folder. Thunderbird's own read/replied/starred/deleted marks are kept.</summary>
    public static int Mbox(string file, Account account, string path, IProgress<string>? progress = null)
    {
        var name = path.Split('/')[^1];
        var role = path.Contains('/') ? "" : RoleOfName(name);
        long folder = (role.Length > 0 ? Store.FolderByRole(account.Id, role)?.Id : null) ?? Store.EnsureFolder(account.Id, path, name, role);
        using var s = File.OpenRead(file);
        var parser = new MimeParser(s, MimeFormat.Mbox);
        long uid = Store.NextLocalUid(folder);
        int count = 0;
        var rows = new List<NewMsg>();
        var raws = new List<byte[]?>();
        void Flush() { Store.Insert(folder, rows, raws); rows.Clear(); raws.Clear(); progress?.Report($"{name}: {count:N0}"); }
        while (!parser.IsEndOfStream)
        {
            MimeMessage m;
            try { m = parser.ParseMessage(); }
            catch (FormatException) { break; }   // the rest of the file is damaged: keep what was read
            var flags = MF.None;
            if (m.Headers["X-Mozilla-Status"] is { } st && int.TryParse(st, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            {
                if ((v & 0x0008) != 0) continue;   // deleted but not compacted away yet
                if ((v & 0x0001) != 0) flags |= MF.Seen;
                if ((v & 0x0002) != 0) flags |= MF.Answered;
                if ((v & 0x0004) != 0) flags |= MF.Flagged;
                if ((v & 0x1000) != 0) flags |= MF.Forwarded;
            }
            else flags |= MF.Seen;
            var raw = Html.Bytes(m);
            rows.Add(NewMsg.From(m, uid++, flags, raw.Length));
            raws.Add(raw);
            count++;
            if (rows.Count >= 200) Flush();
        }
        if (rows.Count > 0) Flush();
        Store.Touch(folder); Store.Touch(0);
        return count;
    }

    public static int Eml(IEnumerable<string> files, long folder)
    {
        var rows = new List<NewMsg>();
        var raws = new List<byte[]?>();
        long uid = Store.NextLocalUid(folder);
        foreach (var f in files)
        {
            try
            {
                var raw = File.ReadAllBytes(f);
                rows.Add(NewMsg.From(Html.Parse(raw), uid++, MF.Seen, raw.Length));
                raws.Add(raw);
            }
            catch (FormatException) { }   // not a mail message: skipped
        }
        Store.Insert(folder, rows, raws);
        Store.Touch(folder); Store.Touch(0);
        return rows.Count;
    }

    // ---------- Outlook (classic) ----------

    /// <summary>
    /// Outlook keeps POP/IMAP account settings in the registry, per profile. Exchange and Outlook.com (MAPI) accounts
    /// have no server settings to copy; those are added again with their address. Passwords Outlook saved are
    /// encrypted for this Windows user, so they come along when Windows can decrypt them.
    /// </summary>
    public static List<Found> Outlook()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var list = new List<Found>();
        foreach (var ver in new[] { "16.0", "15.0" })
        {
            using var profiles = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Office\{ver}\Outlook\Profiles");
            if (profiles is null) continue;
            foreach (var prof in profiles.GetSubKeyNames())
            {
                using var accounts = profiles.OpenSubKey($@"{prof}\9375CFF0413111d3B88A00104B2A6676");
                if (accounts is null) continue;
                foreach (var id in accounts.GetSubKeyNames())
                {
                    using var k = accounts.OpenSubKey(id);
                    if (k is null) continue;
                    string S(string n) => k.GetValue(n) switch { string s => s.Trim('\0'), byte[] b => Encoding.Unicode.GetString(b).Trim('\0'), _ => "" };
                    int I(string n) => k.GetValue(n) is int i ? i : 0;
                    string? Pw(string n)
                    {
                        if (k.GetValue(n) is not byte[] b || b.Length < 2) return null;
                        return Secrets.Dpapi(b[1..]) is { } plain ? Encoding.Unicode.GetString(plain).Trim('\0') : null;
                    }
                    bool imap = S("IMAP Server").Length > 0, pop = S("POP3 Server").Length > 0;
                    if (!imap && !pop)
                    {
                        if (S("Email") is { Length: > 0 } e) list.Add(new Found { Source = "Outlook", Account = new Account { Email = e, Name = S("Account Name") }, Note = T("Exchange/Outlook.com: add it with its address"), Selected = false });
                        continue;
                    }
                    var p = imap ? "IMAP" : "POP3";
                    var smtpSec = I("SMTP Secure Connection") switch { 1 => Sec.Ssl, 2 or 3 => Sec.StartTls, _ => I("SMTP Use SSL") != 0 ? Sec.Ssl : Sec.None };
                    var a = new Account
                    {
                        Kind = imap ? "imap" : "pop3",
                        Name = S("Account Name"),
                        Email = S("Email"),
                        DisplayName = S("Display Name"),
                        InHost = S($"{p} Server"),
                        User = S($"{p} User") is { Length: > 0 } u ? u : S("Email"),
                        InSec = I($"{p} Use SSL") != 0 ? Sec.Ssl : Sec.StartTls,
                        OutHost = S("SMTP Server"),
                        OutSec = smtpSec,
                        OutUser = S("SMTP User"),
                        LeaveOnServer = (I("Leave on Server") & 1) != 0 || k.GetValue("Leave on Server") is null,
                    };
                    a.InPort = I($"{p} Port") is > 0 and var port ? port : (imap, a.InSec) switch { (true, Sec.Ssl) => 993, (true, _) => 143, (false, Sec.Ssl) => 995, _ => 110 };
                    a.OutPort = I("SMTP Port") is > 0 and var sp ? sp : smtpSec == Sec.Ssl ? 465 : 587;
                    a.Password = Pw($"{p} Password");
                    list.Add(new Found { Source = "Outlook", Account = a, Note = a.Secret is null ? "" : T("password included") });
                }
            }
        }
        return list;
    }

    // ---------- eM Client ----------

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[a-z]{2,}$", RegexOptions.IgnoreCase)] private static partial Regex EmailLike();
    [GeneratedRegex(@"^(imap|pop3?|smtp|mail)[\w-]*\.[\w.-]+\.[a-z]{2,}$", RegexOptions.IgnoreCase)] private static partial Regex HostLike();

    // ponytail: eM Client's database layout isn't documented and wasn't installed on the machine this was written on;
    // this reads every table of its SQLite files and keeps rows holding an address and a mail server. Verify against a real profile.
    public static List<Found> EmClient()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "eM Client");
        if (!Directory.Exists(root)) return [];
        var found = new Dictionary<string, Account>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(root, "*.dat").Where(f => Path.GetFileName(f) is "accounts.dat" or "settings.dat" or "main.dat"))
        {
            try
            {
                WithCopy(file, c =>
                {
                    var tables = new List<string>();
                    using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'"; using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0)); }
                    foreach (var t in tables)
                    {
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = $"SELECT * FROM \"{t.Replace("\"", "\"\"")}\" LIMIT 500";
                        using var r = cmd.ExecuteReader();
                        while (r.Read())
                        {
                            var vals = Enumerable.Range(0, r.FieldCount).Select(i => (Col: r.GetName(i).ToLowerInvariant(), Val: r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "")).ToList();
                            var email = vals.FirstOrDefault(v => EmailLike().IsMatch(v.Val)).Val;
                            var hosts = vals.Where(v => HostLike().IsMatch(v.Val)).Select(v => v.Val.ToLowerInvariant()).ToList();
                            if (email is null || hosts.Count == 0) continue;
                            var a = found.TryGetValue(email, out var x) ? x : found[email] = new Account { Email = email, User = email, Name = email };
                            foreach (var h in hosts)
                            {
                                if (h.StartsWith("smtp") && a.OutHost.Length == 0) { a.OutHost = h; a.OutPort = 465; }
                                else if (h.StartsWith("pop") && a.InHost.Length == 0) { a.InHost = h; a.Kind = "pop3"; a.InPort = 995; }
                                else if (a.InHost.Length == 0) { a.InHost = h; a.Kind = "imap"; a.InPort = 993; }
                            }
                        }
                    }
                    return 0;
                });
            }
            catch (SqliteException) { }   // encrypted or not SQLite: nothing readable in it
        }
        return [.. found.Values.Where(a => a.InHost.Length > 0).Select(a => new Found { Source = "eM Client", Account = a, Note = T("check the server settings") })];
    }
}
