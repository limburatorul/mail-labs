using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

public sealed record Choice(string Text, object Value)
{
    /// <summary>What a screen reader says for it in a list.</summary>
    public override string ToString() => Text;
}

public partial class SettingsWindow : Window
{
    readonly Settings s;
    Account? account;
    bool isNew;
    List<Identity> aliases = [];   // the account's other addresses, edited here until it is saved
    Rule? rule;
    bool loadingRule;

    public List<Choice> Fields { get; } =
    [
        new(T("From"), Field.From), new(T("To"), Field.To), new(T("Cc"), Field.Cc), new(T("To or Cc"), Field.AnyRecipient), new(T("Subject"), Field.Subject),
        new(T("Body"), Field.Body), new(T("Anywhere"), Field.AnyText), new(T("Has attachments"), Field.HasAttachment), new(T("Size (KB)"), Field.Size),
    ];
    public List<Choice> Ops { get; } =
    [
        new(T("contains"), Op.Contains), new(T("doesn't contain"), Op.NotContains), new(T("is"), Op.Is), new(T("isn't"), Op.IsNot), new(T("begins with"), Op.StartsWith),
        new(T("ends with"), Op.EndsWith), new(T("matches (regex)"), Op.Regex), new(T("is greater than"), Op.GreaterThan), new(T("is less than"), Op.LessThan),
    ];
    public List<Choice> Acts { get; } =
    [
        new(T("Move to"), Act.Move), new(T("Copy to"), Act.Copy), new(T("Mark as read"), Act.MarkRead), new(T("Star"), Act.Flag), new(T("Tag"), Act.Tag),
        new(T("Mark as spam"), Act.Spam), new(T("Delete"), Act.Delete), new(T("Stop other filters"), Act.Stop),
    ];
    public List<Choice> FolderChoices { get; } = [];
    /// <summary>Cron Labs' jobs by name; the action keeps the job's id (a name typed by hand is kept as typed).</summary>
    public List<Choice> JobChoices { get; } = [.. Family.CronJobs().Select(j => new Choice(j.Name, j.Id))];
    public List<Choice> TagChoices { get; } = [.. Tags.Standard.Select(t => new Choice(T(t.Name), t.Key))];
    /// <summary>Where Archive puts mail: Archive itself, a folder per year, or per year and month.</summary>
    static Choice[] ArchiveChoices() => [new(T("The Archive folder"), 0), new(T("A folder per year"), 1), new(T("A folder per month"), 2)];

    /// <summary>Colour rules look at list rows, which also know their tags, unread and starred.</summary>
    public List<Choice> ColorFields { get; }

