using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Media.Imaging;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Text.RegularExpressions;
using MimeKit;
using static MailLabs.Strings;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using Side = Avalonia.Controls.Dock;

namespace MailLabs;

/// <summary>
/// Mail Labs on a phone, laid out the way Outlook's app is: a folder's messages, a drawer (the account's picture,
/// top left) with every account down its edge and the chosen one's folders, a message, a new message. Back (the
/// arrow at the top, or the system's gesture) closes the drawer or goes to the page before.
/// </summary>
public class App : Avalonia.Application
{
    public static Settings S { get; private set; } = new();
    static ContentControl? root;
    static SplitView? drawer;
    static readonly Stack<(Control Page, Action? Redraw)> back = [];
    static Action? refresh;   // the page on screen, drawn again when its mail changes
    static string? accountId;   // the account and folder shown; the first account's inbox until another is chosen
    static long folderId;   // or one of the Tags views (Tags.IsView)
    static bool flagged;   // the account's flagged messages instead of a folder's
    static Func<bool>? unsearch;   // back, on the first page: out of a search, the flagged ones or a tag; false when in none
    static (string? Text, bool Error) note;   // what the last scan came to, until the next

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        ActualThemeVariantChanged += (_, _) => Paint();   // the phone went light or dark
    }

    // ---- the theme ----

    static PhoneTheme look = PhoneTheme.All[0];
    static bool Classic => look.Key == "";
    static bool Material => look.Key == "material";
    static bool Ios => look.Key == "ios";
    static bool Modern => !Classic && !Material && !Ios;   // one look in several colours
    static double RowHeight => Classic ? 52 : Material ? 56 : 46;   // of the drawer's rows

    /// <summary>A button's corners: as round as asked, but gently in the flat themes.</summary>
    static CornerRadius Corner(double round) => new(Classic || Material ? round : 10);

    /// <summary>The chosen theme in light or dark. The brushes below keep their identity and change colour, so what is on screen follows.</summary>
    void Paint()
    {
        look = PhoneTheme.All.FirstOrDefault(t => t.Key == S.PhoneTheme) ?? PhoneTheme.All[0];
        RequestedThemeVariant = S.Theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
        var c = ActualThemeVariant == ThemeVariant.Dark ? look.Dark : look.Light;
        foreach (var (brush, colour) in new[] { (Accent, c.Accent), (Grey, c.Muted), (Chosen, c.Chosen), (Ground, c.Ground), (Pane, c.Pane), (Ink, c.Text), (OnButton, c.OnButton), (Label, FolderLabel.Of(S)) })
            brush.Color = Color.Parse(colour);
        Floating.Color = ActualThemeVariant == ThemeVariant.Dark && Ios ? Pane.Color : Ground.Color;   // the glass of the bar at the bottom

        PaintBars();

        // The controls' own colours. One accent throughout, rather than whatever the phone's wallpaper gave the system.
        var button = Color.Parse(c.Button);
        Color Mix(Color to, double by) => Color.FromRgb((byte)(button.R + (to.R - button.R) * by), (byte)(button.G + (to.G - button.G) * by), (byte)(button.B + (to.B - button.B) * by));
        Resources["SystemAccentColor"] = button;
        if (Classic)
            foreach (var (key, shade) in new[] { ("Dark1", 0x115ea3), ("Dark2", 0x0f548c), ("Dark3", 0x0c3b5e), ("Light1", 0x2886de), ("Light2", 0x479ef5), ("Light3", 0x62abf5) })
                Resources["SystemAccentColor" + key] = Color.FromUInt32(0xff000000 | (uint)shade);
        else
            for (int i = 1; i <= 3; i++)
            {
                Resources[$"SystemAccentColorDark{i}"] = Mix(Colors.Black, i * 0.15);
                Resources[$"SystemAccentColorLight{i}"] = Mix(Colors.White, i * 0.15);
            }
        foreach (var (key, value) in new (string, object)[] { ("SystemBaseHighColor", Ink.Color), ("MenuFlyoutPresenterBackground", Pane),
                                                              ("OverlayCornerRadius", new CornerRadius(Material ? 16 : Ios ? 14 : 10)), ("ControlCornerRadius", new CornerRadius(Material ? 4 : 10)),
                                                              ("AccentButtonForeground", OnButton), ("AccentButtonForegroundPointerOver", OnButton), ("AccentButtonForegroundPressed", OnButton) })
            if (Classic) Resources.Remove(key); else Resources[key] = value;
    }

    /// <summary>The system's bars, top and bottom, see-through over the page, on every Android as Android 15 has them anyway.</summary>
    public static void PaintBars()
    {
        if (root is null || MainActivity.Current?.Window is not { } window) return;
        window.DecorView.SetBackgroundColor(new Android.Graphics.Color(Ground.Color.R, Ground.Color.G, Ground.Color.B));
        TopLevel.SetSystemBarColor(root, new SolidColorBrush(Colors.Transparent));
        if (TopLevel.GetTopLevel(root)?.InsetsManager is not { } insets) return;
        insets.DisplayEdgeToEdgePreference = true;
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) return;
        window.ClearFlags(Android.Views.WindowManagerFlags.TranslucentStatus | Android.Views.WindowManagerFlags.TranslucentNavigation);   // Avalonia's own way: a grey shade
        window.AddFlags(Android.Views.WindowManagerFlags.DrawsSystemBarBackgrounds);
        window.SetStatusBarColor(Android.Graphics.Color.Transparent);
        window.SetNavigationBarColor(Android.Graphics.Color.Transparent);
        if (OperatingSystem.IsAndroidVersionAtLeast(29)) window.NavigationBarContrastEnforced = false;
    }

    /// <summary>A look's page in small, drawn as the look draws it: its header, its rows, its bar and its new-message button.</summary>
    static Control Miniature(PhoneTheme t, bool dark)
    {
        var c = dark ? t.Dark : t.Light;
        static IBrush B(string s) => new SolidColorBrush(Color.Parse(s));
        static Border Bit(double w, double h, IBrush fill, double x, double y, double round = 2)
        {
            var b = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(round), Background = fill };
            Canvas.SetLeft(b, x);
            Canvas.SetTop(b, y);
            return b;
        }
        bool classic = t.Key == "", ios = t.Key == "ios", material = t.Key == "material";
        var page = new Canvas { Width = 88, Height = 128 };
        void Add(params Control[] bits) => page.Children.AddRange(bits);
        double y = ios ? 40 : 24;
        if (classic) Add(Bit(10, 10, B(c.Accent), 6, 6, 5), Bit(30, 5, B(c.Text), 20, 8));
        else if (ios) Add(Bit(40, 7, B(c.Text), 6, 14), Bit(76, 9, B(c.Pane), 6, 26, 4.5));
        else if (material) Add(Bit(76, 13, B(c.Chosen), 6, 5, 6.5));
        else Add(Bit(7, 7, B(c.Muted), 6, 8), Bit(64, 12, B(c.Chosen), 18, 5, 3));
        for (int i = 0; i < 4; i++, y += 20)
        {
            Add(Bit(12, 12, B(i % 2 == 0 ? c.Accent : c.Muted), 8, y + 2, 6), Bit(34, 4, B(c.Text), 25, y + 2), Bit(48, 3, B(c.Muted), 25, y + 9));
            if (classic || ios) Add(Bit(ios ? 63 : 88, 1, Line, ios ? 25 : 0, y + 17, 0));
        }
        if (classic) Add(Bit(38, 12, B(c.Button), 44, 110, 6));
        else if (ios) Add(new Border { Width = 60, Height = 16, CornerRadius = new CornerRadius(8), Background = B(dark ? c.Pane : c.Ground), BorderBrush = Line, BorderThickness = new Thickness(1), [Canvas.LeftProperty] = 5d, [Canvas.TopProperty] = 107d },
                          Bit(18, 12, B(c.Chosen), 7, 109, 6), Bit(16, 16, B(c.Chosen), 68, 107, 8));
        else Add(Bit(88, 18, B(c.Ground), 0, 110, 0), Bit(88, 1, Line, 0, 110, 0), Bit(18, 9, B(c.Chosen), 8, 114, 4.5), Bit(8, 5, B(c.Muted), 40, 116), Bit(8, 5, B(c.Muted), 66, 116),
                 material ? Bit(30, 14, B(c.Chosen), 52, 93, 4) : Bit(14, 14, B(c.Button), 68, 92, 7));
        return new Border { Width = 90, Height = 130, CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = B(c.Ground), BorderBrush = Grey, BorderThickness = new Thickness(1), Child = page };
    }

    static void OpenTheme(string focused = "look")
    {
        // Chosen: the pages are made again (the list and the drawer differ), with this one back on top.
        static void Choose(Action set, string group)
        {
            set();
            S.Save();
            ((App)Avalonia.Application.Current!).Paint();
            ShowMain(note.Text, note.Error);
            OpenTheme(group);
        }
        Avalonia.Controls.RadioButton Option(string group, string name, Control content, bool on, Action set)
        {
            var r = new Avalonia.Controls.RadioButton { GroupName = group, Content = content, IsChecked = on, MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(r, name);   // the control draws its circle in the top 32: what stands beside it is 32 high too
            if (on && group == focused) r.AttachedToVisualTree += (_, _) => r.Focus();   // where the finger or the screen reader was
            r.IsCheckedChanged += (_, _) => { if (r.IsChecked == true) Dispatcher.UIThread.Post(() => Choose(set, group)); };
            return r;
        }
        Control Named(string name, double size = 16) => new Border { Height = 32, Child = new TextBlock { Text = name, FontSize = size, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center } };
        Control Dot(string hex, string name) => new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0),
            Children = { new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.Parse(hex)), VerticalAlignment = VerticalAlignment.Center }, Named(name) } };
        static PhoneTheme Theme(string key) => PhoneTheme.All.First(t => t.Key == key);

        bool dark = Avalonia.Application.Current!.ActualThemeVariant == ThemeVariant.Dark;
        var modern = Modern ? look : Theme("blue");
        var looks = new UniformGrid { Columns = 2, RowSpacing = 12 };
        foreach (var (name, t) in new[] { ("Mail Labs", Theme("")), ("Modern", modern), ("iOS", Theme("ios")), ("Material", Theme("material")) })
            looks.Children.Add(Option("look", name, new StackPanel { Children = { Named(name), new Border { Margin = new Thickness(8, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Child = Miniature(t, dark) } } },
                                      t == look, () => S.PhoneTheme = t.Key));
        var body = new StackPanel { Margin = new Thickness(16, 4, 16, 24), Spacing = 16, Children = { looks } };
        if (Modern)
        {
            var colours = new UniformGrid { Columns = 2 };
            foreach (var t in PhoneTheme.All.Where(t => t.Key is not ("" or "ios" or "material")))
                colours.Children.Add(Option("colour", t.Name, Dot(t.Light.Button, t.Name), t == look, () => S.PhoneTheme = t.Key));
            body.Children.Add(Group(new StackPanel { Children = { Text(T("Color"), 14, FontWeight.SemiBold, Grey), colours } }));
        }
        var modes = new StackPanel();
        foreach (var (key, name) in new[] { ("system", T("Follow the system")), ("light", T("Light")), ("dark", T("Dark")) })
            modes.Children.Add(Option("mode", name, Named(name), S.Theme == key, () => S.Theme = key));
        body.Children.Add(Group(modes));
        // Each colour with its label beside it, on a light card and on a dark one.
        Control Sample(string hex, string card) => new Border { Background = new SolidColorBrush(Color.Parse(card)), BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 5), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Child = new Border { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.Parse(hex)), Padding = new Thickness(6, 1), Child = Text(T("Inbox"), 11, color: LabelInk, wrap: false) } };
        var labels = new StackPanel();
        foreach (var (hex, name) in FolderLabel.Colors)
            labels.Children.Add(Option("label", T(name), new DockPanel { Children = { Docked(Sample(hex, "#000000"), Side.Right), Docked(Sample(hex, "#FFFFFF"), Side.Right), Dot(hex, T(name)) } }, hex == FolderLabel.Of(S), () => S.FolderLabelColor = hex));
        body.Children.Add(Group(new StackPanel { Children = { Text(T("Folder labels"), 14, FontWeight.SemiBold, Grey), labels } }));
        Show(BackPage(T("Theme"), new ScrollViewer { Content = body }));
    }

    /// <summary>Things that belong together: a filled card in iOS and Material, an outlined one in the modern look, a line above in the first.</summary>
    static Control Group(Control c) => Classic
        ? new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), Child = c }
        : new Border { Background = Modern ? null : Pane, BorderBrush = Line, BorderThickness = new Thickness(Modern ? 1 : 0), CornerRadius = new CornerRadius(Material ? 24 : 12), Padding = new Thickness(16, 10), Child = c };

    public override void OnFrameworkInitializationCompleted()
    {
        S = Background.Boot();
        Paint();
        if (ApplicationLifetime is IActivityApplicationLifetime activities)
        {
            activities.MainViewFactory = MainView;
            WatchUpdates();
        }
        // Each activity asks for its page: the same one, as it was left, unless the activity before still has it
        // (started again while open, the new one is made before the old one is gone).
        static Control MainView()
        {
            if (root is { Parent: null }) return root;
            root = new ContentControl { Background = Ground };
            TopLevel.SetAutoSafeAreaPadding(root, false);   // Pad does it, page by page
            root.AttachedToVisualTree += (_, _) =>
            {
                if (TopLevel.GetTopLevel(root) is not { } top) return;
                PaintBars();
                Pad();
                if (top.InsetsManager is { } insets) insets.SafeAreaChanged += (_, _) => Pad();
                top.ScalingChanged += (_, _) => Pad();   // the bars' sizes come in the scale of the moment, and the first is not the screen's
                if (top.InputPane is { } keys) keys.StateChanged += (_, e) => { keyboard = e.NewState == Avalonia.Controls.Platform.InputPaneState.Open ? e.EndRect.Height : 0; Pad(); };
                top.BackRequested += (_, e) =>
                {
                    if (drawer is { IsPaneOpen: true } && root.Content == drawer) { e.Handled = true; drawer.IsPaneOpen = false; }
                    else if (back.Count > 0) { e.Handled = true; Back(); }
                    else if (unsearch?.Invoke() == true) e.Handled = true;
                };
            };
            ShowMain();
            return root;
        }
        // Changes come from the sync's threads; the page on screen is drawn again once they settle.
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        settle.Tick += (_, _) => { settle.Stop(); refresh?.Invoke(); };
        void Changed() => Dispatcher.UIThread.Post(() => { settle.Stop(); settle.Start(); });
        Store.Changed += _ => Changed();
        Mailer.Status += (_, _, _, _) => Changed();
        base.OnFrameworkInitializationCompleted();
    }

    // ---- updates, from the GitHub release: checked 3 s after starting, on coming back to the app and every hour, downloaded on Wi-Fi, installed with the person's yes ----

    static Updater.Release? available;
    static string? package;   // the new version, downloaded and checked
    static int? downloaded;   // percent, while it comes

    static TaskCompletionSource resumed = new();
    /// <summary>Back in the app: looked for now, not at the next hour (Android may have held the app still meanwhile).</summary>
    public static void Resumed() => resumed.TrySetResult();

    static async void WatchUpdates()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        while (true)
        {
            resumed = new();
            try
            {
                var r = await Updater.Check(false);
                if (r is null)
                    foreach (var old in Directory.GetFiles(Path.GetTempPath(), "MailLabs-v*.apk")) File.Delete(old);   // the one running now came from it
                else if (r.Version != available?.Version && downloaded is null)
                {
                    package = null;
                    var net = (Android.Net.ConnectivityManager)Android.App.Application.Context.GetSystemService(Android.Content.Context.ConnectivityService)!;
                    try { if (!net.IsActiveNetworkMetered) package = await Task.Run(() => Updater.Download(r, new Progress<double>(), default)); }
                    finally { available = r; refresh?.Invoke(); }   // on mobile data, or when it didn't come: Install downloads it
                }
            }
            catch (Exception e) when (Updater.Failed(e)) { }   // offline, or a release without the phone's package: next hour
            await Task.WhenAny(Task.Delay(TimeSpan.FromHours(1)), resumed.Task);
        }
    }

    static async void Update()
    {
        if (available is not { } r || downloaded is not null) return;
        try
        {
            if (package is null || !File.Exists(package))   // Android empties the cache when it needs the room
            {
                downloaded = 0;
                refresh?.Invoke();
                package = await Updater.Download(r, new Progress<double>(p => { if (downloaded is not null && (int)(p * 100) != downloaded) { downloaded = (int)(p * 100); refresh?.Invoke(); } }), default);
            }
            // The system's installer takes it from here: it asks, once, to allow installs from Mail Labs, then to update.
            var context = Android.App.Application.Context;
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".updates", new Java.IO.File(package));
            context.StartActivity(new Android.Content.Intent(Android.Content.Intent.ActionView)
                .SetDataAndType(uri, "application/vnd.android.package-archive")
                .AddFlags(Android.Content.ActivityFlags.GrantReadUriPermission | Android.Content.ActivityFlags.NewTask));
        }
        catch (Exception e) when (Updater.Failed(e)) { note = (e.Message, true); }
        downloaded = null;
        refresh?.Invoke();
    }

    static Control UpdateBanner(Updater.Release r)
    {
        var box = new StackPanel { Spacing = 8, Children = { Text(T("Mail Labs {0} is available", r.Version)) } };
        if (downloaded is int p)
        {
            box.Children.Add(Status(T("Downloading…")));
            box.Children.Add(new Avalonia.Controls.ProgressBar { Minimum = 0, Maximum = 100, Value = p });
        }
        else
        {
            var install = new Button { Content = T("Install"), VerticalContentAlignment = VerticalAlignment.Center, Classes = { "accent" }, Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = Corner(22) };
            install.Click += (_, _) => Update();
            box.Children.Add(install);
        }
        return new Border { Background = Chosen, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10), Margin = new Thickness(0, 4, 0, 8), Child = box };
    }

    static double keyboard;   // how much of the page the keyboard covers, over the system's bar

    /// <summary>
    /// Pages keep clear of the system's bars. One of frosted glass goes under them and has, as its Tag, what makes its own
    /// room for them; the keyboard makes it shorter, except the first page, whose list goes on behind it.
    /// </summary>
    static void Pad()
    {
        if (root is null || TopLevel.GetTopLevel(root)?.InsetsManager is not { } insets) return;
        var p = insets.SafeAreaPadding;
        var room = (root.Content as Control)?.Tag as Action<Thickness>;
        bool up = keyboard > 0 && root.Content != drawer;
        root.Padding = new Thickness(p.Left, room is null ? p.Top : 0, p.Right, room is null || up ? p.Bottom + keyboard : 0);
        room?.Invoke(up ? new Thickness(p.Left, p.Top, p.Right, 0) : p);
    }

    static void Show(Control page, bool push = true, Action? redraw = null)
    {
        if (root is null) return;
        if (push && root.Content is Control now) back.Push((now, refresh));
        root.Content = page;
        Pad();
        refresh = redraw;
    }

    static void Back()
    {
        if (root is null || back.Count == 0) return;
        (root.Content, refresh) = back.Pop();
        Pad();
        refresh?.Invoke();   // what changed while it was covered (a message read or deleted)
    }

    // ---- pieces ----

    static TextBlock Text(string text, double size = 16, FontWeight weight = FontWeight.Normal, IBrush? color = null, bool wrap = true)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (color is not null) t.Foreground = color;   // otherwise the theme's
        return t;
    }

    // The theme's, coloured by Paint.
    static readonly SolidColorBrush Accent = new(), Grey = new(), Chosen = new(), Ground = new(), Pane = new(), Ink = new(), OnButton = new(), Floating = new(), Label = new();
    static readonly IBrush LabelInk = new SolidColorBrush(Color.Parse(FolderLabel.Ink)), Red = new SolidColorBrush(Color.FromRgb(0xd1, 0x34, 0x38)),
        Line = new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80)), Green = new SolidColorBrush(Color.FromRgb(0x10, 0x7c, 0x41)),
        Gold = new SolidColorBrush(Color.FromRgb(0xc1, 0x9c, 0x00));

    // Icons: Material Design's (Apache 2.0), drawn by the theme's text colour.
    const string IconMenu = "M3 18h18v-2H3v2zm0-5h18v-2H3v2zm0-7v2h18V6H3z",
        IconPalette = "M12 3a9 9 0 0 0 0 18c.83 0 1.5-.67 1.5-1.5 0-.39-.15-.74-.39-1.01-.23-.26-.38-.61-.38-.99 0-.83.67-1.5 1.5-1.5H16c2.76 0 5-2.24 5-5 0-4.42-4.03-8-9-8zm-5.5 9a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm3-4a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm5 0a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3zm3 4a1.5 1.5 0 1 1 0-3 1.5 1.5 0 0 1 0 3z",
        IconChevron = "M15.41 7.41L14 6l-6 6 6 6 1.41-1.41L10.83 12z",
        IconBack = "M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.41-1.41L7.83 13H20v-2z",
        IconClose = "M19 6.41L17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z",
        IconEdit = "M3 17.25V21h3.75L17.81 9.94l-3.75-3.75L3 17.25zM20.71 7.04c.39-.39.39-1.02 0-1.41l-2.34-2.34a.9959.9959 0 0 0-1.41 0l-1.83 1.83 3.75 3.75 1.83-1.83z",
        IconDelete = "M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z",
        IconMail = "M20 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2zm0 4l-8 5-8-5V6l8 5 8-5v2z",
        IconSend = "M2.01 21L23 12 2.01 3 2 10l15 2-15 2z",
        IconReply = "M10 9V5l-7 7 7 7v-4.1c5 0 8.5 1.6 11 5.1-1-5-4-10-11-11z",
        IconReplyAll = "M7 8V5l-7 7 7 7v-3l-4-4 4-4zm6 1V5l-7 7 7 7v-4.1c5 0 8.5 1.6 11 5.1-1-5-4-10-11-11z",
        IconForward = "M14 9V5l7 7-7 7v-4.1c-5 0-8.5 1.6-11 5.1 1-5 4-10 11-11z",
        IconMore = "M12 8c1.1 0 2-.9 2-2s-.9-2-2-2-2 .9-2 2 .9 2 2 2zm0 2c-1.1 0-2 .9-2 2s.9 2 2 2 2-.9 2-2-.9-2-2-2zm0 6c-1.1 0-2 .9-2 2s.9 2 2 2 2-.9 2-2-.9-2-2-2z",
        IconCamera = "M12 15.2a3.2 3.2 0 1 0 0-6.4 3.2 3.2 0 0 0 0 6.4zM9 2L7.17 4H4c-1.1 0-2 .9-2 2v12c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V6c0-1.1-.9-2-2-2h-3.17L15 2H9z",
        IconStar = "M12 17.27L18.18 21l-1.64-7.03L22 9.24l-7.19-.61L12 2 9.19 8.63 2 9.24l5.46 4.73L5.82 21z",
        IconFlag = "M14.4 6L14 4H5v17h2v-7h5.6l.4 2h7V6z",
        IconAdd = "M19 13h-6v6h-2v-6H5v-2h6V5h2v6h6v2z",
        IconInbox = "M19 3H4.99c-1.11 0-1.98.89-1.98 2L3 19c0 1.1.88 2 1.99 2H19c1.1 0 2-.9 2-2V5c0-1.11-.9-2-2-2zm0 12h-4c0 1.66-1.35 3-3 3s-3-1.34-3-3H4.99V5H19v10z",
        IconFolder = "M10 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2h-8l-2-2z",
        IconDrafts = "M21.99 8c0-.72-.37-1.35-.94-1.7L12 1 2.95 6.3C2.38 6.65 2 7.28 2 8v10c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2l-.01-10zM12 13L3.74 7.84 12 3l8.26 4.84L12 13z",
        IconArchive = "M20.54 5.23l-1.39-1.68C18.88 3.21 18.47 3 18 3H6c-.47 0-.88.21-1.16.55L3.46 5.23C3.17 5.57 3 6.02 3 6.5V19c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V6.5c0-.48-.17-.93-.46-1.27zM12 17.5L6.5 12H10v-2h4v2h3.5L12 17.5zM5.12 5l.81-1h12l.94 1H5.12z",
        IconSearch = "M15.5 14h-.79l-.28-.27A6.471 6.471 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z",
        IconClip = "M16.5 6v11.5c0 2.21-1.79 4-4 4s-4-1.79-4-4V5c0-1.38 1.12-2.5 2.5-2.5s2.5 1.12 2.5 2.5v10.5c0 .55-.45 1-1 1s-1-.45-1-1V6H10v9.5c0 1.38 1.12 2.5 2.5 2.5s2.5-1.12 2.5-2.5V5c0-2.21-1.79-4-4-4S7 2.79 7 5v12.5c0 3.04 2.46 5.5 5.5 5.5s5.5-2.46 5.5-5.5V6h-1.5z",
        IconTag = "M21.41 11.58l-9-9C12.05 2.22 11.55 2 11 2H4c-1.1 0-2 .9-2 2v7c0 .55.22 1.05.59 1.42l9 9c.36.36.86.58 1.41.58.55 0 1.05-.22 1.41-.59l7-7c.37-.36.59-.86.59-1.41 0-.55-.23-1.06-.59-1.42zM5.5 7C4.67 7 4 6.33 4 5.5S4.67 4 5.5 4 7 4.67 7 5.5 6.33 7 5.5 7z",
        IconSpam = "M15.73 3H8.27L3 8.27v7.46L8.27 21h7.46L21 15.73V8.27L15.73 3zM12 17.3c-.72 0-1.3-.58-1.3-1.3 0-.72.58-1.3 1.3-1.3.72 0 1.3.58 1.3 1.3 0 .72-.58 1.3-1.3 1.3zm1-4.3h-2V7h2v6z";

    // The same icons in lines, our own drawings, for the modern look and iOS, and for what isn't chosen in a bar.
    static readonly Dictionary<string, string> Lines = new()
    {
        [IconMenu] = "M5 4H19A2 2 0 0 1 21 6V18A2 2 0 0 1 19 20H5A2 2 0 0 1 3 18V6A2 2 0 0 1 5 4Z M9 4V20",
        [IconBack] = "M20 12H4 M11 5L4 12L11 19",
        [IconChevron] = "M15 4L7 12L15 20",
        [IconClose] = "M5 5L19 19 M19 5L5 19",
        [IconSearch] = "M11 4A7 7 0 1 0 11 18A7 7 0 1 0 11 4Z M16 16L21 21",
        [IconEdit] = "M12 4H6A2 2 0 0 0 4 6V18A2 2 0 0 0 6 20H18A2 2 0 0 0 20 18V12 M18 3L21 6L12 15L8.5 15.5L9 12Z",
        [IconDelete] = "M4 6H20 M9 6V3H15V6 M6 6L7 21H17L18 6 M10 10V17 M14 10V17",
        [IconSend] = "M21 3L3 10L10 14L14 21Z M21 3L10 14",
        [IconReply] = "M9 5L3 11L9 17 M3 11H14A7 7 0 0 1 21 18V19",
        [IconReplyAll] = "M7 6L2 11L7 16 M12 6L7 11L12 16 M7 11H15A6 6 0 0 1 21 17V19",
        [IconForward] = "M15 5L21 11L15 17 M21 11H10A7 7 0 0 0 3 18V19",
        [IconStar] = "M12 3L14.8 8.8L21 9.6L16.5 14L17.6 20.3L12 17.3L6.4 20.3L7.5 14L3 9.6L9.2 8.8Z",
        [IconInbox] = "M3 13H8L10 16H14L16 13H21 M6 5H18L21 13V18A2 2 0 0 1 19 20H5A2 2 0 0 1 3 18V13Z",
        [IconFolder] = "M3 7A2 2 0 0 1 5 5H9L11 8H19A2 2 0 0 1 21 10V17A2 2 0 0 1 19 19H5A2 2 0 0 1 3 17Z",
        [IconDrafts] = "M7 3H14L19 8V19A2 2 0 0 1 17 21H7A2 2 0 0 1 5 19V5A2 2 0 0 1 7 3Z M14 3V8H19 M9 13H15 M9 17H13",
        [IconArchive] = "M3 4H21V9H3Z M5 9V18A2 2 0 0 0 7 20H17A2 2 0 0 0 19 18V9 M10 13H14",
        [IconTag] = "M4 4H11L20 13L13 20L4 11Z M8 7.9V8.1",
        [IconSpam] = "M8 3H16L21 8V16L16 21H8L3 16V8Z M12 8V13 M12 16V16.2",
    };
    static readonly Dictionary<string, Geometry> drawn = [];

    static Geometry Shape(string path, bool? filled = null)
    {
        if ((filled ?? (Classic || Material)) || !Lines.TryGetValue(path, out var lines)) return StreamGeometry.Parse(path);
        if (!drawn.TryGetValue(path, out var g))
            drawn[path] = g = StreamGeometry.Parse(lines).GetWidenedGeometry(new Pen(Brushes.Black, 1.7, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
        return g;
    }

    static PathIcon Icon(string path, double size = 22, IBrush? color = null, bool? filled = null)
    {
        var i = new PathIcon { Data = Shape(path, filled), Width = size, Height = size };
        if (color is not null) i.Foreground = color;
        return i;
    }

    /// <summary>A round button with only an icon: 48 across for a finger, named for a screen reader.</summary>
    static Button IconButton(string path, string name, Action click, IBrush? color = null)
    {
        var b = new Button { Content = Icon(path, 20, color), Width = 48, Height = 48, Padding = new Thickness(0), Background = Brushes.Transparent,
                             HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(24) };
        AutomationProperties.SetName(b, name);
        ToolTip.SetTip(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A row to tap, as tall as a finger needs, read by a screen reader as one button.</summary>
    static Button Row(Control content, Action click, Thickness? padding = null)
    {
        var b = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                             Background = Brushes.Transparent, Padding = padding ?? new Thickness(16, 12), MinHeight = 48, CornerRadius = new CornerRadius(0) };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>The bar at the top of a page: what leads (back, or the account's picture), a title, and icon buttons.</summary>
    static Control Bar(Control lead, Control title, params Control[] right)
    {
        var g = new DockPanel { Height = 56, Margin = new Thickness(4, 0) };
        DockPanel.SetDock(lead, Side.Left);
        g.Children.Add(lead);
        var r = new StackPanel { Orientation = Orientation.Horizontal };
        r.Children.AddRange(right);
        DockPanel.SetDock(r, Side.Right);
        g.Children.Add(r);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = new Thickness(8, 0);
        g.Children.Add(title);
        return g;
    }

    static Control Page(Control bar, Control body, Control? bottom = null)
    {
        if (!Classic && body is ScrollViewer { Content: Control inner } scroll)
        {
            scroll.Content = null;
            var pad = new Border { Child = inner };
            scroll.Content = pad;
            // A field scrolled to as it is written in stops clear of the glass, not behind it.
            pad.AddHandler(Control.RequestBringIntoViewEvent, (_, e) => e.TargetRect = e.TargetRect.Inflate(new Thickness(0, pad.Padding.Top, 0, pad.Padding.Bottom)));
            return Glazed(bar, scroll, bottom, new Frost(Ground, 0, scroll), new Frost(Ground, 0, scroll), (top, below) => pad.Padding = new Thickness(0, top, 0, below));
        }
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Side.Top);
        dock.Children.Add(bar);
        if (bottom is not null) { DockPanel.SetDock(bottom, Side.Bottom); dock.Children.Add(bottom); }
        dock.Children.Add(body);
        return dock;
    }

    /// <summary>A page the whole height of the screen, its bars of frosted glass over it. <paramref name="room"/> hears how tall they are, the system's bars included.</summary>
    static Panel Glazed(Control bar, Control body, Control? bottom, Frost above, Frost below, Action<double, double> room)
    {
        var top = new Border { Child = bar };
        var foot = new Border { Child = bottom };
        var head = new Panel { VerticalAlignment = VerticalAlignment.Top, Children = { above, top } };
        var end = new Panel { VerticalAlignment = VerticalAlignment.Bottom, Children = { below, foot } };
        var page = new Panel { Children = { body, head, end } };
        void Room() => room(head.Bounds.Height, end.Bounds.Height);
        head.SizeChanged += (_, _) => Room();
        end.SizeChanged += (_, _) => Room();
        page.Tag = (Action<Thickness>)(p => { top.Padding = new Thickness(0, p.Top, 0, 0); foot.Padding = new Thickness(0, 0, 0, p.Bottom); });
        return page;
    }

    static Control BackPage(string title, Control body, params Control[] right) =>
        Page(Bar(IconButton(Ios ? IconChevron : IconBack, T("Back"), Back, Ios ? Accent : null), Heading(title), right.Length > 0 || !Ios ? right : [new Border { Width = 48 }]), body);

    /// <summary>A page's title: in the middle and small in iOS, light and large in Material.</summary>
    static TextBlock Heading(string title)
    {
        var t = Text(title, Ios ? 17 : Material ? 22 : Modern ? 18 : 20, Material ? FontWeight.Normal : FontWeight.SemiBold, wrap: false);
        if (Ios) t.HorizontalAlignment = HorizontalAlignment.Center;
        return t;
    }

    /// <summary>Frosted glass: what the page shows behind it, blurred, under a veil of the given colour. Avalonia blurs only a control itself, so this asks Skia.</summary>
    sealed class Frost : Control
    {
        readonly SolidColorBrush veil;
        readonly double round;
        SkiaSharp.SKImage? picture;

        /// <summary>What is behind the glass when the app doesn't draw it itself: the web view, a small picture of its part there.</summary>
        public SkiaSharp.SKImage Picture { set { picture = value; InvalidateVisual(); } }

        public Frost(SolidColorBrush veil, double round, ScrollViewer? under = null)
        {
            (this.veil, this.round) = (veil, round);
            if (under is not null) under.ScrollChanged += (_, _) => InvalidateVisual();   // all of it again, not only where a row moved
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public override void Render(DrawingContext context) => context.Custom(new Glass(new Rect(Bounds.Size), round, veil.Color, picture));

        sealed record Glass(Rect Bounds, double Round, Color Veil, SkiaSharp.SKImage? Picture) : Avalonia.Rendering.SceneGraph.ICustomDrawOperation
        {
            public bool HitTest(Point p) => Bounds.Contains(p);
            public bool Equals(Avalonia.Rendering.SceneGraph.ICustomDrawOperation? other) => false;   // the same glass over other rows is another picture
            public void Dispose() { }

            public void Render(ImmediateDrawingContext context)
            {
                if (context.TryGetFeature<Avalonia.Skia.ISkiaSharpApiLeaseFeature>() is not { } skia) { context.FillRectangle(new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Veil), Bounds, (float)Round); return; }
                using var lease = skia.Lease();
                var canvas = lease.SkCanvas;
                var box = new SkiaSharp.SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height);
                using var shape = new SkiaSharp.SKRoundRect(box, (float)Round);
                canvas.Save();
                canvas.ClipRoundRect(shape, antialias: true);
                if (Picture is not null) canvas.DrawImage(Picture, box, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
                // Only what is being drawn now: around it is the last picture, with what stands on the glass already in it.
                var now = canvas.LocalClipBounds;
                now.Inflate(-0.5f, -0.5f);
                using var blur = SkiaSharp.SKImageFilter.CreateBlur(14, 14, SkiaSharp.SKShaderTileMode.Clamp, null, now);
                canvas.SaveLayer(new SkiaSharp.SKCanvasSaveLayerRec { Bounds = box, Backdrop = blur });
                canvas.DrawColor(new SkiaSharp.SKColor(Veil.R, Veil.G, Veil.B, (byte)(Picture is not null && Veil.G < 128 ? 0xd0 : 0xa8)), SkiaSharp.SKBlendMode.SrcOver);   // enough of a veil to read the names over any row, and over a white mail in the dark
                canvas.Restore();
                canvas.Restore();
            }
        }
    }

    /// <summary>Raised off the page by a shadow.</summary>
    static Border Raised(Control c, double round) => new() { CornerRadius = new CornerRadius(round), BoxShadow = BoxShadows.Parse("0 3 12 0 #38000000"), Child = c };

    static TextBlock Status(string text, bool error = false)
    {
        var line = Text(text, 14, color: error ? Red : Grey);
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        return line;
    }

    // Avatars: the initials on a colour picked by the name, the same colour every time.
    static readonly Color[] Shades = [Color.FromRgb(0x0f, 0x6c, 0xbd), Color.FromRgb(0x0e, 0x7a, 0x6d), Color.FromRgb(0xc2, 0x4e, 0x1d), Color.FromRgb(0x8e, 0x3a, 0xa8),
                                      Color.FromRgb(0xb3, 0x26, 0x5a), Color.FromRgb(0x4f, 0x6b, 0x1e), Color.FromRgb(0x5b, 0x5f, 0xc7), Color.FromRgb(0x7a, 0x5c, 0x12)];

    static string Initials(string name)
    {
        var words = name.Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).ToArray();
        return words.Length switch { 0 => "?", 1 => words[0][..1].ToUpper(), _ => (words[0][..1] + words[1][..1]).ToUpper() };
    }

    static Border Avatar(string name, double size = 40)
    {
        int h = 0;
        foreach (var c in name.ToLowerInvariant()) h = h * 31 + c;
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new SolidColorBrush(Shades[(h & 0x7fffffff) % Shades.Length]),
                            Child = new TextBlock { Text = Initials(name), Foreground = Brushes.White, FontSize = size * 0.38, FontWeight = FontWeight.SemiBold,
                                                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
    }

    // An account's own picture, chosen on the phone; its initials until then.
    static readonly Dictionary<string, Bitmap?> pictures = [];
    static string PictureFile(Account a) => Path.Combine(Settings.Folder, "pictures", $"{a.Id}.png");

    static Border AccountAvatar(Account a, double size)
    {
        if (!pictures.TryGetValue($"{a.Id}", out var b)) pictures[$"{a.Id}"] = b = File.Exists(PictureFile(a)) ? new Bitmap(PictureFile(a)) : null;
        if (b is not null) return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new ImageBrush(b) { Stretch = Stretch.UniformToFill } };
        if (ServiceIcon(a) is { } logo) return new Border { Width = size, Height = size, Child = new Image { Source = logo, Width = size * 0.72, Height = size * 0.72 } };
        return Avatar(a.Title, size);
    }

    // The icon of an account's mail service, from the service's own site (nobody else is asked), kept on the phone.
    static readonly Dictionary<string, Bitmap?> services = [];
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "MailLabs" } } };   // yahoo.com refuses a request without one

    /// <summary>The service's icon, or null: none, or not here yet (the page is drawn again when it comes).</summary>
    static Bitmap? ServiceIcon(Account a)
    {
        var domain = a.Email[(a.Email.LastIndexOf('@') + 1)..].Trim().ToLowerInvariant();
        if (domain.Length == 0 || Uri.CheckHostName(domain) != UriHostNameType.Dns) return null;
        if (services.TryGetValue(domain, out var known)) return known;
        services[domain] = null;   // asked once a run
        _ = Fetch();
        return services[domain];

        // Under 16 pixels it is a placeholder (protagonistlabs.app had a white 14 by 11), not an icon.
        static bool Usable(Bitmap b) => Math.Min(b.PixelSize.Width, b.PixelSize.Height) >= 16;

        async Task Fetch()
        {
            var file = Path.Combine(Settings.Folder, "pictures", domain + ".ico");
            try
            {
                if (File.Exists(file) && new Bitmap(file) is var kept && Usable(kept)) { services[domain] = kept; return; }
                string[] urls = domain switch
                {
                    "gmail.com" or "googlemail.com" => ["https://ssl.gstatic.com/ui/v1/icons/mail/rfr/gmail.ico"],   // these two have none at their address
                    "outlook.com" or "hotmail.com" or "live.com" or "msn.com" => ["https://outlook.live.com/mail/favicon.ico"],
                    _ => [$"https://{domain}/favicon.ico", $"https://{domain}/apple-touch-icon.png"]
                };
                foreach (var url in urls)
                {
                    using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                    if (!r.IsSuccessStatusCode || r.Content.Headers.ContentLength > 512 * 1024) continue;
                    await r.Content.LoadIntoBufferAsync(512 * 1024);
                    var bytes = await r.Content.ReadAsByteArrayAsync();
                    Bitmap icon;
                    try { icon = new Bitmap(new MemoryStream(bytes)); }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException) { continue; }   // a page instead of a picture
                    if (!Usable(icon)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, bytes);
                    services[domain] = icon;
                    break;
                }
                refresh?.Invoke();
            }
            catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException or ArgumentException or InvalidOperationException or NotSupportedException) { }   // no site, no icon or offline: initials
        }
    }

    static async void ChangePicture(Account a)
    {
        if (TopLevel.GetTopLevel(root) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Change picture"), FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (files.Count == 0) return;
        try
        {
            var copy = new MemoryStream();
            await using (var s = await files[0].OpenReadAsync()) await s.CopyToAsync(copy);
            copy.Position = 0;
            using var small = Bitmap.DecodeToWidth(copy, 256);
            Directory.CreateDirectory(Path.GetDirectoryName(PictureFile(a))!);
            small.Save(PictureFile(a));
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException) { ShowMain(T("That picture couldn't be read."), true); return; }
        pictures.Remove($"{a.Id}");
        ShowMain();
    }

    /// <summary>
    /// A row that slides aside under the finger, as in Outlook: to the right archives, to the left deletes.
    /// Past a third of the width, or flicked, it goes; short of that, or taken from the finger by the system, it springs back. The finger is followed by the list
    /// (<see cref="FollowSwipes"/>): the list's own scrolling takes the pointer before a row could see it move.
    /// </summary>
    sealed record Swipe(Action<double> Drag, Action<double?> Let);   // let go at that speed (px/ms); null: taken away

    static Control Swipeable(Control front, Action right, Action left)
    {
        var icon = Icon(IconArchive, 24, Brushes.White);
        icon.VerticalAlignment = VerticalAlignment.Center;
        var under = new Border { Child = icon, Padding = new Thickness(28, 0), IsVisible = false };
        var move = new TranslateTransform();
        front.RenderTransform = move;
        var box = new Panel { ClipToBounds = true, Children = { under, front } };
        box.Tag = new Swipe(dx =>
        {
            move.X = dx;
            under.IsVisible = dx != 0;
            under.Background = dx > 0 ? Green : Red;
            icon.Data = Shape(dx > 0 ? IconArchive : IconDelete);
            icon.HorizontalAlignment = dx > 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            icon.Opacity = Math.Abs(dx) > box.Bounds.Width / 3 ? 1 : 0.6;
        }, speed =>
        {
            // Let go: the row glides the rest of the way (or back), then folds shut so the rows under it rise
            // into its place instead of jumping; only then is the message archived or deleted.
            var ease = new Avalonia.Animation.Easings.CubicEaseOut();
            move.Transitions = [new Avalonia.Animation.DoubleTransition { Property = TranslateTransform.XProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = ease }];
            double along = (speed ?? 0) * Math.Sign(move.X);   // positive: on its way out; negative: the finger was bringing it back
            bool go = speed is not null && along > -0.5 && (Math.Abs(move.X) > box.Bounds.Width / 3 || along > 0.5 && Math.Abs(move.X) > 40);
            if (!go)
            {
                move.X = 0;
                DispatcherTimer.RunOnce(() => { under.IsVisible = false; move.Transitions = null; }, TimeSpan.FromMilliseconds(200));
                return;
            }
            bool toRight = move.X > 0;
            move.X = toRight ? box.Bounds.Width : -box.Bounds.Width;
            DispatcherTimer.RunOnce(() =>
            {
                box.Height = box.Bounds.Height;
                box.Transitions = [new Avalonia.Animation.DoubleTransition { Property = Layoutable.HeightProperty, Duration = TimeSpan.FromMilliseconds(200), Easing = ease }];
                box.Height = 0;
                DispatcherTimer.RunOnce(toRight ? right : left, TimeSpan.FromMilliseconds(210));
                // Still here a while later: it couldn't go (no Archive folder, a paused account), so the row comes back.
                DispatcherTimer.RunOnce(() => { box.Transitions = null; move.Transitions = null; box.Height = double.NaN; move.X = 0; under.IsVisible = false; }, TimeSpan.FromSeconds(2));
            }, TimeSpan.FromMilliseconds(170));
        });
        return box;
    }

    /// <summary>A finger is sliding a row: the list isn't made again under it (the sync's refresh waits for the next change).</summary>
    static bool swiping;

    static void FollowSwipes(Control list)
    {
        Swipe? row = null;
        IPointer? finger = null;   // the one finger followed; a second one landing changes nothing
        Point start = default;
        bool sliding = false;
        List<(ulong At, double X)> trail = [];   // the finger's last tenth of a second, for its speed
        void Done() { row = null; finger = null; sliding = false; swiping = false; }
        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (finger is not null && finger != e.Pointer) return;
            row = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Panel>().Select(p => p.Tag).OfType<Swipe>().FirstOrDefault();
            finger = row is null ? null : e.Pointer;
            start = e.GetPosition(list);
            sliding = false;
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (row is null || e.Pointer != finger) return;
            var at = e.GetPosition(list);
            double dx = at.X - start.X, dy = at.Y - start.Y;
            if (!sliding)
            {
                // The first pixels wobble either way, so nobody has them: pull-to-refresh took a swipe at the first pixel
                // down, and a swipe taken too early left the list unable to scroll. After 10 the way is clear, once and
                // for all: sideways (half as much again across as down) is the row's, anything else the list's.
                if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < 10) { e.PreventGestureRecognition(); return; }
                if (Math.Abs(dx) < Math.Abs(dy) * 1.5)
                {
                    if (e.Pointer is Pointer p) p.IsGestureRecognitionSkipped = false;   // held back above for the whole touch, not one event
                    Done();
                    return;
                }
                e.PreventGestureRecognition();
                sliding = swiping = true;
                trail.Clear();
                start = at;   // the row moves from here, without a jump
                e.Pointer.Capture(list);   // neither the row's tap nor the scrolling now
                dx = 0;
            }
            trail.Add((e.Timestamp, at.X));
            trail.RemoveAll(p => p.At + 100 < e.Timestamp);
            row.Drag(dx);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != finger) return;
            var let = sliding ? row : null;
            Done();   // first: letting the pointer go below raises PointerCaptureLost at once
            if (let is null) return;
            e.Handled = true;
            e.Pointer.Capture(null);
            trail.RemoveAll(p => p.At + 100 < e.Timestamp);   // held still before letting go: no flick
            let.Let(trail.Count > 1 && trail[^1].At > trail[0].At ? (trail[^1].X - trail[0].X) / (trail[^1].At - trail[0].At) : 0);
        }, RoutingStrategies.Tunnel, true);
        list.PointerCaptureLost += (_, e) => { if (e.Pointer != finger) return; var let = sliding ? row : null; Done(); let?.Let(null); };
    }

    // ---- the folder on screen, and the drawer ----

    static readonly string[] RoleOrder = ["inbox", "drafts", "sent", "archive", "spam", "trash"];

    static string FolderIcon(string role) => role switch
    {
        "inbox" => IconInbox, "drafts" => IconDrafts, "sent" => IconSend, "archive" => IconArchive, "spam" => IconSpam, "trash" => IconDelete, _ => IconFolder
    };

    static string FolderName(Store.FolderRow f) => f.Role switch
    {
        "inbox" => T("Inbox"), "drafts" => T("Drafts"), "sent" => T("Sent"), "archive" => T("Archive"), "spam" => T("Spam"), "trash" => T("Trash"), _ => f.Name
    };

    /// <summary>The first page, built once and filled again as the sync goes. A problem from the last scan stays until the next one.</summary>
    static void ShowMain(string? status = null, bool error = false)
    {
        note = (status, error);
        back.Clear();
        if (S.Accounts.Count == 0) { drawer = null; Show(Welcome(), push: false, () => ShowMain(note.Text, note.Error)); return; }

        DockPanel? pane = null;   // the drawer's
        Action<Thickness>? room = null;   // for the system's bars, when the page goes under them
        double barHeight = Classic ? 0 : Material ? 76 : Ios ? 8 : 66;   // the bar at the bottom, over the list (iOS's is beside the new-message button)
        int shown = 0;   // what the list shows, to tell whether it changed
        var title = Text("", 20, FontWeight.SemiBold, wrap: false);
        var subtitle = Text("", 13, color: Grey, wrap: false);
        var me = new Button { Width = 48, Height = 48, Padding = new Thickness(4), Background = Brushes.Transparent, CornerRadius = new CornerRadius(24),
                              HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(me, T("Accounts"));
        var statusArea = new StackPanel { Margin = new Thickness(16, 0, 16, 4) };
        // Only the rows on screen are made: a folder of 300 messages costs what a dozen rows do. (A row let go as the folder changes is built once with no message.)
        var rows = new ItemsControl { ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
                                      ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Msg?>((m, _) => m is null ? new Border() : MessageRow(m)), Margin = new Thickness(0, 0, 0, 88) };   // the last row clear of the new-message button
        var empty = new TextBlock { Text = T("No messages here."), Foreground = Grey, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 32) };
        var messages = new Border { Child = new StackPanel { Children = { empty, rows } } };
        var scroll = new ScrollViewer { Content = messages };

        var pull = new RefreshContainer { Content = scroll };
        FollowSwipes(pull);   // on the pull, which takes the pointer as a finger lands
        pull.RefreshRequested += async (_, e) =>
        {
            var done = e.GetDeferral();
            // The account on screen only, and not for long: a first sync of a big mailbox goes on in the background
            // while the list comes back to the hand (its bar says how far it has got).
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { if (Current() is { } a) await Mailer.Check(a.Id, time.Token); } catch (OperationCanceledException) { }
            done.Complete();
        };

        var compose = new Button { Classes = { "accent" }, Height = 48, Padding = new Thickness(16, 0), CornerRadius = new CornerRadius(24), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(16),
                                   Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Icon(IconEdit, 18), new TextBlock { Text = T("New message"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center } } } };
        Control newMessage = compose;
        if (!Classic)
        {
            compose.Margin = default;
            if (Material) { compose.Classes.Clear(); compose.Height = 56; compose.CornerRadius = new CornerRadius(16); compose.Background = Chosen; }   // its wide button, in the quieter colour
            else   // a round one, the pencil alone; in iOS, as light as the bar
            {
                if (Ios) { compose.Classes.Clear(); compose.Background = Brushes.Transparent; }
                compose.Content = Icon(IconEdit, 22, Ios ? Accent : OnButton);
                compose.Width = compose.Height = Ios ? 60 : 56; compose.Padding = default; compose.CornerRadius = new CornerRadius(30);
                compose.HorizontalContentAlignment = HorizontalAlignment.Center; compose.VerticalContentAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(compose, T("New message"));
            }
            newMessage = Raised(Ios ? new Panel { Children = { new Frost(Floating, 30, scroll), compose } } : compose, Material ? 16 : 30);
            newMessage.HorizontalAlignment = HorizontalAlignment.Right;
            newMessage.VerticalAlignment = VerticalAlignment.Bottom;
            newMessage.Margin = new Thickness(16, 16, 16, Ios ? 12 : 16 + barHeight);
        }
        compose.Click += (_, _) => { if (Current() is { } a) Compose(a, null); };

        // The other looks: a search field where the title was, the folder's name under it (large in iOS), and the folders gone to most in a bar at the bottom.
        var search = new TextBox { PlaceholderText = T("Search mail"), FontSize = 16, BorderThickness = default, Background = Brushes.Transparent, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(search, T("Search mail"));
        foreach (var state in new[] { "PointerOver", "Focused" }) search.Resources["TextControlBackground" + state] = Brushes.Transparent;
        foreach (var state in new[] { "", "PointerOver", "Focused" }) search.Resources["TextControlPlaceholderForeground" + state] = Grey;
        search.Resources["TextControlBorderThemeThicknessFocused"] = default(Thickness);
        var clear = IconButton(IconClose, T("Clear"), () => search.Text = "");
        clear.Content = Icon(IconClose, 14, Grey);
        clear.IsVisible = false;
        var face = new Button { Width = 48, Height = 48, Padding = default, Background = Brushes.Transparent, CornerRadius = new CornerRadius(24), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(face, T("Accounts"));
        var typed = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Go(long folder, bool stars) { folderId = folder; flagged = stars; search.Text = ""; Fill(); scroll.Offset = default; }

        Control Header()
        {
            if (Classic) return Bar(me, new StackPanel { Children = { title, subtitle } });
            var field = new Border { Background = Material ? Chosen : Pane, CornerRadius = new CornerRadius(Material ? 28 : Ios ? 22 : 10), Height = Material ? 56 : 44,
                                     Child = new DockPanel { Children = { Docked<Control>(Material ? me : new Border { Width = 40, Child = Icon(IconSearch, 18, Grey) }, Side.Left), Docked<Control>(Material ? new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { clear, face } } : clear, Side.Right), search } } };
            title.FontSize = Ios ? 32 : 15;
            title.FontWeight = Ios ? FontWeight.Bold : FontWeight.SemiBold;
            subtitle.VerticalAlignment = VerticalAlignment.Center;
            var name = Ios ? (Control)new StackPanel { Children = { title, subtitle } } : new DockPanel { Children = { Docked(title, Side.Left), subtitle } };
            subtitle.Margin = new Thickness(Ios ? 0 : 8, 0, 0, 0);
            if (Material) return new StackPanel { Margin = new Thickness(12, 8, 12, 4), Spacing = 10, Children = { field, new Border { Margin = new Thickness(12, 0), Child = name } } };
            if (Ios) return new StackPanel { Margin = new Thickness(16, 4, 16, 6), Spacing = 8, Children = { new DockPanel { Margin = new Thickness(-12, 0, -4, 0), Children = { Docked(me, Side.Left), Docked(face, Side.Right), new Border() } }, name, field } };
            return new StackPanel { Margin = new Thickness(4, 6, 8, 4), Spacing = 8, Children = { new DockPanel { Children = { Docked(me, Side.Left), Docked(face, Side.Right), field } }, new Border { Margin = new Thickness(16, 0, 12, 0), Child = name } } };
        }

        var tabs = new UniformGrid { Rows = 1 };
        string tabsShow = "";
        void FillTabs(List<Store.FolderRow> all, Store.FolderRow? shownFolder)
        {
            List<(string Icon, string Name, bool On, Action Go)> items = [];
            foreach (var role in new[] { "inbox", "", "sent", "archive" })
                if (role == "") items.Add((IconStar, T("Flagged"), flagged, () => Go(folderId, true)));
                else if (all.FirstOrDefault(x => x.Role == role) is { } x) items.Add((FolderIcon(role), FolderName(x), !flagged && x == shownFolder, () => Go(x.Id, false)));
            var now = accountId + string.Join("|", items.Select(i => i.Name + i.On));
            if (now == tabsShow) return;   // a tap isn't lost to a bar made again under it
            tabsShow = now;
            tabs.Children.Clear();
            foreach (var i in items)
            {
                IBrush ink = i.On ? Material ? Ink : Accent : Ios ? Ink : Grey;
                var name = Text(i.Name, 12, i.On ? FontWeight.SemiBold : FontWeight.Normal, ink, wrap: false);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                var b = new Button { Padding = default, Background = Ios && i.On ? Line : Brushes.Transparent, CornerRadius = new CornerRadius(Ios ? 26 : 12), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                                     HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                                     Content = new StackPanel { Spacing = Ios ? 1 : 3, Children = { new Border { Width = 58, Height = Ios ? 24 : 30, CornerRadius = new CornerRadius(15), Background = i.On && !Ios ? Chosen : null, Child = Icon(i.Icon, 20, ink, filled: i.On) }, name } } };
                AutomationProperties.SetName(b, i.Name);
                AutomationProperties.SetItemStatus(b, i.On ? T("Selected") : "");
                b.Click += (_, _) => i.Go();
                tabs.Children.Add(b);
            }
        }

        var list = new Panel { Children = { Classic ? new DockPanel { Children = { Docked(statusArea, Side.Top), pull } } : pull, newMessage } };
        if (!Classic)   // of frosted glass, as the search at the top, the list passing under both: afloat beside the new-message button in iOS, the whole width in the others
        {
            double round = Ios ? 30 : 0;
            var names = new Border { CornerRadius = new CornerRadius(round), BorderBrush = Line, BorderThickness = Ios ? new Thickness(1) : new Thickness(0, 1, 0, 0), Padding = Ios ? new Thickness(4) : new Thickness(8, 4), Child = tabs };
            Control bar = new Panel { Children = { new Frost(Floating, round, scroll), names } };
            if (Ios) { bar = Raised(bar, round); bar.Margin = new Thickness(16, 0, 88, 12); }
            bar.VerticalAlignment = VerticalAlignment.Bottom;
            list.Children.Add(bar);
            var top = new StackPanel { Children = { Header(), statusArea } };
            var head = new Panel { VerticalAlignment = VerticalAlignment.Top, Children = { new Frost(Ground, 0, scroll), top } };
            list.Children.Add(head);
            Thickness system = default;
            // The place the refresh's arrow comes down in, not the arrow itself: pulling sets the arrow's own position, over any margin.
            // At rest it would wait behind the glass, a smudge on it.
            Grid? spinner = null;
            pull.TemplateApplied += (_, e) =>
            {
                spinner = e.NameScope.Find<Grid>("PART_RefreshVisualizerPresenter");
                if (spinner is null || pull.Visualizer is not { } arrow) return;
                void Hide() => spinner.Opacity = arrow.GetValue(RefreshVisualizer.RefreshVisualizerStateProperty) == RefreshVisualizerState.Idle ? 0 : 1;
                arrow.PropertyChanged += (_, c) => { if (c.Property == RefreshVisualizer.RefreshVisualizerStateProperty) Hide(); };
                Hide();
                Room();
            };
            // What scrolls starts below the glass at the top, however tall it is now (a status comes and goes), and ends above the one at the bottom.
            // Padding, not a margin: pulling to refresh puts the content back at the very top, over any margin.
            void Room()
            {
                messages.Padding = new Thickness(0, head.Bounds.Height, 0, barHeight + system.Bottom + keyboard);
                if (spinner is not null) spinner.Margin = new Thickness(0, head.Bounds.Height, 0, 0);
            }
            head.SizeChanged += (_, _) => Room();
            Action<Thickness> edges = p =>
            {
                system = p;
                double lift = Ios ? Math.Max(12, p.Bottom) : 16 + barHeight + p.Bottom;
                top.Margin = new Thickness(0, p.Top, 0, 0);
                names.Height = Ios ? 60 : barHeight + p.Bottom;
                if (Ios) bar.Margin = new Thickness(16, 0, 88, lift); else names.Padding = new Thickness(8, 4, 8, 4 + p.Bottom);
                newMessage.Margin = new Thickness(16, 16, 16, lift);
                if (pane is not null) pane.Margin = new Thickness(0, p.Top, 0, p.Bottom);
                Room();
            };
            edges(default);
            room = edges;
        }
        Control content = Classic ? Page(Header(), list) : list;

        var rail = new StackPanel { Spacing = 12, Margin = new Thickness(0, 16) };
        var folders = new StackPanel();
        var paneTop = new StackPanel { Margin = new Thickness(16, 20, 16, 12) };
        // Always in sight under the folders, however many there are.
        var theme = Row(new DockPanel { Children = { Docked(Icon(IconPalette, 20, Ios ? Accent : null), Side.Left), new TextBlock { Text = T("Theme"), FontSize = 16, Margin = new Thickness(16, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center } } },
                        () => { drawer!.IsPaneOpen = false; OpenTheme(); }, new Thickness(16, 0));
        theme.Margin = new Thickness(8, 4);
        theme.Height = RowHeight;
        theme.CornerRadius = Corner(26);
        pane = new DockPanel
        {
            Children =
            {
                Docked(new Border { Width = 84, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = new ScrollViewer { Content = rail } }, Side.Left),
                Docked(paneTop, Side.Top),
                Docked(new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = theme }, Side.Bottom),
                new ScrollViewer { Content = folders },
            }
        };
        drawer = new SplitView { PaneBackground = Classic ? Pane : Brushes.Transparent, UseLightDismissOverlayMode = true, DisplayMode = SplitViewDisplayMode.Overlay, OpenPaneLength = 332,
                                 Pane = Classic ? pane : new Panel { Children = { new Frost(Pane, 0, scroll), pane } }, Content = content, Tag = room };
        var split = drawer;
        // A finger pushing the drawer left closes it, wherever it lands on it.
        Point? down = null;
        pane.Background = Brushes.Transparent;   // touched between its rows too
        pane.AddHandler(InputElement.PointerPressedEvent, (_, e) => down = e.GetPosition(split), RoutingStrategies.Tunnel, true);
        pane.AddHandler(InputElement.PointerReleasedEvent, (_, _) => down = null, RoutingStrategies.Tunnel, true);
        pane.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (down is not { } from) return;
            var by = e.GetPosition(split) - from;
            if (Math.Abs(by.Y) > 12 && Math.Abs(by.Y) > Math.Abs(by.X)) { down = null; return; }   // the folders scrolling
            if (by.X > -24 || -by.X < Math.Abs(by.Y) * 2) return;
            down = null;
            e.PreventGestureRecognition();
            e.Pointer.Capture(pane);   // not a tap on what is under it
            split.IsPaneOpen = false;
        }, RoutingStrategies.Tunnel, true);
        me.Click += (_, _) => { FillDrawer(); split.IsPaneOpen = true; };
        face.Click += (_, _) => { FillDrawer(); split.IsPaneOpen = true; };

        static List<Store.FolderRow> Folders(Account a) => Store.Folders(a.Id).OrderBy(f => Array.IndexOf(RoleOrder, f.Role) is var i and >= 0 ? i : RoleOrder.Length).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();

        // The tag, or all of them, on screen instead of a folder.
        static FolderNode? TagView() => flagged || !Tags.IsView(folderId) ? null : Tags.Node(S) is var all && all.Id == folderId ? all : all.Children.First(t => t.Id == folderId);

        void Fill()
        {
            if (Current() is not { } a) { ShowMain(note.Text, note.Error); return; }   // its last account gone
            var all = Folders(a);
            var f = all.FirstOrDefault(x => x.Id == folderId) ?? all.FirstOrDefault(x => x.Role == "inbox") ?? all.FirstOrDefault();

            me.Content = Classic ? AccountAvatar(a, 34) : Icon(IconMenu, 22);
            var query = Classic ? "" : search.Text?.Trim() ?? "";
            if (Classic) flagged = false;
            var tag = TagView();
            face.Content = AccountAvatar(a, 34);
            title.Text = query.Length > 0 ? T("Search") : flagged ? T("Flagged") : tag is not null ? tag.Name : f is null ? a.Title : FolderName(f);
            subtitle.Text = a.Email.Length > 0 ? a.Email : a.Title;

            statusArea.Children.Clear();
            if (available is { } update) statusArea.Children.Add(UpdateBanner(update));
            if (note.Text is { } n) statusArea.Children.Add(Status(n, note.Error));
            var (said, saidError, progress) = Mailer.Said(a.Id);
            // Why it can't sync, or a first sync under way. The check every few minutes isn't news: its line came and went, moving the list each time.
            if (said.Length > 0 && (saidError || progress is not null || !all.Any(x => x.Synced))) statusArea.Children.Add(Status(said, saidError));
            if (progress is double part)   // a first sync of thousands of messages: how far it has got
                statusArea.Children.Add(new Avalonia.Controls.ProgressBar { IsIndeterminate = part < 0, Minimum = 0, Maximum = 1, Value = Math.Max(0, part), Margin = new Thickness(0, 4) });

            if (!Classic) FillTabs(all, tag is null ? f : null);

            // A search, the flagged ones and the tagged ones go through all the account's folders but the bins.
            long[] places = query.Length > 0 || flagged || tag is not null ? [.. all.Where(x => x.Role is not ("spam" or "trash")).Select(x => x.Id)] : f is null ? [] : [f.Id];
            var msgs = places.Length == 0 ? [] : Store.List(places, query.Length == 0 && tag is not null ? Tags.Query(tag.Id) : query, flagged && query.Length == 0 ? Store.Quick.Flagged : Store.Quick.None, limit: 300);
            foreach (var m in msgs) m.ShowPlace = places.Length > 1;   // which folder each one is in
            empty.IsVisible = msgs.Count == 0;
            // The sync says something changed every few seconds: the rows are made again only if what they show did.
            var now = new HashCode();
            foreach (var m in msgs) { now.Add(m.Id); now.Add(m.Unread); now.Add(m.Flagged); now.Add(m.Folder); now.Add(m.Tags); }
            if (!swiping && (now.ToHashCode() != shown || rows.ItemsSource is null)) { shown = now.ToHashCode(); rows.ItemsSource = msgs; }

            if (split.IsPaneOpen) FillDrawer();   // otherwise when it opens
        }

        // The drawer: every account down the edge, the chosen one's folders beside.
        void FillDrawer()
        {
            if (Current() is not { } a) return;
            var all = Folders(a);
            var f = all.FirstOrDefault(x => x.Id == folderId) ?? all.FirstOrDefault(x => x.Role == "inbox") ?? all.FirstOrDefault();
            var unread = Store.UnreadCounts();
            rail.Children.Clear();
            foreach (var x in S.Accounts)
            {
                var pick = new Button { Width = 56, Height = 56, Padding = new Thickness(0), CornerRadius = new CornerRadius(28), HorizontalAlignment = HorizontalAlignment.Center,
                                        Background = Brushes.Transparent, BorderThickness = new Thickness(2.5), BorderBrush = x == a ? Accent : Brushes.Transparent,
                                        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Content = AccountAvatar(x, 44) };
                AutomationProperties.SetName(pick, x.Email.Length > 0 && x.Email != x.Title ? x.Title + ", " + x.Email : x.Title);
                ToolTip.SetTip(pick, x.Title);
                var acc = x;
                pick.Click += (_, _) => { accountId = acc.Id; Go(0, false); };
                // The name under it: two accounts can have the same initials, or be with the same service.
                var name = Text(x.Short(S.Accounts), 11, x == a ? FontWeight.SemiBold : FontWeight.Normal, x == a ? null : Grey, wrap: false);
                name.HorizontalAlignment = HorizontalAlignment.Center;
                name.Margin = new Thickness(4, 0);
                rail.Children.Add(new StackPanel { Children = { pick, name } });
            }
            var add = IconButton(IconAdd, T("Scan the code"), () => { split.IsPaneOpen = false; Scan(); });
            add.HorizontalAlignment = HorizontalAlignment.Center;
            add.BorderBrush = Grey;
            add.BorderThickness = new Thickness(1);
            rail.Children.Add(add);

            paneTop.Children.Clear();
            var picture = new Button { Width = 72, Height = 72, Padding = new Thickness(0), Background = Brushes.Transparent, CornerRadius = new CornerRadius(36), Margin = new Thickness(0, 0, 0, 12),
                                       Content = new Panel { Children = { AccountAvatar(a, 72),
                                           new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Accent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                                                        Child = Icon(IconCamera, 14, Classic ? Brushes.White : Ground) } } } };
            AutomationProperties.SetName(picture, T("Change picture"));
            picture.Click += (_, _) => { split.IsPaneOpen = false; ChangePicture(a); };
            paneTop.Children.Add(picture);
            paneTop.Children.Add(Text(a.Title, 20, FontWeight.SemiBold, wrap: false));
            if (a.Email.Length > 0 && a.Email != a.Title) paneTop.Children.Add(Text(a.Email, 14, color: Grey, wrap: false));

            var shownTag = TagView();
            Button Place(Control icon, string name, int count, bool on, Action go, double inset = 0)
            {
                var row = new DockPanel();
                if (count > 0) { var c = Text(count.ToString(), 14, FontWeight.SemiBold, Accent); c.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(Docked(c, Side.Right)); }
                row.Children.Add(Docked(icon, Side.Left));
                row.Children.Add(new TextBlock { Text = name, FontSize = 16, Margin = new Thickness(16, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                                                 FontWeight = on ? FontWeight.SemiBold : Material ? FontWeight.Medium : FontWeight.Normal });
                var b = Row(row, () => { split.IsPaneOpen = false; go(); }, new Thickness(16 + inset, 0, 16, 0));
                b.Margin = new Thickness(8, 1);
                b.Height = RowHeight;
                b.CornerRadius = Corner(26);
                if (on) { b.Background = Chosen; if (!Material) b.Foreground = Accent; }
                return b;
            }
            folders.Children.Clear();
            foreach (var x in all)
                folders.Children.Add(Place(Icon(FolderIcon(x.Role), 20, Ios ? Accent : null), FolderName(x), unread.GetValueOrDefault(x.Id), x == f && !flagged && shownTag is null, () => Go(x.Id, false)));

            // After the folders everyone has, before the account's own, which can be many.
            var tags = Tags.Node(S);
            var open = IconButton(IconChevron, T("Tags") + ", " + T("More"), () => { S.Expanded[tags.Key] = !tags.IsExpanded; S.Save(); FillDrawer(); }, Grey);
            open.Content = new PathIcon { Data = Shape(IconChevron), Width = 14, Height = 14, Foreground = Grey, RenderTransform = new RotateTransform(tags.IsExpanded ? -90 : 180) };
            open.Margin = new Thickness(0, 0, 8, 0);
            List<Control> tagRows = [new DockPanel { Children = { Docked(open, Side.Right), Place(Icon(IconTag, 20, Ios ? Accent : null), tags.Name, 0, shownTag?.Id == tags.Id, () => Go(tags.Id, false)) } }];
            if (tags.IsExpanded)
                foreach (var t in tags.Children)
                    tagRows.Add(Place(TagDot(t.Color), t.Name, 0, shownTag?.Id == t.Id, () => Go(t.Id, false), 28));
            folders.Children.InsertRange(all.Count(x => RoleOrder.Contains(x.Role)), tagRows);
        }
        typed.Tick += (_, _) => { typed.Stop(); Fill(); scroll.Offset = default; };
        search.TextChanged += (_, _) => { clear.IsVisible = !string.IsNullOrEmpty(search.Text); typed.Stop(); typed.Start(); };
        unsearch = () =>
        {
            if (string.IsNullOrEmpty(search.Text) && !flagged && TagView() is null) return false;
            if (string.IsNullOrEmpty(search.Text) && TagView() is not null) folderId = 0;
            flagged = false; search.Text = ""; Fill();
            return true;
        };
        Fill();
        Show(drawer, push: false, Fill);
    }

    static T Docked<T>(T c, Side side) where T : Control { DockPanel.SetDock(c, side); return c; }

    static Account? Current() => S.Accounts.FirstOrDefault(a => a.Id == accountId) ?? S.Accounts.FirstOrDefault();

    static Control TagDot(string color) => new Avalonia.Controls.Shapes.Ellipse { Width = 12, Height = 12, Fill = Brush.Parse(color), VerticalAlignment = VerticalAlignment.Center };

    static Control TagChip(string key) => new Border { CornerRadius = new CornerRadius(6), Background = Brush.Parse(Tags.Color(key)), Padding = new Thickness(6, 1), MaxWidth = 130, VerticalAlignment = VerticalAlignment.Center,
                                                       Child = Text(Tags.Name(key), 11, color: Brushes.White, wrap: false) };

    static Control MessageRow(Msg m)
    {
        var weight = m.Unread ? FontWeight.Bold : FontWeight.Normal;
        var top = new DockPanel();
        top.Children.Add(Docked(Text(When(m.Date), 12, weight, m.Unread ? Accent : Grey, wrap: false), Side.Right));
        if (m.Unread && Classic) top.Children.Add(Docked(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Accent, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }, Side.Left));
        top.Children.Add(Text(m.Sender, Classic ? 15 : 16, Ios ? FontWeight.SemiBold : weight, wrap: false));
        if (m.Place is { Length: > 0 } place)
        {
            var chip = new Border { CornerRadius = new CornerRadius(6), Background = Label, Padding = new Thickness(6, 1), Margin = new Thickness(6, 0), MaxWidth = 130, VerticalAlignment = VerticalAlignment.Center, Child = Text(place, 11, color: LabelInk, wrap: false) };
            top.Children.Insert(1, Docked(chip, Side.Right));
        }
        if (m.HasAttachments && !Classic) { var clip = Icon(IconClip, 14, Grey); clip.Margin = new Thickness(6, 0); top.Children.Insert(1, Docked(clip, Side.Right)); }
        var bottom = new DockPanel();
        var star = Icon(IconStar, 18, m.Flagged ? Gold : Line, filled: true);
        star.Margin = new Thickness(8, 0, 0, 0);
        star.IsVisible = Classic || m.Flagged;
        bottom.Children.Add(Docked(star, Side.Right));
        var subject = Text(m.ShownSubject, Classic ? 14 : 15, Ios ? FontWeight.Normal : weight, wrap: false);
        var under = new DockPanel { HorizontalSpacing = 6 };   // the tags, then how the message starts
        foreach (var key in m.TagList) under.Children.Add(Docked(TagChip(key), Side.Left));
        under.Children.Add(Text(m.Preview, Classic ? 13 : 14, color: Grey, wrap: false));
        bottom.Children.Add(new StackPanel { Spacing = Classic ? 0 : 3, Children = { subject, under } });
        var avatar = Avatar(m.Sender, Classic || Ios ? 36 : 44);
        avatar.VerticalAlignment = Classic ? VerticalAlignment.Center : VerticalAlignment.Top;
        var row = new DockPanel { Children = { Docked(avatar, Side.Left),
                                               new StackPanel { Margin = new Thickness(12, 0, 0, 0), Spacing = Classic ? 1 : 3, Children = { top, bottom } } } };
        var face = new Panel { Children = { new Border { Padding = new Thickness(0, Classic ? 9 : Ios ? 10 : 12), Child = row } } };
        // Lines between rows in the first theme and, from the text on, in iOS; the others keep them apart by room. The flat ones put the unread dot in the margin, Material leaves it to the bold.
        if (Classic) face.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(0, 0, -12, 0), VerticalAlignment = VerticalAlignment.Bottom });
        if (Ios) face.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(52, 0, -16, 0), VerticalAlignment = VerticalAlignment.Bottom });
        if (m.Unread && !Classic && !Material) face.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Accent, Margin = new Thickness(-14, Ios ? 24 : 30, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
        var b = Row(face, () => OpenMessage(m), new Thickness(Classic ? 12 : 20, 0, Classic ? 12 : 16, 0));
        b.MinHeight = 0;
        b.Background = Ground;   // the slide shows colour only beside it
        // No grey flash under the finger while scrolling or sliding: the row keeps its colour when touched.
        foreach (var key in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" })
            b.Resources[key] = Ground;
        AutomationProperties.SetName(b, (m.Unread ? T("Unread") + ", " : "") + (m.Flagged ? T("Flagged") + ", " : "") + m.Sender + ", " + m.ShownSubject + ", " + When(m.Date) + (m.Place.Length > 0 ? ", " + m.Place : "") + string.Concat(m.TagList.Select(k => ", " + Tags.Name(k))));
        return Swipeable(b, () => _ = Mailer.Archive([m]), () => Mailer.Delete([m]));
    }

    static string When(DateTimeOffset d)
    {
        var t = d.LocalDateTime;
        return t.Date == DateTime.Today ? t.ToString("t") : t.Date == DateTime.Today.AddDays(-1) ? T("Yesterday")
             : t > DateTime.Today.AddDays(-6) ? t.ToString("ddd") : t.Year == DateTime.Today.Year ? t.ToString("d MMM") : t.ToString("d");
    }

    static Control Welcome()
    {
        var scan = new Button { Content = T("Scan the code"), Classes = { "accent" }, Padding = new Thickness(24, 12), MinHeight = 48, CornerRadius = new CornerRadius(24), HorizontalAlignment = HorizontalAlignment.Center };
        scan.Click += (_, _) => Scan();
        var body = new StackPanel { Margin = new Thickness(32), Spacing = 16, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border { Width = 88, Height = 88, CornerRadius = new CornerRadius(44), Background = Chosen, HorizontalAlignment = HorizontalAlignment.Center, Child = Icon(IconMail, 40, Accent) },
                new TextBlock { Text = "Mail Labs", FontSize = 28, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = T("In Mail Labs on your computer, open Settings, then Accounts, and choose Send to phone. Scan the code it shows with this phone."),
                                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 16, Foreground = Grey },
                scan,
            } };
        if (note.Text is { } n) { var s = Status(n, note.Error); s.TextAlignment = TextAlignment.Center; body.Children.Add(s); }
        return new ScrollViewer { Content = body };
    }

    static void Scan()
    {
        if (MainActivity.Current is not { } activity) return;
        var options = new Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScannerOptions.Builder()
            .SetBarcodeFormats(Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode.FormatQrCode).Build();
        Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScanning.GetClient(activity, options).StartScan()
            .AddOnSuccessListener(new Done(result =>
            {
                if ((result as Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode)?.RawValue is { } code) Dispatcher.UIThread.Post(() => Receive(code));
            }))
            .AddOnFailureListener(new Done(failure => Dispatcher.UIThread.Post(() =>
                ShowMain(failure?.ToString() is { } why && why.Contains("download", StringComparison.OrdinalIgnoreCase)
                    ? T("Google Play services is still installing the code scanner. Try again in a minute.")   // the first scan on a phone
                    : T("The camera couldn't scan: {0}", failure?.ToString() ?? "?"), true))));
    }

    sealed class Done(Action<Java.Lang.Object?> then) : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener, Android.Gms.Tasks.IOnFailureListener
    {
        public void OnSuccess(Java.Lang.Object? result) => then(result);
        public void OnFailure(Java.Lang.Exception e) => then(new Java.Lang.String(e.Message ?? "?"));
    }

    /// <summary>What the scanned code leads to: the accounts fetched from the computer that shows it, kept, and synced.</summary>
    public static async void Receive(string code)
    {
        if (root is null) return;
        ShowMain(T("Getting the accounts…"));
        string unreadable = T("What the computer sent couldn't be read. Show a new code and scan again.");
        string? problem;
        try
        {
            var data = await Transfer.Fetch(code, default);
            foreach (var a in Transfer.Unpack(data))
            {
                S.Accounts.RemoveAll(x => x.Id == a.Id);   // scanned again: the newer one
                S.Accounts.Add(a);
                Mailer.Restart(a);
            }
            S.Save();
            problem = null;
        }
        catch (FormatException) when (!code.StartsWith("MAILLABS1:")) { problem = T("This isn't a Mail Labs code."); }
        catch (FormatException) { problem = unreadable; }
        catch (IOException) { problem = T("The computer couldn't be reached. Check that the phone is on the same Wi-Fi network, then show a new code and scan again."); }
        catch (CryptographicException) { problem = unreadable; }
        ShowMain(problem, problem is not null);
    }

