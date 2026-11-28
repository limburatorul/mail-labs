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
    readonly string messageId = MimeUtils.GenerateMessageId();
    string body = "", initialHtml = "";
    bool sent, changed, closingAsked;
    int watchDays;
    TextBox? suggestFor;

    public ComposeWindow() : this(App.S, new Account(), ComposeMode.New, null, null, null) { }

    public ComposeWindow(Settings settings, Account account, ComposeMode mode, Msg? orig, MimeMessage? om, string? to, MF? answerFlag = null)
    {
        s = settings;
        this.mode = mode;
        this.orig = orig;
        this.om = om;
        this.answerFlag = answerFlag ?? (orig is null ? MF.None : mode is ComposeMode.Reply or ComposeMode.ReplyAll ? MF.Answered : mode == ComposeMode.Forward ? MF.Forwarded : MF.None);
        InitializeComponent();
        Watch0.Header = "✓ " + T("Off");
        var senders = s.Accounts.Where(a => a.Kind != "local").ToList();
        From.ItemsSource = senders;
        From.SelectedItem = senders.FirstOrDefault(a => a.Id == account.Id) ?? senders.FirstOrDefault();
        if (to is not null) To.Text = to;
        Fill((From.SelectedItem as Account)?.Email ?? "");
        changed = false;
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        Closing += Window_Closing;
        Editor.NavigationStarted += (_, e) => { if (e.Request is { } u && u.Scheme is not ("about" or "data") && u.Host != "mail.local") e.Cancel = true; };
        Editor.NewWindowRequested += (_, e) => e.Handled = true;
        Editor.NavigationCompleted += async (_, _) =>
        {
            initialHtml = await BodyHtml();   // the editor's own spelling of the starting text, to tell later whether anything was typed
            if ((To.Text ?? "").Length > 0 && mode != ComposeMode.Forward) { Editor.Focus(); await Editor.InvokeScript("var e=document.getElementById('ed');e.focus();var r=document.createRange();r.setStart(e,0);r.collapse(true);var s=getSelection();s.removeAllRanges();s.addRange(r);"); }
            else To.Focus();
        };
        Opened += (_, _) => Editor.NavigateToString(
            "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'none'\">" + Html.ComposePage(body),
            new Uri("https://mail.local/compose"));
    }

    void Fill(string me)
    {
        var sig = From.SelectedItem is Account { Signature.Length: > 0 } a ? "<br><br><div class=\"sig\">-- <br>" + a.Signature + "</div>" : "";
        if (om is null) { body = "<br>" + sig; return; }
        bool Me(MailboxAddress x) => x.Address.Equals(me, StringComparison.OrdinalIgnoreCase);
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
                body = "<br>" + sig + "<br><div>" + Html.Encode(T("On {0:f}, {1} wrote:", om.Date.ToLocalTime(), om.From.ToString())) + $"</div><blockquote type=\"cite\">{Html.WithDataImages(om, Html.Quotable(om))}</blockquote>";
                break;
            case ComposeMode.Forward:
                Subject.Text = Regex.IsMatch(subject, @"^\s*fwd?\s*:", RegexOptions.IgnoreCase) ? subject : "Fwd: " + subject;
                foreach (var part in om.Attachments) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = "<br>" + sig + "<br><div>" + Html.Encode(T("---------- Forwarded message ----------")) + "<br>" +
                       Html.Encode(T("From: {0}", om.From.ToString())) + "<br>" + Html.Encode(T("Date: {0:f}", om.Date.ToLocalTime())) + "<br>" +
                       Html.Encode(T("Subject: {0}", subject)) + "<br>" + Html.Encode(T("To: {0}", om.To.ToString())) + "</div><br>" +
                       Html.WithDataImages(om, Html.Quotable(om));
                break;
            case ComposeMode.Draft:
                To.Text = om.To.ToString(); Cc.Text = om.Cc.ToString(); Bcc.Text = om.Bcc.ToString(); Subject.Text = subject;
                foreach (var part in om.Attachments) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = Html.WithDataImages(om, Html.Quotable(om));
                break;
        }
        CcRow.IsVisible = (Cc.Text ?? "").Length > 0;
        BccRow.IsVisible = (Bcc.Text ?? "").Length > 0;
        FileList.ItemsSource = files.ToList();
    }

    Account? Account => From.SelectedItem as Account;

    async Task<string> BodyHtml()
    {
        var r = await Editor.InvokeScript("document.getElementById('ed').innerHTML");
        if (r is null) return body;
        // Some engines hand back the value as JSON, some as it is.
        if (r.Length >= 2 && r[0] == '"' && r[^1] == '"') try { return JsonSerializer.Deserialize<string>(r) ?? ""; } catch (JsonException) { }
        return r;
    }

    static readonly Regex DataImage = new(@"src=""data:(image/[\w.+-]+);base64,([A-Za-z0-9+/=]+)""", RegexOptions.Compiled);

    async Task<MimeMessage?> Build(bool forSending)
    {
        if (Account is not { } a) { Status.Text = T("Add an account first."); return null; }
        var m = new MimeMessage { Subject = (Subject.Text ?? "").Trim(), MessageId = messageId, Date = DateTimeOffset.Now };
        m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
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
        var html = await BodyHtml();
        var bb = new BodyBuilder();
        int n = 0;
        html = DataImage.Replace(html, match =>
        {
            var type = ContentType.Parse(match.Groups[1].Value);
            var res = bb.LinkedResources.Add($"image{++n}.{type.MediaSubtype}", Convert.FromBase64String(match.Groups[2].Value), type);
            res.ContentId = MimeUtils.GenerateMessageId();
            return $"src=\"cid:{res.ContentId}\"";
        });
        bb.HtmlBody = "<!doctype html><html><head><meta charset=\"utf-8\"></head><body style=\"font-family:sans-serif;font-size:14px\">" + html + "</body></html>";
        bb.TextBody = Html.ToText(html);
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
        if (await Build(forSending: true) is not { } m || Account is not { } a) return;
        if (string.IsNullOrEmpty(m.Subject) && !await Dialogs.Confirm(this, T("Send without a subject?"), T("Send"))) return;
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
        Mailer.SaveCopy(a, m, "drafts", MF.Seen | MF.Draft);
        changed = false;
        Status.Text = T("Draft saved {0:t}", DateTime.Now);
        return true;
    }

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

    void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths) files.Add(new FileItem($"{Path.GetFileName(p)}  ·  {Files.Size(new FileInfo(p).Length)}", p, null));
        FileList.ItemsSource = files.ToList();
        changed = true;
        var total = files.Where(f => f.Path is not null).Sum(f => new FileInfo(f.Path!).Length);
        Status.Text = total > 20 * 1024 * 1024 ? T("Attachments total {0}: many servers refuse messages over 20–25 MB.", Files.Size(total)) : "";
    }

    void RemoveFile_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FileItem f) files.Remove(f);
        FileList.ItemsSource = files.ToList();
    }

    // ---------- formatting ----------

    async void Format_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string cmd) return;
        string? script = cmd switch
        {
            "quote" => "document.execCommand('formatBlock', false, 'blockquote')",
            "bigger" => "document.execCommand('fontSize', false, '5')",
            "smaller" => "document.execCommand('fontSize', false, '2')",
            "link" => await Dialogs.Input(this, T("Link"), T("Address (https://…)"), "https://") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto"
                ? $"document.execCommand('createLink', false, {JsonSerializer.Serialize(u.AbsoluteUri)})" : null,
            "image" => await PickImage(),
            _ => $"document.execCommand('{cmd}')",
        };
        if (script is null) return;
        Editor.Focus();
        await Editor.InvokeScript("document.getElementById('ed').focus();" + script);
        changed = true;
    }

    async Task<string?> PickImage()
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Picture"), FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } path) return null;
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg");
        return $"document.execCommand('insertImage', false, 'data:image/{ext};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}')";
    }

    // ---------- address completion ----------

    void Address_TextChanged(object? sender, TextChangedEventArgs e)
    {
        changed = true;
        var box = (TextBox)sender!;
        var t = box.Text ?? "";
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        var token = t[(cut + 1)..].Trim();
        if (token.Length < 1 || !box.IsFocused) { Suggest.IsOpen = false; return; }
        var hits = Store.Contacts(token).Take(8).ToList();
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
