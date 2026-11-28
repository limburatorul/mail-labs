using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Small windows that don't deserve a file of their own.</summary>
public static class Dialogs
{
    static Window Frame(Window owner, string title, double width, UIElement content)
    {
        var w = new Window
        {
            Title = title, Owner = owner, Width = width, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"), FontSize = 13,
            Content = new Border { Padding = new Thickness(20), Child = content },
        };
        w.SetResourceReference(Control.BackgroundProperty, "Ground");
        w.SetResourceReference(Control.ForegroundProperty, "Text0");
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
    public static int Ask(Window owner, string text, string[] buttons, bool danger = false)
    {
        var w = new Window
        {
            Owner = owner, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"), FontSize = 13.5,
        };
        int result = -1;
        var card = new Grid { Margin = new Thickness(40, 24, 40, 56), MaxWidth = 440, MinWidth = 320 };   // room around it for the shadow
        var glass = new Border { CornerRadius = new CornerRadius(18), Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("Ambient2") };
        glass.SetResourceReference(Border.BackgroundProperty, "GlassStrong");
        var ring = new Border { CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1), Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("Contact2") };
        ring.SetResourceReference(Border.BorderBrushProperty, "ShadowRing");
        var body = new StackPanel { Margin = new Thickness(24, 22, 20, 18) };
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Text0");
        body.Children.Add(message);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        // Shown right to left so the leading answer sits at the right edge, where the eye ends.
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            int index = i;
            var b = new Button { Content = buttons[i], Margin = new Thickness(8, 0, 0, 0), MinWidth = 76 };
            b.Style = (Style)Application.Current.FindResource(i == 0 ? (danger ? "DangerFill" : "PrimaryPill") : "Pill");
            if (i == 0) b.IsDefault = true;
            b.Click += (_, _) => { result = index; w.Close(); };
            row.Children.Add(b);
        }
        body.Children.Add(row);
        card.Children.Add(glass); card.Children.Add(ring); card.Children.Add(body);
        w.Content = card;
        w.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) w.Close(); };
        w.ShowDialog();
        return result;
    }

    public static bool Confirm(Window owner, string text, string yes, bool danger = false) => Ask(owner, text, [yes, T("Cancel")], danger) == 0;
    public static void Tell(Window owner, string text) => Ask(owner, text, [T("OK")]);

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

    public static void ShowText(Window owner, string title, string text)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 560,
        };
        var w = Frame(owner, title, 900, box);
        w.ResizeMode = ResizeMode.CanResize;
        w.ShowDialog();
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
    public static bool? EditTask(Window owner, TaskItem t)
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
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes); p.Children.Add(error);
        var ok = Pill(T("Save"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = t.Id > 0 ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, t.Id > 0 ? T("Task") : T("New task"), 420, p);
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
            t.Title = title.Text.Trim(); t.Notes = notes.Text;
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
        var p = new StackPanel();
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
        p.Children.Add(Label(T("Where"))); p.Children.Add(where);
        var nl = Label(T("Notes")); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes);
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill(T("Save"), true); ok.IsDefault = true;
        var cancel = Pill(T("Cancel")); cancel.IsCancel = true;
        var del = new Button { Content = T("Delete"), Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = ev.Id > 0 ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, ev.Id > 0 ? T("Event") : T("New event"), 460, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        ok.Click += (_, _) =>
        {
            if (title.Text.Trim().Length == 0) { error.Text = T("Give it a title."); return; }
            var d = date.SelectedDate ?? DateTime.Today;
            var d2 = endDate.SelectedDate ?? d;
            ev.Title = title.Text.Trim(); ev.Location = where.Text.Trim(); ev.Notes = notes.Text; ev.AllDay = allDay.IsChecked == true;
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
            result = true;
            w.Close();
        };
        w.Loaded += (_, _) => title.Focus();
        w.ShowDialog();
        return result;
    }
}
