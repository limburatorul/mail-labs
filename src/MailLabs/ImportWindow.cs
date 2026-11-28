using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace MailLabs;

/// <summary>Finds the mail apps on this computer and brings their accounts, local mail, filters, contacts, calendar and spam training over.</summary>
public sealed class ImportWindow : Window
{
    readonly Settings s;
    readonly List<Found> found = [];
    readonly string? tbProfile;
    readonly StackPanel list = new();
    readonly CheckBox tbMail = new() { Content = "Local Folders and POP mail", IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbFilters = new() { Content = "Filters", IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbContacts = new() { Content = "Address books", IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbCalendar = new() { Content = "Calendar", IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly CheckBox tbTraining = new() { Content = "Spam training", IsChecked = true, Margin = new Thickness(0, 0, 16, 6) };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    readonly Button go;

    public ImportWindow(Settings settings)
    {
        s = settings;
        Title = "Import";
        Width = 700; Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Ground");
        SetResourceReference(ForegroundProperty, "Text0");
        FontFamily = (FontFamily)FindResource("UiFont");
        FontSize = 13;
        status.Style = (Style)FindResource("Hint");

        tbProfile = Import.ThunderbirdProfiles().FirstOrDefault();
        if (tbProfile is not null) found.AddRange(Import.Thunderbird(tbProfile));
        try { found.AddRange(Import.Outlook()); } catch (System.Security.SecurityException) { }   // registry closed by policy: nothing to read
        found.AddRange(Import.EmClient());
        foreach (var f in found)
            if (s.Accounts.Any(a => Same(a, f.Account))) f.Selected = false;

        var root = new DockPanel { Margin = new Thickness(22) };
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = "Import", Style = (Style)FindResource("SectionTitle"), FontSize = 20 });
        head.Children.Add(new TextBlock
        {
            Text = found.Count == 0 ? "No Thunderbird, Outlook or eM Client accounts on this computer."
                : "Found on this computer. IMAP mail downloads again from the server; passwords are asked once.",
            Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 6, 0, 14),
        });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        go = Dialogs.Pill("Import selected", true);
        go.IsEnabled = found.Count > 0;
        go.Click += async (_, _) => await Run();
        var files = Dialogs.Pill("Import .mbox / .eml files…");
        files.Click += async (_, _) => await ImportFiles();
        var manual = Dialogs.Pill("Add an account by hand");
        manual.Click += (_, _) => { new SettingsWindow(s) { Owner = this }.ShowDialog(); DialogResult = true; };
        var close = Dialogs.Pill("Close");
        close.Click += (_, _) => Close();
        close.IsCancel = true;
        DockPanel.SetDock(go, Dock.Right);
        DockPanel.SetDock(close, Dock.Right);
        close.Margin = new Thickness(0, 0, 8, 0);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(manual);
        files.Margin = new Thickness(8, 0, 0, 0);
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
            box.Children.Add(new TextBlock { Text = "Also from Thunderbird", Style = (Style)FindResource("Label") });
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
            CornerRadius = new CornerRadius(14), Background = (Brush)FindResource("Glass"), Padding = new Thickness(14),
            Child = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        Content = root;
    }

    static bool Same(Account a, Account b) =>
        a.Email.Equals(b.Email, StringComparison.OrdinalIgnoreCase) && a.InHost.Equals(b.InHost, StringComparison.OrdinalIgnoreCase) && a.Kind == b.Kind;

    async Task Run()
    {
        go.IsEnabled = false;
        var byKey = new Dictionary<string, Account>();
        var added = new List<Account>();
        var progress = new Progress<string>(t => status.Text = t);
        foreach (var f in found)
        {
            var existing = s.Accounts.FirstOrDefault(a => Same(a, f.Account));
            if (!f.Selected && existing is null) continue;
            var a = existing ?? f.Account;
            if (existing is null) { s.Accounts.Add(a); added.Add(a); Mailer.Restart(a); }
            if (f.ServerKey.Length > 0) byKey[f.ServerKey] = a;
            if (existing is null && f.MailDir is not null && tbMail.IsChecked == true)
            {
                int n = await Task.Run(() => Import.MboxFiles(f.MailDir).Sum(x => Import.Mbox(x.File, a, x.Path, progress)));
                status.Text = $"{a.Title}: {n:N0} messages";
            }
        }
        var notes = new List<string> { $"{added.Count} account(s) added." };
        if (tbProfile is not null)
        {
            if (tbFilters.IsChecked == true)
            {
                int n = 0;
                foreach (var f in found.Where(f => f.FiltersFile is not null && byKey.ContainsKey(f.ServerKey)))
                {
                    var rules = Filters.ParseThunderbird(await File.ReadAllTextAsync(f.FiltersFile!));
                    Import.MapFilterFolders(rules, byKey);
                    foreach (var r in rules.Where(r => !s.Rules.Any(x => x.Name == r.Name && x.AccountId == byKey[f.ServerKey].Id)))
                    {
                        r.AccountId = byKey[f.ServerKey].Id;
                        s.Rules.Add(r);
                        n++;
                    }
                }
                notes.Add($"{n} filter(s).");
            }
            if (tbContacts.IsChecked == true)
            {
                var contacts = await Task.Run(() => Import.ThunderbirdContacts(tbProfile));
                foreach (var c in contacts) Store.SaveContact(c);
                notes.Add($"{contacts.Count} contact(s).");
            }
            if (tbCalendar.IsChecked == true)
            {
                var events = await Task.Run(() => Import.ThunderbirdCalendar(tbProfile));
                foreach (var ev in events) Store.SaveEvent(ev);
                notes.Add($"{events.Count} event(s).");
            }
            if (tbTraining.IsChecked == true && await Task.Run(() => Import.ThunderbirdTraining(tbProfile))) notes.Add("Spam training merged.");
        }
        s.Save();
        foreach (var a in added.Where(a => a.Kind != "local" && a.Secret is null))
        {
            var pw = Dialogs.Input(this, "Password", $"Password for {a.Title} ({a.User} on {a.InHost}). Gmail, Outlook.com, iCloud and Yahoo need an app password.", password: true);
            if (string.IsNullOrEmpty(pw)) continue;
            a.Password = pw;
            s.Save();
            Mailer.Restart(a);
        }
        status.Text = string.Join(" ", notes) + " Mail is downloading now.";
        Store.Touch(0);
        DialogResult = true;
    }

    async Task ImportFiles()
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = "Mail files|*.eml;*.mbox;*.mbx;*.*" };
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
        status.Text = $"{n:N0} message(s) imported into Local Folders.";
        DialogResult = true;
    }
}
