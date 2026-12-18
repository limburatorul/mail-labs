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
            if (TasksView.IsVisible) RefreshTasks();
        });
    }

    // ---------- contacts ----------

    async void RefreshContacts()
    {
        FillBookFilter();
        var filter = ContactSearch.Text.Trim();
        var book = (ContactBooks.SelectedItem as ComboBoxItem)?.Tag as string;   // null: every book
        FillLabelFilter();
        var label = (ContactLabelFilter.SelectedItem as ComboBoxItem)?.Tag as string;   // null: every label
        var list = await Task.Run(() => Store.Contacts(filter, book, label));
        var selected = (ContactList.SelectedItem as Contact)?.Id;
        ContactList.ItemsSource = list;
        if (selected is not null) ContactList.SelectedItem = list.FirstOrDefault(c => c.Id == selected);
    }

    void ContactSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshContacts();

    void ContactBooks_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (e.RemovedItems.Count > 0) RefreshContacts(); }

    void ContactLabelFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (e.RemovedItems.Count > 0) RefreshContacts(); }

    /// <summary>The list shows every contact or those with one label; filled again only when the labels change.</summary>
    void FillLabelFilter()
    {
        var names = Store.ContactLabelNames();
        var ids = string.Join("|", names);
        if ((string?)ContactLabelFilter.Tag == ids) return;
        var keep = (ContactLabelFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var items = names.Select(n => new ComboBoxItem { Content = LabelRow(n), Tag = n }).Prepend(new ComboBoxItem { Content = T("All labels") }).ToList();
        foreach (var i in items.Skip(1)) System.Windows.Automation.AutomationProperties.SetName(i, (string)i.Tag);
        ContactLabelFilter.SelectionChanged -= ContactLabelFilter_SelectionChanged;
        ContactLabelFilter.ItemsSource = items;
        ContactLabelFilter.SelectedItem = items.FirstOrDefault(i => (string?)i.Tag == keep) ?? items[0];
        ContactLabelFilter.SelectionChanged += ContactLabelFilter_SelectionChanged;
        ContactLabelFilter.Tag = ids;
    }

    /// <summary>A label: its colour as a dot, then its name.</summary>
    static StackPanel LabelRow(string name)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 7, 0), Fill = ColorBrush.Of(ContactLabels.Color(name)), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>The form's labels: one check box each, the contact's own ones ticked.</summary>
    void ShowLabels(string labels)
    {
        var on = ContactLabels.Split(labels);
        CLabels.Children.Clear();
        foreach (var n in Store.ContactLabelNames().Concat(on).Distinct(StringComparer.OrdinalIgnoreCase))
            CLabels.Children.Add(LabelChip(n, on.Contains(n, StringComparer.OrdinalIgnoreCase)));
    }

    void CNewLabel_KeyDown(object sender, KeyEventArgs e)
    {
        var name = CNewLabel.Text.Replace(",", " ").Trim();
        if (e.Key != Key.Enter || name.Length == 0) return;
        e.Handled = true;
        CNewLabel.Clear();
        if (CLabels.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().FirstOrDefault(b => ((string)b.Tag).Equals(name, StringComparison.OrdinalIgnoreCase)) is { } had) { had.IsChecked = true; return; }
        CLabels.Children.Add(LabelChip(name, true));
    }

    /// <summary>A label to switch on and off: a capsule that fills with its colour when on.</summary>
    System.Windows.Controls.Primitives.ToggleButton LabelChip(string name, bool on)
    {
        var chip = new System.Windows.Controls.Primitives.ToggleButton { Content = name, Tag = name, IsChecked = on, Style = (Style)FindResource("LabelChip"), Background = ColorBrush.Of(ContactLabels.Color(name)) };
        System.Windows.Automation.AutomationProperties.SetName(chip, name);
        return chip;
    }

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
        CName.Text = c.Name; CEmail.Text = c.Email; CPhone.Text = c.Phone; CNotes.Text = c.Notes; CCompany.Text = c.Company; CAddress.Text = c.Address;
        CBirthday.SelectedDate = BirthdayDate(c.Birthday);
        ShowLabels(c.Labels);
        CNewLabel.Clear();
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
        ShowContactMail(c);
    }

    async void ShowContactMail(Contact c)
    {
        ContactMail.Content = null;
        if (!c.Email.Contains('@')) return;
        var p = await Task.Run(() => Senders.Profile(c.Email.Trim()));
        if (editing == c) ContactMail.Content = new PersonView(p, null);
    }

    /// <summary>"1990-05-01" as a date; "--05-01" (no year) in this year.</summary>
    static DateTime? BirthdayDate(string b) =>
        DateTime.TryParseExact(b.StartsWith("--") ? DateTime.Today.Year + b[1..] : b, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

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
        editing.Company = CCompany.Text.Trim(); editing.Address = CAddress.Text.Trim();
        editing.Labels = ContactLabels.Join(CLabels.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag));
        // one without the year keeps it that way unless the day itself is changed
        editing.Birthday = CBirthday.SelectedDate is not { } bd ? "" : BirthdayDate(editing.Birthday) == bd ? editing.Birthday : bd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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

    async void ContactsImport_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "vCard|*.vcf|" + T("All files") + "|*.*", Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        var files = d.FileNames;
        int n = await Task.Run(() => { int k = 0; foreach (var f in files) foreach (var c in Pim.ReadVcf(File.ReadAllText(f))) { Store.SaveContact(c); k++; } return k; });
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
        string view = s.CalendarView;
        foreach (var b in new[] { CalDayButton, CalWeekButton, CalMonthButton, CalAgendaButton })
            b.Style = (Style)FindResource((string)b.Tag == view ? "PrimaryPill" : "Pill");
        bool timeGrid = view is "day" or "week" or "agenda";
        MonthGrid.Visibility = WeekDays.Visibility = timeGrid ? Visibility.Collapsed : Visibility.Visible;
        TimeView.Visibility = timeGrid ? Visibility.Visible : Visibility.Collapsed;
        CalSearchRow.Visibility = view == "agenda" ? Visibility.Visible : Visibility.Collapsed;
        if (view == "agenda")
        {
            // What comes in the next two months; a search looks a year back and two ahead.
            var q = CalSearch.Text.Trim();
            var (from, to) = q.Length == 0 ? (DateTime.Today, DateTime.Today.AddDays(60)) : (DateTime.Today.AddYears(-1), DateTime.Today.AddYears(2));
            MonthTitle.Text = q.Length == 0 ? T("Coming up") : T("Search");
            int asked = ++agendaAsked;
            var found = await Task.Run(() => Store.Occurrences(from, to, q).Where(ev => q.Length > 0 || ev.End > DateTime.Now).ToList());
            if (asked != agendaAsked) return;   // typed on meanwhile: a newer search draws
            DrawAgenda(found, culture);
            ShowDay(await Task.Run(() => Store.Occurrences(day, day.AddDays(1))), culture);
            return;
        }
        if (timeGrid)
        {
            int days = view == "week" ? 7 : 1;
            var first = view == "week" ? day.AddDays(-(((int)day.DayOfWeek - (int)culture.DateTimeFormat.FirstDayOfWeek + 7) % 7)) : day;
            MonthTitle.Text = days == 1 ? culture.TextInfo.ToTitleCase(day.ToString("D", culture))
                : culture.TextInfo.ToTitleCase(first.ToString("d MMM", culture) + " – " + first.AddDays(6).ToString("d MMM yyyy", culture));
            var inRange = await Task.Run(() => Store.Occurrences(first, first.AddDays(days)));
            DrawTimeGrid(inRange, first, days, culture);
            ShowDay(inRange.Count > 0 && day >= first && day < first.AddDays(days) ? inRange : await Task.Run(() => Store.Occurrences(day, day.AddDays(1))), culture);
            return;
        }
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
        ShowDay(events, culture);
    }

    /// <summary>The panel on the right: the selected day's events.</summary>
    void ShowDay(List<CalEvent> events, CultureInfo culture)
    {
        DayTitle.Text = culture.TextInfo.ToTitleCase(day.ToString("D", culture));
        var dayEvents = events.Where(ev => ev.Start.Date <= day && (ev.End > day || ev.Start.Date == day)).ToList();
        DayEvents.ItemsSource = dayEvents;
        NoEvents.Visibility = dayEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void MonthPrev_Click(object sender, RoutedEventArgs e) => Step(-1);
    void MonthNext_Click(object sender, RoutedEventArgs e) => Step(1);
    void Step(int by)
    {
        if (s.CalendarView == "month") month = month.AddMonths(by);
        else { day = day.AddDays(by * (s.CalendarView == "week" ? 7 : 1)); month = new(day.Year, day.Month, 1); }
        RefreshCalendar();
    }

    void CalView_Click(object sender, RoutedEventArgs e)
    {
        s.CalendarView = (string)((FrameworkElement)sender).Tag;
        s.Save();
        scrolledToMorning = false;
        RefreshCalendar();
    }

    const double HourHeight = 48;
    bool scrolledToMorning;

    /// <summary>
    /// The day and week views: hours down the side, a column a day, each event a block as long as it lasts (overlapping
    /// ones side by side), all-day events above the hours, a line at the time it is now.
    /// </summary>
    void DrawTimeGrid(List<CalEvent> events, DateTime start, int days, CultureInfo culture)
    {
        TimeView.Children.Clear();
        var columns = () =>
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
            for (int i = 0; i < days; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
            return g;
        };
        Brush hair = (Brush)FindResource("Hairline"), accent = (Brush)FindResource("Accent");
        bool On(CalEvent ev, DateTime d) => ev.Start.Date <= d && (ev.End > d || ev.Start.Date == d);
        Border Block(CalEvent ev, string text)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(5), Background = (Brush)FindResource("AccentTint"), Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(1, 0, 1, 2),
                BorderBrush = ColorBrush.Of(ev.Color) ?? accent, BorderThickness = new Thickness(3, 0, 0, 0), Cursor = Cursors.Hand, Tag = ev, ClipToBounds = true,
                Child = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("AccentText") },
                ToolTip = text,
            };
            System.Windows.Automation.AutomationProperties.SetName(b, text);
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; EventOpen_Click(b, e); };
            return b;
        }

        // Header: the days, and under them the all-day events.
        var head = columns();
        head.RowDefinitions.Add(new RowDefinition());
        head.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < days; i++)
        {
            var d = start.AddDays(i);
            bool today = d == DateTime.Today;
            var label = new TextBlock
            {
                Text = culture.DateTimeFormat.GetAbbreviatedDayName(d.DayOfWeek) + " " + d.Day.ToString(culture), Margin = new Thickness(6, 0, 0, 6),
                FontWeight = today ? FontWeights.SemiBold : FontWeights.Normal, Foreground = today ? accent : (Brush)FindResource("Text1"), Cursor = Cursors.Hand,
            };
            var at = d;
            label.MouseLeftButtonUp += (_, _) => { day = at; s.CalendarView = "day"; RefreshCalendar(); };
            Grid.SetColumn(label, i + 1);
            head.Children.Add(label);
            var allDay = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            foreach (var ev in events.Where(ev => ev.AllDay && On(ev, d))) allDay.Children.Add(Block(ev, ev.Title));
            Grid.SetColumn(allDay, i + 1); Grid.SetRow(allDay, 1);
            head.Children.Add(allDay);
        }
        DockPanel.SetDock(head, Dock.Top);
        TimeView.Children.Add(head);

        // The hours.
        var body = columns();
        body.Height = 24 * HourHeight;
        for (int h = 0; h < 24; h++)
        {
            var label = new TextBlock { Text = DateTime.Today.AddHours(h).ToString("t", culture), Style = (Style)FindResource("Hint"), FontSize = 11, TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, h * HourHeight - 7, 8, 0), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
            if (h > 0) body.Children.Add(label);
            var line = new Border { BorderBrush = hair, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, h * HourHeight, 0, 0), VerticalAlignment = VerticalAlignment.Top, Height = 1 };
            Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, days);
            body.Children.Add(line);
        }
        for (int i = 0; i < days; i++)
        {
            var d = start.AddDays(i);
            var timed = events.Where(ev => !ev.AllDay && On(ev, d)).OrderBy(ev => ev.Start).ToList();
            // Side by side: each event in the first lane free when it starts. ponytail: lanes per day, not per overlapping group.
            var lanesEnd = new List<DateTime>();
            var lane = new Dictionary<CalEvent, int>();
            foreach (var ev in timed)
            {
                int l = lanesEnd.FindIndex(end => end <= ev.Start);
                if (l < 0) { l = lanesEnd.Count; lanesEnd.Add(ev.End); } else lanesEnd[l] = ev.End;
                lane[ev] = l;
            }
            var col = new Grid { Background = Brushes.Transparent, Tag = d };
            col.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) NewEventOn((DateTime)col.Tag); };
            for (int l = 0; l < Math.Max(1, lanesEnd.Count); l++) col.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var ev in timed)
            {
                var from = ev.Start < d ? d : ev.Start;
                var to = ev.End > d.AddDays(1) ? d.AddDays(1) : ev.End;
                var block = Block(ev, ev.Start.ToString("t", culture) + " " + ev.Title);
                block.VerticalAlignment = VerticalAlignment.Top;
                block.Margin = new Thickness(1, (from - d).TotalHours * HourHeight + 1, 1, 0);
                block.Height = Math.Max(20, (to - from).TotalHours * HourHeight - 2);
                Grid.SetColumn(block, lane[ev]);
                col.Children.Add(block);
            }
            if (d == DateTime.Today)
            {
                var now = new Border { Height = 2, Background = (Brush)FindResource("Danger"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, (DateTime.Now - d).TotalHours * HourHeight, 0, 0), IsHitTestVisible = false };
                Grid.SetColumnSpan(now, col.ColumnDefinitions.Count);
                col.Children.Add(now);
            }
            var frame = new Border { BorderBrush = hair, BorderThickness = new Thickness(1, 0, 0, 0), Child = col };
            Grid.SetColumn(frame, i + 1);
            body.Children.Add(frame);
        }
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        TimeView.Children.Add(scroll);
        if (!scrolledToMorning) { scrolledToMorning = true; lastTimeOffset = 7 * HourHeight; }   // a new view opens at 7 in the morning; paging keeps the place
        scroll.Loaded += (_, _) => scroll.ScrollToVerticalOffset(lastTimeOffset);
        scroll.ScrollChanged += (_, e) => { if (e.VerticalChange != 0 && scroll.IsLoaded) lastTimeOffset = scroll.VerticalOffset; };
    }
    double lastTimeOffset = 7 * HourHeight;
    int agendaAsked;

    /// <summary>The agenda: the events as a list under their days.</summary>
    void DrawAgenda(List<CalEvent> events, CultureInfo culture)
    {
        TimeView.Children.Clear();
        var list = new StackPanel { Margin = new Thickness(4, 0, 4, 0) };
        if (events.Count == 0) list.Children.Add(new TextBlock { Text = CalSearch.Text.Trim().Length > 0 ? T("No events found.") : T("Nothing in the next two months."), Style = (Style)FindResource("Hint") });
        foreach (var g in events.GroupBy(ev => ev.Start.Date).OrderBy(g => g.Key))
        {
            list.Children.Add(new TextBlock
            {
                Text = culture.TextInfo.ToTitleCase(g.Key.ToString("D", culture)), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4),
                Foreground = g.Key == DateTime.Today ? (Brush)FindResource("Accent") : (Brush)FindResource("Text1"),
            });
            foreach (var ev in g)
            {
                var text = (ev.AllDay ? T("All day") : ev.Start.ToString("t", culture) + " – " + ev.End.ToString("t", culture)) + "   " + ev.Title + (ev.Location.Length > 0 ? " · " + ev.Location : "");
                var line = new DockPanel();
                line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = ColorBrush.Of(ev.Color) ?? (Brush)FindResource("Accent"), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("Text0") });
                var row = new Border { Child = line, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = ev, ToolTip = text };
                System.Windows.Automation.AutomationProperties.SetName(row, text);
                row.MouseEnter += (_, _) => row.Background = (Brush)FindResource("RowHover");
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
                row.MouseLeftButtonUp += (_, e) => EventOpen_Click(row, e);
                list.Children.Add(row);
            }
        }
        TimeView.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
    }

    void CalSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshCalendar();
    void Today_Click(object sender, RoutedEventArgs e) { day = DateTime.Today; month = new(day.Year, day.Month, 1); RefreshCalendar(); }
    void EventNew_Click(object sender, RoutedEventArgs e) => NewEventOn(day);

    void NewEventOn(DateTime d, string title = "", string notes = "")
    {
        var start = d.Date.AddHours(d.Date == DateTime.Today ? Math.Min(23, DateTime.Now.Hour + 1) : 9);
        var ev = new CalEvent { Title = title, Notes = notes, Start = start, End = start.AddHours(1), Calendar = DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local" };
        if (Dialogs.EditEvent(this, ev) is true) { Store.SaveEvent(ev); lastCalendar = ev.Calendar; RefreshCalendar(); OfferInvitation(ev.Id); }
    }

    /// <summary>An event with people invited, saved by its organizer: the invitation (or its change) goes to them when the user says so.</summary>
    async void OfferInvitation(long id)
    {
        if (Store.Event(id) is not { Attendees.Count: > 0 } ev || !Invites.Organizing(ev) || Invites.From(ev) is not { } a) return;
        if (!Dialogs.Confirm(this, N(ev.Attendees.Count, "Send the invitation to {0} person?", "Send the invitation to {0} people?"), T("Send"))) return;
        if (await Invites.SendInvitation(a, ev) is { } error) Dialogs.Tell(this, T("The invitation couldn't be sent: {0}", error));
        RefreshCalendar();
    }

    /// <summary>A meeting we organize, about to be deleted: those invited are told when the user says so.</summary>
    async Task OfferCancel(long id)
    {
        if (Store.Event(id) is not { Attendees.Count: > 0 } ev || !Invites.Organizing(ev) || Invites.From(ev) is not { } a) return;
        if (!Dialogs.Confirm(this, N(ev.Attendees.Count, "Tell the {0} person invited that it's cancelled?", "Tell the {0} people invited that it's cancelled?"), T("Send"))) return;
        if (await Invites.SendCancel(a, ev) is { } error) Dialogs.Tell(this, T("The cancellation couldn't be sent: {0}", error));
    }

    async void EventOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CalEvent ev) return;
        if (ev.Calendar == Store.Birthday) { OpenBirthday(ev); return; }
        var (rule, calendar) = (ev.Rule, ev.Calendar);
        var result = Dialogs.EditEvent(this, ev);
        if (result is false) return;
        if (!ev.IsOccurrence)
        {
            if (result is true) { Store.SaveEvent(ev); OfferInvitation(ev.Id); }
            else { await OfferCancel(ev.Id); Store.DeleteEvent(ev.Id); }   // null: Delete was pressed
        }
        // One occurrence of a series: this one, or all of them. A new repeat or another calendar can only be the series'.
        else if (result is null)
        {
            var answer = Dialogs.Ask(this, T("Delete only this event, or the whole series?"), [T("This event"), T("All events"), T("Cancel")]);
            if (answer == 0) Store.DeleteOccurrence(ev);
            else if (answer == 1) { await OfferCancel(ev.Id); Store.DeleteEvent(ev.Id); }
        }
        else if (ev.Rule != rule || ev.Calendar != calendar) { Store.SaveSeries(ev); OfferInvitation(ev.Id); }
        else
        {
            var answer = Dialogs.Ask(this, T("Change only this event, or the whole series?"), [T("This event"), T("All events"), T("Cancel")]);
            if (answer == 0) Store.SaveOccurrence(ev);
            else if (answer == 1) Store.SaveSeries(ev);
            if (answer is 0 or 1) OfferInvitation(ev.Id);
        }
        lastCalendar = ev.Calendar;
        RefreshCalendar();   // also puts back what a cancelled answer left changed in memory
    }

    async void IcsImport_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "iCalendar|*.ics|" + T("All files") + "|*.*", Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        var files = d.FileNames;
        int n = await Task.Run(() => { int k = 0; foreach (var f in files) foreach (var ev in Pim.ReadIcs(File.ReadAllText(f))) { Store.SaveEvent(ev); k++; } return k; });
        RefreshCalendar();
        Dialogs.Tell(this, N(n, "{0} event imported.", "{0} events imported."));
    }

    void IcsExport_Click(object sender, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "iCalendar|*.ics", FileName = "Calendar.ics" };
        if (d.ShowDialog(this) == true) File.WriteAllText(d.FileName, Pim.WriteIcs(Store.Events(DateTime.MinValue, DateTime.MaxValue)));
    }

    /// <summary>A birthday opens its contact.</summary>
    void OpenBirthday(CalEvent ev)
    {
        if (!long.TryParse(ev.Uid["birthday-".Length..], out var id)) return;
        RailContacts.IsChecked = true;
        ContactSearch.Text = "";
        Dispatcher.BeginInvoke(async () =>
        {
            var c = await Task.Run(() => Store.Contacts().FirstOrDefault(x => x.Id == id));
            if (c is not null) { ContactList.SelectedItem = (ContactList.ItemsSource as List<Contact>)?.FirstOrDefault(x => x.Id == id); ShowContact(c); }
        }, DispatcherPriority.Background);
    }

    /// <summary>A notification at each event's reminder (15 minutes before unless it says otherwise; an all-day event when its day starts), once.</summary>
    async void Remind()
    {
        var now = DateTime.Now;
        // read off the window's thread: with thousands of events and tasks it's a few dozen milliseconds each minute
        var (events, tasks) = await Task.Run(() => (Store.Occurrences(now.AddMinutes(-2), now.AddDays(8)), Store.Tasks()));
        RemindTasks(now, tasks);
        foreach (var ev in events)
        {
            if (ev.Alarm == -1 || ev.RemindAt > now || ev.RemindAt < now.AddMinutes(-2) || ev.End < now) continue;
            if (!reminded.Add(ev.Uid + ev.Start.Ticks)) continue;
            tray?.ShowBalloonTip(8000, ev.Title, (ev.AllDay ? T("Today") : ev.Start.ToString("t", CultureInfo.CurrentCulture)) + (ev.Location.Length > 0 ? " · " + ev.Location : ""), System.Windows.Forms.ToolTipIcon.None);
        }
    }
}
