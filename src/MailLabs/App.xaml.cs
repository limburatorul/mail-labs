using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace MailLabs;

/// <summary>
/// Transition lengths (docs/design.md): short, eased out; zero when Windows' "Animation effects" is off. Read once, as
/// <c>{x:Static local:Motion.Fast}</c> in XAML and from code, so every animation in the app follows the same setting.
/// </summary>
public static class Motion
{
    public static readonly Duration Fast = new(TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 120 : 0));
    public static readonly Duration Base = new(TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 200 : 0));
}

/// <summary>
/// One Mail Labs per Windows session (two would fight over the same cache and connections). Starting it again shows
/// the running one; "MailLabs.exe mailto:ana@example.com" opens a new message there.
/// </summary>
public partial class App : Application
{
    // Per data folder when MAILLABS_DATA is set, so a test run never meets the installed Mail Labs (Automation.Suffix).
    static readonly string MutexName = Automation.MutexName, ShowEvent = Automation.ShowName;
    Mutex? mutex;
    EventWaitHandle? show;
    RegisteredWaitHandle? showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Passwords are encrypted for this Windows user (DPAPI): another user, or a copy of the file elsewhere, can't read them.
        Secrets.Save = (_, _, password) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
        Secrets.Load = (_, secret) =>
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), null, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }   // another Windows user's: asked again
        };
        Secrets.Dpapi = blob =>
        {
            try { return ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { return null; }
        };
        // The command line (Automation.cs): no window, an answer on stdout/stderr and an exit code. This is a windowed
        // program, so it has no console of its own: output redirected by the caller (Cron Labs, Stash) arrives as it
        // is; started from cmd or PowerShell without redirection it borrows that console, but the shell doesn't wait
        // for it. In a console the program to use is mail-labs.exe, next to this one (src\MailLabs.Cli).
        if (Automation.IsCommandLine(e.Args))
        {
            if (GetStdHandle(-11) is 0 or -1 || GetStdHandle(-12) is 0 or -1) AttachConsole(-1);
            Environment.Exit(Automation.CommandLine(e.Args));
        }
        bool tray = e.Args.Contains("--tray");   // in the notification area, without showing the window
        var mailto = e.Args.FirstOrDefault(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        mutex = new Mutex(true, MutexName, out bool first);
        if (!first && e.Args.Contains("--restart"))   // started by the copy that is quitting (a new language): wait for it
            try { first = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            if (mailto is not null) System.IO.File.WriteAllText(System.IO.Path.Combine(Settings.Folder, "mailto.txt"), mailto);
            if ((!tray || mailto is not null) && EventWaitHandle.TryOpenExisting(ShowEvent, out var h)) using (h) h.Set();
            Shutdown();
            return;
        }
        Store.Init();
        var settings = Settings.Load();
        Automation.ImportPortableAtStart(settings);   // the passwords a restored backup brought, before anything connects
        Family.Start(settings);                       // the card and the names the other Protagonist Labs apps read
        Strings.Use(settings.Language);   // before any window: they read their words once
        Strings.UseCulture();             // a chosen language shows its own dates and times
        // The text's language, or Chinese is drawn with Japanese glyph shapes on a Windows that isn't Chinese.
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(Strings.TextLanguage)));
        Theme.Apply(settings.Theme);   // before any window: they take their colours from it
        var window = new MainWindow(settings);
        MainWindow = window;
        show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        showWait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            window.ShowFromTray();
            var f = System.IO.Path.Combine(Settings.Folder, "mailto.txt");
            if (System.IO.File.Exists(f)) { window.OpenMailto(System.IO.File.ReadAllText(f)); System.IO.File.Delete(f); }
        }), null, Timeout.Infinite, false);
        // Asked by the reader (opening encrypted mail) and by the outbox (signing): always on this thread, over whatever window is in front.
        Pgp.Shared.AskPassphrase = (key, wrong) => Dispatcher.InvokeAsync(() =>
            Dialogs.Passphrase(Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? (window.IsVisible ? window : null), key, wrong)).Task;
        if (!tray || mailto is not null) window.Show();
        Mailer.Start(settings);
        DavSync.Start(settings);
        Automation.Quit = () => Dispatcher.BeginInvoke(window.Exit);
        Automation.Serve();
        if (mailto is not null) window.OpenMailto(mailto);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern nint GetStdHandle(int which);

    protected override void OnExit(ExitEventArgs e)
    {
        Automation.Shutdown();   // connections stop, mail.db-wal is merged: the data folder is plain files again
        showWait?.Unregister(null);
        show?.Dispose();
        mutex?.Dispose();
        base.OnExit(e);
    }
}
