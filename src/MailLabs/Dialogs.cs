using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Small windows that don't deserve a file of their own.</summary>
public static class Dialogs
{
    /// <summary>A small window with a title: the card of <see cref="Card"/>, with a ✕ that closes it as Esc does.</summary>
    static Window Frame(Window owner, string title, double width, UIElement content)
    {
        var (w, body) = Card(owner);
        w.Title = title;
        w.FontSize = 13;
        var card = (Grid)body.Parent;
        card.MinWidth = card.MaxWidth = width;
        card.Margin = new Thickness(36, 24, 36, 48);
        var close = new Button { Style = (Style)Application.Current.FindResource("IconButton"), Content = "\uE711", ToolTip = T("Close"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, -4, -4, 0) };
        System.Windows.Automation.AutomationProperties.SetName(close, T("Close"));
        close.Click += (_, _) => w.Close();
        var head = new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("SectionTitle"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        head.SetResourceReference(TextBlock.ForegroundProperty, "Text0");
        var top = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        top.Children.Add(head);
        body.Children.Add(top);
        body.Children.Add(content);
        return w;
    }

    static TextBlock Label(string text) => new() { Text = text, Style = (Style)Application.Current.FindResource("Label") };

    static StackPanel Buttons(params Button[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (var b in buttons) { b.Margin = new Thickness(8, 0, 0, 0); p.Children.Add(b); }
        return p;
    }

    /// <summary>
    /// A question in the app's own style: a rounded card with a soft shadow over the window, in the theme's colours.
    /// Buttons read left to right as given; the first one is the answer the question leads to (blue, or red when
    /// <paramref name="danger"/>) and takes Enter. Returns the index of the button pressed; -1 for Esc.
    /// </summary>
    public static int Ask(Window? owner, string text, string[] buttons, bool danger = false)
    {
        var (w, body) = Card(owner);
        int result = -1;
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Text0");
        body.Children.Add(message);
        body.Children.Add(CardButtons(buttons, danger, i => { result = i; w.Close(); }));
        w.ShowInTaskbar = owner is null;   // before the main window there is nothing else to find it by
        w.ShowDialog();
        return result;
    }

    static Window? newMail;

    /// <summary>The top edge of the new-mail card while it is up (its window has 36 px of shadow room above it).</summary>
    internal static double? NewMailTop => newMail is { IsLoaded: true } w ? w.Top + 36 : null;

    /// <summary>
    /// New mail, in the card the dialogs use, at the bottom right above the taskbar: who, what and how it starts. Mark as read
    /// and Delete act on these messages; a click elsewhere on it opens the first. It goes after 8 seconds unless the pointer
    /// rests on it, and the next one takes its place. It never takes the focus from what is being typed.
    /// </summary>
    public static void NewMail(string title, List<Msg> msgs, Action<Msg> open)
    {
        newMail?.Close();
        var (w, body) = Card(null);
        newMail = w;
        w.Closed += (_, _) => { if (newMail == w) newMail = null; Notice.Place(); };
        w.Topmost = true; w.ShowActivated = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -10000;
        TextBlock Line(string text, string brush, double size = 13.5, bool strong = false, int lines = 1)
        {
            var t = new TextBlock { Text = text, FontSize = size, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxHeight = lines * size * 1.45 };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return t;
        }
        var head = Line(title, "AccentText", 12, true);
        head.Margin = new Thickness(0, 0, 0, 8);
        body.Children.Add(head);
        foreach (var m in msgs.Take(3))
        {
            body.Children.Add(Line(m.Sender, "Text0", strong: true));
            body.Children.Add(Line(m.ShownSubject, "Text1"));
            if (msgs.Count == 1 && m.Preview.Length > 0) { var p = Line(m.Preview, "Text2", 12.5, lines: 2); p.Margin = new Thickness(0, 2, 0, 0); body.Children.Add(p); }
            else body.Children.Add(new Border { Height = 6 });
        }
        if (msgs.Count > 3) body.Children.Add(Line(T("…and {0} more", msgs.Count - 3), "Text2", 12));
        var buttons = CardButtons([T("Mark as read"), T("Delete")], false, i =>
        {
            if (i == 0) Mailer.SetFlag(msgs, MF.Seen, true);
            else Mailer.Delete(msgs);
            w.Close();
        });
        ((Button)buttons.Children[^1]).IsDefault = false;   // shown without the focus: Enter belongs to what is being typed elsewhere
        body.Children.Add(buttons);
        w.Cursor = System.Windows.Input.Cursors.Hand;
        w.MouseLeftButtonUp += (_, _) => { w.Close(); open(msgs[0]); };   // the buttons handle their own clicks first
        var gone = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        gone.Tick += (_, _) => { gone.Stop(); w.Close(); };
        w.MouseEnter += (_, _) => gone.Stop();
        w.MouseLeave += (_, _) => gone.Start();
        w.Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;   // the card's own margin leaves the room for its shadow
            (w.Left, w.Top) = (area.Right - w.ActualWidth, area.Bottom - w.ActualHeight + 48);
            Motion.Enter((UIElement)w.Content, dy: 24);
            gone.Start();
            Notice.Place();
        };
        w.Show();
    }

    /// <summary>The card Ask and Passphrase stand on, over its owner (over the screen when there is none). Esc closes it.</summary>
    static (Window Window, StackPanel Body) Card(Window? owner)
    {
        var w = new Window
        {
            Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, Topmost = owner is null,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"), FontSize = 13.5,
        };
        return (w, Dress(w));
    }

    /// <summary>Puts a borderless window on the app's card: rounded, shadowed, dragged by any empty spot; Esc closes it.</summary>
    internal static StackPanel Dress(Window w)
    {
        w.WindowStyle = WindowStyle.None;
        w.AllowsTransparency = true;
        w.Background = Brushes.Transparent;
        w.ResizeMode = ResizeMode.NoResize;
        w.SetResourceReference(Control.ForegroundProperty, "Text0");   // what sets no colour of its own, in the dark themes too
        var card = new Grid { Margin = new Thickness(56, 36, 56, 84), MaxWidth = 440, MinWidth = 320 };   // room around it for the shadow (elevation 3)
        var glass = new Border { CornerRadius = new CornerRadius(16), Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("Ambient3") };
        glass.SetResourceReference(Border.BackgroundProperty, "GlassStrong");
        var ring = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("Contact3") };
        ring.SetResourceReference(Border.BorderBrushProperty, "ShadowRing");
        var body = new StackPanel { Margin = new Thickness(24, 22, 20, 18) };
        card.Children.Add(glass); card.Children.Add(ring); card.Children.Add(body);
        w.Content = card;
        w.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) w.Close(); };
        Notice.Movable(w, card);
        return body;
    }

    /// <summary>A card's answers: the first is the one the question leads to (blue, or red when <paramref name="danger"/>) and takes Enter.</summary>
    static StackPanel CardButtons(string[] buttons, bool danger, Action<int> pressed)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        // Shown right to left so the leading answer sits at the right edge, where the eye ends.
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            int index = i;
            var b = new Button { Content = buttons[i], Margin = new Thickness(8, 0, 0, 0), MinWidth = 76 };
            b.Style = (Style)Application.Current.FindResource(i == 0 ? (danger ? "DangerFill" : "PrimaryPill") : "Pill");
            if (i == 0) b.IsDefault = true;
            b.Click += (_, _) => pressed(index);
            row.Children.Add(b);
        }
        return row;
    }

    /// <summary>
    /// What <see cref="Pgp.AskPassphrase"/> shows: the key it is for, a password box, and after a wrong one a line saying
    /// so. Null when cancelled. A passphrase that works is remembered until Mail Labs closes (the core keeps it in memory).
    /// </summary>
    public static string? Passphrase(Window? owner, string key, bool wrong)
    {
        var (w, body) = Card(owner);
        // "Name <address> (last 16 hex of the fingerprint)", as the core gives it
        int cut = key.LastIndexOf(" (", StringComparison.Ordinal);
        var who = cut > 0 ? key[..cut] : key;
        var id = cut > 0 ? key[(cut + 2)..].TrimEnd(')') : "";
        var title = new TextBlock { Text = T("Passphrase for {0}", who), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, LineHeight = 20 };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text0");
        body.Children.Add(title);
        if (id.Length > 0)
        {
            var small = new TextBlock { Text = string.Join(" ", id.Chunk(4).Select(c => new string(c))), FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) };
            small.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
            body.Children.Add(small);
        }
        var box = new PasswordBox { Margin = new Thickness(0, 14, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(box, T("Passphrase"));
        body.Children.Add(box);
        var note = new TextBlock { Text = wrong ? T("Wrong passphrase, try again.") : T("Remembered until Mail Labs closes."), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, wrong ? "Danger" : "Text2");
        body.Children.Add(note);
        string? result = null;
        body.Children.Add(CardButtons([T("OK"), T("Cancel")], false, i => { if (i == 0) result = box.Password; w.Close(); }));
        w.Loaded += (_, _) => box.Focus();
        w.ShowDialog();
        return result;
    }

    /// <summary>A new OpenPGP key: for which identity, its passphrase (typed twice) and when it expires. Null when cancelled.</summary>
    public static (Identity Who, string Passphrase, DateTime? Expires)? NewKey(Window owner, IReadOnlyList<Identity> identities)
    {
        var p = new StackPanel();
        var who = new ComboBox { ItemsSource = identities, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 12) };
        var pass = new PasswordBox();
        var again = new PasswordBox();
        var expires = new ComboBox
        {
            ItemsSource = new[] { new Choice(T("Never"), 0), new Choice(N(1, "{0} year", "{0} years"), 1), new Choice(N(2, "{0} year", "{0} years"), 2), new Choice(N(3, "{0} year", "{0} years"), 3) },
            DisplayMemberPath = "Text", SelectedValuePath = "Value", SelectedIndex = 0, Width = 160, HorizontalAlignment = HorizontalAlignment.Left,
        };
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        p.Children.Add(Label(T("For"))); p.Children.Add(who);
        p.Children.Add(Label(T("Passphrase"))); p.Children.Add(pass);
        var al = Label(T("Repeat passphrase")); al.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(al); p.Children.Add(again);
        var el = Label(T("Expires")); el.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(el); p.Children.Add(expires);
        p.Children.Add(error);
        var ok = Pill(T("Make key"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Buttons(cancel, ok));
        var w = Frame(owner, T("New key"), 420, p);
        (Identity, string, DateTime?)? result = null;
        ok.Click += (_, _) =>
        {
            if (pass.Password.Length == 0) { error.Text = T("Choose a passphrase."); pass.Focus(); return; }
            if (pass.Password != again.Password) { error.Text = T("The passphrases don't match."); again.Focus(); return; }
            var years = (int)expires.SelectedValue;
            result = ((Identity)who.SelectedItem, pass.Password, years == 0 ? null : DateTime.UtcNow.AddYears(years));
            w.Close();
        };
        w.Loaded += (_, _) => pass.Focus();
        w.ShowDialog();
        return result;
    }

    public static bool Confirm(Window owner, string text, string yes, bool danger = false) => Ask(owner, text, [yes, T("Cancel")], danger) == 0;
    public static void Tell(Window owner, string text) => Ask(owner, text, [T("OK")]);

    /// <summary>
    /// The accounts handed to Mail Labs on a phone (<see cref="Transfer"/>): the code to scan, and what became of it.
    /// The code is drawn only here, after it was asked for, and goes away once used or run out.
    /// </summary>
    public static void SendToPhone(Window owner, Settings s)
    {
        TextBlock Text(string text, double top = 0) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, top, 0, 0) };
        var picture = new Image { Width = 240, Height = 240, Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.NearestNeighbor);
        System.Windows.Automation.AutomationProperties.SetName(picture, T("Code for the phone"));
        var status = Text("", 14);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        Button close = Pill(T("Close"), true), again = Pill(T("New code"));
        again.Margin = new Thickness(0, 0, 8, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { again, close } };
        var w = Frame(owner, T("Send to phone"), 420, new StackPanel { Children = { Text(T("Open Mail Labs on your phone and scan this code. The phone must be on the same Wi-Fi network as this computer. The code works once, for two minutes.")), Text(T("Whoever scans it gets your accounts and their passwords: show it only to your own phone."), 8), picture, status, buttons } });

        Transfer.Offer? offer = null;
        async void Show()
        {
            offer?.Dispose();
            var mine = offer = Transfer.Open(s);
            picture.Visibility = mine is null ? Visibility.Collapsed : Visibility.Visible;
            if (mine is null) { status.Text = T("This computer isn't on a local network."); return; }
            picture.Source = System.Windows.Media.Imaging.BitmapFrame.Create(new System.IO.MemoryStream(Transfer.Picture(mine.Code)), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            status.Text = T("Waiting for the phone…");
            string end;
            try { end = await mine.Sent ? T("The accounts are on the phone.") : T("The phone connected, but the line dropped. Show a new code and scan again."); }
            catch (OperationCanceledException) { end = T("The code has run out."); }
            if (offer != mine) return;   // a new code is up, or the window closed
            picture.Source = null;
            picture.Visibility = Visibility.Collapsed;
            status.Text = end;
        }
        again.Click += (_, _) => Show();
        close.Click += (_, _) => w.Close();
        close.IsCancel = true;
        w.Closed += (_, _) => { var last = offer; offer = null; last?.Dispose(); };
        Show();
        w.ShowDialog();
    }

    public static Button Pill(string text, bool primary = false) => new() { Content = text, Style = (Style)Application.Current.FindResource(primary ? "PrimaryPill" : "Pill") };

    public static string? Input(Window owner, string title, string label, string value = "", bool password = false)
    {
        var panel = new StackPanel();
        panel.Children.Add(Label(label));
        Control box = password ? new PasswordBox() : new TextBox { Text = value };
        panel.Children.Add(box);
        var ok = Pill(T("OK"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        panel.Children.Add(Buttons(cancel, ok));
        var w = Frame(owner, title, 420, panel);
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => { box.Focus(); (box as TextBox)?.SelectAll(); };
        return w.ShowDialog() == true ? box is PasswordBox pb ? pb.Password : ((TextBox)box).Text.Trim() : null;
    }

    /// <summary>A text to read. With <paramref name="yes"/> it asks: that button and Cancel stand under the text; true when it was pressed.</summary>
    public static bool ShowText(Window owner, string title, string text, string? yes = null)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var w = Frame(owner, title, 900, box);
        var body = (StackPanel)box.Parent;
        var head = (DockPanel)body.Children[0];
        body.Children.Clear();
        var dock = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        if (yes is not null)
        {
            var ok = Pill(yes, true); ok.IsDefault = true;
            var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
            var row = Buttons(cancel, ok);
            DockPanel.SetDock(row, Dock.Bottom);
            dock.Children.Add(row);
            ok.Click += (_, _) => w.DialogResult = true;
        }
        dock.Children.Add(box);   // last: it takes the room that is left
        Resizable(w, dock, head, 900, yes is null ? 660 : 500);
        return w.ShowDialog() == true;
    }

    /// <summary>
    /// A card dragged by its edges: a window that resizes can't be see-through, so it is an opaque one with Windows' rounded
    /// corners and shadow, never larger than the screen it opens on allows. <paramref name="head"/> drags it.
    /// </summary>
    static void Resizable(Window w, DockPanel content, DockPanel head, double width, double height)
    {
        var area = SystemParameters.WorkArea;
        w.Content = content;
        w.AllowsTransparency = false;
        w.SetResourceReference(Control.BackgroundProperty, "GlassStrong");
        w.ResizeMode = ResizeMode.CanResize;
        w.SizeToContent = SizeToContent.Manual;
        w.Width = Math.Min(width, area.Width * 0.9);
        w.Height = Math.Min(height, area.Height * 0.85);
        w.MinWidth = Math.Min(420, w.Width);
        w.MinHeight = Math.Min(280, w.Height);
        System.Windows.Shell.WindowChrome.SetWindowChrome(w, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 52, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0, 0, 0, 1), CornerRadius = default, UseAeroCaptionButtons = false,
        });
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(head.Children[0], true);   // the ✕
        w.StateChanged += (_, _) => content.Margin = new Thickness(w.WindowState == WindowState.Maximized ? 28 : 20);
        w.SourceInitialized += (_, _) =>
        {
            int round = 2;   // DWMWCP_ROUND
            DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(w).Handle, 33, ref round, sizeof(int));
        };
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    /// <summary>A private note on a message. Null when cancelled; "" when Delete note was pressed or the text emptied.</summary>
    public static string? EditNote(Window owner, string text)
    {
        var p = new StackPanel();
        var box = new TextBox { Text = text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        p.Children.Add(Label(T("Note"))); p.Children.Add(box);
        var ok = Pill(T("Save"), true);
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete note"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, T("Note"), 440, p);
        string? result = null;
        del.Click += (_, _) => { result = ""; w.Close(); };
        ok.Click += (_, _) => { result = box.Text.Trim(); w.Close(); };
        w.Loaded += (_, _) => { box.Focus(); box.CaretIndex = box.Text.Length; };
        w.ShowDialog();
        return result;
    }

    /// <summary>An account group: its name and which accounts are in it. True: saved; false: cancelled; null: Delete pressed.</summary>
    public static bool? EditGroup(Window owner, AccountGroup g, IReadOnlyList<Account> accounts)
    {
        var p = new StackPanel();
        var name = new TextBox { Text = g.Name };
        System.Windows.Automation.AutomationProperties.SetName(name, T("Name"));
        p.Children.Add(Label(T("Name"))); p.Children.Add(name);
        var al = Label(T("Accounts")); al.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(al);
        var boxes = accounts.Select(a => new CheckBox { Content = a.Title, Tag = a.Id, IsChecked = g.Accounts.Contains(a.Id), Margin = new Thickness(0, 4, 0, 0) }).ToList();
        foreach (var b in boxes) p.Children.Add(b);
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(T("Save"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = g.Name.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, T("Account group"), 400, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        ok.Click += (_, _) =>
        {
            if (name.Text.Trim().Length == 0) { error.Text = T("Give it a name."); return; }
            var picked = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
            if (picked.Count == 0) { error.Text = T("Pick at least one account."); return; }
            g.Name = name.Text.Trim(); g.Accounts = picked;
            result = true;
            w.Close();
        };
        w.Loaded += (_, _) => name.Focus();
        w.ShowDialog();
        return result;
    }

    /// <summary>A day and a time (send later, snooze until). Null when cancelled.</summary>
    public static DateTime? PickTime(Window owner, string title, DateTime initial)
    {
        var p = new StackPanel();
        var date = new DatePicker { SelectedDate = initial.Date, DisplayDateStart = DateTime.Today };
        var time = new TextBox { Text = initial.ToString("t", CultureInfo.CurrentCulture), Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(Label(T("Day"))); p.Children.Add(date);
        var tl = Label(T("Time")); tl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(tl); p.Children.Add(time);
        p.Children.Add(error);
        var ok = Pill(T("OK"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Buttons(cancel, ok));
        var w = Frame(owner, title, 340, p);
        DateTime? result = null;
        ok.Click += (_, _) =>
        {
            if (!DateTime.TryParse(time.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var t)) { error.Text = T("Write the time like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
            var when = (date.SelectedDate ?? DateTime.Today) + t.TimeOfDay;
            if (when <= DateTime.Now) { error.Text = T("Pick a time that hasn't passed."); return; }
            result = when;
            w.Close();
        };
        w.Loaded += (_, _) => time.Focus();
        w.ShowDialog();
        return result;
    }

    /// <summary>Edits a task. True: saved. False: cancelled. Null: Delete pressed.</summary>
    /// <param name="open">Opens the message the task was made from (its Message-ID).</param>
    public static bool? EditTask(Window owner, TaskItem t, Action<string>? open = null)
    {
        var p = new StackPanel();
        var title = new TextBox { Text = t.Title };
        var hasDue = new CheckBox { Content = T("Due"), IsChecked = t.Due is not null, Margin = new Thickness(0, 12, 0, 6) };
        var date = new DatePicker { SelectedDate = (t.Due ?? DateTime.Today.AddDays(1)).Date };
        var time = new TextBox { Text = (t.Due ?? DateTime.Today.AddDays(1).AddHours(9)).ToString("t", CultureInfo.CurrentCulture), Width = 110, Margin = new Thickness(8, 0, 0, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(date); row.Children.Add(time);
        row.IsEnabled = hasDue.IsChecked == true;
        hasDue.Checked += (_, _) => row.IsEnabled = true;
        hasDue.Unchecked += (_, _) => row.IsEnabled = false;
        var notes = new TextBox { Text = t.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(Label(T("Task"))); p.Children.Add(title); p.Children.Add(hasDue); p.Children.Add(row);
        var priority = new ComboBox { ItemsSource = TaskItem.Priorities.Select(x => new Choice(x.Text, x.Value)).ToList(), DisplayMemberPath = "Text", SelectedValuePath = "Value", SelectedValue = t.PriorityChoice, Width = 160 };
        var repeat = new ComboBox { ItemsSource = TaskItem.Repeats(t.Rule).Select(x => new Choice(x.Text, x.Rule)).ToList(), DisplayMemberPath = "Text", SelectedValuePath = "Value", SelectedValue = t.Rule, Width = 160, Margin = new Thickness(12, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(priority, T("Priority"));
        System.Windows.Automation.AutomationProperties.SetName(repeat, T("Repeat"));
        var labels = new Grid { Margin = new Thickness(0, 12, 0, 4) };
        labels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(172) }); labels.ColumnDefinitions.Add(new ColumnDefinition());
        var rl = Label(T("Repeat")); Grid.SetColumn(rl, 1);
        labels.Children.Add(Label(T("Priority"))); labels.Children.Add(rl);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        choices.Children.Add(priority); choices.Children.Add(repeat);
        p.Children.Add(labels); p.Children.Add(choices);
        // Which list, when a server has task lists too.
        var lists = DavSync.TaskLists();
        var list = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220 };
        System.Windows.Automation.AutomationProperties.SetName(list, T("List"));
        foreach (var c in lists) list.Items.Add(CalendarItem(c));
        list.SelectedItem = list.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == t.List) ?? list.Items[0];
        if (lists.Count > 1) { var ll = Label(T("List")); ll.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(ll); p.Children.Add(list); }
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes); p.Children.Add(error);
        var ok = Pill(T("Save"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = t.Id > 0 ? Visibility.Visible : Visibility.Collapsed };
        var mail = new Button { Content = T("Open the message"), Style = (Style)Application.Current.FindResource("Pill"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        if (open is not null && t.MsgId.Length > 0 && Store.MessageByMsgId(t.MsgId) is not null) p.Children.Insert(p.Children.IndexOf(error), mail);
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, t.Id > 0 ? T("Task") : T("New task"), 420, p);
        mail.Click += (_, _) => { w.Close(); open?.Invoke(t.MsgId); };
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        ok.Click += (_, _) =>
        {
            if (title.Text.Trim().Length == 0) { error.Text = T("Give it a name."); return; }
            if (hasDue.IsChecked == true)
            {
                if (!DateTime.TryParse(time.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var tm)) { error.Text = T("Write the time like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
                t.Due = (date.SelectedDate ?? DateTime.Today) + tm.TimeOfDay;
            }
            else t.Due = null;
            var rule = repeat.SelectedValue as string ?? "";
            if (rule.Length > 0 && t.Due is null) { error.Text = T("A task that repeats needs a due date."); return; }
            t.Rule = rule;
            if (priority.SelectedValue is int pr && pr != t.PriorityChoice) t.Priority = pr;
            t.Title = title.Text.Trim(); t.Notes = notes.Text;
            t.List = (string)((ComboBoxItem)list.SelectedItem).Tag;
            result = true;
            w.Close();
        };
        w.Loaded += (_, _) => title.Focus();
        w.ShowDialog();
        return result;
    }

    /// <summary>Edits an event. True: saved. False: cancelled. Null: Delete pressed.</summary>
    public static bool? EditEvent(Window owner, CalEvent ev)
    {
        // A read-only calendar (a subscription, a shared one) opens the event to look at only.
        bool canEdit = DavSync.CanEdit(ev.Calendar);
        var outer = new StackPanel();
        var p = new StackPanel { IsEnabled = canEdit };
        outer.Children.Add(p);
        var title = new TextBox { Text = ev.Title };
        var date = new DatePicker { SelectedDate = ev.Start.Date };
        var endDate = new DatePicker { SelectedDate = (ev.AllDay ? ev.End.AddDays(-1) : ev.End).Date };
        var start = new TextBox { Text = ev.Start.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var end = new TextBox { Text = ev.End.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var allDay = new CheckBox { Content = T("All day"), IsChecked = ev.AllDay, Margin = new Thickness(0, 0, 0, 12) };
        var where = new TextBox { Text = ev.Location };
        var notes = new TextBox { Text = ev.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        p.Children.Add(Label(T("Title"))); p.Children.Add(title);
        var row1 = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        row1.ColumnDefinitions.Add(new ColumnDefinition()); row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row1.RowDefinitions.Add(new RowDefinition()); row1.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) }); row1.RowDefinitions.Add(new RowDefinition());
        var s1 = new StackPanel(); s1.Children.Add(Label(T("Starts"))); s1.Children.Add(date);
        var s2 = new StackPanel { Margin = new Thickness(10, 0, 0, 0) }; s2.Children.Add(Label(T("Time"))); s2.Children.Add(start);
        var e1 = new StackPanel(); e1.Children.Add(Label(T("Ends"))); e1.Children.Add(endDate);
        var e2 = new StackPanel { Margin = new Thickness(10, 0, 0, 0) }; e2.Children.Add(Label(T("Time"))); e2.Children.Add(end);
        Grid.SetColumn(s2, 1); Grid.SetRow(e1, 2); Grid.SetRow(e2, 2); Grid.SetColumn(e2, 1);
        row1.Children.Add(s1); row1.Children.Add(s2); row1.Children.Add(e1); row1.Children.Add(e2);
        p.Children.Add(row1);
        p.Children.Add(allDay);
        allDay.Checked += (_, _) => start.IsEnabled = end.IsEnabled = false;
        allDay.Unchecked += (_, _) => start.IsEnabled = end.IsEnabled = true;
        start.IsEnabled = end.IsEnabled = !ev.AllDay;
        var (repeatPanel, repeat, startChanged) = RepeatEditor(ev, () => date.SelectedDate ?? ev.Start.Date);
        date.SelectedDateChanged += (_, _) => startChanged();
        p.Children.Add(repeatPanel);
        // Which calendar: only asked when there is more than this computer's.
        var calendars = DavSync.Calendars();
        if (!calendars.Any(c => c.Id == ev.Calendar))   // read-only, or switched off meanwhile: shown, not offered
            calendars.Add(DavSync.Collections().FirstOrDefault(c => c.Id == ev.Calendar) ?? DavSync.Local(false));
        var calendar = new ComboBox { HorizontalContentAlignment = HorizontalAlignment.Left, ItemsSource = calendars.Select(CalendarItem).ToList(), SelectedIndex = calendars.FindIndex(c => c.Id == ev.Calendar) };
        if (calendars.Count > 1)
        {
            var cl = Label(T("Calendar")); cl.Margin = new Thickness(2, 0, 0, 4);
            p.Children.Add(cl); p.Children.Add(calendar);
            calendar.Margin = new Thickness(0, 0, 0, 12);
        }
        p.Children.Add(Label(T("Where"))); p.Children.Add(where);
        // The reminder, and the people invited: theirs to change only when we organize it.
        var alarm = new ComboBox { ItemsSource = CalEvent.AlarmChoices(ev.AlarmOrDefault).Select(a => new Choice(a.Text, a.Minutes)).ToList(), DisplayMemberPath = "Text", SelectedValuePath = "Value", SelectedValue = ev.AlarmOrDefault, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(alarm, T("Reminder"));
        var al = Label(T("Reminder")); al.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(al); p.Children.Add(alarm);
        bool organizing = Invites.Organizing(ev);
        var people = new TextBox { Text = Invites.Format(ev.Attendees), IsReadOnly = !organizing, TextWrapping = TextWrapping.Wrap };
        System.Windows.Automation.AutomationProperties.SetName(people, T("Invite"));
        var pl = Label(organizing ? T("Invite (addresses)") : T("Invited by {0}", ev.Organizer)); pl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(pl); p.Children.Add(people);
        if (ev.Attendees.Count > 0) p.Children.Add(new TextBlock { Text = Invites.Answers(ev.Attendees), Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(2, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes);
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        if (!canEdit) outer.Children.Insert(0, new TextBlock { Text = T("This calendar is read-only."), Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(2, 0, 0, 12) });
        var ok = Pill(T("Save"), true); ok.IsDefault = canEdit;
        var cancel = Pill(canEdit ? T("Cancel") : T("Close")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = ev.Id > 0 && canEdit ? Visibility.Visible : Visibility.Collapsed };
        if (!canEdit) ok.Visibility = Visibility.Collapsed;
        outer.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, ev.Id > 0 ? T("Event") : T("New event"), 500, outer);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        ok.Click += (_, _) =>
        {
            if (title.Text.Trim().Length == 0) { error.Text = T("Give it a title."); return; }
            if (Invites.Parse(people.Text, ev.Attendees) is not { } invited) { error.Text = T("One of the addresses doesn't look right."); return; }
            if (organizing) ev.Attendees = invited;
            ev.Alarm = alarm.SelectedValue is int minutes ? minutes : null;
            if (repeat.Kind is not (RepeatKind.None or RepeatKind.Custom) && (repeat.Interval < 1 || repeat.Count is < 1))
            { error.Text = T("Use a number from 1 to 999."); return; }
            var d = date.SelectedDate ?? DateTime.Today;
            var d2 = endDate.SelectedDate ?? d;
            ev.Title = title.Text.Trim(); ev.Location = where.Text.Trim(); ev.Notes = notes.Text; ev.AllDay = allDay.IsChecked == true;
            if (calendar.SelectedItem is ComboBoxItem { Tag: string cal }) ev.Calendar = cal;
            if (ev.AllDay) { ev.Start = d; ev.End = (d2 < d ? d : d2).AddDays(1); }
            else
            {
                if (!DateTime.TryParse(start.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var t1) ||
                    !DateTime.TryParse(end.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var t2))
                { error.Text = T("Write the times like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
                ev.Start = d + t1.TimeOfDay;
                ev.End = d2 + t2.TimeOfDay;
                if (ev.End <= ev.Start) ev.End = ev.Start.AddHours(1);
            }
            ev.Rule = repeat.ToRule(ev.Start, ev.AllDay);
            result = true;
            w.Close();
        };
        w.Loaded += (_, _) => { if (canEdit) title.Focus(); };
        w.ShowDialog();
        return result;
    }

    /// <summary>A calendar in a picker: its colour as a dot (the accent for this computer's), then its name.</summary>
    public static ComboBoxItem CalendarItem(DavCollection c)
    {
        var dot = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 8, 0), Fill = ColorBrush.Of(c.Color) };
        if (dot.Fill is null) dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Accent");
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        row.Children.Add(dot);
        row.Children.Add(new TextBlock { Text = c.Name, VerticalAlignment = VerticalAlignment.Center });
        var item = new ComboBoxItem { Content = row, Tag = c.Id };
        System.Windows.Automation.AutomationProperties.SetName(item, c.Name);
        return item;
    }

    /// <summary>
    /// The event's repeat: never, every N days / weeks (on some days) / months (on the same day or weekday) / years, ending
    /// never, on a date or after N times, with the rule said in words below. A rule from another app this can't show is
    /// "Custom" and stays as it was unless something else is picked. startChanged: the start date moved.
    /// </summary>
    static (UIElement Panel, Repeat Repeat, Action StartChanged) RepeatEditor(CalEvent ev, Func<DateTime> startDate)
    {
        var r = Repeat.From(ev.Rule, ev.Start);
        var culture = CultureInfo.CurrentCulture;
        var names = culture.DateTimeFormat;
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var kinds = new List<Choice> { new(T("Never"), RepeatKind.None), new(T("Every day"), RepeatKind.Daily), new(T("Every week"), RepeatKind.Weekly), new(T("Every month"), RepeatKind.Monthly), new(T("Every year"), RepeatKind.Yearly) };
        if (r.Kind == RepeatKind.Custom) kinds.Add(new(T("Custom"), RepeatKind.Custom));
        var kind = new ComboBox { ItemsSource = kinds, DisplayMemberPath = "Text", SelectedValuePath = "Value", SelectedValue = r.Kind, Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Label(T("Repeat"))); panel.Children.Add(kind);

        var details = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(details);
        // Every [N] week(s)
        var every = new TextBox { Text = r.Interval.ToString(culture), Width = 56 };
        System.Windows.Automation.AutomationProperties.SetName(every, T("Every"));
        var unit = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var everyRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        everyRow.Children.Add(new TextBlock { Text = T("Every"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) });
        everyRow.Children.Add(every); everyRow.Children.Add(unit);
        details.Children.Add(everyRow);
        // Weekly: Monday first
        var days = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var dayStyle = (Style)Application.Current.FindResource("DayToggle");
        foreach (var d in Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)))
        {
            var t = new System.Windows.Controls.Primitives.ToggleButton { Content = names.ShortestDayNames[(int)d], Tag = d, Style = dayStyle, IsChecked = r.Days.Contains(d), ToolTip = names.DayNames[(int)d] };
            System.Windows.Automation.AutomationProperties.SetName(t, names.DayNames[(int)d]);
            days.Children.Add(t);
        }
        details.Children.Add(days);
        // Monthly: on day 13, on the second Tuesday, on the last Friday
        var group = "month" + Guid.NewGuid().ToString("N");
        var onDay = new RadioButton { GroupName = group, Margin = new Thickness(0, 0, 0, 6) };
        var onWeekday = new RadioButton { GroupName = group, Margin = new Thickness(0, 0, 0, 6) };
        var onLast = new RadioButton { GroupName = group, Margin = new Thickness(0, 0, 0, 6) };
        var monthly = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        monthly.Children.Add(onDay); monthly.Children.Add(onWeekday); monthly.Children.Add(onLast);
        details.Children.Add(monthly);
        // Ends: never, on a date, after N times
        var endsKind = new ComboBox
        {
            ItemsSource = new[] { new Choice(T("Never"), 0), new Choice(T("On"), 1), new Choice(T("After"), 2) }, DisplayMemberPath = "Text", SelectedValuePath = "Value",
            SelectedValue = r.Count is not null ? 2 : r.Until is not null ? 1 : 0, Width = 120,
        };
        System.Windows.Automation.AutomationProperties.SetName(endsKind, T("Ends"));
        var until = new DatePicker { SelectedDate = r.Until ?? ev.Start.Date.AddMonths(3), Margin = new Thickness(8, 0, 0, 0) };
        var count = new TextBox { Text = (r.Count ?? 10).ToString(culture), Width = 56, Margin = new Thickness(8, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(count, T("Ends"));
        var times = new TextBlock { Text = N(r.Count ?? 10, "time", "times"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var endsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        endsRow.Children.Add(endsKind); endsRow.Children.Add(until); endsRow.Children.Add(count); endsRow.Children.Add(times);
        var endsLabel = Label(T("Ends"));
        details.Children.Add(endsLabel); details.Children.Add(endsRow);
        var summary = new TextBlock { Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(2, 0, 0, 0) };
        panel.Children.Add(summary);

        bool reading = false;
        DateTime shownStart = startDate();
        void Read()
        {
            if (reading) return;
            var start = startDate();
            r.Kind = kind.SelectedValue is RepeatKind k ? k : RepeatKind.None;
            r.Interval = int.TryParse(every.Text, NumberStyles.Integer, culture, out var n) && n is >= 1 and <= 999 ? n : 0;
            r.Days = days.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().Where(t => t.IsChecked == true).Select(t => (DayOfWeek)t.Tag).ToList();
            r.OnWeekday = onWeekday.IsChecked == true || onLast.IsChecked == true;
            r.Last = onLast.IsChecked == true || onWeekday.IsChecked == true && Repeat.Week(start) == -1;
            var ends = endsKind.SelectedValue is int e ? e : 0;
            r.Until = ends == 1 ? until.SelectedDate ?? start : null;
            r.Count = ends == 2 ? int.TryParse(count.Text, NumberStyles.Integer, culture, out var c) && c is >= 1 and <= 999 ? c : 0 : null;
            times.Text = N(r.Count is > 0 ? r.Count.Value : 10, "time", "times");
            Show();
        }
        void Show()
        {
            var start = startDate();
            bool simple = r.Kind is not (RepeatKind.None or RepeatKind.Custom);
            details.Visibility = simple ? Visibility.Visible : Visibility.Collapsed;
            unit.Text = r.Kind switch { RepeatKind.Daily => T("day(s)"), RepeatKind.Weekly => T("week(s)"), RepeatKind.Monthly => T("month(s)"), _ => T("year(s)") };
            days.Visibility = r.Kind == RepeatKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
            monthly.Visibility = r.Kind == RepeatKind.Monthly ? Visibility.Visible : Visibility.Collapsed;
            int week = Repeat.Week(start);
            string Ordinal(int w) => w switch { 1 => T("first"), 2 => T("second"), 3 => T("third"), 4 => T("fourth"), _ => T("last") };
            onDay.Content = T("On day {0}", start.Day);
            onWeekday.Content = T("On the {0} {1}", Ordinal(week), names.DayNames[(int)start.DayOfWeek]);
            onLast.Content = T("On the {0} {1}", Ordinal(-1), names.DayNames[(int)start.DayOfWeek]);
            // "the last Friday" is offered too when the fourth one is also the month's last
            onLast.Visibility = week == 4 && start.AddDays(7).Month != start.Month ? Visibility.Visible : Visibility.Collapsed;
            var ends = endsKind.SelectedValue is int e ? e : 0;
            until.Visibility = ends == 1 ? Visibility.Visible : Visibility.Collapsed;
            count.Visibility = times.Visibility = ends == 2 ? Visibility.Visible : Visibility.Collapsed;
            summary.Text = r.Kind == RepeatKind.None || r.Interval < 1 || r.Count is < 1 ? "" : T("Repeats: {0}", r.Describe(start));
            summary.Visibility = summary.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Load()
        {
            reading = true;
            if (r.Kind == RepeatKind.Monthly)
            {
                onLast.IsChecked = r.OnWeekday && r.Last && Repeat.Week(startDate()) != -1;
                onWeekday.IsChecked = r.OnWeekday && !onLast.IsChecked.GetValueOrDefault();
                onDay.IsChecked = !r.OnWeekday;
            }
            else onDay.IsChecked = true;
            if (r.Days.Count == 0) foreach (var t in days.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()) t.IsChecked = (DayOfWeek)t.Tag == startDate().DayOfWeek;
            reading = false;
            Read();
        }
        Load();
        kind.SelectionChanged += (_, _) => Read();
        every.TextChanged += (_, _) => Read();
        count.TextChanged += (_, _) => Read();
        endsKind.SelectionChanged += (_, _) => Read();
        until.SelectedDateChanged += (_, _) => Read();
        foreach (var t in days.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>()) { t.Checked += (_, _) => Read(); t.Unchecked += (_, _) => Read(); }
        foreach (var b in new[] { onDay, onWeekday, onLast }) b.Checked += (_, _) => Read();
        void StartChanged()
        {
            // A weekly rule follows its start: the old start's weekday becomes the new one's.
            var now = startDate();
            if (r.Kind == RepeatKind.Weekly && now.DayOfWeek != shownStart.DayOfWeek)
            {
                reading = true;
                foreach (var t in days.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>())
                {
                    if ((DayOfWeek)t.Tag == shownStart.DayOfWeek) t.IsChecked = false;
                    if ((DayOfWeek)t.Tag == now.DayOfWeek) t.IsChecked = true;
                }
                reading = false;
            }
            if (onLast.IsChecked == true && !(Repeat.Week(now) == 4 && now.AddDays(7).Month != now.Month)) onWeekday.IsChecked = true;
            shownStart = now;
            Read();
        }
        return (panel, r, StartChanged);
    }
    /// <summary>
    /// The parts of a backup to write, or to bring back from one (only those it holds), and the passphrase that
    /// carries the accounts' passwords. Null when cancelled.
    /// </summary>
    public static (Backup.Part Parts, string? Passphrase)? BackupParts(Window owner, bool restore, Backup.Part offered, bool passwords)
    {
        var p = new StackPanel();
        p.Children.Add(Label(restore ? T("Bring back") : T("Back up")));
        var all = new CheckBox { Content = T("Everything"), IsChecked = true, Margin = new Thickness(0, 4, 0, 4), FontWeight = FontWeights.SemiBold };
        p.Children.Add(all);
        var boxes = Backup.Parts.Where(x => offered.HasFlag(x.Part)).Select(x => new CheckBox { Content = T(x.Name), Tag = x.Part, IsChecked = true, Margin = new Thickness(18, 4, 0, 0) }).ToList();
        foreach (var b in boxes) p.Children.Add(b);
        bool syncing = false;
        var pl = Label(restore ? T("Passphrase of the backup's passwords") : T("Passphrase for the passwords (empty: they stay out)")); pl.Margin = new Thickness(2, 14, 0, 4);
        var pass = new PasswordBox();
        System.Windows.Automation.AutomationProperties.SetName(pass, (string)pl.Text);
        p.Children.Add(pl); p.Children.Add(pass);
        var hint = new TextBlock { Text = restore ? T("Without it the accounts come back without their passwords.") : T("Accounts are saved without passwords unless you give one; you'll need it to restore them."),
            TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(hint);
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(restore ? T("Restore") : T("Back up"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Buttons(cancel, ok));
        void Refresh()
        {
            bool accounts = boxes.Any(b => (Backup.Part)b.Tag == Backup.Part.Accounts && b.IsChecked == true) && (!restore || passwords);
            pl.Visibility = pass.Visibility = hint.Visibility = accounts ? Visibility.Visible : Visibility.Collapsed;
            if (!syncing) all.IsChecked = boxes.All(b => b.IsChecked == true);
        }
        foreach (var b in boxes) b.Click += (_, _) => Refresh();
        all.Click += (_, _) => { syncing = true; foreach (var b in boxes) b.IsChecked = all.IsChecked; syncing = false; Refresh(); };
        Refresh();
        var w = Frame(owner, restore ? T("Restore from a backup") : T("Back up"), 440, p);
        (Backup.Part, string?)? result = null;
        ok.Click += (_, _) =>
        {
            var picked = boxes.Where(b => b.IsChecked == true).Aggregate(Backup.Part.None, (a, b) => a | (Backup.Part)b.Tag);
            if (picked == Backup.Part.None) { error.Text = T("Pick at least one part."); return; }
            result = (picked, pass.Visibility == Visibility.Visible && pass.Password.Length > 0 ? pass.Password : null);
            w.Close();
        };
        w.ShowDialog();
        return result;
    }

}