#if DEBUG
    public static void ImportForTest(string file)
    {
        if (S.Accounts.FirstOrDefault(a => a.Kind == "local") is not { } local)
        {
            S.Accounts.Add(local = new Account { Kind = "local", Name = "Test" });
            S.Save();
            Mailer.Restart(local);
        }
        Import.Eml([file], Store.FolderByRole(local.Id, "inbox")!.Id);
        Store.Touch(0);
    }
#endif

    // ---- a message ----

    /// <summary>From a notification: its message, over whatever is open (a mail being written stays under it); gone meanwhile, the app alone. From the one over several: the list they are in.</summary>
    public static void OpenById(long id, bool list) => Dispatcher.UIThread.Post(() =>
    {
        if (root is null || Store.Message(id) is not { } m || Mailer.AccountOf(m.Folder) is not { } a) return;
        if (drawer is not null && root.Content == drawer)   // going back finds the list it is in
        {
            (accountId, folderId, flagged) = (a.Id, m.Folder, false);
            unsearch?.Invoke();
            refresh?.Invoke();
        }
        if (!list) OpenMessage(m);
    }, DispatcherPriority.Background);

    static async void OpenMessage(Msg m)
    {
        Background.Read(m.Id);
        var head = new StackPanel { Margin = new Thickness(16, 4, 16, 12), Spacing = 12 };
        head.Children.Add(Text(m.ShownSubject, Classic ? 17 : Material ? 24 : Ios ? 22 : 20, Material ? FontWeight.Normal : Ios ? FontWeight.Bold : FontWeight.SemiBold));
        var who = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                                   Children = { Text(m.Sender, 16, FontWeight.SemiBold, wrap: false), Text(m.FromAddr + " · " + m.Date.LocalDateTime.ToString("g"), 13, color: Grey, wrap: false) } };
        Control sender = new DockPanel { Children = { Docked(Avatar(m.Sender, 40), Side.Left), who } };
        head.Children.Add(Modern ? new Border { BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10), Child = sender } : sender);
        var chips = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        void ShowTags() { chips.Children.Clear(); chips.Children.AddRange(m.TagList.Select(TagChip)); chips.IsVisible = chips.Children.Count > 0; }
        ShowTags();
        head.Children.Add(chips);
        var loading = Status(T("Loading…"));
        var place = new ContentControl { Content = new Border { Padding = new Thickness(16, 8), Child = loading } };
        var notes = new StackPanel { Margin = new Thickness(16, 8), Spacing = 6, IsVisible = false };

        var account = Mailer.AccountOf(m.Folder);
        MimeMessage? mime = null;
        // As in Outlook: answering along the bottom, where the thumb is; keeping, deleting and the rest at the top.
        Button Answer(string icon, string name, ComposeMode mode)
        {
            var b = new Button { Height = 44, CornerRadius = Corner(22), Padding = new Thickness(12, 0), Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
                                 Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(icon, 16), new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center } } } };
            if (!Classic)   // the three share the width
            {
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                b.HorizontalContentAlignment = HorizontalAlignment.Center;
                b.Padding = new Thickness(4, 0);
                b.Background = Material ? Chosen : Ground;
                if (Modern) { b.BorderBrush = Line; b.BorderThickness = new Thickness(1); }
            }
            if (Ios) { b = IconButton(icon, name, () => { }, Accent); b.HorizontalAlignment = HorizontalAlignment.Center; }
            b.Click += (_, _) => { if (account is not null && mime is not null) Compose(account, mime, mode, m); };
            return b;
        }
        // Quick reply: a line of text sent to the sender at once, the message quoted under it as Reply would.
        var quick = new TextBox { PlaceholderText = T("Quick reply"), FontSize = 15, MinHeight = 40, MaxHeight = 120, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                                  CornerRadius = Corner(20), Padding = new Thickness(14, 9), VerticalContentAlignment = VerticalAlignment.Center };
        var quickStatus = Status("");
        quickStatus.IsVisible = false;
        Button? quickSend = null;
        quickSend = IconButton(IconSend, T("Send"), async () =>
        {
            if (account is null || mime is null || string.IsNullOrWhiteSpace(quick.Text)) return;
            quickSend!.IsEnabled = false;
            quickStatus.IsVisible = true; quickStatus.Foreground = Grey; quickStatus.Text = T("Sending…");
            if (await Outbox.SendNow(account, ReplyTo(account, mime, quick.Text.Trim())) is { } error)
            { quickStatus.Text = T("Not sent: {0}", error); quickStatus.Foreground = Red; quickSend.IsEnabled = true; return; }
            Mailer.SetFlag([m], MF.Answered, true);
            quick.Text = "";
            quickStatus.Text = T("Sent");
            quickSend.IsEnabled = true;
        }, Accent);
        Button keep = IconButton(IconArchive, T("Archive"), () => { _ = Mailer.Archive([m]); Back(); }, Ios ? Accent : null), bin = IconButton(IconDelete, T("Delete"), () => { Mailer.Delete([m]); Back(); }, Ios ? Accent : null);
        Button[] three = [Answer(IconReply, T("Reply"), ComposeMode.Reply), Answer(IconReplyAll, T("Reply all"), ComposeMode.ReplyAll), Answer(IconForward, T("Forward"), ComposeMode.Forward)];
        Panel actions = Classic ? new StackPanel { Orientation = Orientation.Horizontal } : new UniformGrid { Rows = 1 };
        if (Ios) { keep.HorizontalAlignment = bin.HorizontalAlignment = HorizontalAlignment.Center; actions.Children.AddRange([keep, bin]); }   // all in one capsule at the bottom
        actions.Children.AddRange(three);
        var answers = new StackPanel { Margin = new Thickness(12, 8, 8, 10), Spacing = 8, Children =
        {
            Ios ? new Border { Background = Line, CornerRadius = new CornerRadius(26), Padding = new Thickness(4, 2), Margin = new Thickness(0, 0, 4, 0), Child = actions } : actions,
            new DockPanel { Children = { Docked(quickSend, Side.Right), quick } },
            quickStatus,
        } };

        bool inSpamFolder = Store.Folder(m.Folder)?.Role == "spam";
        var menu = new MenuFlyout();
        void Item(string name, Action act) { var i = new MenuItem { Header = name, FontSize = 16, MinHeight = 48 }; i.Click += (_, _) => act(); menu.Items.Add(i); }
        Item(T("Mark as unread"), () => { Mailer.SetFlag([m], MF.Seen, false); Back(); });
        Item(m.Flagged ? T("Unflag") : T("Flag"), () => { Mailer.SetFlag([m], MF.Flagged, !m.Flagged); Back(); });
        Item(inSpamFolder ? T("Not spam") : T("Spam"), () => { Back(); _ = Mailer.MarkSpam([m], !inSpamFolder); });
        menu.Items.Add(new Separator());
        foreach (var (key, name, color) in Tags.Standard)
        {
            var i = new MenuItem { FontSize = 16, MinHeight = 48, Icon = TagDot(color) };
            void Say() => i.Header = (m.TagList.Contains(key) ? "✓ " : "") + T(name);
            Say();
            i.Click += (_, _) => { Mailer.SetTag([m], key, !m.TagList.Contains(key)); Say(); ShowTags(); };
            menu.Items.Add(i);
        }
        var more = IconButton(IconMore, T("More"), () => { });
        more.Flyout = menu;
        // The message is the system's own web view, drawn over anything of the app's: out of the way while the menu is open.
        menu.Opened += (_, _) => place.IsVisible = false;
        menu.Closed += (_, _) => place.IsVisible = true;
        var bar = Bar(IconButton(Ios ? IconChevron : IconBack, T("Back"), Back, Ios ? Accent : null), new Border(), Ios ? [more] : [keep, bin, more]);
        var foot = new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = answers };
        var line = new Border { Height = 1, Background = Line };
        var behind = Classic ? null : new WebBehind();
        if (behind is null) Show(Page(bar, new DockPanel { Children = { Docked(head, Side.Top), Docked(line, Side.Top), Docked(notes, Side.Top), place } }, foot));
        Action? again = null;
        if (behind is not null) Show(Glazed(new StackPanel { Children = { bar, head, notes, line } }, place, foot, behind.Above, behind.Below, (top, below) =>
        {
            if (place.Content is Border wait) wait.Padding = new Thickness(16, top + 8, 16, 8);
            bool moved = Math.Abs(behind.Top - top) > 0.5;
            behind.Room(top, below);
            if (moved) again?.Invoke();   // the room for the bars is in the page: one drawn for others starts behind these
        }));

        mime = await Mailer.LoadBody(m);
        if (mime is null) { loading.Text = T("This message can't be loaded now. Check the connection and try again."); return; }
        if (m.Unread) Mailer.MarkRead([m]);
        bool inSpam = Store.Folder(m.Folder)?.Role == "spam";
        // As on the computer: pictures from the web wait for a yes (or a sender always trusted), and tracking pixels
        // stay out even then.
        bool hasRemote = mime.HtmlBody is { } h && Html.HasRemote(h);
        bool remote = !inSpam && hasRemote && Trusted(m.FromAddr);
        int trackers = mime.HtmlBody is { } hb ? Html.Trackers(hb) : 0;
        var web = new NativeWebView();
        bool own = true;
        web.NavigationStarted += (_, e) =>
        {
            // Only the page given here; a link goes to the phone's browser, never inside the reader.
            if (e.Request is not { } u || (own && u.Scheme is "about" or "data") || u.Host == "mail.local") return;
            e.Cancel = true;
            if (u.Scheme is "http" or "https" or "mailto") _ = TopLevel.GetTopLevel(root)?.Launcher.LaunchUriAsync(u);
        };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.NavigationCompleted += (_, _) => { own = false; behind?.Settle(); };
        // Once the bars have their height: the message starts below the ones it passes behind.
        void Draw() => Dispatcher.UIThread.Post(() =>
        {
            own = true;
            // A phone's width, not a desktop page shrunk to fit it.
            var page = Html.StandalonePage(mime, remote).Replace("<head>", "<head><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
                // A newsletter laid out for a desktop's width: its tables and pictures brought in to the phone's.
                // Said thrice to weigh more than the mail's own "html, body { padding: 0 !important }", which many newsletters have.
                + (behind is null ? "" : FormattableString.Invariant($"<style>:root:root:root{{padding:{behind.Top:0}px 0 {behind.Bottom:0}px!important}}</style>"))
                + "<style>table{max-width:100%!important;width:auto!important}td,th{max-width:100vw}img{max-width:100%!important;height:auto!important}body{overflow-wrap:anywhere}</style>");
            web.NavigateToString(page, new Uri("https://mail.local/"));
        }, DispatcherPriority.Background);

        if (trackers > 0) notes.Children.Add(Text(N(trackers, "Tracking pixel blocked", "{0} tracking pixels blocked"), 13, color: Grey));
        if (hasRemote && !remote && !inSpam)
        {
            var load = new Button { Content = T("Load images"), Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = Corner(22) };
            var always = new Button { Content = T("Always from {0}", m.FromAddr), Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = Corner(22) };
            var banner = new Border { Background = Chosen, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10),
                                      Child = new StackPanel { Spacing = 8, Children = { Text(T("Images from the web are blocked.")), new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { load, always } } } } };
            void Loaded() { remote = true; notes.Children.Remove(banner); notes.IsVisible = notes.Children.Count > 0; Draw(); }
            load.Click += (_, _) => Loaded();
            always.Click += (_, _) =>
            {
                if (!Trusted(m.FromAddr)) { S.TrustedSenders.Add(m.FromAddr); S.Save(); }
                Loaded();
            };
            notes.Children.Add(banner);
        }
        notes.IsVisible = notes.Children.Count > 0;
        behind?.Follow(web);
        place.Content = web;
        Draw();
        again = Draw;
    }

    /// <summary>
    /// The message passing behind the glass of its page. It is drawn by the system's web view, which stands over everything
    /// of the app's: under the bars it is cut away, small pictures of what would be there go into the glass, and a finger
    /// landing there is handed on to the bars.
    /// </summary>
    sealed class WebBehind
    {
        const int Small = 8;   // the pictures' scale: they are blurred anyway
        public readonly Frost Above = new(Ground, 0), Below = new(Ground, 0);
        public double Top { get; private set; }
        public double Bottom { get; private set; }
        Android.Webkit.WebView? view;
        double scale = 1;
        Android.Graphics.Bitmap? whole;   // the web view as it stands, kept from one picture to the next

        public void Follow(NativeWebView web)
        {
            void Found()
            {
                if (view is not null || web.TryGetPlatformHandle() is not Avalonia.Platform.IAndroidWebViewPlatformHandle handle) return;
                view = Java.Lang.Object.GetObject<Android.Webkit.WebView>(handle.WebKitWebView, Android.Runtime.JniHandleOwnership.DoNotTransfer);
                if (view is null) return;
                scale = TopLevel.GetTopLevel(web)?.RenderScaling ?? 1;
                // Not at every frame: drawing the page once more takes longer than one has at 120 Hz, and behind a blur 30 a second look the same.
                bool waiting = false;
                view.ScrollChange += (_, _) =>
                {
                    if (waiting) return;
                    waiting = true;
                    DispatcherTimer.RunOnce(() => { waiting = false; Reflect(); }, TimeSpan.FromMilliseconds(33));
                };
                view.LayoutChange += (_, _) => Cut();
                bool passing = false;
                view.Touch += (_, e) =>
                {
                    e.Handled = false;
                    if (e.Event is not { } touch) return;
                    if (touch.ActionMasked == Android.Views.MotionEventActions.Down) passing = view.ClipBounds is { } seen && (touch.GetY() < seen.Top || touch.GetY() >= seen.Bottom);
                    if (!passing) return;
                    e.Handled = true;
                    Pass(touch);
                };
                Cut();
                Settle();
            }
            web.AdapterCreated += (_, _) => Found();
        }

        public void Room(double top, double bottom)
        {
            (Top, Bottom) = (top, bottom);
            Cut();
        }

        void Cut()
        {
            if (view is not { Width: > 0, Height: > 0 }) return;
            int top = (int)Math.Round(Top * scale), bottom = view.Height - (int)Math.Round(Bottom * scale);
            view.ClipBounds = new Android.Graphics.Rect(0, top, view.Width, Math.Max(top, bottom));
            Reflect();
        }

        /// <summary>A page and its pictures come in over a moment, and the web view doesn't say when they are drawn.</summary>
        public void Settle()
        {
            foreach (int ms in new[] { 60, 250, 700, 1500, 3000 }) DispatcherTimer.RunOnce(Reflect, TimeSpan.FromMilliseconds(ms));
        }

        void Reflect()
        {
            if (view is not { Width: > 0, Height: > 0, IsAttachedToWindow: true }) return;
            // All of it, at its own size: drawn onto a canvas of another size or scale, the web view takes that for its window
            // and counts the finger's way more than once, so that the message runs ahead of it.
            if (whole is null || whole.Width != view.Width || whole.Height != view.Height)
            {
                whole?.Dispose();
                whole = Android.Graphics.Bitmap.CreateBitmap(view.Width, view.Height, Android.Graphics.Bitmap.Config.Argb8888!);
            }
            using (var canvas = new Android.Graphics.Canvas(whole))
            {
                canvas.Translate(-view.ScrollX, -view.ScrollY);
                view.Draw(canvas);
            }
            Above.Picture = Part(0, Top * scale);
            Below.Picture = Part(view.Height - Bottom * scale, Bottom * scale);
        }

        SkiaSharp.SKImage Part(double from, double height)
        {
            using var bits = Android.Graphics.Bitmap.CreateBitmap(Math.Max(1, whole!.Width / Small), Math.Max(1, (int)(height / Small)), Android.Graphics.Bitmap.Config.Argb8888!);
            using var canvas = new Android.Graphics.Canvas(bits);
            canvas.Scale(1f / Small, 1f / Small);
            canvas.DrawBitmap(whole, 0, (float)-from, null);
            var at = bits.LockPixels();
            try { return SkiaSharp.SKImage.FromPixelCopy(new SkiaSharp.SKImageInfo(bits.Width, bits.Height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul), at, bits.RowBytes); }
            finally { bits.UnlockPixels(); }
        }

        /// <summary>To the surface the app draws on, which stands beside the web view or one of its parents.</summary>
        void Pass(Android.Views.MotionEvent touch)
        {
            for (var p = view!.Parent as Android.Views.ViewGroup; p is not null; p = p.Parent as Android.Views.ViewGroup)
                for (int i = 0; i < p.ChildCount; i++)
                    if (p.GetChildAt(i) is Android.Views.SurfaceView surface)
                    {
                        int[] web = new int[2], app = new int[2];
                        view.GetLocationInWindow(web);
                        surface.GetLocationInWindow(app);
                        using var moved = Android.Views.MotionEvent.Obtain(touch)!;
                        moved.OffsetLocation(web[0] - app[0], web[1] - app[1]);
                        surface.DispatchTouchEvent(moved);
                        return;
                    }
        }
    }

    static bool Trusted(string addr) => S.TrustedSenders.Any(t => t.StartsWith('@') ? addr.EndsWith(t, StringComparison.OrdinalIgnoreCase) : addr.Equals(t, StringComparison.OrdinalIgnoreCase));

    // ---- a new message ----

    static TextBox Field(string name, string? watermark = null)
    {
        var t = new TextBox { PlaceholderText = watermark, BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 16, MinHeight = 48, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(t, name);
        return t;
    }

    static Control Labelled(string label, Control field) =>
        new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(16, 0, 8, 0),
                     Child = new DockPanel { Children = { Docked(new TextBlock { Text = label, Foreground = Grey, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, MinWidth = 64 }, Side.Left), field } } };

    const string MobileSignature = "\n\n--\nSent from Mail Labs Mobile";

    static string Quote(MimeMessage original) =>
        T("On {0:f}, {1} wrote:", original.Date.ToLocalTime(), original.From.ToString()) + "\n"
        + string.Join("\n", Html.BodyText(original).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(l => "> " + l));   // no empty quoted lines

    /// <summary>A plain reply to the sender, for Quick reply: threaded under the original, with the signature and the quote.</summary>
    static MimeMessage ReplyTo(Account a, MimeMessage original, string text)
    {
        var subj = original.Subject ?? "";
        var m = new MimeMessage { Subject = Regex.IsMatch(subj, @"^\s*re\s*:", RegexOptions.IgnoreCase) ? subj : "Re: " + subj,
                                  Body = new TextPart("plain") { Text = text + MobileSignature + "\n\n" + Quote(original) } };
        m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
        m.To.AddRange(original.ReplyTo.Mailboxes.Any() ? original.ReplyTo.Mailboxes : original.From.Mailboxes);
        if (original.MessageId is { } id)
        {
            m.InReplyTo = id;
            foreach (var r in original.References) m.References.Add(r);
            m.References.Add(id);
        }
        return m;
    }

    static void Compose(Account a, MimeMessage? original, ComposeMode mode = ComposeMode.New, Msg? answered = null)
    {
        var to = Field(T("To"));
        var cc = Field(T("Cc"));
        var subject = Field(T("Subject"), T("Subject"));
        var text = Field(T("Message"), T("Message"));
        text.AcceptsReturn = true;
        text.TextWrapping = TextWrapping.Wrap;
        text.MinHeight = 240;
        text.VerticalContentAlignment = VerticalAlignment.Top;
        text.Padding = new Thickness(16, 12);
        List<MimeEntity> attached = [];
        if (original is not null)
        {
            var subj = original.Subject ?? "";
            if (mode == ComposeMode.Forward)
            {
                subject.Text = Regex.IsMatch(subj, @"^\s*fwd?\s*:", RegexOptions.IgnoreCase) ? subj : "Fwd: " + subj;
                text.Text = MobileSignature + "\n\n" + T("---------- Forwarded message ----------") + "\n" + T("From: {0}", original.From.ToString()) + "\n" + T("Date: {0:f}", original.Date.ToLocalTime())
                          + "\n" + T("Subject: {0}", subj) + "\n" + T("To: {0}", original.To.ToString()) + "\n\n" + Html.BodyText(original);
                attached = [.. original.Attachments.Where(x => !AttachmentIndex.CryptoPart(x))];
            }
            else
            {
                // As the computer does it (ComposeWindow): Reply All leaves out this account's own addresses.
                var toList = (original.ReplyTo.Mailboxes.Any() ? original.ReplyTo.Mailboxes : original.From.Mailboxes).ToList();
                if (mode == ComposeMode.ReplyAll)
                {
                    toList.AddRange(original.To.Mailboxes.Where(x => !a.Owns(x.Address)));
                    cc.Text = string.Join(", ", original.Cc.Mailboxes.Where(x => !a.Owns(x.Address)).Select(x => x.Address));
                }
                if (toList.All(x => a.Owns(x.Address)) && original.To.Mailboxes.Any()) toList = [.. original.To.Mailboxes];
                to.Text = string.Join(", ", toList.Select(x => x.Address).Distinct(StringComparer.OrdinalIgnoreCase));
                subject.Text = Regex.IsMatch(subj, @"^\s*re\s*:", RegexOptions.IgnoreCase) ? subj : "Re: " + subj;
                text.Text = MobileSignature + "\n\n" + Quote(original);
            }
        }
        if (original is null) text.Text = MobileSignature;
        var status = Status("");
        status.Margin = new Thickness(16, 8);
        var files = new StackPanel();
        foreach (var x in attached)
            files.Children.Add(Labelled(T("Attachment"), new TextBlock { Text = (x as MimePart)?.FileName ?? "attachment", FontSize = 15, VerticalAlignment = VerticalAlignment.Center, MinHeight = 48, Padding = new Thickness(10, 14), TextTrimming = TextTrimming.CharacterEllipsis }));
        var ccRow = Labelled(T("Cc"), cc);
        ccRow.IsVisible = mode != ComposeMode.Reply || (cc.Text ?? "").Length > 0;
        var form = new StackPanel
        {
            Children =
            {
                Labelled(T("From"), new TextBlock { Text = a.Email, FontSize = 16, VerticalAlignment = VerticalAlignment.Center, MinHeight = 48, Padding = new Thickness(10, 13), TextTrimming = TextTrimming.CharacterEllipsis }),
                Labelled(T("To"), to), ccRow, Labelled(T("Subject"), subject), files, status, text,
            }
        };
        Button? send = null;
        send = IconButton(IconSend, T("Send"), async () =>
        {
            InternetAddressList? ccList = null;
            if (!InternetAddressList.TryParse(to.Text ?? "", out var toList) || !toList.Mailboxes.Any()
                || ((cc.Text ?? "").Trim().Length > 0 && !InternetAddressList.TryParse(cc.Text!, out ccList)))
            { status.Text = T("Write at least one address in To."); status.Foreground = Red; return; }
            var plain = new TextPart("plain") { Text = text.Text ?? "" };
            MimeEntity body = plain;
            if (attached.Count > 0) { var mixed = new Multipart("mixed") { plain }; foreach (var x in attached) mixed.Add(x); body = mixed; }
            var m = new MimeMessage { Subject = subject.Text ?? "", Body = body };
            m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
            m.To.AddRange(toList);
            if (ccList is not null) m.Cc.AddRange(ccList);
            if (mode != ComposeMode.Forward && original?.MessageId is { } id)
            {
                m.InReplyTo = id;
                foreach (var r in original.References) m.References.Add(r);
                m.References.Add(id);
            }
            send!.IsEnabled = false;
            status.Foreground = Grey;
            status.Text = T("Sending…");
            if (await Outbox.SendNow(a, m) is { } error) { status.Text = T("Not sent: {0}", error); status.Foreground = Red; send.IsEnabled = true; return; }
            if (answered is not null) Mailer.SetFlag([answered], mode == ComposeMode.Forward ? MF.Forwarded : MF.Answered, true);
            Back();
        }, Accent);
        string title = mode switch { ComposeMode.Reply => T("Reply"), ComposeMode.ReplyAll => T("Reply all"), ComposeMode.Forward => T("Forward"), _ => T("New message") };
        Show(Page(Bar(IconButton(IconClose, T("Close"), Back), Heading(title), send),
                  new ScrollViewer { Content = form }));
    }
}