    public SettingsWindow(Settings settings, Rule? newRule = null, string? tab = null)
    {
        s = settings;
        foreach (var f in Store.Folders().OrderBy(f => f.Account).ThenBy(f => f.Path))
            if (s.Accounts.FirstOrDefault(a => a.Id == f.Account) is { } a) FolderChoices.Add(new Choice($"{a.Title} › {f.Path}", $"{a.Id}|{f.Path}"));
        ColorFields = [.. Fields, new(T("Tag"), Field.Tags), new(T("Unread"), Field.Unread), new(T("Starred"), Field.Flagged)];
        if (Family.OfferJobs(s)) Acts.Add(new(T("Start a Cron Labs job"), Act.CronJob));   // only with Cron Labs installed
        InitializeComponent();
        InitTools();
        InitDav();
        InitSignatures();
        foreach (var box in new[] { AInSec, AOutSec }) box.ItemsSource = new[] { new Choice("SSL/TLS", Sec.Ssl), new Choice("STARTTLS", Sec.StartTls), new Choice(T("None"), Sec.None) };
        AInSec.DisplayMemberPath = AOutSec.DisplayMemberPath = "Text";
        AInSec.SelectedValuePath = AOutSec.SelectedValuePath = "Value";
        AccountList.ItemsSource = s.Accounts;
        RAccount.ItemsSource = new List<object> { new Account { Name = T("Every account"), Id = "" } }.Concat(s.Accounts).ToList();
        RuleList.ItemsSource = s.Rules;
        SpamOn.IsChecked = s.SpamFilter;
        DeepLKeyBox.Password = s.DeepLKey ?? "";
        Threshold.Value = s.SpamThreshold;
        var (good, bad) = Spam.Trained;
        Trained.Text = T("Trained on {0:N0} good and {1:N0} spam messages.", good, bad) + (good == 0 || bad == 0 ? " " + T("It starts deciding once it has seen some of each.") : "");
        TrustedList.ItemsSource = s.TrustedSenders.ToList();
        CloseToTray.IsChecked = s.CloseToTray;
        SyncMinutes.Text = s.SyncMinutes.ToString();
        DataPath.Text = Settings.Folder + "\n" + T("Mail stored on this computer: {0}", Files.Size(Store.DiskSize()));
        VersionText.Text = T("Mail Labs {0}. New versions come from github.com/limburatorul/mail-labs and are checked every hour.", Updater.Current);
        ShowWaiting();
        BuildThemePicker();
        foreach (var (hex, name) in FolderLabel.Colors)
        {
            var b = new RadioButton { Style = (Style)FindResource("Swatch"), Background = ColorBrush.Of(hex), GroupName = "Label", ToolTip = T(name), IsChecked = hex == FolderLabel.Of(s) };
            System.Windows.Automation.AutomationProperties.SetName(b, T(name));
            b.Checked += (_, _) => { s.FolderLabelColor = hex; s.Save(); Theme.Apply(s.Theme); };
            LabelPicker.Children.Add(b);
        }
        // Every colour as it looks on a light card and on a dark one, in the picker's order.
        foreach (var p in Palette.All.Where(p => p.Key is "light" or "dark"))
        {
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
            foreach (var (hex, name) in FolderLabel.Colors)
                grid.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(5), Background = ColorBrush.Of(hex), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = T(name), FontSize = 11, Foreground = ColorBrush.Of(FolderLabel.Ink) },
                });
            var card = new Border { Child = grid, Background = ColorBrush.Of(p.Card), CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Margin = new Thickness(12, 0, 0, 0), BorderThickness = new Thickness(1), ToolTip = p.Name };
            card.SetResourceReference(Border.BorderBrushProperty, "Hairline");
            LabelSamples.Children.Add(card);
        }
        var start = s.CustomTheme ?? Theme.Current;
        CustomAccent.Text = start.Accent; CustomGround.Text = start.Ground; CustomCard.Text = start.Card; CustomDark.IsChecked = start.Dark;
        InboxCategories.IsChecked = s.InboxCategories;
        McpEnabled.IsChecked = s.McpEnabled;
        McpSendUnasked.IsChecked = s.McpSendUnasked;
        LanguageBox.ItemsSource = Strings.Available.Select(l => new Choice(l.Name, l.Code)).Prepend(new Choice(T("Same as Windows"), "auto")).ToList();
        LanguageBox.SelectedValue = Strings.Setting;
        UndoSeconds.ItemsSource = new[] { new Choice(T("Off"), 0), new Choice(N(5, "{0} second", "{0} seconds"), 5), new Choice(N(10, "{0} second", "{0} seconds"), 10), new Choice(N(20, "{0} second", "{0} seconds"), 20), new Choice(N(30, "{0} second", "{0} seconds"), 30) };
        UndoSeconds.SelectedValue = s.UndoSeconds;
        MarkReadBox.ItemsSource = new[] { new Choice(T("When opened"), MarkReadWhen.Opened), new Choice(T("After 3 seconds"), MarkReadWhen.AfterDelay), new Choice(T("Never (mark by hand)"), MarkReadWhen.Never) };
        MarkReadBox.SelectedValue = s.MarkRead;
        TrashDaysBox.ItemsSource = new[] { new Choice(T("Only by hand"), 0), new Choice(N(7, "After {0} day in Trash", "After {0} days in Trash"), 7), new Choice(N(30, "After {0} day in Trash", "After {0} days in Trash"), 30), new Choice(N(90, "After {0} day in Trash", "After {0} days in Trash"), 90) };
        TrashDaysBox.SelectedValue = s.TrashDays;
        ArchiveByBox.ItemsSource = ArchiveChoices();
        ArchiveByBox.SelectedValue = s.ArchiveBy;
        DensityBox.ItemsSource = new[] { new Choice(T("Compact: sender and subject"), Density.Compact), new Choice(T("Normal: with a preview line"), Density.Normal), new Choice(T("Spacious: two preview lines"), Density.Spacious) };
        DensityBox.SelectedValue = s.ListDensity;
        AvatarsBox.IsChecked = s.ShowAvatars;
        foreach (var c in ViewsPanel.Children.OfType<CheckBox>()) c.IsChecked = !s.HiddenViews.Contains((string)c.Tag);
        ShowGroups();
        foreach (var c in QuickActionsPanel.Children.OfType<CheckBox>()) c.IsChecked = !s.HiddenQuickActions.Contains((string)c.Tag);
        ShowPin();
        GlassPanel.Visibility = Theme.Mica ? Visibility.Visible : Visibility.Collapsed;   // Windows 10 has no backdrop
        BackdropBox.ItemsSource = new[] { new Choice(T("Blur"), 3), new Choice(T("Tint"), 2), new Choice(T("Solid"), 1) };
        BackdropBox.SelectedValue = Math.Clamp(s.Backdrop, 1, 3);
        TransparencySlider.Value = s.Transparency;
        BrightnessSlider.Value = s.GlassBrightness;
        glassReady = true;
        ShowGlass();
        BimiBox.IsChecked = s.BimiLogos;
        SiteIconsBox.IsChecked = s.SiteIcons;
        AnimationsBox.IsChecked = s.Animations;
        foreach (var (box, value) in new[] { (FolderZoomBox, s.FolderZoom), (ListZoomBox, s.ListZoom), (ReaderZoomBox, s.ReaderZoom) })
        {
            box.ItemsSource = Settings.Zooms.Select(z => new Choice(z.ToString(System.Globalization.CultureInfo.CurrentCulture) + " %", z)).ToList();
            box.SelectedValue = value;
        }
        if (UndoSeconds.SelectedIndex < 0) UndoSeconds.SelectedIndex = 2;
        QuickTextList.ItemsSource = s.Templates;
        if (tab is not null)   // a tab, or a tab one level down (Signatures under Accounts, Quick steps under Filters)
            foreach (TabItem top in Tabs.Items)
            {
                if ((string)top.Header == T(tab)) { Tabs.SelectedItem = top; break; }
                if (top.Content is TabControl inner && inner.Items.Cast<TabItem>().FirstOrDefault(t => (string)t.Header == T(tab)) is { } sub)
                { Tabs.SelectedItem = top; inner.SelectedItem = sub; break; }
            }
        if (s.Accounts.Count > 0) AccountList.SelectedIndex = 0;
        if (newRule is not null)
        {
            s.Rules.Add(newRule);
            RuleList.Items.Refresh();
            Tabs.SelectedIndex = 1;
            RuleList.SelectedItem = newRule;
        }
    }

    // ---------- accounts ----------

    void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AccountList.SelectedItem is Account a) Edit(a, false);
    }

    void Edit(Account a, bool fresh)
    {
        account = a;
        isNew = fresh;
        AccountForm.IsEnabled = true;
        AEmail.Text = a.Email; ADisplay.Text = a.DisplayName; AName.Text = a.Name; APassword.Password = a.Password ?? "";
        googleToken = a.Auth == "google" ? a.Password : null;
        microsoftToken = a.Auth == "microsoft" ? a.Password : null;
        AKind.SelectedIndex = a.Kind switch { "pop3" => 1, "local" => 2, _ => 0 };
        AInHost.Text = a.InHost; AInPort.Text = a.InPort.ToString(); AInSec.SelectedValue = a.InSec; AUser.Text = a.User;
        AOutHost.Text = a.OutHost; AOutPort.Text = a.OutPort.ToString(); AOutSec.SelectedValue = a.OutSec; AOutUser.Text = a.OutUser;
        ALeave.IsChecked = a.LeaveOnServer;
        AEvery.Text = a.SyncMinutes > 0 ? a.SyncMinutes.ToString() : "";
        SetPicker(ASigNew, a.SignatureNew); SetPicker(ASigReply, a.SignatureReply);
        AAutoCc.Text = a.AutoCc; AAutoBcc.Text = a.AutoBcc;
        aliases = [.. a.Aliases.Select(x => new Identity { Name = x.Name, Email = x.Email, ReplyTo = x.ReplyTo, Signature = x.Signature, SignatureNew = x.SignatureNew, SignatureReply = x.SignatureReply })];
        ShowIdentities();
        AccountStatus.Text = DetectStatus.Text = "";
    }

    // ---------- identities: the account's other From addresses ----------

    void ShowIdentities()
    {
        IdentityList.ItemsSource = aliases.ToList();
        NoteServer();
    }

    /// <summary>Under the identities: the server has to accept them as From.</summary>
    void NoteServer()
    {
        var shown = aliases.Select(x => x.Email.Trim()).Where(x => x.Contains('@')).ToList();
        IdentityServerNote.Text = shown.Count == 0 ? "" : T("Your mail server must allow sending from {0}.", string.Join(", ", shown));
        IdentityServerNote.Visibility = shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Sending without the approval dialog: the user says yes to it once, here, as it is ticked.</summary>
    void McpSendUnasked_Click(object sender, RoutedEventArgs e)
    {
        if (McpSendUnasked.IsChecked == true && !Dialogs.Confirm(this, T("AI clients will send mail in your name without showing it to you first. Only allow this for AI clients you trust. Allow it?"), T("Allow"), danger: true)) McpSendUnasked.IsChecked = false;
    }

    void AddIdentity_Click(object sender, RoutedEventArgs e)
    {
        aliases.Add(new Identity { Name = ADisplay.Text.Trim(), SignatureNew = ASigNew.SelectedValue as string ?? "", SignatureReply = ASigReply.SelectedValue as string ?? "" });   // starts with the account's signatures
        ShowIdentities();
    }

    void RemoveIdentity_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is Identity x) aliases.Remove(x);
        ShowIdentities();
    }

    void IdentityEmail_LostFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => NoteServer();

    void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        AccountList.SelectedItem = null;
        Edit(new Account(), true);
        AEmail.Focus();
    }

    void AKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var kind = (AKind.SelectedItem as ComboBoxItem)?.Tag as string;
        ALeave.Visibility = kind == "pop3" ? Visibility.Visible : Visibility.Collapsed;
        ServerFields.Visibility = kind == "local" ? Visibility.Collapsed : Visibility.Visible;
        SaveNoCheck.Visibility = IdentityBox.Visibility = ServerFields.Visibility;   // local folders send nothing
        SaveAccountButton.Content = kind == "local" ? T("Save") : T("Check and save");
        if (kind == "pop3" && AInPort.Text is "993" or "143") AInPort.Text = "995";
        if (kind == "imap" && AInPort.Text is "995" or "110") AInPort.Text = "993";
    }

    async void Detect_Click(object sender, RoutedEventArgs e)
    {
        var email = AEmail.Text.Trim();
        if (!email.Contains('@')) { DetectStatus.Text = T("Write the email address first."); return; }
        DetectStatus.Text = T("Looking…");
        var found = await Autoconfig.Find(email, CancellationToken.None);
        AKind.SelectedIndex = found.Kind == "pop3" ? 1 : 0;
        AInHost.Text = found.InHost; AInPort.Text = found.InPort.ToString(); AInSec.SelectedValue = found.InSec; AUser.Text = found.User;
        AOutHost.Text = found.OutHost; AOutPort.Text = found.OutPort.ToString(); AOutSec.SelectedValue = found.OutSec; AOutUser.Text = found.OutUser;
        if (AName.Text.Length == 0) AName.Text = email;
        DetectStatus.Text = T("Settings found.");
    }

    // After Sign in with Google the password box holds Google's refresh token; the account is a Google one while it is still there.
    string? googleToken;

    void GoogleOffer(object sender, TextChangedEventArgs e)
    {
        AGoogle.Visibility = GoogleAuth.Offered(AEmail.Text, AInHost.Text) ? Visibility.Visible : Visibility.Collapsed;
        AMicrosoft.Visibility = GoogleAuth.MicrosoftOffered(AEmail.Text, AInHost.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    string? microsoftToken;

    async void AMicrosoft_Click(object sender, RoutedEventArgs e)
    {
        var email = AEmail.Text.Trim();
        if (!email.Contains('@')) { DetectStatus.Text = T("Write the email address first."); return; }
        AMicrosoft.IsEnabled = false;
        DetectStatus.Text = T("Your browser has opened: sign in to Microsoft there.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            APassword.Password = microsoftToken = await GoogleAuth.SignIn(email, url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), cts.Token, GoogleAuth.MicrosoftScope, microsoft: true);
            if (AInHost.Text.Trim().Length == 0)
            {
                AKind.SelectedIndex = 0;
                AInHost.Text = "outlook.office365.com"; AInPort.Text = "993"; AInSec.SelectedValue = Sec.Ssl; AUser.Text = email;
                AOutHost.Text = "smtp.office365.com"; AOutPort.Text = "587"; AOutSec.SelectedValue = Sec.StartTls;
            }
            if (AName.Text.Length == 0) AName.Text = email;
            DetectStatus.Text = T("Signed in with Microsoft.");
            Activate();
        }
        catch (MailKit.Security.AuthenticationException ex) { DetectStatus.Text = ex.Message; }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException or System.ComponentModel.Win32Exception) { DetectStatus.Text = T("Microsoft didn't sign you in: {0}", ex.Message); }
        AMicrosoft.IsEnabled = true;
    }

    async void AGoogle_Click(object sender, RoutedEventArgs e)
    {
        var email = AEmail.Text.Trim();
        if (!email.Contains('@')) { DetectStatus.Text = T("Write the email address first."); return; }
        AGoogle.IsEnabled = false;
        DetectStatus.Text = T("Your browser has opened: sign in to Google there.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            APassword.Password = googleToken = await GoogleAuth.SignIn(email, url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), cts.Token);
            if (AInHost.Text.Trim().Length == 0)
            {
                AKind.SelectedIndex = 0;
                AInHost.Text = "imap.gmail.com"; AInPort.Text = "993"; AInSec.SelectedValue = Sec.Ssl; AUser.Text = email;
                AOutHost.Text = "smtp.gmail.com"; AOutPort.Text = "465"; AOutSec.SelectedValue = Sec.Ssl;
            }
            if (AName.Text.Length == 0) AName.Text = email;
            DetectStatus.Text = T("Signed in with Google.");
            Activate();
        }
        catch (MailKit.Security.AuthenticationException ex) { DetectStatus.Text = ex.Message; }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException or System.ComponentModel.Win32Exception) { DetectStatus.Text = T("Google didn't sign you in: {0}", ex.Message); }
        AGoogle.IsEnabled = true;
    }

    Account? ReadForm()
    {
        if (account is null) return null;
        var kind = (AKind.SelectedItem as ComboBoxItem)?.Tag as string ?? "imap";
        var email = AEmail.Text.Trim();
        if (kind != "local")
        {
            if (!email.Contains('@') || !MimeKit.MailboxAddress.TryParse(email, out _)) { AccountStatus.Text = T("That email address doesn't look right."); return null; }
            if (AInHost.Text.Trim().Length == 0 || AOutHost.Text.Trim().Length == 0) { AccountStatus.Text = T("Fill in both servers, or use Find server settings."); return null; }
            if (!int.TryParse(AInPort.Text, out var ip) || ip is < 1 or > 65535 || !int.TryParse(AOutPort.Text, out var op) || op is < 1 or > 65535) { AccountStatus.Text = T("Ports are numbers from 1 to 65535."); return null; }
        }
        int every = 0;
        if (AEvery.Text.Trim().Length > 0 && (!int.TryParse(AEvery.Text.Trim(), out every) || every is < 1 or > 1440)) { AccountStatus.Text = T("Minutes are a number from 1 to 1440."); return null; }
        // Identities: an empty row is dropped; an address or Reply-To that doesn't parse stops the save.
        var ids = aliases.Where(x => (x.Name + x.Email + x.ReplyTo).Trim().Length > 0)
            .Select(x => new Identity { Name = x.Name.Trim(), Email = x.Email.Trim(), ReplyTo = x.ReplyTo.Trim(), Signature = x.Signature, SignatureNew = x.SignatureNew, SignatureReply = x.SignatureReply }).ToList();
        foreach (var x in ids)
        {
            if (!x.Email.Contains('@') || !MimeKit.MailboxAddress.TryParse(x.Email, out _)) { AccountStatus.Text = T("This address doesn't look right: {0}", x.Email); return null; }
            if (x.ReplyTo.Length > 0 && !MimeKit.InternetAddressList.TryParse(x.ReplyTo, out _)) { AccountStatus.Text = T("This address doesn't look right: {0}", x.ReplyTo); return null; }
        }
        foreach (var box in new[] { AAutoCc, AAutoBcc })
            if (box.Text.Trim() is { Length: > 0 } list && (!MimeKit.InternetAddressList.TryParse(list.Replace(';', ','), out var parsed) || parsed.Mailboxes.Any(x => !x.Address.Contains('@'))))
            { AccountStatus.Text = T("This address doesn't look right: {0}", list); return null; }
        var a = new Account
        {
            UseSmime = account.UseSmime, SmimeSecret = account.SmimeSecret, Paused = account.Paused, Color = account.Color,   // set elsewhere, kept
            AutoCc = AAutoCc.Text.Trim(), AutoBcc = AAutoBcc.Text.Trim(),
            Id = account.Id, Kind = kind, Email = email, DisplayName = ADisplay.Text.Trim(), Name = AName.Text.Trim(),
            InHost = AInHost.Text.Trim(), InPort = int.TryParse(AInPort.Text, out var p1) ? p1 : 993, InSec = (Sec)(AInSec.SelectedValue ?? Sec.Ssl), User = AUser.Text.Trim().Length > 0 ? AUser.Text.Trim() : email,
            OutHost = AOutHost.Text.Trim(), OutPort = int.TryParse(AOutPort.Text, out var p2) ? p2 : 465, OutSec = (Sec)(AOutSec.SelectedValue ?? Sec.Ssl), OutUser = AOutUser.Text.Trim(),
            LeaveOnServer = ALeave.IsChecked == true, SyncMinutes = every, Signature = account.Signature,
            SignatureNew = ASigNew.SelectedValue as string ?? "", SignatureReply = ASigReply.SelectedValue as string ?? "",
            Aliases = kind == "local" ? account.Aliases : ids, Autocrypt = account.Autocrypt,
        };
        a.Password = APassword.Password;
        if (googleToken is not null && APassword.Password == googleToken) a.Auth = "google";
        if (microsoftToken is not null && APassword.Password == microsoftToken) a.Auth = "microsoft";
        return a;
    }

    async void SaveAccount_Click(object sender, RoutedEventArgs e) => await Save(check: true);
    async void SaveAccountNoCheck_Click(object sender, RoutedEventArgs e) => await Save(check: false);

    async Task Save(bool check)
    {
        if (ReadForm() is not { } a) return;
        if (Mailer.Unencrypted(a) && !Dialogs.Confirm(this, T("This account's connection isn't encrypted: your password and your mail can be read by anyone on the network. Choose SSL/TLS or STARTTLS unless you are sure."), T("Continue"), danger: true)) return;
        if (check && a.Kind != "local")
        {
            SaveAccountButton.IsEnabled = false;
            AccountStatus.Text = T("Connecting…");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var error = await Mailer.Test(a, cts.Token);
            SaveAccountButton.IsEnabled = true;
            if (error is not null) { AccountStatus.Text = error; return; }
        }
        int i = s.Accounts.FindIndex(x => x.Id == a.Id);
        if (i >= 0) s.Accounts[i] = a; else s.Accounts.Add(a);
        s.Save();
        Mailer.Restart(a);
        AccountList.Items.Refresh();
        AccountList.SelectedItem = a;
        AccountStatus.Text = T("Saved.");
        isNew = false;
    }

    void AccountUp_Click(object sender, RoutedEventArgs e) => MoveAccount(-1);
    void AccountDown_Click(object sender, RoutedEventArgs e) => MoveAccount(1);

    /// <summary>The accounts' order, here and in the sidebar. Saved at once, as adding and removing one are.</summary>
    void MoveAccount(int by)
    {
        if (AccountList.SelectedItem is not Account a) return;
        int i = s.Accounts.IndexOf(a), j = i + by;
        if (i < 0 || j < 0 || j >= s.Accounts.Count) return;
        (s.Accounts[i], s.Accounts[j]) = (s.Accounts[j], s.Accounts[i]);
        s.Save();
        Store.Touch(0);
        AccountList.Items.Refresh();
        AccountList.SelectedItem = a;
    }

    void SendToPhone_Click(object sender, RoutedEventArgs e) => Dialogs.SendToPhone(this, s);

    void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountList.SelectedItem is not Account a) return;
        if (!Dialogs.Confirm(this, a.Kind != "imap"
                ? T("Remove {0}? Its mail stays on the server, but the copy on this computer is deleted. For POP or local folders that is the only copy.", a.Title)
                : T("Remove {0}? Its mail stays on the server, but the copy on this computer is deleted.", a.Title),
                T("Remove"), danger: true)) return;
        Mailer.Stop(a.Id);
        Store.DeleteAccount(a.Id);
        s.Accounts.Remove(a);
        foreach (var r in s.Rules.Where(r => r.AccountId == a.Id).ToList()) s.Rules.Remove(r);
        s.Save();
        Store.Touch(0);
        AccountList.Items.Refresh();
        RuleList.Items.Refresh();
        AccountForm.IsEnabled = false;
    }

    // ---------- filters ----------

    void RuleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        rule = RuleList.SelectedItem as Rule;
        RuleForm.Visibility = rule is null ? Visibility.Hidden : Visibility.Visible;
        if (rule is null) return;
        loadingRule = true;
        RName.Text = rule.Name;
        RAccount.SelectedItem = RAccount.Items.Cast<Account>().FirstOrDefault(a => a.Id == (rule.AccountId ?? ""));
        RAll.IsChecked = rule.MatchAll;
        RAny.IsChecked = !rule.MatchAll;
        CondList.ItemsSource = rule.Conds;
        ActList.ItemsSource = rule.Actions;
        CondList.Items.Refresh();
        ActList.Items.Refresh();
        loadingRule = false;
    }

    void RName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (rule is null || loadingRule) return;
        rule.Name = RName.Text;
        RuleList.Items.Refresh();
    }

    void RAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rule is null || loadingRule) return;
        rule.AccountId = RAccount.SelectedItem is Account { Id.Length: > 0 } a ? a.Id : null;
    }

    void RMatch_Checked(object sender, RoutedEventArgs e) { if (rule is not null && !loadingRule) rule.MatchAll = RAll.IsChecked == true; }

    void AddRule_Click(object sender, RoutedEventArgs e)
    {
        var r = new Rule { Conds = [new Cond()], Actions = [new RuleAction { Kind = Act.MarkRead }] };
        s.Rules.Add(r);
        RuleList.Items.Refresh();
        RuleList.SelectedItem = r;
        RName.Focus();
        RName.SelectAll();
    }

    /// <summary>The filters selected in the list (Ctrl or Shift and click for several) become one, where the first of them stood.</summary>
    void MergeRules_Click(object sender, RoutedEventArgs e)
    {
        var picked = s.Rules.Where(RuleList.SelectedItems.Contains).ToList();   // in the order they run
        var (merged, why) = Filters.Merge(picked);
        if (merged is null) { RunRulesStatus.Text = picked.Count < 2 ? why : T("These filters can't be merged. {0}", why ?? ""); return; }
        int at = s.Rules.IndexOf(picked[0]);
        s.Rules.RemoveAll(picked.Contains);
        s.Rules.Insert(at, merged);
        RuleList.Items.Refresh();
        RuleList.SelectedItem = merged;
        RunRulesStatus.Text = N(picked.Count, "{0} filter merged into one.", "{0} filters merged into one.");
    }

    void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (rule is null) return;
        s.Rules.Remove(rule);
        RuleList.Items.Refresh();
    }

    /// <summary>
    /// Filters from Thunderbird: the accounts of its profiles that are also here, each with its own filter file, then
    /// any msgFilterRules.dat, for an account picked here (a Thunderbird filter belongs to one account).
    /// </summary>
    void ImportRules_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var f in Import.ThunderbirdFilterFiles())
        {
            if (s.Accounts.FirstOrDefault(a => Import.Same(a, f.Account)) is not { } here) continue;
            var item = new MenuItem { Header = "Thunderbird: " + here.Title };
            item.Click += (_, _) => ImportRules(f.FiltersFile!, here);
            menu.Items.Add(item);
        }
        var pick = new MenuItem { Header = T("Thunderbird filter file (msgFilterRules.dat)…"), IsEnabled = s.Accounts.Count > 0 };
        void Pick(Account target)
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = T("Thunderbird filters") + "|msgFilterRules.dat;*.dat|" + T("All files") + "|*.*" };
            if (d.ShowDialog(this) == true) ImportRules(d.FileName, target);
        }
        if (s.Accounts.Count == 1) pick.Click += (_, _) => Pick(s.Accounts[0]);
        else
            foreach (var a in s.Accounts)
            {
                var item = new MenuItem { Header = a.Title };
                item.Click += (_, _) => Pick(a);
                pick.Items.Add(item);
            }
        menu.Items.Add(pick);
        menu.IsOpen = true;
    }

    void ImportRules(string file, Account target)
    {
        var (rules, skipped) = Import.ThunderbirdFilters(file, target, s);
        if (rules.Count + skipped.Count == 0) { Dialogs.Tell(this, T("No filters to import.")); return; }
        if (!Dialogs.ShowText(this, T("Import filters"), Import.FilterReport(rules, skipped), rules.Count > 0 ? T("Import") : null)) return;
        s.Rules.AddRange(rules);
        RuleList.Items.Refresh();
        RuleList.SelectedItem = rules[0];
    }

    /// <summary>The filters as they stand in this window, on the mail already in every account's inbox.</summary>
    async void RunRules_Click(object sender, RoutedEventArgs e)
    {
        RunRulesButton.IsEnabled = false;
        RunRulesStatus.Text = T("Running…");
        int n = 0;
        foreach (var inbox in Store.Folders().Where(f => f.Role == "inbox")) n += await Mailer.RunFilters(inbox.Id, s.Rules);
        RunRulesStatus.Text = n == 0 ? T("No filter matched.") : N(n, "Filters applied to {0} message.", "Filters applied to {0} messages.");
        RunRulesButton.IsEnabled = true;
    }

    void RuleUp_Click(object sender, RoutedEventArgs e) => MoveRule(-1);
    void RuleDown_Click(object sender, RoutedEventArgs e) => MoveRule(1);

    void MoveRule(int by)
    {
        if (rule is null) return;
        int i = s.Rules.IndexOf(rule), j = i + by;
        if (j < 0 || j >= s.Rules.Count) return;
        (s.Rules[i], s.Rules[j]) = (s.Rules[j], s.Rules[i]);
        var keep = rule;
        RuleList.Items.Refresh();
        RuleList.SelectedItem = keep;
    }

    void AddCond_Click(object sender, RoutedEventArgs e) { rule?.Conds.Add(new Cond()); CondList.Items.Refresh(); }
    // The condition and action rows are shared with colour rules and quick steps: remove from whichever holds it.
    void RemoveCond_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is Cond c) { rule?.Conds.Remove(c); color?.Conds.Remove(c); }
        CondList.Items.Refresh(); ColorConds.Items.Refresh();
    }
    void AddAct_Click(object sender, RoutedEventArgs e) { rule?.Actions.Add(new RuleAction()); ActList.Items.Refresh(); }
    void RemoveAct_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is RuleAction a) { rule?.Actions.Remove(a); step?.Actions.Remove(a); }
        ActList.Items.Refresh(); StepActs.Items.Refresh();
    }

    // RuleAction and Cond don't announce changes: redraw the rows so the picker for the new kind or field appears.
    void ActKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.RemovedItems.Count > 0) Dispatcher.BeginInvoke(() => { ActList.Items.Refresh(); StepActs.Items.Refresh(); });
    }

    // ---------- a filter's folder: the accounts, then each one's folders as a menu (as Thunderbird does) ----------

    /// <summary>The box holds one line, the folder chosen: its own list is never shown.</summary>
    static void ShowFolder(ComboBox b, RuleAction a, List<Choice> all)
    {
        var shown = all.FirstOrDefault(c => (string)c.Value == a.Value)?.Text;
        b.ItemsSource = shown is null ? null : new[] { shown };
        b.SelectedIndex = shown is null ? -1 : 0;
        b.ToolTip = shown;
    }

    void FolderPick_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox { DataContext: RuleAction a } b) ShowFolder(b, a, FolderChoices);
    }

    void FolderPick_Opened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox { DataContext: RuleAction a } b) return;
        b.IsDropDownOpen = false;
        var folders = Store.Folders().Select(f => (f.Account, f.Path)).ToList();
        var menu = new ContextMenu { PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Fill(ItemCollection into, FolderPick p)
        {
            var item = new MenuItem { Header = p.Name.Replace("_", "__"), IsChecked = p.Value is not null && p.Value == a.Value };
            void Choose(object o, RoutedEventArgs x) { a.Value = p.Value!; ShowFolder(b, a, FolderChoices); x.Handled = true; }
            if (p.Children.Count == 0) { if (p.Value is null) return; item.Click += Choose; }
            else
            {
                // A folder that has folders inside is itself the first choice of its own menu.
                if (p.Value is not null)
                {
                    var self = new MenuItem { Header = p.Name.Replace("_", "__"), IsChecked = p.Value == a.Value };
                    self.Click += Choose;
                    item.Items.Add(self);
                    item.Items.Add(new Separator());
                }
                foreach (var c in p.Children) Fill(item.Items, c);
                // A new folder, in this account or inside this folder (not under a level that is no folder, like "[Gmail]").
                bool root = p.Value is null && into == menu.Items;
                if (root || p.Value is not null)
                {
                    var add = new MenuItem { Header = T("New folder…") };
                    add.Click += async (_, _) =>
                    {
                        if (Dialogs.Input(this, T("New folder…").TrimEnd('…'), T("Folder name")) is not { } name || s.Accounts.FirstOrDefault(x => x.Id == p.Account) is not { } account) return;
                        var (value, error) = await Mailer.CreateFolder(account, root ? null : p.Value![(p.Account.Length + 1)..], name);
                        if (value is null) { Dialogs.Tell(this, error ?? ""); return; }
                        if (!FolderChoices.Any(c => (string)c.Value == value)) FolderChoices.Add(new Choice($"{account.Title} › {value[(account.Id.Length + 1)..]}", value));
                        a.Value = value;
                        ShowFolder(b, a, FolderChoices);
                    };
                    item.Items.Add(new Separator());
                    item.Items.Add(add);
                }
                item.Loaded += (_, _) => BesideItsItem(item);
            }
            into.Add(item);
        }
        foreach (var root in FolderPick.Tree(s.Accounts.Select(x => (x.Id, x.Title)), folders, id => Store.Get("delim." + id) ?? "/")) Fill(menu.Items, root);
        if (menu.Items.Count == 0) return;
        menu.IsOpen = true;
    }

    /// <summary>
    /// A submenu opens right beside the item it belongs to, moved up only as far as it must to stay on that item's
    /// screen, and no taller than the screen (it scrolls). Left to itself, a long one (fifty folders under INBOX) was put
    /// where the screens' arrangement allowed, away from its item, and closed on the way to it.
    /// </summary>
    static void BesideItsItem(MenuItem item)
    {
        if (item.Template?.FindName("PART_Popup", item) is not System.Windows.Controls.Primitives.Popup popup) return;
        popup.PlacementTarget = item;
        popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = (size, target, _) =>
        {
            // Everything here is in screen pixels, from the item's top-left corner.
            var at = item.PointToScreen(new Point(0, 0));
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)at.X, (int)at.Y)).WorkingArea;
            double y = Math.Max(screen.Top - at.Y, Math.Min(0, screen.Bottom - at.Y - size.Height));
            bool room = at.X + target.Width + size.Width <= screen.Right;
            // The popup is wider than what it shows by its shadow on each side: that much is laid over the item, so the two touch.
            double inset = item.Tag is double known ? known : 0;
            return [new(new Point(room ? target.Width - inset : inset - size.Width, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical)];
        };
        item.SubmenuOpened += (o, e) =>
        {
            if (e.OriginalSource != item || popup.Child is not FrameworkElement inside) return;
            var at = item.PointToScreen(new Point(0, 0));
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)at.X, (int)at.Y)).WorkingArea;
            inside.MaxHeight = screen.Height / (PresentationSource.FromVisual(item)?.CompositionTarget.TransformToDevice.M22 ?? 1);
            // Once it is drawn, the shadow's width is known: the popup is put again, touching its item.
            item.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (item.Tag is double || item.ItemContainerGenerator.ContainerFromIndex(0) is not FrameworkElement first || !first.IsVisible || !inside.IsVisible) return;
                item.Tag = Math.Max(0, first.PointToScreen(new Point(0, 0)).X - inside.PointToScreen(new Point(0, 0)).X);
                popup.HorizontalOffset += 0.01;   // asks for the placement again
            });
        };
    }

    // The job picker is a box one can also type in: it shows the job's name and keeps its id.
    void JobPick_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox { DataContext: RuleAction a } box) box.Text = JobChoices.FirstOrDefault(c => (string)c.Value == a.Value)?.Text ?? a.Value;
    }

    void JobPick_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: RuleAction { Kind: Act.CronJob } a, IsLoaded: true } box)
            a.Value = JobChoices.FirstOrDefault(c => c.Text == box.Text)?.Value as string ?? box.Text.Trim();
    }

    void CondField_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.RemovedItems.Count > 0) Dispatcher.BeginInvoke(() => { CondList.Items.Refresh(); ColorConds.Items.Refresh(); });
    }

    // ---------- spam, privacy, general ----------

    void Threshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (ThresholdText is not null) ThresholdText.Text = $"{Threshold.Value:0}%"; }

    void RemoveTrusted_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in TrustedList.SelectedItems.Cast<string>().ToList()) s.TrustedSenders.Remove(t);
        TrustedList.ItemsSource = s.TrustedSenders.ToList();
    }

    void DefaultApp_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath!;
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\MailLabs.mailto"))
        {
            k.SetValue("", T("Mail Labs mailto link"));
            k.SetValue("URL Protocol", "");
            using var cmd = k.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Clients\Mail\Mail Labs\Capabilities"))
        {
            k.SetValue("ApplicationName", "Mail Labs");
            k.SetValue("ApplicationDescription", T("Mail, contacts and calendar"));
            using var url = k.CreateSubKey("URLAssociations");
            url.SetValue("mailto", "MailLabs.mailto");
        }
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            k.SetValue("Mail Labs", @"Software\Clients\Mail\Mail Labs\Capabilities");
        Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=Mail%20Labs") { UseShellExecute = true });
    }

    void BuildThemePicker()
    {
        ThemePicker.Children.Clear();
        foreach (var t in Theme.All)
        {
            var chosen = t.Key == s.Theme;
            var tile = new StackPanel();
            tile.Children.Add(new Border
            {
                Child = Theme.Swatch(t), CornerRadius = new CornerRadius(13), Padding = new Thickness(3), BorderThickness = new Thickness(2),
                BorderBrush = chosen ? (System.Windows.Media.Brush)FindResource("Accent") : System.Windows.Media.Brushes.Transparent,
            });
            var label = new TextBlock { Text = t.Name, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Text0");
            tile.Children.Add(label);
            var b = new Button { Content = tile, Margin = new Thickness(0, 0, 12, 14), Cursor = System.Windows.Input.Cursors.Hand, Style = null, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0), ToolTip = t.Name };
            b.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
            b.Click += (_, _) =>
            {
                s.Theme = t.Key;
                Theme.Apply(t.Key);
                s.Save();
                BuildThemePicker();
            };
            ThemePicker.Children.Add(b);
        }
    }

    static bool IsHex(string c) => System.Text.RegularExpressions.Regex.IsMatch(c.Trim(), "^#[0-9A-Fa-f]{6}$");

    Palette? CustomFromForm() =>
        IsHex(CustomAccent.Text) && IsHex(CustomGround.Text) && IsHex(CustomCard.Text)
            ? new Palette("custom", T("My theme"), CustomDark.IsChecked == true, CustomAccent.Text.Trim(), CustomGround.Text.Trim(), CustomCard.Text.Trim())
            : null;

    void CustomColor_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var p = CustomFromForm();
        CustomPreview.Child = p is null ? null : Theme.Swatch(p);
        CustomError.Text = p is null ? T("Colours as #RRGGBB, for example #0068D9.") : "";
    }

    void CustomTheme_Click(object sender, RoutedEventArgs e)
    {
        if (CustomFromForm() is not { } p) { CustomError.Text = T("Colours as #RRGGBB, for example #0068D9."); return; }
        s.CustomTheme = p;
        s.Theme = "custom";
        s.Save();
        Theme.Apply("custom");
        BuildThemePicker();
    }

    // Seen at once in the list behind, like the theme.
    void ListLook_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || DensityBox.SelectedValue is not Density d) return;
        s.ListDensity = d;
        s.ShowAvatars = AvatarsBox.IsChecked == true;
        s.BimiLogos = BimiBox.IsChecked == true;
        s.SiteIcons = SiteIconsBox.IsChecked == true;
        s.Animations = AnimationsBox.IsChecked == true;
        Motion.Use(s.Animations);
        if (FolderZoomBox.SelectedValue is int f) s.FolderZoom = f;
        if (ListZoomBox.SelectedValue is int l) s.ListZoom = l;
        if (ReaderZoomBox.SelectedValue is int r) s.ReaderZoom = r;
        s.Save();
        (Application.Current.MainWindow as MainWindow)?.ApplyListLook();
    }

    void ShowPin()
    {
        SetPinButton.Content = s.LockPin.Length == 0 ? T("Set a PIN…") : T("Change PIN…");
        RemovePinButton.Visibility = s.LockPin.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    void SetPin_Click(object sender, RoutedEventArgs e)
    {
        if (s.LockPin.Length > 0)
        {
            if (Dialogs.Input(this, T("App lock"), T("Current PIN"), password: true) is not { } old) return;
            if (!s.PinMatches(old)) { Dialogs.Tell(this, T("Wrong PIN.")); return; }
        }
        if (Dialogs.Input(this, T("App lock"), T("New PIN (at least 4 characters)"), password: true) is not { } pin) return;
        if (pin.Length < 4) { Dialogs.Tell(this, T("The PIN needs at least 4 characters.")); return; }
        if (Dialogs.Input(this, T("App lock"), T("The same PIN again"), password: true) != pin) { Dialogs.Tell(this, T("The two PINs aren't the same.")); return; }
        s.LockPin = Settings.HashPin(pin);
        s.Save();
        ShowPin();
    }
    void RemovePin_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Input(this, T("App lock"), T("Current PIN"), password: true) is not { } old) return;
        if (!s.PinMatches(old)) { Dialogs.Tell(this, T("Wrong PIN.")); return; }
        s.LockPin = "";
        s.Save();
        ShowPin();
    }

    bool glassReady;
    void ShowGlass()
    {
        TransparencyText.Text = $"{TransparencySlider.Value:0}%";
        BrightnessText.Text = $"{BrightnessSlider.Value:+0;−0;0}";
        TransparencySlider.IsEnabled = BrightnessSlider.IsEnabled = s.Backdrop != 1;
    }

    void Glass_Changed(object sender, RoutedEventArgs e)
    {
        if (!glassReady) return;
        s.Backdrop = BackdropBox.SelectedValue is int b ? b : 3;
        s.Transparency = (int)TransparencySlider.Value;
        s.GlassBrightness = (int)BrightnessSlider.Value;
        ShowGlass();
        s.Save();
        if (sender == BackdropBox) Theme.Apply(s.Theme);   // the backdrop type goes to the window with the theme
        else Theme.ApplyGlass();                            // a slider: only the ground, so the slider keeps the mouse
    }

    void ShowGroups()
    {
        GroupsPanel.Children.Clear();
        foreach (var g in s.AccountGroups)
        {
            var b = new Button { Content = g.Name, Style = (Style)FindResource("Pill"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 6), ToolTip = T("Edit") };
            b.Click += (_, _) => EditGroup(g);
            GroupsPanel.Children.Add(b);
        }
        var add = new Button { Content = T("New group…"), Style = (Style)FindResource("Pill"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 6), IsEnabled = s.Accounts.Count > 1 };
        add.Click += (_, _) => EditGroup(null);
        GroupsPanel.Children.Add(add);
    }

    void EditGroup(AccountGroup? g)
    {
        var edit = new AccountGroup { Name = g?.Name ?? "", Accounts = [.. g?.Accounts ?? []] };
        var r = Dialogs.EditGroup(this, edit, s.Accounts.Where(a => a.Id != "local").ToList());
        if (r is false) return;
        if (r is null) s.AccountGroups.Remove(g!);
        else if (g is null) s.AccountGroups.Add(edit);
        else { g.Name = edit.Name; g.Accounts = edit.Accounts; }
        s.Save();
        ShowGroups();
        (Application.Current.MainWindow as MainWindow)?.BuildFolders();
    }

    void QuickActions_Changed(object sender, RoutedEventArgs e)
    {
        s.HiddenQuickActions = [.. QuickActionsPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked != true).Select(c => (string)c.Tag)];
        s.Save();   // the rows take it when next shown
    }

    void Views_Changed(object sender, RoutedEventArgs e)
    {
        s.HiddenViews = [.. ViewsPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked != true).Select(c => (string)c.Tag)];
        s.Save();
        (Application.Current.MainWindow as MainWindow)?.BuildFolders();
    }

    async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is not MainWindow main) return;
        if (Updater.Waiting is not null) { main.InstallWaiting(); return; }   // the button reads "Install version x"
        CheckUpdatesButton.IsEnabled = false;
        UpdateStatus.Text = T("Checking…");
        UpdateStatus.Text = await main.CheckForUpdate(manual: true);
        CheckUpdatesButton.IsEnabled = true;
        ShowWaiting();
    }

    /// <summary>A version already downloaded stays offered here until it is installed.</summary>
    void ShowWaiting()
    {
        if (Updater.Waiting is { } w) CheckUpdatesButton.Content = T("Install version {0}", w.Version);
    }

    // ---------- quick text ----------

    QuickText? quick;
    bool loadingQuick;

    void QuickTextList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        quick = QuickTextList.SelectedItem as QuickText;
        QuickTextForm.Visibility = quick is null ? Visibility.Hidden : Visibility.Visible;
        if (quick is null) return;
        loadingQuick = true;
        QName.Text = quick.Name;
        QText.Text = quick.Text;
        loadingQuick = false;
    }

    void QuickText_Changed(object sender, TextChangedEventArgs e)
    {
        if (quick is null || loadingQuick) return;
        quick.Name = QName.Text;
        quick.Text = QText.Text;
        if (sender == QName) { var keep = quick; QuickTextList.Items.Refresh(); QuickTextList.SelectedItem = keep; }
    }

    void AddQuickText_Click(object sender, RoutedEventArgs e)
    {
        var q = new QuickText();
        s.Templates.Add(q);
        QuickTextList.Items.Refresh();
        QuickTextList.SelectedItem = q;
        QName.Focus();
        QName.SelectAll();
    }

    void RemoveQuickText_Click(object sender, RoutedEventArgs e)
    {
        if (quick is null) return;
        s.Templates.Remove(quick);
        QuickTextList.Items.Refresh();
    }

    // Every word on screen was read when its window was built, so a new language means starting again.
    void LanguageBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || LanguageBox.SelectedValue is not string code || code == Strings.Setting) return;
        s.Language = code;
        s.Save();
        if (!Dialogs.Confirm(this, T("Mail Labs restarts to show the new language."), T("Restart now"))) return;
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        ((MainWindow)Application.Current.MainWindow).Exit();
    }

    async void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.BackupParts(this, false, global::MailLabs.Backup.Part.All, true) is not { } pick) return;
        var d = new Microsoft.Win32.SaveFileDialog { FileName = $"Mail Labs {DateTime.Now:yyyy-MM-dd}.mlbackup", Filter = T("Mail Labs backup") + "|*.mlbackup" };
        if (d.ShowDialog(this) != true) return;
        IsEnabled = false;
        try { await Task.Run(() => global::MailLabs.Backup.Create(d.FileName, s, pick.Parts, pick.Passphrase)); Dialogs.Tell(this, T("Backed up to {0}", d.FileName)); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { Dialogs.Tell(this, T("The backup couldn't be written: {0}", ex.Message)); }
        finally { IsEnabled = true; }
    }

    /// <summary>A backup's settings are in: closing mustn't write what the window still shows over them.</summary>
    bool restored;

    async void Restore_Click(object sender, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = T("Mail Labs backup") + "|*.mlbackup|" + T("All files") + "|*.*" };
        if (d.ShowDialog(this) != true) return;
        if (global::MailLabs.Backup.Read(d.FileName) is not { } m) { Dialogs.Tell(this, T("This file isn't a Mail Labs backup.")); return; }
        if (Dialogs.BackupParts(this, true, m.Parts, m.Passwords) is not { } pick) return;
        if (!Dialogs.Confirm(this, T("What you bring back replaces what is here with the same name; the mail database is replaced whole."), T("Restore"), danger: true)) return;
        IsEnabled = false;
        (string? Error, bool Restart) r;
        try { r = await Task.Run(() => global::MailLabs.Backup.Restore(d.FileName, s, pick.Parts, pick.Passphrase)); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException) { r = (T("The backup couldn't be read: {0}", ex.Message), false); }
        finally { IsEnabled = true; }
        if (r.Error is { } error) { Dialogs.Tell(this, error); return; }
        s.Save();
        restored = true;
        if (!r.Restart) { Dialogs.Tell(this, T("Restored.")); Close(); return; }
        if (!Dialogs.Confirm(this, T("Mail Labs restarts to finish restoring."), T("Restart now"))) { Close(); return; }
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        ((MainWindow)Application.Current.MainWindow).Exit();
    }

    void OpenData_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(Settings.Folder) { UseShellExecute = true });

    async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (restored) return;
        // The signature in the editor is asked of its page, which takes a moment: everything else is saved now, the
        // window closes right after the answer and saves again with it.
        bool wait = !closingAsked && signature is not null && signatureReady;
        if (wait) { e.Cancel = true; closingAsked = true; }
        foreach (var x in s.Signatures.Where(x => x.Name.Trim().Length == 0)) x.Name = Sig.UniqueName(s, "");
        s.SpamFilter = SpamOn.IsChecked == true;
        if (DeepLKeyBox.Password.Trim() != (s.DeepLKey ?? "")) s.DeepLKey = DeepLKeyBox.Password;
        s.SpamThreshold = (int)Threshold.Value;
        s.CloseToTray = CloseToTray.IsChecked == true;
        s.InboxCategories = InboxCategories.IsChecked == true;
        s.McpEnabled = McpEnabled.IsChecked == true;
        s.McpSendUnasked = McpSendUnasked.IsChecked == true;
        s.ScreenerOn = ScreenerOn.IsChecked == true;
        s.VipOnly = VipOnly.IsChecked == true;
        s.BlockedToSpam = BlockedToSpam.IsChecked == true;
        foreach (var r in s.ColorRules) r.Conds.RemoveAll(c => c.Value.Length == 0 && c.Field is not (Field.HasAttachment or Field.Unread or Field.Flagged));
        foreach (var q in s.QuickSteps) q.Actions.RemoveAll(a => a.Kind is Act.Move or Act.Copy or Act.Tag or Act.CronJob && a.Value.Length == 0);
        s.MessageTemplates.RemoveAll(t => t.Subject.Trim().Length == 0 && t.Body.Trim().Length == 0 && t.To.Length == 0 && t.Attachments.Count == 0);
        if (UndoSeconds.SelectedValue is int u) s.UndoSeconds = u;
        if (MarkReadBox.SelectedValue is MarkReadWhen mr) s.MarkRead = mr;
        if (TrashDaysBox.SelectedValue is int td) s.TrashDays = td;
        if (ArchiveByBox.SelectedValue is int ab) s.ArchiveBy = ab;
        s.Templates.RemoveAll(t => t.Text.Trim().Length == 0);
        if (int.TryParse(SyncMinutes.Text, out var m) && m is >= 1 and <= 1440) s.SyncMinutes = m;
        foreach (var r in s.Rules) { r.Conds.RemoveAll(c => c.Value.Length == 0 && c.Field is not (Field.HasAttachment)); r.Actions.RemoveAll(a => a.Kind is Act.Move or Act.Copy or Act.Tag or Act.CronJob && a.Value.Length == 0); }
        s.Save();
        if (!wait) return;
        await KeepSignature();
        Close();
    }
}
