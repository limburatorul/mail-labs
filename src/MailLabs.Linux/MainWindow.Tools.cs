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

/// <summary>One row of the senders view.</summary>
public sealed class SenderRow(SenderStat s)
{
    public SenderStat S { get; } = s;
    public string Shown => S.Name.Length > 0 ? S.Name : S.Address;
    public string Initials => Html.Initials(Shown);
    public string CountText => S.Count.ToString("N0", CultureInfo.CurrentCulture);
    public string UnreadText => S.Unread > 0 ? S.Unread.ToString("N0", CultureInfo.CurrentCulture) : "";
    public bool Blocked => S.Blocked;
}

/// <summary>
/// The mail tools (core: Tools.cs, Screener.cs, Senders.cs, Safety.cs, AttachmentIndex.cs): the Screener, notes, muted
/// conversations, blocking, Quick Steps, saved searches, templates from the main window, the contact pane, and the
/// senders and attachments views.
/// </summary>
public partial class MainWindow
{
    // ---------- the reader: held, note, muted ----------

    void ShowTools(Msg m)
    {
        bool real = m.OutboxId == 0;
        var note = real ? MessageNotes.Get(m) : null;
        NoteText.Text = note ?? "";
        NoteBox.IsVisible = note is not null;
        NoteButton.IsVisible = real;
        ToolTip.SetTip(NoteButton, note is null ? T("Add note…") : T("Edit note…"));
        HeldBanner.IsVisible = real && s.ScreenerOn && Screener.IsHeld(m.Id);
        MutedPill.IsVisible = real && Mute.Is(m);
        ProfileButton.IsEnabled = real && m.FromAddr.Length > 0;
        ProfilePopup.IsOpen = false;
    }

    void LinksOn_Click(object? sender, RoutedEventArgs e) { linksOff = false; LinksBanner.IsVisible = false; }

    async void ReaderNote_Click(object? sender, RoutedEventArgs e) { if (current is { OutboxId: 0 } m) await EditNote(m); }
    async void Note_Click(object? sender, RoutedEventArgs e) { if (Rows().FirstOrDefault() is { OutboxId: 0 } m) await EditNote(m); }

    async Task EditNote(Msg m)
    {
        var text = await Dialogs.EditNote(this, MessageNotes.Get(m));
        if (text is null) return;
        MessageNotes.Set(m, text);   // empty deletes it
        if (Messages.ItemsSource is List<Msg> list) foreach (var r in list.Where(r => r.Id == m.Id)) r.HasNote = text.Length > 0;
        if (current is not null && current.Id == m.Id) ShowTools(current);
    }

    void Mute_Click(object? sender, RoutedEventArgs e) { var rows = Rows(); SetMuted(rows, !rows.All(r => r.Muted)); }
    void ReaderMute_Click(object? sender, RoutedEventArgs e) { if (current is not null) SetMuted([current], !Mute.Is(current)); }

    void SetMuted(List<Msg> rows, bool on)
    {
        foreach (var r in rows.Where(r => r.OutboxId == 0)) { if (on) Mute.Add(r); else Mute.Remove(r); }
        if (current is not null) MutedPill.IsVisible = current.OutboxId == 0 && Mute.Is(current);
    }

    void ReaderMore_Opening(object? sender, EventArgs e)
    {
        ReaderReadMenu.Header = ReadMarker.Label(ReadTargets());
        ReaderTranslateMenu.Header = translated is null ? T("Translate") : T("Show original");
        bool real = current is { OutboxId: 0 };
        ReaderMuteMenu.IsVisible = ReaderStepsMenu.IsVisible = real;
        ReaderBlockMenu.IsVisible = real && current!.FromAddr.Length > 0;
        if (!real) return;
        ReaderMuteMenu.Header = Mute.Is(current!) ? T("Unmute conversation") : T("Mute conversation");
        ReaderBlockMenu.Header = MailTools.IsBlocked(current!.FromAddr) ? T("Unblock") : T("Block sender");
        var msg = current!;
        ReaderStepsMenu.ItemsSource = StepItems(() => [msg]);
    }

