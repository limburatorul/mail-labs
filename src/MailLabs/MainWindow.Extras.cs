using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Undo send and the outbox, snooze, pins, waiting for replies, unsubscribe, inbox categories, quick actions, tasks.</summary>
public partial class MainWindow
{
    const long Scheduled = -4, Snoozed = -5, Waiting = -6, Reminded = -10;
    readonly DispatcherTimer outboxTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer laterTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    long undoId;
    (Account Account, MimeMessage Mime, Msg? Original, MF Flag)? undoMessage;
    int kind = -2;   // inbox category shown: -2 all

    void InitExtras()
    {
        outboxTimer.Tick += async (_, _) => { await Outbox.Tick(); UpdateUndo(); };
        outboxTimer.Start();
        laterTimer.Tick += (_, _) => { WakeSnoozed(); CheckWatches(); FireReminders(); };
        laterTimer.Start();
        Outbox.Changed += () => Dispatcher.BeginInvoke(() => { RefreshFolders(); if (folder?.Id == Scheduled) Reload(keep: true); });
        Outbox.Failed += (subject, why) => Dispatcher.BeginInvoke(() =>
            Balloon(T("Not sent yet"), subject + "\n" + why + "\n" + T("Mail Labs tries again in two minutes."), stay: true, about: "send " + subject));
        Outbox.Sent += subject => Dispatcher.BeginInvoke(() =>
            Balloon(T("Sent"), subject, about: "send " + subject));
        _ = Task.Run(Store.SortStoredBodies);
        Loaded += (_, _) => { WakeSnoozed(); CheckWatches(); FireReminders(); };   // what came due while Mail Labs was closed, at once
    }

    // ---------- undo send ----------

    /// <summary>Called by a compose window that just queued its message.</summary>
    public void Queued(long id, Account a, MimeMessage m, Msg? original, MF flag, DateTime at)
    {
        undoId = id;
        undoMessage = (a, m, original, flag);
        movedUntil = default;
        UndoText.Text = at - DateTime.Now > TimeSpan.FromMinutes(1) ? T("Scheduled for {0}", DayAndTime(at)) : T("Sending…");
        ShowUndoBar();
        UpdateUndo();
    }

