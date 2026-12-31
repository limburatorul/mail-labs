using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace MailLabs;

/// <summary>
/// Transition lengths (docs/design.md): short, eased out; zero when Windows' "Animation effects" is off. Read once, as
/// <c>{x:Static local:Motion.Fast}</c> in XAML and from code, so every animation in the app follows the same setting.
/// </summary>
public static class Motion
{
    /// <summary>Windows' "Animation effects" and the app's own Animations setting (<see cref="Use"/>, at start and when changed).</summary>
    public static bool On { get; private set; } = SystemParameters.ClientAreaAnimation;
    public static Duration Fast => new(TimeSpan.FromMilliseconds(On ? 120 : 0));
    public static Duration Base => new(TimeSpan.FromMilliseconds(On ? 200 : 0));
    public static void Use(bool animations) => On = animations && SystemParameters.ClientAreaAnimation;

    static readonly System.Windows.Media.Animation.CubicEase Out = new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };

    /// <summary>On the raised block of a segmented control (Segment, Settings' tabs), one per segment and shown on the
    /// chosen one: it comes sliding from where the segment chosen before it stands.</summary>
    public static readonly DependencyProperty SlidesProperty = DependencyProperty.RegisterAttached("Slides", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, _) =>
        ((FrameworkElement)d).IsVisibleChanged += (o, e) => { if ((bool)e.NewValue) Slide((FrameworkElement)o); }));
    public static void SetSlides(DependencyObject d, bool on) => d.SetValue(SlidesProperty, on);
    public static bool GetSlides(DependencyObject d) => (bool)d.GetValue(SlidesProperty);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, FrameworkElement> chosen = [];
    static void Slide(FrameworkElement lift)
    {
        if (lift.TemplatedParent is not FrameworkElement now || System.Windows.Media.VisualTreeHelper.GetParent(now) is not UIElement row) return;
        bool moved = chosen.TryGetValue(row, out var before) && before != now && before.IsVisible && now.IsArrangeValid;
        chosen.AddOrUpdate(row, now);
        if (!On || !moved) return;
        Rect from = new(before!.TranslatePoint(default, row), before.RenderSize), to = new(now.TranslatePoint(default, row), now.RenderSize);
        // A margin, not a scale: the corners and the shadow keep their shape while the width changes.
        var start = new Thickness(from.Left - to.Left, from.Top - to.Top, to.Right - from.Right, to.Bottom - from.Bottom);
        System.Windows.Media.Animation.ThicknessAnimation Move(Duration length) => new(start, length.TimeSpan == TimeSpan.Zero ? start : default, length) { EasingFunction = Out };
        lift.BeginAnimation(FrameworkElement.MarginProperty, Move(TimeSpan.Zero));
        AfterLayout(lift, () => lift.BeginAnimation(FrameworkElement.MarginProperty, Move(Base)));
    }

    /// <summary>A tree's subfolders opening or closing: they grow from their row or shrink into it. Closing keeps them shown
    /// (a local value, above the template's trigger that hides them) until they have shrunk.</summary>
    public static void Fold(FrameworkElement kids, bool open)
    {
        if (!On) return;
        var scale = kids.LayoutTransform as System.Windows.Media.ScaleTransform ?? new System.Windows.Media.ScaleTransform();
        kids.LayoutTransform = scale;
        var grow = new System.Windows.Media.Animation.DoubleAnimation(open ? 0 : 1, open ? 1 : 0, Base) { EasingFunction = Out };
        if (open) kids.ClearValue(UIElement.VisibilityProperty);
        else
        {
            kids.Visibility = Visibility.Visible;
            grow.Completed += (_, _) =>
            {
                if (kids.TemplatedParent is System.Windows.Controls.TreeViewItem { IsExpanded: true }) return;   // opened again meanwhile
                kids.ClearValue(UIElement.VisibilityProperty);
                scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
            };
        }
        var fade = new System.Windows.Media.Animation.DoubleAnimation(open ? 0 : 1, open ? 1 : 0, Base) { EasingFunction = Out, FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop };
        Hold(scale, System.Windows.Media.ScaleTransform.ScaleYProperty, open ? 0 : 1);
        AfterLayout(kids, () => { scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, grow); kids.BeginAnimation(UIElement.OpacityProperty, fade); });
    }

    /// <summary>Held at the first frame's value meanwhile; started once the layout that came with the change (a view built
    /// for the first time, a list read again) is done, or its first part would be spent before anything is drawn.</summary>
    static void Hold(System.Windows.Media.Animation.IAnimatable a, DependencyProperty p, double value) =>
        a.BeginAnimation(p, new System.Windows.Media.Animation.DoubleAnimation(value, value, TimeSpan.Zero));
    static void AfterLayout(UIElement e, Action start)
    {
        // At the next frame: begun from an idle window, WPF's clock still says the last frame's time and the animation was over at once.
        EventHandler? frame = null;
        frame = (_, _) => { System.Windows.Media.CompositionTarget.Rendering -= frame; start(); };
        System.Windows.Media.CompositionTarget.Rendering += frame;
    }

    /// <summary>Something that just appeared (a view, a folder's list, a settings page) fades in while sliding <paramref name="dy"/> px into place.
    /// On the render thread: the rows being built meanwhile don't stutter it.</summary>
    public static void Enter(UIElement e, double dx = 0, double dy = 8)
    {
        if (!On) return;
        var move = new System.Windows.Media.TranslateTransform(dx, dy);
        e.RenderTransform = move;
        Hold(e, UIElement.OpacityProperty, 0);
        AfterLayout(e, () =>
        {
            e.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Base) { EasingFunction = Out });
            move.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(dx, 0, Base) { EasingFunction = Out });
            move.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(dy, 0, Base) { EasingFunction = Out });
        });
    }
}