    /// <summary>The message menu's tools for the chosen rows.</summary>
    void ToolsMenu(List<Msg> rows)
    {
        var first = rows.FirstOrDefault();
        bool real = first is { OutboxId: 0 };
        NoteMenu.IsVisible = MuteMenu.IsVisible = QuickStepsMenu.IsVisible = real;
        var senders = rows.Select(r => r.FromAddr.ToLowerInvariant()).Distinct().Count();
        BlockMenu.IsVisible = BlockDomainMenu.IsVisible = false;
        if (!real) return;
        NoteMenu.Header = first!.HasNote ? T("Edit note…") : T("Add note…");
        MuteMenu.Header = rows.All(r => r.Muted) ? T("Unmute conversation") : T("Mute conversation");
        QuickStepsMenu.ItemsSource = StepItems(() => rows);
        if (senders != 1 || first.FromAddr.Length == 0) return;
        bool blocked = MailTools.IsBlocked(first.FromAddr);
        BlockMenu.IsVisible = true;
        BlockMenu.Header = blocked ? T("Unblock") : T("Block sender");
        if (!blocked && BlockableDomain(first.FromAddr) is { } domain)
        {
            BlockDomainMenu.IsVisible = true;
            BlockDomainMenu.Header = T("Block everyone at {0}", domain);
        }
    }

    // ---------- blocking ----------

    /// <summary>"@company.com" for a sender's domain, but not for a mail provider's or one of the user's own.</summary>
    string? BlockableDomain(string addr)
    {
        int at = addr.LastIndexOf('@');
        if (at <= 0 || at == addr.Length - 1) return null;
        var d = addr[(at + 1)..].ToLowerInvariant();
        if (Safety.FreeMail.Contains(d) || s.Accounts.Any(a => a.Email.EndsWith("@" + d, StringComparison.OrdinalIgnoreCase))) return null;
        return "@" + d;
    }

    async void Block_Click(object? sender, RoutedEventArgs e) { if (Rows().FirstOrDefault() is { } r) await ToggleBlock(r.FromAddr); }
    async void BlockDomain_Click(object? sender, RoutedEventArgs e) { if (Rows().FirstOrDefault() is { } r && BlockableDomain(r.FromAddr) is { } d) await ToggleBlock(d); }
    async void ReaderBlock_Click(object? sender, RoutedEventArgs e) { if (current is not null) await ToggleBlock(current.FromAddr); }

    /// <summary>Unblocks a blocked address; otherwise, once confirmed, blocks it: its mail here and to come goes to Trash (or Spam).</summary>
    async Task<bool> ToggleBlock(string entry, bool ask = true)
    {
        if (entry.Length == 0) return false;
        var covering = s.Blocked.Where(b => b.Trim().Equals(entry, StringComparison.OrdinalIgnoreCase) || MailTools.Covers(b.Trim(), entry)).ToList();
        if (covering.Count > 0)   // blocked by address or by its domain: both come off
        {
            foreach (var b in covering) Senders.Unblock(b);
            s.Save();
            return true;
        }
        if (ask && !await Dialogs.Confirm(this, s.BlockedToSpam ? T("Block {0}? Mail from them goes to Spam, now and in the future.", entry)
                : T("Block {0}? Mail from them goes to Trash, now and in the future.", entry), T("Block"), danger: true)) return false;
        // The rows that were drawn go at once; the others (their sender not read yet) with the reload the move brings.
        var theirs = (Messages.ItemsSource as List<Msg> ?? []).Where(r => (r.Members ?? [r]).Any(m => !m.Wordless && MailTools.Covers(entry, m.FromAddr))).ToList();
        Senders.Block(entry);
        s.Save();
        if (theirs.Count > 0) Remove([.. theirs.SelectMany(r => r.Members ?? [r])]);
        RefreshFolders();
        return true;
    }

    // ---------- the Screener ----------

