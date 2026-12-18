using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Small windows built in code: questions, a text, a time, an event, a task. Each is awaited (Avalonia dialogs are asynchronous).</summary>
static class Dialogs
{
    static TextBlock Label(string text) => new() { Text = text, Classes = { "label" } };

    static Button Pill(string text, string kind = "")
    {
        var b = new Button { Content = text, MinWidth = 76, Margin = new Thickness(8, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Classes.Add("pill");
        if (kind.Length > 0) b.Classes.Add(kind);
        return b;
    }

    static StackPanel Row(params Button[] buttons)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        foreach (var b in buttons) p.Children.Add(b);
        return p;
    }

    static Window Frame(string title, double width, Control content) => new()
    {
        Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new Border { Classes = { "card" }, Margin = new Thickness(12), Padding = new Thickness(20), Child = content },
    };

    /// <summary>
    /// The accounts handed to Mail Labs on a phone (<see cref="Transfer"/>): the code to scan, and what became of it.
    /// The code is drawn only here, after it was asked for, and goes away once used or run out.
    /// </summary>
    public static async Task SendToPhone(Window owner, Settings s)
    {
        TextBlock Text(string text, double top = 0) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, top, 0, 0) };
        var picture = new Image { Width = 240, Height = 240, Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapInterpolationMode(picture, Avalonia.Media.Imaging.BitmapInterpolationMode.None);
        Avalonia.Automation.AutomationProperties.SetName(picture, T("Code for the phone"));
        var status = Text("", 14);
        Avalonia.Automation.AutomationProperties.SetLiveSetting(status, Avalonia.Automation.AutomationLiveSetting.Polite);
        Button close = Pill(T("Close"), "primary"), again = Pill(T("New code"));
        var w = Frame(T("Send to phone"), 420, new StackPanel { Children = { Text(T("Open Mail Labs on your phone and scan this code. The phone must be on the same Wi-Fi network as this computer. The code works once, for two minutes.")), Text(T("Whoever scans it gets your accounts and their passwords: show it only to your own phone."), 8), picture, status, Row(again, close) } });

        Transfer.Offer? offer = null;
        async void Show()
        {
            offer?.Dispose();
            var mine = offer = Transfer.Open(s);
            picture.IsVisible = mine is not null;
            if (mine is null) { status.Text = T("This computer isn't on a local network."); return; }
            picture.Source = new Avalonia.Media.Imaging.Bitmap(new System.IO.MemoryStream(Transfer.Picture(mine.Code)));
            status.Text = T("Waiting for the phone…");
            string end;
            try { end = await mine.Sent ? T("The accounts are on the phone.") : T("The phone connected, but the line dropped. Show a new code and scan again."); }
            catch (OperationCanceledException) { end = T("The code has run out."); }
            if (offer != mine) return;   // a new code is up, or the window closed
            picture.Source = null;
            picture.IsVisible = false;
            status.Text = end;
        }
        again.Click += (_, _) => Show();
        close.Click += (_, _) => w.Close();
        close.IsCancel = true;
        w.Closed += (_, _) => { var last = offer; offer = null; last?.Dispose(); };
        Show();
        await w.ShowDialog(owner);
    }

