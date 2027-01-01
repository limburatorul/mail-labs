using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

public sealed record AttachmentItem(string Label, MimeEntity Part)
{
    public string FileName => Files.Safe((Part as MimePart)?.FileName ?? (Part as MessagePart)?.Message?.Subject + ".eml" ?? "attachment");
}

public partial class MainWindow : Window
{
    readonly Settings s;
    readonly List<FolderNode> roots = [];
    FolderNode? folder;
    Msg? current;
    MimeMessage? currentMime;   // as shown: decrypted when it was encrypted (Save as and Source read the stored original)
    PgpStatus? currentPgp;
    Action? pgpAction;          // what the OpenPGP banner's button does
    bool remoteAllowed;
    Invites.Invite? invite;
    int listVersion;
    bool early;   // the inbox's list was asked for before the tree selected it
    readonly HashSet<long> dirty = [];
    readonly DispatcherTimer reloadTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    readonly ReadMarker readMarker = new();
    bool exiting;
    System.Windows.Forms.NotifyIcon? tray;
    System.Windows.Forms.ToolStripItem? installItem, installLine;
    string folderSignature = "";
    Point dragStart;

    const long AllInboxes = -1, AllUnread = -2, AllStarred = -3;
    const long FirstGroup = -20, LastGroup = -98;   // account groups: -20, -21… (searches start at -100)
    static bool IsGroup(long id) => id is <= FirstGroup and >= LastGroup;
    AccountGroup? GroupOf(long id) => IsGroup(id) && FirstGroup - id < s.AccountGroups.Count ? s.AccountGroups[(int)(FirstGroup - id)] : null;

