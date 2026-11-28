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
    readonly string messageId = MimeUtils.GenerateMessageId();
    string body = "";
    bool sent, changed;
    TextBox? suggestFor;

    /// <summary>What sending marks on the message answered: replied, forwarded, or nothing.</summary>
    readonly MF answerFlag;
    int watchDays;

    public ComposeWindow(Settings settings, Account account, ComposeMode mode, Msg? orig, MimeMessage? om, string? to, MF? answerFlag = null)
    {
        this.answerFlag = answerFlag ?? (orig is null ? MF.None : mode is ComposeMode.Reply or ComposeMode.ReplyAll ? MF.Answered : mode == ComposeMode.Forward ? MF.Forwarded : MF.None);
        s = settings;
        this.mode = mode;
        this.orig = orig;
        this.om = om;
        InitializeComponent();
        From.ItemsSource = s.Accounts.Where(a => a.Kind != "local").ToList();
        From.SelectedItem = s.Accounts.FirstOrDefault(a => a.Id == account.Id && a.Kind != "local") ?? From.Items.Cast<Account>().FirstOrDefault();
        var me = (From.SelectedItem as Account)?.Email ?? "";
        if (to is not null) To.Text = to;
        Fill(me);
        changed = false;   // filling the fields above is not an edit
        Loaded += async (_, _) => await InitEditor();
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
                body = "<br>" + sig + "<br><div>" + Html.Encode(T("On {0:f}, {1} wrote:", om.Date.ToLocalTime(), om.From.ToString())) + $"</div><blockquote type=\"cite\">{Inline(Html.Quotable(om))}</blockquote>";
                break;
            case ComposeMode.Forward:
                Subject.Text = Regex.IsMatch(subject, @"^\s*fwd?\s*:", RegexOptions.IgnoreCase) ? subject : "Fwd: " + subject;
                foreach (var part in om.Attachments) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = "<br>" + sig + "<br><div>" + Html.Encode(T("---------- Forwarded message ----------")) + "<br>" +
                       Html.Encode(T("From: {0}", om.From.ToString())) + "<br>" + Html.Encode(T("Date: {0:f}", om.Date.ToLocalTime())) + "<br>" +
                       Html.Encode(T("Subject: {0}", subject)) + "<br>" + Html.Encode(T("To: {0}", om.To.ToString())) + "</div><br>" +
                       Inline(Html.Quotable(om));
                break;
            case ComposeMode.Draft:
                To.Text = om.To.ToString(); Cc.Text = om.Cc.ToString(); Bcc.Text = om.Bcc.ToString(); Subject.Text = subject;
                foreach (var part in om.Attachments) files.Add(new FileItem((part as MimePart)?.FileName ?? "attachment", null, part));
                body = Inline(Html.Quotable(om));
                break;
        }
        if (Cc.Text.Length > 0) CcRow.Visibility = Visibility.Visible;
        if (Bcc.Text.Length > 0) BccRow.Visibility = Visibility.Visible;
        Files.ItemsSource = files.ToList();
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
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.Folder, "WebView2"));
        await Editor.EnsureCoreWebView2Async(env);
        var w = Editor.CoreWebView2;
        w.Settings.AreDevToolsEnabled = false;
        w.Settings.AreHostObjectsAllowed = false;
        w.Settings.IsWebMessageEnabled = false;
        w.Settings.IsGeneralAutofillEnabled = false;
        w.AddWebResourceRequestedFilter("https://mail.local/*", CoreWebView2WebResourceContext.All);
        w.WebResourceRequested += (_, e) =>
            // Scripts off for the page itself (quoted mail can't run anything); the window's own formatting commands come in through ExecuteScriptAsync.
            e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(Html.ComposePage(body))), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'none'");
        w.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://mail.local/", StringComparison.Ordinal)) e.Cancel = true; };
        w.NewWindowRequested += (_, e) => e.Handled = true;
        w.NavigationCompleted += async (_, _) =>
        {
            await w.ExecuteScriptAsync("document.getElementById('ed').addEventListener('input', () => document.title = 'changed')");
            if (To.Text.Length > 0 && mode != ComposeMode.Forward) { Editor.Focus(); await w.ExecuteScriptAsync("var e=document.getElementById('ed');e.focus();var r=document.createRange();r.setStart(e,0);r.collapse(true);var s=getSelection();s.removeAllRanges();s.addRange(r);"); }
            else To.Focus();
        };
        w.DocumentTitleChanged += (_, _) => changed = true;
        w.Navigate("https://mail.local/compose");
    }

    Account? Account => From.SelectedItem as Account;

    async Task<string> BodyHtml() =>
        Editor.CoreWebView2 is null ? body : JsonSerializer.Deserialize<string>(await Editor.CoreWebView2.ExecuteScriptAsync("document.getElementById('ed').innerHTML")) ?? "";

    [GeneratedRegexAttribute(@"src=""data:(image/[\w.+-]+);base64,([A-Za-z0-9+/=]+)""")] private static partial Regex DataImage();

    async Task<MimeMessage?> Build(bool forSending)
    {
        if (Account is not { } a) { Status.Text = T("Add an account first."); return null; }
        var m = new MimeMessage { Subject = Subject.Text.Trim(), MessageId = messageId, Date = DateTimeOffset.Now };
        m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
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

        var html = await BodyHtml();
        var bb = new BodyBuilder();
        // Pasted and inserted pictures travel as inline parts (cid:), which every mail app shows; data: URIs many don't.
        int n = 0;
        html = DataImage().Replace(html, match =>
        {
            var type = ContentType.Parse(match.Groups[1].Value);
            var res = bb.LinkedResources.Add($"image{++n}.{type.MediaSubtype}", Convert.FromBase64String(match.Groups[2].Value), type);
            res.ContentId = MimeUtils.GenerateMessageId();
            return $"src=\"cid:{res.ContentId}\"";
        });
        bb.HtmlBody = "<!doctype html><html><head><meta charset=\"utf-8\"></head><body style=\"font-family:'Segoe UI',sans-serif;font-size:14px\">" + html + "</body></html>";
        bb.TextBody = Html.ToText(html);
        foreach (var f in files)
        {
            if (f.Path is not null) bb.Attachments.Add(f.Path);
            else if (f.Part is not null) bb.Attachments.Add(f.Part);
        }
        m.Body = bb.ToMessageBody();
        return m;
    }

    async void Send_Click(object sender, RoutedEventArgs e) => await Send(DateTime.Now.AddSeconds(s.UndoSeconds));

    /// <summary>Into the outbox: it goes after the Undo seconds, or at the time picked. The window closes at once.</summary>
    async Task Send(DateTime at)
    {
        if (await Build(forSending: true) is not { } m || Account is not { } a) return;
        if (string.IsNullOrEmpty(m.Subject) && !Dialogs.Confirm(this, T("Send without a subject?"), T("Send"))) return;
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
        foreach (var m in SendMenu.Items.OfType<MenuItem>().Where(m => m.IsCheckable)) m.IsChecked = m == item;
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
        Mailer.SaveCopy(a, m, "drafts", MF.Seen | MF.Draft);
        changed = false;
        Status.Text = T("Draft saved {0:t}", DateTime.Now);
        return true;
    }

    async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sent || !(changed || Subject.Text.Length > 0 && mode == ComposeMode.New)) return;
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

    void From_SelectionChanged(object sender, SelectionChangedEventArgs e) => changed = true;
    void CcToggle_Click(object sender, RoutedEventArgs e) { CcRow.Visibility = Visibility.Visible; Cc.Focus(); }
    void BccToggle_Click(object sender, RoutedEventArgs e) { BccRow.Visibility = Visibility.Visible; Bcc.Focus(); }

    // ---------- attachments ----------

    void Attach_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true };
        if (d.ShowDialog(this) == true) AddFiles(d.FileNames);
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths.Where(File.Exists));
    }

    void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths) files.Add(new FileItem($"{System.IO.Path.GetFileName(p)}  ·  {MailLabs.Files.Size(new FileInfo(p).Length)}", p, null));
        Files.ItemsSource = files.ToList();
        changed = true;
        var total = files.Where(f => f.Path is not null).Sum(f => new FileInfo(f.Path!).Length);
        Status.Text = total > 20 * 1024 * 1024 ? T("Attachments total {0}: many servers refuse messages over 20–25 MB.", MailLabs.Files.Size(total)) : "";
    }

    void RemoveFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FileItem f) files.Remove(f);
        Files.ItemsSource = files.ToList();
    }

    // ---------- formatting ----------

    async void Format_Click(object sender, RoutedEventArgs e)
    {
        if (Editor.CoreWebView2 is not { } w || (sender as FrameworkElement)?.Tag is not string cmd) return;
        string? script = cmd switch
        {
            "quote" => "document.execCommand('formatBlock', false, 'blockquote')",
            "bigger" => "document.execCommand('fontSize', false, '5')",
            "smaller" => "document.execCommand('fontSize', false, '2')",
            "link" => Dialogs.Input(this, T("Link"), T("Address (https://…)"), "https://") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto"
                ? $"document.execCommand('createLink', false, {JsonSerializer.Serialize(u.AbsoluteUri)})" : null,
            "image" => PickImage(),
            _ => $"document.execCommand('{cmd}')",
        };
        if (script is null) return;
        Editor.Focus();
        await w.ExecuteScriptAsync("document.getElementById('ed').focus();" + script);
        changed = true;
    }

    string? PickImage()
    {
        var d = new OpenFileDialog { Filter = T("Pictures") + "|*.png;*.jpg;*.jpeg;*.gif;*.webp" };
        if (d.ShowDialog(this) != true) return null;
        var ext = System.IO.Path.GetExtension(d.FileName).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg");
        return $"document.execCommand('insertImage', false, 'data:image/{ext};base64,{Convert.ToBase64String(File.ReadAllBytes(d.FileName))}')";
    }

    // ---------- address completion ----------

    static string Token(TextBox box)
    {
        var t = box.Text;
        int cut = Math.Max(t.LastIndexOf(','), t.LastIndexOf(';'));
        return t[(cut + 1)..].Trim();
    }

    void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        changed = true;
        var box = (TextBox)sender;
        var token = Token(box);
        if (token.Length < 1) { Suggest.IsOpen = false; return; }
        var hits = Store.Contacts(token).Take(8).ToList();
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
