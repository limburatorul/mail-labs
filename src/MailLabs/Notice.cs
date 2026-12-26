using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>What a notice says. A click on it does OnOpen.</summary>
record NoticeContent(string Title, string Body, Action OnOpen, string Glyph = "\uE946", string Brush = "Accent", bool Stay = false, string? Key = null);

/// <summary>
/// The app's own notification (the same as WP Labs'), in place of Windows' balloon (as Launchpad's): a card above the taskbar that never takes
/// the focus, waits while a full-screen game or a presentation runs, stays while the pointer is on it and leaves after
/// 20 seconds. One with Stay (what must not be missed) is there until it is closed or opened; one with a Key takes the
/// place of the notice that had the same one. Never more of them than fit on the screen: the rest wait their turn.
/// </summary>
sealed class Notice : Window
{
    static readonly List<Notice> Open = [];
    static readonly List<NoticeContent> Waiting = [];
    const double Tallest = 280;   // title and body are capped, so no card is taller
    static DispatcherTimer? retry;

    public static void Post(NoticeContent content)
    {
        if (Waiting.Any(c => c.Title == content.Title && c.Body == content.Body) || Open.Any(n => n.content.Title == content.Title && n.content.Body == content.Body)) return;
        if (content.Key is { } key) Withdraw(key);
        Waiting.Add(content);
        Pump();
    }

    public static void Withdraw(string key)
    {
        Waiting.RemoveAll(c => c.Key == key);
        foreach (var old in Open.Where(n => n.content.Key == key).ToList()) old.Close();
    }

    public static void CloseAll()
    {
        Waiting.Clear();
        foreach (var notice in Open.ToList()) notice.Close();
    }

