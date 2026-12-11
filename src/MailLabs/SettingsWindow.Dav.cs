using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A calendar account in the settings list: its name and, under it, how its sync is going (or its server).</summary>
public sealed record DavRow(DavAccount A, string Line, bool Error)
{
    public string Title => A.Title;
}

/// <summary>A calendar or address book of a calendar account, as its settings row shows it.</summary>
public sealed record CollectionRow(DavCollection C)
{
    public bool IsCalendar => C.Kind == "calendar";
    public Brush? Brush => ColorBrush.Of(C.Color);
    public string Synced => C.Synced is { } t ? T("Last synced {0}", t.ToString("g", CultureInfo.CurrentCulture)) : T("Not synced yet");
}

/// <summary>Settings › Accounts › Calendar &amp; Contacts: CalDAV / CardDAV accounts, their calendars and address books.</summary>
public partial class SettingsWindow
{
    DavAccount? dav;
    bool davNew, loadingDav;
    string? davTested;   // a new account tested but not added yet: its calendars leave again if it never is

    void InitDav()
    {
        DavProvider.ItemsSource = DavPresets.All.Select(p => new Choice(p.Name, p)).Append(new Choice(T("Other (CalDAV / CardDAV server)"), "other")).ToList();
        DavSync.Status += DavStatusChanged;
        Closed += (_, _) => { DavSync.Status -= DavStatusChanged; ForgetTested(); };
        ListDav();
    }

    void DavStatusChanged(string id, string text, bool error) => Dispatcher.BeginInvoke(() =>
    {
        ListDav();
        if (dav?.Id == id && !davNew) ShowCollections();
    });

    static string Host(DavAccount a) => Uri.TryCreate(a.Url.Contains("://") ? a.Url : "https://" + a.Url, UriKind.Absolute, out var u) && a.Url.Length > 0 ? u.Host : a.User;

    void ListDav()
    {
        var keep = (DavList.SelectedItem as DavRow)?.A;
        var rows = s.DavAccounts.Select(a => DavSync.StatusOf(a.Id) is var (text, error) && text.Length > 0 ? new DavRow(a, text, error) : new DavRow(a, Host(a), false)).ToList();
        DavList.SelectionChanged -= DavList_SelectionChanged;
        DavList.ItemsSource = rows;
        DavList.SelectedItem = rows.FirstOrDefault(r => r.A == keep);
        DavList.SelectionChanged += DavList_SelectionChanged;
    }

