using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A word next to a key's name (Yours, Can sign, Expired…); Warn ones are red.</summary>
public sealed record Badge(string Text, bool Warn = false);

/// <summary>A key in the Encryption list: name and badges, the fingerprint, its dates.</summary>
public sealed record KeyRow(PgpKey K)
{
    public string Name => K.Name.Length > 0 ? K.Name : K.FingerprintShown;
    public List<Badge> Badges { get; } =
    [
        .. new (bool On, Badge B)[]
        {
            (K.IsOwn, new(T("Yours"))), (K.CanEncrypt, new(T("Can encrypt"))), (K.CanSign, new(T("Can sign"))),
            (K.Expired, new(T("Expired"), true)), (K.Revoked, new(T("Revoked"), true)), (K.FromAutocrypt, new(T("From Autocrypt"))),
        }.Where(x => x.On).Select(x => x.B),
    ];
    public string Dates => T("Created {0}", K.Created.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)) + "  ·  " +
        (K.Expires is not { } e ? T("Doesn't expire") : K.Expired ? T("Expired {0}", e.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)) : T("Expires {0}", e.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)));
    /// <summary>For file names: the person's name, else the address.</summary>
    public string Who => MailboxAddress.TryParse(K.Name, out var m) && m is not null ? (m.Name is { Length: > 0 } n ? n : m.Address) : K.Name;
}

