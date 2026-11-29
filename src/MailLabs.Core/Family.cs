using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MailLabs;

/// <summary>
/// Mail Labs among the other Protagonist Labs apps (Windows): each app leaves its card in
/// %APPDATA%\ProtagonistLabs\apps\&lt;id&gt;.json and shares what it has in data\&lt;id&gt;.&lt;kind&gt;.json. Nothing is sent anywhere.
///
///   apps\maillabs.json           that Mail Labs is here, where its programs are (exe, and console: mail-labs.exe), how to call them
///   data\maillabs.info.json      names only (accounts, Quick Steps, filters, saved searches, templates), for pickers
///   data\maillabs.newmail.json   the last 200 messages that arrived, only while Cron Labs is installed
///
/// and, the other way, Cron Labs' card and job list, for the "Start a Cron Labs job" action. Files written by other
/// apps are not trusted: missing, unreadable or odd means absent, never an error. Nothing happens until the Windows
/// app calls <see cref="Start"/>, and only when its data folder is inside a ProtagonistLabs folder (not with MAILLABS_DATA).
/// </summary>
public static class Family
{
    /// <summary>The shared folder; null: nothing is written or read. The check program points it at a temporary folder.</summary>
    internal static string? Root;
    static readonly Lock gate = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    const int Kept = 200;
    static string lastInfo = "";

