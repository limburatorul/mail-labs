using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Transition lengths (docs/design.md): short, eased out; zero when the desktop turns animations off. Read once, as
/// <c>{x:Static local:Motion.Fast}</c> in XAML and from code, so every animation follows the same setting.
/// </summary>
public static class Motion
{
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(Desktop.Animations ? 120 : 0);
    public static readonly TimeSpan Base = TimeSpan.FromMilliseconds(Desktop.Animations ? 200 : 0);
}

public partial class App : Application
{
    public static Settings S { get; set; } = new();
    public static string? Mailto { get; set; }
    /// <summary>Started with --tray: no window until asked for.</summary>
    public static bool Hidden { get; set; }
    TrayIcon? tray;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            AppTheme.Apply(S.Theme);   // before any window: they take their colours from it
            var window = new MainWindow(S);
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // --tray: only the notification-area icon. A desktop without one (GNOME) gets the window minimised, or
            // there would be no way to reach the app.
            // Minimised once it is open: asked for before that, X11 window managers show it as usual.
            if (Hidden && Mailto is null && !Desktop.HasTray) window.Opened += (_, _) => window.WindowState = WindowState.Minimized;
            // The lifetime shows its MainWindow as it starts: a window that stays hidden becomes that only afterwards.
            if (!Hidden || Mailto is not null || !Desktop.HasTray) { desktop.MainWindow = window; window.Show(); }
            else Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.MainWindow = window);
            // Asked by the reader (UI thread) and the outbox timer (UI thread too): the dialog's owner is always the main window.
            Pgp.Shared.AskPassphrase = (key, wrong) => Avalonia.Threading.Dispatcher.UIThread.CheckAccess()
                ? AskPassphrase(window, key, wrong)
                : Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => AskPassphrase(window, key, wrong));
            Mailer.Start(S);
            DavSync.Start(S);
            Automation.Quit = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { window.Quitting = true; S.Save(); desktop.Shutdown(); });
            Automation.Serve();
            desktop.Exit += (_, _) => DavSync.Stop();
            if (Mailto is not null) window.OpenMailto(Mailto);
            SetupTray(window, desktop);        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>A dialog needs a visible owner: a window closed to the tray comes back first.</summary>
    static Task<string?> AskPassphrase(MainWindow window, string key, bool wrong)
    {
        if (!window.IsVisible) window.ShowFromTray();
        return Dialogs.Passphrase(window, key, wrong);
    }

    void SetupTray(MainWindow window, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var menu = new NativeMenu();
        void Item(string text, Action act) { var i = new NativeMenuItem(text); i.Click += (_, _) => act(); menu.Add(i); }
        Item(T("Open Mail Labs"), window.ShowFromTray);
        Item(T("New message"), () => { window.ShowFromTray(); window.NewMessage(); });
        Item(T("Check mail"), Mailer.SyncNow);
        menu.Add(new NativeMenuItemSeparator());
        Item(T("Quit"), () => { window.Quitting = true; S.Save(); desktop.Shutdown(); });
        tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://mail-labs/Assets/mail-labs.png"))),
            ToolTipText = "Mail Labs",
            Menu = menu,
            IsVisible = true,
        };
        tray.Clicked += (_, _) => window.ShowFromTray();
        TrayIcon.SetIcons(this, [tray]);
    }

    public void SetTrayText(string text) { if (tray is not null) tray.ToolTipText = text; }
}
