using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A row of the Senders view.</summary>
public sealed record SenderRow(SenderStat S)
{
    public string Name => S.Name.Length > 0 ? S.Name : S.Address;
    /// <summary>The address next to the name (two senders can share a name), as the reader's header shows it.</summary>
    public string OtherAddress => S.Name.Length > 0 ? S.Address : "";
    public string UnreadText => S.Unread > 0 ? S.Unread.ToString("N0", CultureInfo.CurrentCulture) : "";
    // The newest date as the message list writes it.
    public string Line => N(S.Count, "{0:N0} message", "{0:N0} messages") + " · " + Files.Size(S.Size) + " · " + new Msg { Date = S.Newest }.When;
}

/// <summary>A row of the Attachments view (and of a contact card's shared files).</summary>
public sealed record AttachRow(AttachmentRow A)
{
    public string Icon => A.Kind switch
    {
        AttachmentKind.Image => "", AttachmentKind.Pdf => "", AttachmentKind.Document => "", AttachmentKind.Archive => "", _ => "",
    };
    public string Line => (A.FromName.Length > 0 ? A.FromName : A.FromAddr) + (A.Size > 0 ? " · " + Files.Size(A.Size) : "");
    public string When => new Msg { Date = A.Date }.When;
}

/// <summary>What the contact card and the Senders pane show about one address. Stat is set in the Senders view, for the bulk actions.</summary>
public sealed class PersonView(ContactProfile p, SenderStat? stat)
{
    public ContactProfile P => p;
    public SenderStat? Stat => stat;
    public string Name => p.Name.Length > 0 ? p.Name : p.Address;
    public string Address => p.Address;
    public string Initials => Html.Initials(Name);
    public bool IsContact => p.Contact is not null;
    public bool CanAdd => p.Contact is null;
    public bool CanBlock => !p.Blocked;
    public bool IsHeld => p.Held > 0;
    public bool CanAllow => p.Held > 0 && !p.Blocked;
    public string HeldText => N(p.Held, "{0} waiting in Screener", "{0} waiting in Screener");
    public bool IsNewsletter => stat?.Newsletter == true;
    public bool HasStat => stat is not null;
    public string AllCount => stat is null ? "" : N(stat.Count, "{0:N0} message", "{0:N0} messages");
    public string Since => string.Join(" · ", new[]
    {
        p.First is { } f ? T("First message {0}", Day(f)) : "", p.Last is { } l && p.Last != p.First ? T("Last message {0}", Day(l)) : "",
    }.Where(x => x.Length > 0));
    public string Counts => T("{0} received · {1} sent", p.Received, p.Sent);
    public string AllMailText => T("All mail from {0}", Name);
    public bool HasRecent => p.Recent.Count > 0;
    public List<AttachRow> Files { get; } = [.. p.Attachments.Select(a => new AttachRow(a))];
    public bool HasFiles => Files.Count > 0;
    static string Day(DateTimeOffset d) => d.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
}

/// <summary>
/// The mail tools: Screener, Senders (cleanup), Attachments, saved searches, the contact card, safety warnings,
/// notes, mute, blocking and Quick Steps.
/// </summary>
public partial class MainWindow
{
    const long ScreenerView = -7, SendersView = -8, AttachmentsView = -9, SearchesHeader = -99, FirstSearch = -100;
    long toolView;                 // the list card shows messages (0), Senders or Attachments
    SenderSort senderSort = SenderSort.Count;
    AttachmentKind? attachKind;
    IReadOnlyList<(Safety.Level Level, string Text)>? notices;   // the reader page's banners for currentMime
    bool linksOff;
    long? pendingSelect;           // a message to select once its folder's list is in (GoToMessage)
    DateTime searchesCounted;

    static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    void InitTools()
    {
        FillAccountPicker();
        ContactPopup.Closed += (_, _) => ContactCard.Content = null;
        // Opened from the keyboard, Tab goes on inside the card; Esc closes it.
        ContactPopup.Opened += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ContactCard.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
        ContactPopup.KeyDown += (_, e) => { if (e.Key == Key.Escape) { ContactPopup.IsOpen = false; SenderButton.Focus(); e.Handled = true; } };
    }