/// <summary>
/// A placeholder in the shape of what is loading (docs/design.md, Skeletons): soft rounded bars in the Hairline tone with a
/// slow shimmer, none when Windows' animations are off. Made visible when a wait starts, it shows itself only after
/// 150 ms, so a fast load never flickers; <see cref="Hide"/> cross-fades it to the content. Screen readers hear
/// "Loading…" once it shows; it never takes focus or clicks.
/// </summary>
public sealed class Skeleton : System.Windows.Controls.Decorator
{
    public enum Shape { List, Page, Folders }
    public Shape Kind { get; set; }
    /// <summary>The wait passed 150 ms and the placeholder shows (the reader then puts the same skeleton on its page, as nothing can be drawn over a web view).</summary>
    public event Action? Appeared;

    readonly System.Windows.Threading.DispatcherTimer wait = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly System.Windows.Media.LinearGradientBrush shine = new() { StartPoint = new(0, 0), EndPoint = new(1, 0.2) };
    bool appeared, leaving;
    static readonly System.Windows.Media.Animation.CubicEase Out = new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };

    public Skeleton()
    {
        Focusable = false;
        IsHitTestVisible = false;
        System.Windows.Automation.AutomationProperties.SetName(this, Strings.T("Loading…"));
        System.Windows.Automation.AutomationProperties.SetLiveSetting(this, System.Windows.Automation.AutomationLiveSetting.Polite);
        // The shimmer: a lighter band drifting across, as an opacity mask so the bars keep their tone between.
        shine.GradientStops.Add(new(System.Windows.Media.Colors.Black, 0.3));
        shine.GradientStops.Add(new(System.Windows.Media.Color.FromArgb(115, 0, 0, 0), 0.5));
        shine.GradientStops.Add(new(System.Windows.Media.Colors.Black, 0.7));
        shine.RelativeTransform = new System.Windows.Media.TranslateTransform();
        wait.Tick += (_, _) => { wait.Stop(); Appear(); };
        IsVisibleChanged += (_, _) =>
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            appeared = leaving = false;
            shine.RelativeTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, null);
            if (IsVisible) wait.Start(); else wait.Stop();
        };
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        Child = Build();
    }

    /// <summary>A wait starts: shown after 150 ms unless <see cref="Hide"/> comes first.</summary>
    public void Show()
    {
        if (leaving) { BeginAnimation(OpacityProperty, null); Opacity = 1; leaving = false; }   // back before it was gone
        Visibility = Visibility.Visible;
    }

    /// <summary>The content is here: the placeholder fades out as <paramref name="content"/> fades in; at once with animations off.</summary>
    public void Hide(UIElement? content = null)
    {
        if (Visibility != Visibility.Visible || leaving) return;
        if (!appeared || Motion.Base.TimeSpan == TimeSpan.Zero) { Visibility = Visibility.Collapsed; return; }
        leaving = true;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, Motion.Base) { EasingFunction = Out };
        fade.Completed += (_, _) => { if (leaving) Visibility = Visibility.Collapsed; };
        BeginAnimation(OpacityProperty, fade);
        content?.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Motion.Base) { EasingFunction = Out });
    }

    void Appear()
    {
        appeared = true;
        if (Motion.Fast.TimeSpan == TimeSpan.Zero) { Opacity = 1; OpacityMask = null; }
        else
        {
            BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Motion.Fast) { EasingFunction = Out });
            OpacityMask = shine;
            shine.RelativeTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
                new System.Windows.Media.Animation.DoubleAnimation(-1, 1, TimeSpan.FromMilliseconds(1600)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }
        Appeared?.Invoke();
        (System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(this))?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(Skeleton owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
    {
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() => System.Windows.Automation.Peers.AutomationControlType.ProgressBar;
        protected override string GetClassNameCore() => nameof(Skeleton);
        protected override bool IsKeyboardFocusableCore() => false;
    }

    // ---------- the shapes ----------

    /// <summary>A bar <paramref name="part"/> of the width it is given, rounded as a capsule.</summary>
    FrameworkElement Bar(double part, double height, Thickness margin)
    {
        var g = new System.Windows.Controls.Grid { Margin = margin, VerticalAlignment = VerticalAlignment.Center };
        g.ColumnDefinitions.Add(new() { Width = new GridLength(part, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new GridLength(1 - part, GridUnitType.Star) });
        var pill = Pill(height);
        pill.HorizontalAlignment = HorizontalAlignment.Stretch;
        g.Children.Add(pill);
        return g;
    }

    System.Windows.Controls.Border Pill(double height, double width = double.NaN)
    {
        var b = new System.Windows.Controls.Border { Height = height, Width = width, CornerRadius = new CornerRadius(height / 2), HorizontalAlignment = HorizontalAlignment.Left };
        // The reader's page is white in every theme: its lines take the light tone, the rest follow the theme.
        if (Kind == Shape.Page) b.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x17, 0, 0, 0));
        else b.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Hairline");
        return b;
    }

    FrameworkElement Build()
    {
        var stack = new System.Windows.Controls.StackPanel();
        switch (Kind)
        {
            case Shape.List:   // rows as the message list draws them: sender and time, subject, preview
                double[] sender = [0.42, 0.3, 0.5, 0.36, 0.46, 0.28, 0.4, 0.34, 0.48], subject = [0.78, 0.62, 0.7, 0.84, 0.58, 0.74, 0.66, 0.8, 0.6];
                for (int i = 0; i < sender.Length; i++)
                {
                    var row = new System.Windows.Controls.Grid { Margin = new Thickness(26, 11, 12, 11) };
                    for (int r = 0; r < 3; r++) row.RowDefinitions.Add(new() { Height = new GridLength(r == 2 ? 17 : 19) });
                    row.Children.Add(Bar(sender[i], 10, new Thickness(0, 0, 56, 0)));
                    var time = Pill(8, 34);
                    time.HorizontalAlignment = HorizontalAlignment.Right;
                    row.Children.Add(time);
                    var s = Bar(subject[i], 9, new Thickness(0)); System.Windows.Controls.Grid.SetRow(s, 1); row.Children.Add(s);
                    var p = Bar(0.92, 8, new Thickness(0)); System.Windows.Controls.Grid.SetRow(p, 2); row.Children.Add(p);
                    stack.Children.Add(row);
                }
                break;
            case Shape.Page:   // a few paragraphs of text, at the page's margins and line height
                stack.Margin = new Thickness(28, 26, 28, 0);
                double[] lines = [0.34, 0, 0.96, 1, 0.9, 0.62, 0, 0.98, 0.86, 0.44];
                foreach (var w in lines)
                    stack.Children.Add(w == 0 ? new FrameworkElement { Height = 14 } : Bar(w, 10, new Thickness(0, 6, 0, 6)));
                break;
            case Shape.Folders:   // the folders an account is about to list: icon and name
                stack.Margin = new Thickness(18, 4, 0, 2);
                foreach (var w in new[] { 0.5, 0.38, 0.44, 0.32 })
                {
                    var row = new System.Windows.Controls.DockPanel { Height = 27 };
                    var dot = Pill(14, 14); dot.Margin = new Thickness(0, 0, 10, 0); dot.VerticalAlignment = VerticalAlignment.Center;
                    row.Children.Add(dot);
                    row.Children.Add(Bar(w, 9, new Thickness(0)));
                    stack.Children.Add(row);
                }
                break;
        }
        return stack;
    }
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
        var mailto = e.Args.FirstOrDefault(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || a.StartsWith("webcal", StringComparison.OrdinalIgnoreCase));   // or a calendar to subscribe to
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
        Backup.FinishRestore();   // a restored database and keys first
        Store.Init();
        var settings = Settings.Load();
        Motion.Use(settings.Animations);   // before any window: XAML reads the lengths once
        Automation.ImportPortableAtStart(settings);   // the passwords a restored backup brought, before anything connects
        Family.Start(settings);                       // the card and the names the other Protagonist Labs apps read
        Strings.Use(settings.Language);   // before any window: they read their words once
        Strings.UseCulture();             // a chosen language shows its own dates and times
        // The text's language, or Chinese is drawn with Japanese glyph shapes on a Windows that isn't Chinese.
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(Strings.TextLanguage)));
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent, new RoutedEventHandler(BesideItsItem));
        Theme.Use(settings);
        Theme.Apply(settings.Theme);   // before any window: they take their colours from it
        // Part of Windows 11 and of current Windows 10, but a stripped-down system lacks it, and without it no message can be shown.
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException)
        {
            if (Dialogs.Ask(null, Strings.T("Mail Labs needs Microsoft Edge WebView2, which isn't on this PC. Press OK to download it from Microsoft, then start Mail Labs again."), [Strings.T("OK"), Strings.T("Cancel")]) == 0)
                Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
            Shutdown();
            return;
        }
        var window = new MainWindow(settings);
        MainWindow = window;
        show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        showWait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            window.ShowFromTray();
            var f = System.IO.Path.Combine(Settings.Folder, "mailto.txt");
            if (System.IO.File.Exists(f)) { window.OpenLinkArg(System.IO.File.ReadAllText(f)); System.IO.File.Delete(f); }
        }), null, Timeout.Infinite, false);
        // Asked by the reader (opening encrypted mail) and by the outbox (signing): always on this thread, over whatever window is in front.
        Pgp.Shared.AskPassphrase = (key, wrong) => Dispatcher.InvokeAsync(() =>
            Dialogs.Passphrase(Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? (window.IsVisible ? window : null), key, wrong)).Task;
        if (!tray || mailto is not null) window.Show();
        Mailer.Start(settings);
        DavSync.Start(settings);
        Automation.Quit = () => Dispatcher.BeginInvoke(window.Exit);
        // A message an AI client (mail-labs --mcp) wants to send: shown in full, sent only on the user's yes.
        Automation.ConfirmSend = text => Dispatcher.InvokeAsync(() =>
        {
            window.ShowFromTray();
            return Dialogs.ShowText(window, Strings.T("An AI client wants to send this message"), text, Strings.T("Send"));
        }).Task;
        Automation.Serve();
        if (mailto is not null) window.OpenLinkArg(mailto);
    }

    /// <summary>
    /// Every submenu opens right beside the item it belongs to, its first row level with that item, moved up only as far
    /// as it must to stay on the item's screen, and no taller than the screen (it scrolls). Left to itself, one near the
    /// bottom of the screen ended above its item, and a long one was put away from it: both closed on the way to them.
    /// </summary>
    static void BesideItsItem(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || e.OriginalSource != item || item.Template?.FindName("PART_Popup", item) is not Popup { Child: FrameworkElement inside } popup) return;
        // In screen pixels, like everything below.
        (Point At, System.Drawing.Rectangle Screen) Place()
        {
            var at = item.PointToScreen(new Point(0, 0));
            return (at, System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)at.X, (int)at.Y)).WorkingArea);
        }
        inside.MaxHeight = Place().Screen.Height / (PresentationSource.FromVisual(item)?.CompositionTarget.TransformToDevice.M22 ?? 1);
        if (popup.Placement == PlacementMode.Custom) return;   // opened before
        popup.CustomPopupPlacementCallback = (size, target, _) =>
        {
            var (at, screen) = Place();
            // The popup is larger than what it shows by its shadow on each side: that much is laid over the item, so the two touch.
            var shadow = popup.Tag is double known ? known : 0;
            double y = Math.Max(screen.Top - at.Y, Math.Min(0, screen.Bottom - at.Y - size.Height));
            bool room = at.X + target.Width + size.Width <= screen.Right;
            return [new(new Point(room ? target.Width - shadow : shadow - size.Width, y), PopupPrimaryAxis.Vertical)];
        };
        popup.PlacementTarget = item;   // not the part of it the theme names
        popup.Placement = PlacementMode.Custom;
        // Once it is drawn, the shadow's width is known: the popup is put again.
        item.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!inside.IsVisible || Enumerable.Range(0, item.Items.Count).Select(item.ItemContainerGenerator.ContainerFromIndex).OfType<FrameworkElement>().FirstOrDefault(x => x.IsVisible) is not { } first) return;
            popup.Tag = Math.Max(0, first.PointToScreen(new Point(0, 0)).X - inside.PointToScreen(new Point(0, 0)).X);   // not its height: the menu is still sliding down
            popup.HorizontalOffset += 0.01;   // asks for the placement again
        });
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