    /// <summary>Rises into place and fades in, as Cron Labs' capsules do (instant when Windows animations are off).</summary>
    void ShowUndoBar()
    {
        UndoBar.BeginAnimation(OpacityProperty, null);
        if (UndoBar.Visibility == Visibility.Visible) return;
        UndoBar.Visibility = Visibility.Visible;
        var ms = SystemParameters.ClientAreaAnimation ? 200 : 0;
        ((System.Windows.Media.TranslateTransform)UndoBar.RenderTransform).BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
        UndoBar.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms / 2)));
    }

    DateTime movedUntil;   // the capsule says where messages went until then

    /// <summary>"Moved to Archive" in the capsule for four seconds. Not over a message in its Undo seconds: its button must stay.</summary>
    void ShowMoved(string text)
    {
        if (text.Length == 0 || Store.Outgoing(undoId) is { Error: "" } o && o.SendAt - DateTime.Now <= TimeSpan.FromMinutes(1)) return;
        movedUntil = DateTime.Now.AddSeconds(4);
        UndoText.Text = text;
        UndoButton.Visibility = Visibility.Collapsed;
        ShowUndoBar();
        (System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(UndoText))?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    void HideUndoBar()
    {
        if (UndoBar.Visibility != Visibility.Visible) return;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 160 : 0));
        fade.Completed += (_, _) => { if (UndoBar.Opacity == 0) UndoBar.Visibility = Visibility.Collapsed; };
        UndoBar.BeginAnimation(OpacityProperty, fade);
    }

    void UpdateUndo()
    {
        if (UndoBar.Visibility != Visibility.Visible || DateTime.Now < movedUntil) return;
        var o = Store.Outgoing(undoId);
        if (o is null)
        {
            // Sent: say so briefly, then go.
            if (UndoButton.Visibility == Visibility.Visible) { UndoText.Text = T("Sent"); UndoButton.Visibility = Visibility.Collapsed; }
            else HideUndoBar();
            return;
        }
        UndoButton.Visibility = Visibility.Visible;
        if (o.Error.Length > 0) { HideUndoBar(); return; }   // not sent: the notice says why, and it waits in Scheduled
        var left = o.SendAt - DateTime.Now;
        if (left <= TimeSpan.FromMinutes(1)) UndoText.Text = T("Sending in {0} s", Math.Max(0, (int)Math.Ceiling(left.TotalSeconds)));
    }

    void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (undoMessage is not { } u || !Outbox.Cancel(undoId)) { HideUndoBar(); return; }
        HideUndoBar();
        OpenAgain(u.Account, u.Mime, u.Original, u.Flag);
    }

    /// <summary>A message taken back out of the outbox opens again as it was, ready to change and send.</summary>
    void OpenAgain(Account a, MimeMessage m, Msg? original, MF flag)
    {
        var w = new ComposeWindow(s, a, ComposeMode.Draft, original is null ? null : original, m, null, flag) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        w.Show();
    }

    // ---------- scheduled, snoozed, waiting: views made from the side tables ----------

    static List<Msg> VirtualList(long id) => id switch
    {
        Scheduled => [.. Store.Outbox().Select(o =>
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
                Preview = o.Error.Length > 0 ? T("Not sent yet: {0}", o.Error) : T("Sends {0}", DayAndTime(o.SendAt, "dddd d MMMM")),
                Flags = MF.Seen,
            };
        })],
        Snoozed => [.. Store.Snoozed().Select(x => { x.Msg.Preview = T("Back {0}", DayAndTime(x.Until)) + " · " + x.Msg.Preview; return x.Msg; })],
        Waiting => [.. Store.Watches().Select(w => (w, m: Store.MessageByMsgId(w.MsgId))).Where(x => x.m is not null).Select(x =>
        {
            x.m!.Preview = (x.w.Due <= DateTime.Now ? T("No reply yet") : T("Waiting until {0}", x.w.Due.ToString("ddd d MMM", CultureInfo.CurrentCulture))) + " · " + x.m.Preview;
            return x.m;
        })],
        ScreenerView => Screener.List(),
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
    void FillRemindMenu(ItemsControl menu, List<Msg> msgs)
    {
        menu.Items.Clear();
        var now = DateTime.Now;
        foreach (var (label, at) in Reminders.Choices(now))
        {
            var item = new MenuItem { Header = $"{label}  ·  {(at.Date == now.Date ? at.ToString("t", CultureInfo.CurrentCulture) : DayAndTime(at, "ddd"))}" };
            item.Click += (_, _) => RemindAt(msgs, at);
            menu.Items.Add(item);
        }
        var pick = new MenuItem { Header = T("Pick a date and time…") };
        pick.Click += (_, _) => { if (Dialogs.PickTime(this, T("Remind me"), now.Date.AddDays(1).AddHours(8)) is { } t) RemindAt(msgs, t); };
        menu.Items.Add(pick);
        if (msgs.Any(m => m.RemindAt is not null))
        {
            menu.Items.Add(new Separator());
            var off = new MenuItem { Header = T("Remove reminder") };
            off.Click += (_, _) => RemindAt(msgs, null);
            menu.Items.Add(off);
        }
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

    void Remind_Click(object sender, RoutedEventArgs e)
    {
        if (current is null) return;
        var menu = new ContextMenu();
        FillRemindMenu(menu, ReadTargets());
        OpenBelow((FrameworkElement)sender, menu);
    }

    void QuickRemind_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        FillRemindMenu(menu, RowOf(sender));
        menu.IsOpen = true;
    }

    /// <summary>The reader's bell: accent, with the time in its tooltip, when there is a reminder.</summary>
    void UpdateRemindButton()
    {
        var at = current is null ? null : (current.Members ?? [current]).Select(m => m.RemindAt).FirstOrDefault(t => t is not null);
        var tip = at is { } t ? T("Reminder: {0}", DayAndTime(t)) : T("Remind me…");
        RemindButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(RemindButton, tip);
        if (at is not null) RemindButton.SetResourceReference(ForegroundProperty, "AccentText"); else RemindButton.ClearValue(ForegroundProperty);
    }

    /// <summary>Reminders whose time came (while running, or while Mail Labs was closed): notified, marked unread, on top of Reminders.</summary>
    void FireReminders()
    {
        var due = Reminders.Due(DateTime.Now);
        if (due.Count == 0) return;
        Mailer.SetFlag(due, MF.Seen, false);
        foreach (var f in due.Select(m => m.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        if (tray is null) return;
        Balloon(due.Count == 1 ? T("Reminder") : N(due.Count, "{0} reminder", "{0} reminders"),
            string.Join("\n", due.Take(3).Select(m => $"{m.Sender}: {m.ShownSubject}")), due[0].Id, stay: true);
    }

    // ---------- snooze ----------

    void SnoozeMenu_Opening(MenuItem menu, List<Msg> msgs)
    {
        menu.Items.Clear();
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
            menu.Items.Add(item);
        }
        var pick = new MenuItem { Header = T("Pick a time…") };
        pick.Click += (_, _) => { if (Dialogs.PickTime(this, T("Snooze until"), now.Date.AddDays(1).AddHours(8)) is { } t) SnoozeUntil(msgs, t); };
        menu.Items.Add(pick);
        if (folder?.Id == Snoozed)
        {
            menu.Items.Add(new Separator());
            var back = new MenuItem { Header = T("Bring back now") };
            back.Click += (_, _) => { Store.Unsnooze(msgs.Select(m => m.Id)); Remove(msgs); Store.Touch(0); RefreshFolders(); };
            menu.Items.Add(back);
        }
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
        Mailer.SetFlag(back, MF.Seen, false);   // back as new, so it is noticed
        foreach (var f in back.Select(m => m.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        Balloon(back.Count == 1 ? T("Back from snooze") : N(back.Count, "{0} message back from snooze", "{0} messages back from snooze"),
            string.Join("\n", back.Take(3).Select(m => $"{m.Sender}: {m.ShownSubject}")), back[0].Id, stay: true);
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
            Balloon(T("No reply yet"), w.Subject + "\n" + T("to {0}", w.Recipients), stay: true);
            changed = true;
        }
        if (changed) { RefreshFolders(); if (folder?.Id == Waiting) Reload(keep: true); }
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

    // ---------- unsubscribe ----------

    async void Unsubscribe_Click(object sender, RoutedEventArgs e)
    {
        if (current is null || currentMime is null || Mailer.AccountOf(current.Folder) is not { } a) return;
        if (!Dialogs.Confirm(this, T("Unsubscribe from {0}? They'll be asked to stop sending to {1}.", current.Sender, a.Email), T("Unsubscribe"))) return;
        UnsubButton.IsEnabled = false;
        UnsubButton.Content = T("Unsubscribing…");
        UnsubButton.Content = await Outbox.Unsubscribe(a, currentMime);
    }

    // ---------- inbox categories ----------

    bool InboxLike => folder is not null && (folder.Role == "inbox" || folder.IsAccount || folder.Id == AllInboxes || folder.Role == "group");

    void UpdateKinds()
    {
        bool show = s.InboxCategories && InboxLike && Search.Text.Length == 0;
        KindBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) kind = -2;
    }

    void Kind_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;   // the first button checks itself while the window is still being built
        kind = sender == KindPeople ? Kinds.People : sender == KindNews ? Kinds.Newsletters : sender == KindNotes ? Kinds.Notifications : -2;
        Reload();
    }

    // ---------- quick actions on a row (hover) ----------

    static List<Msg> RowOf(object sender) =>
        (sender as FrameworkElement)?.DataContext is Msg r ? r.Members ?? [r] : [];

    /// <summary>The row's Archive button only where it can archive: an account without an Archive folder doesn't show it.</summary>
    static bool CanArchive(object? row) => row is Msg r && (r.Members ?? [r]).Any(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id);

    void QuickArchive_Loaded(object sender, RoutedEventArgs e) => ShowQuickArchive(sender);
    void QuickArchive_Context(object sender, DependencyPropertyChangedEventArgs e) => ShowQuickArchive(sender);
    static void ShowQuickArchive(object sender)
    {
        if (sender is FrameworkElement b) b.Visibility = CanArchive(b.DataContext) ? Visibility.Visible : Visibility.Collapsed;
    }

    void QuickArchive_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender).Where(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id).ToList();
        if (msgs.Count == 0) { SyncStatus.Text = T("This account has no Archive folder."); return; }
        Shift(msgs, () => Mailer.Archive(msgs));
    }

    void QuickDelete_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        if (msgs.Count == 0) return;
        if (msgs[0].OutboxId > 0) { foreach (var m in msgs) Outbox.Cancel(m.OutboxId); Remove(msgs); return; }
        if (msgs.Any(m => Store.Folder(m.Folder)?.Role is "trash" or "spam")) { Messages.SelectedItem = (sender as FrameworkElement)?.DataContext; Delete_Click(sender, e); return; }
        Shift(msgs, () => { Mailer.Delete(msgs); return Task.CompletedTask; });
    }

    void QuickRead_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        Mailer.SetFlag(msgs, MF.Seen, ReadMarker.MarksRead(msgs));
        ((sender as FrameworkElement)?.DataContext as Msg)?.Refresh();
    }

    void QuickPin_Click(object sender, RoutedEventArgs e) => TogglePin(RowOf(sender));

    void QuickSnooze_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        var menu = new ContextMenu { PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var holder = new MenuItem();
        SnoozeMenu_Opening(holder, RowOf(sender));
        foreach (var item in holder.Items.Cast<object>().ToList()) { holder.Items.Remove(item); menu.Items.Add(item); }
        menu.IsOpen = true;
    }

    // ---------- tasks ----------

    async void RefreshTasks()
    {
        var all = await Task.Run(Store.Tasks);
        var showDone = ShowDone.IsChecked == true;
        TaskList.ItemsSource = all.Where(t => showDone || !t.Done).ToList();
        TasksEmpty.Visibility = TaskList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void NewTask_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || NewTask.Text.Trim().Length == 0) return;
        Store.SaveTask(new TaskItem { Title = NewTask.Text.Trim() });
        NewTask.Text = "";
        RefreshTasks();
        e.Handled = true;
    }

    void TaskDone_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem t) return;
        t.Advance();   // a repeating one comes back with its next due date
        Store.SaveTask(t);   // the check box already flipped Done
        RefreshTasks();
    }

    void TaskOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem t) return;
        var r = Dialogs.EditTask(this, t, OpenByMsgId);
        if (r is true) Store.SaveTask(t);
        else if (r is null) Store.DeleteTask(t.Id);
        else return;
        RefreshTasks();
    }

    void ShowDone_Click(object sender, RoutedEventArgs e) => RefreshTasks();

    void TaskFromMessage_Click(object sender, RoutedEventArgs e)
    {
        var m = Messages.SelectedItem as Msg ?? current;
        if (m is null) return;
        var t = new TaskItem { Title = m.ShownSubject, Notes = T("From {0}, {1:f}", m.Sender, m.Date.ToLocalTime()), MsgId = m.MessageId };
        if (Dialogs.EditTask(this, t) is true) { Store.SaveTask(t); SyncStatus.Text = T("Task added."); }
    }

    void EventFromMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((Messages.SelectedItem as Msg ?? current) is { } m) NewEventOn(DateTime.Today, m.ShownSubject, T("From {0}, {1:f}", m.Sender, m.Date.ToLocalTime()));
    }

    void OpenByMsgId(string msgid) { if (Store.MessageByMsgId(msgid) is { } m) GoToMessage(m.Id); }

    void RemindTasks(DateTime now, List<TaskItem> tasks)
    {
        foreach (var t in tasks.Where(t => !t.Done && t.Due is { } d && d <= now.AddMinutes(1) && d > now.AddMinutes(-1)))
            if (reminded.Add("task" + t.Id + t.Due!.Value.Ticks))
                Balloon(T("Task due"), t.Title, stay: true);
    }
}
