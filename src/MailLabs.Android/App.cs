using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MimeKit;
using static MailLabs.Strings;
using Button = Avalonia.Controls.Button;

namespace MailLabs;

/// <summary>
/// Mail Labs on a phone, one page at a time: the accounts and their folders, a folder's messages, a message, a new
/// message. Back (the system's gesture or button) goes to the page before.
/// </summary>
public class App : Avalonia.Application
{
    public static Settings S { get; private set; } = new();
    static ContentControl? root;
    static readonly Stack<(Control Page, Action? Redraw)> back = [];
    static Action? refresh;   // the page on screen, drawn again when its mail changes

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        S = Background.Boot();
        if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = root = new ContentControl();
            root[!Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemRegionBrush");   // the theme's own, light or dark with the phone
            root.AttachedToVisualTree += (_, _) =>
            {
                if (TopLevel.GetTopLevel(root) is { } top) top.BackRequested += (_, e) => { if (back.Count > 0) { e.Handled = true; Back(); } };
            };
            ShowHome();
        }
        // Changes come from the sync's threads; the page on screen is drawn again once they settle.
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        settle.Tick += (_, _) => { settle.Stop(); refresh?.Invoke(); };
        void Changed() => Dispatcher.UIThread.Post(() => { settle.Stop(); settle.Start(); });
        Store.Changed += _ => Changed();
        Mailer.Status += (_, _, _, _) => Changed();
        base.OnFrameworkInitializationCompleted();
    }

    static void Show(Control page, bool push = true, Action? redraw = null)
    {
        if (root is null) return;
        if (push && root.Content is Control now) back.Push((now, refresh));
        root.Content = page;
        refresh = redraw;
    }

    static void Back()
    {
        if (root is null || back.Count == 0) return;
        (root.Content, refresh) = back.Pop();
        refresh?.Invoke();   // what changed while it was covered (a message read or deleted)
    }

    // ---- pieces ----

    static TextBlock Text(string text, double size = 16, FontWeight weight = FontWeight.Normal, IBrush? color = null)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };
        if (color is not null) t.Foreground = color;   // otherwise the theme's
        return t;
    }

    static readonly IBrush Grey = new SolidColorBrush(Color.FromRgb(0x6b, 0x6f, 0x76)), Red = new SolidColorBrush(Color.FromRgb(0xc4, 0x2b, 0x1c));

    static Button Pill(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(16, 10), MinHeight = 44 };   // 44: a finger's target
        if (primary) b.Classes.Add("accent");
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A row to tap, as tall as a finger needs, read by a screen reader as one button.</summary>
    static Button Row(Control content, Action click)
    {
        var b = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                             Background = Brushes.Transparent, Padding = new Thickness(24, 12), MinHeight = 48, CornerRadius = new CornerRadius(0) };
        b.Click += (_, _) => click();
        return b;
    }

    static Control Page(string title, Control body, params Control[] actions)
    {
        var top = new StackPanel { Margin = new Thickness(24, 24, 24, 8), Spacing = 10 };
        top.Children.Add(Text(title, 26, FontWeight.SemiBold));
        if (actions.Length > 0) { var row = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 }; row.Children.AddRange(actions); top.Children.Add(row); }
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        dock.Children.Add(body);
        return dock;
    }

    static TextBlock Status(string text, bool error = false)
    {
        var line = Text(text, 15, color: error ? Red : null);
        Avalonia.Automation.AutomationProperties.SetLiveSetting(line, Avalonia.Automation.AutomationLiveSetting.Polite);
        return line;
    }

    // ---- the accounts and their folders ----

    static readonly string[] RoleOrder = ["inbox", "drafts", "sent", "archive", "spam", "trash"];

    /// <summary>The first page, drawn again as the sync goes. A problem from the last scan stays until the next one.</summary>
    static void ShowHome(string? status = null, bool error = false) => Show(Home(status, error), push: false, () => ShowHome(status, error));

    static Control Home(string? status = null, bool error = false)
    {
        var list = new StackPanel { Spacing = 2 };
        if (S.Accounts.Count == 0)
            list.Children.Add(new Border { Padding = new Thickness(24, 0), Child = Text(T("In Mail Labs on your computer, open Settings, then Accounts, and choose Send to phone. Scan the code it shows with this phone.")) });
        if (status is not null) list.Children.Add(new Border { Padding = new Thickness(24, 8), Child = Status(status, error) });
        var unread = Store.UnreadCounts();
        foreach (var a in S.Accounts)
        {
            var (said, saidError, bar) = Mailer.Said(a.Id);
            var head = new StackPanel { Margin = new Thickness(24, 18, 24, 4), Children = { Text(a.Title, 18, FontWeight.SemiBold) } };
            if (said.Length > 0) head.Children.Add(Status(said, saidError));   // a sync under way, or why it can't
            if (bar is double part)   // a first sync of thousands of messages: how far it has got
                head.Children.Add(new Avalonia.Controls.ProgressBar { IsIndeterminate = part < 0, Minimum = 0, Maximum = 1, Value = Math.Max(0, part), Margin = new Thickness(0, 6, 0, 0) });
            list.Children.Add(head);
            var folders = Store.Folders(a.Id).OrderBy(f => Array.IndexOf(RoleOrder, f.Role) is var i and >= 0 ? i : RoleOrder.Length).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase);
            foreach (var f in folders)
            {
                int n = unread.GetValueOrDefault(f.Id);
                var row = new DockPanel();
                if (n > 0) { var count = Text(n.ToString(), 15, FontWeight.SemiBold); DockPanel.SetDock(count, Dock.Right); row.Children.Add(count); }
                row.Children.Add(Text(f.Role.Length > 0 ? T(f.Name) : f.Name, 16, n > 0 ? FontWeight.SemiBold : FontWeight.Normal));
                var folder = f;
                list.Children.Add(Row(row, () => OpenFolder(folder)));
            }
        }
        return Page("Mail Labs", new ScrollViewer { Content = list }, Pill(T("Scan the code"), Scan, primary: S.Accounts.Count == 0));
    }

    static void Scan()
    {
        if (MainActivity.Current is not { } activity) return;
        var options = new Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScannerOptions.Builder()
            .SetBarcodeFormats(Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode.FormatQrCode).Build();
        Xamarin.Google.MLKit.Vision.CodeScanner.GmsBarcodeScanning.GetClient(activity, options).StartScan()
            .AddOnSuccessListener(new Done(result =>
            {
                if ((result as Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode)?.RawValue is { } code) Dispatcher.UIThread.Post(() => Receive(code));
            }))
            .AddOnFailureListener(new Done(failure => Dispatcher.UIThread.Post(() =>
                ShowHome(failure?.ToString() is { } why && why.Contains("download", StringComparison.OrdinalIgnoreCase)
                    ? T("Google Play services is still installing the code scanner. Try again in a minute.")   // the first scan on a phone
                    : T("The camera couldn't scan: {0}", failure?.ToString() ?? "?"), true))));
    }

    sealed class Done(Action<Java.Lang.Object?> then) : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener, Android.Gms.Tasks.IOnFailureListener
    {
        public void OnSuccess(Java.Lang.Object? result) => then(result);
        public void OnFailure(Java.Lang.Exception e) => then(new Java.Lang.String(e.Message ?? "?"));
    }

    /// <summary>What the scanned code leads to: the accounts fetched from the computer that shows it, kept, and synced.</summary>
    public static async void Receive(string code)
    {
        if (root is null) return;
        back.Clear();
        ShowHome(T("Getting the accounts…"));
        string unreadable = T("What the computer sent couldn't be read. Show a new code and scan again.");
        string? problem;
        try
        {
            var data = await Transfer.Fetch(code, default);
            foreach (var a in Transfer.Unpack(data))
            {
                S.Accounts.RemoveAll(x => x.Id == a.Id);   // scanned again: the newer one
                S.Accounts.Add(a);
                Mailer.Restart(a);
            }
            S.Save();
            problem = null;
        }
        catch (FormatException) when (!code.StartsWith("MAILLABS1:")) { problem = T("This isn't a Mail Labs code."); }
        catch (FormatException) { problem = unreadable; }
        catch (IOException) { problem = T("The computer couldn't be reached. Check that the phone is on the same Wi-Fi network, then show a new code and scan again."); }
        catch (CryptographicException) { problem = unreadable; }
        ShowHome(problem, problem is not null);
    }

