using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MimeKit;
using MimeKit.Utils;
using static MailLabs.Strings;

namespace MailLabs;


public sealed record FileItem(string Label, string? Path, MimeEntity? Part);

public partial class ComposeWindow : Window
{
    readonly Settings s;
    readonly ComposeMode mode;
    readonly Msg? orig;
    readonly MimeMessage? om;
    readonly List<FileItem> files = [];
    // A draft opened again keeps its Message-ID: saving it replaces the copy in Drafts, here and on the server, instead of adding one.
    readonly string messageId;
    string body = "";
    bool sent, changed;
    bool saved;   // it is in Drafts as it stands: closing doesn't ask about a draft again
    bool signaturePicked;   // a signature was chosen by hand in this message: changing From no longer swaps it
    TextBox? suggestFor;

    /// <summary>What sending marks on the message answered: replied, forwarded, or nothing.</summary>
    readonly MF answerFlag;
    int watchDays;
    bool encryptTouched;   // Encrypt was set by hand (or by the draft, or the encrypted original): Autocrypt's advice no longer moves it

    /// <summary>The message answered was encrypted: Encrypt starts on.</summary>
    public bool EncryptedOriginal { get; init; }

    public ComposeWindow(Settings settings, Account account, ComposeMode mode, Msg? orig, MimeMessage? om, string? to, MF? answerFlag = null)
    {
        this.answerFlag = answerFlag ?? (orig is null ? MF.None : mode is ComposeMode.Reply or ComposeMode.ReplyAll ? MF.Answered : mode == ComposeMode.Forward ? MF.Forwarded : MF.None);
        s = settings;
        this.mode = mode;
        this.orig = orig;
        this.om = om;
        messageId = mode == ComposeMode.Draft && om?.MessageId is { Length: > 0 } was ? was : MimeUtils.GenerateMessageId();
        InitializeComponent();
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        if (WebEditor.Spare(s.ReaderDark) is { } ready) EditorBacking.Child = Editor = ready;   // an editor started ahead of time, in place of the one not started yet
        // Every address of every sending account; the picker shows only when there is a choice.
        var ids = s.Accounts.Where(a => a.Kind != "local").SelectMany(a => a.Identities).ToList();
        From.ItemsSource = ids;
        From.SelectedItem = Pick(ids, account, om);
        FromRow.Visibility = ids.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (to is not null) To.Text = to;
        Fill();
        changed = false;   // filling the fields above is not an edit
        Closed += (_, _) => keep?.Stop();
        Loaded += async (_, _) =>
        {
            var pgp = ShowPgp(start: true);
            ShowDark();
            await InitEditor();
            await pgp;
        };
    }

    /// <summary>
    /// The identity a message starts from: the account's own address for a new one; for an answer, the address it was
    /// sent to (the core's ForReply); for a draft or an undone send, its From.
    /// </summary>
    Identity? Pick(List<Identity> ids, Account account, MimeMessage? om)
    {
        Identity? wanted = om is null || mode == ComposeMode.New ? account.Identities[0]
            : mode == ComposeMode.Draft ? om.From.Mailboxes.FirstOrDefault() is { } f
                ? account.Identities.FirstOrDefault(i => i.Email.Equals(f.Address, StringComparison.OrdinalIgnoreCase)) ?? ids.FirstOrDefault(i => i.Email.Equals(f.Address, StringComparison.OrdinalIgnoreCase))
                : null
            : Identity.ForReply(s.Accounts, account, om);
        wanted ??= account.Identities[0];
        // Identities[0] is made anew on every read: the same one in the list is found by account and address.
        return ids.FirstOrDefault(i => i.Account.Id == wanted.Account.Id && i.Email.Equals(wanted.Email, StringComparison.OrdinalIgnoreCase))
            ?? ids.FirstOrDefault(i => i.Account.Id == account.Id) ?? ids.FirstOrDefault();
    }

    /// <summary>An answer or a forward (a draft of one too): it takes the address's signature for those, not the one for new messages.</summary>
    bool IsReply => mode is ComposeMode.Reply or ComposeMode.ReplyAll or ComposeMode.Forward || mode == ComposeMode.Draft && om?.InReplyTo is not null;