    void HeldAllow_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null) return;
        Screener.Approve(current.FromAddr);
        s.Save();
        HeldBanner.IsVisible = false;
        if (folder?.Id == ScreenerView) RemoveFrom(current.FromAddr);
        RefreshFolders();
    }

    async void HeldBlock_Click(object? sender, RoutedEventArgs e)
    {
        if (current is null) return;
        var addr = current.FromAddr;
        await ToggleBlock(addr, ask: false);   // the bar is the question already
        RemoveFrom(addr);
    }

    void RemoveFrom(string addr)
    {
        if (Messages.ItemsSource is List<Msg> list) Remove([.. list.SelectMany(r => r.Members ?? [r]).Where(m => !m.Wordless && MailTools.Covers(addr, m.FromAddr))]);
    }

    // ---------- Quick Steps ----------

    List<Control> StepItems(Func<List<Msg>> rows)
    {
        var items = new List<Control>();
        for (int i = 0; i < s.QuickSteps.Count; i++)
        {
            var step = s.QuickSteps[i];
            var item = new MenuItem { Header = step.Name, InputGesture = i < 9 ? new KeyGesture(Key.D1 + i, KeyModifiers.Control | KeyModifiers.Shift) : null };
            item.Click += (_, _) => RunStep(step, rows());
            items.Add(item);
        }
        if (items.Count > 0) items.Add(new Separator());
        var manage = new MenuItem { Header = T("Manage quick steps…") };
        manage.Click += async (_, _) => { await new SettingsWindow(s, tab: "Quick steps").ShowDialog(this); AfterAccountsChanged(); };
        items.Add(manage);
        return items;
    }

    void QuickSteps_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Msg row } c) return;
        new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, ItemsSource = StepItems(() => [row]) }.ShowAt(c);
    }

    async void RunStep(QuickStep step, List<Msg> rows)
    {
        var msgs = rows.SelectMany(r => r.Members ?? [r]).Where(m => m.OutboxId == 0).ToList();
        if (msgs.Count == 0 || step.Actions.Count == 0) return;
        // Delete ends the chain like Move and Spam; in Trash or Spam (or with no Trash) it is for good, as with the Delete key.
        var ends = step.Actions.FirstOrDefault(a => a.Kind is Act.Move or Act.Delete or Act.Spam or Act.NotSpam or Act.Stop);
        bool permanent = ends?.Kind == Act.Delete && msgs.Any(m => Store.Folder(m.Folder) is { } f && (f.Role is "trash" or "spam" || Store.FolderByRole(f.Account, "trash") is null));
        if (permanent && !await Dialogs.Confirm(this, msgs.Count == 1 ? T("Delete this message for good? It can't be undone.")
            : N(msgs.Count, "Delete this {0} message for good? It can't be undone.", "Delete these {0} messages for good? It can't be undone."), T("Delete"), danger: true)) return;
        bool stays = true;
        var moved = await Mailer.Moved(msgs, async () => stays = await step.Apply(msgs));
        if (stays) { foreach (var r in rows) { r.Color = ColorRule.Of(r); r.Refresh(); } }
        else Remove(msgs);
        ShowMoved(moved);
    }

    // ---------- saved searches ----------

    SavedSearch? SavedSearchOf(long id) => id <= SearchBase && SearchBase - id < s.SavedSearches.Count ? s.SavedSearches[(int)(SearchBase - id)] : null;

    Store.Quick Chips =>
        (QuickUnread.IsChecked == true ? Store.Quick.Unread : 0) | (QuickFlagged.IsChecked == true ? Store.Quick.Flagged : 0) | (QuickAttach.IsChecked == true ? Store.Quick.Attachments : 0);

    /// <summary>"Save search…" shows for a search, or for quick filters on a folder.</summary>
    void UpdateSaveSearch()
    {
        bool show = (Search.Text ?? "").Trim().Length > 0 || (Chips != 0 && folder is { Id: >= 0 });
        SaveSearchButton.IsVisible = show;
        Search.Padding = new Thickness(34, 6, show ? 34 : 10, 6);
    }

    async void SaveSearch_Click(object? sender, RoutedEventArgs e)
    {
        var text = (Search.Text ?? "").Trim();
        var name = await Dialogs.Input(this, T("Saved searches"), T("Saved search name"), text.Length > 0 ? text : folder?.Name ?? "");
        if (string.IsNullOrWhiteSpace(name)) return;
        var ss = new SavedSearch { Name = name, Query = text, Quick = Chips };
        if (text.Length == 0 && folder is not null)   // quick filters alone: in the folder they were used in (a search looks everywhere)
        {
            if (folder.Id > 0 && Store.Folder(folder.Id) is { } row) ss.Folder = row.Account + "|" + row.Path;
            else if (folder.IsAccount) ss.AccountId = folder.AccountId;
        }
        s.SavedSearches.Add(ss);
        s.Save();
        Search.Text = "";
        QuickUnread.IsChecked = QuickFlagged.IsChecked = QuickAttach.IsChecked = false;
        var id = SearchBase - (s.SavedSearches.Count - 1);
        BuildFolders();
        Dispatcher.UIThread.Post(() => Folders.SelectedItem = All(roots).FirstOrDefault(n => n.Id == id), DispatcherPriority.Background);
    }

    async void SearchRename_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null || SavedSearchOf(menuFolder.Id) is not { } ss) return;
        var name = await Dialogs.Input(this, T("Saved searches"), T("Saved search name"), ss.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        ss.Name = name;
        s.Save();
        BuildFolders();
    }

    async void SearchDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (menuFolder is null || SavedSearchOf(menuFolder.Id) is not { } ss) return;
        if (!await Dialogs.Confirm(this, T("Delete the saved search {0}? The mail in it stays where it is.", ss.Name), T("Delete"), danger: true)) return;
        s.SavedSearches.Remove(ss);
        s.Save();
        if (folder?.Id <= SearchBase) folder = null;   // the ids after it move up: start from the inbox
        BuildFolders();
    }

    int searchCounts;
    bool searchCountsDirty;

    /// <summary>The saved searches' unread badges: each is a whole search, so off the window's thread and only after mail changed.</summary>
    async void UpdateSearchCounts()
    {
        searchCountsDirty = false;
        var nodes = All(roots).Where(n => n.Id <= SearchBase).Select(n => (Node: n, Search: SavedSearchOf(n.Id))).Where(x => x.Search is not null).ToList();
        if (nodes.Count == 0) return;
        var v = ++searchCounts;
        var counts = await Task.Run(() => nodes.Select(x => x.Search!.Unread()).ToList());
        if (v != searchCounts) return;
        for (int i = 0; i < nodes.Count; i++) nodes[i].Node.Unread = counts[i];
    }

    // ---------- templates ----------

    void NewFromTemplate_Click(object? sender, RoutedEventArgs e)
    {
        var items = new List<Control>();
        foreach (var t in s.MessageTemplates)
        {
            var item = new MenuItem { Header = t.Name };
            item.Click += (_, _) => Compose(ComposeMode.New, template: t);
            items.Add(item);
        }
        items.Add(new Separator());
        var manage = new MenuItem { Header = T("Manage templates…") };
        manage.Click += async (_, _) => { await new SettingsWindow(s, tab: "Templates").ShowDialog(this); AfterAccountsChanged(); };
        items.Add(manage);
        new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft, ItemsSource = items }.ShowAt(NewFromTemplate);
    }

    // ---------- the contact pane ----------

    ContactProfile? profile;

    async void Profile_Click(object? sender, RoutedEventArgs e)
    {
        if (current is not { OutboxId: 0, FromAddr.Length: > 0 } m) return;
        await LoadProfile(m.FromAddr);
        if (current == m) ProfilePopup.IsOpen = true;
    }

    async Task LoadProfile(string addr)
    {
        var p = await Task.Run(() => Senders.Profile(addr));
        profile = p;
        var culture = CultureInfo.CurrentCulture;
        var name = p.Name.Length > 0 ? p.Name : p.Address;
        PInitials.Text = Html.Initials(name);
        PName.Text = name;
        PAddr.Text = p.Address;
        PBlockedChip.IsVisible = p.Blocked;
        PAllowedChip.IsVisible = p.Allowed && !p.Blocked;
        PHeldChip.IsVisible = p.Held > 0;
        PHeldText.Text = N(p.Held, "{0} message waiting in Screener", "{0} messages waiting in Screener");
        PCounts.Text = T("{0} received · {1} sent", p.Received, p.Sent);
        PDates.Text = p.First is { } first ? T("First message {0}", first.ToLocalTime().ToString("d", culture))
            + (p.Last is { } last && last.Date != first.Date ? " · " + T("Last message {0}", last.ToLocalTime().ToString("d", culture)) : "") : "";
        PAddButton.IsVisible = p.Contact is null;
        PAllowButton.IsVisible = p.Held > 0 && !p.Blocked;
        PBlockButton.Content = p.Blocked ? T("Unblock") : T("Block");
        PAllMail.Content = T("All mail from {0}", name);
        PRecent.ItemsSource = p.Recent;
        PRecentLabel.IsVisible = PRecent.IsVisible = p.Recent.Count > 0;
        PFiles.ItemsSource = p.Attachments;
        PFilesLabel.IsVisible = PFiles.IsVisible = p.Attachments.Count > 0;
    }

    void ProfileWrite_Click(object? sender, RoutedEventArgs e)
    {
        if (profile is not { } p) return;
        ProfilePopup.IsOpen = false;
        Compose(ComposeMode.New, new MailboxAddress(p.Name, p.Address).ToString());
    }

    async void ProfileAdd_Click(object? sender, RoutedEventArgs e)
    {
        if (profile is not { } p) return;
        Store.SaveContact(new Contact { Name = p.Name, Email = p.Address });
        RefreshContacts();
        await LoadProfile(p.Address);
    }

    async void ProfileAllow_Click(object? sender, RoutedEventArgs e)
    {
        if (profile is not { } p) return;
        Screener.Approve(p.Address);
        s.Save();
        if (current is not null && MailTools.Covers(p.Address, current.FromAddr)) HeldBanner.IsVisible = false;
        if (folder?.Id == ScreenerView) RemoveFrom(p.Address);
        RefreshFolders();
        await LoadProfile(p.Address);
    }

    async void ProfileBlock_Click(object? sender, RoutedEventArgs e)
    {
        if (profile is not { } p) return;
        ProfilePopup.IsOpen = false;   // the question comes in its own window
        if (await ToggleBlock(p.Address) && current is not null) ShowTools(current);
    }

    void ProfileAllMail_Click(object? sender, RoutedEventArgs e)
    {
        if (profile is not { } p) return;
        ProfilePopup.IsOpen = false;
        ShowSearch("from:" + p.Address);
    }

    void ProfileRecent_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PRecent.SelectedItem is not Msg m) return;
        PRecent.SelectedItem = null;
        ProfilePopup.IsOpen = false;
        GoTo(m.Folder, m.Id);
    }

    async void ProfileFile_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PFiles.SelectedItem is not AttachmentRow row) return;
        PFiles.SelectedItem = null;
        if (!await OpenFile(row)) SyncStatus.Text = T("The file couldn't be downloaded right now.");
    }

    /// <summary>Opens a folder and, once its list is there, one of its messages.</summary>
    void GoTo(long folderId, long msgId)
    {
        if (All(roots).FirstOrDefault(n => n.Id == folderId) is not { } node) return;
        RailMail.IsChecked = true;
        pendingSelect = msgId;
        Search.Text = "";
        if (Folders.SelectedItem == node) Reload();
        else Folders.SelectedItem = node;
        searchTimer.Stop();   // the folder's reload above is the one that selects the message
    }

    /// <summary>A search typed for the user, back in the mail list if a tool view was open.</summary>
    void ShowSearch(string text)
    {
        RailMail.IsChecked = true;
        if (folder?.Id is SendersView or FilesView or null)
            Folders.SelectedItem = All(roots).FirstOrDefault(n => n.Id == AllInboxes) ?? All(roots).FirstOrDefault(n => n.Role == "inbox");
        Search.Text = text;
    }

    // ---------- attachments: loading one from the cache or the server ----------

    async Task<MimeEntity?> LoadPart(AttachmentRow row)
    {
        if (Store.Message(row.MessageId) is not { } m) return null;
        try { return await Mailer.LoadBody(m) is { } mime ? AttachmentIndex.Part(mime, row.Part) : null; }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException or MailKit.CommandException or OperationCanceledException) { return null; }
    }

    async Task<bool> OpenFile(AttachmentRow row)
    {
        if (await LoadPart(row) is not { } part) return false;
        OpenAttachment(new AttachmentItem("", part));
        return true;
    }

    // ---------- tool views ----------

    bool toolsReady;
    SenderSort senderSort = SenderSort.Count;
    readonly DispatcherTimer filesTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    void OpenTool(long id)
    {
        if (!toolsReady)
        {
            toolsReady = true;
            var accounts = s.Accounts.Select(a => new Choice(a.Title, a.Id)).Prepend(new Choice(T("Every account"), "")).ToList();
            SendersAccount.SelectionChanged -= SendersFilter_Changed;
            FilesAccount.SelectionChanged -= FilesFilter_Changed;
            SendersAccount.ItemsSource = accounts;
            SendersAccount.SelectedIndex = 0;
            FilesAccount.ItemsSource = accounts.ToList();
            FilesAccount.SelectedIndex = 0;
            SendersAccount.SelectionChanged += SendersFilter_Changed;
            FilesAccount.SelectionChanged += FilesFilter_Changed;
            BuildSendersHeader();
        }
        SendersPane.IsVisible = id == SendersView;
        FilesPane.IsVisible = id == FilesView;
        if (id == SendersView) LoadSenders(); else LoadFiles();
    }

    static string? AccountOf(ComboBox box) => box.SelectedItem is Choice { Value: string id } && id.Length > 0 ? id : null;

    // ---------- senders ----------

    void BuildSendersHeader()
    {
        SendersHeader.Children.Clear();
        (string Text, SenderSort Sort)[] columns = [(T("Sender"), SenderSort.Name), (T("Messages"), SenderSort.Count), (T("Unread"), SenderSort.Unread), (T("Size"), SenderSort.Size), (T("Newest"), SenderSort.Newest)];
        for (int i = 0; i < columns.Length; i++)
        {
            var (text, sort) = columns[i];
            bool on = sort == senderSort;
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            label.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center });
            if (on) label.Children.Add(new TextBlock { Text = sort == SenderSort.Name ? Icons.ChevronUp : Icons.ChevronDown, Classes = { "icon" }, FontSize = 10 });
            var b = new Button
            {
                Content = label, Classes = { "icon" }, Width = double.NaN, Height = 26, Padding = new Thickness(8, 0), FontFamily = FontFamily.Default, FontSize = 12,
                HorizontalAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right, Margin = i == 0 ? new Thickness(-8, 0, 0, 0) : new Thickness(0, 0, -8, 0),
            };
            b.Bind(ForegroundProperty, b.GetResourceObservable(on ? "AccentText" : "Text2"));
            ToolTip.SetTip(b, T("Sort by {0}", text));
            b.Click += (_, _) => { senderSort = sort; BuildSendersHeader(); LoadSenders(); };
            Grid.SetColumn(b, i);
            SendersHeader.Children.Add(b);
        }
    }

    int sendersVersion;

    async void LoadSenders()
    {
        var v = ++sendersVersion;
        var acc = AccountOf(SendersAccount);
        var sort = senderSort;
        var keep = (SendersList.SelectedItem as SenderRow)?.S.Address;
        if (SendersList.ItemCount == 0) { SendersEmpty.IsVisible = false; SendersSkeleton.Show(); }
        var rows = await Task.Run(() => Senders.List(acc, sort).Select(x => new SenderRow(x)).ToList());
        if (v != sendersVersion) return;
        SendersList.ItemsSource = rows;
        SendersList.SelectedItem = keep is null ? null : rows.FirstOrDefault(r => r.S.Address.Equals(keep, StringComparison.OrdinalIgnoreCase));
        SendersCount.Text = N(rows.Count, "{0:N0} sender", "{0:N0} senders");
        SendersEmpty.IsVisible = rows.Count == 0;
        SendersSkeleton.Hide(SendersList);
        UpdateSenderBar();
    }

    void SendersFilter_Changed(object? sender, SelectionChangedEventArgs e) => LoadSenders();
    void SendersList_SelectionChanged(object? sender, SelectionChangedEventArgs e) { SenderBarStatus.Text = ""; UpdateSenderBar(); }

    SenderRow? ChosenSender => SendersList.SelectedItem as SenderRow;

    void UpdateSenderBar()
    {
        SenderBar.IsVisible = ChosenSender is not null;
        if (ChosenSender is not { } r) return;
        SenderBarName.Text = r.Shown;
        if (SenderBarStatus.Text is not { Length: > 0 }) SenderBarStatus.Text = N(r.S.Count, "{0:N0} message", "{0:N0} messages") + " · " + Files.Size(r.S.Size);
        SenderUnsubButton.IsVisible = r.S.Newsletter && !r.Blocked;
        SenderBlockButton.Content = r.Blocked ? T("Unblock") : T("Block sender");
        SenderBlockButton.Classes.Set("danger", !r.Blocked);
        SenderAllMailMenu.Header = T("All mail from {0}", r.Shown);
    }

    void SendersList_DoubleTapped(object? sender, TappedEventArgs e) => SenderAllMail_Click(sender, e);
    void SenderAllMail_Click(object? sender, RoutedEventArgs e) { if (ChosenSender is { } r) ShowSearch("from:" + r.S.Address); }

    async Task<List<Msg>> SenderMail(SenderRow r)
    {
        var acc = AccountOf(SendersAccount);
        return await Task.Run(() => Senders.Messages(r.S.Address, acc));
    }

    async void SenderRead_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenSender is not { } r) return;
        var msgs = (await SenderMail(r)).Where(m => m.Unread).ToList();
        if (msgs.Count > 0) Mailer.SetFlag(msgs, MF.Seen, true);
        LoadSenders();
    }

    async void SenderArchive_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenSender is not { } r) return;
        var msgs = await SenderMail(r);
        if (msgs.Count > 0) _ = Mailer.Archive(msgs);
        LoadSenders();
    }

    async void SenderDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenSender is not { } r) return;
        var msgs = await SenderMail(r);
        if (msgs.Count == 0) return;
        // Where an account has no Trash, Delete is for good (as with the Delete key): the question says so.
        bool permanent = await Task.Run(() => msgs.Select(m => m.Folder).Distinct().Any(f => Store.Folder(f) is { } row && Store.FolderByRole(row.Account, "trash") is null));
        var text = msgs.Count == 1 ? T("Delete the message from {0}?", r.Shown) : T("Delete all {0} messages from {1}?", msgs.Count.ToString("N0", CultureInfo.CurrentCulture), r.Shown);
        if (permanent) text += " " + T("It can't be undone.");
        if (!await Dialogs.Confirm(this, text, T("Delete"), danger: true)) return;
        Mailer.Delete(msgs);
        LoadSenders();
    }

    async void SenderUnsub_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenSender is not { } r) return;
        var acc = AccountOf(SendersAccount);
        var newest = (await SenderMail(r)).FirstOrDefault();
        if (newest is null || Mailer.AccountOf(newest.Folder) is not { } a) return;
        if (!await Dialogs.Confirm(this, T("Unsubscribe from {0}? They'll be asked to stop sending to {1}.", r.Shown, a.Email), T("Unsubscribe"))) return;
        SenderBarStatus.Text = T("Unsubscribing…");
        SenderBarStatus.Text = await Senders.Unsubscribe(r.S.Address, acc) ?? T("Their latest message couldn't be downloaded right now.");
    }

    async void SenderBlock_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenSender is { } r && await ToggleBlock(r.S.Address)) LoadSenders();
    }

    // ---------- attachments ----------

    int filesVersion;

    async void LoadFiles()
    {
        var v = ++filesVersion;
        var acc = AccountOf(FilesAccount);
        AttachmentKind? kind = KindImage.IsChecked == true ? AttachmentKind.Image : KindPdf.IsChecked == true ? AttachmentKind.Pdf : KindDoc.IsChecked == true ? AttachmentKind.Document
            : KindZip.IsChecked == true ? AttachmentKind.Archive : KindOther.IsChecked == true ? AttachmentKind.Other : null;
        string name = (FilesName.Text ?? "").Trim(), from = (FilesSender.Text ?? "").Trim();
        var rows = await Task.Run(() => AttachmentIndex.Find(acc, kind: kind, sender: from, name: name));
        if (v != filesVersion) return;
        FilesList.ItemsSource = rows;
        FilesCount.Text = N(rows.Count, "{0:N0} file", "{0:N0} files");
        FilesEmpty.IsVisible = rows.Count == 0;
        FileBar.IsVisible = false;
    }

    void FileKind_Changed(object? sender, RoutedEventArgs e) { if (toolsReady && sender is RadioButton { IsChecked: true }) LoadFiles(); }
    void FilesFilter_Changed(object? sender, SelectionChangedEventArgs e) => LoadFiles();

    void FilesText_Changed(object? sender, TextChangedEventArgs e)
    {
        if (!toolsReady) return;
        filesTimer.Stop();
        filesTimer.Start();
    }

    AttachmentRow? ChosenFile => FilesList.SelectedItem as AttachmentRow;

    void FilesList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        FileBar.IsVisible = ChosenFile is not null;
        if (ChosenFile is not { } f) return;
        FileBarName.Text = f.Name;
        FileBarStatus.Text = (f.Size > 0 ? Files.Size(f.Size) + " · " : "") + T("From {0}", f.FromName.Length > 0 ? f.FromName : f.FromAddr) + " · " + f.Subject;
    }

    void FilesList_DoubleTapped(object? sender, TappedEventArgs e) => FileOpen_Click(sender, e);

    async void FileOpen_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenFile is { } f && !await OpenFile(f)) FileBarStatus.Text = T("The file couldn't be downloaded right now.");
    }

    async void FileSave_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenFile is not { } f) return;
        if (await LoadPart(f) is not { } part) { FileBarStatus.Text = T("The file couldn't be downloaded right now."); return; }
        await SaveAttachment(new AttachmentItem("", part));
    }

    void FileShow_Click(object? sender, RoutedEventArgs e) { if (ChosenFile is { } f) GoTo(f.Folder, f.MessageId); }
}
