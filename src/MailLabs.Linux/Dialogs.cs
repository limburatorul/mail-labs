using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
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
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new Border { Padding = new Thickness(20), Child = content },
    };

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
        var card = new Border { Child = body, Margin = new Thickness(30, 20, 30, 44), MinWidth = 320, Classes = { "capsule" }, CornerRadius = new CornerRadius(18) };
        w.Content = card;
        w.KeyDown += (_, e) => { if (e.Key == Key.Escape) w.Close(); };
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

    public static async Task ShowText(Window owner, string title, string text)
    {
        var w = new Window
        {
            Title = title, Width = 900, Height = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("monospace"), FontSize = 12, Margin = new Thickness(12) },
        };
        await w.ShowDialog(owner);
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

    /// <summary>Edits an event. True: saved. False: cancelled. Null: Delete pressed.</summary>
    public static async Task<bool?> EditEvent(Window owner, CalEvent ev)
    {
        var p = new StackPanel { Spacing = 2 };
        var title = new TextBox { Text = ev.Title };
        var date = new CalendarDatePicker { SelectedDate = ev.Start.Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var endDate = new CalendarDatePicker { SelectedDate = (ev.AllDay ? ev.End.AddDays(-1) : ev.End).Date, HorizontalAlignment = HorizontalAlignment.Stretch };
        var start = new TextBox { Text = ev.Start.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var end = new TextBox { Text = ev.End.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var allDay = new CheckBox { Content = T("All day"), IsChecked = ev.AllDay, Margin = new Thickness(0, 8, 0, 8) };
        var where = new TextBox { Text = ev.Location };
        var notes = new TextBox { Text = ev.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        void Put(Control c, int r, int col) { Grid.SetRow(c, r); Grid.SetColumn(c, col); grid.Children.Add(c); }
        Put(Label(T("Starts")), 0, 0); Put(date, 1, 0); var tl = Label(T("Time")); tl.Margin = new Thickness(10, 0, 0, 4); Put(tl, 0, 1); start.Margin = new Thickness(10, 0, 0, 0); Put(start, 1, 1);
        var el = Label(T("Ends")); el.Margin = new Thickness(2, 10, 0, 4); Put(el, 2, 0); Put(endDate, 3, 0); var tl2 = Label(T("Time")); tl2.Margin = new Thickness(10, 10, 0, 4); Put(tl2, 2, 1); end.Margin = new Thickness(10, 0, 0, 0); Put(end, 3, 1);
        p.Children.Add(Label(T("Title"))); p.Children.Add(title); p.Children.Add(grid); p.Children.Add(allDay);
        void Times() => start.IsEnabled = end.IsEnabled = allDay.IsChecked != true;
        allDay.IsCheckedChanged += (_, _) => Times();
        Times();
        p.Children.Add(Label(T("Where"))); p.Children.Add(where);
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 10, 0, 4); p.Children.Add(nl); p.Children.Add(notes);
        var error = new TextBlock { Foreground = (IBrush?)Application.Current!.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(T("Save"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete"), "danger"); del.IsVisible = ev.Id > 0;
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(ev.Id > 0 ? T("Event") : T("New event"), 460, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        cancel.Click += (_, _) => w.Close();
        ok.Click += (_, _) =>
        {
            if ((title.Text ?? "").Trim().Length == 0) { error.Text = T("Give it a title."); return; }
            var d = date.SelectedDate ?? DateTime.Today;
            var d2 = endDate.SelectedDate ?? d;
            ev.Title = title.Text!.Trim(); ev.Location = (where.Text ?? "").Trim(); ev.Notes = notes.Text ?? ""; ev.AllDay = allDay.IsChecked == true;
            if (ev.AllDay) { ev.Start = d; ev.End = (d2 < d ? d : d2).AddDays(1); }
            else
            {
                if (!ReadTime(start.Text ?? "", out var t1) || !ReadTime(end.Text ?? "", out var t2)) { error.Text = T("Write the times like {0}.", DateTime.Now.ToString("t", CultureInfo.CurrentCulture)); return; }
                ev.Start = d + t1;
                ev.End = d2 + t2;
                if (ev.End <= ev.Start) ev.End = ev.Start.AddHours(1);
            }
            result = true;
            w.Close();
        };
        w.Opened += (_, _) => title.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>Edits a task. True: saved. False: cancelled. Null: Delete pressed.</summary>
    public static async Task<bool?> EditTask(Window owner, TaskItem t)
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
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes); p.Children.Add(error);
        var ok = Pill(T("Save"), "primary"); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = Pill(T("Delete"), "danger"); del.IsVisible = t.Id > 0;
        p.Children.Add(Row(del, cancel, ok));
        var w = Frame(t.Id > 0 ? T("Task") : T("New task"), 420, p);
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
            t.Title = title.Text!.Trim(); t.Notes = notes.Text ?? "";
            result = true;
            w.Close();
        };
        w.Opened += (_, _) => title.Focus();
        await w.ShowDialog(owner);
        return result;
    }
}