    void Fill()
    {
        // As in Outlook: the line to write on, a blank line, the signature; under it the original, when there is one.
        var start = Sig.Start(Sig.Default(s, Identity, IsReply));
        if (om is null) { body = start; AutoCopies(); return; }
        bool Me(MailboxAddress x) => Identity?.Account.Owns(x.Address) == true;   // any of the account's addresses stays out of Reply All
        var subject = om.Subject ?? "";
        switch (mode)
        {
            case ComposeMode.Reply or ComposeMode.ReplyAll:
                var replyTo = om.ReplyTo.Mailboxes.Any() ? om.ReplyTo.Mailboxes : om.From.Mailboxes;
                var toList = replyTo.ToList();
                if (mode == ComposeMode.ReplyAll)
                {
                    toList.AddRange(om.To.Mailboxes.Where(x => !Me(x)));
                    Cc.Text = string.Join(", ", om.Cc.Mailboxes.Where(x => !Me(x)));
                }
                if (toList.All(Me) && om.To.Mailboxes.Any()) toList = [.. om.To.Mailboxes];   // replying to your own sent mail
                To.Text = string.Join(", ", toList.DistinctBy(x => x.Address.ToLowerInvariant()));
                Subject.Text = Regex.IsMatch(subject, @"^\s*re\s*:", RegexOptions.IgnoreCase) ? subject : "Re: " + subject;
                body = start + Sig.Quote("<br><div>" + Html.Encode(T("On {0:f}, {1} wrote:", om.Date.ToLocalTime(), om.From.ToString())) + $"</div><blockquote type=\"cite\">{Inline(Html.Quotable(om))}</blockquote>");
                break;
            case ComposeMode.Forward:
                Subject.Text = Regex.IsMatch(subject, @"^\s*fwd?\s*:", RegexOptions.IgnoreCase) ? subject : "Fwd: " + subject;
                foreach (var part in om.Attachments.Where(a => !AttachmentIndex.CryptoPart(a))) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = start + Sig.Quote("<br><div>" + Html.Encode(T("---------- Forwarded message ----------")) + "<br>" +
                       Html.Encode(T("From: {0}", om.From.ToString())) + "<br>" + Html.Encode(T("Date: {0:f}", om.Date.ToLocalTime())) + "<br>" +
                       Html.Encode(T("Subject: {0}", subject)) + "<br>" + Html.Encode(T("To: {0}", om.To.ToString())) + "</div><br>" +
                       Inline(Html.Quotable(om)));
                break;
            case ComposeMode.Draft:
                To.Text = om.To.ToString(); Cc.Text = om.Cc.ToString(); Bcc.Text = om.Bcc.ToString(); Subject.Text = subject;
                foreach (var part in om.Attachments.Where(a => !AttachmentIndex.CryptoPart(a))) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = Inline(Html.Quotable(om));
                (ReadReceiptMenu.IsChecked, DeliveryMenu.IsChecked) = Receipts.Requested(om);
                break;
        }
        AutoCopies();
        Files.ItemsSource = files.ToList();
    }

    /// <summary>The account's Always Cc / Bcc, added to what is there (a draft has them already).</summary>
    void AutoCopies()
    {
        if (mode != ComposeMode.Draft && Identity?.Account is { } a)
        {
            if (a.AutoCc.Length > 0) Cc.Text = Cc.Text.Length > 0 ? Cc.Text + ", " + a.AutoCc : a.AutoCc;
            if (a.AutoBcc.Length > 0) Bcc.Text = Bcc.Text.Length > 0 ? Bcc.Text + ", " + a.AutoBcc : a.AutoBcc;
        }
        if (Cc.Text.Length > 0) CcRow.Visibility = Visibility.Visible;
        if (Bcc.Text.Length > 0) BccRow.Visibility = Visibility.Visible;
    }

    /// <summary>Inline images of the quoted message as data: URIs, so they show while writing and go out with the reply.</summary>
    string Inline(string html)
    {
        if (om is null) return html;
        foreach (var p in om.BodyParts.OfType<MimePart>().Where(p => p.ContentId is not null && p.Content is not null))
        {
            using var ms = new MemoryStream();
            p.Content!.DecodeTo(ms);
            html = html.Replace("cid:" + p.ContentId!.Trim('<', '>'), $"data:{p.ContentType.MimeType};base64,{Convert.ToBase64String(ms.ToArray())}", StringComparison.OrdinalIgnoreCase);
        }
        return html;
    }

