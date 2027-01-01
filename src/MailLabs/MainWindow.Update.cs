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

    void Window_SourceInitialized(object? sender, EventArgs e) => Glass(this);

    /// <summary>The window's own title bar, and on Windows 11 the backdrop behind its GroundGlass. The compose and settings windows use it too.</summary>
    internal static void Glass(Window w)
    {
        Chrome(w);
        if (!Theme.Mica) return;
        var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(w);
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
        w.Closed += (_, _) => Theme.Changed -= Apply;   // or every closed window stays alive
    }

    record struct ThemeOptions(uint Flags, uint Mask);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll")] static extern int SetWindowThemeAttribute(IntPtr hwnd, int attribute, ref ThemeOptions options, uint size);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    /// <summary>
    /// The title bar, drawn by the window itself over its own ground, so that bar and window are one colour: the bar Windows
    /// draws shows the backdrop alone (or Windows' own grey), not the theme's ground. Icon, title, and the buttons a window
    /// of its kind has. Called from SourceInitialized, before the first frame. (As Backup Labs does.)
    /// </summary>
    // ponytail: the pointer over Maximize doesn't open Windows 11's snap layouts (Win+Z does), and Alt+Space opens no menu; that takes answering WM_NCHITTEST.
    internal static void Chrome(Window w)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        // The frame reaches over the whole window, and Windows draws its own buttons in it, faintly, behind these. The theme
        // attribute stops that in a normal window; maximized, only a window without the system-menu style is spared.
        SetWindowLong(h, -16 /* GWL_STYLE */, GetWindowLong(h, -16) & ~0x00080000 /* WS_SYSMENU */);
        var bare = new ThemeOptions(1 | 2 | 4, 1 | 2 | 4);   // NODRAWCAPTION | NODRAWICON | NOSYSMENU
        SetWindowThemeAttribute(h, 1 /* WTA_NONCLIENT */, ref bare, 8);
        bool sized = w.ResizeMode != ResizeMode.NoResize;
        System.Windows.Shell.WindowChrome.SetWindowChrome(w, new()
        {
            CaptionHeight = 32, GlassFrameThickness = new Thickness(-1), UseAeroCaptionButtons = false,
            ResizeBorderThickness = sized ? SystemParameters.WindowResizeBorderThickness : default,
        });
        w.Template = (System.Windows.Controls.ControlTemplate)Application.Current.FindResource("Chromed");
        w.ApplyTemplate();
        var all = (System.Windows.Controls.Grid)w.Template.FindName("All", w);
        var bar = (System.Windows.Controls.DockPanel)w.Template.FindName("Bar", w);
        var faded = new List<UIElement>();   // what a window that isn't the active one shows paler, as Windows does

        System.Windows.Controls.Button Cap(string glyph, string name, Action act, string style = "Caption")
        {
            var b = new System.Windows.Controls.Button { Content = glyph, Style = (Style)Application.Current.FindResource(style), ToolTip = name };
            System.Windows.Automation.AutomationProperties.SetName(b, name);
            b.Click += (_, _) => act();
            System.Windows.Controls.DockPanel.SetDock(b, System.Windows.Controls.Dock.Right);
            bar.Children.Add(b);
            faded.Add(b);
            return b;
        }
        Cap("\uE8BB", T("Close"), w.Close, "CaptionClose");
        if (sized)
        {
            var max = Cap("\uE922", T("Maximize"), () => w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            void State()
            {
                bool full = w.WindowState == WindowState.Maximized;
                // maximized, Windows pushes the window's frame past the screen's edges: its resize border and 4 more
                var b = SystemParameters.WindowResizeBorderThickness;
                all.Margin = full ? new Thickness(b.Left + 4, b.Top + 4, b.Right + 4, b.Bottom + 4) : default;
                max.Content = full ? "\uE923" : "\uE922";
                max.ToolTip = full ? T("Restore down") : T("Maximize");
                System.Windows.Automation.AutomationProperties.SetName(max, (string)max.ToolTip);
            }
            w.StateChanged += (_, _) => State();
            State();
            Cap("\uE921", T("Minimize"), () => w.WindowState = WindowState.Minimized);
        }
        var mark = new System.Windows.Controls.Image { Source = w.Icon, Width = 16, Height = 16, Margin = new Thickness(12, 0, 8, 0) };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(mark, System.Windows.Media.BitmapScalingMode.HighQuality);
        bar.Children.Add(mark);
        var title = new System.Windows.Controls.TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetBinding(System.Windows.Controls.TextBlock.TextProperty, new System.Windows.Data.Binding("Title") { Source = w });
        bar.Children.Add(title);
        faded.Add(title);
        void Active() { foreach (var e in faded) e.Opacity = w.IsActive ? 1 : 0.5; }
        w.Activated += (_, _) => Active();
        w.Deactivated += (_, _) => Active();
    }
}