    void DavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DavList.SelectedItem is DavRow r) EditDav(r.A, false);
    }

    void AddDav_Click(object sender, RoutedEventArgs e)
    {
        DavList.SelectedItem = null;
        EditDav(new DavAccount(), true);
        DavUser.Focus();
    }

    string? davGoogleToken;   // Google's refresh token after Sign in with Google, for the account being edited

    async void DavGoogle_Click(object sender, RoutedEventArgs e)
    {
        var email = DavUser.Text.Trim();
        if (!email.Contains('@')) { DavSay(T("Write the email address first."), true); DavUser.Focus(); return; }
        DavGoogle.IsEnabled = false;
        DavSay(T("Your browser has opened: sign in to Google there."));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            davGoogleToken = await GoogleAuth.SignIn(email, url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }), cts.Token, GoogleAuth.DavScope);
            DavSay(T("Signed in with Google."));
            Activate();
        }
        catch (MailKit.Security.AuthenticationException ex) { DavSay(ex.Message, true); }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception) { DavSay(T("Google didn't sign you in: {0}", ex.Message), true); }
        DavGoogle.IsEnabled = true;
    }

    void AddFeed_Click(object sender, RoutedEventArgs e)
    {
        DavList.SelectedItem = null;
        EditDav(new DavAccount { Feed = true }, true);
        DavUrl.Focus();
    }

    void EditDav(DavAccount a, bool fresh)
    {
        ForgetTested();
        dav = a;
        davNew = fresh;
        DavEmpty.Visibility = Visibility.Collapsed;
        DavForm.Visibility = Visibility.Visible;
        loadingDav = true;
        davGoogleToken = a.Google ? a.Password : null;
        DavUser.Text = a.User; DavName.Text = a.Name; DavPassword.Password = a.Password ?? ""; DavUrl.Text = a.Url; DavCardUrl.Text = a.CardUrl;
        var preset = DavPresets.All.FirstOrDefault(p => p.CalDav.Length > 0 && a.Url == p.CalDavFor(a.User));
        DavProvider.SelectedIndex = preset is null ? DavProvider.Items.Count - 1 : DavPresets.All.ToList().IndexOf(preset);
        loadingDav = false;
        DavSave.Content = fresh ? T("Add") : T("Save");
        DavSyncNow.Visibility = fresh ? Visibility.Collapsed : Visibility.Visible;
        DavSay("");
        ShowProvider();
        ShowCollections();
    }

    void DavSay(string text, bool error = false)
    {
        DavStatus.Text = text;
        DavStatus.SetResourceReference(ForegroundProperty, error ? "Danger" : "Text2");
    }

    DavPreset? Preset => (DavProvider.SelectedItem as Choice)?.Value as DavPreset;

    void DavProvider_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!loadingDav) ShowProvider(); }

    /// <summary>The provider's note; the server fields only where there is no fixed server; Google can't be added yet.</summary>
    void ShowProvider()
    {
        var p = Preset;
        bool feed = dav?.Feed == true;   // a subscription: only its address
        DavAccountFields.Visibility = DavBooksBox.Visibility = feed ? Visibility.Collapsed : Visibility.Visible;
        DavUrlLabel.Text = feed ? T("Calendar address (webcal:// or .ics)") : T("Server");
        bool google = p?.Name == "Google";
        DavPasswordFields.Visibility = google ? Visibility.Collapsed : Visibility.Visible;
        DavGoogle.Visibility = google ? Visibility.Visible : Visibility.Collapsed;
        if (feed) { DavServerFields.Visibility = Visibility.Visible; DavCardFields.Visibility = Visibility.Collapsed; DavSave.IsEnabled = DavTest.IsEnabled = true; return; }
        bool other = DavProvider.SelectedItem is Choice { Value: "other" };
        DavNote.Text = p?.Note ?? T("Enter the server's address. With only an email address, Mail Labs looks for the server at its domain.");
        DavNote.SetResourceReference(ForegroundProperty, p is { Supported: false } ? "Amber" : "Text2");
        DavServerFields.Visibility = other || p is { CalDav.Length: 0 } ? Visibility.Visible : Visibility.Collapsed;
        DavCardFields.Visibility = other ? Visibility.Visible : Visibility.Collapsed;
        DavSave.IsEnabled = DavTest.IsEnabled = p is not { Supported: false };
    }

    /// <summary>A new account's address picks its provider (iCloud for @icloud.com…) while none was chosen by hand.</summary>
    void DavUser_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loadingDav || !davNew || DavProvider.SelectedItem is not Choice { Value: "other" } || DavPresets.ForAddress(DavUser.Text.Trim()) is not { } p) return;
        DavProvider.SelectedIndex = DavPresets.All.ToList().IndexOf(p);
    }

    DavAccount? ReadDav()
    {
        if (dav is null) return null;
        if (dav.Feed)
        {
            if (DavSync.FeedUrl(DavUrl.Text) is not { } feed) { DavSay(T("That doesn't look like a calendar address."), true); DavUrl.Focus(); return null; }
            return new DavAccount { Id = dav.Id, Feed = true, Url = DavUrl.Text.Trim(), Name = dav.Name.Length > 0 ? dav.Name : feed.Host };
        }
        var user = DavUser.Text.Trim();
        if (user.Length == 0) { DavSay(T("Write your email or user name."), true); DavUser.Focus(); return null; }
        var p = Preset;
        bool google = p?.Name == "Google";
        if (google && davGoogleToken is null) { DavSay(T("Sign in with Google first."), true); return null; }
        if (!google && DavPassword.Password.Length == 0) { DavSay(T("Password needed"), true); DavPassword.Focus(); return null; }
        string url, card = "";
        if (p is { CalDav.Length: > 0 }) { url = p.CalDavFor(user); card = p.CardDavFor(user); }
        else
        {
            url = DavUrl.Text.Trim();
            if (url.Length == 0 && user.Contains('@')) url = user;   // the server is looked for at the address' domain
            if (url.Length == 0) { DavSay(T("Write the server's address."), true); DavUrl.Focus(); return null; }
            if (p is null) card = DavCardUrl.Text.Trim();
        }
        var a = new DavAccount { Id = dav.Id, Name = DavName.Text.Trim(), User = user, Url = url, CardUrl = card, Google = google };
        a.Password = google ? davGoogleToken : DavPassword.Password;   // after User: the secret is kept under it
        return a;
    }

    /// <summary>Signs in and lists what was found. Off the window's thread: it is the network.</summary>
    async Task<bool> TestDav(DavAccount a)
    {
        DavSave.IsEnabled = DavTest.IsEnabled = false;
        DavSay(T("Connecting…"));
        var error = await Task.Run(() => DavSync.Test(a));
        DavSave.IsEnabled = DavTest.IsEnabled = true;
        if (dav?.Id != a.Id) return false;   // another account was opened meanwhile
        if (davNew) davTested = a.Id;
        DavSay(error ?? N(DavSync.Collections(a.Id).Count, "Found {0} calendar or address book.", "Found {0} calendars and address books."), error is not null);
        ShowCollections();
        return error is null;
    }

    async void DavTest_Click(object sender, RoutedEventArgs e)
    {
        if (ReadDav() is { } a) await TestDav(a);
    }

    async void DavSave_Click(object sender, RoutedEventArgs e)
    {
        if (ReadDav() is not { } a) return;
        if (davNew)
        {
            if (!await TestDav(a)) return;
            s.DavAccounts.Add(a);
            davTested = null;
        }
        else
        {
            int i = s.DavAccounts.FindIndex(x => x.Id == a.Id);
            if (i >= 0) s.DavAccounts[i] = a; else s.DavAccounts.Add(a);
        }
        s.Save();
        DavSync.SyncNow();
        dav = a;
        davNew = false;
        DavSave.Content = T("Save");
        DavSyncNow.Visibility = Visibility.Visible;
        ListDav();
        DavList.SelectionChanged -= DavList_SelectionChanged;
        DavList.SelectedItem = DavList.Items.Cast<DavRow>().FirstOrDefault(r => r.A == a);
        DavList.SelectionChanged += DavList_SelectionChanged;
        DavSay(T("Saved."));
    }

    void DavSyncNow_Click(object sender, RoutedEventArgs e)
    {
        DavSync.SyncNow();
        DavSay(T("Syncing…"));
    }

    void RemoveDav_Click(object sender, RoutedEventArgs e)
    {
        if (DavList.SelectedItem is not DavRow r) return;
        if (!Dialogs.Confirm(this, T("Remove this account? Its calendars and contacts will leave this computer. They stay on the server."), T("Remove"), danger: true)) return;
        s.DavAccounts.Remove(r.A);
        s.Save();
        DavSync.Forget(r.A.Id);
        dav = null;
        DavForm.Visibility = Visibility.Collapsed;
        DavEmpty.Visibility = Visibility.Visible;
        ListDav();
    }

    /// <summary>A tested account that was never added takes its calendars with it.</summary>
    void ForgetTested()
    {
        if (davTested is { } id && !s.DavAccounts.Any(a => a.Id == id)) DavSync.Forget(id);
        davTested = null;
    }

    void ShowCollections()
    {
        var all = dav is null ? [] : DavSync.Collections(dav.Id);
        var calendars = all.Where(c => c.Kind == "calendar").Select(c => new CollectionRow(c)).ToList();
        var books = all.Where(c => c.Kind == "contacts").Select(c => new CollectionRow(c)).ToList();
        DavCalendars.ItemsSource = calendars;
        DavBooks.ItemsSource = books;
        DavCalendarsBox.Visibility = calendars.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DavBooksBox.Visibility = books.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Collection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: CollectionRow r } box) return;
        bool on = box.IsChecked == true;
        if (!on && !Dialogs.Confirm(this, r.IsCalendar
                ? T("Turn off {0}? Its events will leave this computer. They stay on the server.", r.C.Name)
                : T("Turn off {0}? Its contacts will leave this computer. They stay on the server.", r.C.Name), T("Turn off")))
        {
            box.IsChecked = true;
            return;
        }
        DavSync.SetEnabled(r.C.Id, on);
        ShowCollections();
    }

    /// <summary>The colours a calendar can be drawn in here, as a menu under its dot (the same ones colour rules use).</summary>
    void CollectionColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CollectionRow r } b) return;
        var menu = b.ContextMenu;
        menu.Items.Clear();
        foreach (var (hex, name) in Swatches)
        {
            var item = new MenuItem
            {
                Header = T(name), IsCheckable = true, IsChecked = hex.Equals(r.C.Color, StringComparison.OrdinalIgnoreCase),
                Icon = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = ColorBrush.Of(hex) },
            };
            item.Click += (_, _) => { DavSync.SetColor(r.C.Id, hex); ShowCollections(); };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = b;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
