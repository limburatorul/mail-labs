using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>The update bar in the sidebar.</summary>
public partial class MainWindow
{
    Updater.Release? update;
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };

    void InitUpdates()
    {
        updateTimer.Tick += async (_, _) => await CheckForUpdate(manual: false);
        updateTimer.Start();
        // not at Loaded: started with --tray the window isn't shown, and the tray menu is where it says there is an update
        Dispatcher.BeginInvoke(async () => { await Task.Delay(3000); await CheckForUpdate(manual: false); });
        Theme.Changed += RefreshCalendar;   // the month grid is drawn in code with the theme's brushes
    }

    /// <summary>
    /// For Settings' "Check for updates": a sentence for the user. Automatic checks stay quiet when they fail. A newer
    /// version is downloaded without a question; only a check asked for by hand shows it coming.
    /// </summary>
    public async Task<string> CheckForUpdate(bool manual)
    {
        Updater.Release? found;
        try { found = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            return T("Couldn't check for updates: no connection, or GitHub is busy. Try again later.");
        }
        if (found is null) return T("Mail Labs {0} is the latest version.", Updater.Current);
        update = found;
        IProgress<double>? progress = null;
        if (manual)
        {
            Offer();
            UpdateButtons.Visibility = Visibility.Collapsed;
            UpdateProgress.Visibility = Visibility.Visible;
            progress = new Progress<double>(p => { UpdateProgress.Value = p; UpdateNotes.Text = $"{T("Downloading…")} {p:P0}"; });
        }
        string? failed = null;
        try { await Updater.Prepare(found, progress); }
        catch (Exception ex) when (Updater.Failed(ex) || ex is UnauthorizedAccessException)
        {
            failed = ex.Message;   // said in the bar; tried again at the next check
        }
        await Dispatcher.Yield();   // behind the progress still on its way
        if (manual || UpdateProgress.Visibility != Visibility.Visible)   // else a download is on screen
        {
            Offer();
            if (failed is not null) UpdateNotes.Text = T("Couldn't download {0}: {1}", found.Version, failed);
        }
        return Updater.Waiting is null ? T("Mail Labs {0} is available (you have {1}). Install it from the bar in the sidebar.", found.Version, Updater.Current)
            : T("Mail Labs {0} is ready to install", found.Version);
    }

    static string NoteLine(Updater.Release release) =>
        release.Notes.Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ').Replace("**", "")).FirstOrDefault(l => l.Length > 0) ?? "";

    /// <summary>The update bar: ready to install, or only there to be had (as before).</summary>
    void Offer()
    {
        if (update is null) return;
        bool ready = Updater.Waiting?.Version == update.Version;
        UpdateText.Text = ready ? T("Mail Labs {0} is ready to install", update.Version) : T("Mail Labs {0} is available", update.Version);
        UpdateNotes.Text = NoteLine(update);
        UpdateInstallButton.Content = ready ? T("Install and restart") : T("Install");
        UpdateButtons.Visibility = Visibility.Visible;
        UpdateProgress.Visibility = Visibility.Collapsed;
        Fold(Updater.IsLater(update));
        UpdateBar.Visibility = Visibility.Visible;
        ShowWaiting();
    }

    /// <summary>After "Later" the bar is one small line, "Install version x", until it is installed or a newer one comes.</summary>
    void Fold(bool small)
    {
        // folded it is a line with a quiet button, no tinted card
        if (small) UpdateBar.Background = System.Windows.Media.Brushes.Transparent;
        else UpdateBar.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "AccentTint");
        UpdateBar.Padding = small ? new Thickness(0) : new Thickness(12, 10, 12, 10);
        UpdateInstallButton.SetResourceReference(StyleProperty, small ? "Pill" : "PrimaryPill");
        UpdateInstallButton.Padding = new Thickness(12, 4, 12, 4);
        UpdateText.Visibility = UpdateNotes.Visibility = UpdateLaterButton.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        if (small && update is not null) UpdateInstallButton.Content = T("Install version {0}", update.Version);
        UpdateButtons.Margin = new Thickness(0, small ? 0 : 8, 0, 0);
    }

    /// <summary>The waiting version stays offered in the tray menu, whatever "Later" hid.</summary>
    void ShowWaiting()
    {
        if (installItem is null) return;
        installItem.Available = installLine!.Available = Updater.Waiting is not null;
        installItem.Text = Updater.Waiting is { } v ? T("Install version {0}", v.Version) : "";
    }

    /// <summary>Installs the downloaded version at once; one that changed since is deleted and fetched again.</summary>
    internal async void InstallWaiting()
    {
        if (Updater.Waiting is not { } waiting) return;
        update = waiting;
        Fold(false);
        try { await Install(Updater.PathFor(waiting), waiting); }
        catch (Exception ex) when (Updater.Failed(ex) || ex is Win32Exception or UnauthorizedAccessException)
        {
            ShowFromTray();
            UpdateBar.Visibility = Visibility.Visible;
            ShowFailed(ex);
            ShowWaiting();
            if (Updater.Waiting is null) _ = CheckForUpdate(manual: true);
        }
    }

    Task Install(string path, Updater.Release release)
    {
        UpdateNotes.Text = T("Installing… Mail Labs restarts by itself.");
        RememberWindow();   // Setup ends this copy without closing its window
        s.Save();
        return Updater.Install(path, release);   // Setup closes this copy, replaces it and starts the new one
    }

    void ShowFailed(Exception ex)
    {
        UpdateNotes.Text = T("The update didn't install: {0}", ex.Message);
        UpdateButtons.Visibility = Visibility.Visible;
        UpdateProgress.Visibility = Visibility.Collapsed;
    }

    void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        if (update is null) return;
        Updater.Dismiss(update);
        Offer();
    }

    async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (update is not { } wanted) return;
        if (Updater.Waiting?.Version == wanted.Version) { InstallWaiting(); return; }
        Fold(false);
        UpdateButtons.Visibility = Visibility.Collapsed;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateNotes.Text = T("Downloading…");
        try
        {
            var path = await Updater.Download(wanted, new Progress<double>(p => { UpdateProgress.Value = p; UpdateNotes.Text = $"{T("Downloading…")} {p:P0}"; }), CancellationToken.None);
            await Install(path, wanted);
        }
        catch (Exception ex) when (Updater.Failed(ex) || ex is Win32Exception or UnauthorizedAccessException) { ShowFailed(ex); }
    }

    // Windows 11 acrylic behind the window: the sidebar and the gaps between the cards show it through GroundGlass.
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Thickness4 margins);
    record struct Thickness4(int L, int R, int T, int B);

    void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (!Theme.Mica) return;
        var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
        src.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
        var m = new Thickness4(-1, -1, -1, -1);
        DwmExtendFrameIntoClientArea(src.Handle, ref m);
        void Apply()
        {
            int d = Theme.Current.Dark ? 1 : 0;   // the backdrop follows the theme, not Windows
            DwmSetWindowAttribute(src.Handle, 20, ref d, sizeof(int));
            int b = Math.Clamp(Mailer.S.Backdrop, 1, 3);   // DWMWA_SYSTEMBACKDROP_TYPE: 1 none, 2 Mica, 3 acrylic
            DwmSetWindowAttribute(src.Handle, 38, ref b, sizeof(int));
        }
        Apply();
        Theme.Changed += Apply;
    }
}
