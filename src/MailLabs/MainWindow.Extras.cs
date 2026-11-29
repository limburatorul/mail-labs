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
    const long Scheduled = -4, Snoozed = -5, Waiting = -6;
    readonly DispatcherTimer outboxTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer laterTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    long undoId;
    (Account Account, MimeMessage Mime, Msg? Original, MF Flag)? undoMessage;
    int kind = -2;   // inbox category shown: -2 all

    void InitExtras()
    {
        outboxTimer.Tick += async (_, _) => { await Outbox.Tick(); UpdateUndo(); };
        outboxTimer.Start();
        laterTimer.Tick += (_, _) => { WakeSnoozed(); CheckWatches(); };
        laterTimer.Start();
        Outbox.Changed += () => Dispatcher.BeginInvoke(() => { RefreshFolders(); if (folder?.Id == Scheduled) Reload(keep: true); });
        Outbox.Failed += (subject, why) => Dispatcher.BeginInvoke(() =>
            tray?.ShowBalloonTip(6000, T("Not sent yet"), subject + "\n" + why + "\n" + T("Mail Labs tries again in two minutes."), System.Windows.Forms.ToolTipIcon.None));
        _ = Task.Run(Store.SortStoredBodies);
        Loaded += (_, _) => { WakeSnoozed(); CheckWatches(); };
    }

    // ---------- undo send ----------

    /// <summary>Called by a compose window that just queued its message.</summary>
    public void Queued(long id, Account a, MimeMessage m, Msg? original, MF flag, DateTime at)
    {
        undoId = id;
        undoMessage = (a, m, original, flag);
        UndoText.Text = at - DateTime.Now > TimeSpan.FromMinutes(1) ? T("Scheduled for {0}", at.ToString("ddd d MMM, t", CultureInfo.CurrentCulture)) : T("Sending…");
        ShowUndoBar();
        UpdateUndo();
    }

    /// <summary>Rises into place and fades in, as Cron Labs' capsules do (instant when Windows animations are off).</summary>
    void ShowUndoBar()
    {
        UndoBar.BeginAnimation(OpacityProperty, null);
        if (UndoBar.Visibility == Visibility.Visible) return;
        UndoBar.Visibility = Visibility.Visible;
        var ms = SystemParameters.ClientAreaAnimation ? 260 : 0;
        ((System.Windows.Media.TranslateTransform)UndoBar.RenderTransform).BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new System.Windows.Media.Animation.QuinticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
        UndoBar.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms / 2)));
    }

    void HideUndoBar()
    {
        if (UndoBar.Visibility != Visibility.Visible) return;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 180 : 0));
        fade.Completed += (_, _) => { if (UndoBar.Opacity == 0) UndoBar.Visibility = Visibility.Collapsed; };
        UndoBar.BeginAnimation(OpacityProperty, fade);
    }

    void UpdateUndo()
    {
        if (UndoBar.Visibility != Visibility.Visible) return;
        var o = Store.Outgoing(undoId);
        if (o is null)
        {
            // Sent (or failed and requeued under another id): say so briefly, then go.
            if (UndoButton.Visibility == Visibility.Visible) { UndoText.Text = T("Sent"); UndoButton.Visibility = Visibility.Collapsed; }
            else HideUndoBar();
            return;
        }
        UndoButton.Visibility = Visibility.Visible;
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
                Preview = o.Error.Length > 0 ? T("Not sent yet: {0}", o.Error) : T("Sends {0}", o.SendAt.ToString("dddd d MMMM, t", CultureInfo.CurrentCulture)),
                Flags = MF.Seen,
            };
        })],
        Snoozed => [.. Store.Snoozed().Select(x => { x.Msg.Preview = T("Back {0}", x.Until.ToString("ddd d MMM, t", CultureInfo.CurrentCulture)) + " · " + x.Msg.Preview; return x.Msg; })],
        Waiting => [.. Store.Watches().Select(w => (w, m: Store.MessageByMsgId(w.MsgId))).Where(x => x.m is not null).Select(x =>
        {
            x.m!.Preview = (x.w.Due <= DateTime.Now ? T("No reply yet") : T("Waiting until {0}", x.w.Due.ToString("ddd d MMM", CultureInfo.CurrentCulture))) + " · " + x.m.Preview;
            return x.m;
        })],
        ScreenerView => Screener.List(),
        _ => [],
    };

    static (bool Scheduled, bool Snoozed, bool Waiting) VirtualPresence() =>
        (Store.Scalar("SELECT count(*) FROM outbox") is long a && a > 0,
         Store.Scalar("SELECT count(*) FROM snooze") is long b && b > 0,
         Store.Scalar("SELECT count(*) FROM watch") is long c && c > 0);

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
            var item = new MenuItem { Header = $"{label}  ·  {when.ToString(when.Date == now.Date ? "t" : "ddd t", CultureInfo.CurrentCulture)}" };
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
        SyncStatus.Text = T("Back {0}", when.ToString(when.Date == DateTime.Today ? "t" : "ddd t", CultureInfo.CurrentCulture));
    }

    void WakeSnoozed()
    {
        var back = Store.WakeUp(DateTime.Now);
        if (back.Count == 0) return;
        Mailer.SetFlag(back, MF.Seen, false);   // back as new, so it is noticed
        foreach (var f in back.Select(m => m.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        tray?.ShowBalloonTip(6000, back.Count == 1 ? T("Back from snooze") : N(back.Count, "{0} message back from snooze", "{0} messages back from snooze"),
            string.Join("\n", back.Take(3).Select(m => $"{m.Sender}: {m.ShownSubject}")), System.Windows.Forms.ToolTipIcon.None);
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
            tray?.ShowBalloonTip(8000, T("No reply yet"), w.Subject + "\n" + T("to {0}", w.Recipients), System.Windows.Forms.ToolTipIcon.None);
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

    bool InboxLike => folder is not null && (folder.Role == "inbox" || folder.IsAccount || folder.Id == AllInboxes);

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

    void QuickArchive_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender).Where(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id).ToList();
        if (msgs.Count == 0) { SyncStatus.Text = T("This account has no Archive folder."); return; }
        Remove(msgs);
        Mailer.Archive(msgs);
    }

    void QuickDelete_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        if (msgs.Count == 0) return;
        if (msgs[0].OutboxId > 0) { foreach (var m in msgs) Outbox.Cancel(m.OutboxId); Remove(msgs); return; }
        if (msgs.Any(m => Store.Folder(m.Folder)?.Role is "trash" or "spam")) { Messages.SelectedItem = (sender as FrameworkElement)?.DataContext; Delete_Click(sender, e); return; }
        Remove(msgs);
        Mailer.Delete(msgs);
    }

    void QuickRead_Click(object sender, RoutedEventArgs e)
    {
        var msgs = RowOf(sender);
        Mailer.SetFlag(msgs, MF.Seen, msgs.Any(m => m.Unread));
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
        Store.SaveTask(t);   // the check box already flipped Done
        RefreshTasks();
    }

    void TaskOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TaskItem t) return;
        var r = Dialogs.EditTask(this, t);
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
        var t = new TaskItem { Title = m.ShownSubject, Notes = T("From {0}, {1:f}", m.Sender, m.Date.ToLocalTime()) };
        if (Dialogs.EditTask(this, t) is true) { Store.SaveTask(t); SyncStatus.Text = T("Task added."); }
    }

    void RemindTasks(DateTime now)
    {
        foreach (var t in Store.Tasks().Where(t => !t.Done && t.Due is { } d && d <= now.AddMinutes(1) && d > now.AddMinutes(-1)))
            if (reminded.Add("task" + t.Id + t.Due!.Value.Ticks))
                tray?.ShowBalloonTip(8000, T("Task due"), t.Title, System.Windows.Forms.ToolTipIcon.None);
    }
}