    void FillAccountPicker()
    {
        AttachAccount.SelectionChanged -= AttachFilter_Changed;
        AttachAccount.ItemsSource = s.Accounts.Select(a => new Choice(a.Title, a.Id)).Prepend(new Choice(T("Every account"), "")).ToList();
        AttachAccount.SelectedIndex = 0;
        AttachAccount.SelectionChanged += AttachFilter_Changed;
    }

    // ---------- the folder tree ----------

    /// <summary>Screener (when on), Senders, Attachments, Tags, and the saved searches under their header.</summary>
    void AddToolNodes()
    {
        if (s.ScreenerOn) roots.Add(new FolderNode { Id = ScreenerView, Name = T(Screener.ViewName), Role = "screener", Unread = Screener.Count() });
        roots.Add(new FolderNode { Id = SendersView, Name = T(Senders.ViewName), Role = "senders" });
        roots.Add(new FolderNode { Id = AttachmentsView, Name = T("Attachments"), Role = "attachments" });
        roots.Add(Tags.Node(s));
        if (s.SavedSearches.Count == 0) return;
        var header = new FolderNode { Id = SearchesHeader, Name = T("Saved searches"), Role = "header" };
        for (int i = 0; i < s.SavedSearches.Count; i++) header.Children.Add(new FolderNode { Id = FirstSearch - i, Name = s.SavedSearches[i].Name, Role = "search" });
        roots.Add(header);
        CountSearches(header.Children);
    }

    string ToolSignature => s.ScreenerOn + "|" + string.Join(",", s.SavedSearches.Select(x => x.Name));

    /// <summary>The saved searches' unread badges: each is a whole search, so off the window's thread and at most every 30 seconds.</summary>
    async void CountSearches(List<FolderNode> nodes)
    {
        searchesCounted = DateTime.Now;
        var list = s.SavedSearches.ToList();
        var counts = await Task.Run(() => list.Select(x => x.Unread()).ToList());
        for (int i = 0; i < Math.Min(nodes.Count, counts.Count); i++) nodes[i].Unread = counts[i];
    }

    void RefreshToolCounts()
    {
        if (roots.FirstOrDefault(r => r.Id == ScreenerView) is { } sc) sc.Unread = Screener.Count();
        if (DateTime.Now - searchesCounted > TimeSpan.FromSeconds(30) && roots.FirstOrDefault(r => r.Id == SearchesHeader) is { } h) CountSearches(h.Children);
    }

    SavedSearch? SearchOf(FolderNode? n) => n is { Id: <= FirstSearch } && FirstSearch - n.Id < s.SavedSearches.Count ? s.SavedSearches[(int)(FirstSearch - n.Id)] : null;

