using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// The main window on Linux: the same mail view as on Windows (MainWindow.xaml.cs there), drawn with Avalonia.
/// The logic lives in MailLabs.Core; this file is the folders, the list, the reader and the actions on messages.
/// </summary>
public partial class MainWindow : Window
{
    readonly Settings s;
    readonly List<FolderNode> roots = [];
    FolderNode? folder;
    Msg? current;
    MimeMessage? currentMime;
    bool remoteAllowed, linksOff;
    List<(Safety.Level Level, string Text)>? notices;
    PgpStatus pgp = PgpStatus.Plain;
    long pendingSelect;
    string searched = "";
    Invites.Invite? invite;
    int listVersion;
    readonly HashSet<long> dirty = [];
    readonly DispatcherTimer reloadTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    readonly ReadMarker readMarker = new();
    string folderSignature = "";
    public bool Quitting { get; set; }
    bool ending;

    const long AllInboxes = -1, AllUnread = -2, AllStarred = -3, Scheduled = -4, Snoozed = -5, Waiting = -6, Reminded = -10;
    // The mail tools (MainWindow.Tools.cs): saved search i is SearchBase - i.
    const long FirstGroup = -20, LastGroup = -98;   // account groups: -20, -21… (searches start at -100)
    static bool IsGroup(long id) => id is <= FirstGroup and >= LastGroup;
    AccountGroup? GroupOf(long id) => IsGroup(id) && FirstGroup - id < s.AccountGroups.Count ? s.AccountGroups[(int)(FirstGroup - id)] : null;
    const long ScreenerView = -7, SendersView = -8, FilesView = -9, SearchesHeader = -99, SearchBase = -100;

    public MainWindow() : this(App.S) { }