    public MainWindow(Settings settings)
    {
        s = settings;
        InitializeComponent();
        // Back where it was closed, at the size it had, when that place is still on a screen.
        if (Settings.OnScreen(s.Window, [(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight)]))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top, Width, Height) = (s.Window![0], s.Window[1], Math.Max(MinWidth, s.Window[2]), Math.Max(MinHeight, s.Window[3]));
            if (s.Window[4] == 1) WindowState = WindowState.Maximized;
        }
        SideCol.Width = new GridLength(s.SidebarWidth);
        ListCol.Width = new GridLength(s.ListWidth);
        ApplyListLook();
        ((FrameworkElement)MailView.Parent).SizeChanged += MailView_SizeChanged;
        Bimi.Arrived += domain => Dispatcher.BeginInvoke(() => LogoArrived(domain));
        Store.Changed += id => Dispatcher.BeginInvoke(() => { lock (dirty) dirty.Add(id); reloadTimer.Stop(); reloadTimer.Start(); });
        reloadTimer.Tick += (_, _) => { reloadTimer.Stop(); ApplyChanges(); };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); Reload(); };
        Mailer.Status += (id, text, error, bar) => Dispatcher.BeginInvoke(() => ShowStatus(id, text, error, bar));
        Mailer.NewMail += (account, items) => Dispatcher.BeginInvoke(() => Notify(account, items));
        // The browser starts once the window is on screen, so the first message opens at once. A message slow to come
        // shows the skeleton: on the page once it is there (a web view hidden and shown again would show its old frame
        // first), on the backing beneath while the browser is still starting.
        ContentRendered += async (_, _) => await InitWeb();
        ReaderSkeleton.Appeared += () =>
        {
            if (pageWanted || Web.Visibility != Visibility.Visible || Web.CoreWebView2 is not { } w) return;
            skeletonPage = true;
            w.Navigate("https://mail.local/loading");
        };
        SetupTray();
        // Opened or closed by the user (nodes still being built aren't in the tree yet): kept for the next rebuild and start.
        FolderNode.Folded += n => { if (!All(roots).Contains(n)) return; s.Expanded[n.Key] = n.IsExpanded; s.Save(); };
        BuildFolders();
        InitPim();
        InitUpdates();
        // A second after the window was last moved or sized, its place is written down: Setup, a shutdown or a crash end the app without closing it.
        var placed = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        placed.Tick += (_, _) => { placed.Stop(); if (RememberWindow()) s.Save(); };
        void Moved(object? o, EventArgs e) { placed.Stop(); placed.Start(); }
        LocationChanged += Moved; SizeChanged += (o, e) => Moved(o, e); StateChanged += Moved;
        InitExtras();
        InitTools();
        // The first list is read while the window is being drawn, not after it shows: the tree's selection then finds it here.
        if ((folder = All(roots).FirstOrDefault(n => n.Role == "inbox")) is not null) { early = true; Reload(); }
        Loaded += (_, _) => Lock();
        if (s.Accounts.Count == 0) Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, FirstRun);   // at its first showing: started with --tray there is no window yet
    }

    void FirstRun()
    {
        ReaderEmptyText.Text = T("Add an account, or import your accounts from another mail app.");
        var d = new ImportWindow(s) { Owner = this };
        if (d.ShowDialog() != true) return;
        AfterAccountsChanged();
    }

    // ---------- folders ----------

    void Folder_Fold(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender || sender is not TreeViewItem { IsLoaded: true } item || item.Template.FindName("Kids", item) is not FrameworkElement kids) return;
        Motion.Fold(kids, item.IsExpanded);
    }

    internal void BuildFolders()
    {
        var rows = Store.Folders();
        var counts = Store.UnreadCounts();
        folderSignature = Signature(rows);
        (string AccountId, string Path, long Id)? keep = folder is null ? null : (folder.AccountId, folder.Path, folder.Id);
        roots.Clear();
        if (s.Accounts.Count > 1)
        {
            roots.Add(new FolderNode { Id = AllInboxes, Name = T("All inboxes"), Role = "inbox" });
            roots.Add(new FolderNode { Id = AllUnread, Name = T("Unread"), Role = "all" });
            roots.Add(new FolderNode { Id = AllStarred, Name = T("Starred"), Role = "flagged" });
        }
        for (int g = 0; g < Math.Min(s.AccountGroups.Count, (int)(FirstGroup - LastGroup) + 1); g++)
            roots.Add(new FolderNode { Id = FirstGroup - g, Name = s.AccountGroups[g].Name, Role = "group" });
        var (scheduled, snoozed, waiting, reminders) = VirtualPresence();
        if (scheduled) roots.Add(new FolderNode { Id = Scheduled, Name = T("Scheduled"), Role = "scheduled" });
        if (snoozed) roots.Add(new FolderNode { Id = Snoozed, Name = T("Snoozed"), Role = "snoozed" });
        if (waiting) roots.Add(new FolderNode { Id = Waiting, Name = T("Awaiting reply"), Role = "waiting" });
        if (reminders) roots.Add(new FolderNode { Id = Reminded, Name = T(Reminders.ViewName), Role = "reminders", Unread = Reminders.List().Count });
        AddToolNodes();
        roots.RemoveAll(n => s.HiddenViews.Contains(n.Role));   // Settings > Appearance > In the sidebar
        foreach (var a in s.Accounts)
        {
            var root = new FolderNode { AccountId = a.Id, Name = a.Title, Role = "account" };
            root.IsExpanded = s.Expanded.GetValueOrDefault(root.Key, true);
            (root.Status, root.StatusError, root.Bar) = Mailer.Said(a.Id);   // a sync under way keeps its line when the tree is rebuilt
            var delim = Store.Get("delim." + a.Id) ?? "/";
            var mine = rows.Where(r => r.Account == a.Id).OrderBy(r => r.Role switch { "inbox" => 0, "drafts" => 1, "sent" => 2, "archive" => 3, "" => 5, "spam" => 7, "trash" => 8, _ => 6 })
                .ThenBy(r => r.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
            var byPath = new Dictionary<string, FolderNode>();
            foreach (var r in mine.OrderBy(r => r.Path.Length))
            {
                var node = new FolderNode { Id = r.Id, AccountId = a.Id, Path = r.Path, Name = r.Title, Role = r.Role, Unread = counts.GetValueOrDefault(r.Id) };
                node.IsExpanded = s.Expanded.GetValueOrDefault(node.Key, false);
                byPath[r.Path] = node;
            }
            foreach (var r in mine)
            {
                var node = byPath[r.Path];
                if (s.HiddenFolders.Contains(node.Key)) continue;   // its subfolders hang on it, out of the tree too
                int cut = delim.Length > 0 ? r.Path.LastIndexOf(delim, StringComparison.Ordinal) : -1;
                if (cut > 0 && byPath.TryGetValue(r.Path[..cut], out var parent) && r.Role != "inbox") parent.Children.Add(node);
                else root.Children.Add(node);
            }
            root.Unread = root.Children.Where(c => c.Role == "inbox").Sum(c => c.Unread);
            roots.Add(root);
        }
        UpdateUnifiedCounts(counts);
        Folders.ItemsSource = null;
        Folders.ItemsSource = roots;
        var again = keep is null ? null : All(roots).FirstOrDefault(n => n.Id == keep.Value.Id && n.AccountId == keep.Value.AccountId && n.Path == keep.Value.Path);
        again ??= All(roots).FirstOrDefault(n => n.Key == s.StartFolder && s.StartFolder.Length > 0) ?? All(roots).FirstOrDefault(n => n.Role == "inbox");
        if (again is not null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SelectNode(again));
    }

    void UpdateUnifiedCounts(Dictionary<long, int> counts)
    {
        var inboxes = Store.Folders().Where(f => f.Role == "inbox").Select(f => f.Id).ToHashSet();
        foreach (var r in roots)
        {
            if (r.Id == AllInboxes) r.Unread = counts.Where(kv => inboxes.Contains(kv.Key)).Sum(kv => kv.Value);
            if (GroupOf(r.Id) is { } grp) r.Unread = counts.Where(kv => inboxes.Contains(kv.Key) && grp.Accounts.Contains(Store.Folder(kv.Key)?.Account ?? "")).Sum(kv => kv.Value);
            if (r.Id == AllUnread) r.Unread = counts.Where(kv => Store.Folder(kv.Key)?.Role is not ("spam" or "trash")).Sum(kv => kv.Value);
        }
    }

    static IEnumerable<FolderNode> All(IEnumerable<FolderNode> nodes) => nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));

    void SelectNode(FolderNode node)
    {
        if (Folders.ItemContainerGenerator.ContainerFromItem(node) is TreeViewItem tvi) { tvi.IsSelected = true; return; }
        foreach (var r in roots)   // nested: expand the way down
            if (All(r.Children).Contains(node) && Folders.ItemContainerGenerator.ContainerFromItem(r) is TreeViewItem parent)
            {
                parent.IsExpanded = true;
                parent.UpdateLayout();
                if (Find(parent, node) is { } c) c.IsSelected = true;
            }
    }

    static TreeViewItem? Find(ItemsControl parent, FolderNode node)
    {
        if (parent.ItemContainerGenerator.ContainerFromItem(node) is TreeViewItem t) return t;
        foreach (var item in parent.Items)
            if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem child && All([(FolderNode)item]).Contains(node))
            {
                child.IsExpanded = true;
                child.UpdateLayout();
                if (Find(child, node) is { } r) return r;
            }
        return null;
    }

    void ApplyChanges()
    {
        long[] ids;
        lock (dirty) { ids = [.. dirty]; dirty.Clear(); }
        if (ids.Contains(0)) RefreshFolders();
        var shown = ShownFolders();
        if (Search.Text.Length > 0 || shown.Count == 0 || ids.Any(shown.Contains)) Reload(keep: true);
    }

    void RefreshFolders()
    {
        var rows = Store.Folders();
        var sig = Signature(rows);
        if (sig != folderSignature) { BuildFolders(); return; }
        var counts = Store.UnreadCounts();
        foreach (var n in All(roots).Where(n => n.Id > 0)) n.Unread = counts.GetValueOrDefault(n.Id);
        foreach (var r in roots.Where(r => r.IsAccount)) r.Unread = r.Children.Where(c => c.Role == "inbox").Sum(c => c.Unread);
        UpdateUnifiedCounts(counts);
        RefreshToolCounts();
        if (roots.FirstOrDefault(r => r.Id == Reminded) is { } rem) rem.Unread = Reminders.List().Count;
        var total = roots.Where(r => r.IsAccount).Sum(r => r.Unread);
        if (tray is not null) tray.Text = total > 0 ? T("Mail Labs ({0} unread)", total) : "Mail Labs";
        Title = total > 0 ? $"Mail Labs ({total})" : "Mail Labs";
        TaskbarBadge(total);
    }

    string Signature(List<Store.FolderRow> rows) =>
        string.Join(",", rows.Select(r => r.Id + r.Name + r.Role)) + "|" + string.Join(",", s.Accounts.Select(a => a.Id + a.Title)) + "|" + VirtualPresence() + "|" + ToolSignature;

    void ShowStatus(string accountId, string text, bool error, double? bar)
    {
        if (roots.FirstOrDefault(r => r.IsAccount && r.AccountId == accountId) is { } root) { root.Status = text; root.StatusError = error; root.Bar = bar; }
        var busy = roots.Where(r => r.IsAccount && r.Status.Length > 0 && !r.StatusError).Select(r => r.Status).FirstOrDefault();
        SyncStatus.Text = busy ?? "";
    }

    List<long> ShownFolders()
    {
        if (folder is null) return [];
        var rows = Store.Folders();
        return folder.Id switch
        {
            AllInboxes => [.. rows.Where(r => r.Role == "inbox").Select(r => r.Id)],
            var v when v is AllUnread or AllStarred || Tags.IsView(v) => [.. rows.Where(r => r.Role is not ("spam" or "trash")).Select(r => r.Id)],
            0 => [.. rows.Where(r => r.Account == folder.AccountId && r.Role == "inbox").Select(r => r.Id)],
            var g when GroupOf(g) is { } grp => [.. rows.Where(r => r.Role == "inbox" && grp.Accounts.Contains(r.Account)).Select(r => r.Id)],
            ScreenerView or SendersView or AttachmentsView or Reminded => [],   // they span every folder: any change reloads them
            <= FirstSearch => SearchOf(folder)?.Folders() ?? [],
            _ => [folder.Id],
        };
    }

    /// <summary>A search looks in every folder of the account it was typed in (of the group's accounts); everywhere from a
    /// view that spans accounts, or with All accounts on.
    /// Trash and Spam only when the search starts there: a message just deleted from the results was found again in Trash,
    /// back in the list, and had to be deleted a second time.</summary>
    List<long> SearchFolders()
    {
        var accs = SearchAllAccounts.IsChecked == true ? null : SearchAccounts();
        return [.. Store.Folders().Where(r => (accs is null || accs.Contains(r.Account)) && (r.Role is not ("trash" or "spam") || r.Id == folder?.Id)).Select(r => r.Id)];
    }

    /// <summary>The accounts a search here stays in; null: the view spans them all.</summary>
    HashSet<string>? SearchAccounts() =>
        folder is null ? null
        : folder.AccountId.Length > 0 ? [folder.AccountId]
        : GroupOf(folder.Id) is { } g ? [.. g.Accounts]
        : null;

    void Folders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not FolderNode n) return;
        // The tree built again (a view came or went: Reminders, Snoozed…) selects the same folder anew: the list and the open message stay.
        bool same = folder is { } old && old.Id == n.Id && old.AccountId == n.AccountId && old.Path == n.Path;
        folder = n;
        ListTitle.Text = n.IsAccount ? n.Name + " · " + T("Inbox") : n.Name;
        GroupToggle.IsChecked = Grouped;
        UpdateSort();
        UpdateKinds();
        if (early) { early = false; if (same) return; }   // the start already reads this list (the constructor)
        Reload(keep: same);
    }

    // ---------- the list ----------

    Store.Quick Quick =>
        (QuickUnread.IsChecked == true || folder?.Id == AllUnread ? Store.Quick.Unread : 0) |
        (QuickFlagged.IsChecked == true || folder?.Id == AllStarred ? Store.Quick.Flagged : 0) |
        (QuickAttach.IsChecked == true ? Store.Quick.Attachments : 0);

    async void Reload(bool keep = false)
    {
        var version = ++listVersion;
        var search = Search.Text.Trim();
        if (ReloadTool(version, ref search)) return;   // Senders, Attachments (MainWindow.Tools.cs)
        if (!keep) ListLoading();
        List<Msg> list;
        if (search.Length == 0 && folder?.Id is Scheduled or Snoozed or Waiting or ScreenerView or Reminded)
        {
            var id = folder.Id;
            list = await Task.Run(() => VirtualList(id));
        }
        else
        {
            var folders = search.Length > 0 ? SearchFolders() : ShownFolders();
            if (search.Length == 0 && folders.Count == 0) { SetList([], null); return; }
            var k = kind;
            var saved = search.Length == 0 ? SearchOf(folder) : null;   // a saved search: its own text and quick filters, plus the chips
            var quick = Quick | (saved?.Quick ?? 0);
            var text = saved?.Query ?? (search.Length == 0 && Tags.IsView(folder?.Id) ? Tags.Query(folder!.Id) : search);
            bool conversations = Grouped;
            var sort = SortHere;   // a search keeps the order of the view it was typed in
            list = await Task.Run(() => conversations ? Group(Store.List(folders, text, quick, k, sort: sort, threads: true, words: false)) : Store.List(folders, text, quick, k, sort: sort, words: false));
            if (search.Length > 0 || saved is not null || folder?.Id is AllUnread or AllStarred || Tags.IsView(folder?.Id)) foreach (var m in list) m.ShowPlace = true;
        }
        if (version != listVersion) return;   // a newer reload started meanwhile
        ListCount.Text = list.Count > 0 ? list.Count.ToString("N0") : "";
        if (keep && Messages.ItemsSource is List<Msg> old)
        {
            // Same objects for the same messages: selection and scroll position stay where they were.
            var byId = old.ToDictionary(m => m.Id);
            for (int i = 0; i < list.Count; i++)
                if (byId.TryGetValue(list[i].Id, out var o))
                {
                    var n = list[i];
                    if (n.Members is { } mem) mem[mem.IndexOf(n)] = o;
                    o.Flags = n.Flags; o.Tags = n.Tags; o.Folder = n.Folder; o.Renew(n); o.Members = n.Members;
                    o.ShowPlace = n.ShowPlace; o.HasNote = n.HasNote; o.Muted = n.Muted; o.RemindAt = n.RemindAt;
                    o.Refresh();
                    list[i] = o;
                }
            if (list.Count == old.Count && list.SequenceEqual(old)) return;
        }
        if (!keep) Motion.Enter(Messages, dy: 6);   // another folder, a search: the rows come in; a sync's changes don't move them
        SetList(list, keep ? Messages.SelectedItem as Msg : null, reveal);
        reveal = false;
        SelectPending(list);
    }

    /// <summary><paramref name="reveal"/>: the rows moved (another order): the selected one is scrolled into view instead of keeping the scroll position.</summary>
    void SetList(List<Msg> list, Msg? select, bool reveal = false)
    {
        var sv = FindScroll(Messages);
        var offset = sv?.VerticalOffset ?? 0;
        var selected = Messages.SelectedItems.Cast<Msg>().ToList();
        Messages.SelectionChanged -= Messages_SelectionChanged;
        Messages.ItemsSource = list;
        foreach (var m in selected.Where(list.Contains)) Messages.SelectedItems.Add(m);
        if (select is not null && list.Contains(select) && !Messages.SelectedItems.Contains(select)) Messages.SelectedItem = select;
        Messages.SelectionChanged += Messages_SelectionChanged;
        if (sv is not null && select is not null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, reveal && list.Contains(select) ? () => Messages.ScrollIntoView(select) : () => sv.ScrollToVerticalOffset(offset));
        ListEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListSkeleton.Hide(Messages);
        if (Messages.SelectedItems.Count == 0 && current is not null && !list.Contains(current)) ShowNothing();
    }

    /// <summary>Something loads into an empty list (the first folder, a search, Senders): rows in the shape of mail meanwhile, after 150 ms.</summary>
    void ListLoading()
    {
        ItemsControl shown = toolView == SendersView ? SenderList : toolView == AttachmentsView ? AttachList : Messages;
        if (shown.Items.Count > 0) return;
        ListEmpty.Visibility = Visibility.Collapsed;
        ListSkeleton.Show();
    }

    static ScrollViewer? FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    /// <summary>Which folder the grouping choice belongs to: a folder, an account's inbox view, or a unified view.</summary>
    string FolderKey => folder is null ? "" : folder.Id > 0 ? $"{folder.AccountId}|{folder.Path}" : folder.Id < 0 ? $"all{folder.Id}" : $"account|{folder.AccountId}";
    bool Grouped => !s.FlatFolders.Contains(FolderKey);

    void Group_Click(object sender, RoutedEventArgs e)
    {
        if (GroupToggle.IsChecked == true) s.FlatFolders.Remove(FolderKey);
        else if (!s.FlatFolders.Contains(FolderKey)) s.FlatFolders.Add(FolderKey);
        s.Save();
        Reload(keep: true);   // the open message stays open; only its conversation bar comes or goes
        if (current is not null) Show(current);
    }

    // ---------- sorting ----------

    /// <summary>This folder's or view's order (kept per folder, as grouping is); newest first unless chosen.</summary>
    Store.Sort SortHere => s.Sorts.GetValueOrDefault(FolderKey);
    bool reveal;   // the next reload comes in another order: show the selected row where it went

    /// <summary>The sort button: accent while the order isn't newest first, the order in its tooltip. Scheduled, Snoozed,
    /// Awaiting reply, the Screener and Reminders keep their own order (by time), so it isn't there.</summary>
    void UpdateSort()
    {
        var sort = SortHere;
        if (sort != default) SortButton.SetResourceReference(ForegroundProperty, "AccentText");
        else SortButton.ClearValue(ForegroundProperty);
        SortButton.ToolTip = sort.ToString();
        System.Windows.Automation.AutomationProperties.SetName(SortButton, sort.ToString());
        SortButton.Visibility = folder?.Id is Scheduled or Snoozed or Waiting or ScreenerView or Reminded ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Apple Mail's "Sort by" menu: the keys, then the two directions in words that fit the key; checkmarks on the current ones.</summary>
    void Sort_Click(object sender, RoutedEventArgs e)
    {
        var sort = SortHere;
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = T("Sort by"), IsEnabled = false });
        foreach (var key in Enum.GetValues<Store.SortKey>()) Add(Store.Sort.Name(key), key == sort.Key, sort.Pick(key));
        menu.Items.Add(new Separator());
        bool natural = Store.Sort.Of(sort.Key).Ascending;
        Add(sort.Direction(natural), sort.Ascending == natural, sort with { Ascending = natural });
        Add(sort.Direction(!natural), sort.Ascending != natural, sort with { Ascending = !natural });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = T("Pinned messages stay on top"), IsEnabled = false });
        SortButton.ContextMenu = menu;
        OpenBelow(SortButton, menu);

        void Add(string header, bool on, Store.Sort pick)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = on };
            item.Click += (_, _) => SetSort(pick);
            menu.Items.Add(item);
        }
    }

    void SetSort(Store.Sort sort)
    {
        if (sort == default) s.Sorts.Remove(FolderKey);
        else s.Sorts[FolderKey] = sort;
        s.Save();
        UpdateSort();
        reveal = true;
        Reload(keep: true);   // same rows, new order: the selection stays, and in view
    }

    /// <summary>The messages behind the selected rows: a conversation row stands for all of its messages.</summary>
    List<Msg> Selected() => [.. Messages.SelectedItems.Cast<Msg>().SelectMany(m => m.Members ?? [m])];

    /// <summary>One row per conversation, at the place of its first message in the list (Store.List with threads: its newest, in the list's order).</summary>
    static List<Msg> Group(List<Msg> flat)
    {
        var rows = new List<Msg>();
        var byKey = new Dictionary<string, Msg>();
        foreach (var m in flat)
        {
            var key = m.Thread.Length > 0 ? m.Thread : m.MessageId.Length > 0 ? m.MessageId : "#" + m.Id;
            if (byKey.TryGetValue(key, out var row)) row.Members!.Add(m);
            else { m.Members = [m]; byKey[key] = m; rows.Add(m); }
        }
        foreach (var r in rows.Where(r => r.Members!.Count == 1)) r.Members = null;
        return rows;
    }

    /// <summary>After flags changed in place: the rows, and the reader's star and envelope.</summary>
    void RefreshRows()
    {
        foreach (var r in Messages.SelectedItems.Cast<Msg>()) r.Refresh();
        if (current is null) return;
        // A message picked in its conversation is another object than the one in the row, which is what changed.
        var open = Selected().Find(x => x.Id == current.Id) ?? current;
        StarButton.Content = open.Flagged ? "\uE735" : "\uE734";
        UpdateReadButton();
    }

    /// <summary>Takes messages out of the list, moves them as asked, and says where they went.</summary>
    async void Shift(List<Msg> msgs, Func<Task> how)
    {
        Remove(msgs);
        ShowMoved(await Mailer.Moved(msgs, how));
    }

    /// <summary>Takes messages out of the list at once (moved, deleted) and selects the one that comes next, like Thunderbird.</summary>
    void Remove(List<Msg> gone)
    {
        if (Messages.ItemsSource is not List<Msg> list || gone.Count == 0) return;
        var goneSet = gone.ToHashSet();
        var rows = list.Where(r => (r.Members ?? [r]).Any(goneSet.Contains)).ToList();
        int idx = rows.Select(m => list.IndexOf(m)).DefaultIfEmpty(0).Min();
        var rest = list.Except(rows).ToList();
        var next = rest.Count == 0 ? null : rest[Math.Min(idx, rest.Count - 1)];
        Messages.SelectionChanged -= Messages_SelectionChanged;
        Messages.SelectedItems.Clear();
        Messages.SelectionChanged += Messages_SelectionChanged;
        SetList(rest, next);
        if (next is not null)
        {
            Messages.SelectedItem = next;
            Messages.ScrollIntoView(next);
            // SetList has already selected it, quietly: the list then says nothing more, and the reader kept the message that was removed.
            if (current != next) Show(next);
        }
        else ShowNothing();
        ListCount.Text = rest.Count > 0 ? rest.Count.ToString("N0") : "";
    }

    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool inTool = folder?.Id is SendersView or AttachmentsView;   // there the box looks among senders or file names
        ListTitle.Text = Search.Text.Length > 0 && !inTool ? T("Search") : folder?.Name ?? "";
        SaveSearchButton.Visibility = Search.Text.Trim().Length > 0 && !inTool ? Visibility.Visible : Visibility.Collapsed;
        SearchAllAccounts.Visibility = Search.Text.Trim().Length > 0 && !inTool && s.Accounts.Count > 1 && SearchAccounts() is not null ? Visibility.Visible : Visibility.Collapsed;
        if (Search.Text.Length == 0) SearchAllAccounts.IsChecked = false;
        ClearSearchButton.Visibility = Search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;   // the next search starts in this account again
        searchTimer.Stop();
        searchTimer.Start();
    }

    void ClearSearch_Click(object sender, RoutedEventArgs e) { Search.Clear(); searchTimer.Stop(); Reload(); }   // nothing more is coming: no wait

    void Quick_Click(object sender, RoutedEventArgs e) => Reload();

    void Messages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var rows = Messages.SelectedItems.Cast<Msg>().ToList();
        if (rows.Count == 1) Show(rows[0]);
        else if (rows.Count > 1)
        {
            ShowNothing();
            ReaderEmptyText.Text = N(Selected().Count, "{0} message selected", "{0} messages selected");
        }
    }

    void ShowNothing()
    {
        current = null;
        currentMime = null;
        Reader.Visibility = Visibility.Collapsed;
        ReaderEmpty.Visibility = Visibility.Visible;
        ReaderEmptyText.Text = T("Select a message");
    }

    // ---------- the reader ----------

    async Task InitWeb()
    {
        var env = await WebEditor.Environment();
        await Web.EnsureCoreWebView2Async(env);
        var w = Web.CoreWebView2;
        w.Settings.IsScriptEnabled = false;   // mail never runs code
        w.Settings.AreDevToolsEnabled = false;
        w.Settings.AreHostObjectsAllowed = false;
        w.Settings.IsWebMessageEnabled = false;
        w.Settings.IsStatusBarEnabled = true;   // shows where a link really goes before you click it
        w.Settings.IsGeneralAutofillEnabled = false;
        w.Settings.IsPasswordAutosaveEnabled = false;
        // SmartScreen would look up every page's address, and mail.local is no site it knows: each message waited about
        // 2 s for that answer. The page only ever shows mail.local (links go to the browser, which checks them itself).
        w.Settings.IsReputationCheckingRequired = false;
        w.AddWebResourceRequestedFilter("https://mail.local/*", CoreWebView2WebResourceContext.All);
        w.WebResourceRequested += (_, e) => Serve(env, e);
        w.NavigationStarting += (_, e) =>
        {
            if (e.Uri.StartsWith("https://mail.local/", StringComparison.Ordinal)) return;
            e.Cancel = true;
            OpenLink(e.Uri);
        };
        w.NewWindowRequested += (_, e) => { e.Handled = true; OpenLink(e.Uri); };
        // The page asked for by Render is there: the web view shows (hidden until its first page, or while a slow one came).
        w.NavigationCompleted += (_, _) =>
        {
            if (!pageWanted) return;
            pageWanted = false;
            Web.Visibility = Visibility.Visible;
            ReaderSkeleton.Hide();
        };
        // WebView2's process died: the message is shown again, in a new control when this one is no longer valid.
        WebEditor.OnFailure(Web, async gone =>
        {
            if (gone) Web = await WebEditor.Restart(Web, fresh => { Web = fresh; return InitWeb(); });
            else Web.CoreWebView2.Reload();
        });
        if (current is not null && currentMime is not null) Render(current, currentMime);
        else w.Navigate("https://mail.local/blank");   // a first page while nobody looks, so the first message's is quick
        WebEditor.Warm(s.ReaderDark);   // and the first reply's editor
    }

    bool pageWanted;     // Render asked for a message's page and it hasn't come yet
    bool skeletonPage;   // the skeleton stands in the page's place: the message's page fades in over it

    void Serve(CoreWebView2Environment env, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        if (uri.AbsolutePath == "/blank") { e.Response = env.CreateWebResourceResponse(new MemoryStream(), 200, "OK", "Content-Type: text/html"); return; }
        if (uri.AbsolutePath == "/loading")
        {
            e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(Html.LoadingPage(T("Loading…")))), 200, "OK",
                $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {Html.LoadingCsp}");
            return;
        }
        if (currentMime is null) { e.Response = env.CreateWebResourceResponse(null, 404, "Not found", ""); return; }
        if (uri.AbsolutePath == "/view")
        {
            var html = translated is { } text ? Html.TextPage(text, [.. notices ?? [], (Safety.Level.Info, T("Translated by DeepL from {0}. More › Show original brings back the message.", DeepL.LanguageName(translatedFrom ?? "")))], skeletonPage || Motion.On)
                : Html.ReaderPage(currentMime, remoteAllowed, notices, skeletonPage || Motion.On);
            e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)), 200, "OK",
                $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {Html.Csp(remoteAllowed)}\r\nReferrer-Policy: no-referrer");
            return;
        }
        if (uri.AbsolutePath.StartsWith("/cid/", StringComparison.Ordinal))
        {
            var cid = Uri.UnescapeDataString(uri.AbsolutePath[5..]).Trim('<', '>');
            var part = currentMime.BodyParts.OfType<MimePart>().FirstOrDefault(p => p.ContentId?.Trim('<', '>') == cid);
            if (part?.Content is not null)
            {
                var ms = new MemoryStream();
                part.Content.DecodeTo(ms);
                ms.Position = 0;
                e.Response = env.CreateWebResourceResponse(ms, 200, "OK", $"Content-Type: {part.ContentType.MimeType}");
                return;
            }
        }
        e.Response = env.CreateWebResourceResponse(null, 404, "Not found", "");
    }

    bool Locked => LockScreen.Visibility == Visibility.Visible;
    void Lock()
    {
        if (s.LockPin.Length == 0) return;
        LockBox.Clear();
        LockWrong.Visibility = Visibility.Collapsed;
        LockScreen.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => LockBox.Focus());
    }
    void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (s.PinMatches(LockBox.Password)) { LockScreen.Visibility = Visibility.Collapsed; LockBox.Clear(); return; }
        LockBox.Clear();
        LockWrong.Visibility = Visibility.Visible;
    }
    void LockBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Unlock_Click(sender, e); }

    /// <summary>A link Mail Labs was started with: mailto: writes, webcal: subscribes to that calendar.</summary>
    public void OpenLinkArg(string link)
    {
        if (!link.StartsWith("webcal", StringComparison.OrdinalIgnoreCase)) { OpenMailto(link); return; }
        if (DavSync.FeedUrl(link) is not { } url) return;
        if (s.DavAccounts.Any(a => a.Feed && DavSync.FeedUrl(a.Url) == url)) { Dialogs.Tell(this, T("You're already subscribed to this calendar.")); return; }
        if (!Dialogs.Confirm(this, T("Subscribe to the calendar at {0}? Its events are shown read-only and kept up to date.", url.Host), T("Subscribe"))) return;
        s.DavAccounts.Add(new DavAccount { Feed = true, Url = link, Name = url.Host });
        s.Save();
        DavSync.Start(s);
        DavSync.SyncNow();
    }

    void QuickActions_Loaded(object sender, RoutedEventArgs e)
    {
        foreach (var b in ((Panel)sender).Children.OfType<FrameworkElement>())
            b.Visibility = s.HiddenQuickActions.Contains(b.Tag as string ?? "") ? Visibility.Collapsed : Visibility.Visible;
    }

    int badgeShown = -1;
    /// <summary>The unread count as a small badge on the taskbar button, like Outlook's.</summary>
    void TaskbarBadge(int total)
    {
        if (total == badgeShown) return;
        badgeShown = total;
        TaskbarItemInfo ??= new System.Windows.Shell.TaskbarItemInfo();
        if (total == 0) { TaskbarItemInfo.Overlay = null; TaskbarItemInfo.Description = "Mail Labs"; return; }
        string text = total > 99 ? "99+" : total.ToString(System.Globalization.CultureInfo.CurrentCulture);
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Red: the theme's accent (orange, light blue) was hard to read on the taskbar.
            dc.DrawEllipse(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0x1E, 0x18)), null, new Point(16, 16), 15, 15);
            var ft = new System.Windows.Media.FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new System.Windows.Media.Typeface(FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), text.Length > 2 ? 13 : text.Length > 1 ? 17 : 20,
                System.Windows.Media.Brushes.White, 1);
            dc.DrawText(ft, new Point(16 - ft.Width / 2, 16 - ft.Height / 2));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(32, 32, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        TaskbarItemInfo.Overlay = bmp;
        TaskbarItemInfo.Description = T("Mail Labs ({0} unread)", total);   // what a screen reader says for the badge
    }

    void OpenLink(string uri)
    {
        if (linksOff || current is not null && Store.Folder(current.Folder)?.Role == "spam") return;   // links in spam (and in a likely phish) stay dead
        if (uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) { OpenMailto(uri); return; }
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            Process.Start(new ProcessStartInfo(Html.CleanLink(u.AbsoluteUri)) { UseShellExecute = true });
    }

    async void Show(Msg m)
    {
        current = m;
        QuickReplyBar.Visibility = Visibility.Collapsed;
        quickReplies[quickFor] = QuickReplyBox.Text;
        quickFor = m.Id;
        QuickReplyBox.Text = quickReplies.GetValueOrDefault(m.Id, "");
        ReaderEmpty.Visibility = Visibility.Collapsed;
        Reader.Visibility = Visibility.Visible;
        pageWanted = skeletonPage = false;
        ReaderSkeleton.Show();   // seen only if the page takes longer than 150 ms
        RSubject.Text = m.ShownSubject;
        RFromName.Text = m.Sender;
        RFromAddr.Text = m.FromName.Length > 0 ? m.FromAddr : "";
        RInitials.Text = Html.Initials(m.Sender);
        RPhoto.Fill = (System.Windows.Media.Brush?)AvatarBrush.Instance.Convert(m.AvatarPhoto, typeof(object), null!, System.Globalization.CultureInfo.CurrentCulture);
        RTo.Text = T("To {0}", m.To) + (m.Cc.Length > 0 ? "   " + T("Cc {0}", m.Cc) : "");
        RDate.Text = m.Date.ToLocalTime().ToString("f");
        StarButton.Content = m.Flagged ? "" : "";
        var row = Store.Folder(m.Folder);
        bool inSpam = row?.Role == "spam";
        SpamBanner.Visibility = inSpam ? Visibility.Visible : Visibility.Collapsed;
        SpamButton.ToolTip = inSpam ? T("Not spam (Shift+J)") : T("Spam (J)");
        ArchiveButton.IsEnabled = row is not null && Store.FolderByRole(row.Account, "archive") is not null;
        RemoteBanner.Visibility = InviteBanner.Visibility = PgpBanner.Visibility = ReceiptBanner.Visibility = Visibility.Collapsed;
        currentPgp = null;
        Attachments.ItemsSource = null;
        ShowTools(m);   // Screener bar, note (MainWindow.Tools.cs)
        var unread = (m.Members ?? [m]).Where(x => !x.Flags.HasFlag(MF.Seen)).ToList();
        _ = readMarker.Opened(unread.Count == 0 ? MarkReadWhen.Never : s.MarkRead, () =>
        {
            if (current != m) return;
            Mailer.MarkRead(unread);
            m.Refresh();
            UpdateReadButton();
        });
        UpdateReadButton();
        UpdateRemindButton();

        if (Grouped)
        {
            var thread = await Task.Run(() => Store.ThreadOf(m));
            if (current != m) return;
            ShowConversation(thread, m);
        }
        else ConversationBox.Visibility = Visibility.Collapsed;

        MimeMessage? mime;
        if (m.OutboxId > 0)
        {
            if (Store.Outgoing(m.OutboxId) is { } o) Render(m, Html.Parse(o.Raw));
            else ReaderSkeleton.Hide();
            return;
        }
        try { mime = await Mailer.LoadBody(m); }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException or MailKit.CommandException or OperationCanceledException)
        { mime = null; }
        if (current != m) return;
        // The next few and the previous two, so moving through the list finds them here (after this one: it goes first).
        if (Messages.ItemsSource is List<Msg> list && list.IndexOf(m) is var at and >= 0)
            Mailer.Prefetch([.. list.Skip(at + 1).Take(3), .. list.Skip(Math.Max(0, at - 2)).Take(Math.Min(at, 2))]);
        if (mime is null)
        {
            currentMime = new MimeMessage { Body = new TextPart("plain") { Text = m.Preview + "\n\n" + T("(The full message couldn't be downloaded. It will be when the account is back online.)") } };
            Render(m, currentMime);
            return;
        }
        // Decrypted and its signature checked off the window's thread; a passphrase, when needed, is asked on it.
        var (shown, pgp) = await Task.Run(() => Pgp.Shared.Open(mime));
        if (current != m) return;
        currentPgp = pgp;
        QuickReplyBar.Visibility = !pgp.Encrypted && m.OutboxId == 0 && Store.Folder(m.Folder)?.Role is not ("drafts" or "sent") && AccountFor(m) is { Kind: not "local" }
            ? Visibility.Visible : Visibility.Collapsed;
        await CheckSafety(m, shown);
        if (current != m) return;
        ShowPgp(shown, pgp);
        Render(m, shown);
    }

    // ---------- OpenPGP in the reader ----------

    /// <summary>
    /// The message's OpenPGP state as a notice on the page, like the safety warnings: info when all is well, amber when
    /// something is wrong or the signer's key is missing, with the signer's fingerprint to compare. A passphrase not
    /// given gets the banner with Try again instead; an attached key, the banner with Import.
    /// </summary>
    void ShowPgp(MimeMessage shown, PgpStatus pgp)
    {
        pgpAction = null;
        PgpButton.Visibility = Visibility.Visible;
        if (pgp.Encryption is PgpEncryption.WrongPassphrase or PgpEncryption.NoPassphrase)
        {
            PgpBannerLook(warn: true, "\uE72E");
            PgpText.Text = pgp.Text;
            PgpButton.Content = T("Try again");
            pgpAction = () => { if (current is { } again) Show(again); };
        }
        else
        {
            if (pgp.Text.Length > 0)
            {
                var level = pgp.Problem || pgp.Signature == PgpSignature.UnknownKey ? Safety.Level.Warning : Safety.Level.Info;
                var fpr = pgp.SignerFingerprint.Length > 0 ? "  " + T("Fingerprint {0}", string.Join(" ", pgp.SignerFingerprint.Chunk(4).Select(c => new string(c)))) : "";
                notices = [.. notices ?? [], (level, pgp.Text + fpr)];
            }
            if (Pgp.HasAttachedKey(shown))
            {
                PgpBannerLook(warn: false, "\uE8D7");
                PgpText.Text = T("This message has an OpenPGP key attached.");
                PgpButton.Content = T("Import");
                pgpAction = async () =>
                {
                    var keys = await Task.Run(() => Pgp.Shared.ImportAttached(shown));
                    PgpText.Text = keys.Count > 0 ? T("Imported: {0}", string.Join(", ", keys.Select(k => k.Name))) : T("No OpenPGP key was found in this file.");
                    PgpButton.Visibility = Visibility.Collapsed;
                };
            }
        }
        PgpBanner.Visibility = pgpAction is null ? Visibility.Collapsed : Visibility.Visible;
    }

    void PgpBannerLook(bool warn, string icon)
    {
        PgpBanner.SetResourceReference(Border.BackgroundProperty, warn ? "AmberTint" : "AccentTint");
        PgpIcon.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Amber" : "AccentText");
        PgpIcon.Text = icon;
    }

    void PgpBanner_Click(object sender, RoutedEventArgs e) => pgpAction?.Invoke();

    void Render(Msg m, MimeMessage mime)
    {
        currentMime = mime;
        translated = null;
        bool inSpam = Store.Folder(m.Folder)?.Role == "spam";
        bool hasRemote = mime.HtmlBody is { } h && Html.HasRemote(h);
        remoteAllowed = !inSpam && hasRemote && Trusted(m.FromAddr);
        RemoteBanner.Visibility = hasRemote && !remoteAllowed && !inSpam ? Visibility.Visible : Visibility.Collapsed;
        TrustButton.Content = T("Always from {0}", m.FromAddr);
        var (web, mail, _) = Outbox.UnsubscribeOf(mime);
        UnsubButton.Content = T("Unsubscribe");
        UnsubButton.IsEnabled = true;
        UnsubButton.Visibility = (web ?? mail) is not null && !inSpam && m.OutboxId == 0 ? Visibility.Visible : Visibility.Collapsed;
        int trackers = mime.HtmlBody is { } body ? Html.Trackers(body) : 0;
        TrackerNote.Text = N(trackers, "Tracking pixel blocked", "{0} tracking pixels blocked");
        TrackerNote.Visibility = trackers > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Still encrypted (no key, no passphrase): its parts are the ciphertext, nothing to open.
        Attachments.ItemsSource = AttachmentIndex.Encrypted(mime) ? null : mime.Attachments.Where(a => !AttachmentIndex.CryptoPart(a)).Select(a => new AttachmentItem(Label(a), a)).ToList();

        ShowInvite(mime);
        ShowReceipt(m, mime);
        pageWanted = true;
        Web.CoreWebView2?.Navigate("https://mail.local/view?" + m.Id + (remoteAllowed ? "r" : ""));
    }

    // ---------- read receipts and delivery notices (Receipts.cs) ----------

    MailboxAddress? receiptTo;

    void ShowReceipt(Msg m, MimeMessage mime)
    {
        receiptTo = m.OutboxId == 0 ? Receipts.Asked(mime, m) : null;
        var report = receiptTo is null ? Receipts.Summary(mime) : null;
        ReceiptText.Text = receiptTo is not null ? T("{0} asks for a read receipt.", receiptTo.Address) : report ?? "";
        ReceiptIcon.Text = receiptTo is not null ? "\uE8BD" : "\uE73E";
        ReceiptButtons.Visibility = receiptTo is not null ? Visibility.Visible : Visibility.Collapsed;
        ReceiptBanner.Visibility = ReceiptText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void ReceiptSend_Click(object sender, RoutedEventArgs e)
    {
        if (current is not { } m || currentMime is not { } mime || receiptTo is not { } to) return;
        if (Store.Folder(m.Folder) is not { } f || s.Accounts.FirstOrDefault(a => a.Id == f.Account) is not { } a) return;
        Receipts.Answered(mime, m);
        ReceiptButtons.Visibility = Visibility.Collapsed;
        ReceiptText.Text = T("Sending…");
        var error = await Receipts.Send(a, mime, to);
        if (current == m) ReceiptText.Text = error is null ? T("Read receipt sent.") : T("The read receipt couldn't be sent: {0}", error);
    }

    void ReceiptSkip_Click(object sender, RoutedEventArgs e)
    {
        if (current is { } m && currentMime is { } mime) Receipts.Answered(mime, m);
        ReceiptBanner.Visibility = Visibility.Collapsed;
    }

    static string Label(MimeEntity a)
    {
        var name = (a as MimePart)?.FileName ?? (a as MessagePart)?.Message?.Subject ?? "attachment";
        long size = a is MimePart { Content: { } c } ? (c.Stream?.Length ?? 0) * 3 / 4 : 0;   // base64 on the wire, about 3/4 decoded
        return size > 0 ? $"{name}  ·  {Files.Size(size)}" : name;
    }

    bool Trusted(string addr) => s.TrustedSenders.Any(t => t.StartsWith('@') ? addr.EndsWith(t, StringComparison.OrdinalIgnoreCase) : addr.Equals(t, StringComparison.OrdinalIgnoreCase));

    void LoadRemote_Click(object sender, RoutedEventArgs e)
    {
        if (current is null || currentMime is null) return;
        remoteAllowed = true;
        RemoteBanner.Visibility = Visibility.Collapsed;
        Web.CoreWebView2?.Navigate("https://mail.local/view?" + current.Id + "r");
    }

    void TrustSender_Click(object sender, RoutedEventArgs e)
    {
        if (current is null) return;
        if (!Trusted(current.FromAddr)) { s.TrustedSenders.Add(current.FromAddr); s.Save(); }
        LoadRemote_Click(sender, e);
    }

    // ---------- the conversation above the message ----------

    bool conversationOpen;   // for this session: open once, stays open while reading on
    bool fillingConversation;

    /// <summary>A one-line bar ("12 messages in this conversation") that opens into a short scrolling list, so the message keeps the room.</summary>
    void ShowConversation(List<Msg> thread, Msg m)
    {
        if (thread.Count < 2) { ConversationBox.Visibility = Visibility.Collapsed; return; }
        fillingConversation = true;
        ConversationTitle.Text = N(thread.Count, "{0} message in this conversation", "{0} messages in this conversation");
        var position = thread.FindIndex(t => t.Id == m.Id) + 1;
        ConversationWhere.Text = position > 0 ? T("{0} of {1}", position, thread.Count) : "";
        Conversation.ItemsSource = thread;
        Conversation.SelectedItem = thread.FirstOrDefault(t => t.Id == m.Id);
        Conversation.Visibility = conversationOpen ? Visibility.Visible : Visibility.Collapsed;
        ConversationChevron.Text = conversationOpen ? "" : "";
        ConversationBox.Visibility = Visibility.Visible;
        if (conversationOpen && Conversation.SelectedItem is { } sel) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Conversation.ScrollIntoView(sel));
        fillingConversation = false;
    }

    void ConversationToggle_Click(object sender, RoutedEventArgs e)
    {
        conversationOpen = !conversationOpen;
        Conversation.Visibility = conversationOpen ? Visibility.Visible : Visibility.Collapsed;
        ConversationChevron.Text = conversationOpen ? "" : "";
        if (conversationOpen && Conversation.SelectedItem is { } sel) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Conversation.ScrollIntoView(sel));
    }

    void Conversation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (fillingConversation || Conversation.SelectedItem is not Msg m || m.Id == current?.Id) return;
        Show(m);
    }

    /// <summary>An invitation (Accept / Maybe / Decline), a calendar file (Add), a cancellation (Remove) or an answer (applied to our copy).</summary>
    void ShowInvite(MimeKit.MimeMessage mime)
    {
        invite = Invites.Read(mime);
        if (invite is null) return;
        if (Invites.ApplyReply(invite)) RefreshCalendar();
        var (text, buttons) = Invites.Describe(invite);
        if (text.Length == 0) return;
        InviteText.Text = text;
        InviteAccept.Visibility = InviteMaybe.Visibility = InviteDecline.Visibility = buttons == "answer" ? Visibility.Visible : Visibility.Collapsed;
        InviteAdd.Visibility = buttons is "add" or "remove" ? Visibility.Visible : Visibility.Collapsed;
        InviteAdd.Content = buttons == "remove" ? T("Remove from calendar") : T("Add to calendar");
        InviteBanner.Visibility = Visibility.Visible;
    }

    void AddInvite_Click(object sender, RoutedEventArgs e)
    {
        if (invite is null) return;
        if (invite.Method == "CANCEL") { Invites.Remove(invite); InviteText.Text = T("Removed from your calendar."); }
        else
        {
            invite.Event.Calendar = DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local";
            Store.SaveEvent(invite.Event);
            InviteText.Text = T("Added to your calendar.");
        }
        InviteAdd.Visibility = Visibility.Collapsed;
        RefreshCalendar();
    }

    async void InviteAnswer_Click(object sender, RoutedEventArgs e)
    {
        if (invite is null) return;
        var status = (string)((FrameworkElement)sender).Tag;
        InviteAccept.IsEnabled = InviteMaybe.IsEnabled = InviteDecline.IsEnabled = false;
        var error = await Invites.Answer(invite, status, DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local");
        InviteAccept.IsEnabled = InviteMaybe.IsEnabled = InviteDecline.IsEnabled = true;
        if (error is not null) { Dialogs.Tell(this, T("The answer couldn't be sent: {0}", error)); return; }
        InviteText.Text = Invites.Describe(invite).Text;
        RefreshCalendar();
    }

    // ---------- attachments ----------

    void Attachment_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is AttachmentItem a) OpenAttachment(a); }
    void AttachmentOpen_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } a) OpenAttachment(a); }
    void AttachmentSave_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } a) return;
        var d = new SaveFileDialog { FileName = a.FileName };
        if (d.ShowDialog(this) == true) Files.Save(a.Part, d.FileName);
    }
    void AttachmentSaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (Attachments.ItemsSource is not List<AttachmentItem> all) return;
        var d = new OpenFolderDialog { Title = T("Save all attachments to") };
        if (d.ShowDialog(this) != true) return;
        foreach (var a in all) Files.Save(a.Part, Files.Unique(Path.Combine(d.FolderName, a.FileName)));
    }

    static AttachmentItem? ItemOf(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement fe ? fe.Tag as AttachmentItem : null;

    void OpenAttachment(AttachmentItem a)
    {
        if (Safety.BeforeOpening(a.Part, a.FileName) is { } risk && !Dialogs.Confirm(this, risk.Text, T("Open anyway"), risk.Danger)) return;
        var dir = Path.Combine(Path.GetTempPath(), "Mail Labs", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, a.FileName);
        Files.Save(a.Part, file);
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    // ---------- actions ----------

    Account? AccountFor(Msg? m) => (m is null ? null : Mailer.AccountOf(m.Folder))
        ?? s.Accounts.FirstOrDefault(a => a.Id == folder?.AccountId) ?? s.Accounts.FirstOrDefault(a => a.Kind != "local") ?? s.Accounts.FirstOrDefault();

    void New_Click(object sender, RoutedEventArgs e) => Compose(ComposeMode.New);
    void Reply_Click(object sender, RoutedEventArgs e) => Compose(ComposeMode.Reply);
    void ReplyAll_Click(object sender, RoutedEventArgs e) => Compose(ComposeMode.ReplyAll);
    void Forward_Click(object sender, RoutedEventArgs e) => Compose(ComposeMode.Forward);

    /// <summary>Quick replies begun and not sent, by message: each is there again when its message is (until Mail Labs closes).</summary>
    readonly Dictionary<long, string> quickReplies = [];
    long quickFor;

    void QuickReply_Click(object sender, RoutedEventArgs e)
    {
        var text = QuickReplyBox.Text.Trim();
        if (text.Length == 0 || current is not { } m || currentMime is not { } om || AccountFor(m) is not { } acc) return;
        var me = Identity.ForReply(s.Accounts, acc, om);
        var reply = MailTools.QuickReply(me, om, text);
        var at = DateTime.Now.AddSeconds(s.UndoSeconds);
        Queued(Outbox.Queue(me.Account, reply, at, m, MF.Answered, 0), me.Account, reply, m, MF.Answered, at);
        QuickReplyBox.Clear();
    }

    void QuickReplyBox_TextChanged(object sender, TextChangedEventArgs e) => QuickReplyHint.Visibility = QuickReplyBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void QuickReplyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; QuickReply_Click(sender, e); }
    }

    async void Compose(ComposeMode mode, string? to = null)
    {
        var m = mode == ComposeMode.New ? null : current ?? Selected().FirstOrDefault();   // the message being read (one picked in its conversation, too), not the newest of its row
        if (mode != ComposeMode.New && m is null) return;
        var acc = AccountFor(m);
        if (acc is null) { Settings_Click(this, new RoutedEventArgs()); return; }
        MimeMessage? mime = m is null ? null : m == current && currentMime is not null ? currentMime : await Mailer.LoadBody(m);
        // An answer quotes what was read, so encrypted mail is decrypted first; and it starts encrypted.
        bool encrypted = m is not null && m == current && currentPgp?.Encrypted == true;
        if (mime is not null && m != current && mode != ComposeMode.New)
        {
            var (shown, pgp) = await Task.Run(() => Pgp.Shared.Open(mime));
            (mime, encrypted) = (shown, pgp.Encrypted);
        }
        if (m is not null && Store.Folder(m.Folder)?.Role == "drafts" && mode == ComposeMode.Reply) mode = ComposeMode.Draft;
        // Not owned (it may outlive or hide behind the main window), so it is placed over it by hand: same monitor.
        var w = new ComposeWindow(s, acc, mode, m, mime, to) { WindowStartupLocation = WindowStartupLocation.Manual, EncryptedOriginal = encrypted && mode != ComposeMode.Draft };
        var (l, t, ww, hh) = WindowState == WindowState.Maximized ? (RestoreBounds.Left, RestoreBounds.Top, RestoreBounds.Width, RestoreBounds.Height) : (Left, Top, ActualWidth, ActualHeight);
        w.Left = l + Math.Max(0, (ww - w.Width) / 2) + 24;
        w.Top = t + Math.Max(0, (hh - w.Height) / 2) + 24;
        w.Show();
    }

    void Messages_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (current is null || (e.OriginalSource as FrameworkElement)?.DataContext is not Msg) return;
        if (current.OutboxId > 0) EditScheduled(current);
        else if (Store.Folder(current.Folder)?.Role == "drafts") Compose(ComposeMode.Draft);
    }

    /// <summary>A scheduled message comes out of the queue and opens to be changed; sending puts it back.</summary>
    void EditScheduled(Msg m)
    {
        if (Store.Outgoing(m.OutboxId) is not { } o || s.Accounts.FirstOrDefault(a => a.Id == o.Account) is not { } acc) return;
        if (!Outbox.Cancel(o.Id)) return;
        Remove([m]);
        OpenAgain(acc, Html.Parse(o.Raw), o.Original > 0 ? Store.Message(o.Original) : null, o.OriginalFlag);
    }

    public void OpenMailto(string mailto)
    {
        var to = Uri.UnescapeDataString(mailto["mailto:".Length..].Split('?')[0]);
        Compose(ComposeMode.New, to);
    }

    /// <summary>What the read/unread toggle acts on: the selected rows' messages, else the one in the reader.</summary>
    List<Msg> ReadTargets() => Selected() is { Count: > 0 } sel ? sel : current is not null ? [current] : [];

    void ToggleRead_Click(object sender, RoutedEventArgs e)
    {
        readMarker.Cancel();   // marked by hand: a mark-read still waiting must not undo it
        var sel = ReadTargets();
        if (sel.Count > 0) Mailer.SetFlag(sel, MF.Seen, ReadMarker.MarksRead(sel));
        RefreshRows();
    }

    /// <summary>The reader's envelope button says what it will do: "Mark as unread" on a read message, "Mark as read" on an unread one.</summary>
    void UpdateReadButton()
    {
        bool read = ReadMarker.MarksRead(ReadTargets());
        ReadButton.Content = read ? "" : "";   // an open envelope: mark read; a closed one: mark unread
        ReadButton.ToolTip = read ? T("Mark as read (M)") : T("Mark as unread (M)");
        System.Windows.Automation.AutomationProperties.SetName(ReadButton, ReadMarker.Label(ReadTargets()));
    }

    void ToggleStar_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0 && current is not null) sel = [current];
        if (sel.Count == 0) return;
        Mailer.SetFlag(sel, MF.Flagged, sel.Any(m => !m.Flagged));
        RefreshRows();
    }

    void Archive_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected().Where(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id).ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.Archive(sel));
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        var queued = sel.Where(m => m.OutboxId > 0).ToList();
        if (queued.Count > 0)
        {
            foreach (var m in queued) Outbox.Cancel(m.OutboxId);
            Remove(queued);
            sel = sel.Except(queued).ToList();
            if (sel.Count == 0) return;
        }
        bool permanent = sel.Any(m => Store.Folder(m.Folder) is { } f && (f.Role is "trash" or "spam" || Store.FolderByRole(f.Account, "trash") is null));
        if (permanent && !Dialogs.Confirm(this, sel.Count == 1 ? T("Delete this message for good? It can't be undone.")
                : N(sel.Count, "Delete this {0} message for good? It can't be undone.", "Delete these {0} messages for good? It can't be undone."),
                T("Delete"), danger: true)) return;
        Shift(sel, () => { Mailer.Delete(sel); return Task.CompletedTask; });
    }

    void Spam_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected().Where(m => Store.Folder(m.Folder)?.Role != "spam").ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.MarkSpam(sel, true));
    }

    void NotSpam_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0 && current is not null) sel = [current];
        sel = sel.Where(m => Store.Folder(m.Folder)?.Role == "spam").ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.MarkSpam(sel, false));
    }

    void SpamToggle_Click(object sender, RoutedEventArgs e)
    {
        if (current is not null && Store.Folder(current.Folder)?.Role == "spam") NotSpam_Click(sender, e);
        else Spam_Click(sender, e);
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        OpenBelow(b, b.ContextMenu);
    }

    /// <summary>Opens below the button, right edges lined up, so it never runs off the window's right side.</summary>
    static void OpenBelow(FrameworkElement b, ContextMenu menu)
    {
        menu.PlacementTarget = b;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.Opened -= AlignRight;
        menu.Opened += AlignRight;
        menu.IsOpen = true;

        static void AlignRight(object? sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu m && m.PlacementTarget is FrameworkElement t) m.HorizontalOffset = t.ActualWidth - m.ActualWidth;
        }
    }

    void Messages_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) { e.Handled = true; return; }
        ReadMenu.Header = ReadMarker.Label(sel);
        // Unread, Starred and All inboxes mix accounts: each account's folders are offered, and each takes that account's messages.
        var accs = sel.Select(m => Store.Folder(m.Folder)?.Account).Distinct().ToList();
        MoveMenu.Items.Clear();
        foreach (var n in All(roots).Where(n => n.Id > 0 && accs.Contains(n.AccountId) && !(sel.Count == 1 && n.Id == sel[0].Folder)))
        {
            var path = n.Path.Length > 0 ? n.Path : n.Name;
            var item = new MenuItem { Header = accs.Count > 1 ? s.Accounts.FirstOrDefault(a => a.Id == n.AccountId)?.Title + " › " + path : path, Tag = n.Id };
            var acc = n.AccountId;
            item.Click += (_, _) => { var list = Selected().Where(m => Store.Folder(m.Folder)?.Account == acc && m.Folder != (long)item.Tag).ToList(); Shift(list, () => { Mailer.Move(list, (long)item.Tag); return Task.CompletedTask; }); };
            MoveMenu.Items.Add(item);
        }
        TagMenu.Items.Clear();
        foreach (var (key, name, color) in Tags.Standard)
        {
            var on = sel.All(m => m.TagList.Contains(key));
            var item = new MenuItem { Header = T(name), IsCheckable = true, IsChecked = on, Icon = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = (Brush)new BrushConverter().ConvertFromString(color)! } };
            item.Click += (_, _) => { Mailer.SetTag(Selected(), key, !on); RefreshRows(); if (Tags.IsView(folder?.Id)) Reload(keep: true); };
            TagMenu.Items.Add(item);
        }
        // A Gmail account's labels, ticked where every selected message carries one; one account at a time.
        LabelMenu.Items.Clear();
        var labels = accs.Count == 1 && accs[0] is { } gacc && Mailer.IsGmail(gacc) ? Mailer.GmailLabels(gacc) : [];
        LabelMenu.Visibility = labels.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var carried = sel.Select(Mailer.LabelsOf).ToList();
        foreach (var l in labels)
        {
            var on = carried.All(c => c.Contains(l.Id));
            var item = new MenuItem { Header = l.Path, IsCheckable = true, IsChecked = on };
            item.Click += (_, _) => Mailer.SetLabel(Selected(), l, !on);
            LabelMenu.Items.Add(item);
        }
        SnoozeMenu_Opening(SnoozeMenu, sel);
        FillRemindMenu(RemindMenu, sel);
        PinMenu.Header = sel.All(m => m.Pinned) ? T("Unpin") : T("Pin to top");
        EditScheduledMenu.Visibility = sel[0].OutboxId > 0 ? Visibility.Visible : Visibility.Collapsed;
        StopWaitingMenu.Visibility = folder?.Id == Waiting ? Visibility.Visible : Visibility.Collapsed;
        FillQuickSteps(QuickStepsMenu, Selected);
        UpdateToolMenu(Messages.SelectedItem as Msg, NoteMenu, MuteMenu, BlockMenu, BlockDomainMenu, Messages.SelectedItems.Count == 1);
    }

    void Pin_Click(object sender, RoutedEventArgs e) => TogglePin(Selected());
    void EditScheduled_Click(object sender, RoutedEventArgs e) { if (Selected().FirstOrDefault() is { OutboxId: > 0 } m) EditScheduled(m); }

    void StopWaiting_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        foreach (var m in sel) Store.Unwatch(m.MessageId);
        Remove(sel);
        RefreshFolders();
    }

    void SaveEml_Click(object sender, RoutedEventArgs e)
    {
        var m = current ?? Selected().FirstOrDefault();   // the message being read (one picked in its conversation, too), not the newest of its row
        if (m is null || Store.Body(m.Id) is not { } raw) return;
        var d = new SaveFileDialog { FileName = Files.Safe(m.ShownSubject) + ".eml", Filter = T("Email message") + "|*.eml" };
        if (d.ShowDialog(this) == true) File.WriteAllBytes(d.FileName, raw);
    }

    void Source_Click(object sender, RoutedEventArgs e)
    {
        if (current is null || Store.Body(current.Id) is not { } raw) return;
        Dialogs.ShowText(this, T("Message source"), Encoding.UTF8.GetString(raw));
    }

    string? translated, translatedFrom;   // the message's text in the user's language, while Translate shows it

    /// <summary>The message's text sent to DeepL with the user's key and shown in their language; pressed again, the message as it came.</summary>
    async void Translate_Click(object sender, RoutedEventArgs e)
    {
        if (current is not { } m || currentMime is not { } mime) return;
        if (translated is not null) { Render(m, mime); return; }
        Mouse.OverrideCursor = Cursors.Wait;
        var (text, from, error) = await DeepL.Translate(s.DeepLKey, Html.BodyText(mime), DeepL.Target(Code));
        Mouse.OverrideCursor = null;
        if (current != m) return;   // another message opened meanwhile
        if (error is not null) { Dialogs.Tell(this, error); return; }
        (translated, translatedFrom) = (text, from);
        pageWanted = true;
        Web.CoreWebView2?.Navigate("https://mail.local/view?" + m.Id + "t");
    }

    void Print_Click(object sender, RoutedEventArgs e) => Web.CoreWebView2?.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);

    void FilterLikeThis_Click(object sender, RoutedEventArgs e)
    {
        // Every selected message: one filter with each sender as a condition.
        var from = Selected() is { Count: > 0 } sel ? sel : current is null ? [] : [current];
        if (Filters.FromMessages(from, m => Mailer.AccountOf(m.Folder)?.Id) is not { } rule) return;
        var d = new SettingsWindow(s, newRule: rule) { Owner = this };
        d.ShowDialog();
        AfterAccountsChanged();
    }

    // ---------- folders: context menu, drag and drop ----------

    FolderNode? menuFolder;

    void StartFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.StartFolder = StartMenu.IsChecked ? menuFolder.Key : "";
        s.Save();
    }

    void PauseAccount_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null || s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is not { } a) return;
        a.Paused = PauseMenu.IsChecked;
        s.Save();
        Mailer.Restart(a);
        Mailer.Report(a, a.Paused ? T("Paused") : "");
    }

    int HiddenIn(string account) => s.HiddenFolders.Count(k => k.StartsWith(account + "|", StringComparison.Ordinal));

    void HideFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.HiddenFolders.Add(menuFolder.Key);
        s.Save();
        BuildFolders();
    }

    void ShowHidden_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.HiddenFolders.RemoveAll(k => k.StartsWith(menuFolder.AccountId + "|", StringComparison.Ordinal));
        s.Save();
        BuildFolders();
    }

    async void ServerFilters_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null || s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is not { } a) return;
        bool on = ServerFiltersMenu.IsChecked;
        s.ServerFilters.Remove(a.Id);
        if (on) s.ServerFilters.Add(a.Id);
        var why = await Sieve.Update(s, a);
        if (why is not null) { s.ServerFilters.Remove(a.Id); if (!on) s.ServerFilters.Add(a.Id); }
        s.Save();
        Dialogs.Tell(this, why ?? (on ? T("{0}'s filters now run on its server too.", a.Email) : T("{0}'s filters run on this computer only.", a.Email)));
    }

    /// <summary>After Settings: filters changed there go to the servers that run them too.</summary>
    async void SendServerFilters()
    {
        foreach (var a in s.Accounts.Where(a => Sieve.Stale(s, a)).ToList())
            if (await Sieve.Update(s, a) is { } why) SyncStatus.Text = why;
    }

    void NotifyFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null || Store.Folder(menuFolder.Id) is not { } f) return;
        MailTools.SetNotifies(f, NotifyMenu.IsChecked);
        s.Save();
    }

    void Folders_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var tvi = Ancestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        menuFolder = tvi?.DataContext as FolderNode;
        bool saved = SearchOf(menuFolder) is not null;   // a saved search: mark read, rename, delete
        if (menuFolder is null || menuFolder.Id <= 0 && !saved && !menuFolder.IsAccount) { e.Handled = true; return; }
        if (menuFolder.IsAccount)   // an account: only a new folder at its top
        {
            foreach (var i in Folders.ContextMenu.Items.OfType<UIElement>()) i.Visibility = i == NewFolderMenu || i == PauseMenu && s.Accounts.Any(a => a.Id == menuFolder.AccountId && a.Kind != "local")
                || i == ServerFiltersMenu && s.Accounts.Any(a => a.Id == menuFolder.AccountId && Sieve.Possible(a))
                || i == ShowHiddenMenu && HiddenIn(menuFolder.AccountId) > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowHiddenMenu.Header = N(HiddenIn(menuFolder.AccountId), "Show {0} hidden folder", "Show {0} hidden folders");
            ServerFiltersMenu.IsChecked = s.ServerFilters.Contains(menuFolder.AccountId);
            PauseMenu.IsChecked = s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId)?.Paused == true;
            if (s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is { } acc)
            {
                AccountColorMenu.Visibility = Visibility.Visible;
                AccountColorMenu.Items.Clear();
                foreach (var c in ContactLabels.Palette.Prepend(""))
                {
                    var item = new MenuItem { Header = c.Length == 0 ? T("None") : "", IsCheckable = true, IsChecked = acc.Color == c,
                        Icon = c.Length == 0 ? null : new System.Windows.Shapes.Ellipse { Width = 12, Height = 12, Fill = (Brush)new BrushConverter().ConvertFromString(c)! } };
                    item.Click += (_, _) => { acc.Color = c; s.Save(); foreach (var r in (Messages.ItemsSource as IEnumerable<Msg>) ?? []) { r.Color = ColorRule.Of(r); r.Refresh(); } };
                    AccountColorMenu.Items.Add(item);
                }
            }
            return;
        }
        PauseMenu.Visibility = AccountColorMenu.Visibility = ServerFiltersMenu.Visibility = ShowHiddenMenu.Visibility = Visibility.Collapsed;
        HideFolderMenu.Visibility = !saved && menuFolder.Id > 0 && menuFolder.Role == "" ? Visibility.Visible : Visibility.Collapsed;
        StartMenu.Visibility = Visibility.Visible;
        StartMenu.IsChecked = s.StartFolder == menuFolder.Key;
        MarkReadMenu.Visibility = Visibility.Visible;
        NewFolderMenu.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        RunFiltersMenu.Visibility = ImportMenu.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        NotifyMenu.Visibility = !saved && Store.Folder(menuFolder.Id) is { Role: not ("trash" or "spam" or "sent" or "drafts") } ? Visibility.Visible : Visibility.Collapsed;
        NotifyMenu.IsChecked = Store.Folder(menuFolder.Id) is { } nf && MailTools.Notifies(nf);
        RenameSearchMenu.Visibility = DeleteSearchMenu.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        bool mine = !saved && Mailer.CanDeleteFolder(Store.Folder(menuFolder.Id));   // a folder of the user's own making
        DeleteFolderMenu.Visibility = RenameFolderMenu.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        EmptySeparator.Visibility = saved || mine || menuFolder.Role is "trash" or "spam" ? Visibility.Visible : Visibility.Collapsed;
        EmptyMenu.Visibility = menuFolder.Role is "trash" or "spam" ? Visibility.Visible : Visibility.Collapsed;
        EmptyMenu.Header = T("Empty {0}", menuFolder.Name);
    }

    static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    async void MarkFolderRead_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        var id = menuFolder.Id;
        var ss = SearchOf(menuFolder);
        // A saved search: what it finds (never every folder, which an empty folder list would mean).
        var list = await Task.Run(() => ss is null ? Store.List([id], "", Store.Quick.Unread)
            : ss.Folders() is { Count: > 0 } fs ? Store.List(fs, ss.Query, ss.Quick | Store.Quick.Unread) : []);
        Mailer.SetFlag(list, MF.Seen, true);
        Reload(keep: true);
    }

    async void DeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } gone) return;
        if (!Dialogs.Confirm(this, T("Delete the folder {0}, with the mail in it? It is deleted on the server too, and can't be undone.", gone.Name), T("Delete"), danger: true)) return;
        if (await Mailer.DeleteFolder(gone.Id) is { } error) Dialogs.Tell(this, error);
    }

    async void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } f) return;
        if (Dialogs.Input(this, T("Rename…").TrimEnd('…'), T("Folder name"), f.Name) is not { } name) return;
        if (await Mailer.RenameFolder(f.Id, name) is { } error) Dialogs.Tell(this, error);
    }

    async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } at || s.Accounts.FirstOrDefault(a => a.Id == at.AccountId) is not { } account) return;
        if (Dialogs.Input(this, T("New folder…").TrimEnd('…'), T("Folder name")) is not { } name) return;
        if ((await Mailer.CreateFolder(account, at.IsAccount ? null : at.Path, name)).Error is { } error) Dialogs.Tell(this, error);
    }

    async void RunFilters_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        int n = await Mailer.RunFilters(menuFolder.Id, s.Rules);
        SyncStatus.Text = n == 0 ? T("No filter matched.") : N(n, "Filters applied to {0} message.", "Filters applied to {0} messages.");
    }

    void ImportIntoFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        var d = new OpenFileDialog { Multiselect = true, Filter = T("Mail files") + "|*.eml;*.mbox;*.mbx|" + T("All files") + "|*.*" };
        if (d.ShowDialog(this) == true) ImportFiles(d.FileNames, menuFolder.Id);
    }

    async void ImportFiles(string[] files, long folderId)
    {
        if (Store.Folder(folderId) is not { } row || s.Accounts.FirstOrDefault(a => a.Id == row.Account) is not { } acc) return;
        if (acc.Kind == "imap")
        {
            Dialogs.Tell(this, T("Mail is imported into local folders (a Local Folders account or a POP account). Drag messages to a server folder afterwards."));
            return;
        }
        int n = await Task.Run(() =>
        {
            int c = Import.Eml(files.Where(f => f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)), folderId);
            foreach (var f in files.Where(f => !f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))) c += Import.Mbox(f, acc, row.Path);
            return c;
        });
        SyncStatus.Text = N(n, "{0:N0} message imported.", "{0:N0} messages imported.");
    }

    async void EmptyFolder_Click(object sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        if (!Dialogs.Confirm(this, T("Delete everything in {0} for good? It can't be undone.", menuFolder.Name), T("Empty"), danger: true)) return;
        var id = menuFolder.Id;
        var list = await Task.Run(() => Store.List([id], "", Store.Quick.None));
        Mailer.Delete(list, permanent: true);
    }

    void Messages_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => dragStart = e.GetPosition(null);

    void Messages_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(null) - dragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance * 2 && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        if (Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject) is null) return;
        var sel = Selected();
        if (sel.Count == 0) return;
        DragDrop.DoDragDrop(Messages, new DataObject("MailLabs.Msgs", sel), DragDropEffects.Move);
    }

    void Folder_DragOver(object sender, DragEventArgs e)
    {
        var node = (sender as TreeViewItem)?.DataContext as FolderNode;
        e.Effects = node is { Id: > 0 } && e.Data.GetData("MailLabs.Msgs") is List<Msg> ms && ms.Any(m => Store.Folder(m.Folder)?.Account == node.AccountId)
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void Folder_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if ((sender as TreeViewItem)?.DataContext is not FolderNode { Id: > 0 } node || e.Data.GetData("MailLabs.Msgs") is not List<Msg> ms) return;
        var list = ms.Where(m => m.Folder != node.Id && Store.Folder(m.Folder)?.Account == node.AccountId).ToList();   // another account's messages stay
        Shift(list, () => { Mailer.Move(list, node.Id); return Task.CompletedTask; });
    }

    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        await Task.Run(() =>
        {
            foreach (var f in files.Where(f => f.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))) foreach (var ev in Pim.ReadIcs(File.ReadAllText(f))) Store.SaveEvent(ev);
            foreach (var f in files.Where(f => f.EndsWith(".vcf", StringComparison.OrdinalIgnoreCase))) foreach (var c in Pim.ReadVcf(File.ReadAllText(f))) Store.SaveContact(c);
        });
        RefreshCalendar();
        RefreshContacts();
        var mail = files.Where(f => f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (mail.Length > 0 && folder is { Id: > 0 }) ImportFiles(mail, folder.Id);
    }

    // ---------- window, keys, tray ----------

    void Rail_Checked(object sender, RoutedEventArgs e)
    {
        if (MailView is null) return;
        MailView.Visibility = RailMail.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ContactsView.Visibility = RailContacts.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CalendarView.Visibility = RailCalendar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TasksView.Visibility = RailTasks.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var v in new FrameworkElement[] { MailView, ContactsView, CalendarView, TasksView })
            if (v.Visibility == Visibility.Visible) Motion.Enter(v, dy: v == MailView ? 0 : 12);   // the reader is a window of its own, which can't slide with it
        if (RailTasks.IsChecked == true) RefreshTasks();
        if (RailContacts.IsChecked == true) RefreshContacts();
        if (RailCalendar.IsChecked == true) RefreshCalendar();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Locked) return;   // no shortcuts behind the lock
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.N: Compose(ComposeMode.New); break;
                case Key.R when shift: Compose(ComposeMode.ReplyAll); break;
                case Key.R: Compose(ComposeMode.Reply); break;
                case Key.L: Compose(ComposeMode.Forward); break;
                case Key.K or Key.F or Key.E: RailMail.IsChecked = true; Search.Focus(); Search.SelectAll(); break;
                case >= Key.D1 and <= Key.D9 when shift: RunQuickStepAt(e.Key - Key.D1); break;   // Quick Steps 1 to 9
                case Key.D1: RailMail.IsChecked = true; break;
                case Key.D2: RailContacts.IsChecked = true; break;
                case Key.D3: RailCalendar.IsChecked = true; break;
                case Key.D4: RailTasks.IsChecked = true; break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5) { Mailer.SyncNow(); e.Handled = true; return; }
        if (e.Key == Key.Escape && Search.IsKeyboardFocusWithin) { Search.Text = ""; Messages.Focus(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBox || MailView.Visibility != Visibility.Visible) return;
        switch (e.Key)
        {
            case Key.Delete: Delete_Click(this, e); break;
            case Key.M: ToggleRead_Click(this, e); break;
            case Key.S: ToggleStar_Click(this, e); break;
            case Key.J when shift: NotSpam_Click(this, e); break;
            case Key.J: Spam_Click(this, e); break;
            case Key.A: Archive_Click(this, e); break;
            case Key.P: Pin_Click(this, e); break;
            case Key.Enter when current is { OutboxId: > 0 }: EditScheduled(current); break;
            case Key.Enter when current is not null: Compose(Store.Folder(current.Folder)?.Role == "drafts" ? ComposeMode.Draft : ComposeMode.Reply); break;
            default: return;
        }
        e.Handled = true;
    }

    // A company's logo came (Bimi): the rows from that domain, and the reader's sender, show it.
    void LogoArrived(string domain)
    {
        bool From(Msg m) => m.FromAddr.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase);
        foreach (var m in Messages.Items.OfType<Msg>()) if (From(m)) m.Refresh();
        if (current is { } c && From(c))
            RPhoto.Fill = (System.Windows.Media.Brush?)AvatarBrush.Instance.Convert(c.AvatarPhoto, typeof(object), null!, System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>Density and avatars (Settings, Appearance): the list's own copies of the resources its rows read.</summary>
    public void ApplyListLook()
    {
        var r = Messages.Resources;
        r["RowPadding"] = s.ListDensity switch { Density.Compact => new Thickness(12, 5, 12, 5), Density.Spacious => new Thickness(12, 13, 12, 13), _ => new Thickness(12, 9, 12, 9) };
        r["PreviewVis"] = s.ListDensity == Density.Compact ? Visibility.Collapsed : Visibility.Visible;
        r["PreviewWrap"] = s.ListDensity == Density.Spacious ? TextWrapping.Wrap : TextWrapping.NoWrap;
        r["AvatarVis"] = s.ShowAvatars ? Visibility.Visible : Visibility.Collapsed;
        static ScaleTransform Scale(int percent) { var t = new ScaleTransform(percent / 100.0, percent / 100.0); t.Freeze(); return t; }
        Resources["FolderScale"] = Scale(s.FolderZoom);
        r["ListScale"] = Scale(s.ListZoom);
        ShowReaderDark();
        if (Html.Zoom != s.ReaderZoom || Html.Dark != s.ReaderDark)
        {
            Html.Zoom = s.ReaderZoom;
            Html.Dark = s.ReaderDark;
            if (IsLoaded && current is not null && currentMime is not null) Render(current, currentMime);
        }
        if (bimiShown != (s.BimiLogos, s.SiteIcons)) { bimiShown = (s.BimiLogos, s.SiteIcons); Bimi.Forget(); if (IsLoaded) Reload(keep: true); }   // the rows learn which mail is verified
    }

    (bool, bool) bimiShown;

    void ReaderDark_Click(object sender, RoutedEventArgs e)
    {
        s.ReaderDark = !s.ReaderDark;
        s.Save();
        ApplyListLook();
    }

    /// <summary>The button says what a press does: a moon for a dark background, a sun for a light one.</summary>
    void ShowReaderDark()
    {
        var tip = s.ReaderDark ? T("Light background") : T("Dark background");
        ReaderDarkButton.Content = s.ReaderDark ? "" : "";
        ReaderDarkButton.ToolTip = tip;
        // The backing shows in the sliver between its corners and the page's: it takes the page's colour, else a light rim on a dark page.
        var bg = s.ReaderDark ? Color.FromRgb(0x13, 0x13, 0x13) : Colors.White;   // #ececec under Html's invert
        ReaderBacking.Background = new SolidColorBrush(bg);
        Web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(bg.R, bg.G, bg.B);
        System.Windows.Automation.AutomationProperties.SetName(ReaderDarkButton, tip);
    }

    // A narrow window takes the room from the list, then the sidebar, so the reader keeps its 360 px instead of running past
    // the window's edge. The widths the user chose (Settings) come back when the window grows again.
    // The room comes from the parent: a grid whose columns want more than it has reports the size it wanted, not the one shown.
    void MailView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var room = ((FrameworkElement)MailView.Parent).ActualWidth - 68 - MailView.Margin.Right;
        double over = s.SidebarWidth + s.ListWidth + 24 + 360 - room;
        double list = Math.Max(ListCol.MinWidth, s.ListWidth - Math.Max(0, over));
        over -= s.ListWidth - list;
        double side = Math.Max(SideCol.MinWidth, s.SidebarWidth - Math.Max(0, over));
        ListCol.Width = new GridLength(list);
        SideCol.Width = new GridLength(side);
    }

    void Splitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        s.SidebarWidth = SideCol.ActualWidth;
        s.ListWidth = ListCol.ActualWidth;
        s.Save();
    }

    void SetupTray()
    {
        using var icon = Application.GetResourceStream(new Uri("pack://application:,,,/maillabs.ico")).Stream;
        tray = new System.Windows.Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon), Text = "Mail Labs", Visible = true };
        var menu = TrayMenu.Create();
        menu.Items.Add(T("Open Mail Labs"), null, (_, _) => ShowFromTray());
        menu.Items.Add(T("New message"), null, (_, _) => { ShowFromTray(); Compose(ComposeMode.New); });
        menu.Items.Add(T("Check mail"), null, (_, _) => Mailer.SyncNow());
        installLine = new System.Windows.Forms.ToolStripSeparator();
        installItem = new System.Windows.Forms.ToolStripMenuItem("", null, (_, _) => InstallWaiting());
        menu.Items.Add(installLine);
        menu.Items.Add(installItem);
        menu.Items.Add("-");
        menu.Items.Add(T("Exit"), null, (_, _) => Exit());
        ShowWaiting();
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowFromTray(); };
    }

    /// <summary>
    /// The app's own notification; a click on it opens the message, when it is about one. <paramref name="stay"/>: what must
    /// not be missed; <paramref name="about"/>: a newer one about the same takes its place.
    /// </summary>
    void Balloon(string title, string text, long? message = null, bool stay = false, string? about = null) => Notice.Post(new NoticeContent(title, text, () =>
    {
        ShowFromTray();
        if (message is { } id) GoToMessage(id);
    }, Glyph: "\uE715", Stay: stay, Key: about));

    void Notify(string account, List<Msg> items)
    {
        var title = items.Count == 1 ? T("New mail · {0}", account) : N(items.Count, "{0} new message", "{0} new messages") + " · " + account;
        // Windows says a full-screen game, a presentation or Focus is on: a notice that waits for later.
        if (!Notice.CanInterrupt())
        {
            if (tray is null) return;
            var text = items.Count == 1 ? $"{items[0].Sender}\n{items[0].ShownSubject}" : string.Join("\n", items.Take(3).Select(i => $"{i.Sender}: {i.ShownSubject}")) + (items.Count > 3 ? "\n" + T("…and {0} more", items.Count - 3) : "");
            Balloon(title, text, items[0].Id);
            return;
        }
        Dialogs.NewMail(title, items, m => { ShowFromTray(); GoToMessage(m.Id); });
    }

    public void ShowFromTray()
    {
        if (!IsVisible) Lock();   // back from the tray: the PIN again
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// Notes where the window is, for the next start; true when that changed. Called when it closes, a second after it
    /// was moved or sized, and before an update.
    /// </summary>
    internal bool RememberWindow()
    {
        if (!IsLoaded || WindowState == WindowState.Minimized && RestoreBounds.IsEmpty) return false;
        // Maximized or minimized, the place to remember is the one it goes back to.
        var at = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (at.IsEmpty) return false;
        double[] now = [at.Left, at.Top, at.Width, at.Height, WindowState == WindowState.Maximized ? 1 : s.Window is { Length: 5 } && WindowState == WindowState.Minimized ? s.Window[4] : 0];
        if (s.Window is not null && s.Window.SequenceEqual(now)) return false;
        s.Window = now;
        return true;
    }

    internal void Exit()
    {
        exiting = true;
        Notice.CloseAll();
        Close();
    }

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        RememberWindow();
        s.Save();
        if (s.CloseToTray && !exiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (tray is not null) { tray.Visible = false; tray.Dispose(); }
        Application.Current.Shutdown();
    }

    // ---------- settings and import ----------

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        new SettingsWindow(s) { Owner = this }.ShowDialog();
        AfterAccountsChanged();
        if (CalendarView.IsVisible) RefreshCalendar();   // a calendar's colour may have changed
    }

    void CheckMail_Click(object sender, RoutedEventArgs e) => Mailer.SyncNow();   // as F5

    void Import_Click(object sender, RoutedEventArgs e)
    {
        if (new ImportWindow(s) { Owner = this }.ShowDialog() == true) AfterAccountsChanged();
        RefreshContacts();
        RefreshCalendar();
    }

    void AfterAccountsChanged()
    {
        s.Save();
        SendServerFilters();
        FillAccountPicker();
        BuildFolders();
        Reload();
    }
}
