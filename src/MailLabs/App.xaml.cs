using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace MailLabs;

/// <summary>
/// One Mail Labs per Windows session (two would fight over the same cache and connections). Starting it again shows
/// the running one; "MailLabs.exe mailto:ana@example.com" opens a new message there.
/// </summary>
public partial class App : Application
{
    const string MutexName = @"Local\MailLabs.Single", ShowEvent = @"Local\MailLabs.Show";
    Mutex? mutex;
    EventWaitHandle? show;
    RegisteredWaitHandle? showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var mailto = e.Args.FirstOrDefault(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        mutex = new Mutex(true, MutexName, out bool first);
        if (!first && e.Args.Contains("--restart"))   // started by the copy that is quitting (a new language): wait for it
            try { first = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            if (mailto is not null) System.IO.File.WriteAllText(System.IO.Path.Combine(Settings.Folder, "mailto.txt"), mailto);
            if (EventWaitHandle.TryOpenExisting(ShowEvent, out var h)) using (h) h.Set();
            Shutdown();
            return;
        }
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
        Store.Init();
        var settings = Settings.Load();
        Strings.Use(settings.Language);   // before any window: they read their words once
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
        window.Show();
        Mailer.Start(settings);
        DavSync.Start(settings);
        if (mailto is not null) window.OpenMailto(mailto);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DavSync.Stop();
        showWait?.Unregister(null);
        show?.Dispose();
        mutex?.Dispose();
        base.OnExit(e);
    }
}