#if DEBUG
    public static void ImportForTest(string file)
    {
        if (S.Accounts.FirstOrDefault(a => a.Kind == "local") is not { } local)
        {
            S.Accounts.Add(local = new Account { Kind = "local", Name = "Test" });
            S.Save();
            Mailer.Restart(local);
        }
        Import.Eml([file], Store.FolderByRole(local.Id, "inbox")!.Id);
        Store.Touch(0);
    }
#endif

    // ---- a folder ----

    static void OpenFolder(Store.FolderRow f)
    {
        var list = new StackPanel();
        void Fill()
        {
            list.Children.Clear();
            var msgs = Store.List([f.Id], "", Store.Quick.None, limit: 300);
            if (msgs.Count == 0) list.Children.Add(new Border { Padding = new Thickness(24, 8), Child = Text(T("No messages here."), color: Grey) });
            foreach (var m in msgs)
            {
                var weight = m.Unread ? FontWeight.SemiBold : FontWeight.Normal;
                var top = new DockPanel();
                var when = Text(When(m.Date), 13, color: Grey);
                DockPanel.SetDock(when, Dock.Right);
                top.Children.Add(when);
                top.Children.Add(Text(m.Sender, 16, weight));
                var msg = m;
                list.Children.Add(Row(new StackPanel { Children = { top, Text(m.ShownSubject, 15, weight), Text(m.Preview, 13, color: Grey) } }, () => OpenMessage(msg)));
            }
        }
        Fill();
        var account = S.Accounts.FirstOrDefault(a => a.Id == f.Account);
        Show(Page(f.Role.Length > 0 ? T(f.Name) : f.Name, new ScrollViewer { Content = list },
                  Pill(T("New message"), () => { if (account is not null) Compose(account, null); }, primary: true)), redraw: Fill);
    }

    static string When(DateTimeOffset d) => d.LocalDateTime.Date == DateTime.Today ? d.LocalDateTime.ToString("t") : d.LocalDateTime.ToString("d MMM");

    // ---- a message ----

    static async void OpenMessage(Msg m)
    {
        var body = new DockPanel();
        var head = new StackPanel { Margin = new Thickness(24, 0, 24, 8), Spacing = 2 };
        head.Children.Add(Text(m.Sender + (m.FromName.Length > 0 ? " <" + m.FromAddr + ">" : ""), 15));
        head.Children.Add(Text(m.Date.LocalDateTime.ToString("f"), 13, color: Grey));
        DockPanel.SetDock(head, Dock.Top);
        body.Children.Add(head);
        var loading = Status(T("Loading…"));
        var place = new ContentControl { Content = new Border { Padding = new Thickness(24, 8), Child = loading } };
        body.Children.Add(place);

        var account = Mailer.AccountOf(m.Folder);
        MimeMessage? mime = null;
        Show(Page(m.ShownSubject, body,
            Pill(T("Reply"), () => { if (account is not null && mime is not null) Compose(account, mime); }, primary: true),
            Pill(T("Mark as unread"), () => { Mailer.SetFlag([m], MF.Seen, false); Back(); }),
            Pill(T("Delete"), () => { Mailer.Delete([m]); Back(); })));

        mime = await Mailer.LoadBody(m);
        if (mime is null) { loading.Text = T("This message can't be loaded now. Check the connection and try again."); return; }
        if (m.Unread) Mailer.MarkRead([m]);
        bool inSpam = Store.Folder(m.Folder)?.Role == "spam";
        bool remote = !inSpam && Trusted(m.FromAddr);
        var web = new NativeWebView();
        bool own = true;
        web.NavigationStarted += (_, e) =>
        {
            // Only the page given here; a link goes to the phone's browser, never inside the reader.
            if (e.Request is not { } u || (own && u.Scheme is "about" or "data") || u.Host == "mail.local") return;
            e.Cancel = true;
            if (u.Scheme is "http" or "https" or "mailto") _ = TopLevel.GetTopLevel(root)?.Launcher.LaunchUriAsync(u);
        };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.NavigationCompleted += (_, _) => own = false;
        place.Content = web;
        // A phone's width, not a desktop page shrunk to fit it.
        var page = Html.StandalonePage(mime, remote).Replace("<head>", "<head><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        web.NavigateToString(page, new Uri("https://mail.local/"));
    }

    static bool Trusted(string addr) => S.TrustedSenders.Any(t => t.StartsWith('@') ? addr.EndsWith(t, StringComparison.OrdinalIgnoreCase) : addr.Equals(t, StringComparison.OrdinalIgnoreCase));

    // ---- a new message ----

    static void Compose(Account a, MimeMessage? original)
    {
        var to = new TextBox { PlaceholderText = T("To") };
        var subject = new TextBox { PlaceholderText = T("Subject") };
        var text = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 200 };
        Avalonia.Automation.AutomationProperties.SetName(to, T("To"));
        Avalonia.Automation.AutomationProperties.SetName(subject, T("Subject"));
        Avalonia.Automation.AutomationProperties.SetName(text, T("Message"));
        if (original is not null)
        {
            to.Text = string.Join(", ", (original.ReplyTo.Count > 0 ? original.ReplyTo : original.From).Mailboxes.Select(x => x.Address));
            subject.Text = "Re: " + Store.BaseSubject(original.Subject ?? "");
            text.Text = "\n\n" + T("{0} wrote:", original.From.ToString()) + "\n" + string.Join("\n", Html.BodyText(original).Split('\n').Select(l => "> " + l));
        }
        var status = Status("");
        var form = new StackPanel { Margin = new Thickness(24, 0, 24, 24), Spacing = 10, Children = { Text(T("From") + ": " + a.Email, 14, color: Grey), to, subject, text, status } };
        Button? send = null;
        send = Pill(T("Send"), async () =>
        {
            if (!InternetAddressList.TryParse(to.Text ?? "", out var list) || list.Mailboxes.Count() == 0) { status.Text = T("Write at least one address in To."); return; }
            var m = new MimeMessage { Subject = subject.Text ?? "", Body = new TextPart("plain") { Text = text.Text ?? "" } };
            m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
            m.To.AddRange(list);
            if (original?.MessageId is { } id)
            {
                m.InReplyTo = id;
                foreach (var r in original.References) m.References.Add(r);
                m.References.Add(id);
            }
            send!.IsEnabled = false;
            status.Text = T("Sending…");
            if (await Outbox.SendNow(a, m) is { } error) { status.Text = T("Not sent: {0}", error); send.IsEnabled = true; return; }
            Back();
        }, primary: true);
        Show(Page(original is null ? T("New message") : T("Reply"), new ScrollViewer { Content = form }, send));
    }
}
