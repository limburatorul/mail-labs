using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace MailLabs;

/// <summary>
/// The command line: <c>mail-labs --do &lt;command&gt; [options]</c>, what Cron Labs, Stash and scripts call. On Windows
/// mail-labs.exe is the console program next to the app (src\MailLabs.Cli): a shell waits for it and shows what it
/// prints; MailLabs.exe, a windowed program, takes the same arguments for programs that capture the output.
/// One Mail Labs per user owns the connections and the cache, so a command is carried out by
/// the running app: the short-lived program that was started sends it over a local pipe (this user only), started in
/// the notification area first when it isn't running, prints the answer and ends with its exit code:
/// 0 done, 1 done with something to report (nothing matched, something skipped), 2 failed.
///
/// What is printed is English whatever the app's language: programs and administrators read it.
/// Arguments arrive as separate strings and stay that way; nothing here goes through a shell.
/// </summary>
public static partial class Automation
{
    public sealed record Result(int Code, string Out = "", string Err = "", int Pid = 0);

    /// <summary>Thrown by a command for "exit 2, with this reason".</summary>
    sealed class Fail(string message) : Exception(message);

    const StringComparison ic = StringComparison.OrdinalIgnoreCase;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The app's version: the program's own. mail-labs.exe sets it to that of the MailLabs.exe it stands next to.</summary>
    public static string Version { get; set; } = (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(Automation).Assembly).GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    // ---------- names: one Mail Labs per user, per data folder ----------

    /// <summary>
    /// Empty for the ordinary data folder. With MAILLABS_DATA (a test run on another folder) the mutex, the show signal
    /// and the pipe carry a few characters of that folder's hash, so such a run and the installed Mail Labs never take
    /// each other for the same app.
    /// </summary>
    public static readonly string Suffix = Environment.GetEnvironmentVariable("MAILLABS_DATA") is { Length: > 0 } dir
        ? "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dir).TrimEnd('\\', '/').ToUpperInvariant())))[..10] : "";

    /// <summary>
    /// Held by the running app: Global\ with the user's name on both systems. Windows' Local\ is per logon session, so a
    /// scheduled task or a service in another session (Stash's scheduled backups) didn't see the running app and was told it
    /// wasn't running; on Linux a plain name is per process session. The check program gives it another name.
    /// </summary>
    public static string MutexName { get; internal set; } = OperatingSystem.IsWindows() ? @"Global\MailLabs.Single-" + Environment.UserName + Suffix : @"Global\mail-labs-" + Environment.UserName + Suffix;
    /// <summary>"Show your window": an event on Windows, a pipe on Linux.</summary>
    public static readonly string ShowName = OperatingSystem.IsWindows() ? @"Local\MailLabs.Show" + Suffix : "mail-labs-show-" + Environment.UserName + Suffix;
    /// <summary>The check program gives its own pipe another name, so it can never be the real app's.</summary>
    internal static string PipeName = "mail-labs-do-" + Environment.UserName + Suffix;

    /// <summary>Whether a Mail Labs of this user (on this data folder) is running or starting: its mutex is taken.</summary>
    public static bool Running()
    {
        using (var m = new Mutex(false, MutexName))
        {
            try { if (!m.WaitOne(0)) return true; }
            catch (AbandonedMutexException) { }   // it crashed: not running, and the mutex is ours now
            m.ReleaseMutex();
        }
        return Suffix.Length == 0 && AppProcessRunning();
    }

