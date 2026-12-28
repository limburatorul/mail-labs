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
    /// <summary>The desktop's animations and the app's own Animations setting (<see cref="Use"/>, at start and when changed).</summary>
    public static bool On { get; private set; } = Desktop.Animations;
    public static TimeSpan Fast => TimeSpan.FromMilliseconds(On ? 120 : 0);
    public static TimeSpan Base => TimeSpan.FromMilliseconds(On ? 200 : 0);
    public static void Use(bool animations) => On = animations && Desktop.Animations;

    /// <summary>Segmented controls (RadioButton.segment): the raised block comes sliding from where the segment chosen before stands.</summary>
    static Motion() => Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty.Changed.AddClassHandler<Avalonia.Controls.RadioButton>((b, e) =>
    {
        if (!On || !b.Classes.Contains("segment") || Avalonia.VisualTree.VisualExtensions.GetVisualParent(b) is not { } row) return;
        if (e.NewValue is not true) { left.AddOrUpdate(row, b); return; }
        // The group unchecks the other one before or after this: it is still checked, or the last that was left.
        var before = Avalonia.VisualTree.VisualExtensions.GetVisualChildren(row).OfType<Avalonia.Controls.RadioButton>().FirstOrDefault(r => r != b && r.IsChecked == true);
        if (before is null && !left.TryGetValue(row, out before) || before == b || !before.IsEffectivelyVisible || !b.IsArrangeValid
            || Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(b).OfType<Avalonia.Controls.Border>().FirstOrDefault(x => x.Name == "lift") is not { } lift) return;
        Avalonia.Rect from = before.Bounds, to = b.Bounds;
        static Avalonia.Animation.KeyFrame At(double cue, Avalonia.Thickness margin) => new() { Cue = new Avalonia.Animation.Cue(cue), Setters = { new Avalonia.Styling.Setter(Avalonia.Layout.Layoutable.MarginProperty, margin) } };
        // A margin, not a scale: the corners and the shadow keep their shape while the width changes.
        _ = new Avalonia.Animation.Animation
        {
            Duration = Base, Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
            Children = { At(0, new(from.Left - to.Left, from.Top - to.Top, to.Right - from.Right, to.Bottom - from.Bottom)), At(1, default) },
        }.RunAsync(lift);
    });
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Avalonia.Visual, Avalonia.Controls.RadioButton> left = [];

    /// <summary>Something that just appeared (a view, a folder's list, a settings page, opened subfolders) fades in while sliding into place.</summary>
    public static void Enter(Avalonia.Visual e, double dx = 0, double dy = 8)
    {
        if (!On) return;
        static Avalonia.Animation.KeyFrame At(double cue, double opacity, double x, double y) => new()
        {
            Cue = new Avalonia.Animation.Cue(cue),
            Setters =
            {
                new Avalonia.Styling.Setter(Avalonia.Visual.OpacityProperty, opacity),
// not RenderTransform itself: Avalonia has no animator for it, and RunAsync throws
                new Avalonia.Styling.Setter(Avalonia.Media.TranslateTransform.XProperty, x),
                new Avalonia.Styling.Setter(Avalonia.Media.TranslateTransform.YProperty, y),
            },
        };
        _ = new Avalonia.Animation.Animation { Duration = Base, Easing = new Avalonia.Animation.Easings.CubicEaseOut(), Children = { At(0, 0, dx, dy), At(1, 1, 0, 0) } }.RunAsync(e);
    }
}

/// <summary>
/// A placeholder in the shape of what is loading (docs/design.md, Skeletons): soft capsules in the Hairline tone that
/// pulse gently, still when the desktop turns animations off. Made visible when a wait starts, it shows itself only
/// after 150 ms, so a fast load never flickers; <see cref="Hide"/> cross-fades it to the content. Screen readers hear
/// "Loading…"; it never takes focus or clicks.
/// </summary>
public sealed class Skeleton : Avalonia.Controls.Decorator
{
    public enum Shape { List, Page, Folders }
    public Shape Kind { get; set; }
    /// <summary>The wait passed 150 ms and the placeholder shows (the reader then puts the same skeleton on its page, as nothing can be drawn over a web view).</summary>
    public event Action? Appeared;

    readonly Avalonia.Threading.DispatcherTimer wait = new() { Interval = TimeSpan.FromMilliseconds(150) };
    CancellationTokenSource? pulse;
    bool appeared, leaving;