    /// <summary>A section header opens and closes with a click anywhere on it; it is never selected.</summary>
    void FolderHeader_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TreeViewItem { DataContext: FolderNode { Role: "header" } } t || Ancestor<TreeViewItem>(e.OriginalSource as DependencyObject) != t
            || Ancestor<ToggleButton>(e.OriginalSource as DependencyObject) is not null) return;
        t.IsExpanded = !t.IsExpanded;
        e.Handled = true;
    }

    void SaveSearch_Click(object sender, RoutedEventArgs e)
    {
        var text = Search.Text.Trim();
        if (text.Length == 0 || Dialogs.Input(this, T("Save search"), T("Saved search name"), text) is not { Length: > 0 } name) return;
        s.SavedSearches.Add(new SavedSearch { Name = name, Query = text, Quick = Quick });
        s.Save();
        Search.Text = "";
        searchTimer.Stop();
        BuildFolders();
        var id = FirstSearch - (s.SavedSearches.Count - 1);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (All(roots).FirstOrDefault(n => n.Id == id) is { } node) SelectNode(node); });
    }

    void RenameSearch_Click(object sender, RoutedEventArgs e)
    {
        if (SearchOf(menuFolder) is not { } ss || Dialogs.Input(this, ss.Name, T("Saved search name"), ss.Name) is not { Length: > 0 } name) return;
        ss.Name = name;
        s.Save();
        BuildFolders();
    }

    void DeleteSearch_Click(object sender, RoutedEventArgs e)
    {
        if (SearchOf(menuFolder) is not { } ss) return;
        s.SavedSearches.Remove(ss);
        s.Save();
        BuildFolders();
    }

    // ---------- which list the middle card shows ----------

    /// <summary>
    /// Senders and Attachments have lists of their own; there the search box looks among senders or file names.
    /// True when one of them took the reload. A search typed elsewhere is cleared on the way in or out.
    /// </summary>
    bool ReloadTool(int version, ref string search)
    {
        long view = folder is { Id: SendersView or AttachmentsView } f ? f.Id : 0;
        if (view != toolView && search.Length > 0)
        {
            Search.Text = "";
            searchTimer.Stop();
            search = "";
        }
        ShowView(view);
        if (view == SendersView) LoadSenders(version, search);
        else if (view == AttachmentsView) LoadAttachments(version, search);
        return view != 0;
    }

    void ShowView(long view)
    {
        if (view == toolView) return;
        bool senders = view == SendersView, files = view == AttachmentsView, mail = view == 0;
        if (toolView == 0) SetList([], null);
        toolView = view;
        Messages.Visibility = ListTools.Visibility = Vis(mail);
        SenderList.Visibility = SenderSortBar.Visibility = Vis(senders);
        AttachList.Visibility = AttachBar.Visibility = Vis(files);
        SenderList.ItemsSource = null;
        AttachList.ItemsSource = null;
        SearchHint.Text = senders ? T("Search senders") : files ? T("Search file names") : T("Search mail");
        PersonHost.Visibility = Visibility.Collapsed;
        ShowNothing();
        if (senders) ReaderEmptyText.Text = T("Select a sender");
    }

    // ---------- Senders: cleanup by sender ----------

    async void LoadSenders(int version, string filter)
    {
        var sort = senderSort;
        ListLoading();
        var all = await Task.Run(() => Senders.List(null, sort));
        if (version != listVersion) return;
        var rows = all.Where(x => filter.Length == 0 || x.Address.Contains(filter, StringComparison.OrdinalIgnoreCase) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(x => new SenderRow(x)).ToList();
        var keep = (SenderList.SelectedItem as SenderRow)?.S.Address;
        var sv = FindScroll(SenderList);
        var offset = sv?.VerticalOffset ?? 0;
        SenderList.ItemsSource = rows;
        if (keep is not null)
        {
            SenderList.SelectedItem = rows.FirstOrDefault(r => r.S.Address.Equals(keep, StringComparison.OrdinalIgnoreCase));
            if (sv is not null) _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => sv.ScrollToVerticalOffset(offset));
        }
        ListCount.Text = rows.Count > 0 ? rows.Count.ToString("N0") : "";
        ListEmpty.Visibility = Vis(rows.Count == 0);
        ListSkeleton.Hide(SenderList);
    }

    void SenderSort_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { Tag: string t }) return;
        senderSort = Enum.Parse<SenderSort>(t);
        Reload();
    }

    async void SenderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SenderList.SelectedItem is not SenderRow r)
        {
            PersonHost.Visibility = Visibility.Collapsed;
            ReaderEmpty.Visibility = Visibility.Visible;
            return;
        }
        var p = await Task.Run(() => Senders.Profile(r.S.Address));
        if (!ReferenceEquals(SenderList.SelectedItem, r)) return;
        PersonPane.Content = new PersonView(p, r.S);
        ReaderEmpty.Visibility = Reader.Visibility = Visibility.Collapsed;
        PersonHost.Visibility = Visibility.Visible;
    }

    // ---------- the contact card (reader) and the Senders pane: one template, these handlers ----------

    /// <summary>
    /// The subject needs room to read: beside the toolbar while at least 320 px are left for it, else the toolbar takes
    /// its own row above (right-aligned) and the subject the whole width. Switched only across the threshold.
    /// </summary>
    void ReaderHead_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        ReaderTools.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        bool narrow = e.NewSize.Width - ReaderTools.DesiredSize.Width < 320;
        var dock = narrow ? Dock.Top : Dock.Right;
        if (DockPanel.GetDock(ReaderTools) == dock) return;
        DockPanel.SetDock(ReaderTools, dock);
        ReaderTools.Margin = narrow ? new Thickness(0, 0, 0, 8) : new Thickness(0);
        ReaderTools.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;   // above the subject it wraps when even the row is too narrow
    }

    async void Sender_Click(object sender, RoutedEventArgs e)
    {
        if (current is not { OutboxId: 0 } m) return;
        // In Sent and Drafts the sender is you: the card is about who it went to.
        var addr = m.FromAddr;
        if (Store.Folder(m.Folder)?.Role is "sent" or "drafts" && InternetAddressList.TryParse(m.To, out var to) && to.Mailboxes.FirstOrDefault() is { } first) addr = first.Address;
        var p = await Task.Run(() => Senders.Profile(addr));
        if (current != m) return;
        ContactCard.Content = new PersonView(p, null);
        ContactPopup.IsOpen = true;
    }

    static PersonView? PersonOf(object sender) => (sender as FrameworkElement)?.DataContext as PersonView;

    /// <summary>Reads the profile again after something about the person changed, in whichever place shows it.</summary>
    async void RefreshPerson(PersonView old)
    {
        var p = await Task.Run(() => Senders.Profile(old.Address));
        var fresh = new PersonView(p, old.Stat is null ? null : old.Stat with { Blocked = p.Blocked });
        if (ContactCard.Content == old) ContactCard.Content = fresh;
        if (PersonPane.Content == old) PersonPane.Content = fresh;
    }

    void Person_Write(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        ContactPopup.IsOpen = false;
        Compose(ComposeMode.New, new MailboxAddress(v.P.Name, v.Address).ToString());
    }

    void Person_AddContact(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        try { Store.SaveContact(new Contact { Name = v.P.Name, Email = v.Address }); }
        catch (Microsoft.Data.Sqlite.SqliteException) { Dialogs.Tell(this, T("Another contact already has this address.")); return; }
        RefreshPerson(v);
    }

    void Person_Allow(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        Screener.Approve(v.Address);
        s.Save();
        RefreshPerson(v);
    }

    void Person_Block(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        ContactPopup.IsOpen = false;   // the card would cover the question
        if (Block(v.Address)) RefreshPerson(v);
    }

    void Person_Unblock(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        Senders.Unblock(v.Address);
        s.Save();
        RefreshPerson(v);
        if (toolView == SendersView) Reload(keep: true);
    }

    void Person_AllMail(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        ContactPopup.IsOpen = false;
        RailMail.IsChecked = true;
        if (toolView != 0 && All(roots).FirstOrDefault(n => n.Role == "inbox") is { } inbox) SelectNode(inbox);
        Search.Text = "from:" + v.Address;
    }

    void Person_Open(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Msg m) return;
        ContactPopup.IsOpen = false;
        GoToMessage(m.Id);
    }

    void Person_File(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is AttachRow r) OpenAttachRow(r);
    }

    async void Person_ArchiveAll(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        var msgs = await Task.Run(() => Senders.Messages(v.Address));
        _ = Mailer.Archive(msgs);
    }

    async void Person_ReadAll(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        var msgs = await Task.Run(() => Senders.Messages(v.Address));
        Mailer.SetFlag(msgs, MF.Seen, true);
    }

    async void Person_DeleteAll(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        var msgs = await Task.Run(() => Senders.Messages(v.Address));
        if (msgs.Count == 0) return;
        // Like the Delete key: where an account has no Trash, it is for good.
        bool permanent = msgs.Select(m => m.Folder).Distinct().Any(f => Store.Folder(f) is { } row && Store.FolderByRole(row.Account, "trash") is null);
        var question = permanent ? N(msgs.Count, "Delete this {0} message for good? It can't be undone.", "Delete these {0} messages for good? It can't be undone.")
            : msgs.Count == 1 ? T("Delete the message from {0}?", v.Name) : T("Delete all {0} messages from {1}?", msgs.Count.ToString("N0"), v.Name);
        if (!Dialogs.Confirm(this, question, T("Delete"), danger: true)) return;
        Mailer.Delete(msgs);
    }

    async void Person_Unsubscribe(object sender, RoutedEventArgs e)
    {
        if (PersonOf(sender) is not { } v) return;
        var newest = await Task.Run(() => Senders.Messages(v.Address).FirstOrDefault());
        if (newest is null || Mailer.AccountOf(newest.Folder) is not { } a) return;
        if (!Dialogs.Confirm(this, T("Unsubscribe from {0}? They'll be asked to stop sending to {1}.", v.Name, a.Email), T("Unsubscribe"))) return;
        var said = await Senders.Unsubscribe(v.Address);
        Dialogs.Tell(this, said ?? T("Their newest message couldn't be downloaded. Try again when you're online."));
    }

    /// <summary>Opens a message where it lives: its folder in the tree, the row in the list (inside its conversation).</summary>
    void GoToMessage(long id)
    {
        if (Store.Message(id) is not { } m || All(roots).FirstOrDefault(n => n.Id == m.Folder) is not { } node) return;
        RailMail.IsChecked = true;
        pendingSelect = id;
        if (Search.Text.Length > 0) { Search.Text = ""; searchTimer.Stop(); }
        if (folder == node) Reload(); else SelectNode(node);
    }

    void SelectPending(List<Msg> list)
    {
        if (pendingSelect is not { } id) return;
        pendingSelect = null;
        if (list.FirstOrDefault(r => (r.Members ?? [r]).Any(x => x.Id == id)) is not { } row)
        {
            if (Store.Message(id) is { } hidden) Show(hidden);   // a filter or a tab keeps it out of the list: opened all the same
            return;
        }
        Messages.SelectedItem = row;
        Messages.ScrollIntoView(row);
        if (row.Id != id && row.Members?.FirstOrDefault(x => x.Id == id) is { } exact) Show(exact);
    }

    // ---------- Attachments ----------

    async void LoadAttachments(int version, string name)
    {
        var kind = attachKind;
        var from = AttachFrom.Text.Trim();
        var account = AttachAccount.SelectedValue as string is { Length: > 0 } a ? a : null;
        ListLoading();
        var rows = await Task.Run(() => AttachmentIndex.Find(account, 0, kind, from, null, name).Select(x => new AttachRow(x)).ToList());
        if (version != listVersion) return;
        AttachList.ItemsSource = rows;
        ListCount.Text = rows.Count > 0 ? rows.Count.ToString("N0") : "";
        ListEmpty.Visibility = Vis(rows.Count == 0);
        ListSkeleton.Hide(AttachList);
    }

    void AttachFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton { Tag: string t }) attachKind = t == "0" ? null : (AttachmentKind)int.Parse(t);
        Reload();
    }

    void AttachList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AttachList.SelectedItem is AttachRow r && Store.Message(r.A.MessageId) is { } m) Show(m);
    }

    void AttachList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is AttachRow r) OpenAttachRow(r);
    }

    void AttachList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || AttachList.SelectedItem is not AttachRow r) return;
        OpenAttachRow(r);
        e.Handled = true;
    }

    void AttachRowOpen_Click(object sender, RoutedEventArgs e) { if (AttachList.SelectedItem is AttachRow r) OpenAttachRow(r); }
    void AttachRowShow_Click(object sender, RoutedEventArgs e) { if (AttachList.SelectedItem is AttachRow r) GoToMessage(r.A.MessageId); }

    async void AttachRowSave_Click(object sender, RoutedEventArgs e)
    {
        if (AttachList.SelectedItem is not AttachRow r || await PartOf(r) is not { } part) return;
        var d = new SaveFileDialog { FileName = Files.Safe(r.A.Name) };
        if (d.ShowDialog(this) == true) Files.Save(part, d.FileName);
    }

    async void OpenAttachRow(AttachRow r)
    {
        if (await PartOf(r) is { } part) OpenAttachment(new AttachmentItem(r.A.Name, part));
    }

    /// <summary>The file inside its message, as the reader's attachment list has it (opened and saved by the same code).</summary>
    static async Task<MimeEntity?> PartOf(AttachRow r)
    {
        if (Store.Message(r.A.MessageId) is not { } m) return null;
        try { return await Mailer.LoadBody(m) is { } mime ? AttachmentIndex.Part(mime, r.A.Part) : null; }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException or MailKit.CommandException or OperationCanceledException) { return null; }
    }

    // ---------- the reader: Screener bar, safety, note ----------

    /// <summary>Phishing and misdirection warnings for the page's banners; links go dead while a serious one stands.</summary>
    async Task CheckSafety(Msg m, MimeMessage mime)
    {
        notices = null;
        linksOff = false;
        LinksBanner.Visibility = Visibility.Collapsed;
        var role = Store.Folder(m.Folder)?.Role;
        if (m.OutboxId > 0 || role is "sent" or "drafts") return;   // your own mail
        var found = await Task.Run(() => Safety.Check(mime, null, m.Id));
        if (current != m) return;
        notices = Safety.Notices(found);
        linksOff = found.Any(w => w.Level == Safety.Level.Danger && w.Kind is Safety.Kind.Link or Safety.Kind.NameAddress or Safety.Kind.Lookalike);
        LinksBanner.Visibility = Vis(linksOff && role != "spam");   // Spam says so already
    }

    void LinksOn_Click(object sender, RoutedEventArgs e)
    {
        linksOff = false;
        LinksBanner.Visibility = Visibility.Collapsed;
    }

    void ShowTools(Msg m)
    {
        ContactPopup.IsOpen = false;
        notices = null;
        linksOff = false;
        LinksBanner.Visibility = Visibility.Collapsed;
        ScreenerBanner.Visibility = Vis(m.OutboxId == 0 && Screener.IsHeld(m.Id));
        ShowNote(m);
    }

    void ShowNote(Msg m)
    {
        var note = m.OutboxId == 0 ? MessageNotes.Get(m) : null;
        NoteText.Text = note ?? "";
        NoteBox.Visibility = Vis(note is { Length: > 0 });
    }

    void ScreenerAllow_Click(object sender, RoutedEventArgs e)
    {
        if (current is null) return;
        Screener.Approve(current.FromAddr);
        s.Save();
        ScreenerBanner.Visibility = Visibility.Collapsed;
    }

    void ScreenerBlock_Click(object sender, RoutedEventArgs e)
    {
        if (current is null) return;
        Screener.Block(current.FromAddr);
        s.Save();
        ScreenerBanner.Visibility = Visibility.Collapsed;
    }

    /// <summary>The message a menu item is about: the list's row for the list's menu, the open one for the reader's.</summary>
    Msg? TargetOf(object sender) => (sender as MenuItem)?.Parent == Messages.ContextMenu ? Messages.SelectedItem as Msg : current;

    void Note_Click(object sender, RoutedEventArgs e)
    {
        if (TargetOf(sender) is not { OutboxId: 0 } m || Dialogs.EditNote(this, MessageNotes.Get(m) ?? "") is not { } text) return;
        MessageNotes.Set(m, text);   // empty deletes it
        if (m == current) ShowNote(m);
    }

    void Mute_Click(object sender, RoutedEventArgs e)
    {
        var rows = (sender as MenuItem)?.Parent == Messages.ContextMenu ? Messages.SelectedItems.Cast<Msg>().ToList() : current is null ? [] : [current];
        rows = rows.Where(r => r.OutboxId == 0).ToList();
        if (rows.Count == 0) return;
        bool unmute = rows.All(Mute.Is);
        foreach (var r in rows) { if (unmute) Mute.Remove(r); else Mute.Add(r); }
    }

    void BlockSender_Click(object sender, RoutedEventArgs e) { if (TargetOf(sender) is { } m) Block(m.FromAddr); }
    void BlockDomain_Click(object sender, RoutedEventArgs e) { if (TargetOf(sender) is { } m && DomainOf(m.FromAddr) is { } d) Block(d); }

    /// <summary>"@company.com", not for the big mail providers (that would block everyone there).</summary>
    static string? DomainOf(string addr) =>
        addr.LastIndexOf('@') is var at and > 0 && addr[(at + 1)..] is { Length: > 0 } d && !Safety.FreeMail.Contains(d, StringComparer.OrdinalIgnoreCase) ? "@" + d : null;

    bool Mine(string addr) => s.Accounts.Any(a => a.Email.Equals(addr, StringComparison.OrdinalIgnoreCase));

    bool Block(string entry)
    {
        if (entry.Length == 0 || !Dialogs.Confirm(this, s.BlockedToSpam
                ? T("Block {0}? Their mail goes to Spam, including what is already here.", entry)
                : T("Block {0}? Their mail goes to Trash, including what is already here.", entry), T("Block"), danger: true)) return false;
        Senders.Block(entry);
        s.Save();
        return true;
    }

    /// <summary>The note, mute and block entries of a menu, for the message they are about.</summary>
    void UpdateToolMenu(Msg? m, MenuItem note, MenuItem mute, MenuItem block, MenuItem blockDomain, bool single)
    {
        bool real = m is { OutboxId: 0 };
        note.Visibility = Vis(real && single);
        if (real && single) note.Header = MessageNotes.Get(m!) is { Length: > 0 } ? T("Edit note…") : T("Add note…");
        mute.Visibility = Vis(real);
        if (real) mute.Header = Mute.Is(m!) ? T("Unmute conversation") : T("Mute conversation");
        bool other = real && !Mine(m!.FromAddr) && !MailTools.IsBlocked(m.FromAddr);
        block.Visibility = Vis(other);
        var domain = other ? DomainOf(m!.FromAddr) : null;
        blockDomain.Visibility = Vis(domain is not null);
        if (domain is not null) blockDomain.Header = T("Block everyone at {0}", domain);
    }

    void ReaderMore_Opened(object sender, RoutedEventArgs e)
    {
        ReaderReadMenu.Header = ReadMarker.Label(ReadTargets());
        ReaderTranslateMenu.Header = translated is null ? T("Translate") : T("Show original");
        UpdateToolMenu(current, ReaderNoteMenu, ReaderMuteMenu, ReaderBlockMenu, ReaderBlockDomainMenu, true);
    }

    // ---------- Quick Steps ----------

    void FillQuickSteps(ItemsControl menu, Func<List<Msg>> targets)
    {
        menu.Items.Clear();
        for (int i = 0; i < s.QuickSteps.Count; i++)
        {
            var q = s.QuickSteps[i];
            var item = new MenuItem { Header = q.Name, InputGestureText = i < 9 ? "Ctrl+Shift+" + (i + 1) : "" };
            item.Click += (_, _) => RunQuickStep(q, targets());
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = T("Manage quick steps…") };
        manage.Click += (_, _) => { new SettingsWindow(s, tab: "Quick steps") { Owner = this }.ShowDialog(); AfterAccountsChanged(); };
        menu.Items.Add(manage);
    }

    List<Msg> SelectedOrOpen() => Selected() is { Count: > 0 } sel ? sel : current is null ? [] : [current];

    void QuickStepsButton_Click(object sender, RoutedEventArgs e)
    {
        FillQuickSteps(((Button)sender).ContextMenu, SelectedOrOpen);
        More_Click(sender, e);   // opens the menu under the button, as More does
    }

    void RunQuickStepAt(int i) { if (i < s.QuickSteps.Count) RunQuickStep(s.QuickSteps[i], SelectedOrOpen()); }

    async void RunQuickStep(QuickStep q, List<Msg> sel)
    {
        sel = sel.Where(m => m.OutboxId == 0).ToList();
        if (sel.Count == 0 || q.Actions.Count == 0) return;
        // Delete from Trash or Spam (or with no Trash) is for good, as with the Delete key.
        if (q.Actions.Any(a => a.Kind == Act.Delete) && sel.Any(m => Store.Folder(m.Folder) is { } f && (f.Role is "trash" or "spam" || Store.FolderByRole(f.Account, "trash") is null))
            && !Dialogs.Confirm(this, sel.Count == 1 ? T("Delete this message for good? It can't be undone.")
                : N(sel.Count, "Delete this {0} message for good? It can't be undone.", "Delete these {0} messages for good? It can't be undone."), T("Delete"), danger: true)) return;
        bool stays = true;
        var moved = await Mailer.Moved(sel, async () => stays = await q.Apply(sel));
        if (stays) RefreshRows();
        else Remove(sel);
        ShowMoved(moved);
    }
}