    /// <summary>A question as a rounded card with a soft shadow. The first button is the answer it leads to (accent, or red when danger). -1 for Esc.</summary>
    public static async Task<int> Ask(Window owner, string text, string[] buttons, bool danger = false)
    {
        var w = new Window
        {
            WindowDecorations = WindowDecorations.None, TransparencyLevelHint = [WindowTransparencyLevel.Transparent], Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        int result = -1;
        var body = new StackPanel { Margin = new Thickness(24, 22, 20, 18) };
        body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, LineHeight = 20, FontSize = 13.5 });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            int index = i;
            var b = Pill(buttons[i], i == 0 ? (danger ? "dangerFill" : "primary") : "");
            if (i == 0) b.IsDefault = true;
            b.Click += (_, _) => { result = index; w.Close(); };
            row.Children.Add(b);
        }
        body.Children.Add(row);
        var card = new Border { Child = body, MinWidth = 320, Classes = { "dialog" } };   // elevation 3, with room around it for the shadow
        w.Content = card;
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// The passphrase of a secret key (Pgp.AskPassphrase), as the same card as Ask. <paramref name="key"/> comes as
    /// "Name &lt;address&gt; (last 16 hex of the fingerprint)". Null when cancelled.
    /// </summary>
    public static async Task<string?> Passphrase(Window owner, string key, bool wrong)
    {
        var w = new Window
        {
            WindowDecorations = WindowDecorations.None, TransparencyLevelHint = [WindowTransparencyLevel.Transparent], Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = T("Passphrase"),
        };
        int cut = key.LastIndexOf(" (", StringComparison.Ordinal);
        string who = cut > 0 ? key[..cut] : key, id = cut > 0 ? key[(cut + 2)..].TrimEnd(')') : "";
        var body = new StackPanel { Margin = new Thickness(24, 22, 20, 18), Width = 380 };
        body.Children.Add(new TextBlock { Text = T("Passphrase for {0}", who), TextWrapping = TextWrapping.Wrap, LineHeight = 20, FontSize = 13.5 });
        if (id.Length > 0)
            body.Children.Add(new TextBlock { Text = string.Join(" ", Enumerable.Range(0, id.Length / 4).Select(i => id.Substring(i * 4, 4))), Classes = { "hint" }, FontFamily = new FontFamily("monospace"), Margin = new Thickness(0, 4, 0, 0) });
        var box = new TextBox { PasswordChar = '•', Margin = new Thickness(0, 14, 0, 0) };
        Avalonia.Automation.AutomationProperties.SetName(box, T("Passphrase"));
        body.Children.Add(box);
        body.Children.Add(new TextBlock { Text = T("Wrong passphrase, try again."), Foreground = (IBrush?)Application.Current!.FindResource("Amber"), FontSize = 12, Margin = new Thickness(2, 8, 0, 0), IsVisible = wrong });
        var ok = Pill(T("OK"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel"));
        body.Children.Add(Row(cancel, ok));
        string? result = null;
        ok.Click += (_, _) => { if ((box.Text ?? "").Length == 0) { box.Focus(); return; } result = box.Text; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Content = new Border { Child = body, Classes = { "dialog" } };
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };
        w.Opened += (_, _) => box.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>A new key pair: for which address, the passphrase twice, when it expires. Null when cancelled.</summary>
    public static async Task<(Identity For, string Passphrase, DateTime? Expires)?> NewKey(Window owner, IReadOnlyList<Identity> identities)
    {
        var p = new StackPanel();
        var who = new ComboBox { ItemsSource = identities, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 12) };
        var pass = new TextBox { PasswordChar = '•', Margin = new Thickness(0, 0, 0, 12) };
        var again = new TextBox { PasswordChar = '•', Margin = new Thickness(0, 0, 0, 12) };
        var years = new[] { new Choice(T("Never"), 0), new Choice(N(1, "{0} year", "{0} years"), 1), new Choice(N(2, "{0} year", "{0} years"), 2), new Choice(N(3, "{0} year", "{0} years"), 3) };
        var expires = new ComboBox { ItemsSource = years, SelectedIndex = 0, Width = 160 };
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        p.Children.Add(Label(T("For"))); p.Children.Add(who);
        p.Children.Add(Label(T("Passphrase"))); p.Children.Add(pass);
        p.Children.Add(Label(T("Repeat passphrase"))); p.Children.Add(again);
        p.Children.Add(Label(T("Expires"))); p.Children.Add(expires);
        p.Children.Add(new TextBlock { Text = T("Without the passphrase the key can't be used. Mail Labs can't recover it."), Classes = { "hint" }, Margin = new Thickness(2, 12, 0, 0) });
        p.Children.Add(error);
        var ok = Pill(T("Make key"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Row(cancel, ok));
        var w = Frame(T("New key"), 420, p);
        (Identity, string, DateTime?)? result = null;
        ok.Click += (_, _) =>
        {
            if ((pass.Text ?? "").Length == 0) { error.Text = T("Choose a passphrase."); pass.Focus(); return; }
            if (pass.Text != again.Text) { error.Text = T("The passphrases don't match."); again.Focus(); again.SelectAll(); return; }
            if (who.SelectedItem is not Identity id) return;
            int y = expires.SelectedItem is Choice { Value: int n } ? n : 0;
            result = (id, pass.Text!, y == 0 ? null : DateTime.Now.AddYears(y));
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        w.Opened += (_, _) => pass.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    public static async Task<bool> Confirm(Window owner, string text, string yes, bool danger = false) => await Ask(owner, text, [yes, T("Cancel")], danger) == 0;
    public static Task Tell(Window owner, string text) => Ask(owner, text, [T("OK")]);

    public static async Task<string?> Input(Window owner, string title, string label, string value = "", bool password = false)
    {
        var p = new StackPanel();
        p.Children.Add(Label(label));
        var box = new TextBox { Text = value, PasswordChar = password ? '•' : '\0' };
        p.Children.Add(box);
        var ok = Pill(T("OK"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Row(cancel, ok));
        var w = Frame(title, 420, p);
        string? result = null;
        ok.Click += (_, _) => { result = box.Text?.Trim(); w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>A note on a message. The new text; "" when Delete was pressed; null when cancelled.</summary>
    public static async Task<string?> EditNote(Window owner, string? text)
    {
        var p = new StackPanel();
        var box = new TextBox { Text = text ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, MaxHeight = 260 };
        p.Children.Add(Label(T("Only you see it, on this computer.")));
        p.Children.Add(box);
        var ok = Pill(T("Save"), "primary");
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete note"), "danger"); del.IsVisible = !string.IsNullOrEmpty(text);
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(T("Note"), 440, p);
        string? result = null;
        ok.Click += (_, _) => { result = (box.Text ?? "").Trim(); w.Close(); };
        del.Click += (_, _) => { result = ""; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        w.Opened += (_, _) => { box.Focus(); box.CaretIndex = box.Text?.Length ?? 0; };
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>A text to read. With <paramref name="yes"/> it asks: that button and Cancel stand under the text; true when it was pressed.</summary>
    public static async Task<bool> ShowText(Window owner, string title, string text, string? yes = null)
    {
        var root = new DockPanel { Margin = new Thickness(12) };
        var w = new Window { Title = title, Width = 900, Height = yes is null ? 620 : 460, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = root };
        bool result = false;
        if (yes is not null)
        {
            var ok = Pill(yes, "primary"); ok.IsDefault = true;
            var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
            ok.Click += (_, _) => { result = true; w.Close(); };
            cancel.Click += (_, _) => w.Close();
            var row = Row(cancel, ok);
            DockPanel.SetDock(row, Dock.Bottom);
            root.Children.Add(row);
        }
        root.Children.Add(new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("monospace"), FontSize = 12, VerticalContentAlignment = VerticalAlignment.Top });
        await w.ShowDialog(owner);
        return result;
    }

    static bool ReadTime(string text, out TimeSpan t)
    {
        t = default;
        if (!DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var d)) return false;
        t = d.TimeOfDay;
        return true;
    }

    /// <summary>A day and a time (send later, snooze until). Null when cancelled.</summary>
    public static async Task<DateTime?> PickTime(Window owner, string title, DateTime initial)
    {
        var p = new StackPanel();
        var date = new CalendarDatePicker { SelectedDate = initial.Date, DisplayDateStart = DateTime.Today, HorizontalAlignment = HorizontalAlignment.Stretch };
        var time = new TextBox { Text = initial.ToString("t", CultureInfo.CurrentCulture), Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(Label(T("Day"))); p.Children.Add(date);
        var tl = Label(T("Time")); tl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(tl); p.Children.Add(time); p.Children.Add(error);
        var ok = Pill(T("OK"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Row(cancel, ok));
        var w = Frame(title, 340, p);
        DateTime? result = null;
        ok.Click += (_, _) =>
        {
            if (!ReadTime(time.Text ?? "", out var t)) { error.Text = T("Write the time like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
            var when = (date.SelectedDate ?? DateTime.Today) + t;
            if (when <= DateTime.Now) { error.Text = T("Pick a time that hasn't passed."); return; }
            result = when;
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>Shown for reading: text stays selectable and looks as it does, nothing else takes input.</summary>
    public static void ReadOnly(Control panel)
    {
        foreach (var c in panel.GetLogicalDescendants().OfType<Control>())
            if (c is TextBox t) t.IsReadOnly = true;
            else if (c is ComboBox or CalendarDatePicker or ToggleButton) { c.IsHitTestVisible = false; c.Focusable = false; }
    }

    static string Ordinal(int week) => week switch { 1 => T("first"), 2 => T("second"), 3 => T("third"), 4 => T("fourth"), _ => T("last") };

    /// <summary>A calendar's colour as a brush (data, not theme); the accent when it has none.</summary>
    public static IBrush CalendarBrush(string color) =>
        Color.TryParse(color, out var c) ? new SolidColorBrush(c) : (IBrush?)Application.Current!.FindResource(Application.Current!.ActualThemeVariant, "Accent") ?? Brushes.Gray;

    /// <summary>
    /// Edits an event: its calendar, times, how it repeats. True: saved. False: cancelled. Null: Delete pressed.
    /// An event in a read-only calendar opens for reading only.
    /// </summary>
    public static async Task<bool?> EditEvent(Window owner, CalEvent ev)
    {
        bool readOnly = !DavSync.CanEdit(ev.Calendar);
        var culture = CultureInfo.CurrentCulture;
        var p = new StackPanel();
        var fields = new StackPanel { Spacing = 2 };
        var title = new TextBox { Text = ev.Title };
        var date = new CalendarDatePicker { SelectedDate = ev.Start.Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var endDate = new CalendarDatePicker { SelectedDate = (ev.AllDay ? ev.End.AddDays(-1) : ev.End).Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var start = new TextBox { Text = ev.Start.ToString("t", culture), Width = 110 };
        var end = new TextBox { Text = ev.End.ToString("t", culture), Width = 110 };
        var allDay = new CheckBox { Content = T("All day"), IsChecked = ev.AllDay, Margin = new Thickness(0, 8, 0, 8) };
        var where = new TextBox { Text = ev.Location };
        var notes = new TextBox { Text = ev.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };

        // Which calendar: this computer first, then the writable ones that are on. A read-only one only shows its name.
        var calendars = DavSync.Calendars();
        if (calendars.All(c => c.Id != ev.Calendar))
        {
            if (ev.Id > 0 && DavSync.Collections().FirstOrDefault(c => c.Id == ev.Calendar) is { } other) calendars.Add(other);
            else ev.Calendar = "local";   // a new event whose last-used calendar was switched off
        }
        var calendar = new ComboBox
        {
            ItemsSource = calendars, SelectedItem = calendars.First(c => c.Id == ev.Calendar), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = CollectionTemplate,
        };
        if (readOnly) fields.Children.Add(new TextBlock { Text = T("This calendar is read-only."), Classes = { "hint" }, Margin = new Thickness(2, 0, 0, 8) });
        fields.Children.Add(Label(T("Title"))); fields.Children.Add(title);
        if (calendars.Count > 1)
        {
            var cl = Label(T("Calendar")); cl.Margin = new Thickness(2, 10, 0, 4);
            fields.Children.Add(cl); fields.Children.Add(calendar);
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        void Put(Control c, int r, int col) { Grid.SetRow(c, r); Grid.SetColumn(c, col); grid.Children.Add(c); }
        Put(Label(T("Starts")), 0, 0); Put(date, 1, 0); var tl = Label(T("Time")); tl.Margin = new Thickness(10, 0, 0, 4); Put(tl, 0, 1); start.Margin = new Thickness(10, 0, 0, 0); Put(start, 1, 1);
        var el = Label(T("Ends")); el.Margin = new Thickness(2, 10, 0, 4); Put(el, 2, 0); Put(endDate, 3, 0); var tl2 = Label(T("Time")); tl2.Margin = new Thickness(10, 10, 0, 4); Put(tl2, 2, 1); end.Margin = new Thickness(10, 0, 0, 0); Put(end, 3, 1);
        fields.Children.Add(grid); fields.Children.Add(allDay);
        void Times() => start.IsEnabled = end.IsEnabled = allDay.IsChecked != true;
        allDay.IsCheckedChanged += (_, _) => Times();
        Times();

        // ---- repeat: never, every day, week, month or year; every N; which days; until when ----
        var rep = Repeat.From(ev.Rule, ev.Start);
        var kinds = new List<Choice> { new(T("Never"), RepeatKind.None), new(T("Every day"), RepeatKind.Daily), new(T("Every week"), RepeatKind.Weekly), new(T("Every month"), RepeatKind.Monthly), new(T("Every year"), RepeatKind.Yearly) };
        if (rep.Kind == RepeatKind.Custom) kinds.Add(new(T("Custom"), RepeatKind.Custom));   // another app's rule: kept as it is unless something else is picked
        var repeat = new ComboBox { ItemsSource = kinds, SelectedItem = kinds.First(k => (RepeatKind)k.Value == rep.Kind), Width = 200 };
        var rl = Label(T("Repeat")); rl.Margin = new Thickness(2, 2, 0, 4);
        fields.Children.Add(rl); fields.Children.Add(repeat);

        var every = new TextBox { Text = rep.Interval.ToString(culture), Width = 56, MinWidth = 56, HorizontalContentAlignment = HorizontalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(every, T("Every"));
        var unit = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var everyRow = new StackPanel { Orientation = Orientation.Horizontal };
        everyRow.Children.Add(new TextBlock { Text = T("Every"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        everyRow.Children.Add(every); everyRow.Children.Add(unit);

        var dayToggles = new List<(DayOfWeek Day, ToggleButton Button)>();
        var daysRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var d in Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)))   // Monday first
        {
            var b = new ToggleButton { Content = culture.DateTimeFormat.GetAbbreviatedDayName(d), Classes = { "chip" }, MinWidth = 44, HorizontalContentAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(b, culture.DateTimeFormat.GetDayName(d));
            Avalonia.Automation.AutomationProperties.SetName(b, culture.DateTimeFormat.GetDayName(d));
            dayToggles.Add((d, b));
            daysRow.Children.Add(b);
        }
        foreach (var (d, b) in dayToggles) b.IsChecked = rep.Kind == RepeatKind.Weekly ? rep.Days.Contains(d) : d == ev.Start.DayOfWeek;

        var byDay = new RadioButton { GroupName = "monthly", IsChecked = !rep.OnWeekday };
        var byWeekday = new RadioButton { GroupName = "monthly", IsChecked = rep.OnWeekday && !rep.Last };
        var byLast = new RadioButton { GroupName = "monthly", IsChecked = rep.OnWeekday && rep.Last };
        var monthRow = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        monthRow.Children.Add(byDay); monthRow.Children.Add(byWeekday); monthRow.Children.Add(byLast);

        var endKinds = new[] { new Choice(T("Never"), 0), new Choice(T("On"), 1), new Choice(T("After"), 2) };
        var ends = new ComboBox { ItemsSource = endKinds, SelectedIndex = rep.Count is not null ? 2 : rep.Until is not null ? 1 : 0, Width = 120, VerticalAlignment = VerticalAlignment.Center };
        var until = new CalendarDatePicker { SelectedDate = rep.Until ?? ev.Start.Date.AddMonths(3), Margin = new Thickness(8, 0, 0, 0), Width = 160 };
        var count = new TextBox { Text = (rep.Count ?? 10).ToString(culture), Width = 56, MinWidth = 56, Margin = new Thickness(8, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(count, T("After"));
        var times = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var endsRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        endsRow.Children.Add(new TextBlock { Text = T("Ends"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        endsRow.Children.Add(ends); endsRow.Children.Add(until); endsRow.Children.Add(count); endsRow.Children.Add(times);

        var repeatBox = new StackPanel();
        repeatBox.Children.Add(everyRow); repeatBox.Children.Add(daysRow); repeatBox.Children.Add(monthRow); repeatBox.Children.Add(endsRow);
        var repeatCard = new Border { Child = repeatBox, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10), Margin = new Thickness(0, 8, 0, 0) };
        repeatCard.Bind(Border.BackgroundProperty, repeatCard.GetResourceObservable("Well"));
        var summary = new TextBlock { Classes = { "hint" }, Margin = new Thickness(2, 6, 0, 0) };
        fields.Children.Add(repeatCard); fields.Children.Add(summary);

        DateTime Day() => date.SelectedDate ?? ev.Start.Date;
        int Number(TextBox box, int fallback) => int.TryParse(box.Text, NumberStyles.Integer, culture, out var n) && n is >= 1 and <= 999 ? n : fallback;
        bool syncing = false;
        void SyncRepeat()
        {
            if (syncing) return;
            syncing = true;
            var d = Day();
            rep.Kind = repeat.SelectedItem is Choice { Value: RepeatKind k } ? k : RepeatKind.None;
            rep.Interval = Number(every, 1);
            unit.Text = rep.Kind switch
            {
                RepeatKind.Daily => T("day(s)"), RepeatKind.Weekly => T("week(s)"),
                RepeatKind.Monthly => T("month(s)"), _ => T("year(s)"),
            };
            repeatCard.IsVisible = rep.Kind is not (RepeatKind.None or RepeatKind.Custom);
            daysRow.IsVisible = rep.Kind == RepeatKind.Weekly;
            monthRow.IsVisible = rep.Kind == RepeatKind.Monthly;
            rep.Days = [.. dayToggles.Where(t => t.Button.IsChecked == true).Select(t => t.Day)];
            byDay.Content = T("On day {0}", d.Day);
            byWeekday.Content = T("On the {0} {1}", Ordinal(Repeat.Week(d)), culture.DateTimeFormat.GetDayName(d.DayOfWeek));
            byLast.Content = T("On the {0} {1}", T("last"), culture.DateTimeFormat.GetDayName(d.DayOfWeek));
            byLast.IsVisible = Repeat.Week(d) != -1 && d.AddDays(7).Month != d.Month;   // the fourth one is also the last: offer both
            if (!byLast.IsVisible && byLast.IsChecked == true) byWeekday.IsChecked = true;
            rep.OnWeekday = byDay.IsChecked != true;
            rep.Last = byLast.IsChecked == true;
            int endKind = ends.SelectedItem is Choice { Value: int e } ? e : 0;
            until.IsVisible = endKind == 1;
            count.IsVisible = times.IsVisible = endKind == 2;
            rep.Until = endKind == 1 ? until.SelectedDate : null;
            rep.Count = endKind == 2 ? Number(count, 10) : null;
            times.Text = N(rep.Count ?? 10, "time", "times");
            summary.Text = rep.Kind == RepeatKind.None ? "" : T("Repeats: {0}", rep.Describe(d));
            summary.IsVisible = summary.Text.Length > 0;
            syncing = false;
        }
        var lastDay = Day();
        date.SelectedDateChanged += (_, _) =>
        {
            // a weekly rule follows the start to its new weekday
            var d = Day();
            if (d.DayOfWeek != lastDay.DayOfWeek && dayToggles.First(t => t.Day == lastDay.DayOfWeek).Button is { IsChecked: true } old)
            {
                old.IsChecked = false;
                dayToggles.First(t => t.Day == d.DayOfWeek).Button.IsChecked = true;
            }
            lastDay = d;
            SyncRepeat();
        };
        repeat.SelectionChanged += (_, _) => SyncRepeat();
        ends.SelectionChanged += (_, _) => SyncRepeat();
        until.SelectedDateChanged += (_, _) => SyncRepeat();
        every.TextChanged += (_, _) => SyncRepeat();
        count.TextChanged += (_, _) => SyncRepeat();
        foreach (var (_, b) in dayToggles) b.IsCheckedChanged += (_, _) => SyncRepeat();
        foreach (var r in new[] { byDay, byWeekday, byLast }) r.IsCheckedChanged += (_, _) => SyncRepeat();
        SyncRepeat();

        var wl = Label(T("Where")); wl.Margin = new Thickness(2, 10, 0, 4);
        fields.Children.Add(wl); fields.Children.Add(where);
        // The reminder, and the people invited: theirs to change only when we organize it.
        var alarms = CalEvent.AlarmChoices(ev.AlarmOrDefault).Select(a => new Choice(a.Text, a.Minutes)).ToList();
        var alarm = new ComboBox { ItemsSource = alarms, SelectedItem = alarms.First(a => (int)a.Value == ev.AlarmOrDefault), Width = 220 };
        Avalonia.Automation.AutomationProperties.SetName(alarm, T("Reminder"));
        var al = Label(T("Reminder")); al.Margin = new Thickness(2, 10, 0, 4); fields.Children.Add(al); fields.Children.Add(alarm);
        bool organizing = Invites.Organizing(ev);
        var people = new TextBox { Text = Invites.Format(ev.Attendees), IsReadOnly = !organizing, TextWrapping = TextWrapping.Wrap };
        Avalonia.Automation.AutomationProperties.SetName(people, T("Invite"));
        var pl = Label(organizing ? T("Invite (addresses)") : T("Invited by {0}", ev.Organizer)); pl.Margin = new Thickness(2, 10, 0, 4); fields.Children.Add(pl); fields.Children.Add(people);
        if (ev.Attendees.Count > 0) fields.Children.Add(new TextBlock { Text = Invites.Answers(ev.Attendees), Classes = { "hint" }, Margin = new Thickness(2, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 10, 0, 4); fields.Children.Add(nl); fields.Children.Add(notes);
        p.Children.Add(fields);
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        p.Children.Add(error);
        var ok = Pill(T("Save"), "primary"); ok.IsDefault = true; ok.IsVisible = !readOnly;
        var cancel = Pill(readOnly ? T("Close") : T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete"), "danger"); del.IsVisible = ev.Id > 0 && !readOnly;
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(ev.Id > 0 ? T("Event") : T("New event"), 480, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        ok.Click += (_, _) =>
        {
            if ((title.Text ?? "").Trim().Length == 0) { error.Text = T("Give it a title."); return; }
            var d = date.SelectedDate ?? DateTime.Today;
            var d2 = endDate.SelectedDate ?? d;
            DateTime s1, e1;
            if (allDay.IsChecked == true) { s1 = d; e1 = (d2 < d ? d : d2).AddDays(1); }
            else
            {
                if (!ReadTime(start.Text ?? "", out var t1) || !ReadTime(end.Text ?? "", out var t2)) { error.Text = T("Write the times like {0}.", DateTime.Now.ToString("t", culture)); return; }
                s1 = d + t1;
                e1 = d2 + t2;
                if (e1 <= s1) e1 = s1.AddHours(1);
            }
            SyncRepeat();
            if (repeatCard.IsVisible && Number(every, 0) == 0) { error.Text = T("Use a number from 1 to 999."); every.Focus(); return; }
            if (count.IsVisible && Number(count, 0) == 0) { error.Text = T("Use a number from 1 to 999."); count.Focus(); return; }
            if (rep.Until is { } u && u.Date < d) { error.Text = T("The repeat can't end before the event starts."); return; }
            if (Invites.Parse(people.Text ?? "", ev.Attendees) is not { } invited) { error.Text = T("One of the addresses doesn't look right."); return; }
            if (organizing) ev.Attendees = invited;
            ev.Alarm = alarm.SelectedItem is Choice { Value: int minutes } ? minutes : null;
            ev.Title = title.Text!.Trim(); ev.Location = (where.Text ?? "").Trim(); ev.Notes = notes.Text ?? ""; ev.AllDay = allDay.IsChecked == true;
            ev.Start = s1; ev.End = e1;
            ev.Rule = rep.ToRule(ev.Start, ev.AllDay);
            if (calendar.SelectedItem is DavCollection c) ev.Calendar = c.Id;
            result = true;
            w.Close();
        };
        if (readOnly) ReadOnly(fields);
        w.Opened += (_, _) => { if (!readOnly) title.Focus(); };
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>Edits a task. True: saved. False: cancelled. Null: Delete pressed.</summary>
    /// <param name="open">Opens the message the task was made from (its Message-ID).</param>
    public static async Task<bool?> EditTask(Window owner, TaskItem t, Action<string>? open = null)
    {
        var p = new StackPanel();
        var title = new TextBox { Text = t.Title };
        var hasDue = new CheckBox { Content = T("Due"), IsChecked = t.Due is not null, Margin = new Thickness(0, 12, 0, 6) };
        var date = new CalendarDatePicker { SelectedDate = (t.Due ?? DateTime.Today.AddDays(1)).Date };
        var time = new TextBox { Text = (t.Due ?? DateTime.Today.AddDays(1).AddHours(9)).ToString("t", CultureInfo.CurrentCulture), Width = 110, Margin = new Thickness(8, 0, 0, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(date); row.Children.Add(time);
        void Due() => row.IsEnabled = hasDue.IsChecked == true;
        hasDue.IsCheckedChanged += (_, _) => Due();
        Due();
        var notes = new TextBox { Text = t.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(Label(T("Task"))); p.Children.Add(title); p.Children.Add(hasDue); p.Children.Add(row);
        var priorities = TaskItem.Priorities.Select(x => new Choice(x.Text, x.Value)).ToList();
        var repeats = TaskItem.Repeats(t.Rule).Select(x => new Choice(x.Text, x.Rule)).ToList();
        var priority = new ComboBox { ItemsSource = priorities, SelectedItem = priorities.First(x => (int)x.Value == t.PriorityChoice), Width = 160 };
        var repeat = new ComboBox { ItemsSource = repeats, SelectedItem = repeats.First(x => (string)x.Value == t.Rule), Width = 160, Margin = new Thickness(12, 0, 0, 0) };
        Avalonia.Automation.AutomationProperties.SetName(priority, T("Priority"));
        Avalonia.Automation.AutomationProperties.SetName(repeat, T("Repeat"));
        var labels = new Grid { ColumnDefinitions = new ColumnDefinitions("172,*"), Margin = new Thickness(0, 12, 0, 4) };
        var rl = Label(T("Repeat")); Grid.SetColumn(rl, 1);
        labels.Children.Add(Label(T("Priority"))); labels.Children.Add(rl);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        choices.Children.Add(priority); choices.Children.Add(repeat);
        p.Children.Add(labels); p.Children.Add(choices);
        // Which list, when a server has task lists too.
        var lists = DavSync.TaskLists();
        var list = new ComboBox { ItemsSource = lists, SelectedItem = lists.FirstOrDefault(c => c.Id == t.List) ?? lists[0], HorizontalAlignment = HorizontalAlignment.Stretch, ItemTemplate = CollectionTemplate };
        Avalonia.Automation.AutomationProperties.SetName(list, T("List"));
        if (lists.Count > 1) { var ll = Label(T("List")); ll.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(ll); p.Children.Add(list); }
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes); p.Children.Add(error);
        var ok = Pill(T("Save"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete"), "danger"); del.IsVisible = t.Id > 0;
        var mail = Pill(T("Open the message")); mail.HorizontalAlignment = HorizontalAlignment.Left; mail.Margin = new Thickness(0, 10, 0, 0);
        if (open is not null && t.MsgId.Length > 0 && Store.MessageByMsgId(t.MsgId) is not null) p.Children.Insert(p.Children.IndexOf(error), mail);
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(t.Id > 0 ? T("Task") : T("New task"), 420, p);
        mail.Click += (_, _) => { w.Close(); open?.Invoke(t.MsgId); };
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        ok.Click += (_, _) =>
        {
            if ((title.Text ?? "").Trim().Length == 0) { error.Text = T("Give it a name."); return; }
            if (hasDue.IsChecked == true)
            {
                if (!ReadTime(time.Text ?? "", out var tm)) { error.Text = T("Write the time like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
                t.Due = (date.SelectedDate ?? DateTime.Today) + tm;
            }
            else t.Due = null;
            var rule = repeat.SelectedItem is Choice { Value: string r } ? r : "";
            if (rule.Length > 0 && t.Due is null) { error.Text = T("A task that repeats needs a due date."); return; }
            t.Rule = rule;
            if (priority.SelectedItem is Choice { Value: int pr } && pr != t.PriorityChoice) t.Priority = pr;
            t.Title = title.Text!.Trim(); t.Notes = notes.Text ?? "";
            t.List = ((DavCollection)list.SelectedItem!).Id;
            result = true;
            w.Close();
        };
        w.Opened += (_, _) => title.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>A calendar or task list in a picker: its colour dot and name.</summary>
    static readonly Avalonia.Controls.Templates.FuncDataTemplate<DavCollection> CollectionTemplate = new((c, _) =>
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 9, Height = 9, Fill = CalendarBrush(c?.Color ?? ""), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = c?.Name ?? "", VerticalAlignment = VerticalAlignment.Center });
        return row;
    });

    /// <summary>An account group: its name and which accounts are in it. True: saved; false: cancelled; null: Delete pressed.</summary>
    public static async Task<bool?> EditGroup(Window owner, AccountGroup g, IReadOnlyList<Account> accounts)
    {
        var p = new StackPanel();
        var name = new TextBox { Text = g.Name };
        Avalonia.Automation.AutomationProperties.SetName(name, T("Name"));
        p.Children.Add(Label(T("Name"))); p.Children.Add(name);
        var al = Label(T("Accounts")); al.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(al);
        var boxes = accounts.Select(a => new CheckBox { Content = a.Title, Tag = a.Id, IsChecked = g.Accounts.Contains(a.Id), Margin = new Thickness(0, 4, 0, 0) }).ToList();
        foreach (var b in boxes) p.Children.Add(b);
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(T("Save"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete"), "danger"); del.IsVisible = g.Name.Length > 0;
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(T("Account group"), 400, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        ok.Click += (_, _) =>
        {
            if ((name.Text ?? "").Trim().Length == 0) { error.Text = T("Give it a name."); return; }
            var picked = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag!).ToList();
            if (picked.Count == 0) { error.Text = T("Pick at least one account."); return; }
            g.Name = name.Text!.Trim(); g.Accounts = picked;
            result = true;
            w.Close();
        };
        w.Opened += (_, _) => name.Focus();
        await w.ShowDialog(owner);
        return result;
    }
    /// <summary>
    /// The parts of a backup to write, or to bring back from one (only those it holds), and the passphrase that
    /// carries the accounts' passwords. Null when cancelled.
    /// </summary>
    public static async Task<(Backup.Part Parts, string? Passphrase)?> BackupParts(Window owner, bool restore, Backup.Part offered, bool passwords)
    {
        var p = new StackPanel();
        p.Children.Add(Label(restore ? T("Bring back") : T("Back up")));
        var all = new CheckBox { Content = T("Everything"), IsChecked = true, Margin = new Thickness(0, 4, 0, 4), FontWeight = FontWeight.SemiBold };
        p.Children.Add(all);
        var boxes = Backup.Parts.Where(x => offered.HasFlag(x.Part)).Select(x => new CheckBox { Content = T(x.Name), Tag = x.Part, IsChecked = true, Margin = new Thickness(18, 4, 0, 0) }).ToList();
        foreach (var b in boxes) p.Children.Add(b);
        bool syncing = false;
        var pl = Label(restore ? T("Passphrase of the backup's passwords") : T("Passphrase for the passwords (empty: they stay out)")); pl.Margin = new Thickness(2, 14, 0, 4);
        var pass = new TextBox { PasswordChar = '•' };
        Avalonia.Automation.AutomationProperties.SetName(pass, pl.Text);
        p.Children.Add(pl); p.Children.Add(pass);
        var hint = new TextBlock { Text = restore ? T("Without it the accounts come back without their passwords.") : T("Accounts are saved without passwords unless you give one; you'll need it to restore them."),
            TextWrapping = TextWrapping.Wrap, Classes = { "hint" }, Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(hint);
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(restore ? T("Restore") : T("Back up"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        p.Children.Add(Row(cancel, ok));
        void Refresh()
        {
            bool accounts = boxes.Any(b => (Backup.Part)b.Tag! == Backup.Part.Accounts && b.IsChecked == true) && (!restore || passwords);
            pl.IsVisible = pass.IsVisible = hint.IsVisible = accounts;
            if (!syncing) all.IsChecked = boxes.All(b => b.IsChecked == true);
        }
        foreach (var b in boxes) b.Click += (_, _) => Refresh();
        all.Click += (_, _) => { syncing = true; foreach (var b in boxes) b.IsChecked = all.IsChecked; syncing = false; Refresh(); };
        Refresh();
        var w = Frame(restore ? T("Restore from a backup") : T("Back up"), 440, p);
        (Backup.Part, string?)? result = null;
        cancel.Click += (_, _) => w.Close();
        ok.Click += (_, _) =>
        {
            var picked = boxes.Where(b => b.IsChecked == true).Aggregate(Backup.Part.None, (a, b) => a | (Backup.Part)b.Tag!);
            if (picked == Backup.Part.None) { error.Text = T("Pick at least one part."); return; }
            result = (picked, pass.IsVisible && (pass.Text ?? "").Length > 0 ? pass.Text : null);
            w.Close();
        };
        await w.ShowDialog(owner);
        return result;
    }

}
