using System.IO.Pipes;
using Avalonia;
using Avalonia.Media;

namespace MailLabs;

/// <summary>
/// One Mail Labs per user session (two would fight over the same cache and connections). Starting it again shows the
/// running one; "mail-labs mailto:ana@example.com" (what the desktop runs for mailto: links) opens a new message there.
/// </summary>
static class Program
{
    // Per user, not per session: on Linux a plain mutex name is scoped to the process session (getsid), so a start from
    // the menu and one from a terminal wouldn't see each other. Global\ is machine-wide, hence the user name in both.
    // Both carry a few characters of the data folder's hash when MAILLABS_DATA is set, so a test run never meets the
    // installed Mail Labs (Automation.Suffix).
    static readonly string Pipe = Automation.ShowName;

    [STAThread]
    public static int Main(string[] args)
    {
        LinuxSecrets.Use();
        // The command line (Automation.cs): no window, an answer on stdout/stderr and an exit code.
        if (Automation.IsCommandLine(args)) return Automation.CommandLine(args);
        App.Hidden = args.Contains("--tray");   // in the notification area, without showing the window
        var mailto = args.FirstOrDefault(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        using var single = new Mutex(true, Automation.MutexName, out bool first);
        if (!first && args.Contains("--restart"))   // started by the copy that is quitting (a new language): wait for it
            try { first = single.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            if (App.Hidden && mailto is null) return 0;   // it is running: nothing to show
            try
            {
                using var c = new NamedPipeClientStream(".", Pipe, PipeDirection.Out);
                c.Connect(2000);
                using var w = new StreamWriter(c);
                w.WriteLine(mailto ?? "");
            }
            catch (Exception e) when (e is TimeoutException or IOException) { }   // the first one is closing: nothing to show
            return 0;
        }
        Backup.FinishRestore();   // a restored database and keys first
        Store.Init();
        App.S = Settings.Load();
        Motion.Use(App.S.Animations);   // before any window: XAML reads the lengths once
        Automation.ImportPortableAtStart(App.S);   // the passwords a restored backup brought, before anything connects
        Strings.Use(App.S.Language);   // before any window: they read their words once
        Strings.UseCulture();          // a chosen language shows its own dates and times
        App.Mailto = mailto;
        _ = Task.Run(Listen);
        int code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        Automation.Shutdown();   // connections stop, mail.db-wal is merged: the data folder is plain files again
        return code;
    }

    /// <summary>Later starts knock here: show the window, and open a mailto: they carried.</summary>
    static async Task Listen()
    {
        while (true)
        {
            try
            {
                await using var s = new NamedPipeServerStream(Pipe, PipeDirection.In, 1);
                await s.WaitForConnectionAsync();
                using var r = new StreamReader(s);
                var line = await r.ReadLineAsync() ?? "";
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow w })
                    {
                        w.ShowFromTray();
                        if (line.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) w.OpenMailto(line);
                    }
                });
            }
            catch (IOException) { await Task.Delay(500); }
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var app = AppBuilder.Configure<App>().UsePlatformDetect().LogToTextWriter(Console.Error, Avalonia.Logging.LogEventLevel.Warning);
        // Han characters missing from the UI font are taken from the CJK font of the language shown, or Chinese would be
        // drawn with Japanese shapes (or the reverse). Without that font, fontconfig's own choice still applies.
        string? cjk = Strings.Code switch { "zh" => "Noto Sans CJK SC", "zh-Hant" => "Noto Sans CJK TC", "ja" => "Noto Sans CJK JP", _ => null };
        return cjk is null ? app : app.With(new FontManagerOptions { FontFallbacks = [new FontFallback { FontFamily = new Avalonia.Media.FontFamily(cjk) }] });
    }
}
