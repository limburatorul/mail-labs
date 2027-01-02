using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MimeKit;
using MimeKit.Utils;
using static MailLabs.Strings;

namespace MailLabs;

public sealed record FileItem(string Label, string? Path, MimeEntity? Part);

/// <summary>Writing a message on Linux: the same window as on Windows, the editor in WebKitGTK.</summary>
public partial class ComposeWindow : Window
{
    readonly Settings s;
    readonly ComposeMode mode;
    readonly Msg? orig;
    readonly MimeMessage? om;
    readonly MF answerFlag;
    readonly List<FileItem> files = [];
    // A draft opened again keeps its Message-ID: saving it replaces the copy in Drafts, here and on the server, instead of adding one.
    readonly string messageId;
    string body = "", initialHtml = "";
    bool sent, changed, closingAsked, filling, encryptTouched;
    bool signaturePicked;   // a signature was chosen by hand in this message: changing From no longer swaps it
    int watchDays;
    TextBox? suggestFor;
    List<MailboxAddress> missingKeys = [];

    public ComposeWindow() : this(App.S, new Account(), ComposeMode.New, null, null, null) { }

    /// <param name="encrypted">Answering a message that came encrypted: Encrypt starts on.</param>
    public ComposeWindow(Settings settings, Account account, ComposeMode mode, Msg? orig, MimeMessage? om, string? to, MF? answerFlag = null, MessageTemplate? template = null, bool encrypted = false)
    {
        s = settings;
        this.mode = mode;
        this.orig = orig;
        this.om = om;
        messageId = mode == ComposeMode.Draft && om?.MessageId is { Length: > 0 } was ? was : MimeUtils.GenerateMessageId();
        this.answerFlag = answerFlag ?? (orig is null ? MF.None : mode is ComposeMode.Reply or ComposeMode.ReplyAll ? MF.Answered : mode == ComposeMode.Forward ? MF.Forwarded : MF.None);
        InitializeComponent();
        Watch0.Header = "✓ " + T("Off");
        // Every address the accounts send from; the one the message was written to when answering it.
        var identities = s.Accounts.Where(a => a.Kind != "local").SelectMany(a => a.Identities).ToList();
        var wanted = om is null ? account.Identities[0]
            : mode is ComposeMode.Reply or ComposeMode.ReplyAll or ComposeMode.Forward ? Identity.ForReply(s.Accounts, account, om)
            : account.Identities.FirstOrDefault(i => om.From.Mailboxes.Any(f => f.Address.Equals(i.Email, StringComparison.OrdinalIgnoreCase))) ?? account.Identities[0];
        filling = true;
        From.ItemsSource = identities;
        From.SelectedItem = identities.FirstOrDefault(i => i.Account == wanted.Account && i.Email.Equals(wanted.Email, StringComparison.OrdinalIgnoreCase))
            ?? identities.FirstOrDefault(i => i.Account.Id == account.Id) ?? identities.FirstOrDefault();
        FromRow.IsVisible = identities.Count > 1;
        filling = false;
        if (to is not null) To.Text = to;
        Fill();
        var (sign, encrypt) = mode == ComposeMode.Draft && om is not null ? Pgp.Requested(om) : (false, encrypted);
        UpdatePgp();
        SignToggle.IsChecked = sign && SignToggle.IsEnabled;
        EncryptToggle.IsChecked = encrypt;
        if (mode == ComposeMode.Draft && om is not null) (ReadReceiptMenu.IsChecked, DeliveryMenu.IsChecked) = Receipts.Requested(om);
        encryptTouched = mode == ComposeMode.Draft || encrypted;   // the request the message already had stands
        Opened += async (_, _) => await CheckKeys();
        changed = false;
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        Closing += Window_Closing;
        ShowDark();
        // Files dropped anywhere on the window, the editor too: on X11 a drop goes to the top window, whatever is embedded in it.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, Window_DragOver);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);
        WebEditor.Guard(Editor);
        Editor.NavigationCompleted += async (_, _) =>
        {
            await Editor.InvokeScript(Html.DarkScript(s.ReaderDark));
            initialHtml = await BodyHtml();   // the editor's own spelling of the starting text, to tell later whether anything was typed
            if (template is not null) { await ApplyTemplate(template, atStart: true); template = null; }
            if ((To.Text ?? "").Length > 0 && mode != ComposeMode.Forward) { Editor.Focus(); await Editor.InvokeScript("var e=document.getElementById('ed');e.focus();var r=document.createRange();r.setStart(e,0);r.collapse(true);var s=getSelection();s.removeAllRanges();s.addRange(r);"); }
            else To.Focus();
        };
        Opened += (_, _) => WebEditor.Show(Editor, body);
        // What is written is remembered every few seconds: if WebKit's process dies, the editor comes back with it, and says so.
        var keep = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(5), Avalonia.Threading.DispatcherPriority.Background,
            async (_, _) => { if (await BodyHtml() is { Length: > 0 } now) body = now; });
        keep.Start();
        Closed += (_, _) => keep.Stop();
        Editor.ProcessTerminated += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (sent) return;
            WebEditor.Show(Editor, body);
            changed = true;
            Status.Text = T("The editor stopped and was started again. The last few seconds of typing may be missing.");
        });
    }

    /// <summary>An answer or a forward (a draft of one too): it takes the address's signature for those, not the one for new messages.</summary>
    bool IsReply => mode is ComposeMode.Reply or ComposeMode.ReplyAll or ComposeMode.Forward || mode == ComposeMode.Draft && om?.InReplyTo is not null;

    void Fill()
    {
        // As in Outlook: the line to write on, a blank line, the signature; under it the original, when there is one.
        var start = Sig.Start(Sig.Default(s, Identity, IsReply));
        if (om is null) { body = start; AutoCopies(); return; }
        var me = Account;
        bool Me(MailboxAddress x) => me?.Owns(x.Address) == true;   // the account's own address and its aliases
        var subject = om.Subject ?? "";
        switch (mode)
        {
            case ComposeMode.Reply or ComposeMode.ReplyAll:
                var toList = (om.ReplyTo.Mailboxes.Any() ? om.ReplyTo.Mailboxes : om.From.Mailboxes).ToList();
                if (mode == ComposeMode.ReplyAll)
                {
                    toList.AddRange(om.To.Mailboxes.Where(x => !Me(x)));
                    Cc.Text = string.Join(", ", om.Cc.Mailboxes.Where(x => !Me(x)));
                }
                if (toList.All(Me) && om.To.Mailboxes.Any()) toList = [.. om.To.Mailboxes];
                To.Text = string.Join(", ", toList.DistinctBy(x => x.Address.ToLowerInvariant()));
                Subject.Text = Regex.IsMatch(subject, @"^\s*re\s*:", RegexOptions.IgnoreCase) ? subject : "Re: " + subject;
                body = start + Sig.Quote("<br><div>" + Html.Encode(T("On {0:f}, {1} wrote:", om.Date.ToLocalTime(), om.From.ToString())) + $"</div><blockquote type=\"cite\">{Html.WithDataImages(om, Html.Quotable(om))}</blockquote>");
                break;
            case ComposeMode.Forward:
                Subject.Text = Regex.IsMatch(subject, @"^\s*fwd?\s*:", RegexOptions.IgnoreCase) ? subject : "Fwd: " + subject;
                foreach (var part in om.Attachments.Where(a => !AttachmentIndex.CryptoPart(a))) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = start + Sig.Quote("<br><div>" + Html.Encode(T("---------- Forwarded message ----------")) + "<br>" +
                       Html.Encode(T("From: {0}", om.From.ToString())) + "<br>" + Html.Encode(T("Date: {0:f}", om.Date.ToLocalTime())) + "<br>" +
                       Html.Encode(T("Subject: {0}", subject)) + "<br>" + Html.Encode(T("To: {0}", om.To.ToString())) + "</div><br>" +
                       Html.WithDataImages(om, Html.Quotable(om)));
                break;
            case ComposeMode.Draft:
                To.Text = om.To.ToString(); Cc.Text = om.Cc.ToString(); Bcc.Text = om.Bcc.ToString(); Subject.Text = subject;
                foreach (var part in om.Attachments.Where(a => !AttachmentIndex.CryptoPart(a))) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = Html.WithDataImages(om, Html.Quotable(om));
                break;
        }
        AutoCopies();
        FileList.ItemsSource = files.ToList();
    }

    /// <summary>The account's Always Cc / Bcc, added to what is there (a draft has them already).</summary>
    void AutoCopies()
    {
        if (mode != ComposeMode.Draft && Account is { } a)
        {
            if (a.AutoCc.Length > 0) Cc.Text = (Cc.Text ?? "").Length > 0 ? Cc.Text + ", " + a.AutoCc : a.AutoCc;
            if (a.AutoBcc.Length > 0) Bcc.Text = (Bcc.Text ?? "").Length > 0 ? Bcc.Text + ", " + a.AutoBcc : a.AutoBcc;
        }
        CcRow.IsVisible = (Cc.Text ?? "").Length > 0;
        BccRow.IsVisible = (Bcc.Text ?? "").Length > 0;
    }

    Identity? Identity => From.SelectedItem as Identity;
    /// <summary>The account that sends it: the outbox, Sent and Drafts are its.</summary>
    Account? Account => Identity?.Account;

    // ---------- the address it goes out from ----------

    async void From_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (filling || !IsLoaded) return;
        if (!signaturePicked) await SetSignature(Sig.Default(s, Identity, IsReply));   // the new address's own, unless one was chosen by hand
        changed = true;
        UpdatePgp();
        await CheckKeys();
    }

    // ---------- the signature ----------

    /// <summary>Another signature (or none) in the place of the one the message has (Sig.Swap): the text around it stays.</summary>
    async Task SetSignature(MailSignature? sig)
    {
        await Editor.InvokeScript(Sig.SwapScript(await BodyHtml(), sig));
        changed = true;
    }

    /// <summary>The library with the one this message has ticked, (none), and the way to Settings.</summary>
    async void Signature_Click(object? sender, RoutedEventArgs e)
    {
        var current = Sig.Current(await BodyHtml()) ?? "";
        var items = new List<Control>();
        foreach (var sig in s.Signatures.Append(null))
        {
            var item = new MenuItem { Header = (current == (sig?.Id ?? "") ? "✓ " : "") + (sig?.Name ?? T("(none)")) };
            item.Click += async (_, _) => { signaturePicked = true; await SetSignature(sig); };
            items.Add(item);
        }
        items.Add(new Separator());
        var manage = new MenuItem { Header = T("Signatures…") };
        manage.Click += async (_, _) => await new SettingsWindow(s, tab: "Signatures").ShowDialog(this);
        items.Add(manage);
        new MenuFlyout { ItemsSource = items, Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft }.ShowAt(SignatureButton);
    }

    // ---------- OpenPGP: sign, encrypt, attach the public key ----------

    /// <summary>Your own key for the address chosen in From, or null.</summary>
    PgpKey? OwnKey() => Identity is not { } id ? null : Pgp.Shared.Keys().FirstOrDefault(k => k.IsOwn && !k.Revoked && !k.Expired && k.UserIds.Any(u =>
        (MailboxAddress.TryParse(u, out var mb) ? mb.Address : u).Equals(id.Email, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Sign and Attach my public key need a key of yours for the From address.</summary>
    void UpdatePgp()
    {
        bool own = Identity is { } id && Pgp.Shared.HasOwnKey(id.Email);
        SignToggle.IsEnabled = AttachKeyButton.IsEnabled = own;
        if (!own) SignToggle.IsChecked = false;
        var why = Identity is { } i && !own ? T("There is no OpenPGP key of yours for {0}, so the message can't be signed.", i.Email) : null;
        ToolTip.SetTip(SignToggle, why ?? T("Sign: people with your public key can check it is from you and unchanged"));
        ToolTip.SetTip(AttachKeyButton, why ?? T("Attach my public key"));
    }

    void Pgp_Changed(object? sender, RoutedEventArgs e) { if (IsLoaded) { changed = true; _ = CheckKeys(); } }
    void Encrypt_Click(object? sender, RoutedEventArgs e) => encryptTouched = true;

    List<MailboxAddress> Recipients() =>
        [.. new[] { To, Cc, Bcc }.SelectMany(b => InternetAddressList.TryParse((b.Text ?? "").Trim().TrimEnd(',', ';').Replace(';', ','), out var l) ? l.Mailboxes : [])];

    /// <summary>
    /// With Encrypt on, who has no key (the sender too, so Sent stays readable): said under the addresses. Encrypt turns
    /// itself on when everyone asked for it (Autocrypt's mutual), until it is switched by hand.
    /// </summary>
    async Task CheckKeys()
    {
        var people = Recipients();
        if (!encryptTouched && people.Count > 0 && await Task.Run(() => Pgp.Shared.AllMutual(people))) EncryptToggle.IsChecked = true;
        if (EncryptToggle.IsChecked == true && Identity is { } id) people.Add(new MailboxAddress(id.Name, id.Email));
        missingKeys = EncryptToggle.IsChecked == true && people.Count > 0 ? await Task.Run(() => Pgp.Shared.MissingKeys(people)) : [];
        KeyNote.IsVisible = missingKeys.Count > 0;
        KeyNoteText.Text = T("No OpenPGP key for {0}. They won't be able to read it.", string.Join(", ", missingKeys.Select(m => m.Address)));
    }

    void AttachKey_Click(object? sender, RoutedEventArgs e)
    {
        if (OwnKey() is not { } key) return;
        var part = Pgp.Shared.KeyAttachment(key.Fingerprint);
        if (files.Any(f => f.Part is MimePart p && p.FileName == part.FileName)) return;
        files.Add(new FileItem(part.FileName ?? "OpenPGP.asc", null, part));
        FileList.ItemsSource = files.ToList();
        changed = true;
    }

    Task<string> BodyHtml() => WebEditor.Read(Editor, body);

    /// <summary>The same dark or light background as the reader's moon/sun button; only how it looks here, the mail is sent as written.</summary>
    async void Dark_Click(object? sender, RoutedEventArgs e)
    {
        s.ReaderDark = !s.ReaderDark;
        s.Save();
        ShowDark();
        await Editor.InvokeScript(Html.DarkScript(s.ReaderDark));
    }

    void ShowDark()
    {
        var tip = s.ReaderDark ? T("Light background") : T("Dark background");
        DarkButton.Content = s.ReaderDark ? Icons.Sun : Icons.Moon;
        ToolTip.SetTip(DarkButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(DarkButton, tip);
    }

    async Task<MimeMessage?> Build(bool forSending)
    {
        if (Identity is not { } identity) { Status.Text = T("Add an account first."); return null; }
        var m = new MimeMessage { Subject = (Subject.Text ?? "").Trim(), MessageId = messageId, Date = DateTimeOffset.Now };
        identity.ApplyTo(m);
        Pgp.SetRequest(m, SignToggle.IsChecked == true, EncryptToggle.IsChecked == true);
        Receipts.SetRequest(m, ReadReceiptMenu.IsChecked, DeliveryMenu.IsChecked);
        foreach (var (box, list) in new[] { (To, m.To), (Cc, m.Cc), (Bcc, m.Bcc) })
        {
            var text = (box.Text ?? "").Trim().TrimEnd(',', ';');
            if (text.Length == 0) continue;
            if (!InternetAddressList.TryParse(text.Replace(';', ','), out var parsed) || parsed.Mailboxes.Any(x => !x.Address.Contains('@')))
            {
                Status.Text = T("One of the addresses doesn't look right: {0}", text);
                box.Focus();
                return null;
            }
            list.AddRange(parsed);
        }
        if (forSending && m.To.Count + m.Cc.Count + m.Bcc.Count == 0) { Status.Text = T("Who is it for?"); To.Focus(); return null; }
        if (om is not null && mode is ComposeMode.Reply or ComposeMode.ReplyAll or ComposeMode.Forward)
        {
            m.InReplyTo = om.MessageId;
            foreach (var r in om.References) m.References.Add(r);
            if (om.MessageId is not null) m.References.Add(om.MessageId);
        }
        else if (om is not null && mode == ComposeMode.Draft)
        {
            m.InReplyTo = om.InReplyTo;
            foreach (var r in om.References) m.References.Add(r);
        }
        var bb = new BodyBuilder();
        Html.SetBody(bb, await BodyHtml(), "sans-serif");   // pictures (pasted, inserted, the signature's) go inline
        foreach (var f in files)
        {
            if (f.Path is not null) bb.Attachments.Add(f.Path);
            else if (f.Part is not null) bb.Attachments.Add(f.Part);
        }
        m.Body = bb.ToMessageBody();
        return m;
    }

    async void Send_Click(object? sender, RoutedEventArgs e) => await Send(DateTime.Now.AddSeconds(s.UndoSeconds));

    async Task Send(DateTime at)
    {
        if (sharing > 0) { await Dialogs.Tell(this, T("A file is still uploading: send the message when it's done, so its link is in it.")); return; }
        if (await Build(forSending: true) is not { } m || Account is not { } a) return;
        var risky = (await CheckRecipients()).Where(w => w.Level >= Safety.Level.Warning).ToList();
        if (risky.Count > 0 && await Dialogs.Ask(this, T("Check the recipients") + "\n\n" + string.Join("\n", risky.Select(w => w.Text)), [T("Send anyway"), T("Cancel")]) != 0) return;
        if (string.IsNullOrEmpty(m.Subject) && !await Dialogs.Confirm(this, T("Send without a subject?"), T("Send"))) return;
        if (EncryptToggle.IsChecked == true)
        {
            // the outbox would refuse it later: ask now
            await CheckKeys();
            if (missingKeys.Count > 0)
            {
                if (!await Dialogs.Confirm(this, KeyNoteText.Text ?? "", T("Send unencrypted"))) return;
                Pgp.SetRequest(m, SignToggle.IsChecked == true, false);
            }
        }
        var id = Outbox.Queue(a, m, at, orig, answerFlag, watchDays);
        sent = true;
        RemoveOldDrafts();
        (Owner as MainWindow)?.Queued(id, a, m, orig, answerFlag, at);
        Close();
    }

    async void Later_Click(object? sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        int toMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        DateTime? at = sender == LaterHour ? now.AddHours(1)
            : sender == LaterMorning ? now.Date.AddDays(1).AddHours(8)
            : sender == LaterMonday ? now.Date.AddDays(toMonday == 0 ? 7 : toMonday).AddHours(8)
            : await Dialogs.PickTime(this, T("Send later"), now.AddHours(1));
        if (at is { } when && when > now) await Send(when);
    }

    void Watch_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item) return;
        watchDays = int.Parse((string)item.Tag!);
        foreach (var (m, label) in new[] { (Watch0, T("Off")), (Watch1, T("In 1 day")), (Watch3, T("In 3 days")), (Watch7, T("In a week")) })
            m.Header = (m == item ? "✓ " : "") + label;
        Status.Text = watchDays <= 0 ? "" : watchDays == 1 ? T("You'll be reminded if nobody replies in a day.") : watchDays == 7 ? T("You'll be reminded if nobody replies in a week.")
            : N(watchDays, "You'll be reminded if nobody replies in {0} day.", "You'll be reminded if nobody replies in {0} days.");
    }

    void Templates_Click(object? sender, RoutedEventArgs e)
    {
        var items = new List<Control>();
        foreach (var t in s.Templates)
        {
            var item = new MenuItem { Header = t.Name };
            item.Click += async (_, _) =>
            {
                var html = string.Join("<br>", Html.Encode(t.Text).Split('\n').Select(l => l.TrimEnd('\r')));
                Editor.Focus();
                await Editor.InvokeScript("document.getElementById('ed').focus();document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(html) + ")");
                changed = true;
            };
            items.Add(item);
        }
        if (items.Count > 0) items.Add(new Separator());
        var manage = new MenuItem { Header = T("Manage quick text…") };
        manage.Click += async (_, _) => await new SettingsWindow(s, tab: "Quick text").ShowDialog(this);
        items.Add(manage);
        new MenuFlyout { ItemsSource = items, Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft }.ShowAt(TemplatesButton);
    }

    // ---------- message templates ----------

    void MessageTemplates_Click(object? sender, RoutedEventArgs e)
    {
        var items = new List<Control>();
        foreach (var t in s.MessageTemplates)
        {
            var item = new MenuItem { Header = t.Name };
            item.Click += async (_, _) => await ApplyTemplate(t, atStart: false);
            items.Add(item);
        }
        if (items.Count > 0) items.Add(new Separator());
        var save = new MenuItem { Header = T("Save as template") };
        save.Click += async (_, _) => await SaveAsTemplate();
        items.Add(save);
        var manage = new MenuItem { Header = T("Manage templates…") };
        manage.Click += async (_, _) => await new SettingsWindow(s, tab: "Templates").ShowDialog(this);
        items.Add(manage);
        new MenuFlyout { ItemsSource = items, Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft }.ShowAt(MessageTemplatesButton);
    }

    /// <summary>
    /// A template into this message: its recipients when none are written yet, its subject when there is none,
    /// its text at the cursor (or at the top, for a new message), its files; placeholders filled for the first recipient.
    /// </summary>
    async Task ApplyTemplate(MessageTemplate t, bool atStart)
    {
        if ((To.Text ?? "").Trim().Length == 0)
        {
            To.Text = t.To; Cc.Text = t.Cc; Bcc.Text = t.Bcc;
            CcRow.IsVisible = Cc.Text.Length > 0;
            BccRow.IsVisible = Bcc.Text.Length > 0;
        }
        var first = InternetAddressList.TryParse((To.Text ?? "").Replace(';', ','), out var list) ? list.Mailboxes.FirstOrDefault()?.ToString() : null;
        var x = t.Expand(first, Identity?.Name ?? "", Identity?.Email ?? "");
        if ((Subject.Text ?? "").Trim().Length == 0) Subject.Text = x.Subject;
        var caret = atStart ? "var r=document.createRange();r.setStart(e,0);r.collapse(true);var s=getSelection();s.removeAllRanges();s.addRange(r);" : "";
        Editor.Focus();
        await Editor.InvokeScript("var e=document.getElementById('ed');e.focus();" + caret + "document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(Sig.Strip(x.Body)) + ")");   // never a second signature
        var gone = x.Attachments.Where(p => !File.Exists(p)).ToList();
        AddFiles(x.Attachments.Where(File.Exists));
        if (gone.Count > 0) Status.Text = T("These files are no longer there: {0}", string.Join(", ", gone.Select(Path.GetFileName)));
        changed = true;
    }

    async Task SaveAsTemplate()
    {
        var name = await Dialogs.Input(this, T("Save as template"), T("Name"), (Subject.Text ?? "").Trim());
        if (string.IsNullOrWhiteSpace(name)) return;
        var html = Sig.Strip(await BodyHtml());   // the signature comes with each message, not with the template
        s.MessageTemplates.Add(new MessageTemplate
        {
            Name = name, Subject = (Subject.Text ?? "").Trim(), To = (To.Text ?? "").Trim(), Cc = (Cc.Text ?? "").Trim(), Bcc = (Bcc.Text ?? "").Trim(),
            Body = html, Attachments = [.. files.Where(f => f.Path is not null).Select(f => f.Path!)],
        });
        s.Save();
        Status.Text = T("Saved.");
    }

    // ---------- recipients ----------

    List<string> RecipientAddresses() =>
        [.. new[] { To, Cc, Bcc }.SelectMany(b => InternetAddressList.TryParse((b.Text ?? "").Trim().TrimEnd(',', ';').Replace(';', ','), out var l) ? l.Mailboxes.Select(x => x.Address) : [])];

    async Task<List<Safety.Warning>> CheckRecipients()
    {
        var list = RecipientAddresses();
        var from = Identity?.Email;
        return list.Count == 0 ? [] : await Task.Run(() => Safety.CheckRecipients(list, from));
    }

    async void Address_LostFocus(object? sender, RoutedEventArgs e)
    {
        await CheckKeys();
        var found = await CheckRecipients();
        RecipientNote.IsVisible = found.Count > 0;
        if (found.Count == 0) return;
        bool warn = found.Any(w => w.Level >= Safety.Level.Warning);
        RecipientIcon.Text = warn ? Icons.Warning : Icons.Info;
        RecipientIcon.Classes.Set("warn", warn);
        RecipientText.Classes.Set("warn", warn);
        RecipientText.Text = string.Join("\n", found.Select(w => w.Text));
    }

    void RemoveOldDrafts()
    {
        if (Account is not { } a || Store.FolderByRole(a.Id, "drafts") is not { } drafts) return;
        var old = Store.List([drafts.Id], "", Store.Quick.None).Where(x => x.MessageId == messageId || (mode == ComposeMode.Draft && orig is not null && x.Id == orig.Id)).ToList();
        if (old.Count > 0) Mailer.Delete(old, permanent: true);
    }

    async void SaveDraft_Click(object? sender, RoutedEventArgs e) => await SaveDraft();

    async Task<bool> SaveDraft()
    {
        if (await Build(forSending: false) is not { } m || Account is not { } a) return false;
        RemoveOldDrafts();
        var up = Mailer.SaveCopy(a, m, "drafts", MF.Seen | MF.Draft);
        changed = false;
        initialHtml = await BodyHtml();   // closing right after doesn't ask about a draft again
        // On an IMAP account it is on disk now and on the server a moment later, or when the account next connects: say which.
        Status.Text = up is null ? T("Draft saved {0:t}", DateTime.Now) : T("Draft saved on this computer. It will be uploaded when the account connects.");
        if (up is not null) ShowUploaded(up, m.Subject ?? "");
        return true;
    }

    /// <summary>The server has the draft, or refused it: the status says which (unless it was saved again meanwhile).</summary>
    async void ShowUploaded(Task<string?> up, string subject)
    {
        uploading = up;
        var why = await up;
        if (uploading != up) return;
        Status.Text = why is null ? T("Draft saved {0:t}", DateTime.Now)
            : T("{0} is kept on this computer; the server didn't take it: {1}", subject.Length > 0 ? subject : T("(no subject)"), why);
    }

    Task<string?>? uploading;

    async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (sent || closingAsked) return;
        e.Cancel = true;
        // The editor is a web page: whether its text changed is asked of it, not watched.
        if (!changed && await BodyHtml() == initialHtml) { closingAsked = true; Close(); return; }
        var r = await Dialogs.Ask(this, T("Keep this message as a draft?"), [T("Save draft"), T("Discard"), T("Keep writing")]);
        if (r is 2 or -1) return;
        if (r == 0 && !await SaveDraft()) return;
        closingAsked = true;
        Close();
    }

    void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Enter) { Send_Click(this, e); e.Handled = true; }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.S) { SaveDraft_Click(this, e); e.Handled = true; }
        else if (Suggest.IsOpen && suggestFor is not null)
        {
            switch (e.Key)
            {
                case Key.Down: SuggestList.SelectedIndex = Math.Min(SuggestList.ItemCount - 1, SuggestList.SelectedIndex + 1); break;
                case Key.Up: SuggestList.SelectedIndex = Math.Max(0, SuggestList.SelectedIndex - 1); break;
                case Key.Enter or Key.Tab: Pick(); break;
                case Key.Escape: Suggest.IsOpen = false; break;
                default: return;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
    }

    void Subject_TextChanged(object? sender, TextChangedEventArgs e)
    {
        Title = (Subject.Text ?? "").Length > 0 ? Subject.Text : T("New message");
        changed = true;
    }

    void CcToggle_Click(object? sender, RoutedEventArgs e) { CcRow.IsVisible = true; Cc.Focus(); }
    void BccToggle_Click(object? sender, RoutedEventArgs e) { BccRow.IsVisible = true; Bcc.Focus(); }

    // ---------- attachments ----------

    async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = T("Attach files") });
        AddFiles(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    void Window_DragOver(object? sender, DragEventArgs e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;

    /// <summary>Folders, and files that aren't on a disk here, are left out.</summary>
    void Window_Drop(object? sender, DragEventArgs e)
    {
        var dropped = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().Where(File.Exists).ToList();
        e.DragEffects = dropped.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;   // never Move: the program they came from could delete them
        if (dropped.Count > 0) AddFiles(dropped);
    }

    async void AddFiles(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        var large = list.Where(p => new FileInfo(p).Length > Cloud.Large).ToList();
        if (large.Count > 0 && Cloud.Account() is { } cloud
            && await Dialogs.Ask(this, T("{0} is large. Share it as a link through {1} instead?", string.Join(", ", large.Select(Path.GetFileName)), cloud.Title), [T("Share a link"), T("Attach")]) == 0)
        {
            list = [.. list.Except(large)];
            _ = ShareLarge(cloud, large);
        }
        foreach (var p in list) files.Add(new FileItem($"{Path.GetFileName(p)}  ·  {Files.Size(new FileInfo(p).Length)}", p, null));
        FileList.ItemsSource = files.ToList();
        changed = true;
        var total = files.Where(f => f.Path is not null).Sum(f => new FileInfo(f.Path!).Length);
        if (sharing == 0) Status.Text = total > 20 * 1024 * 1024 ? T("Attachments total {0}: many servers refuse messages over 20–25 MB.", Files.Size(total)) : "";
    }

    /// <summary>Files on their way to the cloud, whose links aren't in the message yet.</summary>
    int sharing;

    /// <summary>Uploads each file and puts its link in the message where the cursor is.</summary>
    async Task ShareLarge(DavAccount cloud, List<string> large)
    {
        sharing += large.Count;
        foreach (var p in large)
        {
            Status.Text = T("Uploading {0}…", Path.GetFileName(p));
            try
            {
                var url = await Task.Run(() => Cloud.Share(cloud, p));
                if (!IsVisible) return;   // closed meanwhile
                await Editor.InvokeScript("document.getElementById('ed').focus();document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(Cloud.Html(p, url)) + ")");
                changed = true;
                Status.Text = "";
            }
            catch (Exception e) when (e is DavException or System.Net.Http.HttpRequestException or IOException or TaskCanceledException)
            { Status.Text = ""; if (IsVisible) await Dialogs.Tell(this, e.Message); }
            finally { sharing--; }
        }
    }

    void RemoveFile_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FileItem f) files.Remove(f);
        FileList.ItemsSource = files.ToList();
    }

    // ---------- formatting ----------

    async void Format_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string cmd || await WebEditor.Command(this, cmd) is not { } script) return;
        Editor.Focus();
        await Editor.InvokeScript("document.getElementById('ed').focus();" + script);
        changed = true;
    }

    // ---------- address completion ----------

    async void Address_TextChanged(object? sender, TextChangedEventArgs e)
    {
        changed = true;
        var box = (TextBox)sender!;
        var t = box.Text ?? "";
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        var token = t[(cut + 1)..].Trim();
        if (token.Length < 1 || !box.IsFocused) { Suggest.IsOpen = false; return; }
        var hits = Store.Contacts(token).Take(8).ToList();
        if (hits.Count < 8 && Mailer.S.LdapUrl.Length > 0)   // the company directory, after a pause in typing
        {
            await Task.Delay(300);
            if (box.Text != t) return;
            hits.AddRange(await Ldap.Complete(token, hits));
            if (box.Text != t) return;
        }
        if (hits.Count == 0) { Suggest.IsOpen = false; return; }
        suggestFor = box;
        SuggestList.ItemsSource = hits;
        SuggestList.SelectedIndex = 0;
        Suggest.PlacementTarget = box;
        Suggest.Width = box.Bounds.Width;
        Suggest.IsOpen = true;
    }

    void SuggestList_Tapped(object? sender, TappedEventArgs e) => Pick();

    void Pick()
    {
        if (suggestFor is null || SuggestList.SelectedItem is not Contact c) return;
        var t = suggestFor.Text ?? "";
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        suggestFor.Text = (cut >= 0 ? t[..(cut + 1)] + " " : "") + new MailboxAddress(c.Name, c.Email) + ", ";
        suggestFor.CaretIndex = suggestFor.Text.Length;
        Suggest.IsOpen = false;
        suggestFor.Focus();
    }
}