    static string Now => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
    internal static string Utc(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

    public static void Start(Settings s)
    {
        if (!OperatingSystem.IsWindows()) return;
        Root = Path.GetDirectoryName(Path.GetFullPath(Settings.Folder).TrimEnd(Path.DirectorySeparatorChar)) is { } p
               && Path.GetFileName(p).Equals("ProtagonistLabs", StringComparison.OrdinalIgnoreCase) ? p : null;
        if (Root is null) return;
        Write(Path.Combine(Root, "apps", "maillabs.json"), Card(Automation.Version, Environment.ProcessPath ?? "", Settings.Folder));
        WriteInfo(s);
    }

    internal static JsonObject Card(string version, string exe, string data) => new()
    {
        ["schema"] = 1,
        ["updated"] = Now,
        ["id"] = "maillabs",
        ["name"] = "Mail Labs",
        ["version"] = version,
        ["exe"] = exe,
        ["console"] = Path.Combine(Path.GetDirectoryName(exe) ?? "", "mail-labs.exe"),   // the same command line for a console: a shell waits for it
        ["data"] = Path.GetFullPath(data),
        ["edition"] = "free",
        ["paid"] = false,
        ["page"] = "https://protagonistlabs.app/maillabs/",
        ["commands"] = new JsonObject { ["compose"] = new JsonArray("mailto:{address}"), ["cli"] = new JsonArray("--do", "{command}", "…"), ["console"] = new JsonArray("--do", "{command}", "…") },
    };

    internal static JsonObject Info(Settings s) => new()
    {
        ["schema"] = 1,
        ["updated"] = Now,
        ["accounts"] = new JsonArray([.. s.Accounts.ToArray().Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["name"] = a.Title, ["email"] = a.Email })]),
        ["quickSteps"] = Names(s.QuickSteps.ToArray().Select(x => x.Name)),
        ["filters"] = Names(s.Rules.ToArray().Select(x => x.Name)),
        ["savedSearches"] = Names(s.SavedSearches.ToArray().Select(x => x.Name)),
        ["templates"] = Names(s.MessageTemplates.ToArray().Select(x => x.Name)),
        ["signatures"] = Names(s.Signatures.ToArray().Select(x => x.Name)),
    };

    static JsonArray Names(IEnumerable<string> names) => new([.. names.Where(n => n.Length > 0).Select(n => (JsonNode)n)]);

    /// <summary>Called whenever the settings are saved; the file is rewritten only when a name changed, off the caller's thread.</summary>
    public static void WriteInfo(Settings s)
    {
        if (Root is not { } root) return;
        var info = Info(s);
        var same = info.DeepClone().AsObject();
        same.Remove("updated");
        var text = same.ToJsonString();
        lock (gate) { if (text == lastInfo) return; lastInfo = text; }
        _ = Task.Run(() => Write(Path.Combine(root, "data", "maillabs.info.json"), info));
    }

    /// <summary>Written to .tmp and renamed, UTF-8 without a BOM. A failure is logged: sharing never gets in the way of mail.</summary>
    static void Write(string file, JsonObject o)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file + ".tmp", o.ToJsonString(Json));
                File.Move(file + ".tmp", file, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Automation.Log($"{Path.GetFileName(file)}: {e.Message}"); }
    }

    // ---------- new mail, for Cron Labs' trigger ----------

    /// <summary>
    /// From Mailer.Process, after spam, blocked senders, filters, muted conversations and the Screener: a message that
    /// arrived and wasn't put aside by any of those goes to the end of data\maillabs.newmail.json (the last 200 are kept).
    /// Only while Cron Labs' card is there, so nothing about mail is shared with an app that isn't installed. Runs on the
    /// account's sync thread.
    /// </summary>
    internal static void NewMail(Account a, Msg msg, IReadOnlyList<string> filters)
    {
        if (Root is not { } root || !File.Exists(Path.Combine(root, "apps", "cronlabs.json"))) return;
        if (Store.Folder(msg.Folder) is not { } folder || folder.Role is "trash" or "spam") return;
        var entry = new JsonObject
        {
            ["id"] = msg.Id,
            ["time"] = Now,
            ["account"] = a.Title,
            ["accountEmail"] = a.Email,
            ["folder"] = FolderName(folder),
            ["from"] = msg.FromAddr,
            ["fromName"] = msg.FromName,
            ["to"] = string.Join(", ", Filters.AddressesIn(msg.To)),
            ["subject"] = msg.Subject,
            ["preview"] = Short(msg.Preview),
            ["attachments"] = Attachments(msg),
            ["filters"] = Names(filters),
        };
        var file = Path.Combine(root, "data", "maillabs.newmail.json");
        lock (gate)
        {
            JsonArray list;
            try
            {
                var old = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
                list = old?["messages"] as JsonArray ?? [];
                old?.Remove("messages");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { list = []; }   // not there yet, or damaged: start again
            list.Add(entry);
            while (list.Count > Kept) list.RemoveAt(0);
            Write(file, new JsonObject { ["schema"] = 1, ["updated"] = Now, ["messages"] = list });
        }
    }

    static string Short(string preview) => preview.Length > 200 ? preview[..200] : preview;

    /// <summary>"Inbox" for every account's inbox (IMAP calls it INBOX), else the folder's path.</summary>
    internal static string FolderName(Store.FolderRow f) => f.Role == "inbox" ? "Inbox" : f.Path;

    /// <summary>
    /// How many files a message carries. Once its body is here the attachments index says (a signature or an encrypted
    /// body is not a file, though the server's summary counts it); before that, what the server's summary said: 1 or 0.
    /// </summary>
    internal static int Attachments(Msg m) =>
        Store.Scalar("SELECT CASE WHEN EXISTS(SELECT 1 FROM bodies WHERE id=$1) THEN (SELECT count(*) FROM attachments WHERE msg=$1 AND inline=0) ELSE -1 END", m.Id) is long n and >= 0
            ? (int)n : m.HasAttachments ? 1 : 0;

    // ---------- Cron Labs ----------

    static JsonElement? Read(string root, params string[] path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine([root, .. path])));
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static string? Str(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Cron Labs' command-line program, from its card; null when Cron Labs isn't installed or its card names none: the
    /// "Start a Cron Labs job" action is then not offered. Only an .exe that exists is taken: the message's subject and
    /// sender go to it as arguments, and a .cmd or .bat would read those as commands.
    /// </summary>
    public static string? CronCli =>
        Root is { } root && Read(root, "apps", "cronlabs.json") is { } card && Str(card, "cli") is { } cli
        && Path.IsPathFullyQualified(cli) && Path.GetExtension(cli).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(cli) ? cli : null;

    /// <summary>Cron Labs' jobs (data\cronlabs.jobs.json), by name, for the picker; the action keeps the id. Empty when there is no such list.</summary>
    public static List<(string Id, string Name)> CronJobs()
    {
        if (Root is not { } root || Read(root, "data", "cronlabs.jobs.json") is not { ValueKind: JsonValueKind.Object } doc
            || !doc.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array) return [];
        return [.. jobs.EnumerateArray().Where(j => j.ValueKind == JsonValueKind.Object).Select(j => (Id: Str(j, "id") ?? "", Name: Str(j, "name") ?? ""))
            .Where(j => j.Id.Length > 0).Select(j => (j.Id, j.Name.Length > 0 ? j.Name : j.Id)).OrderBy(j => j.Item2, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The arguments Cron Labs' command line gets: run, the job's id, then Name=value for the message (no --wait: it
    /// answers once the job has started). One process argument each, never a command line. The values are whatever the
    /// sender wrote: no NUL (it would end the argument), the preview at most 200 characters.
    /// </summary>
    internal static List<string> JobArguments(string job, Account a, Msg m)
    {
        static string Clean(string s) => s.Replace("\0", "");
        return
        [
            "run", Clean(job),
            .. new[]
            {
                "MailId=" + m.Id, "MailFrom=" + m.FromAddr, "MailFromName=" + m.FromName, "MailTo=" + string.Join(", ", Filters.AddressesIn(m.To)),
                "MailSubject=" + m.Subject, "MailAccount=" + a.Title, "MailFolder=" + (Store.Folder(m.Folder) is { } f ? FolderName(f) : ""),
                "MailDate=" + Utc(m.Date), "MailAttachments=" + Attachments(m), "MailPreview=" + Short(m.Preview),
            }.Select(Clean),
        ];
    }

    /// <summary>
    /// The "Start a Cron Labs job" actions among <paramref name="acts"/>, for each message: Cron Labs' command line is
    /// started hidden, and what it answers is read in the background. Whatever goes wrong (Cron Labs gone, the job
    /// unknown, its service down, an account that may not use it) is written to the log and shown under the account
    /// with the command line's own words; the mail itself is never held up.
    /// </summary>
    internal static void StartJobs(Account a, IReadOnlyList<Msg> msgs, IEnumerable<RuleAction> acts)
    {
        var jobs = acts.Where(x => x.Kind == Act.CronJob && x.Value.Trim().Length > 0).Select(x => x.Value.Trim()).ToList();
        if (jobs.Count == 0) return;
        if (CronCli is not { } cli) { Failed(a, jobs[0], "Cron Labs isn't installed, or its card names no command-line program"); return; }
        foreach (var job in jobs)
            foreach (var m in msgs)
            {
                var args = JobArguments(job, a, m);
                _ = Task.Run(async () => { if (await RunCli(cli, args) is { } why) Failed(a, job, why); });
            }
    }

    /// <summary>Runs the command line and waits for it (it returns once the job has started); null when it said 0, else its message and exit code.</summary>
    internal static async Task<string?> RunCli(string cli, IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var p = Process.Start(psi);
            if (p is null) return "it didn't start";
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Task<string> stdout = p.StandardOutput.ReadToEndAsync(limit.Token), stderr = p.StandardError.ReadToEndAsync(limit.Token);
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { return "no answer after 60 s"; }
            if (p.ExitCode == 0) return null;
            var said = string.Join(" ", new[] { await stderr, await stdout }.Select(t => t.Trim()).Where(t => t.Length > 0));
            return (said.Length > 300 ? said[..300] : said) + $" (exit code {p.ExitCode})";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or OperationCanceledException) { return e.Message; }
    }

    /// <summary>
    /// Whether the filter and Quick Step editors offer "Start a Cron Labs job": Cron Labs is installed and its card names
    /// a command-line program; or an action already uses it (settings from another computer), so it can be seen and removed.
    /// </summary>
    public static bool OfferJobs(Settings s) => CronCli is not null
        || s.Rules.SelectMany(r => r.Actions).Concat(s.QuickSteps.SelectMany(q => q.Actions)).Any(a => a.Kind == Act.CronJob);

    /// <summary>A job as the settings show it: its name from Cron Labs' list, or the id as stored when the list doesn't know it.</summary>
    public static string JobName(string id) => CronJobs().FirstOrDefault(j => j.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { Id.Length: > 0 } j ? j.Name : id;

    static void Failed(Account a, string job, string why)
    {
        var name = JobName(job);
        Automation.Log($"Cron Labs job \"{name}\": {why}");
        Mailer.Report(a, Strings.T("Couldn't start the Cron Labs job {0}: {1}", name, why.Trim()), true);
    }
}