/// <summary>Settings › Accounts › Encryption: OpenPGP keys, their backups, Autocrypt per account.</summary>
public partial class SettingsWindow
{
    void AccountTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == AccountTabs && AccountTabs.SelectedItem == EncryptionTab) LoadKeys();
    }

    /// <summary>The key ring is read off the window's thread; your keys come first. A key never backed up gets the note.</summary>
    async void LoadKeys(string? select = null)
    {
        var (keys, unsaved) = await Task.Run(() =>
        {
            var all = Pgp.Shared.Keys();
            return (all, all.Any(k => k.IsOwn && Store.Get(BackupKey(k)) is null));
        });
        select ??= (KeyList.SelectedItem as KeyRow)?.K.Fingerprint;
        var rows = keys.Select(k => new KeyRow(k)).ToList();
        KeyList.ItemsSource = rows;
        KeyList.SelectedItem = rows.FirstOrDefault(r => r.K.Fingerprint == select) ?? rows.FirstOrDefault();
        NoKeys.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupNote.Visibility = unsaved ? Visibility.Visible : Visibility.Collapsed;
        var senders = s.Accounts.Where(a => a.Kind != "local").ToList();
        AutocryptList.ItemsSource = senders;
        AutocryptBox.Visibility = senders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BuildSmime(senders);
        KeyList_SelectionChanged(KeyList, null);
    }

    /// <summary>Per sending account: its S/MIME certificate (import or remove) and whether Sign / Encrypt use it.</summary>
    void BuildSmime(List<Account> senders)
    {
        SmimeList.Children.Clear();
        foreach (var a in senders)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            bool has = Smime.HasOwn(a);
            var button = new Button { Content = has ? T("Remove certificate") : T("Import certificate…"), Style = (Style)FindResource("Pill"), Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(button, Dock.Right);
            var use = new CheckBox { Content = T("Use S/MIME for {0}", a.Title), IsChecked = a.UseSmime, IsEnabled = has, VerticalAlignment = VerticalAlignment.Center };
            use.Click += (_, _) => { a.UseSmime = use.IsChecked == true; s.Save(); };
            button.Click += (_, _) =>
            {
                if (has) Smime.Remove(a);
                else
                {
                    var d = new OpenFileDialog { Title = T("Import certificate…"), Filter = T("Certificates") + "|*.p12;*.pfx|" + T("All files") + "|*.*" };
                    if (d.ShowDialog(this) != true || Dialogs.Input(this, T("Import certificate…"), T("Password of the certificate"), password: true) is not { } pass) return;
                    if (Smime.Import(a, File.ReadAllBytes(d.FileName), pass) is null) { Dialogs.Tell(this, T("That certificate couldn't be opened: a wrong password, or no private key in it.")); return; }
                    a.UseSmime = true;
                }
                s.Save();
                BuildSmime(senders);
            };
            row.Children.Add(button);
            row.Children.Add(use);
            SmimeList.Children.Add(row);
        }
    }

    /// <summary>The UI's own note that a secret key was saved to a file (the core doesn't track it).</summary>
    static string BackupKey(PgpKey k) => "pgp.backup." + k.Fingerprint;

    PgpKey? SelectedKey => (KeyList.SelectedItem as KeyRow)?.K;

    void KeyList_SelectionChanged(object sender, SelectionChangedEventArgs? e)
    {
        var k = SelectedKey;
        ExportKeyButton.IsEnabled = DeleteKeyButton.IsEnabled = k is not null;
        BackupKeyButton.Visibility = k is { IsOwn: true } ? Visibility.Visible : Visibility.Collapsed;
    }

    async void NewKey_Click(object sender, RoutedEventArgs e)
    {
        var ids = s.Accounts.SelectMany(a => a.Identities).Where(i => i.Email.Contains('@')).ToList();
        if (ids.Count == 0) { Dialogs.Tell(this, T("Add an account first.")); return; }
        if (Dialogs.NewKey(this, ids) is not { } n) return;
        KeyStatus.Text = T("Making the key…");
        var key = await Pgp.Shared.Generate(n.Who.Name, n.Who.Email, n.Passphrase, n.Expires);   // on a worker thread inside
        KeyStatus.Text = T("Key made for {0}.", n.Who.Email);
        LoadKeys(key.Fingerprint);
    }

    async void ImportKey_Click(object sender, RoutedEventArgs e)
    {
        bool secret = (sender as FrameworkElement)?.Tag as string == "secret";
        var d = new OpenFileDialog { Title = secret ? T("Import secret key…") : T("Import…"), Filter = T("OpenPGP keys") + "|*.asc;*.gpg;*.pgp;*.key|" + T("All files") + "|*.*" };
        if (d.ShowDialog(this) != true) return;
        var path = d.FileName;
        PgpImport r;
        try { r = await Task.Run(() => Pgp.Shared.Import(File.ReadAllBytes(path))); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Dialogs.Tell(this, x.Message); return; }
        var text = r.Keys.Count == 0 ? "" : T("Imported: {0}", string.Join(", ", r.Keys.Select(k => new KeyRow(k).Name)));
        if (r.Keys.Any(k => k.IsOwn)) text += " " + T("Use the passphrase you set when you exported it.");
        if (r.Problem.Length > 0) text = (text + "\n\n" + r.Problem).Trim();
        Dialogs.Tell(this, text);
        LoadKeys(r.Keys.FirstOrDefault()?.Fingerprint);
    }

    async void ExportKey_Click(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is not KeyRow row) return;
        var d = new SaveFileDialog { FileName = Files.Safe(row.Who) + ".asc", Filter = T("OpenPGP keys") + "|*.asc" };
        if (d.ShowDialog(this) != true) return;
        var text = await Task.Run(() => Pgp.Shared.ExportPublic(row.K.Fingerprint));
        await File.WriteAllTextAsync(d.FileName, text);
        KeyStatus.Text = T("Saved.");
    }

    async void BackupKey_Click(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is KeyRow row) await Backup(row);
    }

    /// <summary>The secret key, still under its passphrase, to a file: after saying what that file is.</summary>
    async Task Backup(KeyRow row)
    {
        if (!Dialogs.Confirm(this, T("This file is your secret key. Anyone who has it and your passphrase can read your encrypted mail. Keep it somewhere safe. Without it, or if you forget the passphrase, mail encrypted to you can't be read."),
                T("Continue"))) return;
        var d = new SaveFileDialog { FileName = Files.Safe(row.Who) + "-secret.asc", Filter = T("OpenPGP keys") + "|*.asc" };
        if (d.ShowDialog(this) != true) return;
        var text = await Task.Run(() => Pgp.Shared.ExportSecret(row.K.Fingerprint));
        await File.WriteAllTextAsync(d.FileName, text);
        Store.Set(BackupKey(row.K), "1");
        KeyStatus.Text = T("Saved.");
        LoadKeys();
    }

    async void DeleteKey_Click(object sender, RoutedEventArgs e)
    {
        if (KeyList.SelectedItem is not KeyRow row) return;
        if (row.K.IsOwn)
        {
            var answer = Dialogs.Ask(this, T("Delete your own key {0}? Mail encrypted to it can't be read any more, and this can't be undone.", row.Name),
                [T("Delete"), T("Back up first"), T("Cancel")], danger: true);
            if (answer == 1) { await Backup(row); return; }
            if (answer != 0) return;
        }
        else if (!Dialogs.Confirm(this, T("Delete the key of {0}? This can't be undone.", row.Name), T("Delete"), danger: true)) return;
        await Task.Run(() => Pgp.Shared.Delete(row.K.Fingerprint));
        KeyStatus.Text = "";
        LoadKeys();
    }

    void ForgetPassphrases_Click(object sender, RoutedEventArgs e)
    {
        Pgp.Shared.Forget();
        KeyStatus.Text = T("Passphrases forgotten.");
    }

    void CopyFingerprint_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not KeyRow row) return;
        try { Clipboard.SetText(row.K.Fingerprint); KeyStatus.Text = T("Fingerprint copied."); }
        catch (System.Runtime.InteropServices.ExternalException) { }   // another app holds the clipboard
    }
}