    public MainWindow(Settings settings)
    {
        s = settings;
        InitializeComponent();
        QuickReplyBox.AddHandler(KeyDownEvent, QuickReplyBox_KeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);   // before the box takes Enter as a new line
        // Opened subfolders come in under their folder (closing them is at once: the template hides them by a binding).
        Folders.AddHandler(TreeViewItem.ExpandedEvent, (_, e) => { if (e.Source is TreeViewItem t && Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(t).OfType<Avalonia.Controls.Presenters.ItemsPresenter>().FirstOrDefault() is { } kids) Motion.Enter(kids, dy: -6); });
        ReaderSkeleton.Appeared += ReaderSkeleton_Appeared;
        // Back where it was closed, at the size it had, when that place is still on a screen. (Wayland places windows itself: there only the size comes back.)
        if (Settings.OnScreen(s.Window, Screens.All.Select(sc => ((double)sc.Bounds.X, (double)sc.Bounds.Y, (double)sc.Bounds.Width, (double)sc.Bounds.Height))))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)s.Window![0], (int)s.Window[1]);
            (Width, Height) = (Math.Max(MinWidth, s.Window[2]), Math.Max(MinHeight, s.Window[3]));
            if (s.Window[4] == 1) WindowState = WindowState.Maximized;
        }
        MailView.ColumnDefinitions[0].Width = new GridLength(s.SidebarWidth);
        MailView.ColumnDefinitions[2].Width = new GridLength(s.ListWidth);
        ApplyListLook();
        ((Control)MailView.Parent!).SizeChanged += MailView_SizeChanged;
        Bimi.Arrived += domain => Dispatcher.UIThread.Post(() => LogoArrived(domain));
        Store.Changed += id => Dispatcher.UIThread.Post(() => { lock (dirty) dirty.Add(id); reloadTimer.Stop(); reloadTimer.Start(); });
        reloadTimer.Tick += (_, _) => { reloadTimer.Stop(); ApplyChanges(); };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); Reload(); };
        Mailer.Status += (id, text, error, bar) => Dispatcher.UIThread.Post(() => ShowStatus(id, text, error, bar));
        Mailer.NewMail += (account, items) => Dispatcher.UIThread.Post(() => Notify(account, items));
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) => Lock();
        Closing += Window_Closing;
        // Opened or closed by the user (nodes still being built aren't in the tree yet): kept for the next rebuild and start.
        FolderNode.Folded += n => { if (!All(roots).Contains(n)) return; s.Expanded[n.Key] = n.IsExpanded; s.Save(); };
        BuildFolders();
        InitMore();        if (s.Accounts.Count == 0) Opened += async (_, _) => { ReaderEmptyText.Text = T("Add an account, or import your accounts from another mail app."); await Import(); };
    }

    // ---------- folders ----------

    string Signature(List<Store.FolderRow> rows) =>
        string.Join(",", rows.Select(r => r.Id + r.Name + r.Role)) + "|" + string.Join(",", s.Accounts.Select(a => a.Id + a.Title)) + "|" + VirtualPresence()
        + "|" + s.ScreenerOn + "|" + string.Join("|", s.SavedSearches.Select(x => x.Name));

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
        if (s.ScreenerOn) roots.Add(new FolderNode { Id = ScreenerView, Name = T(Screener.ViewName), Role = "screener", Unread = Screener.Count() });
        roots.Add(Tags.Node(s));
        if (s.SavedSearches.Count > 0)
        {
            var header = new FolderNode { Id = SearchesHeader, Name = T("Saved searches"), Role = "searches" };
            for (int i = 0; i < s.SavedSearches.Count; i++) header.Children.Add(new FolderNode { Id = SearchBase - i, Name = s.SavedSearches[i].Name, Role = "search" });
            roots.Add(header);
        }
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
                var node = byPath[r.Path] = new FolderNode { Id = r.Id, AccountId = a.Id, Path = r.Path, Name = r.Title, Role = r.Role, Unread = counts.GetValueOrDefault(r.Id) };
                node.IsExpanded = s.Expanded.GetValueOrDefault(node.Key, false);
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
        roots.Add(new FolderNode { Id = SendersView, Name = T(Senders.ViewName), Role = "senders" });
        roots.Add(new FolderNode { Id = FilesView, Name = T("Attachments"), Role = "attachments" });
        UpdateUnifiedCounts(counts);
        UpdateSearchCounts();
        NewFromTemplate.IsVisible = s.MessageTemplates.Count > 0;
        Folders.ItemsSource = null;
        Folders.ItemsSource = roots.ToList();
        var again = keep is null ? null : All(roots).FirstOrDefault(n => n.Id == keep.Value.Id && n.AccountId == keep.Value.AccountId && n.Path == keep.Value.Path);
        again ??= All(roots).FirstOrDefault(n => n.Key == s.StartFolder && s.StartFolder.Length > 0) ?? All(roots).FirstOrDefault(n => n.Role == "inbox");
        if (again is not null) Dispatcher.UIThread.Post(() => Folders.SelectedItem = again, DispatcherPriority.Loaded);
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

    void ApplyChanges()
    {
        long[] ids;
        lock (dirty) { ids = [.. dirty]; dirty.Clear(); }
        searchCountsDirty = true;
        if (ids.Contains(0)) RefreshFolders();
        var shown = ShownFolders();
        if ((Search.Text ?? "").Length > 0 || shown.Count == 0 || ids.Any(shown.Contains)) Reload(keep: true);
    }

    void RefreshFolders()
    {
        var rows = Store.Folders();
        if (Signature(rows) != folderSignature) { BuildFolders(); return; }
        var counts = Store.UnreadCounts();
        foreach (var n in All(roots).Where(n => n.Id > 0)) n.Unread = counts.GetValueOrDefault(n.Id);
        foreach (var r in roots.Where(r => r.IsAccount)) r.Unread = r.Children.Where(c => c.Role == "inbox").Sum(c => c.Unread);
        if (roots.FirstOrDefault(r => r.Id == ScreenerView) is { } screener) screener.Unread = Screener.Count();
        if (roots.FirstOrDefault(r => r.Id == Reminded) is { } rem) rem.Unread = Reminders.List().Count;
        UpdateUnifiedCounts(counts);
        var total = roots.Where(r => r.IsAccount).Sum(r => r.Unread);
        (Application.Current as App)?.SetTrayText(total > 0 ? T("Mail Labs ({0} unread)", total) : "Mail Labs");
        Title = total > 0 ? $"Mail Labs ({total})" : "Mail Labs";
    }

    void ShowStatus(string accountId, string text, bool error, double? bar)
    {
        if (roots.FirstOrDefault(r => r.IsAccount && r.AccountId == accountId) is { } root) { root.Status = text; root.StatusError = error; root.Bar = bar; }
        SyncStatus.Text = roots.Where(r => r.IsAccount && r.Status.Length > 0 && !r.StatusError).Select(r => r.Status).FirstOrDefault() ?? "";
    }

    /// <summary>A search looks in every folder of the account it was typed in (of the group's accounts); everywhere from a
    /// view that spans accounts, or with All accounts on. Trash and Spam only when the search starts there: a message just
    /// deleted from the results was found again in Trash, back in the list, and had to be deleted a second time.</summary>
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

    List<long> ShownFolders()
    {
        if (folder is null) return [];
        var rows = Store.Folders();
        return folder.Id switch
        {
            AllInboxes => [.. rows.Where(r => r.Role == "inbox").Select(r => r.Id)],
            var v when v is AllUnread or AllStarred || Tags.IsView(v) => [.. rows.Where(r => r.Role is not ("spam" or "trash")).Select(r => r.Id)],
            Scheduled or Snoozed or Waiting or ScreenerView or SendersView or FilesView or SearchesHeader or Reminded => [],
            var g when GroupOf(g) is { } grp => [.. rows.Where(r => r.Role == "inbox" && grp.Accounts.Contains(r.Account)).Select(r => r.Id)],
            <= SearchBase => SavedSearchOf(folder.Id)?.Folders() ?? [],
            0 => [.. rows.Where(r => r.Account == folder.AccountId && r.Role == "inbox").Select(r => r.Id)],
            _ => [folder.Id],
        };
    }

    void Folders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Folders.SelectedItem is not FolderNode n) return;
        // The tree built again (a view came or went: Reminders, Snoozed…) selects the same folder anew: the list and the open message stay.
        bool same = folder is { } old && old.Id == n.Id && old.AccountId == n.AccountId && old.Path == n.Path;
        folder = n;
        bool tool = n.Id is SendersView or FilesView;
        ToolView.IsVisible = tool;
        ListCard.IsVisible = ListSplitter.IsVisible = ReaderPane.IsVisible = !tool;
        if (tool) { OpenTool(n.Id); return; }
        ListTitle.Text = n.IsAccount ? n.Name + " · " + T("Inbox") : n.Name;
        GroupToggle.IsChecked = Grouped;
        UpdateSort();
        UpdateKinds();
        UpdateSaveSearch();
        Reload(keep: same);
    }

    // ---------- the list ----------

    string FolderKey => folder is null ? "" : folder.Id > 0 ? $"{folder.AccountId}|{folder.Path}" : folder.Id < 0 ? $"all{folder.Id}" : $"account|{folder.AccountId}";
    bool Grouped => !s.FlatFolders.Contains(FolderKey);

    void Group_Click(object? sender, RoutedEventArgs e)
    {
        if (GroupToggle.IsChecked == true) s.FlatFolders.Remove(FolderKey);
        else if (!s.FlatFolders.Contains(FolderKey)) s.FlatFolders.Add(FolderKey);
        s.Save();
        Reload(keep: true);
        if (current is not null) Show(current);
    }

    Store.Quick Quick =>
        (QuickUnread.IsChecked == true || folder?.Id == AllUnread ? Store.Quick.Unread : 0) |
        (QuickFlagged.IsChecked == true || folder?.Id == AllStarred ? Store.Quick.Flagged : 0) |
        (QuickAttach.IsChecked == true ? Store.Quick.Attachments : 0);

    async void Reload(bool keep = false)
    {
        var version = ++listVersion;
        var search = searched = (Search.Text ?? "").Trim();
        if (folder?.Id is SendersView or FilesView) return;   // tool views refresh themselves
        if (!keep && Messages.ItemCount == 0) { ListEmpty.IsVisible = false; ListSkeleton.Show(); }   // rows in the shape of mail, after 150 ms
        List<Msg> list;
        bool grouped = Grouped;
        var sort = SortHere;   // a search keeps the order of the view it was typed in
        if (search.Length == 0 && folder?.Id is Scheduled or Snoozed or Waiting or ScreenerView or Reminded or SearchesHeader or <= SearchBase)
        {
            var id = folder.Id;
            var saved = SavedSearchOf(id);
            list = await Task.Run(() => id == ScreenerView ? Screener.List() : saved is not null ? (grouped ? Group(saved.Run(sort: sort, threads: true)) : saved.Run(sort: sort)) : VirtualList(id));
        }
        else
        {
            var folders = search.Length > 0 ? SearchFolders() : ShownFolders();
            if (search.Length == 0 && folders.Count == 0) { SetList([], null); return; }
            var quick = Quick;
            int k = kind;
            var text = search.Length == 0 && Tags.IsView(folder?.Id) ? Tags.Query(folder!.Id) : search;
            list = await Task.Run(() => grouped ? Group(Store.List(folders, text, quick, k, sort: sort, threads: true, words: false)) : Store.List(folders, text, quick, k, sort: sort, words: false));
        }
        if (version != listVersion) return;
        if (search.Length > 0 || folder?.Id is AllUnread or AllStarred or <= SearchBase || Tags.IsView(folder?.Id)) foreach (var m in list) m.ShowPlace = true;
        ListCount.Text = list.Count > 0 ? list.Count.ToString("N0") : "";
        if (keep && Messages.ItemsSource is List<Msg> old)
        {
            // Same objects for the same messages: selection and scroll position stay where they were.
            var byId = new Dictionary<long, Msg>();
            foreach (var m in old) byId.TryAdd(m.Id, m);
            for (int i = 0; i < list.Count; i++)
                if (byId.TryGetValue(list[i].Id, out var o))
                {
                    var n = list[i];
                    if (n.Members is { } mem) mem[mem.IndexOf(n)] = o;
                    o.Flags = n.Flags; o.Tags = n.Tags; o.Folder = n.Folder; o.Renew(n); o.Members = n.Members; o.Pinned = n.Pinned;
                    o.ShowPlace = n.ShowPlace; o.HasNote = n.HasNote; o.Muted = n.Muted; o.RemindAt = n.RemindAt;
                    o.Refresh();
                    list[i] = o;
                }
            if (list.Count == old.Count && list.SequenceEqual(old)) return;
        }
        if (!keep) Motion.Enter(Messages, dy: 6);   // another folder, a search: the rows come in; a sync's changes don't move them
        SetList(list, keep ? Messages.SelectedItem as Msg : null, reveal);
        reveal = false;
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
        SortButton.IsChecked = sort != default;
        ToolTip.SetTip(SortButton, sort.ToString());
        Avalonia.Automation.AutomationProperties.SetName(SortButton, sort.ToString());
        SortButton.IsVisible = folder?.Id is not (Scheduled or Snoozed or Waiting or ScreenerView or Reminded);
    }

    /// <summary>Apple Mail's "Sort by" menu: the keys, then the two directions in words that fit the key; checkmarks on the current ones.</summary>
    void SortMenu_Opening(object? sender, EventArgs e)
    {
        var sort = SortHere;
        SortButton.IsChecked = sort != default;   // the click toggled it; it shows the order, not the click
        var items = new List<Control> { new MenuItem { Header = T("Sort by"), IsEnabled = false } };
        foreach (var key in Enum.GetValues<Store.SortKey>()) Add(Store.Sort.Name(key), key == sort.Key, sort.Pick(key));
        items.Add(new Separator());
        bool natural = Store.Sort.Of(sort.Key).Ascending;
        Add(sort.Direction(natural), sort.Ascending == natural, sort with { Ascending = natural });
        Add(sort.Direction(!natural), sort.Ascending != natural, sort with { Ascending = !natural });
        items.Add(new Separator());
        items.Add(new MenuItem { Header = T("Pinned messages stay on top"), IsEnabled = false });
        ((MenuFlyout)sender!).ItemsSource = items;

        void Add(string header, bool on, Store.Sort pick)
        {
            var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = on };
            item.Click += (_, _) => SetSort(pick);
            items.Add(item);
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

    ScrollViewer? ListScroll => Messages.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    /// <summary><paramref name="reveal"/>: the rows moved (another order): the selected one is scrolled into view instead of keeping the scroll position.</summary>
    void SetList(List<Msg> list, Msg? select, bool reveal = false)
    {
        var sv = ListScroll;
        var offset = sv?.Offset ?? default;
        var selected = Rows();
        Messages.SelectionChanged -= Messages_SelectionChanged;
        Messages.ItemsSource = list;
        var keepSel = selected.Where(list.Contains).ToList();
        if (select is not null && list.Contains(select) && !keepSel.Contains(select)) keepSel.Add(select);
        foreach (var m in keepSel) Messages.SelectedItems?.Add(m);
        Messages.SelectionChanged += Messages_SelectionChanged;
        if (sv is not null && select is not null)
            Dispatcher.UIThread.Post(reveal && list.Contains(select) ? () => Messages.ScrollIntoView(select) : () => sv.Offset = offset, DispatcherPriority.Loaded);
        ListEmpty.IsVisible = list.Count == 0;
        ListSkeleton.Hide(Messages);
        if (keepSel.Count == 0 && current is not null && !list.Contains(current)) ShowNothing();
        if (pendingSelect != 0 && list.FirstOrDefault(r => (r.Members ?? [r]).Any(x => x.Id == pendingSelect)) is { } hit)
        {
            pendingSelect = 0;   // Show message (attachments, contact pane): the folder opened, now its message
            Messages.SelectedItem = hit;
            Messages.ScrollIntoView(hit);
        }
    }

    List<Msg> Rows() => Messages.SelectedItems?.Cast<Msg>().ToList() ?? [];

    /// <summary>The messages behind the selected rows: a conversation row stands for all of its messages.</summary>
    List<Msg> Selected() => [.. Rows().SelectMany(m => m.Members ?? [m])];

    void RefreshRows() { foreach (var r in Rows()) { r.Color = ColorRule.Of(r); r.Refresh(); } }

    /// <summary>Takes messages out of the list, moves them as asked, and says where they went.</summary>
    async void Shift(List<Msg> msgs, Func<Task> how)
    {
        Remove(msgs);
        ShowMoved(await Mailer.Moved(msgs, how));
    }

    /// <summary>Takes messages out of the list at once (moved, deleted) and selects the one that comes next.</summary>
    void Remove(List<Msg> gone)
    {
        if (Messages.ItemsSource is not List<Msg> list || gone.Count == 0) return;
        var goneSet = gone.ToHashSet();
        var rows = list.Where(r => (r.Members ?? [r]).Any(goneSet.Contains)).ToList();
        int idx = rows.Select(m => list.IndexOf(m)).DefaultIfEmpty(0).Min();
        var rest = list.Except(rows).ToList();
        var next = rest.Count == 0 ? null : rest[Math.Min(idx, rest.Count - 1)];
        Messages.SelectionChanged -= Messages_SelectionChanged;
        Messages.SelectedItems?.Clear();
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

    void Search_TextChanged(object? sender, TextChangedEventArgs e)
    {
        ListTitle.Text = (Search.Text ?? "").Length > 0 ? T("Search") : folder?.Name ?? "";
        UpdateKinds();
        UpdateSaveSearch();
        SearchAllAccounts.IsVisible = (Search.Text ?? "").Trim().Length > 0 && s.Accounts.Count > 1 && SearchAccounts() is not null;
        if ((Search.Text ?? "").Length == 0) SearchAllAccounts.IsChecked = false;   // the next search starts in this account again
        searchTimer.Stop();
        if ((Search.Text ?? "").Trim() != searched) searchTimer.Start();   // not for the list already shown (a box cleared by code: its event comes later)
    }

    void Quick_Click(object? sender, RoutedEventArgs e) { UpdateSaveSearch(); Reload(); }

    void Messages_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var rows = Rows();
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
        ProfilePopup.IsOpen = false;
        Reader.IsVisible = false;
        ReaderEmpty.IsVisible = true;
        ReaderEmptyText.Text = T("Select a message");
    }

    // ---------- the reader ----------

    void OpenLink(string uri)
    {
        if (current is not null && Store.Folder(current.Folder)?.Role == "spam") return;   // links in spam stay dead
        if (linksOff) return;   // and in a message that looks like phishing, until "Show anyway"
        if (uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) { OpenMailto(uri); return; }
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Desktop.Open(Html.CleanLink(u.AbsoluteUri));
    }

    async void Show(Msg m)
    {
        current = m;
        QuickReplyBar.IsVisible = false;
        quickReplies[quickFor] = QuickReplyBox.Text ?? "";
        quickFor = m.Id;
        QuickReplyBox.Text = quickReplies.GetValueOrDefault(m.Id, "");
        ReaderEmpty.IsVisible = false;
        Reader.IsVisible = true;
        pageWanted = skeletonPage = false;
        ReaderSkeleton.Show();   // seen only if the page takes longer than 150 ms
        RSubject.Text = m.ShownSubject;
        RFromName.Text = m.Sender;
        RFromAddr.Text = m.FromName.Length > 0 ? m.FromAddr : "";
        RInitials.Text = Html.Initials(m.Sender);
        RPhoto.Fill = (Avalonia.Media.IBrush?)Conv.AvatarBrush.Convert(m.AvatarPhoto, typeof(object), null, CultureInfo.CurrentCulture);
        RTo.Text = T("To {0}", m.To) + (m.Cc.Length > 0 ? "   " + T("Cc {0}", m.Cc) : "");
        RDate.Text = m.Date.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        var row = Store.Folder(m.Folder);
        bool inSpam = row?.Role == "spam";
        SpamBanner.IsVisible = inSpam;
        ToolTip.SetTip(SpamButton, inSpam ? T("Not spam (Shift+J)") : T("Spam (J)"));
        ArchiveButton.IsEnabled = row is not null && Store.FolderByRole(row.Account, "archive") is not null;
        RemoteBanner.IsVisible = InviteBanner.IsVisible = PgpRetryBanner.IsVisible = KeyBanner.IsVisible = ReceiptBanner.IsVisible = false;
        notices = null;
        pgp = PgpStatus.Plain;
        linksOff = LinksBanner.IsVisible = false;
        ShowTools(m);
        Attachments.ItemsSource = null;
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

        if (Grouped && m.OutboxId == 0)
        {
            var thread = await Task.Run(() => Store.ThreadOf(m));
            if (current != m) return;
            ShowConversation(thread, m);
        }
        else ConversationBox.IsVisible = false;

        if (m.OutboxId > 0)
        {
            if (Store.Outgoing(m.OutboxId) is { } o) Render(m, Html.Parse(o.Raw));
            else ReaderSkeleton.Hide();
            return;
        }
        MimeMessage? mime;
        try { mime = await Mailer.LoadBody(m); }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException or MailKit.CommandException or OperationCanceledException) { mime = null; }
        if (current != m) return;
        // The next few and the previous two, so moving through the list finds them here (after this one: it goes first).
        if (Messages.ItemsSource is List<Msg> list && list.IndexOf(m) is var at and >= 0)
            Mailer.Prefetch([.. list.Skip(at + 1).Take(3), .. list.Skip(Math.Max(0, at - 2)).Take(Math.Min(at, 2))]);
        if (mime is not null)
        {
            // Decrypted and checked off the UI thread; the passphrase, when needed, is asked in a dialog. What is shown
            // (and quoted in a reply) is the plaintext; the cache, Save as and View source keep the message as it came.
            var raw = mime;
            var (shown, status) = await Task.Run(() => Pgp.Shared.Open(raw));
            if (current != m) return;
            mime = shown;
            pgp = status;
            QuickReplyBar.IsVisible = !status.Encrypted && m.OutboxId == 0 && Store.Folder(m.Folder)?.Role is not ("drafts" or "sent") && AccountFor(m) is { Kind: not "local" };
        }
        if (mime is not null && row?.Role is not ("sent" or "drafts"))
        {
            var checkedMime = mime;
            var found = await Task.Run(() => Safety.Check(checkedMime, null, m.Id));
            if (current != m) return;
            notices = Safety.Notices(found);
            linksOff = found.Any(w => w.Level == Safety.Level.Danger && w.Kind is Safety.Kind.Link or Safety.Kind.NameAddress or Safety.Kind.Lookalike);
            LinksBanner.IsVisible = linksOff && !inSpam;   // spam says so already
        }
        // The signature and encryption, as a notice above the message like the phishing ones; a passphrase not given
        // gets the window's own banner instead, for its Try again.
        bool retry = pgp.Encryption is PgpEncryption.WrongPassphrase or PgpEncryption.NoPassphrase;
        PgpRetryBanner.IsVisible = retry;
        PgpRetryText.Text = retry ? pgp.Text : "";
        if (!retry && pgp.Text.Length > 0)
            notices = [(pgp.Problem || pgp.Signature == PgpSignature.UnknownKey ? Safety.Level.Warning : Safety.Level.Info, pgp.Text), .. notices ?? []];
        Render(m, mime ?? new MimeMessage { Body = new TextPart("plain") { Text = m.Preview + "\n\n" + T("(The full message couldn't be downloaded. It will be when the account is back online.)") } });
    }

    void Render(Msg m, MimeMessage mime)
    {
        currentMime = mime;
        translated = null;
        bool inSpam = Store.Folder(m.Folder)?.Role == "spam";
        bool hasRemote = mime.HtmlBody is { } h && Html.HasRemote(h);
        remoteAllowed = !inSpam && hasRemote && Trusted(m.FromAddr);
        RemoteBanner.IsVisible = hasRemote && !remoteAllowed && !inSpam;
        TrustButton.Content = T("Always from {0}", m.FromAddr);
        Attachments.ItemsSource = AttachmentIndex.Encrypted(mime) ? null : mime.Attachments.Where(a => !AttachmentIndex.CryptoPart(a)).Select(a => new AttachmentItem(Label(a), a)).ToList();
        var (web, mail, _) = Outbox.UnsubscribeOf(mime);
        UnsubButton.Content = T("Unsubscribe");
        UnsubButton.IsEnabled = true;
        UnsubButton.IsVisible = (web ?? mail) is not null && !inSpam && m.OutboxId == 0;
        int trackers = mime.HtmlBody is { } body ? Html.Trackers(body) : 0;
        TrackerNote.Text = N(trackers, "Tracking pixel blocked", "{0} tracking pixels blocked");
        TrackerRow.IsVisible = trackers > 0;
        ShowInvite(mime);
        ShowReceipt(m, mime);
        KeyBanner.IsVisible = m.OutboxId == 0 && Pgp.HasAttachedKey(mime);
        KeyBannerText.Text = T("This message has an OpenPGP key attached.");
        KeyImportButton.IsVisible = true;
        ShowPage();
    }

    // ---------- read receipts and delivery notices (Receipts.cs) ----------

    MailboxAddress? receiptTo;

    void ShowReceipt(Msg m, MimeMessage mime)
    {
        receiptTo = m.OutboxId == 0 ? Receipts.Asked(mime, m) : null;
        var report = receiptTo is null ? Receipts.Summary(mime) : null;
        ReceiptText.Text = receiptTo is not null ? T("{0} asks for a read receipt.", receiptTo.Address) : report ?? "";
        ReceiptIcon.Text = receiptTo is not null ? Icons.MailRead : Icons.Checkmark;
        ReceiptButtons.IsVisible = receiptTo is not null;
        ReceiptBanner.IsVisible = ReceiptText.Text.Length > 0;
    }

    async void ReceiptSend_Click(object? sender, RoutedEventArgs e)
    {
        if (current is not { } m || currentMime is not { } mime || receiptTo is not { } to) return;
        if (Store.Folder(m.Folder) is not { } f || s.Accounts.FirstOrDefault(a => a.Id == f.Account) is not { } a) return;
        Receipts.Answered(mime, m);
        ReceiptButtons.IsVisible = false;
        ReceiptText.Text = T("Sending…");
        var error = await Receipts.Send(a, mime, to);
        if (current == m) ReceiptText.Text = error is null ? T("Read receipt sent.") : T("The read receipt couldn't be sent: {0}", error);
    }

    void ReceiptSkip_Click(object? sender, RoutedEventArgs e)
    {
        if (current is { } m && currentMime is { } mime) Receipts.Answered(mime, m);
        ReceiptBanner.IsVisible = false;
    }

    void PgpRetry_Click(object? sender, RoutedEventArgs e) { if (current is not null) Show(current); }

    async void KeyImport_Click(object? sender, RoutedEventArgs e)
    {
        if (currentMime is not { } mime) return;
        var keys = await Task.Run(() => Pgp.Shared.ImportAttached(mime));
        KeyImportButton.IsVisible = false;
        KeyBannerText.Text = keys.Count > 0 ? T("Imported: {0}", string.Join(", ", keys.Select(k => k.Name))) : T("No OpenPGP key was found in this file.");
    }

    NativeWebView? web;

    /// <summary>The browser that shows mail, made the first time a message opens: starting WebKitGTK costs time the window shouldn't wait for.</summary>
    NativeWebView Web
    {
        get
        {
            if (web is not null) return web;
            web = new NativeWebView();
            web.NavigationStarted += (_, e) =>
            {
                var u = e.Request;
                // about: and data: only for a page this window gave the browser: a "data:" link in a mail would be a page of
                // the sender's with none of the reader's rules, scripts included.
                if (u is null || u.Host == "mail.local" || (ownPage && u.Scheme is "about" or "data")) return;
                e.Cancel = true;
                OpenLink(u.AbsoluteUri);
            };
            web.NewWindowRequested += (_, e) => { e.Handled = true; if (e.Request is { } u) OpenLink(u.AbsoluteUri); };
            web.ProcessTerminated += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(ShowPage);   // WebKit's process died: the message is shown again
            web.NavigationCompleted += (_, _) =>
            {
                ownPage = false;
                if (!pageWanted) return;
                pageWanted = false;
                ReaderSkeleton.Hide();
            };
            WebHost.Content = web;
            return web;
        }
    }

    void ShowPage()
    {
        if (currentMime is null) return;
        pageWanted = ownPage = true;
        Web.NavigateToString(translated is { } text
            ? Html.StandaloneTextPage(text, [.. notices ?? [], (Safety.Level.Info, T("Translated by DeepL from {0}. More › Show original brings back the message.", DeepL.LanguageName(translatedFrom ?? "")))], skeletonPage || Motion.On)
            : Html.StandalonePage(currentMime, remoteAllowed, notices, skeletonPage || Motion.On), new Uri("https://mail.local/"));
    }

    bool pageWanted;     // the message's page was asked for and hasn't come yet
    bool ownPage;        // the browser is loading a page this window gave it (the message's, or the skeleton)
    bool skeletonPage;   // the skeleton stands in the page's place: the message's page fades in over it

    /// <summary>
    /// A message slow to come, past 150 ms: the skeleton on the backing shows while there is no web view yet; once there
    /// is one, nothing can be drawn over it, so the skeleton becomes its page.
    /// </summary>
    void ReaderSkeleton_Appeared()
    {
        if (pageWanted || web is null) return;
        skeletonPage = true;
        ownPage = true;
        web.NavigateToString(Html.LoadingPage(T("Loading…")), new Uri("https://mail.local/loading"));
    }

    static string Label(MimeEntity a)
    {
        var name = (a as MimePart)?.FileName ?? (a as MessagePart)?.Message?.Subject ?? "attachment";
        long size = a is MimePart { Content: { } c } ? (c.Stream?.Length ?? 0) * 3 / 4 : 0;
        return size > 0 ? $"{name}  ·  {Files.Size(size)}" : name;
    }

    bool Trusted(string addr) => s.TrustedSenders.Any(t => t.StartsWith('@') ? addr.EndsWith(t, StringComparison.OrdinalIgnoreCase) : addr.Equals(t, StringComparison.OrdinalIgnoreCase));

    void LoadRemote_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null || currentMime is null) return;
        remoteAllowed = true;
        RemoteBanner.IsVisible = false;
        ShowPage();
    }

    void TrustSender_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null) return;
        if (!Trusted(current.FromAddr)) { s.TrustedSenders.Add(current.FromAddr); s.Save(); }
        LoadRemote_Click(sender, e);
    }

    // ---------- the conversation above the message ----------

    bool conversationOpen, fillingConversation;

    void ShowConversation(List<Msg> thread, Msg m)
    {
        if (thread.Count < 2) { ConversationBox.IsVisible = false; return; }
        fillingConversation = true;
        ConversationTitle.Text = N(thread.Count, "{0} message in this conversation", "{0} messages in this conversation");
        var position = thread.FindIndex(t => t.Id == m.Id) + 1;
        ConversationWhere.Text = position > 0 ? T("{0} of {1}", position, thread.Count) : "";
        Conversation.ItemsSource = thread;
        Conversation.SelectedItem = thread.FirstOrDefault(t => t.Id == m.Id);
        Conversation.IsVisible = conversationOpen;
        ConversationChevron.Text = conversationOpen ? Icons.ChevronUp : Icons.ChevronDown;
        ConversationBox.IsVisible = true;
        if (conversationOpen && Conversation.SelectedItem is { } sel) Dispatcher.UIThread.Post(() => Conversation.ScrollIntoView(sel), DispatcherPriority.Loaded);
        fillingConversation = false;
    }

    void ConversationToggle_Click(object? sender, RoutedEventArgs e)
    {
        conversationOpen = !conversationOpen;
        Conversation.IsVisible = conversationOpen;
        ConversationChevron.Text = conversationOpen ? Icons.ChevronUp : Icons.ChevronDown;
        if (conversationOpen && Conversation.SelectedItem is { } sel) Dispatcher.UIThread.Post(() => Conversation.ScrollIntoView(sel), DispatcherPriority.Loaded);
    }

    void Conversation_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (fillingConversation || Conversation.SelectedItem is not Msg m || m.Id == current?.Id) return;
        Show(m);
    }

    /// <summary>An invitation (Accept / Maybe / Decline), a calendar file (Add), a cancellation (Remove) or an answer (applied to our copy).</summary>
    void ShowInvite(MimeMessage mime)
    {
        invite = Invites.Read(mime);
        if (invite is null) return;
        if (Invites.ApplyReply(invite)) RefreshCalendar();
        var (text, buttons) = Invites.Describe(invite);
        if (text.Length == 0) return;
        InviteText.Text = text;
        InviteAccept.IsVisible = InviteMaybe.IsVisible = InviteDecline.IsVisible = buttons == "answer";
        InviteAdd.IsVisible = buttons is "add" or "remove";
        InviteAdd.Content = buttons == "remove" ? T("Remove from calendar") : T("Add to calendar");
        InviteBanner.IsVisible = true;
    }

    void AddInvite_Click(object? sender, RoutedEventArgs e)
    {
        if (invite is null) return;
        if (invite.Method == "CANCEL") { Invites.Remove(invite); InviteText.Text = T("Removed from your calendar."); }
        else
        {
            invite.Event.Calendar = DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local";
            Store.SaveEvent(invite.Event);
            InviteText.Text = T("Added to your calendar.");
        }
        InviteAdd.IsVisible = false;
        RefreshCalendar();
    }

    async void InviteAnswer_Click(object? sender, RoutedEventArgs e)
    {
        if (invite is null || (sender as Control)?.Tag is not string status) return;
        InviteAccept.IsEnabled = InviteMaybe.IsEnabled = InviteDecline.IsEnabled = false;
        var error = await Invites.Answer(invite, status, DavSync.Calendars().Any(c => c.Id == lastCalendar) ? lastCalendar : "local");
        InviteAccept.IsEnabled = InviteMaybe.IsEnabled = InviteDecline.IsEnabled = true;
        if (error is not null) { await Dialogs.Tell(this, T("The answer couldn't be sent: {0}", error)); return; }
        InviteText.Text = Invites.Describe(invite).Text;
        RefreshCalendar();
    }

    // ---------- attachments ----------

    static AttachmentItem? ItemOf(object? sender) => (sender as Control)?.DataContext as AttachmentItem;

    void Attachment_Click(object? sender, RoutedEventArgs e) { if (ItemOf(sender) is { } a) OpenAttachment(a); }

    /// <summary>Opens a file of a message (the reader, the attachments view, the contact pane) with its app, from a temporary copy.</summary>
    async void OpenAttachment(AttachmentItem a)
    {
        if (Safety.BeforeOpening(a.Part, a.FileName) is { } risk && !await Dialogs.Confirm(this, risk.Text, T("Open anyway"), risk.Danger)) return;
        var dir = Path.Combine(Path.GetTempPath(), "mail-labs", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, a.FileName);
        Files.Save(a.Part, file);
        Desktop.Open(file);
    }

    async void AttachmentSave_Click(object? sender, RoutedEventArgs e) { if (ItemOf(sender) is { } a) await SaveAttachment(a); }

    async Task SaveAttachment(AttachmentItem a)
    {
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = a.FileName });
        if (f?.TryGetLocalPath() is { } path) Files.Save(a.Part, path);
    }

    async void AttachmentSaveAll_Click(object? sender, RoutedEventArgs e)
    {
        if (Attachments.ItemsSource is not List<AttachmentItem> all) return;
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Save all attachments to") });
        if (dirs.FirstOrDefault()?.TryGetLocalPath() is not { } dir) return;
        foreach (var a in all) Files.Save(a.Part, Files.Unique(Path.Combine(dir, a.FileName)));
    }

    // ---------- actions ----------

    Account? AccountFor(Msg? m) => (m is null ? null : Mailer.AccountOf(m.Folder))
        ?? s.Accounts.FirstOrDefault(a => a.Id == folder?.AccountId) ?? s.Accounts.FirstOrDefault(a => a.Kind != "local") ?? s.Accounts.FirstOrDefault();

    void New_Click(object? sender, RoutedEventArgs e) => Compose(ComposeMode.New);
    void Reply_Click(object? sender, RoutedEventArgs e) => Compose(ComposeMode.Reply);
    void ReplyAll_Click(object? sender, RoutedEventArgs e) => Compose(ComposeMode.ReplyAll);
    void Forward_Click(object? sender, RoutedEventArgs e) => Compose(ComposeMode.Forward);
    public void NewMessage() => Compose(ComposeMode.New);

    /// <summary>Quick replies begun and not sent, by message: each is there again when its message is (until Mail Labs closes).</summary>
    readonly Dictionary<long, string> quickReplies = [];
    long quickFor;

    void QuickReply_Click(object? sender, RoutedEventArgs e)
    {
        var text = (QuickReplyBox.Text ?? "").Trim();
        if (text.Length == 0 || current is not { } m || currentMime is not { } om || AccountFor(m) is not { } acc) return;
        var me = Identity.ForReply(s.Accounts, acc, om);
        var reply = MailTools.QuickReply(me, om, text);
        var at = DateTime.Now.AddSeconds(s.UndoSeconds);
        Queued(Outbox.Queue(me.Account, reply, at, m, MF.Answered, 0), me.Account, reply, m, MF.Answered, at);
        QuickReplyBox.Text = "";
    }

    void QuickReplyBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; QuickReply_Click(sender, e); }
    }

    async void Compose(ComposeMode mode, string? to = null, MessageTemplate? template = null)
    {
        var m = mode == ComposeMode.New ? null : current ?? Selected().FirstOrDefault();   // the message being read (one picked in its conversation, too), not the newest of its row
        if (mode != ComposeMode.New && m is null) return;
        var acc = AccountFor(m);
        if (acc is null) { await OpenSettings(); return; }
        // the reader's message is already decrypted; another one is opened here, so a reply quotes its plaintext
        bool shownNow = m is not null && m == current && currentMime is not null;
        MimeMessage? mime = m is null ? null : shownNow ? currentMime : await Mailer.LoadBody(m);
        bool encrypted = shownNow && pgp.Encrypted;
        if (!shownNow && mime is not null)
        {
            var raw = mime;
            (mime, var status) = await Task.Run(() => Pgp.Shared.Open(raw));
            encrypted = status.Encrypted;
        }
        if (m is not null && Store.Folder(m.Folder)?.Role == "drafts" && mode == ComposeMode.Reply) mode = ComposeMode.Draft;
        new ComposeWindow(s, acc, mode, m, mime, to, template: template, encrypted: encrypted && mode != ComposeMode.Draft).Show(this);
    }

    void Messages_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (current is null) return;
        if (current.OutboxId > 0) EditScheduled(current);
        else if (Store.Folder(current.Folder)?.Role == "drafts") Compose(ComposeMode.Draft);
    }

    public void OpenMailto(string mailto) => Compose(ComposeMode.New, Uri.UnescapeDataString(mailto["mailto:".Length..].Split('?')[0]));

    /// <summary>What the read/unread toggle acts on: the selected rows' messages, else the one in the reader.</summary>
    List<Msg> ReadTargets() => Selected() is { Count: > 0 } sel ? sel : current is not null ? [current] : [];

    void ToggleRead_Click(object? sender, RoutedEventArgs e)
    {
        readMarker.Cancel();   // marked by hand: a mark-read still waiting must not undo it
        var sel = ReadTargets();
        if (sel.Count > 0) Mailer.SetFlag(sel, MF.Seen, ReadMarker.MarksRead(sel));
        RefreshRows();
        UpdateReadButton();
    }

    /// <summary>The reader's envelope button says what it will do: "Mark as unread" on a read message, "Mark as read" on an unread one.</summary>
    void UpdateReadButton()
    {
        bool read = ReadMarker.MarksRead(ReadTargets());
        ReadButton.Content = read ? Icons.MailRead : Icons.Mail;   // an open envelope: mark read; a closed one: mark unread
        ToolTip.SetTip(ReadButton, read ? T("Mark as read (M)") : T("Mark as unread (M)"));
        Avalonia.Automation.AutomationProperties.SetName(ReadButton, ReadMarker.Label(ReadTargets()));
    }

    void ToggleStar_Click(object? sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0 && current is not null) sel = [current];
        if (sel.Count == 0) return;
        Mailer.SetFlag(sel, MF.Flagged, sel.Any(m => !m.Flagged));
        RefreshRows();
    }

    void Archive_Click(object? sender, RoutedEventArgs e)
    {
        var sel = Selected().Where(m => Store.Folder(m.Folder) is { } f && Store.FolderByRole(f.Account, "archive") is { } a && a.Id != f.Id).ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.Archive(sel));
    }

    async void Delete_Click(object? sender, RoutedEventArgs e)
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
        if (permanent && !await Dialogs.Confirm(this, sel.Count == 1 ? T("Delete this message for good? It can't be undone.")
            : N(sel.Count, "Delete this {0} message for good? It can't be undone.", "Delete these {0} messages for good? It can't be undone."), T("Delete"), danger: true)) return;
        Shift(sel, () => { Mailer.Delete(sel); return Task.CompletedTask; });
    }

    void Spam_Click(object? sender, RoutedEventArgs e)
    {
        var sel = Selected().Where(m => Store.Folder(m.Folder)?.Role != "spam").ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.MarkSpam(sel, true));
    }

    void NotSpam_Click(object? sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0 && current is not null) sel = [current];
        sel = sel.Where(m => Store.Folder(m.Folder)?.Role == "spam").ToList();
        if (sel.Count == 0) return;
        Shift(sel, () => Mailer.MarkSpam(sel, false));
    }

    void SpamToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (current is not null && Store.Folder(current.Folder)?.Role == "spam") NotSpam_Click(sender, e);
        else Spam_Click(sender, e);
    }

    void Messages_ContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) { e.Cancel = true; return; }
        ReadMenu.Header = ReadMarker.Label(sel);
        // Unread, Starred and All inboxes mix accounts: each account's folders are offered, and each takes that account's messages.
        var accs = sel.Select(m => Store.Folder(m.Folder)?.Account).Distinct().ToList();
        var moves = new List<MenuItem>();
        foreach (var n in All(roots).Where(n => n.Id > 0 && accs.Contains(n.AccountId) && !(sel.Count == 1 && n.Id == sel[0].Folder)))
        {
            var path = n.Path.Length > 0 ? n.Path : n.Name;
            var item = new MenuItem { Header = accs.Count > 1 ? s.Accounts.FirstOrDefault(a => a.Id == n.AccountId)?.Title + " › " + path : path };
            var (id, acc) = (n.Id, n.AccountId);
            item.Click += (_, _) => { var list = Selected().Where(m => Store.Folder(m.Folder)?.Account == acc && m.Folder != id).ToList(); Shift(list, () => { Mailer.Move(list, id); return Task.CompletedTask; }); };
            moves.Add(item);
        }
        MoveMenu.ItemsSource = moves;
        var tags = new List<MenuItem>();
        foreach (var (key, name, color) in Tags.Standard)
        {
            var on = sel.All(m => m.TagList.Contains(key));
            var item = new MenuItem { Header = (on ? "✓ " : "") + T(name), Icon = new Avalonia.Controls.Shapes.Ellipse { Width = 10, Height = 10, Fill = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(color)) } };
            item.Click += (_, _) => { Mailer.SetTag(Selected(), key, !on); RefreshRows(); if (Tags.IsView(folder?.Id)) Reload(keep: true); };
            tags.Add(item);
        }
        TagMenu.ItemsSource = tags;
        // A Gmail account's labels, ticked where every selected message carries one; one account at a time.
        var labels = accs.Count == 1 && accs[0] is { } gacc && Mailer.IsGmail(gacc) ? Mailer.GmailLabels(gacc) : [];
        var carried = sel.Select(Mailer.LabelsOf).ToList();
        LabelMenu.IsVisible = labels.Count > 0;
        LabelMenu.ItemsSource = labels.Select(l =>
        {
            var on = carried.All(c => c.Contains(l.Id));
            var item = new MenuItem { Header = (on ? "✓ " : "") + l.Path };
            item.Click += (_, _) => Mailer.SetLabel(Selected(), l, !on);
            return item;
        }).ToList();
        SnoozeMenu.ItemsSource = SnoozeItems(sel);
        RemindMenu.ItemsSource = RemindItems(sel);
        PinMenu.Header = sel.All(m => m.Pinned) ? T("Unpin") : T("Pin to top");
        EditScheduledMenu.IsVisible = sel[0].OutboxId > 0;
        StopWaitingMenu.IsVisible = folder?.Id == Waiting;
        ToolsMenu(Rows());
    }

    async void SaveEml_Click(object? sender, RoutedEventArgs e)
    {
        var m = current ?? Selected().FirstOrDefault();   // the message being read (one picked in its conversation, too), not the newest of its row
        if (m is null || Store.Body(m.Id) is not { } raw) return;
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = Files.Safe(m.ShownSubject) + ".eml" });
        if (f?.TryGetLocalPath() is { } path) File.WriteAllBytes(path, raw);
    }

    string? translated, translatedFrom;   // the message's text in the user's language, while Translate shows it

    /// <summary>The message's text sent to DeepL with the user's key and shown in their language; pressed again, the message as it came.</summary>
    async void Translate_Click(object? sender, RoutedEventArgs e)
    {
        if (current is not { } m || currentMime is not { } mime) return;
        if (translated is not null) { Render(m, mime); return; }
        Cursor = new Cursor(StandardCursorType.Wait);
        var (text, from, error) = await DeepL.Translate(s.DeepLKey, Html.BodyText(mime), DeepL.Target(Code));
        Cursor = Cursor.Default;
        if (current != m) return;   // another message opened meanwhile
        if (error is not null) { await Dialogs.Tell(this, error); return; }
        (translated, translatedFrom) = (text, from);
        ShowPage();
    }

    async void Source_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null || Store.Body(current.Id) is not { } raw) return;
        await Dialogs.ShowText(this, T("Message source"), Encoding.UTF8.GetString(raw));
    }

    async void FilterLikeThis_Click(object? sender, RoutedEventArgs e)
    {
        // Every selected message: one filter with each sender as a condition.
        var from = Selected() is { Count: > 0 } sel ? sel : current is null ? [] : [current];
        if (Filters.FromMessages(from, m => Mailer.AccountOf(m.Folder)?.Id) is not { } rule) return;
        await new SettingsWindow(s, newRule: rule).ShowDialog(this);
        AfterAccountsChanged();
    }

    // ---------- folder menu ----------

    FolderNode? menuFolder;

    void Folders_ContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        menuFolder = Folders.SelectedItem as FolderNode;
        bool search = menuFolder?.Id <= SearchBase;
        bool account = menuFolder?.IsAccount == true;   // an account: only a new folder at its top
        if (menuFolder is null || (menuFolder.Id <= 0 && !search && !account)) { e.Cancel = true; return; }
        FolderReadMenu.IsVisible = FolderFiltersMenu.IsVisible = FolderImportMenu.IsVisible = EmptySeparator.IsVisible = !search && !account;
        NewFolderMenu.IsVisible = !search;
        SearchRenameMenu.IsVisible = SearchDeleteMenu.IsVisible = search;
        EmptyMenu.IsVisible = !search && !account && menuFolder.Role is "trash" or "spam";
        DeleteFolderMenu.IsVisible = RenameFolderMenu.IsVisible = !search && !account && Mailer.CanDeleteFolder(Store.Folder(menuFolder.Id));   // a folder of the user's own making
        EmptyMenu.Header = T("Empty {0}", menuFolder.Name);
        StartMenu.IsVisible = !account;
        StartMenu.IsChecked = s.StartFolder == menuFolder.Key;
        PauseMenu.IsVisible = account && s.Accounts.Any(a => a.Id == menuFolder.AccountId && a.Kind != "local");
        PauseMenu.IsChecked = s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId)?.Paused == true;
        AccountColorMenu.IsVisible = PauseMenu.IsVisible;
        ServerFiltersMenu.IsVisible = account && s.Accounts.Any(a => a.Id == menuFolder.AccountId && Sieve.Possible(a));
        ServerFiltersMenu.IsChecked = s.ServerFilters.Contains(menuFolder.AccountId);
        HideFolderMenu.IsVisible = !search && !account && menuFolder.Id > 0 && menuFolder.Role == "";
        ShowHiddenMenu.IsVisible = account && HiddenIn(menuFolder.AccountId) > 0;
        ShowHiddenMenu.Header = N(HiddenIn(menuFolder.AccountId), "Show {0} hidden folder", "Show {0} hidden folders");
        if (s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is { } acc)
            AccountColorMenu.ItemsSource = ContactLabels.Palette.Prepend("").Select(c =>
            {
                var item = new MenuItem { Header = (acc.Color == c ? "✓ " : "") + (c.Length == 0 ? T("None") : ""),
                    Icon = c.Length == 0 ? null : new Avalonia.Controls.Shapes.Ellipse { Width = 12, Height = 12, Fill = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(c)) } };
                item.Click += (_, _) => { acc.Color = c; s.Save(); RefreshRows(); };
                return item;
            }).ToList();
        NotifyMenu.IsVisible = !search && !account && Store.Folder(menuFolder.Id) is { Role: not ("trash" or "spam" or "sent" or "drafts") };
        NotifyMenu.IsChecked = !search && !account && Store.Folder(menuFolder.Id) is { } nf && MailTools.Notifies(nf);
    }

    void StartFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.StartFolder = s.StartFolder == menuFolder.Key ? "" : menuFolder.Key;
        s.Save();
    }

    int HiddenIn(string account) => s.HiddenFolders.Count(k => k.StartsWith(account + "|", StringComparison.Ordinal));

    void HideFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.HiddenFolders.Add(menuFolder.Key);
        s.Save();
        BuildFolders();
    }

    void ShowHidden_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        s.HiddenFolders.RemoveAll(k => k.StartsWith(menuFolder.AccountId + "|", StringComparison.Ordinal));
        s.Save();
        BuildFolders();
    }

    async void ServerFilters_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null || s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is not { } a) return;
        bool on = !s.ServerFilters.Contains(a.Id);
        s.ServerFilters.Remove(a.Id);
        if (on) s.ServerFilters.Add(a.Id);
        var why = await Sieve.Update(s, a);
        if (why is not null) { s.ServerFilters.Remove(a.Id); if (!on) s.ServerFilters.Add(a.Id); }
        s.Save();
        await Dialogs.Tell(this, why ?? (on ? T("{0}'s filters now run on its server too.", a.Email) : T("{0}'s filters run on this computer only.", a.Email)));
    }

    /// <summary>After Settings: filters changed there go to the servers that run them too.</summary>
    async void SendServerFilters()
    {
        foreach (var a in s.Accounts.Where(a => Sieve.Stale(s, a)).ToList())
            if (await Sieve.Update(s, a) is { } why) SyncStatus.Text = why;
    }

    void PauseAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null || s.Accounts.FirstOrDefault(a => a.Id == menuFolder.AccountId) is not { } a) return;
        a.Paused = !a.Paused;
        s.Save();
        Mailer.Restart(a);
        Mailer.Report(a, a.Paused ? T("Paused") : "");
    }

    void NotifyFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null || Store.Folder(menuFolder.Id) is not { } f) return;
        MailTools.SetNotifies(f, !MailTools.Notifies(f));
        s.Save();
    }

    async void MarkFolderRead_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        var id = menuFolder.Id;
        var list = await Task.Run(() => Store.List([id], "", Store.Quick.Unread));
        Mailer.SetFlag(list, MF.Seen, true);
        Reload(keep: true);
    }

    async void DeleteFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } gone) return;
        if (!await Dialogs.Confirm(this, T("Delete the folder {0}, with the mail in it? It is deleted on the server too, and can't be undone.", gone.Name), T("Delete"), danger: true)) return;
        if (await Mailer.DeleteFolder(gone.Id) is { } error) await Dialogs.Tell(this, error);
    }

    async void RenameFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } f) return;
        if (await Dialogs.Input(this, T("Rename…").TrimEnd('…'), T("Folder name"), f.Name) is not { } name) return;
        if (await Mailer.RenameFolder(f.Id, name) is { } error) await Dialogs.Tell(this, error);
    }

    async void NewFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is not { } at || s.Accounts.FirstOrDefault(a => a.Id == at.AccountId) is not { } account) return;
        if (await Dialogs.Input(this, T("New folder…").TrimEnd('…'), T("Folder name")) is not { } name) return;
        if ((await Mailer.CreateFolder(account, at.IsAccount ? null : at.Path, name)).Error is { } error) await Dialogs.Tell(this, error);
    }

    async void RunFilters_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        int n = await Mailer.RunFilters(menuFolder.Id, s.Rules);
        SyncStatus.Text = n == 0 ? T("No filter matched.") : N(n, "Filters applied to {0} message.", "Filters applied to {0} messages.");
    }

    async void ImportIntoFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = T("Mail files (.eml, .mbox)") });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length > 0) await ImportFiles(paths, menuFolder.Id);
    }

    async Task ImportFiles(string[] files, long folderId)
    {
        if (Store.Folder(folderId) is not { } row || s.Accounts.FirstOrDefault(a => a.Id == row.Account) is not { } acc) return;
        if (acc.Kind == "imap")
        {
            await Dialogs.Tell(this, T("Mail is imported into local folders (a Local Folders account or a POP account). Move messages to a server folder afterwards."));
            return;
        }
        int n = await Task.Run(() =>
        {
            int c = MailLabs.Import.Eml(files.Where(f => f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)), folderId);
            foreach (var f in files.Where(f => !f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))) c += MailLabs.Import.Mbox(f, acc, row.Path);
            return c;
        });
        SyncStatus.Text = N(n, "{0:N0} message imported.", "{0:N0} messages imported.");
    }

    async void EmptyFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null) return;
        if (!await Dialogs.Confirm(this, T("Delete everything in {0} for good? It can't be undone.", menuFolder.Name), T("Empty"), danger: true)) return;
        var id = menuFolder.Id;
        var list = await Task.Run(() => Store.List([id], "", Store.Quick.None));
        Mailer.Delete(list, permanent: true);
    }

    // ---------- window, keys ----------

    void Rail_Changed(object? sender, RoutedEventArgs e)
    {
        // The one just checked: when its event comes, the group hasn't unchecked the one before it yet.
        if (MailView is null || sender is not RadioButton { IsChecked: true } on) return;
        MailView.IsVisible = on == RailMail;
        ContactsView.IsVisible = on == RailContacts;
        CalendarView.IsVisible = on == RailCalendar;
        TasksView.IsVisible = on == RailTasks;
        Motion.Enter(on == RailMail ? MailView : on == RailContacts ? ContactsView : on == RailCalendar ? CalendarView : TasksView, dy: on == RailMail ? 0 : 12);
        if (on == RailContacts) RefreshContacts();
        if (on == RailCalendar) RefreshCalendar();
        if (on == RailTasks) RefreshTasks();
    }

    void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Locked) return;   // no shortcuts behind the lock
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.N: Compose(ComposeMode.New); break;
                case Key.R when shift: Compose(ComposeMode.ReplyAll); break;
                case Key.R: Compose(ComposeMode.Reply); break;
                case Key.L: Compose(ComposeMode.Forward); break;
                case Key.K or Key.F or Key.E: RailMail.IsChecked = true; Search.Focus(); Search.SelectAll(); break;
                case >= Key.D1 and <= Key.D9 when shift:
                    if (!MailView.IsVisible || e.Key - Key.D1 >= s.QuickSteps.Count) return;
                    RunStep(s.QuickSteps[e.Key - Key.D1], Rows());
                    break;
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
        if (e.Key == Key.Escape && Search.IsFocused) { Search.Text = ""; Messages.Focus(); e.Handled = true; return; }
        if (FocusManager?.GetFocusedElement() is TextBox || !MailView.IsVisible) return;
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

    /// <summary>Density, avatars and text sizes (Settings, Appearance).</summary>
    public void ApplyListLook()
    {
        Messages.Classes.Set("dense", s.ListDensity == Density.Compact);
        Messages.Classes.Set("spacious", s.ListDensity == Density.Spacious);
        Messages.Classes.Set("avatars", s.ShowAvatars);
        Resources["FolderScale"] = new Avalonia.Media.ScaleTransform(s.FolderZoom / 100.0, s.FolderZoom / 100.0);
        Resources["ListScale"] = new Avalonia.Media.ScaleTransform(s.ListZoom / 100.0, s.ListZoom / 100.0);
        ShowReaderDark();
        if (Html.Zoom != s.ReaderZoom || Html.Dark != s.ReaderDark)
        {
            Html.Zoom = s.ReaderZoom;
            Html.Dark = s.ReaderDark;
            if (Reader.IsVisible) ShowPage();
        }
        if (bimiShown != (s.BimiLogos, s.SiteIcons)) { bimiShown = (s.BimiLogos, s.SiteIcons); Bimi.Forget(); if (IsLoaded) Reload(keep: true); }   // the rows learn which mail is verified
    }

    (bool, bool) bimiShown;

    void ReaderDark_Click(object? sender, RoutedEventArgs e)
    {
        s.ReaderDark = !s.ReaderDark;
        s.Save();
        ApplyListLook();
    }

    /// <summary>The button says what a press does: a moon for a dark background, a sun for a light one.</summary>
    void ShowReaderDark()
    {
        var tip = s.ReaderDark ? T("Light background") : T("Dark background");
        ReaderDarkButton.Content = s.ReaderDark ? Icons.Sun : Icons.Moon;
        ToolTip.SetTip(ReaderDarkButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(ReaderDarkButton, tip);
    }

    // A company's logo came (Bimi): the rows from that domain, and the reader's sender, show it.
    void LogoArrived(string domain)
    {
        bool From(Msg m) => m.FromAddr.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase);
        foreach (var m in Messages.Items.OfType<Msg>()) if (From(m)) m.Refresh();
        if (current is { } c && From(c))
            RPhoto.Fill = (Avalonia.Media.IBrush?)Conv.AvatarBrush.Convert(c.AvatarPhoto, typeof(object), null, CultureInfo.CurrentCulture);
    }

    // Subject beside the toolbar while at least 320 px remain for it; above it otherwise, so it never wraps word by word.
    void ReaderHead_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        ReaderTools.Measure(Size.Infinity);
        bool narrow = e.NewSize.Width - ReaderTools.DesiredSize.Width < 320;
        var dock = narrow ? Dock.Top : Dock.Right;
        if (DockPanel.GetDock(ReaderTools) == dock) return;
        DockPanel.SetDock(ReaderTools, dock);
        ReaderTools.Margin = narrow ? new Thickness(0, 0, 0, 8) : default;
        ReaderTools.HorizontalAlignment = narrow ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;   // above the subject it wraps when even the row is too narrow
    }

    // A narrow window takes the room from the list, then the sidebar, so the reader keeps its 360 px instead of running
    // past the window's edge. The widths the user chose come back when the window grows again.
    // The room comes from the parent: a grid whose columns want more than it has may report the size it wanted.
    void MailView_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var room = ((Control)MailView.Parent!).Bounds.Width - 68 - MailView.Margin.Right;
        double over = s.SidebarWidth + s.ListWidth + 24 + 360 - room;
        double list = Math.Max(300, s.ListWidth - Math.Max(0, over));
        over -= s.ListWidth - list;
        double side = Math.Max(190, s.SidebarWidth - Math.Max(0, over));
        MailView.ColumnDefinitions[2].Width = new GridLength(list);
        MailView.ColumnDefinitions[0].Width = new GridLength(side);
    }

    void Splitter_DragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        s.SidebarWidth = MailView.ColumnDefinitions[0].ActualWidth;
        s.ListWidth = MailView.ColumnDefinitions[2].ActualWidth;
        s.Save();
    }

    void Notify(string account, List<Msg> items)
    {
        var text = items.Count == 1 ? $"{items[0].Sender}\n{items[0].ShownSubject}" : string.Join("\n", items.Take(3).Select(i => $"{i.Sender}: {i.ShownSubject}")) + (items.Count > 3 ? "\n" + T("…and {0} more", items.Count - 3) : "");
        Desktop.Notify(items.Count == 1 ? T("New mail · {0}", account) : N(items.Count, "{0} new message", "{0} new messages") + " · " + account, text,
            [("default", T("Open")), ("read", T("Mark as read")), ("delete", T("Delete"))],
            key => Dispatcher.UIThread.Post(() =>
            {
                if (key == "read") Mailer.SetFlag(items, MF.Seen, true);
                else if (key == "delete") Mailer.Delete(items);
                else { ShowFromTray(); GoTo(items[0].Folder, items[0].Id); }
            }));
    }

    bool Locked => LockScreen.IsVisible;
    void Lock()
    {
        if (s.LockPin.Length == 0) return;
        LockBox.Text = "";
        LockWrong.IsVisible = false;
        LockScreen.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => LockBox.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }
    void Unlock_Click(object? sender, RoutedEventArgs e)
    {
        if (s.PinMatches(LockBox.Text ?? "")) { LockScreen.IsVisible = false; LockBox.Text = ""; return; }
        LockBox.Text = "";
        LockWrong.IsVisible = true;
    }
    void LockBox_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) Unlock_Click(sender, e); }

    public void ShowFromTray()
    {
        if (!IsVisible) Lock();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        // Maximized, the place to remember is the one it had before (there is no asking where it would go back to).
        if (WindowState == WindowState.Normal) s.Window = [Position.X, Position.Y, ClientSize.Width, ClientSize.Height, 0];
        else if (s.Window is { Length: 5 }) s.Window[4] = WindowState == WindowState.Maximized ? 1 : 0;
        s.Save();
        if (!Quitting && s.CloseToTray && Desktop.HasTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        // Shutdown closes the windows, which comes back here: once is enough (a window never shown, after --tray, would go round for ever).
        if (ending) return;
        ending = true;
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d) d.Shutdown();
    }

    // ---------- settings and import ----------

    async Task OpenSettings()
    {
        await new SettingsWindow(s).ShowDialog(this);
        AfterAccountsChanged();
    }

    async void Settings_Click(object? sender, RoutedEventArgs e) => await OpenSettings();

    void CheckMail_Click(object? sender, RoutedEventArgs e) => Mailer.SyncNow();   // as F5
    async void Import_Click(object? sender, RoutedEventArgs e) => await Import();

    async Task Import()
    {
        if (await new ImportWindow(s).ShowDialog<bool>(this)) AfterAccountsChanged();
        RefreshContacts();
        RefreshCalendar();
    }

    void AfterAccountsChanged()
    {
        s.Save();
        SendServerFilters();
        toolsReady = false;   // the tool views' account pickers
        BuildFolders();
        Reload();
    }
}
