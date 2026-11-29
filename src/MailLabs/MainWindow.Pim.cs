using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Contacts and the calendar.</summary>
public partial class MainWindow
{
    DateTime month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    DateTime day = DateTime.Today;
    readonly HashSet<string> reminded = [];
    readonly DispatcherTimer reminders = new() { Interval = TimeSpan.FromMinutes(1) };
    string lastCalendar = "local", lastBook = "local";   // where the next new event and contact go

    void InitPim()
    {
        var culture = CultureInfo.CurrentCulture;
        var first = culture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
            WeekDays.Children.Add(new TextBlock
            {
                Text = culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(((int)first + i) % 7)),
                Style = (Style)FindResource("Hint"), Margin = new Thickness(8, 0, 0, 0),
            });
        reminders.Tick += (_, _) => Remind();
        reminders.Start();
        // Calendar and contacts sync changed something (on its own thread).
        DavSync.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (CalendarView.IsVisible) RefreshCalendar();
            if (ContactsView.IsVisible) RefreshContacts();
        });
    }

    // ---------- contacts ----------

    async void RefreshContacts()
    {
        FillBookFilter();
        var filter = ContactSearch.Text.Trim();
        var book = (ContactBooks.SelectedItem as ComboBoxItem)?.Tag as string;   // null: every book
        var list = await Task.Run(() => Store.Contacts(filter, book));
        var selected = (ContactList.SelectedItem as Contact)?.Id;
        ContactList.ItemsSource = list;
        if (selected is not null) ContactList.SelectedItem = list.FirstOrDefault(c => c.Id == selected);
    }

    void ContactSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshContacts();

    void ContactBooks_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (e.RemovedItems.Count > 0) RefreshContacts(); }

    /// <summary>With CardDAV address books, the list can show one of them; filled again only when the books change.</summary>
    void FillBookFilter()
    {
        var books = DavSync.Collections().Where(c => c.Kind == "contacts" && c.Enabled).Prepend(DavSync.Local(true)).ToList();
        var ids = string.Join("|", books.Select(b => b.Id + b.Name));
        if ((string?)ContactBooks.Tag == ids) return;
        var keep = (ContactBooks.SelectedItem as ComboBoxItem)?.Tag as string;
        var items = books.Select(b => new ComboBoxItem { Content = b.Name, Tag = b.Id }).Prepend(new ComboBoxItem { Content = T("All address books") }).ToList();
        ContactBooks.SelectionChanged -= ContactBooks_SelectionChanged;
        ContactBooks.ItemsSource = items;
        ContactBooks.SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == keep) ?? items[0];
        ContactBooks.SelectionChanged += ContactBooks_SelectionChanged;
        ContactBooks.Tag = ids;
        ContactBooks.Visibility = books.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ContactList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ContactList.SelectedItem is not Contact c) { ContactForm.Visibility = Visibility.Collapsed; ContactEmpty.Visibility = Visibility.Visible; return; }
        ShowContact(c);
    }

    Contact? editing;

    void ShowContact(Contact c)
    {
        editing = c;
        ContactEmpty.Visibility = Visibility.Collapsed;
        ContactForm.Visibility = Visibility.Visible;
        CName.Text = c.Name; CEmail.Text = c.Email; CPhone.Text = c.Phone; CNotes.Text = c.Notes;
        // Which address book: offered when there is more than this computer's. A read-only one opens to look at only.
        var books = DavSync.AddressBooks();
        if (!books.Any(b => b.Id == c.Book)) books.Add(DavSync.Collections().FirstOrDefault(b => b.Id == c.Book) ?? DavSync.Local(true));
        CBook.ItemsSource = books.Select(b => new ComboBoxItem { Content = b.Name, Tag = b.Id }).ToList();
        CBook.SelectedIndex = books.FindIndex(b => b.Id == c.Book);
        ContactBookRow.Visibility = books.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        bool canEdit = DavSync.CanEdit(c.Book);
        ContactFields.IsEnabled = canEdit;
        ContactReadOnly.Visibility = canEdit ? Visibility.Collapsed : Visibility.Visible;
        ContactSaveButton.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        ContactDeleteButton.Visibility = canEdit && c.Id > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ContactNew_Click(object sender, RoutedEventArgs e)
    {
        ContactList.SelectedItem = null;
        ShowContact(new Contact { Book = DavSync.AddressBooks().Any(b => b.Id == lastBook) ? lastBook : "local" });
        CName.Focus();
    }

    void ContactSave_Click(object sender, RoutedEventArgs e)
    {
        if (editing is null) return;
        var email = CEmail.Text.Trim();
        var book = (CBook.SelectedItem as ComboBoxItem)?.Tag as string ?? editing.Book;
        // A server's address book may hold people with only a phone number; on this computer a contact is an address.
        if ((email.Length > 0 || book == "local") && (!MimeKit.MailboxAddress.TryParse(email, out _) || !email.Contains('@')))
        {
            Dialogs.Tell(this, T("That email address doesn't look right."));
            return;
        }
        if (email.Length == 0 && CName.Text.Trim().Length == 0) { Dialogs.Tell(this, T("Give it a name.")); return; }
        editing.Name = CName.Text.Trim(); editing.Email = email; editing.Phone = CPhone.Text.Trim(); editing.Notes = CNotes.Text;
        editing.Book = lastBook = book;
        try { Store.SaveContact(editing); }
        catch (Microsoft.Data.Sqlite.SqliteException) { Dialogs.Tell(this, T("Another contact already has this address.")); return; }
        RefreshContacts();
    }

    void ContactDelete_Click(object sender, RoutedEventArgs e)
    {
        if (editing is not { Id: > 0 }) return;
        Store.DeleteContact(editing.Id);
        editing = null;
        ContactForm.Visibility = Visibility.Collapsed;
        ContactEmpty.Visibility = Visibility.Visible;
        RefreshContacts();
    }

    void ContactWrite_Click(object sender, RoutedEventArgs e)
    {
        if (editing is null || CEmail.Text.Trim().Length == 0) return;
        Compose(ComposeMode.New, new MimeKit.MailboxAddress(CName.Text.Trim(), CEmail.Text.Trim()).ToString());
    }

    void ContactsImport_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "vCard|*.vcf|" + T("All files") + "|*.*", Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        int n = 0;
        foreach (var f in d.FileNames) foreach (var c in Pim.ReadVcf(File.ReadAllText(f))) { Store.SaveContact(c); n++; }
        RefreshContacts();
        Dialogs.Tell(this, N(n, "{0} contact imported.", "{0} contacts imported."));
    }

    void ContactsExport_Click(object sender, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "vCard|*.vcf", FileName = "Contacts.vcf" };
        if (d.ShowDialog(this) == true) File.WriteAllText(d.FileName, Pim.WriteVcf(Store.Contacts()));
    }

    // ---------- calendar ----------

    async void RefreshCalendar()
    {
        var culture = CultureInfo.CurrentCulture;
        MonthTitle.Text = culture.TextInfo.ToTitleCase(month.ToString("MMMM yyyy", culture));
        int offset = ((int)month.DayOfWeek - (int)culture.DateTimeFormat.FirstDayOfWeek + 7) % 7;
        var start = month.AddDays(-offset);
        var events = await Task.Run(() => Store.Occurrences(start, start.AddDays(42)));   // each occurrence of a repeating event, with its calendar's colour
        MonthGrid.Children.Clear();
        for (int i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            var cell = new StackPanel();
            // Today is a filled accent circle, the way calendars mark it; days of the next and last month fade.
            bool today = d == DateTime.Today;
            var num = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4),
                Background = today ? (Brush)FindResource("Accent") : Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = d.Day.ToString(culture), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = today ? FontWeights.SemiBold : FontWeights.Normal, FontSize = 12.5,
                    Foreground = today ? Brushes.White : d.Month != month.Month ? (Brush)FindResource("Muted") : (Brush)FindResource("Text0"),
                },
            };
            cell.Children.Add(num);
            var todays = events.Where(ev => ev.Start.Date <= d && (ev.End > d || ev.Start.Date == d)).ToList();
            foreach (var ev in todays.Take(3))
            {
                // A calendar with a colour of its own shows it as a dot before the title (never a stripe); a repeat as a small icon.
                var label = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("AccentText") };
                if (ev.IsOccurrence) label.Inlines.Add(new System.Windows.Documents.Run("\uE8EE ") { FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 9 });
                label.Inlines.Add((ev.AllDay ? "" : ev.Start.ToString("t", culture) + " ") + ev.Title);
                var line = new DockPanel();
                // the accent when the calendar has no colour of its own, so every title starts at the same place
                line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = ColorBrush.Of(ev.Color) ?? (Brush)FindResource("Accent"), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(label);
                cell.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(5), Background = (Brush)FindResource("AccentTint"), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(0, 0, 0, 2), Child = line,
                });
            }
            if (todays.Count > 3) cell.Children.Add(new TextBlock { Text = T("+{0} more", todays.Count - 3), FontSize = 11, Foreground = (Brush)FindResource("Text2") });
            // One continuous grid with hairlines, not a field of separate cards.
            var border = new Border
            {
                Child = cell, Padding = new Thickness(6), Cursor = Cursors.Hand, Tag = d,
                Background = d == day ? (Brush)FindResource("AccentTint") : Brushes.Transparent,
                BorderBrush = (Brush)FindResource("Hairline"), BorderThickness = new Thickness(i % 7 == 0 ? 0 : 1, i < 7 ? 0 : 1, 0, 0),
            };
            border.MouseEnter += (_, _) => { if ((DateTime)border.Tag != day) border.Background = (Brush)FindResource("RowHover"); };
            border.MouseLeave += (_, _) => { if ((DateTime)border.Tag != day) border.Background = Brushes.Transparent; };
            border.MouseLeftButtonDown += (_, e) =>
            {
                day = (DateTime)border.Tag;
                if (e.ClickCount == 2) NewEventOn(day);
                RefreshCalendar();
            };
            MonthGrid.Children.Add(border);
        }
        DayTitle.Text = culture.TextInfo.ToTitleCase(day.ToString("D", culture));
        var dayEvents = events.Where(ev => ev.Start.Date <= day && (ev.End > day || ev.Start.Date == day)).ToList();
        DayEvents.ItemsSource = dayEvents;
        NoEvents.Visibility = dayEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void MonthPrev_Click(object sender, RoutedEventArgs e) { month = month.AddMonths(-1); RefreshCalendar(); }
    void MonthNext_Click(object sender, RoutedEventArgs e) { month = month.AddMonths(1); RefreshCalendar(); }
    void Today_Click(object sender, RoutedEventArgs e) { day = DateTime.Today; month = new(day.Year, day.Month, 1); RefreshCalendar(); }
    void EventNew_Click(object sender, RoutedEventArgs e) => NewEventOn(day);

    void NewEventOn(DateTime d)
    {
        var start = d.Date.AddHours(d.Date == DateTime.Today ? Math.Min(23, DateTime.Now.Hour + 1) : 9);
        var ev = new CalEvent { Start = start, End = start.AddHours(1), Calendar = DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local" };
        if (Dialogs.EditEvent(this, ev) is true) { Store.SaveEvent(ev); lastCalendar = ev.Calendar; RefreshCalendar(); }
    }

    void EventOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CalEvent ev) return;
        var (rule, calendar) = (ev.Rule, ev.Calendar);
        var result = Dialogs.EditEvent(this, ev);
        if (result is false) return;
        if (!ev.IsOccurrence)
        {
            if (result is true) Store.SaveEvent(ev);
            else Store.DeleteEvent(ev.Id);   // null: Delete was pressed
        }
        // One occurrence of a series: this one, or all of them. A new repeat or another calendar can only be the series'.
        else if (result is null)
        {
            var answer = Dialogs.Ask(this, T("Delete only this event, or the whole series?"), [T("This event"), T("All events"), T("Cancel")]);
            if (answer == 0) Store.DeleteOccurrence(ev);
            else if (answer == 1) Store.DeleteEvent(ev.Id);
        }
        else if (ev.Rule != rule || ev.Calendar != calendar) Store.SaveSeries(ev);
        else
        {
            var answer = Dialogs.Ask(this, T("Change only this event, or the whole series?"), [T("This event"), T("All events"), T("Cancel")]);
            if (answer == 0) Store.SaveOccurrence(ev);
            else if (answer == 1) Store.SaveSeries(ev);
        }
        lastCalendar = ev.Calendar;
        RefreshCalendar();   // also puts back what a cancelled answer left changed in memory
    }

    void IcsImport_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "iCalendar|*.ics|" + T("All files") + "|*.*", Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        int n = 0;
        foreach (var f in d.FileNames) foreach (var ev in Pim.ReadIcs(File.ReadAllText(f))) { Store.SaveEvent(ev); n++; }
        RefreshCalendar();
        Dialogs.Tell(this, N(n, "{0} event imported.", "{0} events imported."));
    }

    void IcsExport_Click(object sender, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "iCalendar|*.ics", FileName = "Calendar.ics" };
        if (d.ShowDialog(this) == true) File.WriteAllText(d.FileName, Pim.WriteIcs(Store.Events(DateTime.MinValue, DateTime.MaxValue)));
    }

    /// <summary>A notification 15 minutes before each event (and when an all-day event's day starts), once.</summary>
    void Remind()
    {
        var now = DateTime.Now;
        RemindTasks(now);
        foreach (var ev in Store.Occurrences(now, now.AddMinutes(16)))
        {
            if (ev.Start < now.AddMinutes(-1) && !ev.AllDay) continue;
            if (ev.AllDay && ev.Start.Date != now.Date) continue;
            if (!reminded.Add(ev.Uid + ev.Start.Ticks)) continue;
            tray?.ShowBalloonTip(8000, ev.Title, (ev.AllDay ? T("Today") : ev.Start.ToString("t", CultureInfo.CurrentCulture)) + (ev.Location.Length > 0 ? " · " + ev.Location : ""), System.Windows.Forms.ToolTipIcon.None);
        }
    }
}