    async Task InitEditor()
    {
        await WebEditor.Init(Editor, () => body, EditorFailed, () => s.ReaderDark, TakeFiles);
        var w = Editor.CoreWebView2;
        async Task Ready()
        {
            // The page tells of each edit through its title, a new one every time, so that one after a saved draft counts too.
            await w.ExecuteScriptAsync("{let n=0;document.getElementById('ed').addEventListener('input',()=>document.title='changed'+ ++n)}");
            await w.ExecuteScriptAsync(Html.DarkScript(s.ReaderDark));
            if (To.Text.Length > 0 && mode != ComposeMode.Forward) { Editor.Focus(); await w.ExecuteScriptAsync("var e=document.getElementById('ed');e.focus();var r=document.createRange();r.setStart(e,0);r.collapse(true);var s=getSelection();s.removeAllRanges();s.addRange(r);"); }
            else To.Focus();
            WebEditor.Warm(s.ReaderDark);   // for the next window
        }
        w.NavigationCompleted += async (_, _) => await Ready();
        w.DocumentTitleChanged += (_, _) => { if (w.DocumentTitle.StartsWith("changed", StringComparison.Ordinal)) changed = true; };   // the page's own title, as it loads, is no edit
        // Started ahead of time, the page is already there, empty: only the text goes in.
        if (w.Source == WebEditor.Page) { await w.ExecuteScriptAsync($"document.getElementById('ed').innerHTML={System.Text.Json.JsonSerializer.Serialize(body)}"); await Ready(); }
        else w.Navigate(WebEditor.Page);
        // What is written is remembered every few seconds: if WebView2 dies, the editor comes back with it.
        keep ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(5), System.Windows.Threading.DispatcherPriority.Background,
            async (_, _) => { if (await BodyHtml() is { Length: > 0 } now) body = now; }, Dispatcher);
    }

    System.Windows.Threading.DispatcherTimer? keep;

    /// <summary>The same dark or light background as the reader's moon/sun button; only how it looks here, the mail is sent as written.</summary>
    async void Dark_Click(object sender, RoutedEventArgs e)
    {
        s.ReaderDark = !s.ReaderDark;
        s.Save();
        ShowDark();
        if (Editor.CoreWebView2 is { } w) await w.ExecuteScriptAsync(Html.DarkScript(s.ReaderDark));
    }

    void ShowDark()
    {
        var bg = WebEditor.Background(s.ReaderDark);
        EditorBacking.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(bg.R, bg.G, bg.B));
        Editor.DefaultBackgroundColor = bg;
        var tip = s.ReaderDark ? T("Light background") : T("Dark background");
        DarkButton.Content = s.ReaderDark ? "" : "";
        DarkButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(DarkButton, tip);
    }

    /// <summary>WebView2's process died: the editor is loaded again (made anew when the control itself is gone) with the text as last remembered, and says so.</summary>
    async void EditorFailed(bool gone)
    {
        if (sent) return;
        Status.Text = T("The editor stopped and was started again. The last few seconds of typing may be missing.");
        changed = true;
        if (gone) Editor = await WebEditor.Restart(Editor, fresh => { Editor = fresh; return InitEditor(); });
        else Editor.CoreWebView2.Reload();
    }

    Identity? Identity => From.SelectedItem as Identity;
    Account? Account => Identity?.Account;

    Task<string> BodyHtml() => WebEditor.Read(Editor, body);

    async Task<MimeMessage?> Build(bool forSending)
    {
        if (Identity is not { } me) { Status.Text = T("Add an account first."); return null; }
        var m = new MimeMessage { Subject = Subject.Text.Trim(), MessageId = messageId, Date = DateTimeOffset.Now };
        me.ApplyTo(m);   // From, and its Reply-To
        foreach (var (box, list) in new[] { (To, m.To), (Cc, m.Cc), (Bcc, m.Bcc) })
        {
            var text = box.Text.Trim().TrimEnd(',', ';');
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
        Html.SetBody(bb, await BodyHtml());   // pictures (pasted, inserted, the signature's) go inline
        foreach (var f in files)
        {
            if (f.Path is not null) bb.Attachments.Add(f.Path);
            else if (f.Part is not null) bb.Attachments.Add(f.Part);
        }
        if (AttachKeyMenu.IsChecked && AttachKeyMenu.Visibility == Visibility.Visible
            && await Task.Run(() => OwnKey(me.Email) is { } fpr ? Pgp.Shared.KeyAttachment(fpr) : null) is { } key) bb.Attachments.Add(key);
        m.Body = bb.ToMessageBody();
        // Done when it goes out (after Undo), so the outbox and the drafts keep it plain; drafts remember the choice.
        Pgp.SetRequest(m, SignToggle.IsChecked == true && SignToggle.IsEnabled, EncryptToggle.IsChecked == true && EncryptToggle.IsEnabled);
        Receipts.SetRequest(m, ReadReceiptMenu.IsChecked, DeliveryMenu.IsChecked);
        return m;
    }

    async void Send_Click(object sender, RoutedEventArgs e) => await Send(DateTime.Now.AddSeconds(s.UndoSeconds));

    /// <summary>Into the outbox: it goes after the Undo seconds, or at the time picked. The window closes at once.</summary>
    async Task Send(DateTime at)
    {
        if (sharing > 0) { Dialogs.Tell(this, T("A file is still uploading: send the message when it's done, so its link is in it.")); return; }
        if (!await KeysOk()) return;
        if (await Build(forSending: true) is not { } m || Account is not { } a) return;
        if (string.IsNullOrEmpty(m.Subject) && !Dialogs.Confirm(this, T("Send without a subject?"), T("Send"))) return;
        if (!await RecipientsOk(m, a)) return;
        var id = Outbox.Queue(a, m, at, orig, answerFlag, watchDays);
        sent = true;
        RemoveOldDrafts(includeOriginal: true);
        (Application.Current.MainWindow as MainWindow)?.Queued(id, a, m, orig, answerFlag, at);
        Close();
    }

    void SendMenu_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        b.ContextMenu.PlacementTarget = b;
        b.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        b.ContextMenu.IsOpen = true;
    }

    async void Later_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now;
        DateTime? at = sender == LaterHour ? now.AddHours(1)
            : sender == LaterMorning ? now.Date.AddDays(1).AddHours(8)
            : sender == LaterMonday ? now.Date.AddDays(((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7 is 0 ? 7 : ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7).AddHours(8)
            : Dialogs.PickTime(this, T("Send later"), now.AddHours(1));
        if (at is { } when && when > now) await Send(when);
    }

    void Watch_Click(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        watchDays = int.Parse((string)item.Tag);
        foreach (var m in SendMenu.Items.OfType<MenuItem>().Where(m => m.IsCheckable && m.Tag is string)) m.IsChecked = m == item;
        Status.Text = watchDays switch
        {
            <= 0 => "",
            1 => T("You'll be reminded if nobody replies in a day."),
            7 => T("You'll be reminded if nobody replies in a week."),
            _ => N(watchDays, "You'll be reminded if nobody replies in {0} day.", "You'll be reminded if nobody replies in {0} days."),
        };
    }

    void Templates_Click(object sender, RoutedEventArgs e)
    {
        TemplatesMenu.Items.Clear();
        foreach (var t in s.Templates)
        {
            var item = new MenuItem { Header = t.Name };
            item.Click += async (_, _) =>
            {
                if (Editor.CoreWebView2 is not { } w) return;
                var html = string.Join("<br>", Html.Encode(t.Text).Split('\n').Select(l => l.TrimEnd('\r')));
                Editor.Focus();
                await w.ExecuteScriptAsync("document.getElementById('ed').focus();document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(html) + ")");
                changed = true;
            };
            TemplatesMenu.Items.Add(item);
        }
        if (TemplatesMenu.Items.Count > 0) TemplatesMenu.Items.Add(new Separator());
        var manage = new MenuItem { Header = T("Manage quick text…") };
        manage.Click += (_, _) => new SettingsWindow(s, tab: "Quick text") { Owner = this }.ShowDialog();
        TemplatesMenu.Items.Add(manage);
        TemplatesButton.ContextMenu.PlacementTarget = TemplatesButton;
        TemplatesButton.ContextMenu.IsOpen = true;
    }

    void RemoveOldDrafts(bool includeOriginal)
    {
        if (Account is not { } a || Store.FolderByRole(a.Id, "drafts") is not { } drafts) return;
        var old = Store.List([drafts.Id], "", Store.Quick.None).Where(x => x.MessageId == messageId || (includeOriginal && mode == ComposeMode.Draft && orig is not null && x.Id == orig.Id)).ToList();
        if (old.Count > 0) Mailer.Delete(old, permanent: true);
    }

    async void SaveDraft_Click(object sender, RoutedEventArgs e) => await SaveDraft();

    async Task<bool> SaveDraft()
    {
        if (await Build(forSending: false) is not { } m || Account is not { } a) return false;
        RemoveOldDrafts(includeOriginal: true);
        var up = Mailer.SaveCopy(a, m, "drafts", MF.Seen | MF.Draft);
        changed = false;
        saved = true;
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

    async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sent || !(changed || !saved && Subject.Text.Length > 0 && mode == ComposeMode.New)) return;
        var r = Dialogs.Ask(this, T("Keep this message as a draft?"), [T("Save draft"), T("Discard"), T("Keep writing")]);
        if (r is 2 or -1) { e.Cancel = true; return; }
        if (r == 0)
        {
            e.Cancel = true;
            if (await SaveDraft()) { sent = true; Close(); }
        }
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter) { Send_Click(this, e); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S) { SaveDraft_Click(this, e); e.Handled = true; }
        else if (e.Key == Key.Escape && !Suggest.IsOpen) { Close(); e.Handled = true; }
    }

    void Subject_TextChanged(object sender, TextChangedEventArgs e)
    {
        Title = Subject.Text.Length > 0 ? Subject.Text : T("New message");
        changed = true;
    }

    async void From_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        changed = true;
        if (!IsLoaded) return;   // the constructor's own pick
        if (!signaturePicked) await SetSignature(Sig.Default(s, Identity, IsReply));   // the new address's own, unless one was chosen by hand
        await ShowPgp(start: false);
    }

    // ---------- the signature ----------

    /// <summary>Another signature (or none) in the place of the one the message has (Sig.Swap): the text around it stays.</summary>
    async Task SetSignature(MailSignature? sig)
    {
        if (Editor.CoreWebView2 is not { } w) return;
        await w.ExecuteScriptAsync(Sig.SwapScript(await BodyHtml(), sig));
        changed = true;
    }

    /// <summary>The library with the one this message has ticked, (none), and the way to Settings.</summary>
    async void Signature_Click(object sender, RoutedEventArgs e)
    {
        var menu = SignatureButton.ContextMenu;
        var current = Sig.Current(await BodyHtml()) ?? "";
        menu.Items.Clear();
        foreach (var sig in s.Signatures.Append(null))
        {
            var item = new MenuItem { Header = sig?.Name ?? T("(none)"), IsCheckable = true, IsChecked = current == (sig?.Id ?? "") };
            item.Click += async (_, _) => { signaturePicked = true; await SetSignature(sig); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = T("Signatures…") };
        manage.Click += (_, _) => new SettingsWindow(s, tab: "Signatures") { Owner = this }.ShowDialog();
        menu.Items.Add(manage);
        menu.PlacementTarget = SignatureButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;   // under its button, also when opened from the keyboard
        menu.IsOpen = true;
    }

    // ---------- OpenPGP: Sign, Encrypt, the missing keys ----------

    /// <summary>
    /// The chips show once you have a key of your own; they work for an identity that has one. At the start a draft (or
    /// an undone send) gets back what it asked for, and an answer to encrypted mail starts encrypted.
    /// </summary>
    async Task ShowPgp(bool start)
    {
        var email = Identity?.Email ?? "";
        var (any, own) = await Task.Run(() => (Pgp.Shared.AnyOwn(), email.Length > 0 && Pgp.Shared.HasOwnKey(email)));
        PgpChips.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        SignToggle.IsEnabled = EncryptToggle.IsEnabled = own;
        AttachKeyMenu.Visibility = AttachKeySeparator.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
        SignToggle.ToolTip = own ? T("Sign: people with your public key can check it is from you and unchanged") : T("There is no OpenPGP key of yours for {0}, so the message can't be signed.", email);
        EncryptToggle.ToolTip = own ? T("Encrypt: only the recipients can read it") : T("Encrypting needs an OpenPGP key of yours for {0}.", email);
        if (!own) SignToggle.IsChecked = EncryptToggle.IsChecked = AttachKeyMenu.IsChecked = false;
        else if (start && mode == ComposeMode.Draft && om is not null)
        {
            (SignToggle.IsChecked, EncryptToggle.IsChecked) = Pgp.Requested(om);
            encryptTouched = true;
        }
        else if (start && EncryptedOriginal) { EncryptToggle.IsChecked = true; encryptTouched = true; }
        await CheckKeys();
    }

    void Sign_Click(object sender, RoutedEventArgs e) => changed = true;

    async void Encrypt_Click(object sender, RoutedEventArgs e)
    {
        changed = true;
        encryptTouched = true;
        await CheckKeys();
    }

    /// <summary>The addresses written so far (any that don't parse yet are left out).</summary>
    List<MailboxAddress> Recipients() =>
        [.. new[] { To.Text, Cc.Text, Bcc.Text }.SelectMany(t => InternetAddressList.TryParse(t.Replace(';', ','), out var l) ? l.Mailboxes : []).Where(x => x.Address.Contains('@'))];

    /// <summary>
    /// With Encrypt on, the people with no key are named under the addresses. Until Encrypt is set by hand it follows
    /// Autocrypt: on when every recipient has a key and asked for encrypted mail.
    /// </summary>
    async Task CheckKeys()
    {
        if (PgpChips.Visibility != Visibility.Visible || !EncryptToggle.IsEnabled || Identity is not { } me) { KeyNote.Visibility = Visibility.Collapsed; return; }
        var people = Recipients();
        bool follow = !encryptTouched && people.Count > 0;
        var (missing, mutual) = await Task.Run(() => (Pgp.Shared.MissingKeys([.. people, new MailboxAddress(me.Name, me.Email)]), follow && Pgp.Shared.AllMutual(people)));
        if (follow) EncryptToggle.IsChecked = mutual;
        KeyNoteText.Text = T("No OpenPGP key for {0}. They won't be able to read it.", string.Join(", ", missing.Select(x => x.Address)));
        KeyNote.Visibility = EncryptToggle.IsChecked == true && missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Encrypted to someone without a key it couldn't go (the outbox would hold it): asked first, sent unencrypted or not at all.</summary>
    async Task<bool> KeysOk()
    {
        if (EncryptToggle.IsChecked != true || !EncryptToggle.IsEnabled) return true;
        await CheckKeys();
        if (KeyNote.Visibility != Visibility.Visible) return true;
        if (Dialogs.Ask(this, KeyNoteText.Text, [T("Send unencrypted"), T("Cancel")]) != 0) return false;
        EncryptToggle.IsChecked = false;
        encryptTouched = true;
        KeyNote.Visibility = Visibility.Collapsed;
        return true;
    }

    /// <summary>The fingerprint of your key for an address, for "Attach my public key".</summary>
    static string? OwnKey(string email) => Pgp.Shared.Keys().FirstOrDefault(k => k.IsOwn && k.UserIds.Any(u =>
        (MailboxAddress.TryParse(u, out var mb) && mb is not null ? mb.Address : u).Equals(email, StringComparison.OrdinalIgnoreCase)))?.Fingerprint;
    void CcToggle_Click(object sender, RoutedEventArgs e) { CcRow.Visibility = Visibility.Visible; Cc.Focus(); }
    void BccToggle_Click(object sender, RoutedEventArgs e) { BccRow.Visibility = Visibility.Visible; Bcc.Focus(); }

    // ---------- attachments ----------

    void Attach_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true };
        if (d.ShowDialog(this) == true) AddFiles(d.FileNames);
    }

    // Previews: the address and subject boxes would refuse files before the window heard of them.
    void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;   // text goes to the box under it
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Effects = DragDropEffects.Copy;   // not Move, its default: the program they came from could delete them
        e.Handled = true;
        TakeFiles(paths);
    }

    /// <summary>Files dropped on the window, or on the editor in it; folders are left out.</summary>
    void TakeFiles(IEnumerable<string> paths)
    {
        var dropped = paths.Where(File.Exists).ToList();
        if (dropped.Count > 0) AddFiles(dropped);
    }

    void AddFiles(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        var large = list.Where(p => new FileInfo(p).Length > Cloud.Large).ToList();
        if (large.Count > 0 && Cloud.Account() is { } cloud
            && Dialogs.Ask(this, T("{0} is large. Share it as a link through {1} instead?", string.Join(", ", large.Select(System.IO.Path.GetFileName)), cloud.Title), [T("Share a link"), T("Attach")]) == 0)
        {
            list = [.. list.Except(large)];
            _ = ShareLarge(cloud, large);
        }
        foreach (var p in list) files.Add(new FileItem($"{System.IO.Path.GetFileName(p)}  ·  {MailLabs.Files.Size(new FileInfo(p).Length)}", p, null));
        Files.ItemsSource = files.ToList();
        changed = true;
        var total = files.Where(f => f.Path is not null).Sum(f => new FileInfo(f.Path!).Length);
        if (sharing == 0) Status.Text = total > 20 * 1024 * 1024 ? T("Attachments total {0}: many servers refuse messages over 20–25 MB.", MailLabs.Files.Size(total)) : "";
    }

    /// <summary>Files on their way to the cloud, whose links aren't in the message yet.</summary>
    int sharing;

    /// <summary>Uploads each file and puts its link in the message where the cursor is.</summary>
    async Task ShareLarge(DavAccount cloud, List<string> large)
    {
        sharing += large.Count;
        foreach (var p in large)
        {
            Status.Text = T("Uploading {0}…", System.IO.Path.GetFileName(p));
            try
            {
                var url = await Task.Run(() => Cloud.Share(cloud, p));
                if (!IsLoaded) return;   // closed meanwhile
                if (Editor.CoreWebView2 is { } w)
                    await w.ExecuteScriptAsync("document.getElementById('ed').focus();document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(Cloud.Html(p, url)) + ")");
                changed = true;
                Status.Text = "";
            }
            catch (Exception e) when (e is DavException or System.Net.Http.HttpRequestException or IOException or TaskCanceledException)
            { Status.Text = ""; if (IsLoaded) Dialogs.Tell(this, e.Message); }
            finally { sharing--; }
        }
    }

    void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FileItem f) files.Remove(f);
        Files.ItemsSource = files.ToList();
    }

    // ---------- formatting ----------

    async void Format_Click(object sender, RoutedEventArgs e)
    {
        if (Editor.CoreWebView2 is not { } w || (sender as FrameworkElement)?.Tag is not string cmd || WebEditor.Command(this, cmd) is not { } script) return;
        Editor.Focus();
        await w.ExecuteScriptAsync("document.getElementById('ed').focus();" + script);
        changed = true;
    }

    // ---------- address completion ----------

    static string Token(TextBox box)
    {
        var t = box.Text;
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        return t[(cut + 1)..].Trim();
    }

    async void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        changed = true;
        var box = (TextBox)sender;
        var token = Token(box);
        if (token.Length < 1) { Suggest.IsOpen = false; return; }
        var hits = Store.Contacts(token).Take(8).ToList();
        if (hits.Count < 8 && Mailer.S.LdapUrl.Length > 0)   // the company directory, after a pause in typing
        {
            await Task.Delay(300);
            if (Token(box) != token) return;
            hits.AddRange(await Ldap.Complete(token, hits));
            if (Token(box) != token) return;
        }
        if (hits.Count == 0) { Suggest.IsOpen = false; return; }
        suggestFor = box;
        SuggestList.ItemsSource = hits;
        SuggestList.SelectedIndex = 0;
        Suggest.PlacementTarget = box;
        Suggest.Width = box.ActualWidth;
        Suggest.IsOpen = true;
    }

    void Address_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!Suggest.IsOpen) return;
        switch (e.Key)
        {
            case Key.Down: SuggestList.SelectedIndex = Math.Min(SuggestList.Items.Count - 1, SuggestList.SelectedIndex + 1); break;
            case Key.Up: SuggestList.SelectedIndex = Math.Max(0, SuggestList.SelectedIndex - 1); break;
            case Key.Enter or Key.Tab: Pick(); break;
            case Key.Escape: Suggest.IsOpen = false; break;
            default: return;
        }
        e.Handled = true;
    }

    void Address_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!SuggestList.IsKeyboardFocusWithin) Suggest.IsOpen = false;
        NoteRecipients();
    }

    // ---------- the recipients: misdirected mail ----------

    /// <summary>Under the address fields, the first thing worth knowing about the recipients (outside the company, a lookalike address).</summary>
    async void NoteRecipients()
    {
        _ = CheckKeys();
        var typed = string.Join(",", To.Text, Cc.Text, Bcc.Text).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x.Contains('@')).ToList();
        var me = Account?.Email;
        var first = typed.Count == 0 ? null : (await Task.Run(() => Safety.CheckRecipients(typed, me))).FirstOrDefault();
        RecipientNote.Visibility = first is null ? Visibility.Collapsed : Visibility.Visible;
        if (first is null) return;
        bool warn = first.Level != Safety.Level.Info;
        RecipientText.Text = first.Text;
        RecipientIcon.Text = warn ? "" : "";
        RecipientText.SetResourceReference(ForegroundProperty, warn ? "Amber" : "Text2");
        RecipientIcon.SetResourceReference(ForegroundProperty, warn ? "Amber" : "Text2");
    }

    /// <summary>Before it goes: an address never written to that imitates a known one is asked about (Send anyway, or go back).</summary>
    async Task<bool> RecipientsOk(MimeMessage m, Account a)
    {
        var to = m.To.Mailboxes.Concat(m.Cc.Mailboxes).Concat(m.Bcc.Mailboxes).Select(x => x.ToString()).ToList();
        var serious = (await Task.Run(() => Safety.CheckRecipients(to, a.Email))).Where(w => w.Level != Safety.Level.Info).Select(w => w.Text).Distinct().ToList();
        return serious.Count == 0 || Dialogs.Ask(this, string.Join("\n\n", serious), [T("Check the recipients"), T("Send anyway")]) == 1;
    }

    // ---------- message templates ----------

    void MessageTemplates_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        var menu = b.ContextMenu;
        menu.Items.Clear();
        foreach (var t in s.MessageTemplates)
        {
            var item = new MenuItem { Header = t.Name };
            item.Click += async (_, _) => await ApplyTemplate(t);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var save = new MenuItem { Header = T("Save as template") };
        save.Click += async (_, _) => await SaveAsTemplate();
        menu.Items.Add(save);
        var manage = new MenuItem { Header = T("Manage templates…") };
        manage.Click += (_, _) => new SettingsWindow(s, tab: "Templates") { Owner = this }.ShowDialog();
        menu.Items.Add(manage);
        menu.PlacementTarget = b;
        menu.IsOpen = true;
    }

    /// <summary>
    /// A whole message: its recipients when none are written yet, its subject when there is none, its text at the caret
    /// with the placeholders filled for the first recipient and this identity, and its files (those still there).
    /// </summary>
    async Task ApplyTemplate(MessageTemplate t)
    {
        if (Editor.CoreWebView2 is not { } w || Identity is not { } me) return;
        if (To.Text.Trim().Length == 0)
        {
            To.Text = t.To; Cc.Text = t.Cc; Bcc.Text = t.Bcc;
            if (Cc.Text.Length > 0) CcRow.Visibility = Visibility.Visible;
            if (Bcc.Text.Length > 0) BccRow.Visibility = Visibility.Visible;
        }
        var first = InternetAddressList.TryParse(To.Text.Replace(';', ','), out var list) ? list.Mailboxes.FirstOrDefault()?.ToString() : null;
        var x = t.Expand(first, me.Name, me.Email);
        if (Subject.Text.Trim().Length == 0) Subject.Text = x.Subject;
        // Written as plain text in Settings: its lines stay lines.
        var html = x.Body.Contains('<') ? Sig.Strip(x.Body) : string.Join("<br>", x.Body.Split('\n').Select(l => l.TrimEnd('\r')));   // never a second signature
        Editor.Focus();
        await w.ExecuteScriptAsync("document.getElementById('ed').focus();document.execCommand('insertHTML', false, " + JsonSerializer.Serialize(html) + ")");
        var missing = x.Attachments.Where(p => !File.Exists(p)).ToList();
        if (x.Attachments.Count > missing.Count) AddFiles(x.Attachments.Where(File.Exists));
        if (missing.Count > 0) Status.Text = T("Not found: {0}", string.Join(", ", missing.Select(System.IO.Path.GetFileName)));
        changed = true;
        NoteRecipients();
    }

    async Task SaveAsTemplate()
    {
        if (Dialogs.Input(this, T("Save as template"), T("Name"), Subject.Text.Trim()) is not { Length: > 0 } name) return;
        s.MessageTemplates.Add(new MessageTemplate
        {
            Name = name, Subject = Subject.Text.Trim(), To = To.Text.Trim().TrimEnd(','), Cc = Cc.Text.Trim().TrimEnd(','), Bcc = Bcc.Text.Trim().TrimEnd(','),
            Body = Sig.Strip(await BodyHtml()), Attachments = [.. files.Where(f => f.Path is not null).Select(f => f.Path!)],
        });
        s.Save();
        Status.Text = T("Saved.");
    }

    void SuggestList_Click(object sender, MouseButtonEventArgs e) => Pick();

    void Pick()
    {
        if (suggestFor is null || SuggestList.SelectedItem is not Contact c) return;
        var t = suggestFor.Text;
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        suggestFor.Text = (cut >= 0 ? t[..(cut + 1)] + " " : "") + new MailboxAddress(c.Name, c.Email) + ", ";
        suggestFor.CaretIndex = suggestFor.Text.Length;
        Suggest.IsOpen = false;
        suggestFor.Focus();
    }
}