    public Skeleton()
    {
        Focusable = false;
        IsHitTestVisible = false;
        IsVisible = false;
        Opacity = 0;
        Avalonia.Automation.AutomationProperties.SetName(this, T("Loading…"));
        Avalonia.Automation.AutomationProperties.SetLiveSetting(this, Avalonia.Automation.AutomationLiveSetting.Polite);
        Avalonia.Automation.AutomationProperties.SetControlTypeOverride(this, Avalonia.Automation.Peers.AutomationControlType.ProgressBar);
        Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = Motion.Fast, Easing = new Avalonia.Animation.Easings.CubicEaseOut() }];
        wait.Tick += (_, _) => { wait.Stop(); Appear(); };
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Child = Build();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        pulse?.Cancel();
        appeared = leaving = false;
        Opacity = 0;
        if (IsVisible) wait.Start(); else wait.Stop();
    }

    /// <summary>A wait starts: shown after 150 ms unless <see cref="Hide"/> comes first.</summary>
    public void Show()
    {
        if (leaving) { leaving = false; Opacity = 1; }   // back before it was gone
        IsVisible = true;
    }

    /// <summary>The content is here: the placeholder fades out as <paramref name="content"/> fades in; at once with animations off.</summary>
    public void Hide(Control? content = null)
    {
        if (!IsVisible || leaving) return;
        if (!appeared || Motion.Fast == TimeSpan.Zero) { IsVisible = false; return; }
        leaving = true;
        Opacity = 0;
        Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (leaving) IsVisible = false; }, Motion.Fast);
        if (content is not null) _ = Fade(0, 1, Motion.Base, 1).RunAsync(content);
    }

    static Avalonia.Animation.Animation Fade(double from, double to, TimeSpan length, int times) => new()
    {
        Duration = length,
        IterationCount = times == 0 ? Avalonia.Animation.IterationCount.Infinite : new Avalonia.Animation.IterationCount((ulong)times),
        PlaybackDirection = times == 0 ? Avalonia.Animation.PlaybackDirection.Alternate : Avalonia.Animation.PlaybackDirection.Normal,
        Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
        Children =
        {
            new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(0), Setters = { new Avalonia.Styling.Setter(OpacityProperty, from) } },
            new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(1), Setters = { new Avalonia.Styling.Setter(OpacityProperty, to) } },
        },
    };

    void Appear()
    {
        appeared = true;
        Opacity = 1;
        if (Motion.Fast != TimeSpan.Zero && Child is { } bars)
        {
            pulse = new CancellationTokenSource();
            _ = Fade(1, 0.55, TimeSpan.FromMilliseconds(900), 0).RunAsync(bars, pulse.Token);
        }
        Appeared?.Invoke();
    }

    // ---------- the shapes ----------

    /// <summary>A bar <paramref name="part"/> of the width it is given, rounded as a capsule.</summary>
    Control Bar(double part, double height, Thickness margin)
    {
        var g = new Grid { Margin = margin, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        g.ColumnDefinitions.Add(new ColumnDefinition(part, GridUnitType.Star));
        g.ColumnDefinitions.Add(new ColumnDefinition(1 - part, GridUnitType.Star));
        var pill = Pill(height);
        pill.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        g.Children.Add(pill);
        return g;
    }

    Border Pill(double height, double width = double.NaN)
    {
        var b = new Border { Height = height, Width = width, CornerRadius = new CornerRadius(height / 2), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        // The reader's page is white in every theme: its lines take the light tone, the rest follow the theme.
        if (Kind == Shape.Page) b.Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0x17, 0, 0, 0));
        else b.Bind(Border.BackgroundProperty, b.GetResourceObservable("Hairline"));
        return b;
    }

    Control Build()
    {
        var stack = new StackPanel();
        switch (Kind)
        {
            case Shape.List:   // rows as the message list draws them: sender and time, subject, preview
                double[] sender = [0.42, 0.3, 0.5, 0.36, 0.46, 0.28, 0.4, 0.34, 0.48], subject = [0.78, 0.62, 0.7, 0.84, 0.58, 0.74, 0.66, 0.8, 0.6];
                for (int i = 0; i < sender.Length; i++)
                {
                    var row = new Grid { Margin = new Thickness(26, 11, 12, 11), RowDefinitions = new RowDefinitions("19,19,17") };
                    row.Children.Add(Bar(sender[i], 10, new Thickness(0, 0, 56, 0)));
                    var time = Pill(8, 34);
                    time.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
                    row.Children.Add(time);
                    var s = Bar(subject[i], 9, new Thickness(0)); Grid.SetRow(s, 1); row.Children.Add(s);
                    var p = Bar(0.92, 8, new Thickness(0)); Grid.SetRow(p, 2); row.Children.Add(p);
                    stack.Children.Add(row);
                }
                break;
            case Shape.Page:   // a few paragraphs of text, at the page's margins and line height
                stack.Margin = new Thickness(28, 26, 28, 0);
                foreach (var w in new[] { 0.34, 0, 0.96, 1, 0.9, 0.62, 0, 0.98, 0.86, 0.44 })
                    stack.Children.Add(w == 0 ? new Control { Height = 14 } : Bar(w, 10, new Thickness(0, 6, 0, 6)));
                break;
            case Shape.Folders:   // the folders an account is about to list: icon and name
                stack.Margin = new Thickness(18, 4, 0, 2);
                foreach (var w in new[] { 0.5, 0.38, 0.44, 0.32 })
                {
                    var row = new DockPanel { Height = 27 };
                    var dot = Pill(14, 14);
                    dot.Margin = new Thickness(0, 0, 10, 0);
                    dot.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
                    row.Children.Add(dot);
                    row.Children.Add(Bar(w, 9, new Thickness(0)));
                    stack.Children.Add(row);
                }
                break;
        }
        return stack;
    }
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
            // A message an AI client (mail-labs --mcp) wants to send: shown in full, sent only on the user's yes.
            Automation.ConfirmSend = text => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!window.IsVisible) window.ShowFromTray();
                return Dialogs.ShowText(window, T("An AI client wants to send this message"), text, T("Send"));
            });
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
