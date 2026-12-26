using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Finds the mail apps on this computer and brings their accounts, local mail, filters, contacts, calendar and spam training over.</summary>
public sealed class ImportWindow : Window
{
    readonly Settings s;
    readonly List<Found> found = [];
    readonly string? tbProfile;
    readonly StackPanel list = new();
    readonly CheckBox tbMail = new() { Content = T("Local Folders and POP mail"), IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbFilters = new() { Content = T("Filters"), IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbContacts = new() { Content = T("Address books"), IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbCalendar = new() { Content = T("Calendar"), IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbTraining = new() { Content = T("Spam training"), IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    readonly Button go;

    public ImportWindow(Settings settings)
    {
        s = settings;
        Title = T("Import");
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(ForegroundProperty, "Text0");
        FontFamily = (FontFamily)FindResource("UiFont");
        FontSize = 13;
        status.Style = (Style)FindResource("Hint");

        tbProfile = Import.ThunderbirdProfiles().FirstOrDefault();
        if (tbProfile is not null) found.AddRange(Import.Thunderbird(tbProfile));
        try { found.AddRange(Import.Outlook()); } catch (System.Security.SecurityException) { }   // registry closed by policy: nothing to read
        found.AddRange(Import.EmClient());
        foreach (var f in found)
            if (s.Accounts.Any(a => Import.Same(a, f.Account))) f.Selected = false;

        var root = new DockPanel();
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = T("Import"), Style = (Style)FindResource("LargeTitle") });
        head.Children.Add(new TextBlock
        {
            Text = found.Count == 0 ? T("No Thunderbird, Outlook or eM Client accounts on this computer.")
                : T("Found on this computer. IMAP mail downloads again from the server; passwords are asked once."),
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 6, 0, 14),
        });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        go = Dialogs.Pill(T("Import selected"), true);
        go.IsEnabled = found.Count > 0;
        go.Click += async (_, _) => await Run();
        var files = Dialogs.Pill(T("Import .mbox / .eml files…"));
        files.Click += async (_, _) => await ImportFiles();
        var manual = Dialogs.Pill(T("Add an account by hand"));
        manual.Click += (_, _) => { new SettingsWindow(s) { Owner = this }.ShowDialog(); DialogResult = true; };
        var close = Dialogs.Pill(T("Close"));
        close.Click += (_, _) => Close();
        close.IsCancel = true;
        DockPanel.SetDock(go, Dock.Right);
        DockPanel.SetDock(close, Dock.Right);
        close.Margin = new Thickness(0, 0, 8, 0);
        go.VerticalAlignment = close.VerticalAlignment = VerticalAlignment.Top;
        // Wraps: in German or Russian the four buttons don't fit on one line.
        var left = new WrapPanel();
        manual.Margin = files.Margin = new Thickness(0, 0, 8, 8);
        left.Children.Add(manual);
        left.Children.Add(files);
        buttons.Children.Add(go);
        buttons.Children.Add(close);
        buttons.Children.Add(left);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(status);

        if (tbProfile is not null)
        {
            var extras = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            foreach (var c in new[] { tbMail, tbFilters, tbContacts, tbCalendar, tbTraining }) extras.Children.Add(c);
            var box = new StackPanel();
            box.Children.Add(new TextBlock { Text = T("Also from Thunderbird"), Style = (Style)FindResource("Label") });
            box.Children.Add(extras);
            DockPanel.SetDock(box, Dock.Bottom);
            root.Children.Add(box);
        }

        foreach (var f in found)
        {
            var cb = new CheckBox { IsChecked = f.Selected, Margin = new Thickness(0, 0, 0, 8), Tag = f };
            cb.Content = new TextBlock { Text = $"{f.Source}:  {f.Title}", TextWrapping = TextWrapping.Wrap };
            cb.Checked += (_, _) => f.Selected = true;
            cb.Unchecked += (_, _) => f.Selected = false;
            list.Children.Add(cb);
        }
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10), Background = (Brush)FindResource("Well"), Padding = new Thickness(14, 12, 6, 4),
            Child = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        // the card scrolls its list itself, so it has a fixed size, as the window did
        root.Width = 644;
        root.Height = 560;
        var body = Dialogs.Dress(this);
        ((Grid)body.Parent).MaxWidth = double.PositiveInfinity;
        ((Grid)body.Parent).Margin = new Thickness(36, 24, 36, 48);
        body.Children.Add(root);
    }

    async Task Run()
    {
        go.IsEnabled = false;
        var byKey = new Dictionary<string, Account>();
        var added = new List<Account>();
        var progress = new Progress<string>(t => status.Text = t);
        foreach (var f in found)
        {
            var existing = s.Accounts.FirstOrDefault(a => Import.Same(a, f.Account));
            if (!f.Selected && existing is null) continue;
            var a = existing ?? f.Account;
            if (existing is null) { s.Accounts.Add(a); Sig.Adopt(s, a, clear: true); added.Add(a); Mailer.Restart(a); }   // its signatures go to the library
            if (f.ServerKey.Length > 0) byKey[f.ServerKey] = a;
            if (existing is null && f.MailDir is not null && tbMail.IsChecked == true)
            {
                int n = await Task.Run(() => Import.MboxFiles(f.MailDir).Sum(x => Import.Mbox(x.File, a, x.Path, progress)));
                status.Text = a.Title + ": " + N(n, "{0:N0} message", "{0:N0} messages");
            }
        }
        var notes = new List<string> { N(added.Count, "{0} account added.", "{0} accounts added.") };
        if (tbProfile is not null)
        {
            if (tbFilters.IsChecked == true)
            {
                // Shown before any of them is added: what comes over, and what can't with the reason.
                var rules = new List<Rule>();
                var skipped = new List<string>();
                foreach (var f in found.Where(f => f.FiltersFile is not null && byKey.ContainsKey(f.ServerKey)))
                {
                    var (some, not) = Import.ThunderbirdFilters(f.FiltersFile!, byKey[f.ServerKey], s, added);
                    rules.AddRange(some);
                    skipped.AddRange(not);
                }
                bool yes = rules.Count + skipped.Count > 0 && Dialogs.ShowText(this, T("Import filters"), Import.FilterReport(rules, skipped), rules.Count > 0 ? T("Import") : null);
                if (yes) s.Rules.AddRange(rules);
                int n = yes ? rules.Count : 0;
                notes.Add(N(n, "{0} filter.", "{0} filters."));
            }
            if (tbContacts.IsChecked == true)
            {
                var contacts = await Task.Run(() => Import.ThunderbirdContacts(tbProfile));
                foreach (var c in contacts) Store.SaveContact(c);
                notes.Add(N(contacts.Count, "{0} contact.", "{0} contacts."));
            }
            if (tbCalendar.IsChecked == true)
            {
                var events = await Task.Run(() => Import.ThunderbirdCalendar(tbProfile));
                foreach (var ev in events) Store.SaveEvent(ev);
                notes.Add(N(events.Count, "{0} event.", "{0} events."));
            }
            if (tbTraining.IsChecked == true && await Task.Run(() => Import.ThunderbirdTraining(tbProfile))) notes.Add(T("Spam training merged."));
        }
        s.Save();
        foreach (var a in added.Where(a => a.Kind != "local" && a.Secret is null))
        {
            var pw = Dialogs.Input(this, T("Password"), T("Password for {0} ({1} on {2}). Gmail, Yahoo and iCloud need an app password; Outlook.com and Microsoft 365 need Microsoft sign-in, which Mail Labs doesn't support yet.", a.Title, a.User, a.InHost), password: true);
            if (string.IsNullOrEmpty(pw)) continue;
            a.Password = pw;
            s.Save();
            Mailer.Restart(a);
        }
        status.Text = string.Join(" ", notes) + " " + T("Mail is downloading now.");
        Store.Touch(0);
        DialogResult = true;
    }

    async Task ImportFiles()
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = T("Mail files") + "|*.eml;*.mbox;*.mbx;*.*" };
        if (d.ShowDialog(this) != true) return;
        var local = s.Accounts.FirstOrDefault(a => a.Kind == "local");
        if (local is null)
        {
            local = new Account { Kind = "local", Name = "Local Folders" };
            s.Accounts.Add(local);
            s.Save();
            Mailer.Restart(local);
        }
        var progress = new Progress<string>(t => status.Text = t);
        var target = local;
        int n = await Task.Run(() =>
        {
            var inbox = Store.FolderByRole(target.Id, "inbox")!.Id;
            int c = Import.Eml(d.FileNames.Where(f => f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)), inbox);
            foreach (var f in d.FileNames.Where(f => !f.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)))
                c += Import.Mbox(f, target, Path.GetFileNameWithoutExtension(f), progress);
            return c;
        });
        status.Text = N(n, "{0:N0} message imported into Local Folders.", "{0:N0} messages imported into Local Folders.");
        DialogResult = true;
    }
}
