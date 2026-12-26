using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Undo send and the outbox, snooze, pins, waiting for replies, unsubscribe, inbox categories, quick actions, contacts, calendar, tasks, updates.</summary>
public partial class MainWindow
{
    readonly DispatcherTimer outboxTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer laterTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer reminders = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };
    readonly HashSet<string> reminded = [];
    long undoId;
    (Account Account, MimeMessage Mime, Msg? Original, MF Flag)? undoMessage;
    int kind = -2;
    Updater.Release? update;

    void InitMore()
    {
        outboxTimer.Tick += async (_, _) => { await Outbox.Tick(); UpdateUndo(); };
        outboxTimer.Start();
        laterTimer.Tick += (_, _) => { WakeSnoozed(); CheckWatches(); FireReminders(); if (searchCountsDirty) UpdateSearchCounts(); };
        filesTimer.Tick += (_, _) => { filesTimer.Stop(); LoadFiles(); };
        laterTimer.Start();
        reminders.Tick += (_, _) => Remind();
        reminders.Start();
        updateTimer.Tick += async (_, _) => await CheckForUpdate(false);
        updateTimer.Start();
        Outbox.Changed += () => Dispatcher.UIThread.Post(() => { RefreshFolders(); if (folder?.Id == Scheduled) Reload(keep: true); });
        Outbox.Failed += (subject, why) => Dispatcher.UIThread.Post(() => Desktop.Notify(T("Not sent yet"), $"{subject}\n{why}\n" + T("Mail Labs tries again in two minutes.")));
        Outbox.Sent += subject => Dispatcher.UIThread.Post(() => Desktop.Notify(T("Sent"), subject));
        AppTheme.Changed += RefreshCalendar;
        // CalDAV / CardDAV brought changes (raised on a background thread)
        DavSync.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (CalendarView.IsVisible) RefreshCalendar();
            if (ContactsView.IsVisible) RefreshContacts();
        });
        _ = Task.Run(Store.SortStoredBodies);
        var culture = CultureInfo.CurrentCulture;
        for (int i = 0; i < 7; i++)
            WeekDays.Children.Add(new TextBlock { Text = culture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)(((int)culture.DateTimeFormat.FirstDayOfWeek + i) % 7)), Classes = { "hint" }, Margin = new Thickness(8, 0, 0, 0) });
        Opened += async (_, _) => { WakeSnoozed(); CheckWatches(); FireReminders(); await Task.Delay(3000); await CheckForUpdate(false); };   // reminders that came due while closed, at once
    }

    // ---------- undo send ----------

    public void Queued(long id, Account a, MimeMessage m, Msg? original, MF flag, DateTime at)
    {
        undoId = id;
        undoMessage = (a, m, original, flag);
        movedUntil = default;
        UndoText.Text = at - DateTime.Now > TimeSpan.FromMinutes(1) ? T("Scheduled for {0}", DayAndTime(at)) : T("Sending…");
        UndoButton.IsVisible = true;
        ShowUndoBar();
        UpdateUndo();
    }

    DateTime movedUntil;   // the capsule says where messages went until then

    /// <summary>"Moved to Archive" in the capsule for four seconds. Not over a message in its Undo seconds: its button must stay.</summary>
    void ShowMoved(string text)
    {
        if (text.Length == 0 || Store.Outgoing(undoId) is { Error: "" } o && o.SendAt - DateTime.Now <= TimeSpan.FromMinutes(1)) return;
        movedUntil = DateTime.Now.AddSeconds(4);
        UndoText.Text = text;
        UndoButton.IsVisible = false;
        ShowUndoBar();
    }

    void ShowUndoBar()
    {
        if (!UndoBar.IsVisible)
        {
            UndoBar.Opacity = 0;
            UndoBar.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(16px)");
            UndoBar.IsVisible = true;
            UndoBar.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("none");
        }
        UndoBar.Opacity = 1;   // also stops a fade-out that is still running
    }

    async void HideUndo()
    {
        UndoBar.Opacity = 0;
        await Task.Delay(200);
        if (UndoBar.Opacity == 0) UndoBar.IsVisible = false;
    }

    void UpdateUndo()
    {
        if (!UndoBar.IsVisible || DateTime.Now < movedUntil) return;
        var o = Store.Outgoing(undoId);
        if (o is null)
        {
            if (UndoButton.IsVisible) { UndoText.Text = T("Sent"); UndoButton.IsVisible = false; }
            else HideUndo();
            return;
        }
        UndoButton.IsVisible = true;
        if (o.Error.Length > 0) { HideUndo(); return; }   // not sent: the notice says why, and it waits in Scheduled
        var left = o.SendAt - DateTime.Now;
        if (left <= TimeSpan.FromMinutes(1)) UndoText.Text = T("Sending in {0} s", Math.Max(0, (int)Math.Ceiling(left.TotalSeconds)));
    }

    void Undo_Click(object? sender, RoutedEventArgs e)
    {
        if (undoMessage is not { } u || !Outbox.Cancel(undoId)) { HideUndo(); return; }
        HideUndo();
        OpenAgain(u.Account, u.Mime, u.Original, u.Flag);
    }

    void OpenAgain(Account a, MimeMessage m, Msg? original, MF flag) => new ComposeWindow(s, a, ComposeMode.Draft, original, m, null, flag).Show(this);

    void EditScheduled(Msg m)
    {
        if (Store.Outgoing(m.OutboxId) is not { } o || s.Accounts.FirstOrDefault(a => a.Id == o.Account) is not { } acc) return;
        if (!Outbox.Cancel(o.Id)) return;
        Remove([m]);
        OpenAgain(acc, Html.Parse(o.Raw), o.Original > 0 ? Store.Message(o.Original) : null, o.OriginalFlag);
    }

    void EditScheduled_Click(object? sender, RoutedEventArgs e) { if (Selected().FirstOrDefault() is { OutboxId: > 0 } m) EditScheduled(m); }

    // ---------- scheduled, snoozed, waiting ----------

    static List<Msg> VirtualList(long id) => id switch
    {
        -4 => [.. Store.Outbox().Select(o =>
        {
            using var ms = new MemoryStream(o.Raw);
            var h = HeaderList.Load(ms);
            var to = h[HeaderId.To] ?? "";
            InternetAddressList.TryParse(to, out var list);
            var first = list?.Mailboxes.FirstOrDefault();
            return new Msg
            {
                Id = -o.Id, OutboxId = o.Id, Subject = h[HeaderId.Subject] ?? "",
                FromName = T("To {0}", first?.Name is { Length: > 0 } n ? n : first?.Address ?? ""), To = to, Date = new DateTimeOffset(o.SendAt),
                Preview = o.Error.Length > 0 ? T("Not sent yet: {0}", o.Error) : T("Sends {0}", DayAndTime(o.SendAt, "dddd d MMMM")), Flags = MF.Seen,
            };
        })],
        -5 => [.. Store.Snoozed().Select(x => { x.Msg.Preview = T("Back {0}", DayAndTime(x.Until)) + " · " + x.Msg.Preview; return x.Msg; })],
        -6 => [.. Store.Watches().Select(w => (w, m: Store.MessageByMsgId(w.MsgId))).Where(x => x.m is not null).Select(x =>
        {
            x.m!.Preview = (x.w.Due <= DateTime.Now ? T("No reply yet") : T("Waiting until {0}", x.w.Due.ToString("ddd d MMM", CultureInfo.CurrentCulture))) + " · " + x.m.Preview;
            return x.m;
        })],
        Reminded => [.. Reminders.List().Select(x => { x.Msg.Preview = T("Reminder: {0}", DayAndTime(x.At)) + " · " + x.Msg.Preview; return x.Msg; })],
        _ => [],
    };

    static (bool Scheduled, bool Snoozed, bool Waiting, bool Reminders) VirtualPresence() =>
        (Store.Scalar("SELECT count(*) FROM outbox") is long a && a > 0,
         Store.Scalar("SELECT count(*) FROM snooze") is long b && b > 0,
         Store.Scalar("SELECT count(*) FROM watch") is long c && c > 0,
         MailLabs.Reminders.Any());

    // ---------- remind me ----------

    /// <summary>The Remind me menu (reader button, list menu, row's quick action): the times, any time, and Remove reminder when one is set.</summary>
    List<Control> RemindItems(List<Msg> msgs)
    {
        var items = new List<Control>();
        var now = DateTime.Now;
        foreach (var (label, at) in Reminders.Choices(now))
        {
            var item = new MenuItem { Header = $"{label}  ·  {(at.Date == now.Date ? at.ToString("t", CultureInfo.CurrentCulture) : DayAndTime(at, "ddd"))}" };
            item.Click += (_, _) => RemindAt(msgs, at);
            items.Add(item);
        }
        var pick = new MenuItem { Header = T("Pick a date and time…") };
        pick.Click += async (_, _) => { if (await Dialogs.PickTime(this, T("Remind me"), now.Date.AddDays(1).AddHours(8)) is { } t) RemindAt(msgs, t); };
        items.Add(pick);
        if (msgs.Any(m => m.RemindAt is not null))
        {
            items.Add(new Separator());
            var off = new MenuItem { Header = T("Remove reminder") };
            off.Click += (_, _) => RemindAt(msgs, null);
            items.Add(off);
        }
        return items;
    }

    void RemindAt(List<Msg> msgs, DateTime? at)
    {
        msgs = msgs.Where(m => m.OutboxId == 0).ToList();
        if (msgs.Count == 0) return;
        if (at is { } t) Reminders.Set(msgs, t); else Reminders.Clear(msgs);
        if (Messages.ItemsSource is List<Msg> rows) foreach (var r in rows.Where(r => (r.Members ?? [r]).Intersect(msgs).Any())) r.Refresh();
        UpdateRemindButton();
        RefreshFolders();
        if (folder?.Id == Reminded) Reload(keep: true);
        if (at is { } shown) SyncStatus.Text = T("Reminder: {0}", DayAndTime(shown));
    }

    void Remind_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null || sender is not Control c) return;
        new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = RemindItems(ReadTargets()) }.ShowAt(c);
    }

    void QuickRemind_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control c) return;
        new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = RemindItems(RowOf(sender)) }.ShowAt(c);
    }

    /// <summary>The reader's bell: accent, with the time in its tooltip, when there is a reminder.</summary>
    void UpdateRemindButton()
    {
        var at = current is null ? null : (current.Members ?? [current]).Select(m => m.RemindAt).FirstOrDefault(t => t is not null);
        var tip = at is { } t ? T("Reminder: {0}", DayAndTime(t)) : T("Remind me…");
        ToolTip.SetTip(RemindButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(RemindButton, tip);
        RemindButton.Classes.Set("on", at is not null);
    }

    /// <summary>Reminders whose time came (while running, or while Mail Labs was closed): notified, marked unread, on top of Reminders.</summary>
    void FireReminders()
    {
        var due = Reminders.Due(DateTime.Now);
        if (due.Count == 0) return;
        Mailer.SetFlag(due, MF.Seen, false);
        foreach (var f in due.Select(m => m.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        Desktop.Notify(due.Count == 1 ? T("Reminder") : N(due.Count, "{0} reminder", "{0} reminders"), string.Join("\n", due.Take(3).Select(m => $"{m.Sender}: {m.ShownSubject}")));
    }

    // ---------- snooze ----------

    List<MenuItem> SnoozeItems(List<Msg> msgs)
    {
        var items = new List<MenuItem>();
        var now = DateTime.Now;
        var options = new List<(string, DateTime)>();
        if (now.Hour < 18) options.Add((T("Later today"), now.AddHours(3)));
        options.Add((T("Tomorrow"), now.Date.AddDays(1).AddHours(8)));
        if (now.DayOfWeek is not (DayOfWeek.Friday or DayOfWeek.Saturday or DayOfWeek.Sunday))
            options.Add((T("This weekend"), now.Date.AddDays(((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7).AddHours(9)));
        int toMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        options.Add((T("Next week"), now.Date.AddDays(toMonday == 0 ? 7 : toMonday).AddHours(8)));
        foreach (var (label, when) in options)
        {
            var item = new MenuItem { Header = $"{label}  ·  {(when.Date == now.Date ? when.ToString("t", CultureInfo.CurrentCulture) : DayAndTime(when, "ddd"))}" };
            item.Click += (_, _) => SnoozeUntil(msgs, when);
            items.Add(item);
        }
        var pick = new MenuItem { Header = T("Pick a time…") };
        pick.Click += async (_, _) => { if (await Dialogs.PickTime(this, T("Snooze until"), now.Date.AddDays(1).AddHours(8)) is { } t) SnoozeUntil(msgs, t); };
        items.Add(pick);
        if (folder?.Id == Snoozed)
        {
            var back = new MenuItem { Header = T("Bring back now") };
            back.Click += (_, _) => { Store.Unsnooze(msgs.Select(m => m.Id)); Remove(msgs); Store.Touch(0); RefreshFolders(); };
            items.Add(back);
        }
        return items;
    }

    void SnoozeUntil(List<Msg> msgs, DateTime when)
    {
        msgs = msgs.Where(m => m.OutboxId == 0).ToList();
        if (msgs.Count == 0) return;
        Store.Snooze(msgs.Select(m => m.Id), when);
        Remove(msgs);
        Store.Touch(0);
        RefreshFolders();
        SyncStatus.Text = T("Back {0}", (when.Date == DateTime.Today ? when.ToString("t", CultureInfo.CurrentCulture) : DayAndTime(when, "ddd")));
    }

    void WakeSnoozed()
    {
        var back = Store.WakeUp(DateTime.Now);
        if (back.Count == 0) return;
        Mailer.SetFlag(back, MF.Seen, false);
        foreach (var f in back.Select(m => m.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        Desktop.Notify(back.Count == 1 ? T("Back from snooze") : N(back.Count, "{0} message back from snooze", "{0} messages back from snooze"), string.Join("\n", back.Take(3).Select(m => $"{m.Sender}: {m.ShownSubject}")));
    }

    // ---------- waiting for a reply ----------

    void CheckWatches()
    {
        bool changed = false;
        foreach (var w in Store.Watches())
        {
            var me = s.Accounts.FirstOrDefault(a => a.Id == w.Account)?.Email ?? "";
            if (Store.Answered(w.MsgId, me)) { Store.Unwatch(w.MsgId); changed = true; continue; }
            if (w.Due > DateTime.Now || w.Notified) continue;
            Store.WatchNotified(w.MsgId);
            Desktop.Notify(T("No reply yet"), w.Subject + "\n" + T("to {0}", w.Recipients));
            changed = true;
        }
        if (changed) { RefreshFolders(); if (folder?.Id == Waiting) Reload(keep: true); }
    }

    void StopWaiting_Click(object? sender, RoutedEventArgs e)
    {
        var sel = Selected();
        foreach (var m in sel) Store.Unwatch(m.MessageId);
        Remove(sel);
        RefreshFolders();
    }

    // ---------- pin ----------

    void TogglePin(List<Msg> msgs)
    {
        msgs = msgs.Where(m => m.OutboxId == 0).ToList();
        if (msgs.Count == 0) return;
        bool on = msgs.Any(m => !m.Pinned);
        Store.SetPinned(msgs.Select(m => m.Id), on);
        foreach (var m in msgs) m.Pinned = on;
        Reload(keep: true);
    }

    void Pin_Click(object? sender, RoutedEventArgs e) => TogglePin(Selected());

    // ---------- unsubscribe ----------

    async void Unsubscribe_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null || currentMime is null || Mailer.AccountOf(current.Folder) is not { } a) return;
        if (!await Dialogs.Confirm(this, T("Unsubscribe from {0}? They'll be asked to stop sending to {1}.", current.Sender, a.Email), T("Unsubscribe"))) return;
        UnsubButton.IsEnabled = false;
        UnsubButton.Content = T("Unsubscribing…");
        var said = await Outbox.Unsubscribe(a, currentMime);
        UnsubButton.Content = said;
        if (said == T("Finish on the page that opened in your browser.") && Outbox.UnsubscribeOf(currentMime).Web is { } web) Desktop.Open(web.AbsoluteUri);
    }

    // ---------- inbox categories ----------

    bool InboxLike => folder is not null && (folder.Role == "inbox" || folder.IsAccount || folder.Id == AllInboxes || folder.Role == "group");

    void UpdateKinds()
    {
        bool show = s.InboxCategories && InboxLike && (Search.Text ?? "").Length == 0;
        KindBar.IsVisible = show;
        if (!show) kind = -2;
    }

    void Kind_Changed(object? sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { IsChecked: true }) return;
        kind = sender == KindPeople ? Kinds.People : sender == KindNews ? Kinds.Newsletters : sender == KindNotes ? Kinds.Notifications : -2;
        Reload();
    }

    // ---------- quick actions on a row ----------

    static List<Msg> RowOf(object? sender) => (sender as Control)?.DataContext is Msg r ? r.Members ?? [r] : [];

    /// <summary>The row's Archive button only where it can archive: an account without an Archive folder doesn't show it.</summary>
    static bool CanArchive(object? row) => row is Msg r && (r.Members ?? [r]).Any(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id);

    void QuickArchive_Shown(object? sender, EventArgs e)
    {
        if (sender is Control b) b.IsVisible = CanArchive(b.DataContext);
    }

    void QuickArchive_Click(object? sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender).Where(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id).ToList();
        if (msgs.Count == 0) { SyncStatus.Text = T("This account has no Archive folder."); return; }
        Shift(msgs, () => Mailer.Archive(msgs));
    }

    void QuickDelete_Click(object? sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        if (msgs.Count == 0) return;
        if (msgs[0].OutboxId > 0) { foreach (var m in msgs) Outbox.Cancel(m.OutboxId); Remove(msgs); return; }
        if (msgs.Any(m => Store.Folder(m.Folder)?.Role is "trash" or "spam")) { Messages.SelectedItem = (sender as Control)?.DataContext; Delete_Click(sender, e); return; }
        Shift(msgs, () => { Mailer.Delete(msgs); return Task.CompletedTask; });
    }

    void QuickRead_Click(object? sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        Mailer.SetFlag(msgs, MF.Seen, ReadMarker.MarksRead(msgs));
        ((sender as Control)?.DataContext as Msg)?.Refresh();
    }

    void QuickPin_Click(object? sender, RoutedEventArgs e) => TogglePin(RowOf(sender));

    void QuickSnooze_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control c) return;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = SnoozeItems(RowOf(sender)) };
        flyout.ShowAt(c);
    }

    // ---------- contacts ----------

    Contact? editing;

    async void RefreshContacts()
    {
        var filter = (ContactSearch.Text ?? "").Trim();
        FillLabelFilter();
        var label = ContactLabelFilter.SelectedItem is Choice { Value: string l } ? l : null;   // null: every label
        var list = await Task.Run(() => Store.Contacts(filter, null, label));
        var selected = (ContactList.SelectedItem as Contact)?.Id;
        ContactList.ItemsSource = list;
        if (selected is not null) ContactList.SelectedItem = list.FirstOrDefault(c => c.Id == selected);
    }

    void ContactLabelFilter_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (e.RemovedItems.Count > 0 && !fillingLabels) RefreshContacts(); }
    bool fillingLabels;
    string labelsShown = "";

    /// <summary>The list shows every contact or those with one label; filled again only when the labels change.</summary>
    void FillLabelFilter()
    {
        var names = Store.ContactLabelNames();
        var ids = string.Join("|", names);
        if (ids == labelsShown) return;
        var keep = ContactLabelFilter.SelectedItem is Choice { Value: string k } ? k : null;
        var items = names.Select(n => new Choice(n, n)).Prepend(new Choice(T("All labels"), 0)).ToList();
        fillingLabels = true;
        ContactLabelFilter.ItemsSource = items;
        ContactLabelFilter.SelectedItem = items.FirstOrDefault(i => i.Value as string == keep) ?? items[0];
        fillingLabels = false;
        labelsShown = ids;
    }

    /// <summary>A label: its colour as a dot, then its name.</summary>
    static StackPanel LabelRow(string name)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 9, Height = 9, Fill = Dialogs.CalendarBrush(ContactLabels.Color(name)), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>A label to switch on and off: a capsule with its colour as a dot, filled with that colour when on.</summary>
    ToggleButton LabelBox(string name, bool on)
    {
        var row = LabelRow(name);
        var b = new ToggleButton { Content = row, Tag = name, IsChecked = on, Classes = { "chip" }, Height = 28, Margin = new Thickness(0, 0, 6, 6) };
        Avalonia.Automation.AutomationProperties.SetName(b, name);
        void Paint()
        {
            row.Children[0].IsVisible = b.IsChecked != true;
            if (b.IsChecked == true) b.Background = Dialogs.CalendarBrush(ContactLabels.Color(name));
            else b.ClearValue(TemplatedControl.BackgroundProperty);   // the chip's own look, hover included
        }
        b.IsCheckedChanged += (_, _) => Paint();
        Paint();
        return b;
    }

    /// <summary>The form's labels: one check box each, the contact's own ones ticked.</summary>
    void ShowLabels(string labels)
    {
        var on = ContactLabels.Split(labels);
        CLabels.Children.Clear();
        foreach (var n in Store.ContactLabelNames().Concat(on).Distinct(StringComparer.OrdinalIgnoreCase)) CLabels.Children.Add(LabelBox(n, on.Contains(n, StringComparer.OrdinalIgnoreCase)));
    }

    void CNewLabel_KeyDown(object? sender, KeyEventArgs e)
    {
        var name = (CNewLabel.Text ?? "").Replace(",", " ").Trim();
        if (e.Key != Key.Enter || name.Length == 0) return;
        e.Handled = true;
        CNewLabel.Text = "";
        if (CLabels.Children.OfType<ToggleButton>().FirstOrDefault(b => ((string)b.Tag!).Equals(name, StringComparison.OrdinalIgnoreCase)) is { } had) { had.IsChecked = true; return; }
        CLabels.Children.Add(LabelBox(name, true));
    }

    void ContactSearch_TextChanged(object? sender, TextChangedEventArgs e) => RefreshContacts();

    void ContactList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ContactList.SelectedItem is not Contact c) { ContactForm.IsVisible = false; ContactEmpty.IsVisible = true; return; }
        ShowContact(c);
    }

    void ShowContact(Contact c)
    {
        editing = c;
        ContactEmpty.IsVisible = false;
        ContactForm.IsVisible = true;
        CName.Text = c.Name; CEmail.Text = c.Email; CPhone.Text = c.Phone; CNotes.Text = c.Notes; CCompany.Text = c.Company; CAddress.Text = c.Address;
        CBirthday.SelectedDate = BirthdayDate(c.Birthday);
        ShowLabels(c.Labels);
        CNewLabel.Text = "";
        // this computer's address book first, then the synced ones that are on; a read-only one opens for reading
        var books = DavSync.AddressBooks();
        if (books.All(b => b.Id != c.Book) && DavSync.Collections().FirstOrDefault(b => b.Id == c.Book) is { } other) books.Add(other);
        CBook.ItemsSource = books;
        CBook.SelectedItem = books.FirstOrDefault(b => b.Id == c.Book) ?? books[0];
        CBookRow.IsVisible = books.Count > 1;
        bool readOnly = !DavSync.CanEdit(c.Book);
        foreach (var box in new[] { CName, CEmail, CPhone, CNotes, CCompany, CAddress }) box.IsReadOnly = readOnly;
        CBirthday.IsEnabled = CLabels.IsEnabled = CNewLabel.IsEnabled = !readOnly;
        CBook.IsHitTestVisible = CBook.Focusable = !readOnly;
        CSave.IsVisible = CDelete.IsVisible = !readOnly;
        CReadOnly.IsVisible = readOnly;
        ShowContactMail(c);
    }

    async void ShowContactMail(Contact c)
    {
        CMail.IsVisible = false;
        if (!c.Email.Contains('@')) return;
        var p = await Task.Run(() => Senders.Profile(c.Email.Trim()));
        if (editing != c) return;
        CMailCounts.Text = T("{0} received · {1} sent", p.Received, p.Sent);
        CMailRecent.ItemsSource = p.Recent;
        CMailAll.Content = T("All mail from {0}", p.Name.Length > 0 ? p.Name : p.Address);
        CMailAll.Tag = p.Address;
        CMailAll.IsVisible = p.Recent.Count > 0;
        CMail.IsVisible = true;
    }

    void ContactRecent_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CMailRecent.SelectedItem is not Msg m) return;
        CMailRecent.SelectedItem = null;
        GoTo(m.Folder, m.Id);
    }

    void ContactAllMail_Click(object? sender, RoutedEventArgs e) { if (CMailAll.Tag is string addr) ShowSearch("from:" + addr); }

    /// <summary>"1990-05-01" as a date; "--05-01" (no year) in this year.</summary>
    static DateTime? BirthdayDate(string b) =>
        DateTime.TryParseExact(b.StartsWith("--") ? DateTime.Today.Year + b[1..] : b, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    void ContactNew_Click(object? sender, RoutedEventArgs e) { ContactList.SelectedItem = null; ShowContact(new Contact()); CName.Focus(); }

    async void ContactSave_Click(object? sender, RoutedEventArgs e)
    {
        if (editing is null) return;
        var email = (CEmail.Text ?? "").Trim();
        var book = (CBook.SelectedItem as DavCollection)?.Id ?? "local";
        // a synced address book may hold people with only a phone number; this computer's is keyed by the address
        bool needsAddress = book == "local" || email.Length > 0;
        if (needsAddress && (!MailboxAddress.TryParse(email, out _) || !email.Contains('@'))) { await Dialogs.Tell(this, T("That email address doesn't look right.")); return; }
        if (email.Length == 0 && (CName.Text ?? "").Trim().Length == 0 && (CPhone.Text ?? "").Trim().Length == 0) { CName.Focus(); return; }
        editing.Name = (CName.Text ?? "").Trim(); editing.Email = email; editing.Phone = (CPhone.Text ?? "").Trim(); editing.Notes = CNotes.Text ?? ""; editing.Book = book;
        editing.Company = (CCompany.Text ?? "").Trim(); editing.Address = (CAddress.Text ?? "").Trim();
        editing.Labels = ContactLabels.Join(CLabels.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag!));
        // one without the year keeps it that way unless the day itself is changed
        editing.Birthday = CBirthday.SelectedDate is not { } bd ? "" : BirthdayDate(editing.Birthday) == bd.Date ? editing.Birthday : bd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var saving = editing;
        try { await Task.Run(() => Store.SaveContact(saving)); }
        catch (Microsoft.Data.Sqlite.SqliteException) { await Dialogs.Tell(this, T("Another contact already has this address.")); return; }
        RefreshContacts();
    }

    void ContactDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (editing is not { Id: > 0 }) return;
        Store.DeleteContact(editing.Id);
        editing = null;
        ContactForm.IsVisible = false;
        ContactEmpty.IsVisible = true;
        RefreshContacts();
    }

    void ContactWrite_Click(object? sender, RoutedEventArgs e)
    {
        if (editing is null || (CEmail.Text ?? "").Trim().Length == 0) return;
        Compose(ComposeMode.New, new MailboxAddress((CName.Text ?? "").Trim(), CEmail.Text!.Trim()).ToString());
    }

    async void ContactsImport_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = T("vCard files (.vcf)") });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        int n = await Task.Run(() => { int k = 0; foreach (var p in paths) foreach (var c in Pim.ReadVcf(File.ReadAllText(p))) { Store.SaveContact(c); k++; } return k; });
        RefreshContacts();
        if (files.Count > 0) await Dialogs.Tell(this, N(n, "{0} contact imported.", "{0} contacts imported."));
    }

    async void ContactsExport_Click(object? sender, RoutedEventArgs e)
    {
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "Contacts.vcf" });
        if (f?.TryGetLocalPath() is { } path) File.WriteAllText(path, Pim.WriteVcf(Store.Contacts()));
    }

    // ---------- calendar ----------

    DateTime month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    DateTime day = DateTime.Today;

    IBrush? Res(string key) => Application.Current?.FindResource(Application.Current.ActualThemeVariant, key) as IBrush;

    bool agenda;
    int agendaAsked;

    void CalAgenda_Click(object? sender, RoutedEventArgs e) { agenda = !agenda; RefreshCalendar(); }
    void CalSearch_TextChanged(object? sender, TextChangedEventArgs e) { if (agenda) RefreshCalendar(); }

    /// <summary>The agenda: what comes in the next two months as a list under its days; a search looks a year back and two ahead.</summary>
    async Task DrawAgenda(CultureInfo culture)
    {
        var q = (CalSearch.Text ?? "").Trim();
        var (from, to) = q.Length == 0 ? (DateTime.Today, DateTime.Today.AddDays(60)) : (DateTime.Today.AddYears(-1), DateTime.Today.AddYears(2));
        MonthTitle.Text = q.Length == 0 ? T("Coming up") : T("Search");
        int asked = ++agendaAsked;
        var found = await Task.Run(() => Store.Occurrences(from, to, q).Where(ev => q.Length > 0 || ev.End > DateTime.Now).ToList());
        if (asked != agendaAsked) return;   // typed on meanwhile: a newer search draws
        AgendaList.Children.Clear();
        if (found.Count == 0) AgendaList.Children.Add(new TextBlock { Text = q.Length > 0 ? T("No events found.") : T("Nothing in the next two months."), Classes = { "hint" } });
        foreach (var g in found.GroupBy(ev => ev.Start.Date).OrderBy(g => g.Key))
        {
            AgendaList.Children.Add(new TextBlock
            {
                Text = culture.TextInfo.ToTitleCase(g.Key.ToString("D", culture)), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 4),
                Foreground = g.Key == DateTime.Today ? Res("Accent") : Res("Text1"),
            });
            foreach (var ev in g)
            {
                var text = (ev.AllDay ? T("All day") : ev.Start.ToString("t", culture) + " – " + ev.End.ToString("t", culture)) + "   " + ev.Title + (ev.Location.Length > 0 ? " · " + ev.Location : "");
                var line = new DockPanel();
                line.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = Dialogs.CalendarBrush(ev.Color), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Res("Text0") });
                var row = new Button { Content = line, DataContext = ev, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 6), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                Avalonia.Automation.AutomationProperties.SetName(row, text);
                row.Click += EventOpen_Click;
                AgendaList.Children.Add(row);
            }
        }
    }

    async void RefreshCalendar()
    {
        var culture = CultureInfo.CurrentCulture;
        CalAgendaButton.Classes.Set("primary", agenda);
        CalSearch.IsVisible = AgendaView.IsVisible = agenda;
        MonthGrid.IsVisible = WeekDays.IsVisible = !agenda;
        if (agenda)
        {
            await DrawAgenda(culture);
            DayTitle.Text = culture.TextInfo.ToTitleCase(day.ToString("D", culture));
            var todays = await Task.Run(() => Store.Occurrences(day, day.AddDays(1)));
            DayEvents.ItemsSource = todays;
            NoEvents.IsVisible = todays.Count == 0;
            return;
        }
        MonthTitle.Text = culture.TextInfo.ToTitleCase(month.ToString("MMMM yyyy", culture));
        int offset = ((int)month.DayOfWeek - (int)culture.DateTimeFormat.FirstDayOfWeek + 7) % 7;
        var start = month.AddDays(-offset);
        var events = await Task.Run(() => Store.Occurrences(start, start.AddDays(42)));   // each time a repeating event happens
        MonthGrid.Children.Clear();
        for (int i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            bool today = d == DateTime.Today;
            var cell = new StackPanel();
            cell.Children.Add(new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4),
                Background = today ? Res("Accent") : Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = d.Day.ToString(culture), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5,
                    FontWeight = today ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = today ? Brushes.White : d.Month != month.Month ? Res("Muted") : Res("Text0"),
                },
            });
            var todays = events.Where(ev => ev.Start.Date <= d && (ev.End > d || ev.Start.Date == d)).ToList();
            foreach (var ev in todays.Take(3))
            {
                // the calendar's colour as a dot before the title (the accent for this computer's, so titles line up), never a stripe
                var line = new DockPanel();
                line.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 6, Height = 6, Fill = Dialogs.CalendarBrush(ev.Color), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(new TextBlock { Text = (ev.AllDay ? "" : ev.Start.ToString("t", culture) + " ") + ev.Title, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Res("AccentText") });
                cell.Children.Add(new Border { CornerRadius = new CornerRadius(5), Background = Res("AccentTint"), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(0, 0, 0, 2), Child = line });
            }
            if (todays.Count > 3) cell.Children.Add(new TextBlock { Text = T("+{0} more", todays.Count - 3), FontSize = 11, Foreground = Res("Text2") });
            var dayCopy = d;
            var border = new Border
            {
                Child = cell, Padding = new Thickness(6), Cursor = new Cursor(StandardCursorType.Hand),
                Background = d == day ? Res("AccentTint") : Brushes.Transparent,
                BorderBrush = Res("Hairline"), BorderThickness = new Thickness(i % 7 == 0 ? 0 : 1, i < 7 ? 0 : 1, 0, 0),
            };
            border.PointerEntered += (_, _) => { if (dayCopy != day) border.Background = Res("RowHover"); };
            border.PointerExited += (_, _) => { if (dayCopy != day) border.Background = Brushes.Transparent; };
            border.PointerPressed += async (_, e) =>
            {
                day = dayCopy;
                if (e.ClickCount == 2) await NewEventOn(day);
                RefreshCalendar();
            };
            MonthGrid.Children.Add(border);
        }
        DayTitle.Text = culture.TextInfo.ToTitleCase(day.ToString("D", culture));
        var dayEvents = events.Where(ev => ev.Start.Date <= day && (ev.End > day || ev.Start.Date == day)).ToList();
        DayEvents.ItemsSource = dayEvents;
        NoEvents.IsVisible = dayEvents.Count == 0;
    }

    void MonthPrev_Click(object? sender, RoutedEventArgs e) { month = month.AddMonths(-1); RefreshCalendar(); }
    void MonthNext_Click(object? sender, RoutedEventArgs e) { month = month.AddMonths(1); RefreshCalendar(); }
    void Today_Click(object? sender, RoutedEventArgs e) { day = DateTime.Today; month = new(day.Year, day.Month, 1); RefreshCalendar(); }
    async void EventNew_Click(object? sender, RoutedEventArgs e) => await NewEventOn(day);

    string lastCalendar = "local";   // a new event goes where the last one went

    async Task NewEventOn(DateTime d, string title = "", string notes = "")
    {
        var start = d.Date.AddHours(d.Date == DateTime.Today ? Math.Min(23, DateTime.Now.Hour + 1) : 9);
        var ev = new CalEvent { Title = title, Notes = notes, Start = start, End = start.AddHours(1), Calendar = lastCalendar };
        if (await Dialogs.EditEvent(this, ev) is not true) return;
        lastCalendar = ev.Calendar;
        await Task.Run(() => Store.SaveEvent(ev));
        RefreshCalendar();
        await OfferInvitation(ev.Id);
    }

    /// <summary>An event with people invited, saved by its organizer: the invitation (or its change) goes to them when the user says so.</summary>
    async Task OfferInvitation(long id)
    {
        if (Store.Event(id) is not { Attendees.Count: > 0 } ev || !Invites.Organizing(ev) || Invites.From(ev) is not { } a) return;
        if (!await Dialogs.Confirm(this, N(ev.Attendees.Count, "Send the invitation to {0} person?", "Send the invitation to {0} people?"), T("Send"))) return;
        if (await Invites.SendInvitation(a, ev) is { } error) await Dialogs.Tell(this, T("The invitation couldn't be sent: {0}", error));
        RefreshCalendar();
    }

    /// <summary>A meeting we organize, about to be deleted: those invited are told when the user says so.</summary>
    async Task OfferCancel(long id)
    {
        if (Store.Event(id) is not { Attendees.Count: > 0 } ev || !Invites.Organizing(ev) || Invites.From(ev) is not { } a) return;
        if (!await Dialogs.Confirm(this, N(ev.Attendees.Count, "Tell the {0} person invited that it's cancelled?", "Tell the {0} people invited that it's cancelled?"), T("Send"))) return;
        if (await Invites.SendCancel(a, ev) is { } error) await Dialogs.Tell(this, T("The cancellation couldn't be sent: {0}", error));
    }

    /// <summary>A birthday opens its contact.</summary>
    async Task OpenBirthday(CalEvent ev)
    {
        if (!long.TryParse(ev.Uid["birthday-".Length..], out var id)) return;
        RailContacts.IsChecked = true;
        ContactSearch.Text = "";
        var c = await Task.Run(() => Store.Contacts().FirstOrDefault(x => x.Id == id));
        if (c is not null) ShowContact(c);
    }

    async void EventOpen_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not CalEvent shown) return;
        if (shown.Calendar == Store.Birthday) { await OpenBirthday(shown); return; }
        var ev = shown.Clone();   // the day list keeps what it shows until it reloads
        var result = await Dialogs.EditEvent(this, ev);
        if (result is false) return;
        if (ev.IsOccurrence)
        {
            // one time of a repeating event: only it, or the whole series
            int which = await Dialogs.Ask(this, result is true ? T("Change only this event, or the whole series?") : T("Delete only this event, or the whole series?"),
                [T("This event"), T("All events"), T("Cancel")], danger: result is null);
            if (which is not (0 or 1)) return;
            if (result is null && which == 1) await OfferCancel(ev.Id);
            await Task.Run(() =>
            {
                if (result is true && which == 0) Store.SaveOccurrence(ev);
                else if (result is true) Store.SaveSeries(ev);
                else if (which == 0) Store.DeleteOccurrence(ev);
                else Store.DeleteEvent(ev.Id);
            });
        }
        else
        {
            if (result is null) await OfferCancel(ev.Id);
            await Task.Run(() => { if (result is true) Store.SaveEvent(ev); else Store.DeleteEvent(ev.Id); });
        }
        if (result is true) lastCalendar = ev.Calendar;
        RefreshCalendar();
        if (result is true) await OfferInvitation(ev.Id);
    }

    async void IcsImport_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = T("Calendars (.ics)") });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        int n = await Task.Run(() => { int k = 0; foreach (var p in paths) foreach (var ev in Pim.ReadIcs(File.ReadAllText(p))) { Store.SaveEvent(ev); k++; } return k; });
        RefreshCalendar();
        if (files.Count > 0) await Dialogs.Tell(this, N(n, "{0} event imported.", "{0} events imported."));
    }

    async void IcsExport_Click(object? sender, RoutedEventArgs e)
    {
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "Calendar.ics" });
        if (f?.TryGetLocalPath() is { } path) File.WriteAllText(path, Pim.WriteIcs(Store.Events(DateTime.MinValue, DateTime.MaxValue)));
    }

    async void Remind()
    {
        var now = DateTime.Now;
        // read off the window's thread: with thousands of events and tasks it's a few dozen milliseconds each minute
        var (events, tasks) = await Task.Run(() => (Store.Occurrences(now.AddMinutes(-2), now.AddDays(8)), Store.Tasks()));
        // at each event's reminder: 15 minutes before unless it says otherwise, an all-day one when its day starts
        foreach (var ev in events)
        {
            if (ev.Alarm == -1 || ev.RemindAt > now || ev.RemindAt < now.AddMinutes(-2) || ev.End < now) continue;
            if (!reminded.Add(ev.Uid + ev.Start.Ticks)) continue;
            Desktop.Notify(ev.Title, (ev.AllDay ? T("Today") : ev.Start.ToString("t", CultureInfo.CurrentCulture)) + (ev.Location.Length > 0 ? " · " + ev.Location : ""));
        }
        foreach (var t in tasks.Where(t => !t.Done && t.Due is { } d && d <= now.AddMinutes(1) && d > now.AddMinutes(-1)))
            if (reminded.Add("task" + t.Id + t.Due!.Value.Ticks)) Desktop.Notify(T("Task due"), t.Title);
    }

    // ---------- tasks ----------

    async void RefreshTasks()
    {
        var all = await Task.Run(Store.Tasks);
        var showDone = ShowDone.IsChecked == true;
        var shown = all.Where(t => showDone || !t.Done).ToList();
        TaskList.ItemsSource = shown;
        TasksEmpty.IsVisible = shown.Count == 0;
    }

    void NewTask_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || (NewTask.Text ?? "").Trim().Length == 0) return;
        Store.SaveTask(new TaskItem { Title = NewTask.Text!.Trim() });
        NewTask.Text = "";
        RefreshTasks();
        e.Handled = true;
    }

    void TaskDone_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TaskItem t) return;
        t.Advance();   // a repeating one comes back with its next due date
        Store.SaveTask(t);
        RefreshTasks();
    }

    async void TaskOpen_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TaskItem t) return;
        var r = await Dialogs.EditTask(this, t, OpenByMsgId);
        if (r is true) Store.SaveTask(t);
        else if (r is null) Store.DeleteTask(t.Id);
        else return;
        RefreshTasks();
    }

    void ShowDone_Changed(object? sender, RoutedEventArgs e) { if (IsLoaded) RefreshTasks(); }

    async void TaskFromMessage_Click(object? sender, RoutedEventArgs e)
    {
        var m = Messages.SelectedItem as Msg ?? current;
        if (m is null) return;
        var t = new TaskItem { Title = m.ShownSubject, Notes = T("From {0}, {1:f}", m.Sender, m.Date.ToLocalTime()), MsgId = m.MessageId };
        if (await Dialogs.EditTask(this, t) is true) { Store.SaveTask(t); SyncStatus.Text = T("Task added."); }
    }

    async void EventFromMessage_Click(object? sender, RoutedEventArgs e)
    {
        if ((Messages.SelectedItem as Msg ?? current) is { } m) await NewEventOn(DateTime.Today, m.ShownSubject, T("From {0}, {1:f}", m.Sender, m.Date.ToLocalTime()));
    }

    void OpenByMsgId(string msgid) { if (Store.MessageByMsgId(msgid) is { } m) GoTo(m.Folder, m.Id); }

    // ---------- updates ----------

    /// <summary>On Linux the package is replaced by hand (or by the package manager), so a new version is announced with a link to it.</summary>
    public async Task<string> CheckForUpdate(bool manual)
    {
        Updater.Release? found;
        try { found = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex)) { return T("Couldn't check for updates: no connection, or GitHub is busy. Try again later."); }
        if (found is null) return T("Mail Labs {0} is the latest version.", Updater.Current);
        update = found;
        UpdateText.Text = T("Mail Labs {0} is available", found.Version);
        UpdateNotes.Text = found.Notes.Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ').Replace("**", "")).FirstOrDefault(l => l.Length > 0) ?? "";
        UpdateBar.IsVisible = true;
        return T("Mail Labs {0} is available (you have {1}).", found.Version, Updater.Current);
    }

    void UpdateDownload_Click(object? sender, RoutedEventArgs e)
    {
        if (update is not null) Desktop.Open($"https://github.com/limburatorul/mail-labs/releases/tag/v{update.Version}");
    }

    void UpdateLater_Click(object? sender, RoutedEventArgs e)
    {
        if (update is not null) Updater.Dismiss(update);
        UpdateBar.IsVisible = false;
    }
}
