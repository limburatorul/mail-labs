using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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

    public static Button Pill(string text, bool primary = false) => new() { Content = text, Style = (Style)Application.Current.FindResource(primary ? "PrimaryPill" : "Pill") };

    public static string? Input(Window owner, string title, string label, string value = "", bool password = false)
    {
        var panel = new StackPanel();
        panel.Children.Add(Label(label));
        Control box = password ? new PasswordBox() : new TextBox { Text = value };
        panel.Children.Add(box);
        var ok = Pill("OK", true); ok.IsDefault = true;
        var cancel = Pill("Cancel"); cancel.IsCancel = true;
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

    /// <summary>Edits an event. True: saved. False: cancelled. Null: Delete pressed.</summary>
    public static bool? EditEvent(Window owner, CalEvent ev)
    {
        var p = new StackPanel();
        var title = new TextBox { Text = ev.Title };
        var date = new DatePicker { SelectedDate = ev.Start.Date };
        var endDate = new DatePicker { SelectedDate = (ev.AllDay ? ev.End.AddDays(-1) : ev.End).Date };
        var start = new TextBox { Text = ev.Start.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var end = new TextBox { Text = ev.End.ToString("t", CultureInfo.CurrentCulture), Width = 110 };
        var allDay = new CheckBox { Content = "All day", IsChecked = ev.AllDay, Margin = new Thickness(0, 0, 0, 12) };
        var where = new TextBox { Text = ev.Location };
        var notes = new TextBox { Text = ev.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        p.Children.Add(Label("Title")); p.Children.Add(title);
        var row1 = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        row1.ColumnDefinitions.Add(new ColumnDefinition()); row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row1.RowDefinitions.Add(new RowDefinition()); row1.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) }); row1.RowDefinitions.Add(new RowDefinition());
        var s1 = new StackPanel(); s1.Children.Add(Label("Starts")); s1.Children.Add(date);
        var s2 = new StackPanel { Margin = new Thickness(10, 0, 0, 0) }; s2.Children.Add(Label("Time")); s2.Children.Add(start);
        var e1 = new StackPanel(); e1.Children.Add(Label("Ends")); e1.Children.Add(endDate);
        var e2 = new StackPanel { Margin = new Thickness(10, 0, 0, 0) }; e2.Children.Add(Label("Time")); e2.Children.Add(end);
        Grid.SetColumn(s2, 1); Grid.SetRow(e1, 2); Grid.SetRow(e2, 2); Grid.SetColumn(e2, 1);
        row1.Children.Add(s1); row1.Children.Add(s2); row1.Children.Add(e1); row1.Children.Add(e2);
        p.Children.Add(row1);
        p.Children.Add(allDay);
        allDay.Checked += (_, _) => start.IsEnabled = end.IsEnabled = false;
        allDay.Unchecked += (_, _) => start.IsEnabled = end.IsEnabled = true;
        start.IsEnabled = end.IsEnabled = !ev.AllDay;
        p.Children.Add(Label("Where")); p.Children.Add(where);
        var nl = Label("Notes"); nl.Margin = new Thickness(2, 12, 0, 4); p.Children.Add(nl); p.Children.Add(notes);
        var error = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(error);
        var ok = Pill("Save", true); ok.IsDefault = true;
        var cancel = Pill("Cancel"); cancel.IsCancel = true;
        var del = new Button { Content = "Delete", Style = (Style)Application.Current.FindResource("DangerPill"), Visibility = ev.Id > 0 ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(Buttons(del, cancel, ok));
        var w = Frame(owner, ev.Id > 0 ? "Event" : "New event", 460, p);
        bool? result = false;
        del.Click += (_, _) => { result = null; w.Close(); };
        ok.Click += (_, _) =>
        {
            if (title.Text.Trim().Length == 0) { error.Text = "Give it a title."; return; }
            var d = date.SelectedDate ?? DateTime.Today;
            var d2 = endDate.SelectedDate ?? d;
            ev.Title = title.Text.Trim(); ev.Location = where.Text.Trim(); ev.Notes = notes.Text; ev.AllDay = allDay.IsChecked == true;
            if (ev.AllDay) { ev.Start = d; ev.End = (d2 < d ? d : d2).AddDays(1); }
            else
            {
                if (!DateTime.TryParse(start.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var t1) ||
                    !DateTime.TryParse(end.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var t2))
                { error.Text = "Write the times like " + DateTime.Now.ToString("t", CultureInfo.CurrentCulture) + "."; return; }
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