    static void Pump()
    {
        while (Waiting.Count > 0 && (Open.Count == 0 || Stacked + Tallest <= Room) && CanInterrupt())
        {
            var next = Waiting[0];
            Waiting.RemoveAt(0);
            new Notice(next).Appear();
        }
        if (Waiting.Count == 0 || retry is not null) return;
        retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        retry.Tick += (_, _) => { retry!.Stop(); retry = null; Pump(); };
        retry.Start();
    }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint window, [Out] int[] rect);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint nearest);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(nint monitor, [In, Out] int[] info);

    /// <summary>Not during a full-screen app, a presentation or quiet hours. Windows also says "busy" (2) with nothing full
    /// screen (26.12.2026: with only the desktop covering it), and then a notice would never come: that one
    /// counts only while the window in front covers its screen.</summary>
    internal static bool CanInterrupt()
    {
        if (SHQueryUserNotificationState(out int state) != 0 || state == 5) return true;
        if (state is not (2 or 7)) return false;
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out uint owner);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        int[] window = new int[4], screen = new int[10];
        screen[0] = 40;   // MONITORINFO: its size, the screen, the work area, flags
        return owner == shell || IsZoomed(front) || !GetWindowRect(front, window) || !GetMonitorInfo(MonitorFromWindow(front, 2), screen)
            || window[0] > screen[1] || window[1] > screen[2] || window[2] < screen[3] || window[3] < screen[4];
    }

    readonly NoticeContent content;
    readonly DispatcherTimer life = new() { Interval = TimeSpan.FromSeconds(20) };
    readonly TextBlock title;
    bool moved;   // dragged by the user: it stays where it was put

    internal Notice(NoticeContent content)
    {
        this.content = content;
        Title = content.Title;   // never drawn: the name a screen reader finds the window by
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 400;
        FontFamily = Res<FontFamily>("UiFont");
        FontSize = 13;

        var text = new StackPanel();
        var top = new DockPanel();
        var close = new Button { Style = Res<Style>("IconButton"), Content = "\uE711", ToolTip = T("Close"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, -4, -6, 0) };
        AutomationProperties.SetName(close, T("Close"));
        close.Click += (_, _) => Leave();
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        title = new TextBlock { Text = content.Title, Style = Res<Style>("SectionTitle"), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 66 };
        top.Children.Add(title);
        text.Children.Add(top);
        if (content.Body != "")
            text.Children.Add(new TextBlock { Text = content.Body, Foreground = Res<Brush>("Text1"), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 90, Margin = new Thickness(0, 4, 0, 0) });
        var line = new DockPanel();
        var icon = new TextBlock { Text = content.Glyph, Style = Res<Style>("Icon"), FontSize = 18, Foreground = Res<Brush>(content.Brush), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        line.Children.Add(icon);
        line.Children.Add(text);

        var card = new ContentControl { Style = Res<Style>("Card"), Background = Res<Brush>("GlassStrong"), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(20), Content = line, Cursor = Cursors.Hand };
        Movable(this, card, () => moved = true);
        card.MouseLeftButtonUp += (_, _) => { Leave(); content.OnOpen(); };   // the close button handles its own clicks
        Content = card;

        life.Tick += (_, _) => { if (!content.Stay && !IsMouseOver && !IsMouseCaptureWithin) Leave(); };
        MouseLeave += (_, _) => { life.Stop(); life.Start(); };
        Closed += (_, _) => { life.Stop(); Open.Remove(this); Place(); Pump(); };
        SourceInitialized += (_, _) =>
        {
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: never steals the focus, stays out of Alt+Tab
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x80);
        };
    }

    internal void Appear()
    {
        Open.Add(this);
        Left = -10000;
        Top = -10000;
        Show();
        Place();
        if (SystemParameters.ClientAreaAnimation) BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        // a notice never takes the focus, so it has to say itself to a screen reader
        UIElementAutomationPeer.CreatePeerForElement(title)?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.All, $"{content.Title}. {content.Body}", "notice");
        life.Start();
    }

    static double Stacked => Open.Sum(n => n.ActualHeight - 28);   // each card's margin overlaps the next
    static double Room => (Dialogs.NewMailTop + 8 ?? SystemParameters.WorkArea.Bottom + 8) - SystemParameters.WorkArea.Top;

    /// <summary>Our floating cards are dragged by any empty spot, never off the screen they are on; a drag is not a click.</summary>
    internal static void Movable(Window window, FrameworkElement card, Action? moved = null)
    {
        Point from = default;
        bool dragged = false;
        card.MouseLeftButtonDown += (_, e) => { from = e.GetPosition(window); dragged = false; card.CaptureMouse(); };
        card.MouseMove += (_, e) =>
        {
            if (!card.IsMouseCaptured) return;
            var by = e.GetPosition(window) - from;
            if (!dragged && by.Length < 4) return;
            dragged = true;
            moved?.Invoke();
            Move(window, card.Margin, by);
        };
        card.MouseLeftButtonUp += (_, e) => { if (!card.IsMouseCaptured) return; card.ReleaseMouseCapture(); e.Handled = dragged; };
    }

    /// <summary>Moves a card's window, keeping the card (not its shadow's room) inside the screen's work area.</summary>
    internal static void Move(Window window, Thickness room, Vector by)
    {
        int[] screen = new int[10];
        screen[0] = 40;
        if (PresentationSource.FromVisual(window)?.CompositionTarget is not { } target
            || !GetMonitorInfo(MonitorFromWindow(new WindowInteropHelper(window).Handle, 2), screen)) return;
        var from = target.TransformFromDevice;
        var area = new Rect(from.Transform(new Point(screen[5], screen[6])), from.Transform(new Point(screen[7], screen[8])));
        window.Left = Math.Max(area.Left - room.Left, Math.Min(window.Left + by.X, area.Right + room.Right - window.ActualWidth));
        window.Top = Math.Max(area.Top - room.Top, Math.Min(window.Top + by.Y, area.Bottom + room.Bottom - window.ActualHeight));
    }

    /// <summary>Bottom right above the taskbar, the newest lowest.</summary>
    internal static void Place()
    {
        var area = SystemParameters.WorkArea;   // the card's margin is the gap to the edges
        // above the new-mail card, unless that would push the stack off the top (the card leaves by itself)
        double bottom = Dialogs.NewMailTop is { } card && Stacked <= card + 8 - area.Top ? card + 8 : area.Bottom + 8;
        for (int i = Open.Count - 1; i >= 0; i--)
        {
            var n = Open[i];
            if (n.moved) continue;
            n.Left = area.Right - n.ActualWidth + 8;
            n.Top = bottom - n.ActualHeight;
            bottom = n.Top + 28;
        }
    }

    void Leave() => Close();

    static R Res<R>(string key) => (R)Application.Current.Resources[key];

    [DllImport("user32.dll")] static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(nint hwnd, int index, int value);
}