    /// <summary>
    /// Windows, ordinary data folder: a second opinion from the running processes, a MailLabs.exe of this user started
    /// from this installation (one from before 0.15.2 holds the old, per-session mutex name). Test runs on another folder
    /// don't look, so they never take the installed app for theirs. Linux's mutex was always per user, not per session.
    /// </summary>
    static bool AppProcessRunning()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } self) return false;
        var app = Path.Combine(Path.GetDirectoryName(self)!, "MailLabs.exe");
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("MailLabs"))
            using (p)
            {
                if (p.Id == Environment.ProcessId) continue;
                try { if (string.Equals(p.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }   // another user's, or gone
            }
        return false;
    }

    // ---------- the log ----------

    /// <summary>automation.log in the data folder: what went wrong where nobody was looking (a Cron Labs job that didn't start, passwords that couldn't be imported).</summary>
    internal static string LogFile = Path.Combine(Settings.Folder, "automation.log");

    public static void Log(string text)
    {
        try
        {
            lock (Json)
            {
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 512 * 1024) File.Delete(LogFile);   // ponytail: starts over when big; rotate if anyone ever needs the history
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---------- arguments ----------

    public const string Usage = "Usage: mail-labs --do <command> [options]   Commands: send, check, list, read, save-attachments, export, apply, mark, remind, empty, quit, status, export-secrets, import-secrets. mail-labs --help lists their options.";

    /// <summary>--help: the README's command table as text.</summary>
    public const string Help = """
        Usage: mail-labs --do <command> [options]
               mail-labs --version
               mail-labs --help
        Windows: MailLabs.exe takes the same arguments, for programs that capture its output.

        A command is carried out by the Mail Labs that is running; if it isn't running it is started in the
        notification area first. Text on standard output (--json where noted), errors on standard error.
        Exit codes: 0 done, 1 done with something to report (nothing matched, something skipped), 2 failed.
        Options take their value as the next argument. --timeout <seconds> (default 120) bounds the wait.

        Which messages ("selection"): --id <n> (repeatable), or --search "<text>" or --saved-search "<name>";
        narrowed by --account <name or address>, --folder <name or path> (default: every folder but Spam and
        Trash), --unread, --attachments, --since <yyyy-MM-dd or 7d>; at most --limit <n> (500).

        send              Sends a message and waits until the server took it.
                          --account, --from <identity address>, --to --cc --bcc (repeatable or comma-separated),
                          --subject, --body <text> or --body-file <path> (UTF-8; - reads standard input), --html,
                          --attach <path> (repeatable), --template "<name>", --signature "<name>" or
                          --no-signature, --sign, --encrypt
        check             Checks the accounts for new mail now and waits for it; counts what arrived since the
                          previous check (or since Mail Labs started).  --account
        list              Lists the messages: id, date, from, subject, separated by tabs; 1 when none.
                          selection, --json (dates in UTC), --sort date|from|subject|size (pinned first, then
                          newest first; from and subject A to Z, size largest first), --asc or --desc
        read              Prints one message: its headers and its text.  --id (required)
        save-attachments  Saves the attached files into a folder; never overwrites.
                          selection, --to <folder>, --types pdf,xlsx, --name "{date}-{from}-{subject}-{name}",
                          --mark-read
        export            Writes the messages as files.
                          selection, --to <folder or file>, --format eml (default) or mbox (--to is the file)
        apply             Runs a Quick Step, or a filter's actions, on the messages.
                          selection (required), --quick-step "<name>" or --filter "<name>"
        mark              Marks the messages.
                          selection (required), one of --read --unread --star --unstar
        remind            Sets "Remind me" on messages, or takes it off.
                          --id (required, repeatable), --at "yyyy-MM-dd HH:mm" (local time) or --clear
        empty             Empties Trash and/or Spam, for good.  --trash, --spam, --account
        status            Whether Mail Labs is running, its version, data folder and accounts. Doesn't start it.
                          --json
        quit              Closes Mail Labs completely and returns once it is gone. Doesn't start it.
        export-secrets    Writes the accounts' passwords as readable JSON. Works without the app.  --to <file>
        import-secrets    Stores the passwords from such a file and deletes it. Mail Labs must not be running.
                          --from <file>
        """;

    static readonly string[] SelectValues = ["id", "search", "account", "folder", "since", "saved-search", "limit"];
    static readonly string[] SelectFlags = ["unread", "attachments"];

    /// <summary>Each command's options: the ones that take a value (the next argument) and the switches.</summary>
    internal static readonly Dictionary<string, (string[] Values, string[] Flags)> Commands = new()
    {
        ["send"] = (["account", "from", "to", "cc", "bcc", "subject", "body", "body-file", "attach", "template", "signature"], ["html", "sign", "encrypt", "no-signature"]),
        ["check"] = (["account"], []),
        ["list"] = ([.. SelectValues, "sort"], [.. SelectFlags, "json", "asc", "desc"]),
        ["read"] = (["id"], []),
        ["save-attachments"] = ([.. SelectValues, "to", "types", "name"], [.. SelectFlags, "mark-read"]),
        ["export"] = ([.. SelectValues, "to", "format"], SelectFlags),
        ["apply"] = ([.. SelectValues, "quick-step", "filter"], SelectFlags),
        ["mark"] = (SelectValues, [.. SelectFlags, "read", "star", "unstar"]),
        ["remind"] = (["id", "at"], ["clear"]),
        ["empty"] = (["account"], ["trash", "spam"]),
        ["quit"] = ([], []),
        ["status"] = ([], ["json"]),
        ["export-secrets"] = (["to"], []),
        ["import-secrets"] = (["from"], []),
    };

    internal sealed class Args
    {
        public string Command = "";
        public string Cwd = "";
        public readonly Dictionary<string, List<string>> Values = [];
        public readonly HashSet<string> Flags = [];
        public int Timeout = 120;

        public bool Has(string flag) => Flags.Contains(flag);
        public List<string> All(string name) => Values.GetValueOrDefault(name) ?? [];
        /// <summary>An option given once; twice is a mistake worth saying.</summary>
        public string? One(string name) => All(name) is var l && l.Count > 1 ? throw new Fail($"--{name} was given more than once.") : l.FirstOrDefault();
        public string Need(string name) => One(name) is { Length: > 0 } v ? v : throw new Fail($"--{name} is needed.");
        /// <summary>A path as the caller meant it: relative ones are relative to where the command was run, not to the app.</summary>
        public string PathOf(string value)
        {
            try { return Path.GetFullPath(value, Cwd); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new Fail($"Not a usable path: {value}"); }
        }
        /// <summary>Addresses given several times or separated by commas.</summary>
        public List<string> List(string name) => [.. All(name).SelectMany(v => v.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];
    }

    /// <summary>
    /// The arguments after --do. Anything unknown is refused: a mistyped option must not quietly mean "everything".
    /// Everything that can be said about them without the app is said here (<see cref="Validate"/>), so the program
    /// that was started refuses a mistake before it connects to anything or starts Mail Labs.
    /// </summary>
    internal static Args Parse(IReadOnlyList<string> args, string cwd)
    {
        if (args.Count == 0) throw new Fail("No command given.");
        var a = new Args { Command = args[0].ToLowerInvariant(), Cwd = cwd };
        if (!Commands.TryGetValue(a.Command, out var spec)) throw new Fail($"Unknown command: {args[0]}");
        for (int i = 1; i < args.Count; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new Fail($"Unexpected argument: {args[i]}");
            var name = args[i][2..].ToLowerInvariant();
            bool value = name == "timeout" || spec.Values.Contains(name);
            if (!value && !spec.Flags.Contains(name)) throw new Fail($"Unknown option for {a.Command}: {args[i]}");
            if (!value) { a.Flags.Add(name); continue; }
            if (++i >= args.Count) throw new Fail($"{args[i - 1]} needs a value.");
            if (name == "timeout") a.Timeout = int.TryParse(args[i], CultureInfo.InvariantCulture, out var t) && t is > 0 and <= 86400 ? t : throw new Fail("--timeout takes seconds, 1 to 86400.");
            else { if (!a.Values.TryGetValue(name, out var list)) a.Values[name] = list = []; list.Add(args[i]); }
        }
        Validate(a);
        return a;
    }

    /// <summary>What is wrong with a command's options whatever the mail: names (accounts, folders, templates) and files are the running app's to look up.</summary>
    static void Validate(Args a)
    {
        foreach (var (name, values) in a.Values)
            if (values.Count > 1 && !(name is "id" or "attach" or "types" || a.Command == "send" && name is "to" or "cc" or "bcc")) throw new Fail($"--{name} was given more than once.");
        if (Commands[a.Command].Values.Contains("id"))   // the commands that take a selection
        {
            if ((a.Values.ContainsKey("id") ? 1 : 0) + (a.Values.ContainsKey("search") ? 1 : 0) + (a.Values.ContainsKey("saved-search") ? 1 : 0) > 1) throw new Fail("Use one of --id, --search and --saved-search.");
            Ids(a);
            Limit(a);
            if (a.One("since") is { } since) Since(since);
        }
        switch (a.Command)
        {
            case "send":
                if (a.Values.ContainsKey("body") && a.Values.ContainsKey("body-file")) throw new Fail("Use --body or --body-file, not both.");
                if (a.Values.ContainsKey("signature") && a.Has("no-signature")) throw new Fail("Use --signature or --no-signature, not both.");
                var all = new InternetAddressList();
                foreach (var what in new[] { "to", "cc", "bcc" }) Recipients(all, a.List(what), what);
                if (all.Count == 0 && !a.Values.ContainsKey("template")) throw new Fail("Nobody to send to: --to, --cc or --bcc.");   // a template may bring its own
                break;
            case "mark":
                // --unread is this command's own switch (mark as unread); next to --read it can only mean "the unread ones".
                if ((a.Has("read") ? 1 : 0) + (a.Has("unread") && !a.Has("read") ? 1 : 0) + (a.Has("star") ? 1 : 0) + (a.Has("unstar") ? 1 : 0) != 1) throw new Fail("mark takes one of --read, --unread, --star, --unstar.");
                NeedSelection(a);
                break;
            case "apply":
                if (a.Values.ContainsKey("quick-step") == a.Values.ContainsKey("filter")) throw new Fail("apply takes --quick-step or --filter, with its name.");
                NeedSelection(a);
                break;
            case "remind":
                if (!a.Values.ContainsKey("id")) throw new Fail("remind takes --id.");
                if (a.Values.ContainsKey("at") == a.Has("clear")) throw new Fail("remind takes --at \"yyyy-MM-dd HH:mm\" or --clear.");
                if (a.One("at") is { } at) RemindAt(at);
                break;
            case "empty":
                if (!a.Has("trash") && !a.Has("spam")) throw new Fail("empty takes --trash and/or --spam.");
                break;
            case "list": SortOf(a); break;
            case "read": if (Ids(a).Count != 1) throw new Fail("read takes one --id."); break;
            case "save-attachments": a.Need("to"); break;
            case "export":
                a.Need("to");
                if ((a.One("format") ?? "eml").ToLowerInvariant() is not ("eml" or "mbox")) throw new Fail("--format is eml or mbox.");
                break;
            case "export-secrets": a.Need("to"); break;
            case "import-secrets": a.Need("from"); break;
        }
    }

    // ---------- the program that was started with --do ----------

    /// <summary>Whether a program was started for its command line, not to open the app.</summary>
    public static bool IsCommandLine(string[] args) => args is ["--do" or "--version" or "--help" or "--mcp", ..];

    /// <summary>
    /// The whole command line: --version, --help, --do …; anything else is answered with the usage and exit 2
    /// (mail-labs.exe never opens the app; the apps come here only when <see cref="IsCommandLine"/>).
    /// </summary>
    public static int CommandLine(string[] args)
    {
        switch (args)
        {
            case ["--version"]: Print(Version, error: false); return 0;
            case ["--help"] or ["--do", "help" or "--help"]: Print(Help, error: false); return 0;
            case ["--do", ..]: return Cli(args[1..]);
            case ["--mcp"]: return Mcp.Serve();
            default: Print(Usage, error: true); return 2;
        }
    }

    /// <summary>
    /// Everything after --do: carries the command out (here for the few that work without the app, else in the running
    /// app, started in the notification area if need be), prints the answer, returns the exit code.
    /// </summary>
    public static int Cli(string[] args)
    {
        Result r;
        try { r = Task.Run(() => Client(args, Environment.CurrentDirectory)).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or JsonException) { r = new(2, "", e.Message); }
        Print(r.Out, error: false);
        Print(r.Err, error: true);
        return r.Code;
    }

    /// <summary>UTF-8 to a pipe or file whatever the console's code page is (that is what a program capturing the output reads); a console gets it as text.</summary>
    public static void Print(string text, bool error)
    {
        if (text.Length == 0) return;
        if (!text.EndsWith('\n')) text += Environment.NewLine;
        if (error ? Console.IsErrorRedirected : Console.IsOutputRedirected)
        {
            using var s = error ? Console.OpenStandardError() : Console.OpenStandardOutput();
            s.Write(Encoding.UTF8.GetBytes(text));
            s.Flush();
        }
        else (error ? Console.Error : Console.Out).Write(text);
    }

    /// <summary>Starts the app when a command needs it and it isn't running. The check program counts the calls instead.</summary>
    internal static Action StartApp = StartInTray;

    /// <summary>Wrong arguments end here, with the usage, before the app is looked for, asked or started.</summary>
    internal static async Task<Result> Client(string[] args, string cwd, bool mcp = false)
    {
        Args a;
        try { a = Parse(args, cwd); }
        catch (Fail f) { return new(2, "", f.Message + Environment.NewLine + Usage); }
        // --body-file - : the body is this program's standard input (UTF-8, to its end), the way a caller that can only
        // give one command-line string passes text with line breaks. It travels to the app as --body.
        if (a.Command == "send" && Array.IndexOf(args, "-") is var dash and > 0 && args[dash - 1].Equals("--body-file", ic))
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            args = [.. args];
            (args[dash - 1], args[dash]) = ("--body", await stdin.ReadToEndAsync());
        }

        bool running = Running();
        try
        {
            switch (a.Command)
            {
                case "export-secrets": return ExportSecrets(a);
                case "import-secrets": return running ? new(2, "", "Mail Labs is running: close it first (--do quit).") : ImportSecrets(a);
                case "status" when !running: return Status(a, running: false, Settings.Load().Accounts.Count);
                case "quit" when !running: return new(0, "Mail Labs is not running.");
            }
        }
        catch (Fail f) { return new(2, "", f.Message); }

        if (!running) StartApp();
        var r = await Ask(args, cwd, a.Timeout, running ? "Mail Labs is running but doesn't answer." : "Mail Labs couldn't start.", mcp);
        if (a.Command != "quit" || r.Code != 0) return r;

        // quit: done once the process is gone, so the caller can copy the data folder.
        try
        {
            using var p = Process.GetProcessById(r.Pid);
            if (!p.WaitForExit(TimeSpan.FromSeconds(a.Timeout))) return new(2, "", $"Mail Labs didn't close in {a.Timeout} s.");
        }
        catch (ArgumentException) { }   // already gone
        return new(0, "Mail Labs closed.");
    }

    /// <summary>One command to the running app over its pipe, waiting up to 30 s for the pipe to be there (the app may be starting).</summary>
    internal static async Task<Result> Ask(string[] args, string cwd, int timeout, string noAnswer, bool mcp = false)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(30_000); }
        catch (TimeoutException) { return new(2, "", noAnswer); }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(timeout + 5));   // the app gives up at the timeout and says so; this is for an app that hangs
        try
        {
            await WriteLine(pipe, JsonSerializer.Serialize(new Request(args, cwd, mcp)), limit.Token);
            return JsonSerializer.Deserialize<Result>(await ReadLine(pipe, limit.Token)) ?? new(2, "", "Mail Labs gave no answer.");
        }
        catch (OperationCanceledException) { return new(2, "", $"Timed out after {timeout} s."); }
    }

    /// <summary>
    /// The app, in the notification area, without a window. It must not hold on to this program's output: whoever
    /// captures that (Cron Labs) would wait for the app to close. Windows' shell start hands nothing down; on Linux the
    /// streams go to /dev/null (a fixed script; the program's path is its argument, not part of the text).
    /// </summary>
    static void StartInTray()
    {
        // Windows: MailLabs.exe in this program's folder, which is that program itself or the console's mail-labs.exe.
        var exe = OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, "MailLabs.exe")
            : Environment.ProcessPath ?? throw new IOException("Mail Labs couldn't start: its program isn't known.");
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows()) psi = new ProcessStartInfo(exe, "--tray") { UseShellExecute = true };
        else
        {
            psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (var x in new[] { "-c", "\"$0\" --tray </dev/null >/dev/null 2>&1 &", exe }) psi.ArgumentList.Add(x);
        }
        try { Process.Start(psi)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { throw new IOException("Mail Labs couldn't start: " + e.Message); }
    }

    // ---------- the pipe ----------

    /// <summary><paramref name="Mcp"/>: asked by an AI client through <c>--mcp</c>, held to what <see cref="McpCommands"/> allows.</summary>
    sealed record Request(string[] Args, string Cwd, bool Mcp = false);

    const int MaxLine = 64 * 1024 * 1024;   // a body given with --body travels in the request

    static async Task WriteLine(Stream s, string json, CancellationToken ct)
    {
        await s.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), ct);
        await s.FlushAsync(ct);
    }

    static async Task<string> ReadLine(Stream s, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        while (true)
        {
            int n = await s.ReadAsync(buf, ct);
            if (n == 0) throw new IOException("The connection closed before the answer.");
            int end = Array.IndexOf(buf, (byte)'\n', 0, n);
            ms.Write(buf, 0, end < 0 ? n : end);
            if (end >= 0) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (ms.Length > MaxLine) throw new IOException("The request is too long.");
        }
    }

    /// <summary>What the app does when asked to quit: close completely, from its own thread. Set by each app.</summary>
    public static Action? Quit { get; set; }

    /// <summary>
    /// In the running app: answers commands until the process ends. One request per connection, each on its own
    /// thread-pool task, never the window's thread; the pipe is this user's only.
    /// </summary>
    public static void Serve() => _ = Task.Run(async () =>
    {
        while (true)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log("command pipe: " + e.Message); await Task.Delay(2000); continue; }
            _ = Task.Run(() => Answer(pipe));
        }
    });

    internal static async Task Answer(Stream pipe)
    {
        await using var _ = pipe;
        Result r;
        bool quit = false;
        try
        {
            using var hello = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var req = JsonSerializer.Deserialize<Request>(await ReadLine(pipe, hello.Token)) ?? throw new JsonException();
            r = await Run(req.Args, req.Cwd, req.Mcp);
            quit = r.Code == 0 && req.Args.FirstOrDefault()?.ToLowerInvariant() == "quit";
            await WriteLine(pipe, JsonSerializer.Serialize(r), CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or ObjectDisposedException) { return; }   // the caller went away, or sent something else
        if (quit) Quit?.Invoke();
    }

    /// <summary>One command, in the running app: parsed, carried out within its timeout, turned into exit code and text. Never throws.</summary>
    public static async Task<Result> Run(IReadOnlyList<string> args, string cwd, bool mcp = false)
    {
        Args a;
        try { a = Parse(args, cwd); }
        catch (Fail f) { return new(2, "", f.Message + Environment.NewLine + Usage); }
        // An AI client: only while the user turned it on, and only reading, checking, marking and (confirmed) sending.
        // The pipe being this user's only is the authentication, as for the command line.
        if (mcp && !Mailer.S.McpEnabled) return new(2, "", "AI access (MCP) is off in Mail Labs: Settings > General.");
        if (mcp && !McpCommands.Contains(a.Command)) return new(2, "", $"{a.Command} isn't available to AI clients.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(a.Timeout));
        try
        {
            return a.Command switch
            {
                "send" => await Send(a, cts.Token, mcp),
                "check" => await Check(a, cts.Token),
                "list" => List(a),
                "read" => await Read(a, cts.Token),
                "save-attachments" => await SaveAttachments(a, cts.Token),
                "export" => await Export(a, cts.Token),
                "apply" => await Apply(a),
                "mark" => Mark(a),
                "remind" => Remind(a),
                "empty" => Empty(a),
                "status" => Status(a, running: true, Mailer.S.Accounts.Count),
                "quit" => Quit is null ? new(2, "", "This Mail Labs can't be closed from the command line.") : new(0, "", "", Environment.ProcessId),
                _ => new(2, "", $"{a.Command} works only while Mail Labs is not running."),   // export-secrets and import-secrets never get here
            };
        }
        catch (Fail f) { return new(2, "", f.Message); }
        catch (OperationCanceledException) { return new(2, "", $"Timed out after {a.Timeout} s."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or FormatException)
        { return new(2, "", e.Message); }
    }

    // ---------- which messages ----------

    static Account Account(string text) =>
        Mailer.S.Accounts.ToArray().FirstOrDefault(x => x.Name.Equals(text, ic) || x.Email.Equals(text, ic) || x.Id == text)
        ?? Mailer.S.Accounts.ToArray().FirstOrDefault(x => x.Owns(text))
        ?? throw new Fail($"No such account: {text}");

    static bool Bin(Store.FolderRow f) => f.Role is "trash" or "spam" or "all" or "flagged";   // Gmail's All Mail and Starred repeat the other folders

    static DateTimeOffset Since(string text)
    {
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var day)) return day;
        if (text.EndsWith('d') && int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days <= 36500) return DateTimeOffset.Now.AddDays(-days);
        throw new Fail("--since takes a date (yyyy-MM-dd) or a number of days (7d).");
    }

    /// <summary>
    /// The messages the selection options name, newest first or as <paramref name="sort"/> says: --id (repeatable, in its order), or a search (--search, or a saved one
    /// by name; neither: everything) in --account / --folder (default: every folder but Spam and Trash), narrowed by
    /// --unread, --attachments and --since, at most --limit (500).
    /// </summary>
    internal static List<Msg> Select(Args a, bool unreadIsFilter = true, Store.Sort sort = default)
    {
        var ids = Ids(a);
        string? search = a.One("search"), saved = a.One("saved-search"), folder = a.One("folder");
        int limit = Limit(a);
        DateTimeOffset? since = a.One("since") is { } sv ? Since(sv) : null;
        var quick = (unreadIsFilter && a.Has("unread") ? Store.Quick.Unread : 0) | (a.Has("attachments") ? Store.Quick.Attachments : 0);

        var known = Mailer.S.Accounts.ToArray().Select(x => x.Id).ToHashSet();
        var rows = Store.Folders(a.One("account") is { } acc ? Account(acc).Id : null).Where(f => known.Contains(f.Account)).ToList();
        if (folder is not null)
        {
            rows = [.. rows.Where(f => f.Path.Equals(folder, ic) || f.Name.Equals(folder, ic) || f.Role.Equals(folder, ic))];
            if (rows.Count == 0) throw new Fail($"No such folder: {folder}");
        }
        bool scoped = folder is not null || a.One("account") is not null;
        var scope = (folder is null ? rows.Where(f => !Bin(f)) : rows).Select(f => f.Id).ToHashSet();

        IEnumerable<Msg> list;
        if (ids.Count > 0)
            list = ids.Select(Store.Message).OfType<Msg>().Where(m => !scoped || scope.Contains(m.Folder));
        else if (saved is not null)
            list = (Mailer.S.SavedSearches.ToArray().FirstOrDefault(x => x.Name.Equals(saved, ic)) ?? throw new Fail($"No such saved search: {saved}"))
                .Run(200_000, sort).Where(m => !scoped || scope.Contains(m.Folder));
        else
            list = scope.Count == 0 ? [] : Store.List(scope, search ?? "", quick, limit: since is null ? limit : 200_000, sort: sort);

        if (quick.HasFlag(Store.Quick.Unread)) list = list.Where(m => !m.Flags.HasFlag(MF.Seen));
        if (since is { } from) list = list.Where(m => m.Date >= from);
        // The same answer list, the "attachments" count and save-attachments give: files that can be saved, not the server's paperclip (which a signature also sets).
        if (quick.HasFlag(Store.Quick.Attachments)) list = list.Where(m => m.HasAttachments && Family.Attachments(m) > 0);
        return [.. list.Take(limit)];
    }

    static List<long> Ids(Args a) => [.. a.All("id").Select(t => long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : throw new Fail($"--id takes a message's number, not {t}")).Distinct()];

    /// <summary>list's --sort date|from|subject|size, --asc or --desc (neither: the key's own direction, as in the window's menu).</summary>
    internal static Store.Sort SortOf(Args a)
    {
        if (a.Has("asc") && a.Has("desc")) throw new Fail("Use --asc or --desc, not both.");
        bool given = a.Values.ContainsKey("sort") || a.Has("asc") || a.Has("desc");
        if (given && a.Values.ContainsKey("id")) throw new Fail("--id lists the messages in the order given: no --sort, --asc or --desc with it.");
        var sort = Store.Sort.Of((a.One("sort") ?? "date").ToLowerInvariant() switch
        {
            "date" => Store.SortKey.Date, "from" => Store.SortKey.From, "subject" => Store.SortKey.Subject, "size" => Store.SortKey.Size,
            _ => throw new Fail("--sort is date, from, subject or size."),
        });
        return a.Has("asc") || a.Has("desc") ? sort with { Ascending = a.Has("asc") } : sort;
    }

    static int Limit(Args a) => a.One("limit") is not { } lim ? 500 : int.TryParse(lim, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new Fail("--limit takes a number above 0.");

    /// <summary>Commands that change mail want to be told which: with no selection at all they would act on the newest 500 messages everywhere.</summary>
    static void NeedSelection(Args a)
    {
        if (!SelectValues.Where(v => v != "limit").Any(a.Values.ContainsKey) && !a.Has("attachments") && !(a.Command != "mark" && a.Has("unread")))
            throw new Fail($"Say which messages: --id, --search, --saved-search, --account, --folder, --since{(a.Command == "mark" ? "" : ", --unread")} or --attachments.");
    }

    static string OneLine(string s) => WhiteSpace().Replace(s, " ").Trim();
    [GeneratedRegex(@"\s+")] private static partial Regex WhiteSpace();

    // ---------- list, mark, apply, empty, check, status ----------

    static Result List(Args a)
    {
        var msgs = Select(a, sort: SortOf(a));
        var folders = Store.Folders().ToDictionary(f => f.Id);
        var accounts = Mailer.S.Accounts.ToArray().ToDictionary(x => x.Id);
        if (!a.Has("json"))
            return new(msgs.Count == 0 ? 1 : 0, string.Join(Environment.NewLine, msgs.Select(m =>
                $"{m.Id}\t{m.Date.ToLocalTime():yyyy-MM-dd HH:mm}\t{OneLine(m.FromAddr)}\t{OneLine(m.Subject)}")));
        var arr = new JsonArray();
        foreach (var m in msgs)
        {
            var f = folders.GetValueOrDefault(m.Folder);
            arr.Add(new JsonObject
            {
                ["id"] = m.Id, ["date"] = Family.Utc(m.Date), ["account"] = f is not null && accounts.TryGetValue(f.Account, out var acc) ? acc.Title : "",
                ["folder"] = f is null ? "" : Family.FolderName(f), ["from"] = m.FromAddr, ["fromName"] = m.FromName,
                ["to"] = string.Join(", ", Filters.AddressesIn(m.To)), ["subject"] = m.Subject, ["unread"] = !m.Flags.HasFlag(MF.Seen), ["attachments"] = Family.Attachments(m),
            });
        }
        return new(msgs.Count == 0 ? 1 : 0, arr.ToJsonString(Json));
    }

    static Result Count(int n, string what) => new(n == 0 ? 1 : 0, n == 0 ? "" : $"{n} {what}", n == 0 ? "No message matched." : "");

    static Result Mark(Args a)
    {
        bool read = a.Has("read"), unread = a.Has("unread") && !read, star = a.Has("star");   // exactly one of the four: Validate
        var msgs = Select(a, unreadIsFilter: read);
        Mailer.SetFlag(msgs, read || unread ? MF.Seen : MF.Flagged, read || star);
        return Count(msgs.Count, "marked");
    }

    static DateTime RemindAt(string text) => DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? at
        : throw new Fail("--at takes a local date and time: yyyy-MM-dd HH:mm.");

    static Result Remind(Args a)
    {
        var msgs = Ids(a).Select(Store.Message).OfType<Msg>().ToList();
        if (a.Has("clear")) Reminders.Clear(msgs);
        else Reminders.Set(msgs, RemindAt(a.One("at")!));
        return Count(msgs.Count, a.Has("clear") ? "cleared" : "set");
    }

    static async Task<Result> Apply(Args a)
    {
        string? step = a.One("quick-step"), filter = a.One("filter");
        var quick = step is null ? null : Mailer.S.QuickSteps.ToArray().FirstOrDefault(q => q.Name.Equals(step, ic)) ?? throw new Fail($"No such Quick Step: {step}");
        var rule = filter is null ? null : Mailer.S.Rules.ToArray().FirstOrDefault(r => r.Name.Equals(filter, ic)) ?? throw new Fail($"No such filter: {filter}");
        var msgs = Select(a);
        if (quick is not null) await quick.Apply(msgs);
        else
            foreach (var g in msgs.GroupBy(m => Mailer.AccountOf(m.Folder)))   // as "Run filters now" does, without the conditions: the caller chose the messages
                if (g.Key is { } acc) Mailer.Apply(acc, g.ToList(), [.. rule!.Actions.Where(x => x.Kind != Act.Stop)]);
        return Count(msgs.Count, "done");
    }

    static Result Empty(Args a)
    {
        var roles = new[] { "trash", "spam" }.Where(a.Has).ToList();
        var only = a.One("account") is { } acc ? Account(acc).Id : null;
        int n = 0;
        foreach (var x in Mailer.S.Accounts.ToArray().Where(x => only is null || x.Id == only))
            foreach (var role in roles)
            {
                if (Store.FolderByRole(x.Id, role) is not { } f) continue;
                var list = Store.List([f.Id], "", Store.Quick.None);   // what "Empty" in the folder's menu deletes
                Mailer.Delete(list, permanent: true);
                n += list.Count;
            }
        return new(0, $"{n} deleted");
    }

    static async Task<Result> Check(Args a, CancellationToken ct)
    {
        var (found, accounts, problems) = await Mailer.Check(a.One("account") is { } acc ? Account(acc).Id : null, ct);
        return new(problems.Count == 0 ? 0 : problems.Count == accounts ? 2 : 1, $"{found} new message{(found == 1 ? "" : "s")}", string.Join(Environment.NewLine, problems));
    }

    static Result Status(Args a, bool running, int accounts) => new(0, a.Has("json")
        ? new JsonObject { ["running"] = running, ["version"] = Version, ["data"] = Path.GetFullPath(Settings.Folder), ["accounts"] = accounts }.ToJsonString(Json)
        : $"Mail Labs {Version} is {(running ? "running" : "not running")}{Environment.NewLine}Data: {Path.GetFullPath(Settings.Folder)}{Environment.NewLine}Accounts: {accounts}");

    // ---------- save-attachments, export ----------

    /// <summary>The message as the server has it: from the cache, or downloaded now, the way opening it in the reader does. Null when it can't be had.</summary>
    static async Task<byte[]?> Raw(Msg m, CancellationToken ct) =>
        Store.Body(m.Id) ?? (await Mailer.LoadBody(m).WaitAsync(ct) is null ? null : Store.Body(m.Id));

    /// <summary>A value put into a file name: nothing in it may start a folder or end the name.</summary>
    static string NamePart(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars().Concat(['/', '\\', ':'])) s = s.Replace(c, '_');
        return OneLine(s);
    }

    /// <summary>The file name --name asks for: {date} {from} {subject} {name}; the file's own extension is kept when the pattern leaves {name} out.</summary>
    internal static string AttachmentName(string pattern, Msg m, string original)
    {
        // The file's own name: its last part only, nothing a folder could start with, short enough to leave room, its extension kept.
        original = NamePart(original[(original.LastIndexOfAny(['/', '\\']) + 1)..]).Trim(' ', '.');
        var ext = Path.GetExtension(original) is { Length: <= 16 } x1 ? x1 : "";
        var stem = original[..(original.Length - ext.Length)];
        original = stem.Length == 0 ? "attachment" + ext : (stem.Length > 100 ? stem[..100] : stem) + ext;
        var name = Placeholder().Replace(pattern, x => x.Groups[1].Value switch
        {
            "date" => m.Date.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "from" => NamePart(m.FromAddr),
            "subject" => NamePart(m.Subject),
            _ => original,
        });
        if (!pattern.Contains("{name}") && !name.EndsWith(ext, ic)) name += ext;
        var safe = Files.Safe(name);   // drops any folder the pattern itself named
        return safe.EndsWith(ext, ic) ? safe : Path.GetFileNameWithoutExtension(safe) + ext;   // cut for length: the extension stays
    }
    [GeneratedRegex(@"\{(date|from|subject|name)\}")] private static partial Regex Placeholder();

    static string Folder(Args a, string option)
    {
        var dir = a.PathOf(a.Need(option));
        if (File.Exists(dir)) throw new Fail($"--{option} is a file, not a folder: {dir}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<Result> SaveAttachments(Args a, CancellationToken ct)
    {
        var dir = Folder(a, "to");
        var types = a.All("types").SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Select(t => "." + t.TrimStart('.', '*')).ToList();
        var pattern = a.One("name") ?? "{name}";
        var saved = new List<string>();
        var skipped = new List<string>();
        foreach (var m in Select(a).Where(m => m.HasAttachments))
        {
            ct.ThrowIfCancellationRequested();
            if (await Raw(m, ct) is not { } raw) { skipped.Add($"{m.Id}: the message couldn't be downloaded"); continue; }
            int before = saved.Count;
            foreach (var part in AttachmentIndex.Files(Html.Parse(raw)))
            {
                var original = part is MimePart { FileName.Length: > 0 } p ? p.FileName : part is MessagePart { Message.Subject.Length: > 0 } mp ? mp.Message.Subject + ".eml" : "attachment";
                if (types.Count > 0 && !types.Contains(Path.GetExtension(Files.Safe(original)), StringComparer.OrdinalIgnoreCase)) continue;
                var file = Files.Unique(Path.Combine(dir, AttachmentName(pattern, m, original)));   // never over a file that is there: " (2)"
                Files.Save(part, file);
                saved.Add(file);
            }
            if (a.Has("mark-read") && saved.Count > before) Mailer.SetFlag([m], MF.Seen, true);
        }
        return new(saved.Count == 0 || skipped.Count > 0 ? 1 : 0, string.Join(Environment.NewLine, saved),
            string.Join(Environment.NewLine, saved.Count == 0 && skipped.Count == 0 ? ["No attachment matched."] : skipped));
    }

    static async Task<Result> Export(Args a, CancellationToken ct)
    {
        var format = (a.One("format") ?? "eml").ToLowerInvariant();
        string to = format == "eml" ? Folder(a, "to") : a.PathOf(a.Need("to"));
        if (format == "mbox")
        {
            if (Directory.Exists(to)) throw new Fail($"--to is a folder; for mbox it is the file: {to}");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        }
        int n = 0;
        var skipped = new List<string>();
        var msgs = Select(a);
        // mbox: messages are added to the end of the file, the way the format grows; one that is there is never replaced.
        await using var box = format == "mbox" && msgs.Count > 0 ? new FileStream(to, FileMode.Append, FileAccess.Write) : null;
        foreach (var m in msgs)
        {
            ct.ThrowIfCancellationRequested();
            if (await Raw(m, ct) is not { } raw) { skipped.Add($"{m.Id}: the message couldn't be downloaded"); continue; }
            if (box is not null) WriteMbox(box, m, raw);
            else
            {
                var name = Files.Safe($"{m.Date.ToLocalTime():yyyy-MM-dd}-{NamePart(m.Subject.Length > 0 ? m.Subject : "no subject")}");
                await File.WriteAllBytesAsync(Files.Unique(Path.Combine(to, (name.Length > 100 ? name[..100].TrimEnd(' ', '.') : name) + ".eml")), raw, ct);
            }
            n++;
        }
        return new(n == 0 || skipped.Count > 0 ? 1 : 0, n == 0 ? "" : $"{n} exported", string.Join(Environment.NewLine, n == 0 && skipped.Count == 0 ? ["No message matched."] : skipped));
    }

    /// <summary>One message in mbox (mboxrd): a "From " line, the message with its own "From " lines quoted with &gt;, an empty line.</summary>
    internal static void WriteMbox(Stream box, Msg m, byte[] raw)
    {
        box.Write(Encoding.ASCII.GetBytes($"From {(m.FromAddr.Length > 0 && m.FromAddr.All(c => c is > ' ' and < (char)127) ? m.FromAddr : "MAILER-DAEMON")} {m.Date.UtcDateTime.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)}\n"));
        ReadOnlySpan<byte> from = "From "u8;
        for (int start = 0; start < raw.Length;)
        {
            int end = Array.IndexOf(raw, (byte)'\n', start);
            end = end < 0 ? raw.Length : end + 1;
            var line = raw.AsSpan(start, end - start);
            if (line.TrimStart((byte)'>').StartsWith(from)) box.WriteByte((byte)'>');
            box.Write(line);
            start = end;
        }
        box.Write(raw.Length > 0 && raw[^1] == '\n' ? "\n"u8 : "\n\n"u8);
    }

    // ---------- send ----------

    static void Recipients(InternetAddressList to, List<string> given, string what)
    {
        foreach (var text in given)
        {
            if (!InternetAddressList.TryParse(text, out var parsed) || parsed.Count == 0 || parsed.Mailboxes.Any(x => !x.Address.Contains('@'))) throw new Fail($"--{what}: not an address: {text}");
            to.AddRange(parsed);
        }
    }

    /// <summary>
    /// The message Send in the compose window would make from the same things: the identity's From and Reply-To, HTML
    /// with a plain-text copy, the signature, the template where the options say nothing. Internal for the check program.
    /// </summary>
    internal static (Account Account, MimeMessage Message) Compose(Args a)
    {
        var s = Mailer.S;
        var able = s.Accounts.ToArray().Where(x => x.Kind != "local").ToList();
        var acc = a.One("account") is { } an ? Account(an) : null;
        Identity me;
        if (a.One("from") is { } from)
            me = (acc is null ? able : [acc]).SelectMany(x => x.Identities).FirstOrDefault(i => i.Email.Equals(from, ic)) ?? throw new Fail($"No identity with the address {from}{(acc is null ? "" : " in " + acc.Title)}.");
        else me = (acc ?? able.FirstOrDefault() ?? throw new Fail("There is no account to send from."))!.Identities[0];
        acc = me.Account;
        if (acc.Kind == "local") throw new Fail($"{acc.Title} keeps mail on this computer only: it can't send.");

        List<string> to = a.List("to"), cc = a.List("cc"), bcc = a.List("bcc");
        MessageTemplate? t = null;
        if (a.One("template") is { } tn)
        {
            t = (s.MessageTemplates.ToArray().FirstOrDefault(x => x.Name.Equals(tn, ic)) ?? throw new Fail($"No such template: {tn}"))
                .Expand(to.Count > 0 ? to[0] : null, me.Name, me.Email);
            if (to.Count == 0 && t.To.Length > 0) to = [t.To];
            if (cc.Count == 0 && t.Cc.Length > 0) cc = [t.Cc];
            if (bcc.Count == 0 && t.Bcc.Length > 0) bcc = [t.Bcc];
        }

        var m = new MimeMessage { Subject = (a.One("subject") ?? t?.Subject ?? "").Trim(), MessageId = MimeUtils.GenerateMessageId(), Date = DateTimeOffset.Now };
        me.ApplyTo(m);
        Recipients(m.To, to, "to"); Recipients(m.Cc, cc, "cc"); Recipients(m.Bcc, bcc, "bcc");
        if (m.To.Count + m.Cc.Count + m.Bcc.Count == 0) throw new Fail("Nobody to send to: --to, --cc or --bcc.");

        string? body = a.One("body");
        if (a.One("body-file") is { } bf)
        {
            var file = a.PathOf(bf);
            if (!File.Exists(file)) throw new Fail($"--body-file not found: {file}");
            body = File.ReadAllText(file, Encoding.UTF8);
        }
        var html = body is null ? t?.Body ?? "" : a.Has("html") ? body : Html.Encode(body).Replace("\r\n", "\n").Replace("\n", "<br>");
        // The address's signature for new messages, unless another is asked for by name, or none.
        var named = a.One("signature");
        var sig = a.Has("no-signature") ? null : named is null ? Sig.Default(s, me, reply: false) : Sig.ByName(s, named) ?? throw new Fail($"No such signature: {named}");
        if (sig is not null) html += "<br><br>" + Sig.Block(sig);

        var bb = new BodyBuilder();
        Html.SetBody(bb, html);   // the signature's pictures go inline, as from the compose window
        foreach (var file in a.All("attach").Select(a.PathOf).Concat(t?.Attachments ?? []))
        {
            if (!File.Exists(file)) throw new Fail($"Attachment not found: {file}");
            bb.Attachments.Add(file);
        }
        m.Body = bb.ToMessageBody();
        Pgp.SetRequest(m, a.Has("sign"), a.Has("encrypt"));
        return (acc, m);
    }

    static async Task<Result> Send(Args a, CancellationToken ct, bool mcp = false)
    {
        var (acc, m) = Compose(a);
        var people = string.Join(", ", m.To.Mailboxes.Concat(m.Cc.Mailboxes).Concat(m.Bcc.Mailboxes).Select(x => x.Address));
        // From an AI client the user sees the message and says yes in the app; nobody there (no window to ask in) is a no.
        // Unless the user agreed once (Settings) that it may send without asking.
        if (mcp && !Mailer.S.McpSendUnasked && !(ConfirmSend is { } ask && await ask(Preview(m)).WaitAsync(ct)))
            return new(2, "", "Not sent: the user didn't approve it in Mail Labs.");
        Pgp.Unattended.Value = true;   // a passphrase nobody typed yet: not sent, rather than a dialog nobody sees
        return await Outbox.SendNow(acc, m, ct) is { } why ? new(2, "", "Not sent: " + why) : new(0, "Sent to " + people);
    }

    /// <summary>Commands an AI client may give (<see cref="Mcp"/>). Nothing that deletes, writes files or runs rules.</summary>
    internal static readonly string[] McpCommands = ["list", "read", "check", "mark", "send"];

    /// <summary>Shows the message an AI client wants to send and returns whether the user approved it. Set by each app; null: refused.</summary>
    public static Func<string, Task<bool>>? ConfirmSend { get; set; }

    /// <summary>The message as the user is asked to approve it: who, what, the text.</summary>
    internal static string Preview(MimeMessage m) =>
        $"From: {m.From}\nTo: {m.To}\n{(m.Cc.Count > 0 ? $"Cc: {m.Cc}\n" : "")}{(m.Bcc.Count > 0 ? $"Bcc: {m.Bcc}\n" : "")}Subject: {m.Subject}\n"
        + string.Concat(m.Attachments.Select(x => $"Attachment: {(x as MimePart)?.FileName}\n")) + "\n" + Html.BodyText(m);

    static async Task<Result> Read(Args a, CancellationToken ct)
    {
        if (Select(a).FirstOrDefault() is not { } m) return new(1, "", "No message matched.");
        if (await Raw(m, ct) is not { } raw) return new(2, "", "The message couldn't be downloaded.");
        var x = Html.Parse(raw);
        return new(0, $"Id: {m.Id}\nDate: {Family.Utc(m.Date)}\nFrom: {x.From}\nTo: {x.To}\n{(x.Cc.Count > 0 ? $"Cc: {x.Cc}\n" : "")}Subject: {x.Subject}\n"
            + string.Concat(AttachmentIndex.Files(x).Select(p => $"Attachment: {(p as MimePart)?.FileName}\n")) + "\n" + Html.BodyText(x));
    }

    // ---------- portable passwords ----------

    /// <summary>The name a backup carries the passwords under, inside the data folder (Stash).</summary>
    public const string PortableName = "secrets.portable.json";

    /// <summary>
    /// The passwords of the mail and calendar accounts, readable, as JSON: what a backup needs to restore on another
    /// computer, where this one's encryption (Windows) or keyring (Linux) isn't.
    /// </summary>
    internal static JsonObject PortableSecrets(Settings s, out int count)
    {
        JsonArray mail = [], dav = [];
        foreach (var x in s.Accounts) if (x.Password is { } pw) mail.Add(new JsonObject { ["id"] = x.Id, ["email"] = x.Email, ["password"] = pw });
        foreach (var x in s.DavAccounts) if (x.Password is { } pw) dav.Add(new JsonObject { ["id"] = x.Id, ["user"] = x.User, ["password"] = pw });
        count = mail.Count + dav.Count;
        return new JsonObject { ["schema"] = 1, ["app"] = "maillabs", ["accounts"] = mail, ["dav"] = dav };
    }

    static Result ExportSecrets(Args a)
    {
        var file = a.PathOf(a.Need("to"));
        var doc = PortableSecrets(Settings.Load(), out int count);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;   // passwords: the user's eyes only
        using (var f = new StreamWriter(file + ".tmp", new UTF8Encoding(false), options)) f.Write(doc.ToJsonString(Json));
        File.Move(file + ".tmp", file, true);
        return new(count == 0 ? 1 : 0, $"{count} password{(count == 1 ? "" : "s")} written to {file}", count == 0 ? "No account has a saved password." : "");
    }

    /// <summary>
    /// Reads a file of portable passwords and stores each the way this computer keeps them (Secrets), for the accounts
    /// with the same id. The file is read whole before anything changes: a damaged one is a FormatException and
    /// nothing was touched. Returns how many were stored and whether all of them will survive a restart.
    /// </summary>
    internal static (int Count, bool Durable) ImportSecrets(Settings s, string json)
    {
        var mail = new List<(Account, string)>();
        var dav = new List<(DavAccount, string)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("schema").GetInt32() != 1 || root.GetProperty("app").GetString() != "maillabs") throw new FormatException("not a Mail Labs passwords file");
            foreach (var (list, isDav) in new[] { ("accounts", false), ("dav", true) })
                foreach (var e in root.GetProperty(list).EnumerateArray())
                {
                    string id = e.GetProperty("id").GetString() ?? "", pw = e.GetProperty("password").GetString() ?? "";
                    if (pw.Length == 0) continue;
                    if (!isDav && s.Accounts.FirstOrDefault(x => x.Id == id) is { } acc) mail.Add((acc, pw));
                    if (isDav && s.DavAccounts.FirstOrDefault(x => x.Id == id) is { } d) dav.Add((d, pw));
                }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { throw new FormatException("not a Mail Labs passwords file"); }
        foreach (var (acc, pw) in mail) acc.Password = pw;
        foreach (var (d, pw) in dav) d.Password = pw;
        return (mail.Count + dav.Count, mail.All(x => Secrets.Durable(x.Item1.Id)) && dav.All(x => Secrets.Durable(x.Item1.Id)));
    }

    static Result ImportSecrets(Args a)
    {
        var file = a.PathOf(a.Need("from"));
        if (!File.Exists(file)) throw new Fail($"--from not found: {file}");
        var s = Settings.Load();
        int count; bool durable;
        try { (count, durable) = ImportSecrets(s, File.ReadAllText(file, Encoding.UTF8)); }
        catch (FormatException) { throw new Fail($"{file} is damaged or isn't a Mail Labs passwords file: nothing was changed."); }
        if (!durable) throw new Fail("The keyring didn't take the passwords (is it unlocked?): nothing was changed, the file is still there.");
        s.Save();
        File.Delete(file);
        return new(0, $"{count} password{(count == 1 ? "" : "s")} imported");
    }

    /// <summary>What the start found wrong with secrets.portable.json, for the account's status line; null: nothing.</summary>
    public static string? StartProblem { get; private set; }

    /// <summary>
    /// At every start, before the accounts connect: a backup restored into the data folder brought its passwords in
    /// secrets.portable.json; they are stored as this computer keeps them and the file is deleted. A damaged file, or a
    /// keyring that isn't there, leaves it alone and is said in the log and under the first account; the start goes on.
    /// </summary>
    public static void ImportPortableAtStart(Settings s)
    {
        var file = Path.Combine(Settings.Folder, PortableName);
        if (!File.Exists(file)) return;
        try
        {
            var (count, durable) = ImportSecrets(s, File.ReadAllText(file, Encoding.UTF8));
            if (!durable) { StartProblem = Strings.T("The keyring didn't take the restored passwords: they last until Mail Labs closes."); Log($"{PortableName}: the keyring didn't take the passwords; the file is kept for the next start"); return; }
            s.Save();
            File.Delete(file);
            Log($"{PortableName}: {count} password(s) imported");
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            StartProblem = Strings.T("The passwords of the restored backup couldn't be read ({0}).", PortableName);
            Log($"{PortableName}: {e.Message}; left as it is");
        }
    }

    /// <summary>The last thing before the process ends: connections stop, the cache's write-ahead log is merged into mail.db.</summary>
    public static void Shutdown()
    {
        Mailer.StopAll();
        DavSync.Stop();
        Store.Close();
    }
}
