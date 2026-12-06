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
    static long folderId;
    static (string? Text, bool Error) note;   // what the last scan came to, until the next

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        // One blue throughout, Outlook's, rather than whatever colour the phone's wallpaper gave the system.
        foreach (var (key, c) in new[] { ("SystemAccentColor", 0x0f6cbd), ("SystemAccentColorDark1", 0x115ea3), ("SystemAccentColorDark2", 0x0f548c), ("SystemAccentColorDark3", 0x0c3b5e),
                                         ("SystemAccentColorLight1", 0x2886de), ("SystemAccentColorLight2", 0x479ef5), ("SystemAccentColorLight3", 0x62abf5) })
            Resources[key] = Color.FromUInt32(0xff000000 | (uint)c);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        S = Background.Boot();
        if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = root = new ContentControl();
            root[!Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemRegionBrush");   // the theme's own, light or dark with the phone
            root.AttachedToVisualTree += (_, _) =>
            {
                if (TopLevel.GetTopLevel(root) is { } top) top.BackRequested += (_, e) =>
                {
                    if (drawer is { IsPaneOpen: true } && root.Content == drawer) { e.Handled = true; drawer.IsPaneOpen = false; }
                    else if (back.Count > 0) { e.Handled = true; Back(); }
                };
            };
            ShowMain();
            WatchUpdates();
        }
        // Changes come from the sync's threads; the page on screen is drawn again once they settle.
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        settle.Tick += (_, _) => { settle.Stop(); refresh?.Invoke(); };
        void Changed() => Dispatcher.UIThread.Post(() => { settle.Stop(); settle.Start(); });
        Store.Changed += _ => Changed();
        Mailer.Status += (_, _, _, _) => Changed();
        base.OnFrameworkInitializationCompleted();
    }

    // ---- updates, from the GitHub release: checked 3 s after starting and every hour, installed with the person's yes ----

    static Updater.Release? available;
    static int? downloaded;   // percent, while the new package comes

    static async void WatchUpdates()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        while (true)
        {
            try { if (await Updater.Check(false) is { } r) { available = r; refresh?.Invoke(); } }
            catch (Exception e) when (Updater.Failed(e)) { }   // offline, or a release without the phone's package: next hour
            await Task.Delay(TimeSpan.FromHours(1));
        }
    }

    static async void Update()
    {
        if (available is not { } r || downloaded is not null) return;
        downloaded = 0;
        refresh?.Invoke();
        try
        {
            var path = await Updater.Download(r, new Progress<double>(p => { if ((int)(p * 100) != downloaded) { downloaded = (int)(p * 100); refresh?.Invoke(); } }), default);
            // The system's installer takes it from here: it asks, once, to allow installs from Mail Labs, then to update.
            var context = Android.App.Application.Context;
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".updates", new Java.IO.File(path));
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
            var install = new Button { Content = T("Install"), Classes = { "accent" }, Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = new CornerRadius(22) };
            install.Click += (_, _) => Update();
            box.Children.Add(install);
        }
        return new Border { Background = Chosen, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10), Margin = new Thickness(0, 4, 0, 8), Child = box };
    }

    static void Show(Control page, bool push = true, Action? redraw = null)
    {
        if (root is null) return;
        if (push && root.Content is Control now) back.Push((now, refresh));
        root.Content = page;
        refresh = redraw;
    }

    static void Back()
    {
        if (root is null || back.Count == 0) return;
        (root.Content, refresh) = back.Pop();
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

    static readonly IBrush Grey = new SolidColorBrush(Color.FromRgb(0x80, 0x84, 0x8b)), Red = new SolidColorBrush(Color.FromRgb(0xd1, 0x34, 0x38)),
        Accent = new SolidColorBrush(Color.FromRgb(0x0f, 0x6c, 0xbd)), Chosen = new SolidColorBrush(Color.FromArgb(0x30, 0x0f, 0x6c, 0xbd)),
        Line = new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80)), Green = new SolidColorBrush(Color.FromRgb(0x10, 0x7c, 0x41)),
        Gold = new SolidColorBrush(Color.FromRgb(0xc1, 0x9c, 0x00));

    // Icons: Material Design's (Apache 2.0), drawn by the theme's text colour.
    const string IconBack = "M20 11H7.83l5.59-5.59L12 4l-8 8 8 8 1.41-1.41L7.83 13H20v-2z",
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
        IconSpam = "M15.73 3H8.27L3 8.27v7.46L8.27 21h7.46L21 15.73V8.27L15.73 3zM12 17.3c-.72 0-1.3-.58-1.3-1.3 0-.72.58-1.3 1.3-1.3.72 0 1.3.58 1.3 1.3 0 .72-.58 1.3-1.3 1.3zm1-4.3h-2V7h2v6z";

    static PathIcon Icon(string path, double size = 22, IBrush? color = null)
    {
        var i = new PathIcon { Data = StreamGeometry.Parse(path), Width = size, Height = size };
        if (color is not null) i.Foreground = color;
        return i;
    }

    /// <summary>A round button with only an icon: 48 across for a finger, named for a screen reader.</summary>
    static Button IconButton(string path, string name, Action click, IBrush? color = null)
    {
        var b = new Button { Content = Icon(path, 20, color), Width = 42, Height = 42, Padding = new Thickness(0), Background = Brushes.Transparent,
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
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Side.Top);
        dock.Children.Add(bar);
        if (bottom is not null) { DockPanel.SetDock(bottom, Side.Bottom); dock.Children.Add(bottom); }
        dock.Children.Add(body);
        return dock;
    }

    static Control BackPage(string title, Control body, params Control[] right) =>
        Page(Bar(IconButton(IconBack, T("Back"), Back), Text(title, 20, FontWeight.SemiBold, wrap: false), right), body);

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
        return b is null ? Avatar(a.Title, size)
            : new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new ImageBrush(b) { Stretch = Stretch.UniformToFill } };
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
    /// Past a third of the width it goes; short of that it springs back. The finger is followed by the list
    /// (<see cref="FollowSwipes"/>): the list's own scrolling takes the pointer before a row could see it move.
    /// </summary>
    sealed record Swipe(Action<double> Drag, Action Let);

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
            icon.Data = StreamGeometry.Parse(dx > 0 ? IconArchive : IconDelete);
            icon.HorizontalAlignment = dx > 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            icon.Opacity = Math.Abs(dx) > box.Bounds.Width / 3 ? 1 : 0.6;
        }, () =>
        {
            // Let go: the row glides the rest of the way (or back), then folds shut so the rows under it rise
            // into its place instead of jumping; only then is the message archived or deleted.
            var ease = new Avalonia.Animation.Easings.CubicEaseOut();
            move.Transitions = [new Avalonia.Animation.DoubleTransition { Property = TranslateTransform.XProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = ease }];
            if (Math.Abs(move.X) <= box.Bounds.Width / 3)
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
                // A swipe only when the finger clearly goes sideways (twice as much across as down): the first pixels
                // of a scroll wobble, and taking those from the list left it unable to scroll. Once it is a swipe,
                // the list's scrolling and pull-to-refresh are kept out of it.
                if (Math.Abs(dy) >= 6 && Math.Abs(dy) >= Math.Abs(dx)) { Done(); return; }   // the list scrolling
                if (Math.Abs(dx) < 6 || Math.Abs(dx) < Math.Abs(dy) * 2) return;   // not yet clear
                e.PreventGestureRecognition();
                sliding = swiping = true;
                start = at;   // the row moves from here, without a jump
                e.Pointer.Capture(list);   // neither the row's tap nor the scrolling now
                dx = 0;
            }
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
            let.Let();
        }, RoutingStrategies.Tunnel, true);
        list.PointerCaptureLost += (_, e) => { if (e.Pointer != finger) return; var let = sliding ? row : null; Done(); let?.Let(); };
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
        var scroll = new ScrollViewer { Content = new StackPanel { Children = { empty, rows } } };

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

        var compose = new Button { Classes = { "accent" }, Height = 48, Padding = new Thickness(16, 0), CornerRadius = new CornerRadius(24),
                                   HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(16),
                                   Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { Icon(IconEdit, 18), new TextBlock { Text = T("New message"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center } } } };
        compose.Click += (_, _) => { if (Current() is { } a) Compose(a, null); };

        var content = new Panel { Children = { Page(Bar(me, new StackPanel { Children = { title, subtitle } }), new DockPanel { Children = { Docked(statusArea, Side.Top), pull } }), compose } };

        var rail = new StackPanel { Spacing = 12, Margin = new Thickness(0, 16) };
        var folders = new StackPanel();
        var paneTop = new StackPanel { Margin = new Thickness(16, 20, 16, 12) };
        var pane = new DockPanel
        {
            Children =
            {
                Docked(new Border { Width = 72, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0), Child = new ScrollViewer { Content = rail } }, Side.Left),
                Docked(paneTop, Side.Top),
                new ScrollViewer { Content = folders },
            }
        };
        drawer = new SplitView { UseLightDismissOverlayMode = true, DisplayMode = SplitViewDisplayMode.Overlay, OpenPaneLength = 320, Pane = pane, Content = content };
        drawer[!SplitView.PaneBackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemRegionBrush");
        var split = drawer;
        me.Click += (_, _) => { FillDrawer(); split.IsPaneOpen = true; };

        static List<Store.FolderRow> Folders(Account a) => Store.Folders(a.Id).OrderBy(f => Array.IndexOf(RoleOrder, f.Role) is var i and >= 0 ? i : RoleOrder.Length).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();

        void Fill()
        {
            if (Current() is not { } a) { ShowMain(note.Text, note.Error); return; }   // its last account gone
            var all = Folders(a);
            var f = all.FirstOrDefault(x => x.Id == folderId) ?? all.FirstOrDefault(x => x.Role == "inbox") ?? all.FirstOrDefault();

            me.Content = AccountAvatar(a, 34);
            title.Text = f is null ? a.Title : FolderName(f);
            subtitle.Text = a.Email.Length > 0 ? a.Email : a.Title;

            statusArea.Children.Clear();
            if (available is { } update) statusArea.Children.Add(UpdateBanner(update));
            if (note.Text is { } n) statusArea.Children.Add(Status(n, note.Error));
            var (said, saidError, bar) = Mailer.Said(a.Id);
            if (said.Length > 0) statusArea.Children.Add(Status(said, saidError));   // a sync under way, or why it can't
            if (bar is double part)   // a first sync of thousands of messages: how far it has got
                statusArea.Children.Add(new Avalonia.Controls.ProgressBar { IsIndeterminate = part < 0, Minimum = 0, Maximum = 1, Value = Math.Max(0, part), Margin = new Thickness(0, 4) });

            var msgs = f is null ? [] : Store.List([f.Id], "", Store.Quick.None, limit: 300);
            empty.IsVisible = msgs.Count == 0;
            // The sync says something changed every few seconds: the rows are made again only if what they show did.
            var now = new HashCode();
            foreach (var m in msgs) { now.Add(m.Id); now.Add(m.Unread); }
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
                AutomationProperties.SetName(pick, x.Title);
                ToolTip.SetTip(pick, x.Title);
                var acc = x;
                pick.Click += (_, _) => { accountId = acc.Id; folderId = 0; Fill(); scroll.Offset = default; };
                rail.Children.Add(pick);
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
                                                        Child = Icon(IconCamera, 14, Brushes.White) } } } };
            AutomationProperties.SetName(picture, T("Change picture"));
            picture.Click += (_, _) => { split.IsPaneOpen = false; ChangePicture(a); };
            paneTop.Children.Add(picture);
            paneTop.Children.Add(Text(a.Title, 20, FontWeight.SemiBold, wrap: false));
            if (a.Email.Length > 0 && a.Email != a.Title) paneTop.Children.Add(Text(a.Email, 14, color: Grey, wrap: false));

            folders.Children.Clear();
            foreach (var x in all)
            {
                int count = unread.GetValueOrDefault(x.Id);
                var row = new DockPanel();
                if (count > 0) { var c = Text(count.ToString(), 14, FontWeight.SemiBold, Accent); c.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(Docked(c, Side.Right)); }
                row.Children.Add(Docked(Icon(FolderIcon(x.Role), 20), Side.Left));
                row.Children.Add(new TextBlock { Text = FolderName(x), FontSize = 16, Margin = new Thickness(16, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                                                 FontWeight = x == f ? FontWeight.SemiBold : FontWeight.Normal });
                var folder = x;
                var b = Row(row, () => { folderId = folder.Id; split.IsPaneOpen = false; Fill(); scroll.Offset = default; }, new Thickness(16, 0));
                b.Margin = new Thickness(8, 1);
                b.Height = 52;
                b.CornerRadius = new CornerRadius(26);
                if (x == f) { b.Background = Chosen; b.Foreground = Accent; }
                folders.Children.Add(b);
            }
        }
        Fill();
        Show(drawer, push: false, Fill);
    }

    static T Docked<T>(T c, Side side) where T : Control { DockPanel.SetDock(c, side); return c; }

    static Account? Current() => S.Accounts.FirstOrDefault(a => a.Id == accountId) ?? S.Accounts.FirstOrDefault();

    static Control MessageRow(Msg m)
    {
        var weight = m.Unread ? FontWeight.Bold : FontWeight.Normal;
        var top = new DockPanel();
        top.Children.Add(Docked(Text(When(m.Date), 12, weight, m.Unread ? Accent : Grey, wrap: false), Side.Right));
        if (m.Unread) top.Children.Add(Docked(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Accent, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }, Side.Left));
        top.Children.Add(Text(m.Sender, 15, weight, wrap: false));
        var bottom = new DockPanel();
        var star = Icon(IconStar, 18, m.Flagged ? Gold : Line);
        star.Margin = new Thickness(8, 0, 0, 0);
        bottom.Children.Add(Docked(star, Side.Right));
        bottom.Children.Add(new StackPanel { Children = { Text(m.ShownSubject, 14, weight, wrap: false), Text(m.Preview, 13, color: Grey, wrap: false) } });
        var row = new DockPanel { Children = { Docked(Avatar(m.Sender, 36), Side.Left),
                                               new StackPanel { Margin = new Thickness(12, 0, 0, 0), Spacing = 1, Children = { top, bottom } } } };
        var b = Row(new Panel { Children = { new Border { Padding = new Thickness(0, 9), Child = row },
                                              new Border { Height = 1, Background = Line, Margin = new Thickness(0, 0, -12, 0), VerticalAlignment = VerticalAlignment.Bottom } } },
                    () => OpenMessage(m), new Thickness(12, 0));
        b.MinHeight = 0;
        b[!TemplatedControl.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemRegionBrush");   // the slide shows colour only beside it
        // No grey flash under the finger while scrolling or sliding: the row keeps its colour when touched.
        foreach (var key in new[] { "ButtonBackgroundPointerOver", "ButtonBackgroundPressed" })
            b.Resources[key] = b.FindResource("SystemRegionBrush") ?? Avalonia.Application.Current?.FindResource("SystemRegionBrush");
        AutomationProperties.SetName(b, (m.Unread ? T("Unread") + ", " : "") + (m.Flagged ? T("Flagged") + ", " : "") + m.Sender + ", " + m.ShownSubject + ", " + When(m.Date));
        return Swipeable(b, () => Mailer.Archive([m]), () => Mailer.Delete([m]));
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

    static async void OpenMessage(Msg m)
    {
        var head = new StackPanel { Margin = new Thickness(16, 4, 16, 12), Spacing = 12 };
        head.Children.Add(Text(m.ShownSubject, 17, FontWeight.SemiBold));
        var who = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                                   Children = { Text(m.Sender, 16, FontWeight.SemiBold, wrap: false), Text(m.FromAddr + " · " + m.Date.LocalDateTime.ToString("g"), 13, color: Grey, wrap: false) } };
        head.Children.Add(new DockPanel { Children = { Docked(Avatar(m.Sender, 40), Side.Left), who } });
        var loading = Status(T("Loading…"));
        var place = new ContentControl { Content = new Border { Padding = new Thickness(16, 8), Child = loading } };
        var body = new DockPanel { Children = { Docked(head, Side.Top), Docked(new Border { Height = 1, Background = Line }, Side.Top), place } };

        var account = Mailer.AccountOf(m.Folder);
        MimeMessage? mime = null;
        // As in Outlook: answering along the bottom, where the thumb is; keeping, deleting and the rest at the top.
        Button Answer(string icon, string name, ComposeMode mode)
        {
            var b = new Button { Height = 34, CornerRadius = new CornerRadius(17), Padding = new Thickness(12, 0), Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
                                 Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(icon, 16), new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center } } } };
            b.Click += (_, _) => { if (account is not null && mime is not null) Compose(account, mime, mode, m); };
            return b;
        }
        // Quick reply: a line of text sent to the sender at once, the message quoted under it as Reply would.
        var quick = new TextBox { PlaceholderText = T("Quick reply"), FontSize = 15, MinHeight = 40, MaxHeight = 120, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                                  CornerRadius = new CornerRadius(20), Padding = new Thickness(14, 9), VerticalContentAlignment = VerticalAlignment.Center };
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
        var answers = new StackPanel { Margin = new Thickness(12, 8, 8, 10), Spacing = 8, Children =
        {
            new StackPanel { Orientation = Orientation.Horizontal, Children = { Answer(IconReply, T("Reply"), ComposeMode.Reply), Answer(IconReplyAll, T("Reply all"), ComposeMode.ReplyAll), Answer(IconForward, T("Forward"), ComposeMode.Forward) } },
            new DockPanel { Children = { Docked(quickSend, Side.Right), quick } },
            quickStatus,
        } };

        bool inSpamFolder = Store.Folder(m.Folder)?.Role == "spam";
        var menu = new MenuFlyout();
        void Item(string name, Action act) { var i = new MenuItem { Header = name }; i.Click += (_, _) => act(); menu.Items.Add(i); }
        Item(T("Mark as unread"), () => { Mailer.SetFlag([m], MF.Seen, false); Back(); });
        Item(m.Flagged ? T("Unflag") : T("Flag"), () => { Mailer.SetFlag([m], MF.Flagged, !m.Flagged); Back(); });
        Item(inSpamFolder ? T("Not spam") : T("Spam"), () => { Back(); _ = Mailer.MarkSpam([m], !inSpamFolder); });
        var more = IconButton(IconMore, T("More"), () => { });
        more.Flyout = menu;
        Show(Page(Bar(IconButton(IconBack, T("Back"), Back), new Border(),
                      IconButton(IconArchive, T("Archive"), () => { Mailer.Archive([m]); Back(); }),
                      IconButton(IconDelete, T("Delete"), () => { Mailer.Delete([m]); Back(); }),
                      more),
                  body, new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = answers }));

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
        web.NavigationCompleted += (_, _) => own = false;
        void Draw()
        {
            own = true;
            // A phone's width, not a desktop page shrunk to fit it.
            var page = Html.StandalonePage(mime, remote).Replace("<head>", "<head><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
                // A newsletter laid out for a desktop's width: its tables and pictures brought in to the phone's.
                + "<style>table{max-width:100%!important;width:auto!important}td,th{max-width:100vw}img{max-width:100%!important;height:auto!important}body{overflow-wrap:anywhere}</style>");
            web.NavigateToString(page, new Uri("https://mail.local/"));
        }

        var notes = new StackPanel { Margin = new Thickness(16, 8), Spacing = 6 };
        if (trackers > 0) notes.Children.Add(Text(N(trackers, "Tracking pixel blocked", "{0} tracking pixels blocked"), 13, color: Grey));
        if (hasRemote && !remote && !inSpam)
        {
            var load = new Button { Content = T("Load images"), Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = new CornerRadius(22) };
            var always = new Button { Content = T("Always from {0}", m.FromAddr), Padding = new Thickness(16, 8), MinHeight = 44, CornerRadius = new CornerRadius(22) };
            var banner = new Border { Background = Chosen, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10),
                                      Child = new StackPanel { Spacing = 8, Children = { Text(T("Images from the web are blocked.")), new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { load, always } } } } };
            load.Click += (_, _) => { remote = true; notes.Children.Remove(banner); Draw(); };
            always.Click += (_, _) =>
            {
                if (!Trusted(m.FromAddr)) { S.TrustedSenders.Add(m.FromAddr); S.Save(); }
                remote = true; notes.Children.Remove(banner); Draw();
            };
            notes.Children.Add(banner);
        }
        place.Content = notes.Children.Count > 0 ? new DockPanel { Children = { Docked(notes, Side.Top), web } } : web;
        Draw();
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
        Show(Page(Bar(IconButton(IconClose, T("Close"), Back), Text(title, 20, FontWeight.SemiBold, wrap: false), send),
                  new ScrollViewer { Content = form }));
    }
}
