using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

public sealed record Choice(string Text, object Value)
{
    public override string ToString() => Text;
}

/// <summary>A calendar and contacts account in its list, with what its sync last said.</summary>
public sealed record DavRow(DavAccount A, string Status, bool Error);

/// <summary>An OpenPGP key in the Encryption list.</summary>
public sealed class KeyRow(PgpKey key)
{
    public PgpKey K { get; } = key;
    readonly MailboxAddress? who = MailboxAddress.TryParse(key.Name, out var mb) ? mb : null;
    public string Name => who is { Name.Length: > 0 } ? who.Name : who?.Address ?? K.Name;
    public string Address => who is { Name.Length: > 0 } ? who.Address : "";
    public string Initials => Html.Initials(Name);
    /// <summary>The last 16 digits, as people quote a key; the whole one is in the tooltip and copied.</summary>
    public string Short => K.FingerprintShown.Length > 19 ? K.FingerprintShown[^19..] : K.FingerprintShown;
    public string Dates => T("Created {0}", K.Created.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture)) + "  ·  " +
        (K.Expires is not { } e ? T("Doesn't expire") : K.Expired ? T("Expired {0}", Day(e)) : T("Expires {0}", Day(e)));
    static string Day(DateTime d) => d.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture);
}

/// <summary>Accounts, filters, privacy, general, quick text and themes, as on Windows.</summary>
public partial class SettingsWindow : Window
{
    readonly Settings s;
    Account? account;
    Rule? rule;
    QuickText? quick;
    QuickStep? step;
    ColorRule? colorRule;
    SavedSearch? search;
    MessageTemplate? template;
    TextBox? placeholderTarget;
    bool loadingRule, loadingQuick, loadingTool;
    List<Identity> aliases = [];   // the account form's identities, kept apart until it is saved
    DavAccount? dav;               // the calendar account in the form
    bool davIsNew;                 // ... not yet in the settings: a successful Test listed its calendars, forgotten if it isn't added
    readonly Action<string, string, bool> davStatus;

    static readonly Choice[] Fields =
    [
        new(T("From"), Field.From), new(T("To"), Field.To), new(T("Cc"), Field.Cc), new(T("To or Cc"), Field.AnyRecipient), new(T("Subject"), Field.Subject),
        new(T("Body"), Field.Body), new(T("Anywhere"), Field.AnyText), new(T("Has attachments"), Field.HasAttachment), new(T("Size (KB)"), Field.Size),
    ];
    static readonly Choice[] Ops =
    [
        new(T("contains"), Op.Contains), new(T("doesn't contain"), Op.NotContains), new(T("is"), Op.Is), new(T("isn't"), Op.IsNot), new(T("begins with"), Op.StartsWith),
        new(T("ends with"), Op.EndsWith), new(T("matches (regex)"), Op.Regex), new(T("is greater than"), Op.GreaterThan), new(T("is less than"), Op.LessThan),
    ];
    static readonly Choice[] Acts =
    [
        new(T("Move to"), Act.Move), new(T("Copy to"), Act.Copy), new(T("Mark as read"), Act.MarkRead), new(T("Star"), Act.Flag), new(T("Tag"), Act.Tag),
        new(T("Mark as spam"), Act.Spam), new(T("Delete"), Act.Delete), new(T("Stop other filters"), Act.Stop),
        .. Family.OfferJobs(App.S) ? [new Choice(T("Start a Cron Labs job"), Act.CronJob)] : Array.Empty<Choice>(),   // only with Cron Labs installed
    ];
    // Colour rules look at the list row, which also knows its tags and flags (Filters.Matches(Cond, Msg)).
    static readonly Choice[] ColorFields = [.. Fields, new(T("Tag"), Field.Tags), new(T("Unread"), Field.Unread), new(T("Starred"), Field.Flagged)];
    static readonly Choice[] YesNo = [new(T("is"), Op.Is), new(T("isn't"), Op.IsNot)];
    static readonly Choice[] StepActs = [.. Acts.Where(a => (Act)a.Value is not Act.Stop), new(T("Not spam"), Act.NotSpam)];
    static bool IsFlag(Field f) => f is Field.HasAttachment or Field.Unread or Field.Flagged;
    /// <summary>Where Archive puts mail: Archive itself, a folder per year, or per year and month.</summary>
    static Choice[] ArchiveChoices() => [new(T("The Archive folder"), 0), new(T("A folder per year"), 1), new(T("A folder per month"), 2)];

    /// <summary>Colour rule colours (data, the same in every theme), with names for screen readers.</summary>
    static readonly (string Hex, string Name)[] RuleColors =
    [
        ("#D70015", T("Red")), ("#E08A00", T("Orange")), ("#C9A400", T("Yellow")), ("#1A7F37", T("Green")), ("#00897B", T("Teal")),
        ("#0068D9", T("Blue")), ("#5856D6", T("Indigo")), ("#8E44AD", T("Purple")), ("#D63384", T("Pink")), ("#6E6E73", T("Gray")),
    ];
    readonly List<Choice> folderChoices = [];
    static readonly Choice[] TagChoices = [.. Tags.Standard.Select(t => new Choice(T(t.Name), t.Key))];
    static readonly Choice[] Security = [new("SSL/TLS", Sec.Ssl), new("STARTTLS", Sec.StartTls), new(T("None"), Sec.None)];

    public SettingsWindow() : this(App.S) { }

    public SettingsWindow(Settings settings, Rule? newRule = null, string? tab = null)
    {
        s = settings;
        foreach (var f in Store.Folders().OrderBy(f => f.Account).ThenBy(f => f.Path))
            if (s.Accounts.FirstOrDefault(a => a.Id == f.Account) is { } a) folderChoices.Add(new Choice($"{a.Title} › {f.Path}", $"{a.Id}|{f.Path}"));
        InitializeComponent();
        AInSec.ItemsSource = Security;
        AOutSec.ItemsSource = Security;
        AccountList.ItemsSource = s.Accounts.ToList();
        RAccount.ItemsSource = new List<Account> { new() { Name = T("Every account"), Id = "" } }.Concat(s.Accounts).Select(x => new Choice(x.Title, x.Id)).ToList();
        RuleList.ItemsSource = s.Rules.ToList();
        SpamOn.IsChecked = s.SpamFilter;
        DeepLKeyBox.Text = s.DeepLKey ?? "";
        Threshold.Value = s.SpamThreshold;
        var (good, bad) = Spam.Trained;
        Trained.Text = T("Trained on {0:N0} good and {1:N0} spam messages.", good, bad) + (good == 0 || bad == 0 ? " " + T("It starts deciding once it has seen some of each.") : "");
        TrustedList.ItemsSource = s.TrustedSenders.ToList();
        CloseToTray.IsChecked = s.CloseToTray;
        if (!Desktop.HasTray) { CloseToTray.IsEnabled = false; ToolTip.SetTip(CloseToTray, T("GNOME shows no notification-area icons without an extension.")); }
        InboxCategories.IsChecked = s.InboxCategories;
        McpEnabled.IsChecked = s.McpEnabled;
        McpSendUnasked.IsChecked = s.McpSendUnasked;
        var languages = Strings.Available.Select(l => new Choice(l.Name, l.Code)).Prepend(new Choice(T("Same as the system"), "auto")).ToList();
        LanguageBox.ItemsSource = languages;
        LanguageBox.SelectedItem = languages.FirstOrDefault(c => (string)c.Value == Strings.Setting) ?? languages[0];
        LanguageBox.SelectionChanged += Language_Changed;
        var undo = new[] { new Choice(T("Off"), 0), new Choice(N(5, "{0} second", "{0} seconds"), 5), new Choice(N(10, "{0} second", "{0} seconds"), 10), new Choice(N(20, "{0} second", "{0} seconds"), 20), new Choice(N(30, "{0} second", "{0} seconds"), 30) };
        UndoSeconds.ItemsSource = undo;
        UndoSeconds.SelectedItem = undo.FirstOrDefault(c => (int)c.Value == s.UndoSeconds) ?? undo[2];
        var markRead = new[] { new Choice(T("When opened"), MarkReadWhen.Opened), new Choice(T("After 3 seconds"), MarkReadWhen.AfterDelay), new Choice(T("Never (mark by hand)"), MarkReadWhen.Never) };
        MarkReadBox.ItemsSource = markRead;
        MarkReadBox.SelectedItem = markRead.First(c => (MarkReadWhen)c.Value == s.MarkRead);
        var trashDays = new[] { new Choice(T("Only by hand"), 0), new Choice(N(7, "After {0} day in Trash", "After {0} days in Trash"), 7), new Choice(N(30, "After {0} day in Trash", "After {0} days in Trash"), 30), new Choice(N(90, "After {0} day in Trash", "After {0} days in Trash"), 90) };
        TrashDaysBox.ItemsSource = trashDays;
        TrashDaysBox.SelectedItem = trashDays.FirstOrDefault(c => (int)c.Value == s.TrashDays) ?? trashDays[0];
        var archiveBy = ArchiveChoices();
        ArchiveByBox.ItemsSource = archiveBy;
        ArchiveByBox.SelectedItem = archiveBy.FirstOrDefault(c => (int)c.Value == s.ArchiveBy) ?? archiveBy[0];
        var density = new[] { new Choice(T("Compact: sender and subject"), Density.Compact), new Choice(T("Normal: with a preview line"), Density.Normal), new Choice(T("Spacious: two preview lines"), Density.Spacious) };
        DensityBox.ItemsSource = density;
        DensityBox.SelectedItem = density.First(c => (Density)c.Value == s.ListDensity);
        AvatarsBox.IsChecked = s.ShowAvatars;
        foreach (var c in ViewsPanel.Children.OfType<CheckBox>()) c.IsChecked = !s.HiddenViews.Contains((string)c.Tag!);
        BimiBox.IsChecked = s.BimiLogos;
        SiteIconsBox.IsChecked = s.SiteIcons;
        AnimationsBox.IsChecked = s.Animations;
        foreach (var (box, value) in new[] { (FolderZoomBox, s.FolderZoom), (ListZoomBox, s.ListZoom), (ReaderZoomBox, s.ReaderZoom) })
        {
            var zooms = Settings.Zooms.Select(z => new Choice(z.ToString(System.Globalization.CultureInfo.CurrentCulture) + " %", z)).ToList();
            box.ItemsSource = zooms;
            box.SelectedItem = zooms.FirstOrDefault(c => (int)c.Value == value) ?? zooms[1];
        }
        lookReady = true;
        SyncMinutes.Text = s.SyncMinutes.ToString();
        DataPath.Text = Settings.Folder + "\n" + T("Mail stored on this computer: {0}", Files.Size(Store.DiskSize()));
        VersionText.Text = T("Mail Labs {0}. New versions are announced from github.com/limburatorul/mail-labs.", Updater.Current);
        QuickTextList.ItemsSource = s.Templates.ToList();
        StepList.ItemsSource = s.QuickSteps.ToList();
        ColorList.ItemsSource = s.ColorRules.ToList();
        SearchList.ItemsSource = s.SavedSearches.ToList();
        SearchAccount.ItemsSource = RAccount.ItemsSource;
        TemplateList.ItemsSource = s.MessageTemplates.ToList();
        ScreenerOn.IsChecked = s.ScreenerOn;
        VipOnly.IsChecked = s.VipOnly;
        VacationAccount.ItemsSource = s.Accounts.Where(a => a.Kind == "imap").Select(a => a.Title).ToList();
        VacationAccount.SelectedIndex = 0;
        VacationSubject.Text = s.VacationSubject.Length > 0 ? s.VacationSubject : T("Out of office");
        VacationText.Text = s.VacationText;
        (LdapUrl.Text, LdapBase.Text, LdapUser.Text) = (s.LdapUrl, s.LdapBase, s.LdapUser);
        if (s.LdapSecret is not null) LdapPassword.Text = Ldap.Password(s) ?? "";
        VipList.ItemsSource = s.VipSenders.ToList();
        BlockedToSpam.IsChecked = s.BlockedToSpam;
        AllowedList.ItemsSource = s.ScreenerAllowed.ToList();
        BlockedList.ItemsSource = s.Blocked.ToList();
        AllowedNew.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) AddAllowed_Click(null, e); };
        BlockedNew.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) AddBlocked_Click(null, e); };
        BuildThemePicker();
        BuildLabelPicker();
        // Every colour as it looks on a light card and on a dark one, in the picker's order.
        foreach (var p in Palette.All.Where(p => p.Key is "light" or "dark"))
        {
            var grid = new Avalonia.Controls.Primitives.UniformGrid { Columns = 3 };
            foreach (var (hex, name) in FolderLabel.Colors)
                grid.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.Parse(hex)), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = T(name), FontSize = 11, Foreground = new SolidColorBrush(Color.Parse(FolderLabel.Ink)) },
                });
            var card = new Border { Child = grid, Background = new SolidColorBrush(Color.Parse(p.Card)), CornerRadius = new CornerRadius(10), Padding = new Thickness(8), Margin = new Thickness(12, 0, 0, 0), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.Parse("#40808080")) };
            ToolTip.SetTip(card, p.Name);
            LabelSamples.Children.Add(card);
        }
        var start = s.CustomTheme ?? AppTheme.Current;
        CustomAccent.Text = start.Accent; CustomGround.Text = start.Ground; CustomCard.Text = start.Card; CustomDark.IsChecked = start.Dark;
        ShowGroups();
        ShowPin();
        InitSignatures();
        Closing += (_, _) => SaveAll();
        DProvider.ItemsSource = DavPresets.All.Select(p => new Choice(p.Name, p)).Append(new Choice(T("Other (CalDAV / CardDAV server)"), "other")).ToList();
        davStatus = (id, text, error) => Dispatcher.UIThread.Post(() => DavStatusChanged(id, text, error));
        DavSync.Status += davStatus;
        Closed += (_, _) =>
        {
            DavSync.Status -= davStatus;
            if (davIsNew && dav is not null) DavSync.Forget(dav.Id);
        };
        if (s.Accounts.Count > 0) AccountList.SelectedIndex = 0;
        if (newRule is not null)
        {
            s.Rules.Add(newRule);
            RuleList.ItemsSource = s.Rules.ToList();
            TabFilters.IsChecked = true;
            RuleList.SelectedItem = newRule;
        }
        switch (tab)
        {
            case "Quick text": TabQuick.IsChecked = true; SubQuickText.IsChecked = true; break;
            case "Templates": TabQuick.IsChecked = true; break;
            case "Signatures": TabQuick.IsChecked = true; SubSignatures.IsChecked = true; break;
            case "Quick steps": TabFilters.IsChecked = true; SubSteps.IsChecked = true; break;
            case "Encryption": TabCrypto.IsChecked = true; break;
            case "Calendar & Contacts": TabDav.IsChecked = true; break;
        }
    }

    void SubTab_Changed(object? sender, RoutedEventArgs e)
    {
        if (FiltersPane is null || QuickTextPane is null || SignaturesPane is null) return;
        SyncSignatures();
        SignaturesPane.IsVisible = SubSignatures.IsChecked == true;
        FiltersPane.IsVisible = SubFilters.IsChecked == true;
        StepsPane.IsVisible = SubSteps.IsChecked == true;
        ColorsPane.IsVisible = SubColors.IsChecked == true;
        SearchesPane.IsVisible = SubSearches.IsChecked == true;
        TemplatesPane.IsVisible = SubTemplates.IsChecked == true;
        QuickTextPane.IsVisible = SubQuickText.IsChecked == true;
    }

    void Tab_Changed(object? sender, RoutedEventArgs e)
    {
        if (PageAccounts is null) return;
        SyncSignatures();
        PageAccounts.IsVisible = TabAccounts.IsChecked == true;
        PageDav.IsVisible = TabDav.IsChecked == true;
        PageCrypto.IsVisible = TabCrypto.IsChecked == true;
        if (sender == TabDav && TabDav.IsChecked == true) LoadDav();
        if (sender == TabCrypto && TabCrypto.IsChecked == true) { LoadKeys(); BuildAutocrypt(); }
        PageFilters.IsVisible = TabFilters.IsChecked == true;
        PageSenders.IsVisible = TabSenders.IsChecked == true;
        PagePrivacy.IsVisible = TabPrivacy.IsChecked == true;
        PageGeneral.IsVisible = TabGeneral.IsChecked == true;
        PageQuick.IsVisible = TabQuick.IsChecked == true;
        PageLook.IsVisible = TabLook.IsChecked == true;
        if (sender is RadioButton { IsChecked: true })
            foreach (var page in new Control[] { PageAccounts, PageDav, PageCrypto, PageFilters, PageSenders, PagePrivacy, PageGeneral, PageQuick, PageLook })
                if (page.IsVisible) Motion.Enter(page, dx: 12, dy: 0);
    }

    // ---------- accounts ----------

    void AccountList_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (AccountList.SelectedItem is Account a) Edit(a); }

    static void Select(ComboBox box, object value) => box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => c.Value.Equals(value));
    static T Chosen<T>(ComboBox box, T fallback) => box.SelectedItem is Choice { Value: T v } ? v : fallback;

    void Edit(Account a)
    {
        account = a;
        AccountForm.IsEnabled = true;
        AEmail.Text = a.Email; ADisplay.Text = a.DisplayName; AName.Text = a.Name; APassword.Text = a.Password ?? "";
        googleToken = a.Auth == "google" ? a.Password : null;
        AKind.SelectedIndex = a.Kind switch { "pop3" => 1, "local" => 2, _ => 0 };
        AInHost.Text = a.InHost; AInPort.Text = a.InPort.ToString(); Select(AInSec, a.InSec); AUser.Text = a.User;
        AOutHost.Text = a.OutHost; AOutPort.Text = a.OutPort.ToString(); Select(AOutSec, a.OutSec); AOutUser.Text = a.OutUser;
        ALeave.IsChecked = a.LeaveOnServer;
        AEvery.Text = a.SyncMinutes > 0 ? a.SyncMinutes.ToString() : "";
        SetPicker(ASigNew, a.SignatureNew); SetPicker(ASigReply, a.SignatureReply);
        AAutoCc.Text = a.AutoCc; AAutoBcc.Text = a.AutoBcc;
        GoogleOffer(this, null!);   // a new account's empty boxes may not have changed
        AccountStatus.Text = DetectStatus.Text = "";
        aliases = [.. a.Aliases.Select(x => new Identity { Name = x.Name, Email = x.Email, Signature = x.Signature, SignatureNew = x.SignatureNew, SignatureReply = x.SignatureReply, ReplyTo = x.ReplyTo })];
        BuildAliases();
    }

    // ---------- identities: the other addresses an account sends from ----------

    /// <summary>Sending without the approval dialog: the user says yes to it once, here, as it is ticked.</summary>
    async void McpSendUnasked_Click(object? sender, RoutedEventArgs e)
    {
        if (McpSendUnasked.IsChecked == true && !await Dialogs.Confirm(this, T("AI clients will send mail in your name without showing it to you first. Only allow this for AI clients you trust. Allow it?"), T("Allow"), danger: true)) McpSendUnasked.IsChecked = false;
    }

    void AddAlias_Click(object? sender, RoutedEventArgs e)
    {
        aliases.Add(new Identity { Name = (ADisplay.Text ?? "").Trim(), SignatureNew = Picked(ASigNew), SignatureReply = Picked(ASigReply) });   // starts with the account's signatures
        BuildAliases();
        if (AliasList.Children.LastOrDefault() is Control last) Dispatcher.UIThread.Post(() => last.BringIntoView(), DispatcherPriority.Loaded);
    }

    /// <summary>One card per identity: name, address, Reply-To and its two signatures, edited in place.</summary>
    void BuildAliases()
    {
        AliasList.Children.Clear();
        foreach (var x in aliases)
        {
            TextBox Box(string text, Action<string> set)
            {
                var b = new TextBox { Text = text, MinHeight = 32 };
                b.TextChanged += (_, _) => set(b.Text ?? "");
                return b;
            }
            StackPanel Field(string label, Control box) { var p = new StackPanel(); p.Children.Add(new TextBlock { Text = label, Classes = { "label" } }); p.Children.Add(box); return p; }
            var allow = new TextBlock { Classes = { "hint" }, Margin = new Thickness(2, -4, 0, 10) };
            void Allow() { allow.Text = x.Email.Contains('@') ? T("Your mail server must allow sending from {0}.", x.Email.Trim()) : ""; allow.IsVisible = allow.Text.Length > 0; }
            var email = Box(x.Email, v => { x.Email = v; Allow(); });
            Allow();
            var names = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
            var nameField = Field(T("Name"), Box(x.Name, v => x.Name = v));
            var emailField = Field(T("Email address"), email);
            Grid.SetColumn(emailField, 2);
            names.Children.Add(nameField); names.Children.Add(emailField);
            var fields = new StackPanel();
            fields.Children.Add(names);
            fields.Children.Add(allow);
            fields.Children.Add(Field(T("Reply-To (optional)"), Box(x.ReplyTo, v => x.ReplyTo = v)));
            ComboBox Pick(string id, Action<string> set)
            {
                var b = new ComboBox();
                SetPicker(b, id);
                b.SelectionChanged += (_, _) => { if (b.SelectedItem is Choice { Value: string v }) set(v); };
                return b;
            }
            var sigs = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
            var sigNew = Field(T("Signature for new messages"), Pick(x.SignatureNew, v => x.SignatureNew = v));
            var sigReply = Field(T("Signature for replies and forwards"), Pick(x.SignatureReply, v => x.SignatureReply = v));
            Grid.SetColumn(sigReply, 2);
            sigs.Children.Add(sigNew); sigs.Children.Add(sigReply);
            fields.Children.Add(sigs);
            var remove = new Button { Content = Icons.Delete, Classes = { "icon" }, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 14, 0, 0) };
            ToolTip.SetTip(remove, T("Remove"));
            Avalonia.Automation.AutomationProperties.SetName(remove, T("Remove"));
            remove.Click += (_, _) => { aliases.Remove(x); BuildAliases(); };
            DockPanel.SetDock(remove, Dock.Right);
            var row = new DockPanel();
            row.Children.Add(remove);
            row.Children.Add(fields);
            var card = new Border { Child = row, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 6, 2), Margin = new Thickness(0, 0, 0, 10) };
            card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Well"));
            AliasList.Children.Add(card);
        }
    }

    /// <summary>The identities as typed, or null (and the form says why) when an address doesn't parse. Empty cards are dropped.</summary>
    List<Identity>? ReadAliases()
    {
        var list = new List<Identity>();
        foreach (var x in aliases)
        {
            var email = x.Email.Trim();
            var replyTo = x.ReplyTo.Trim();
            if (email.Length == 0 && x.Name.Trim().Length == 0 && replyTo.Length == 0) continue;
            if (!email.Contains('@') || !MailboxAddress.TryParse(email, out _)) { AccountStatus.Text = T("This address doesn't look right: {0}", email); return null; }
            if (replyTo.Length > 0 && !InternetAddressList.TryParse(replyTo, out _)) { AccountStatus.Text = T("This address doesn't look right: {0}", replyTo); return null; }
            list.Add(new Identity { Name = x.Name.Trim(), Email = email, ReplyTo = replyTo, Signature = x.Signature, SignatureNew = x.SignatureNew, SignatureReply = x.SignatureReply });
        }
        return list;
    }

    void AddAccount_Click(object? sender, RoutedEventArgs e)
    {
        AccountList.SelectedItem = null;
        Edit(new Account());
        AEmail.Focus();
    }

    string KindChosen => (AKind.SelectedItem as ComboBoxItem)?.Tag as string ?? "imap";

    void AKind_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ALeave is null) return;
        var kind = KindChosen;
        ALeave.IsVisible = kind == "pop3";
        ServerFields.IsVisible = SaveNoCheck.IsVisible = IdentitiesBox.IsVisible = kind != "local";
        SaveAccountButton.Content = kind == "local" ? T("Save") : T("Check and save");
        if (kind == "pop3" && AInPort.Text is "993" or "143") AInPort.Text = "995";
        if (kind == "imap" && AInPort.Text is "995" or "110") AInPort.Text = "993";
    }

    async void Detect_Click(object? sender, RoutedEventArgs e)
    {
        var email = (AEmail.Text ?? "").Trim();
        if (!email.Contains('@')) { DetectStatus.Text = T("Write the email address first."); return; }
        DetectStatus.Text = T("Looking…");
        var found = await Autoconfig.Find(email, CancellationToken.None);
        AKind.SelectedIndex = found.Kind == "pop3" ? 1 : 0;
        AInHost.Text = found.InHost; AInPort.Text = found.InPort.ToString(); Select(AInSec, found.InSec); AUser.Text = found.User;
        AOutHost.Text = found.OutHost; AOutPort.Text = found.OutPort.ToString(); Select(AOutSec, found.OutSec); AOutUser.Text = found.OutUser;
        if ((AName.Text ?? "").Length == 0) AName.Text = email;
        DetectStatus.Text = T("Settings found.");
    }

    // After Sign in with Google the password box holds Google's refresh token; the account is a Google one while it is still there.
    string? googleToken;

    void GoogleOffer(object? sender, TextChangedEventArgs e) => AGoogle.IsVisible = GoogleAuth.Offered(AEmail.Text ?? "", AInHost.Text ?? "");

    async void AGoogle_Click(object? sender, RoutedEventArgs e)
    {
        var email = (AEmail.Text ?? "").Trim();
        if (!email.Contains('@')) { DetectStatus.Text = T("Write the email address first."); return; }
        AGoogle.IsEnabled = false;
        DetectStatus.Text = T("Your browser has opened: sign in to Google there.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            APassword.Text = googleToken = await GoogleAuth.SignIn(email, Desktop.Open, cts.Token);
            if ((AInHost.Text ?? "").Trim().Length == 0)
            {
                AKind.SelectedIndex = 0;
                AInHost.Text = "imap.gmail.com"; AInPort.Text = "993"; Select(AInSec, Sec.Ssl); AUser.Text = email;
                AOutHost.Text = "smtp.gmail.com"; AOutPort.Text = "465"; Select(AOutSec, Sec.Ssl);
            }
            if ((AName.Text ?? "").Length == 0) AName.Text = email;
            DetectStatus.Text = T("Signed in with Google.");
            Activate();
        }
        catch (MailKit.Security.AuthenticationException ex) { DetectStatus.Text = ex.Message; }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException) { DetectStatus.Text = T("Google didn't sign you in: {0}", ex.Message); }
        AGoogle.IsEnabled = true;
    }

    Account? ReadForm()
    {
        if (account is null) return null;
        var kind = KindChosen;
        var email = (AEmail.Text ?? "").Trim();
        if (kind != "local")
        {
            if (!email.Contains('@') || !MimeKit.MailboxAddress.TryParse(email, out _)) { AccountStatus.Text = T("That email address doesn't look right."); return null; }
            if ((AInHost.Text ?? "").Trim().Length == 0 || (AOutHost.Text ?? "").Trim().Length == 0) { AccountStatus.Text = T("Fill in both servers, or use Find server settings."); return null; }
            if (!int.TryParse(AInPort.Text, out var ip) || ip is < 1 or > 65535 || !int.TryParse(AOutPort.Text, out var op) || op is < 1 or > 65535) { AccountStatus.Text = T("Ports are numbers from 1 to 65535."); return null; }
        }
        int every = 0;
        if ((AEvery.Text ?? "").Trim().Length > 0 && (!int.TryParse(AEvery.Text!.Trim(), out every) || every is < 1 or > 1440)) { AccountStatus.Text = T("Minutes are a number from 1 to 1440."); return null; }
        var identities = kind == "local" ? account.Aliases : ReadAliases();
        if (identities is null) return null;
        var user = (AUser.Text ?? "").Trim();
        foreach (var box in new[] { AAutoCc, AAutoBcc })
            if ((box.Text ?? "").Trim() is { Length: > 0 } list && (!MimeKit.InternetAddressList.TryParse(list.Replace(';', ','), out var parsed) || parsed.Mailboxes.Any(x => !x.Address.Contains('@'))))
            { AccountStatus.Text = T("This address doesn't look right: {0}", list); return null; }
        var a = new Account
        {
            UseSmime = account.UseSmime, SmimeSecret = account.SmimeSecret, Paused = account.Paused, Color = account.Color,   // set elsewhere, kept
            AutoCc = (AAutoCc.Text ?? "").Trim(), AutoBcc = (AAutoBcc.Text ?? "").Trim(),
            Id = account.Id, Kind = kind, Email = email, DisplayName = (ADisplay.Text ?? "").Trim(), Name = (AName.Text ?? "").Trim(),
            InHost = (AInHost.Text ?? "").Trim(), InPort = int.TryParse(AInPort.Text, out var p1) ? p1 : 993, InSec = Chosen(AInSec, Sec.Ssl), User = user.Length > 0 ? user : email,
            OutHost = (AOutHost.Text ?? "").Trim(), OutPort = int.TryParse(AOutPort.Text, out var p2) ? p2 : 465, OutSec = Chosen(AOutSec, Sec.Ssl), OutUser = (AOutUser.Text ?? "").Trim(),
            LeaveOnServer = ALeave.IsChecked == true, SyncMinutes = every, Signature = account.Signature,
            SignatureNew = Picked(ASigNew), SignatureReply = Picked(ASigReply),
            Aliases = identities, Autocrypt = account.Autocrypt,
        };
        a.Password = APassword.Text;
        if (googleToken is not null && APassword.Text == googleToken) a.Auth = "google";
        return a;
    }

    async void SaveAccount_Click(object? sender, RoutedEventArgs e) => await Save(check: true);
    async void SaveAccountNoCheck_Click(object? sender, RoutedEventArgs e) => await Save(check: false);

    async Task Save(bool check)
    {
        if (ReadForm() is not { } a) return;
        if (Mailer.Unencrypted(a) && !await Dialogs.Confirm(this, T("This account's connection isn't encrypted: your password and your mail can be read by anyone on the network. Choose SSL/TLS or STARTTLS unless you are sure."), T("Continue"), danger: true)) return;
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
        AccountList.ItemsSource = s.Accounts.ToList();
        AccountList.SelectedItem = a;
        AccountStatus.Text = T("Saved.");
    }

    void AccountUp_Click(object? sender, RoutedEventArgs e) => MoveAccount(-1);
    void AccountDown_Click(object? sender, RoutedEventArgs e) => MoveAccount(1);

    /// <summary>The accounts' order, here and in the sidebar. Saved at once, as adding and removing one are.</summary>
    void MoveAccount(int by)
    {
        if (AccountList.SelectedItem is not Account a) return;
        int i = s.Accounts.IndexOf(a), j = i + by;
        if (i < 0 || j < 0 || j >= s.Accounts.Count) return;
        (s.Accounts[i], s.Accounts[j]) = (s.Accounts[j], s.Accounts[i]);
        s.Save();
        Store.Touch(0);
        AccountList.ItemsSource = s.Accounts.ToList();
        AccountList.SelectedItem = a;
    }

    async void SendToPhone_Click(object? sender, RoutedEventArgs e) => await Dialogs.SendToPhone(this, s);

    async void RemoveAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (AccountList.SelectedItem is not Account a) return;
        if (!await Dialogs.Confirm(this, a.Kind != "imap"
                ? T("Remove {0}? Its mail stays on the server, but the copy on this computer is deleted. For POP or local folders that is the only copy.", a.Title)
                : T("Remove {0}? Its mail stays on the server, but the copy on this computer is deleted.", a.Title), T("Remove"), danger: true)) return;
        Mailer.Stop(a.Id);
        Store.DeleteAccount(a.Id);
        LinuxSecrets.Forget(a.Id);
        s.Accounts.Remove(a);
        s.Rules.RemoveAll(r => r.AccountId == a.Id);
        s.Save();
        Store.Touch(0);
        AccountList.ItemsSource = s.Accounts.ToList();
        RuleList.ItemsSource = s.Rules.ToList();
        AccountForm.IsEnabled = false;
    }

    // ---------- filters ----------

    void RuleList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        rule = RuleList.SelectedItem as Rule;
        RuleForm.IsVisible = rule is not null;
        if (rule is null) return;
        loadingRule = true;
        RName.Text = rule.Name;
        RAccount.SelectedItem = RAccount.Items.OfType<Choice>().FirstOrDefault(c => (string)c.Value == (rule.AccountId ?? ""));
        RAll.IsChecked = rule.MatchAll;
        RAny.IsChecked = !rule.MatchAll;
        BuildRows();
        loadingRule = false;
    }

    /// <summary>A filter's folder, picked from a menu: the accounts, then each one's folders nested (as Thunderbird does).</summary>
    Button FolderButton(RuleAction a)
    {
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var arrow = new TextBlock { Text = Icons.ChevronDown, Classes = { "icon" }, FontSize = 12, Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(arrow, Dock.Right);
        var b = new Button { Classes = { "pill" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 8, 10), Content = new DockPanel { Children = { arrow, text } } };
        Avalonia.Automation.AutomationProperties.SetName(b, T("Folder"));
        void Show()
        {
            var shown = folderChoices.FirstOrDefault(c => (string)c.Value == a.Value)?.Text;
            text.Text = shown ?? T("Folder");
            text.Opacity = shown is null ? 0.6 : 1;
            ToolTip.SetTip(b, shown);
        }
        Show();
        b.Click += (_, _) =>
        {
            var folders = Store.Folders().Select(f => (f.Account, f.Path)).ToList();
            List<FolderPick> roots = [];
            MenuItem? Item(FolderPick p)
            {
                var item = new MenuItem { Header = p.Name.Replace("_", "__") };
                void Mark(MenuItem m) { if (p.Value is not null && p.Value == a.Value) m.Icon = new TextBlock { Text = Icons.Checkmark, Classes = { "icon" } }; }
                void Choose(object? o, RoutedEventArgs x) { a.Value = p.Value!; Show(); }
                if (p.Children.Count == 0) { if (p.Value is null) return null; Mark(item); item.Click += Choose; return item; }
                // A folder that has folders inside is itself the first choice of its own menu.
                if (p.Value is not null)
                {
                    var self = new MenuItem { Header = p.Name.Replace("_", "__") };
                    Mark(self);
                    self.Click += Choose;
                    item.Items.Add(self);
                    item.Items.Add(new Separator());
                }
                foreach (var c in p.Children) if (Item(c) is { } child) item.Items.Add(child);
                // A new folder, in this account or inside this folder (not under a level that is no folder, like "[Gmail]").
                bool root = p.Value is null && roots.Contains(p);
                if (root || p.Value is not null)
                {
                    var add = new MenuItem { Header = T("New folder…") };
                    add.Click += async (_, _) =>
                    {
                        if (await Dialogs.Input(this, T("New folder…").TrimEnd('…'), T("Folder name")) is not { } name || s.Accounts.FirstOrDefault(x => x.Id == p.Account) is not { } account) return;
                        var (value, error) = await Mailer.CreateFolder(account, root ? null : p.Value![(p.Account.Length + 1)..], name);
                        if (value is null) { await Dialogs.Tell(this, error ?? ""); return; }
                        if (!folderChoices.Any(c => (string)c.Value == value)) folderChoices.Add(new Choice($"{account.Title} › {value[(account.Id.Length + 1)..]}", value));
                        a.Value = value;
                        Show();
                    };
                    item.Items.Add(new Separator());
                    item.Items.Add(add);
                }
                return item;
            }
            roots = FolderPick.Tree(s.Accounts.Select(x => (x.Id, x.Title)), folders, id => Store.Get("delim." + id) ?? "/");
            var items = roots.Select(Item).OfType<Control>().ToList();
            if (items.Count > 0) new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedLeft }.ShowAt(b);
        };
        return b;
    }

    static ComboBox Combo(IEnumerable<Choice> items, object value, double width, Action<object> set)
    {
        var box = new ComboBox { ItemsSource = items.ToList(), Width = width, Margin = new Thickness(0, 0, 8, 10) };
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => c.Value.Equals(value));
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is Choice c) set(c.Value); };
        return box;
    }

    static Button RemoveButton(Action remove, Action rebuild)
    {
        var b = new Button { Content = Icons.Dismiss, Classes = { "icon" }, Margin = new Thickness(6, 0, 0, 10) };
        ToolTip.SetTip(b, T("Remove"));
        Avalonia.Automation.AutomationProperties.SetName(b, T("Remove"));
        b.Click += (_, _) => { remove(); rebuild(); };
        return b;
    }

    /// <summary>The rule's conditions and actions as rows of pickers, rebuilt whenever one is added, removed or changes kind.</summary>
    void BuildRows()
    {
        if (rule is null) return;
        CondRows(CondList, rule.Conds, Fields, BuildRows);
        ActRows(ActList, rule.Actions, Acts, BuildRows);
    }

    /// <summary>
    /// Condition rows (filters, colour rules): field, test, value. A yes/no field (attachments, unread, starred) has only
    /// is / isn't; a tag test that is exact picks one of the tags.
    /// </summary>
    static void CondRows(StackPanel host, List<Cond> conds, Choice[] fields, Action rebuild)
    {
        host.Children.Clear();
        foreach (var c in conds)
        {
            if (IsFlag(c.Field) && c.Op is not (Op.Is or Op.IsNot)) c.Op = c.Op == Op.NotContains ? Op.IsNot : Op.Is;   // the same meaning, said the way the picker can show it
            var row = new DockPanel();
            var remove = RemoveButton(() => conds.Remove(c), rebuild);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var field = Combo(fields, c.Field, 140, v =>
            {
                bool wasFlag = IsFlag(c.Field), wasTag = c.Field == Field.Tags;
                c.Field = (Field)v;
                if (IsFlag(c.Field) != wasFlag || (c.Field == Field.Tags) != wasTag) Avalonia.Threading.Dispatcher.UIThread.Post(rebuild);
            });
            var op = Combo(IsFlag(c.Field) ? YesNo : Ops, c.Op, 150, v => { c.Op = (Op)v; if (c.Field == Field.Tags) Avalonia.Threading.Dispatcher.UIThread.Post(rebuild); });
            DockPanel.SetDock(field, Dock.Left); DockPanel.SetDock(op, Dock.Left);
            row.Children.Add(field); row.Children.Add(op);
            if (IsFlag(c.Field)) row.Children.Add(new Panel());
            else if (c.Field == Field.Tags && c.Op is Op.Is or Op.IsNot)
            {
                var pick = Combo(TagChoices, c.Value, double.NaN, v => c.Value = (string)v);
                pick.HorizontalAlignment = HorizontalAlignment.Stretch;
                row.Children.Add(pick);
            }
            else
            {
                var value = new TextBox { Text = c.Value };
                value.TextChanged += (_, _) => c.Value = value.Text ?? "";
                row.Children.Add(value);
            }
            host.Children.Add(row);
        }
    }

    /// <summary>Action rows (filters, Quick Steps): what, and the folder or tag it needs.</summary>
    void ActRows(StackPanel host, List<RuleAction> acts, Choice[] kinds, Action rebuild)
    {
        host.Children.Clear();
        foreach (var a in acts)
        {
            var row = new DockPanel();
            var remove = RemoveButton(() => acts.Remove(a), rebuild);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var kind = Combo(kinds, a.Kind, 180, v => { a.Kind = (Act)v; Avalonia.Threading.Dispatcher.UIThread.Post(rebuild); });
            DockPanel.SetDock(kind, Dock.Left);
            row.Children.Add(kind);
            if (a.Kind is Act.Move or Act.Copy) row.Children.Add(FolderButton(a));
            else if (a.Kind == Act.Tag) { var pick = Combo(TagChoices, a.Value, double.NaN, v => a.Value = (string)v); pick.HorizontalAlignment = HorizontalAlignment.Stretch; row.Children.Add(pick); }
            else if (a.Kind == Act.CronJob)
            {
                // A box one can also type in: it shows the job's name and keeps its id.
                var jobs = Family.CronJobs();
                var pick = new AutoCompleteBox { ItemsSource = jobs.Select(j => j.Name).ToList(), Text = Family.JobName(a.Value), MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.ContainsOrdinal, Margin = new Thickness(0, 0, 8, 10) };
                Avalonia.Automation.AutomationProperties.SetName(pick, T("Cron Labs job"));
                ToolTip.SetTip(pick, T("A job from Cron Labs, by its name"));
                pick.TextChanged += (_, _) => a.Value = jobs.FirstOrDefault(j => j.Name == pick.Text).Id ?? (pick.Text ?? "").Trim();
                row.Children.Add(pick);
            }
            else row.Children.Add(new Panel());
            host.Children.Add(row);
        }
    }

    void RName_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (rule is null || loadingRule) return;
        rule.Name = RName.Text ?? "";
        var keep = rule;
        RuleList.ItemsSource = s.Rules.ToList();
        RuleList.SelectedItem = keep;
    }

    void RAccount_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (rule is null || loadingRule) return;
        rule.AccountId = RAccount.SelectedItem is Choice { Value: string id } && id.Length > 0 ? id : null;
    }

    void RMatch_Changed(object? sender, RoutedEventArgs e) { if (rule is not null && !loadingRule) rule.MatchAll = RAll.IsChecked == true; }

    void AddRule_Click(object? sender, RoutedEventArgs e)
    {
        var r = new Rule { Conds = [new Cond()], Actions = [new RuleAction { Kind = Act.MarkRead }] };
        s.Rules.Add(r);
        RuleList.ItemsSource = s.Rules.ToList();
        RuleList.SelectedItem = r;
        RName.Focus();
        RName.SelectAll();
    }

    /// <summary>The filters selected in the list (Ctrl or Shift and click for several) become one, where the first of them stood.</summary>
    void MergeRules_Click(object? sender, RoutedEventArgs e)
    {
        var chosen = RuleList.SelectedItems?.OfType<Rule>().ToList() ?? [];
        var picked = s.Rules.Where(chosen.Contains).ToList();   // in the order they run
        var (merged, why) = Filters.Merge(picked);
        if (merged is null) { RunRulesStatus.Text = picked.Count < 2 ? why : T("These filters can't be merged. {0}", why ?? ""); return; }
        int at = s.Rules.IndexOf(picked[0]);
        s.Rules.RemoveAll(picked.Contains);
        s.Rules.Insert(at, merged);
        RuleList.ItemsSource = s.Rules.ToList();
        RuleList.SelectedItem = merged;
        RunRulesStatus.Text = N(picked.Count, "{0} filter merged into one.", "{0} filters merged into one.");
    }

    void RemoveRule_Click(object? sender, RoutedEventArgs e)
    {
        if (rule is null) return;
        s.Rules.Remove(rule);
        RuleList.ItemsSource = s.Rules.ToList();
    }

    /// <summary>
    /// Filters from Thunderbird: the accounts of its profiles that are also here, each with its own filter file, then
    /// any msgFilterRules.dat, for an account picked here (a Thunderbird filter belongs to one account).
    /// </summary>
    void ImportRules_Click(object? sender, RoutedEventArgs e)
    {
        var items = new List<Control>();
        foreach (var f in Import.ThunderbirdFilterFiles())
        {
            if (s.Accounts.FirstOrDefault(a => Import.Same(a, f.Account)) is not { } here) continue;
            var item = new MenuItem { Header = "Thunderbird: " + here.Title };
            item.Click += async (_, _) => await ImportRules(f.FiltersFile!, here);
            items.Add(item);
        }
        var pick = new MenuItem { Header = T("Thunderbird filter file (msgFilterRules.dat)…"), IsEnabled = s.Accounts.Count > 0 };
        async Task Pick(Account target)
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("Import filters"),
                FileTypeFilter = [new FilePickerFileType(T("Thunderbird filters")) { Patterns = ["msgFilterRules.dat", "*.dat"] }, FilePickerFileTypes.All],
            });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is { } file) await ImportRules(file, target);
        }
        if (s.Accounts.Count == 1) pick.Click += async (_, _) => await Pick(s.Accounts[0]);
        else
            foreach (var a in s.Accounts)
            {
                var item = new MenuItem { Header = a.Title };
                item.Click += async (_, _) => await Pick(a);
                pick.Items.Add(item);
            }
        items.Add(pick);
        new MenuFlyout { ItemsSource = items, Placement = PlacementMode.TopEdgeAlignedLeft }.ShowAt(ImportRulesButton);
    }

    async Task ImportRules(string file, Account target)
    {
        var (rules, skipped) = Import.ThunderbirdFilters(file, target, s);
        if (rules.Count + skipped.Count == 0) { await Dialogs.Tell(this, T("No filters to import.")); return; }
        if (!await Dialogs.ShowText(this, T("Import filters"), Import.FilterReport(rules, skipped), rules.Count > 0 ? T("Import") : null)) return;
        s.Rules.AddRange(rules);
        RuleList.ItemsSource = s.Rules.ToList();
        RuleList.SelectedItem = rules[0];
    }

    /// <summary>The filters as they stand in this window, on the mail already in every account's inbox.</summary>
    async void RunRules_Click(object? sender, RoutedEventArgs e)
    {
        RunRulesButton.IsEnabled = false;
        RunRulesStatus.Text = T("Running…");
        int n = 0;
        foreach (var inbox in Store.Folders().Where(f => f.Role == "inbox")) n += await Mailer.RunFilters(inbox.Id, s.Rules);
        RunRulesStatus.Text = n == 0 ? T("No filter matched.") : N(n, "Filters applied to {0} message.", "Filters applied to {0} messages.");
        RunRulesButton.IsEnabled = true;
    }

    void RuleUp_Click(object? sender, RoutedEventArgs e) => MoveRule(-1);
    void RuleDown_Click(object? sender, RoutedEventArgs e) => MoveRule(1);

    void MoveRule(int by)
    {
        if (rule is null) return;
        int i = s.Rules.IndexOf(rule), j = i + by;
        if (j < 0 || j >= s.Rules.Count) return;
        (s.Rules[i], s.Rules[j]) = (s.Rules[j], s.Rules[i]);
        var keep = rule;
        RuleList.ItemsSource = s.Rules.ToList();
        RuleList.SelectedItem = keep;
    }

    void AddCond_Click(object? sender, RoutedEventArgs e) { rule?.Conds.Add(new Cond()); BuildRows(); }
    void AddAct_Click(object? sender, RoutedEventArgs e) { rule?.Actions.Add(new RuleAction()); BuildRows(); }

    /// <summary>Moves an item of a settings list up or down, keeping it chosen in its ListBox.</summary>
    static void MoveIn<TItem>(List<TItem> list, TItem? item, int by, ListBox box) where TItem : class
    {
        if (item is null) return;
        int i = list.IndexOf(item), j = i + by;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        box.ItemsSource = list.ToList();
        box.SelectedItem = item;
    }

    /// <summary>A name was typed: the list shows it (its items aren't observable), the item stays chosen.</summary>
    static void Relist<TItem>(List<TItem> list, TItem item, ListBox box)
    {
        box.ItemsSource = list.ToList();
        box.SelectedItem = item;
    }

    // ---------- quick steps ----------

    void StepList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        step = StepList.SelectedItem as QuickStep;
        StepForm.IsVisible = step is not null;
        if (step is null) return;
        loadingTool = true;
        StepName.Text = step.Name;
        BuildStepRows();
        loadingTool = false;
    }

    void BuildStepRows() { if (step is not null) ActRows(StepActList, step.Actions, StepActs, BuildStepRows); }

    void StepName_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (step is null || loadingTool) return;
        step.Name = StepName.Text ?? "";
        Relist(s.QuickSteps, step, StepList);
    }

    void AddStep_Click(object? sender, RoutedEventArgs e)
    {
        var q = new QuickStep { Actions = [new RuleAction { Kind = Act.MarkRead }] };
        s.QuickSteps.Add(q);
        Relist(s.QuickSteps, q, StepList);
        StepName.Focus();
        StepName.SelectAll();
    }

    void RemoveStep_Click(object? sender, RoutedEventArgs e)
    {
        if (step is null) return;
        s.QuickSteps.Remove(step);
        StepList.ItemsSource = s.QuickSteps.ToList();
    }

    void StepUp_Click(object? sender, RoutedEventArgs e) => MoveIn(s.QuickSteps, step, -1, StepList);
    void StepDown_Click(object? sender, RoutedEventArgs e) => MoveIn(s.QuickSteps, step, 1, StepList);
    void AddStepAct_Click(object? sender, RoutedEventArgs e) { step?.Actions.Add(new RuleAction()); BuildStepRows(); }

    // ---------- color rules ----------

    void ColorList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        colorRule = ColorList.SelectedItem as ColorRule;
        ColorForm.IsVisible = colorRule is not null;
        if (colorRule is null) return;
        loadingTool = true;
        ColorName.Text = colorRule.Name;
        ColorAll.IsChecked = colorRule.MatchAll;
        ColorAny.IsChecked = !colorRule.MatchAll;
        BuildSwatches();
        BuildColorRows();
        loadingTool = false;
    }

    void BuildColorRows() { if (colorRule is not null) CondRows(ColorCondList, colorRule.Conds, ColorFields, BuildColorRows); }

    void BuildSwatches()
    {
        if (colorRule is null) ColorSwatches.Children.Clear();
        else Swatches(ColorSwatches, RuleColors, colorRule.Color, Brushes.White, hex => { colorRule.Color = hex; BuildSwatches(); Relist(s.ColorRules, colorRule, ColorList); });
    }

    void BuildLabelPicker() =>
        Swatches(LabelPicker, FolderLabel.Colors.Select(c => (c.Hex, T(c.Name))), FolderLabel.Of(s), Brushes.Black, hex => { s.FolderLabelColor = hex; s.Save(); AppTheme.Apply(s.Theme); BuildLabelPicker(); });

    /// <summary>Colours to pick from, the chosen one ringed and ticked.</summary>
    static void Swatches(Panel into, IEnumerable<(string Hex, string Name)> colors, string chosen, IBrush tick, Action<string> pick)
    {
        into.Children.Clear();
        var accent = Application.Current!.FindResource(Application.Current!.ActualThemeVariant, "Accent") as IBrush;
        foreach (var (hex, name) in colors)
        {
            bool on = chosen.Equals(hex, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.Parse(hex)),
                Child = on ? new TextBlock { Text = Icons.Checkmark, Classes = { "icon" }, FontSize = 13, Foreground = tick, HorizontalAlignment = HorizontalAlignment.Center } : null,
            };
            var ring = new Border { Child = dot, Padding = new Thickness(2), CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2), BorderBrush = on ? accent : Brushes.Transparent };
            var b = new Button { Content = ring, Margin = new Thickness(0, 0, 6, 6), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
            ToolTip.SetTip(b, name);
            Avalonia.Automation.AutomationProperties.SetName(b, name);
            b.Click += (_, _) => pick(hex);
            into.Children.Add(b);
        }
    }

    void ColorName_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (colorRule is null || loadingTool) return;
        colorRule.Name = ColorName.Text ?? "";
        Relist(s.ColorRules, colorRule, ColorList);
    }

    void ColorMatch_Changed(object? sender, RoutedEventArgs e) { if (colorRule is not null && !loadingTool) colorRule.MatchAll = ColorAll.IsChecked == true; }

    void AddColor_Click(object? sender, RoutedEventArgs e)
    {
        var r = new ColorRule { Name = T("New color rule"), Conds = [new Cond { Field = Field.From, Op = Op.Contains }] };
        s.ColorRules.Add(r);
        Relist(s.ColorRules, r, ColorList);
        ColorName.Focus();
        ColorName.SelectAll();
    }

    void RemoveColor_Click(object? sender, RoutedEventArgs e)
    {
        if (colorRule is null) return;
        s.ColorRules.Remove(colorRule);
        ColorList.ItemsSource = s.ColorRules.ToList();
    }

    void ColorUp_Click(object? sender, RoutedEventArgs e) => MoveIn(s.ColorRules, colorRule, -1, ColorList);
    void ColorDown_Click(object? sender, RoutedEventArgs e) => MoveIn(s.ColorRules, colorRule, 1, ColorList);
    void AddColorCond_Click(object? sender, RoutedEventArgs e) { colorRule?.Conds.Add(new Cond()); BuildColorRows(); }

    // ---------- saved searches ----------

    void SearchList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        search = SearchList.SelectedItem as SavedSearch;
        SearchForm.IsVisible = search is not null;
        if (search is null) return;
        loadingTool = true;
        SearchName.Text = search.Name;
        SearchQuery.Text = search.Query;
        Select(SearchAccount, search.AccountId ?? "");
        FillSearchFolders();
        SearchUnread.IsChecked = search.Quick.HasFlag(Store.Quick.Unread);
        SearchStarred.IsChecked = search.Quick.HasFlag(Store.Quick.Flagged);
        SearchAttach.IsChecked = search.Quick.HasFlag(Store.Quick.Attachments);
        loadingTool = false;
    }

    /// <summary>One folder of the chosen account (or of any, for every account), or all of them.</summary>
    void FillSearchFolders()
    {
        if (search is null) return;
        var acc = search.AccountId;
        var choices = folderChoices.Where(c => acc is null || ((string)c.Value).StartsWith(acc + "|", StringComparison.Ordinal)).Prepend(new Choice(T("Every folder"), "")).ToList();
        if (search.Folder is { } f && !choices.Any(c => (string)c.Value == f)) search.Folder = null;   // a folder of another account
        bool was = loadingTool;
        loadingTool = true;
        SearchFolder.ItemsSource = choices;
        Select(SearchFolder, search.Folder ?? "");
        loadingTool = was;
    }

    void SearchForm_Changed(object? sender, TextChangedEventArgs e)
    {
        if (search is null || loadingTool) return;
        search.Name = SearchName.Text ?? "";
        search.Query = (SearchQuery.Text ?? "").Trim();
        if (sender == SearchName) Relist(s.SavedSearches, search, SearchList);
    }

    void SearchAccount_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (search is null || loadingTool) return;
        search.AccountId = SearchAccount.SelectedItem is Choice { Value: string id } && id.Length > 0 ? id : null;
        FillSearchFolders();
    }

    void SearchFolder_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (search is null || loadingTool) return;
        search.Folder = SearchFolder.SelectedItem is Choice { Value: string f } && f.Length > 0 ? f : null;
    }

    void SearchQuick_Changed(object? sender, RoutedEventArgs e)
    {
        if (search is null || loadingTool) return;
        search.Quick = (SearchUnread.IsChecked == true ? Store.Quick.Unread : 0) | (SearchStarred.IsChecked == true ? Store.Quick.Flagged : 0) | (SearchAttach.IsChecked == true ? Store.Quick.Attachments : 0);
    }

    void AddSearch_Click(object? sender, RoutedEventArgs e)
    {
        var x = new SavedSearch();
        s.SavedSearches.Add(x);
        Relist(s.SavedSearches, x, SearchList);
        SearchName.Focus();
        SearchName.SelectAll();
    }

    void RemoveSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (search is null) return;
        s.SavedSearches.Remove(search);
        SearchList.ItemsSource = s.SavedSearches.ToList();
    }

    void SearchUp_Click(object? sender, RoutedEventArgs e) => MoveIn(s.SavedSearches, search, -1, SearchList);
    void SearchDown_Click(object? sender, RoutedEventArgs e) => MoveIn(s.SavedSearches, search, 1, SearchList);

    // ---------- senders: allowed and blocked ----------

    /// <summary>An address or "@domain" as typed, or null (and the box says why) when it is neither.</summary>
    static string? Entry(TextBox box)
    {
        var t = (box.Text ?? "").Trim();
        bool ok = t.StartsWith('@') ? t.Length > 3 && t.IndexOf('.', 1) > 1 && !t[1..].Contains('@') : t.Contains('@') && MimeKit.MailboxAddress.TryParse(t, out _);
        return ok ? t : null;
    }

    void AddAllowed_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(AllowedNew) is not { } entry) { AllowedNew.SelectAll(); AllowedNew.Focus(); return; }
        Screener.Approve(entry);   // allowed, and their held mail comes in
        AllowedNew.Text = "";
        AllowedList.ItemsSource = s.ScreenerAllowed.ToList();
    }

    async void LdapTest_Click(object? sender, RoutedEventArgs e)
    {
        (s.LdapUrl, s.LdapBase, s.LdapUser) = ((LdapUrl.Text ?? "").Trim(), (LdapBase.Text ?? "").Trim(), (LdapUser.Text ?? "").Trim());
        Ldap.SetPassword(s, LdapPassword.Text ?? "");
        s.Save();
        if (s.LdapUrl.Length == 0) return;
        try
        {
            var found = await Ldap.Search(s, "a", 5);
            await Dialogs.Tell(this, T("The directory answered: {0} found for a test search.", found.Count));
        }
        catch (Exception x) when (x is IOException or System.Net.Sockets.SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        { await Dialogs.Tell(this, x.Message); }
    }

    /// <summary>The out-of-office reply, kept on the server (Sieve).</summary>
    async void Vacation_Click(object? sender, RoutedEventArgs e)
    {
        if (s.Accounts.Where(a => a.Kind == "imap").ElementAtOrDefault(VacationAccount.SelectedIndex) is not { } a) return;
        bool on = (string?)((Control)sender!).Tag == "on";
        if (on && (VacationText.Text ?? "").Trim().Length == 0) { await Dialogs.Tell(this, T("Write the reply first.")); return; }
        s.VacationSubject = (VacationSubject.Text ?? "").Trim();
        s.VacationText = VacationText.Text ?? "";
        s.VacationOn.Remove(a.Id);
        if (on) s.VacationOn.Add(a.Id);
        var why = await Sieve.Update(s, a);
        if (why is not null) { s.VacationOn.Remove(a.Id); if (!on) s.VacationOn.Add(a.Id); }   // as it still is on the server
        await Dialogs.Tell(this, why ?? (on ? T("The out-of-office reply is on for {0}.", a.Email) : T("The out-of-office reply is off for {0}.", a.Email)));
    }

    void AddVip_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(VipNew) is not { } entry) { VipNew.SelectAll(); VipNew.Focus(); return; }
        if (!s.VipSenders.Contains(entry, StringComparer.OrdinalIgnoreCase)) s.VipSenders.Add(entry);
        VipNew.Text = "";
        VipList.ItemsSource = s.VipSenders.ToList();
    }

    void RemoveVip_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var t in VipList.SelectedItems?.Cast<string>().ToList() ?? []) s.VipSenders.Remove(t);
        VipList.ItemsSource = s.VipSenders.ToList();
    }

    void RemoveAllowed_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var t in AllowedList.SelectedItems?.Cast<string>().ToList() ?? []) s.ScreenerAllowed.Remove(t);
        AllowedList.ItemsSource = s.ScreenerAllowed.ToList();
    }

    void AddBlocked_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(BlockedNew) is not { } entry) { BlockedNew.SelectAll(); BlockedNew.Focus(); return; }
        Senders.Block(entry, existing: false);   // from now on; mail already here stays where it is
        BlockedNew.Text = "";
        BlockedList.ItemsSource = s.Blocked.ToList();
        AllowedList.ItemsSource = s.ScreenerAllowed.ToList();
    }

    void RemoveBlocked_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var t in BlockedList.SelectedItems?.Cast<string>().ToList() ?? []) Senders.Unblock(t);
        BlockedList.ItemsSource = s.Blocked.ToList();
    }

    // ---------- templates ----------

    void TemplateList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        template = TemplateList.SelectedItem as MessageTemplate;
        TemplateForm.IsVisible = template is not null;
        if (template is null) return;
        loadingTool = true;
        TplName.Text = template.Name; TplTo.Text = template.To; TplCc.Text = template.Cc; TplBcc.Text = template.Bcc; TplSubject.Text = template.Subject;
        TplBody.Text = Html.ToText(template.Body).Trim();
        TplFiles.ItemsSource = template.Attachments.ToList();
        loadingTool = false;
    }

    void Template_Changed(object? sender, TextChangedEventArgs e)
    {
        if (template is null || loadingTool) return;
        template.Name = TplName.Text ?? "";
        template.To = (TplTo.Text ?? "").Trim(); template.Cc = (TplCc.Text ?? "").Trim(); template.Bcc = (TplBcc.Text ?? "").Trim();
        template.Subject = TplSubject.Text ?? "";
        // Edited here, the text is plain: each line a line of the message.
        if (sender == TplBody) template.Body = string.Join("<br>", Html.Encode(TplBody.Text ?? "").Split('\n').Select(l => l.TrimEnd('\r')));
        if (sender == TplName) Relist(s.MessageTemplates, template, TemplateList);
    }

    void TemplateField_GotFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e) => placeholderTarget = sender as TextBox;

    void Placeholder_Click(object? sender, RoutedEventArgs e)
    {
        var items = new List<Control>();
        foreach (var (token, meaning) in MessageTemplate.Placeholders)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            header.Children.Add(new TextBlock { Text = token, FontWeight = FontWeight.SemiBold, MinWidth = 96 });
            header.Children.Add(new TextBlock { Text = meaning, Classes = { "hint" }, VerticalAlignment = VerticalAlignment.Center });
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => InsertPlaceholder(token);
            items.Add(item);
        }
        new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedRight }.ShowAt(PlaceholderButton);
    }

    void InsertPlaceholder(string token)
    {
        var box = placeholderTarget ?? TplBody;
        var text = box.Text ?? "";
        int at = Math.Clamp(box.CaretIndex, 0, text.Length);
        box.Text = text.Insert(at, token);
        box.Focus();
        box.CaretIndex = at + token.Length;
    }

    void AddTemplate_Click(object? sender, RoutedEventArgs e)
    {
        var t = new MessageTemplate();
        s.MessageTemplates.Add(t);
        Relist(s.MessageTemplates, t, TemplateList);
        TplName.Focus();
        TplName.SelectAll();
    }

    void RemoveTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (template is null) return;
        s.MessageTemplates.Remove(template);
        TemplateList.ItemsSource = s.MessageTemplates.ToList();
    }

    async void AttachTemplateFile_Click(object? sender, RoutedEventArgs e)
    {
        if (template is null) return;
        var picked = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { AllowMultiple = true, Title = T("Attach files") });
        foreach (var p in picked.Select(f => f.TryGetLocalPath()).OfType<string>()) if (!template.Attachments.Contains(p)) template.Attachments.Add(p);
        TplFiles.ItemsSource = template.Attachments.ToList();
    }

    void RemoveTemplateFile_Click(object? sender, RoutedEventArgs e)
    {
        if (template is null || (sender as Control)?.DataContext is not string path) return;
        template.Attachments.Remove(path);
        TplFiles.ItemsSource = template.Attachments.ToList();
    }

    // ---------- privacy, general ----------

    void Threshold_ValueChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) { if (ThresholdText is not null) ThresholdText.Text = $"{Threshold.Value:0}%"; }

    void RemoveTrusted_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var t in TrustedList.SelectedItems?.Cast<string>().ToList() ?? []) s.TrustedSenders.Remove(t);
        TrustedList.ItemsSource = s.TrustedSenders.ToList();
    }

    /// <summary>xdg-mime records the choice for this user; the package installed mail-labs.desktop, which says it handles mailto:.</summary>
    void DefaultApp_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("xdg-mime") { ArgumentList = { "default", "mail-labs.desktop", "x-scheme-handler/mailto" }, UseShellExecute = false });
            p?.WaitForExit(5000);
            DefaultStatus.Text = p?.ExitCode == 0 ? T("Done.") : T("xdg-mime couldn't set it.");
        }
        catch (System.ComponentModel.Win32Exception) { DefaultStatus.Text = T("xdg-mime isn't installed (package xdg-utils)."); }
    }

    void OpenData_Click(object? sender, RoutedEventArgs e) => Desktop.Open(Settings.Folder);

    static readonly FilePickerFileType BackupFiles = new(T("Mail Labs backup")) { Patterns = ["*.mlbackup"] };

    async void Backup_Click(object? sender, RoutedEventArgs e)
    {
        if (await Dialogs.BackupParts(this, false, Backup.Part.All, true) is not { } pick) return;
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = $"Mail Labs {DateTime.Now:yyyy-MM-dd}.mlbackup", FileTypeChoices = [BackupFiles] });
        if (f?.TryGetLocalPath() is not { } path) return;
        IsEnabled = false;
        try { await Task.Run(() => Backup.Create(path, s, pick.Parts, pick.Passphrase)); await Dialogs.Tell(this, T("Backed up to {0}", path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { await Dialogs.Tell(this, T("The backup couldn't be written: {0}", ex.Message)); }
        finally { IsEnabled = true; }
    }

    /// <summary>A backup's settings are in: closing mustn't write what the window still shows over them.</summary>
    bool restored;

    async void Restore_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { FileTypeFilter = [BackupFiles, FilePickerFileTypes.All] });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path) return;
        if (Backup.Read(path) is not { } m) { await Dialogs.Tell(this, T("This file isn't a Mail Labs backup.")); return; }
        if (await Dialogs.BackupParts(this, true, m.Parts, m.Passwords) is not { } pick) return;
        if (!await Dialogs.Confirm(this, T("What you bring back replaces what is here with the same name; the mail database is replaced whole."), T("Restore"), danger: true)) return;
        IsEnabled = false;
        (string? Error, bool Restart) r;
        try { r = await Task.Run(() => Backup.Restore(path, s, pick.Parts, pick.Passphrase)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { r = (T("The backup couldn't be read: {0}", ex.Message), false); }
        finally { IsEnabled = true; }
        if (r.Error is { } error) { await Dialogs.Tell(this, error); return; }
        s.Save();
        restored = true;
        if (!r.Restart) { await Dialogs.Tell(this, T("Restored.")); Close(); return; }
        if (!await Dialogs.Confirm(this, T("Mail Labs restarts to finish restoring."), T("Restart now"))) { Close(); return; }
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow w } desktop)
        {
            w.Quitting = true;
            desktop.Shutdown();
        }
    }

    async void CheckUpdates_Click(object? sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow main) return;
        CheckUpdatesButton.IsEnabled = false;
        UpdateStatus.Text = T("Checking…");
        UpdateStatus.Text = await main.CheckForUpdate(manual: true);
        CheckUpdatesButton.IsEnabled = true;
    }

    // ---------- quick text ----------

    void QuickTextList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        quick = QuickTextList.SelectedItem as QuickText;
        QuickTextForm.IsVisible = quick is not null;
        if (quick is null) return;
        loadingQuick = true;
        QName.Text = quick.Name;
        QText.Text = quick.Text;
        loadingQuick = false;
    }

    void QuickText_Changed(object? sender, TextChangedEventArgs e)
    {
        if (quick is null || loadingQuick) return;
        quick.Name = QName.Text ?? "";
        quick.Text = QText.Text ?? "";
        if (sender == QName) { var keep = quick; QuickTextList.ItemsSource = s.Templates.ToList(); QuickTextList.SelectedItem = keep; }
    }

    void AddQuickText_Click(object? sender, RoutedEventArgs e)
    {
        var q = new QuickText();
        s.Templates.Add(q);
        QuickTextList.ItemsSource = s.Templates.ToList();
        QuickTextList.SelectedItem = q;
        QName.Focus();
        QName.SelectAll();
    }

    void RemoveQuickText_Click(object? sender, RoutedEventArgs e)
    {
        if (quick is null) return;
        s.Templates.Remove(quick);
        QuickTextList.ItemsSource = s.Templates.ToList();
    }

    // ---------- calendar & contacts: CalDAV / CardDAV ----------

    void LoadDav(DavAccount? select = null)
    {
        var rows = s.DavAccounts.Select(a => { var (text, error) = DavSync.StatusOf(a.Id); return new DavRow(a, text, error); }).ToList();
        DavList.SelectionChanged -= DavList_SelectionChanged;
        DavList.ItemsSource = rows;
        var keep = select ?? (davIsNew ? null : dav);
        DavList.SelectedItem = rows.FirstOrDefault(r => r.A.Id == keep?.Id);
        DavList.SelectionChanged += DavList_SelectionChanged;
        DavEmpty.IsVisible = rows.Count == 0;
        if (DavList.SelectedItem is DavRow r0) EditDav(r0.A, isNew: false);
        else if (!davIsNew && rows.Count > 0) DavList.SelectedIndex = 0;
        else if (!davIsNew) DavForm.IsVisible = false;
    }

    void DavList_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (DavList.SelectedItem is DavRow r) EditDav(r.A, isNew: false); }

    void AddDav_Click(object? sender, RoutedEventArgs e)
    {
        DavList.SelectedItem = null;
        EditDav(new DavAccount(), isNew: true);
        DUser.Focus();
    }

    /// <summary>The preset an account was made with: its server is that preset's; anything else is Other.</summary>
    static DavPreset? PresetOf(DavAccount a) => DavPresets.All.FirstOrDefault(p => p.CalDav.Length > 0 && p.Supported && p.CalDavFor(a.User) == a.Url);

    void EditDav(DavAccount a, bool isNew)
    {
        if (davIsNew && dav is not null && dav != a) DavSync.Forget(dav.Id);   // a tested account that was never added
        dav = a;
        davIsNew = isNew;
        DavForm.IsVisible = true;
        DUser.Text = a.User; DPassword.Text = isNew ? "" : a.Password ?? ""; DName.Text = a.Name; DUrl.Text = a.Url; DCardUrl.Text = a.CardUrl;
        var preset = isNew ? DavPresets.All[0] : PresetOf(a);
        DProvider.SelectedItem = DProvider.Items.OfType<Choice>().FirstOrDefault(c => preset is null ? c.Value is "other" : c.Value == preset);
        DSave.Content = isNew ? T("Add") : T("Save");
        DSync.IsVisible = !isNew;
        var (text, error) = isNew ? ("", false) : DavSync.StatusOf(a.Id);
        ShowDavStatus(text, error);
        BuildCollections();
    }

    DavPreset? ChosenPreset => DProvider.SelectedItem is Choice { Value: DavPreset p } ? p : null;

    void DProvider_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var p = ChosenPreset;
        bool other = DProvider.SelectedItem is Choice { Value: "other" };
        DNote.Text = p?.Note ?? T("Enter the server's address. With only an email address, Mail Labs looks for the server at its domain.");
        DServerRow.IsVisible = other || p is { CalDav.Length: 0 };   // Nextcloud and Other: the user's own server
        DCardRow.IsVisible = other;
        bool can = p is null || p.Supported;   // Google: only says why not
        DFields.IsVisible = DButtons.IsVisible = can;
    }

    /// <summary>An address typed first picks its provider, when it is a known one.</summary>
    void DUser_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (!davIsNew || DavPresets.ForAddress((DUser.Text ?? "").Trim()) is not { } p) return;
        DProvider.SelectedItem = DProvider.Items.OfType<Choice>().FirstOrDefault(c => c.Value == p);
    }

    /// <summary>The form as an account (the one being edited, changed), or null with the reason shown.</summary>
    DavAccount? ReadDav()
    {
        if (dav is null) return null;
        var user = (DUser.Text ?? "").Trim();
        var password = DPassword.Text ?? "";
        if (user.Length == 0) { ShowDavStatus(T("Write your email or user name."), true); DUser.Focus(); return null; }
        if (password.Length == 0) { ShowDavStatus(T("Write the password."), true); DPassword.Focus(); return null; }
        var p = ChosenPreset;
        string url = (DUrl.Text ?? "").Trim(), card = (DCardUrl.Text ?? "").Trim();
        if (p is { CalDav.Length: > 0 }) { url = p.CalDavFor(user); card = p.CardDavFor(user); }
        else if (url.Length == 0) { ShowDavStatus(T("Write the server's address."), true); DUrl.Focus(); return null; }
        if (p is { CalDav.Length: 0 }) card = "";   // Nextcloud: the same server for both
        var a = new DavAccount { Id = dav.Id, Name = (DName.Text ?? "").Trim(), User = user, Url = url, CardUrl = card };
        if (!davIsNew && password == dav.Password) a.Secret = dav.Secret;   // unchanged: no new keyring entry
        else a.Password = password;
        return a;
    }

    void ShowDavStatus(string text, bool error)
    {
        DStatus.Text = text;
        DStatus.Foreground = Conv.StatusBrush.Convert(error, typeof(IBrush), null, System.Globalization.CultureInfo.CurrentCulture) as IBrush;
        DStatus.IsVisible = text.Length > 0;
    }

    async Task<DavAccount?> TestDav()
    {
        if (ReadDav() is not { } a) return null;
        DSave.IsEnabled = DTest.IsEnabled = false;
        ShowDavStatus(T("Connecting…"), false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var error = await DavSync.Test(a, cts.Token);
        DSave.IsEnabled = DTest.IsEnabled = true;
        if (dav?.Id != a.Id) return null;   // another account was chosen meanwhile
        BuildCollections();
        if (error is not null) { ShowDavStatus(error, true); return null; }
        int cals = DavSync.Collections(a.Id).Count(c => c.Kind == "calendar"), books = DavSync.Collections(a.Id).Count(c => c.Kind == "contacts");
        ShowDavStatus(N(cals + books, "Found {0} calendar or address book.", "Found {0} calendars and address books."), false);
        return a;
    }

    async void DavTest_Click(object? sender, RoutedEventArgs e) => await TestDav();

    async void DavSave_Click(object? sender, RoutedEventArgs e)
    {
        if (await TestDav() is not { } a) return;
        int i = s.DavAccounts.FindIndex(x => x.Id == a.Id);
        if (i >= 0) s.DavAccounts[i] = a; else s.DavAccounts.Add(a);
        s.Save();
        davIsNew = false;
        dav = a;
        DavSync.SyncNow();
        LoadDav(a);
        ShowDavStatus(T("Saved."), false);
    }

    void DavSync_Click(object? sender, RoutedEventArgs e)
    {
        DavSync.SyncNow();
        ShowDavStatus(T("Syncing…"), false);
    }

    async void RemoveDav_Click(object? sender, RoutedEventArgs e)
    {
        if (DavList.SelectedItem is not DavRow { A: var a }) return;
        if (!await Dialogs.Confirm(this, T("Remove this account? Its calendars and contacts will leave this computer. They stay on the server."), T("Remove"), danger: true)) return;
        s.DavAccounts.Remove(a);
        s.Save();
        await Task.Run(() => DavSync.Forget(a.Id));
        LinuxSecrets.Forget(a.Id);
        dav = null;
        LoadDav();
    }

    void DavStatusChanged(string accountId, string text, bool error)
    {
        if (!PageDav.IsVisible) return;
        if (DavList.ItemsSource is List<DavRow> rows && rows.FindIndex(r => r.A.Id == accountId) is var i and >= 0)
        {
            rows[i] = rows[i] with { Status = text, Error = error };
            DavList.SelectionChanged -= DavList_SelectionChanged;
            var sel = DavList.SelectedIndex;
            DavList.ItemsSource = rows.ToList();
            DavList.SelectedIndex = sel;
            DavList.SelectionChanged += DavList_SelectionChanged;
        }
        if (dav?.Id == accountId && !davIsNew) { ShowDavStatus(text, error); BuildCollections(); }
    }

    /// <summary>The account's calendars and address books: on or off, the calendars' colours, when they last synced.</summary>
    void BuildCollections()
    {
        DCollections.Children.Clear();
        if (dav is null) return;
        var all = DavSync.Collections(dav.Id);
        foreach (var (kind, heading) in new[] { ("calendar", T("Calendars")), ("contacts", T("Address books")) })
        {
            var list = all.Where(c => c.Kind == kind).ToList();
            if (list.Count == 0) continue;
            DCollections.Children.Add(new TextBlock { Text = heading, Classes = { "title" }, Margin = new Thickness(0, 8, 0, 8) });
            var rows = new StackPanel();
            foreach (var c in list) rows.Children.Add(CollectionRow(c));
            var well = new Border { Child = rows, CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Margin = new Thickness(0, 0, 0, 8) };
            well.Bind(Border.BackgroundProperty, well.GetResourceObservable("Well"));
            DCollections.Children.Add(well);
        }
    }

    Control CollectionRow(DavCollection c)
    {
        var on = new CheckBox { IsChecked = c.Enabled, MinWidth = 0, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(on, c.Name);
        on.IsCheckedChanged += async (_, _) =>
        {
            bool want = on.IsChecked == true;
            if (want == c.Enabled) return;
            if (!want)
            {
                var table = c.Kind == "calendar" ? "events WHERE calendar" : "contacts WHERE book";
                bool unsent = await Task.Run(() => Store.Scalar($"SELECT count(*) FROM {table}=$1 AND dirty > 0", c.Id) is long n && n > 0);
                var text = (c.Kind == "calendar" ? T("Turn off {0}? Its events will leave this computer. They stay on the server.", c.Name)
                    : T("Turn off {0}? Its contacts will leave this computer. They stay on the server.", c.Name)) + (unsent ? " " + T("Changes not uploaded yet are lost.") : "");
                if (!await Dialogs.Confirm(this, text, T("Turn off"), danger: unsent)) { on.IsChecked = true; return; }
            }
            await Task.Run(() => DavSync.SetEnabled(c.Id, want));
            BuildCollections();
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(8, 5, 10, 5) };
        grid.Children.Add(on);
        if (c.Kind == "calendar")
        {
            var dot = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = Dialogs.CalendarBrush(c.Color) };
            var pick = new Button { Content = dot, Classes = { "icon" }, Width = 28, Height = 28, Margin = new Thickness(0, 0, 6, 0) };
            ToolTip.SetTip(pick, T("Color"));
            Avalonia.Automation.AutomationProperties.SetName(pick, T("Color"));
            pick.Click += (_, _) => PickCalendarColor(pick, c);
            Grid.SetColumn(pick, 1);
            grid.Children.Add(pick);
        }
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(new TextBlock { Text = c.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (c.ReadOnly)
        {
            var chip = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 1), Child = new TextBlock { Text = T("Read-only"), FontSize = 11 } };
            chip.Bind(Border.BackgroundProperty, chip.GetResourceObservable("CapsuleHover"));
            title.Children.Add(chip);
        }
        name.Children.Add(title);
        if (c.Error.Length > 0) name.Children.Add(new TextBlock { Text = c.Error, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Conv.StatusBrush.Convert(true, typeof(IBrush), null, System.Globalization.CultureInfo.CurrentCulture) as IBrush });
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);
        var synced = new TextBlock
        {
            Text = c.Synced is { } when ? T("Last synced {0}", when.ToString(when.Date == DateTime.Today ? "t" : "g", System.Globalization.CultureInfo.CurrentCulture)) : T("Not synced yet"),
            Classes = { "hint" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
        };
        Grid.SetColumn(synced, 3);
        grid.Children.Add(synced);
        return grid;
    }

    /// <summary>The colour a calendar is drawn in here (it isn't sent to the server): the colour rules' ten.</summary>
    void PickCalendarColor(Control at, DavCollection c)
    {
        var panel = new WrapPanel { MaxWidth = 170, Margin = new Thickness(4) };
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var (hex, label) in RuleColors)
        {
            bool chosen = c.Color.Equals(hex, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(Color.Parse(hex)),
                Child = chosen ? new TextBlock { Text = Icons.Checkmark, Classes = { "icon" }, FontSize = 12, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center } : null,
            };
            var b = new Button { Content = dot, Classes = { "icon" }, Width = 30, Height = 30, Margin = new Thickness(1) };
            ToolTip.SetTip(b, label);
            Avalonia.Automation.AutomationProperties.SetName(b, label);
            b.Click += async (_, _) =>
            {
                flyout.Hide();
                await Task.Run(() => DavSync.SetColor(c.Id, hex));
                BuildCollections();
            };
            panel.Children.Add(b);
        }
        flyout.ShowAt(at);
    }

    // ---------- encryption: OpenPGP keys ----------

    KeyRow? ChosenKey => KeyList.SelectedItem as KeyRow;

    async void LoadKeys(string? select = null)
    {
        var (keys, unsaved) = await Task.Run(() =>
        {
            var k = Pgp.Shared.Keys();
            return (k, k.Any(x => x.IsOwn && Store.Get("pgp.backup." + x.Fingerprint) is null));
        });
        var rows = keys.Select(k => new KeyRow(k)).ToList();
        var keep = select ?? ChosenKey?.K.Fingerprint;
        KeyList.ItemsSource = rows;
        KeyList.SelectedItem = rows.FirstOrDefault(r => r.K.Fingerprint == keep);
        KeysEmpty.IsVisible = rows.Count == 0;
        BackupNote.IsVisible = unsaved;
        UpdateKeyBar();
    }

    void KeyList_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateKeyBar();

    void UpdateKeyBar()
    {
        KeyBar.IsVisible = ChosenKey is not null;
        if (ChosenKey is not { } k) return;
        KeyBarName.Text = k.K.Name;
        KeyBackupButton.IsVisible = k.K.IsOwn;
    }

    void SayKeys(string text, string problem = "") { KeysStatus.Text = text; KeysProblem.Text = problem; }

    async void NewKey_Click(object? sender, RoutedEventArgs e)
    {
        var identities = s.Accounts.Where(a => a.Kind != "local").SelectMany(a => a.Identities).ToList();
        if (identities.Count == 0) { await Dialogs.Tell(this, T("Add an account first.")); return; }
        if (await Dialogs.NewKey(this, identities) is not { } made) return;
        SayKeys(T("Making the key…"));
        var key = await Pgp.Shared.Generate(made.For.Name, made.For.Email, made.Passphrase, made.Expires);
        SayKeys(T("Key made for {0}.", made.For.Email));
        LoadKeys(key.Fingerprint);
    }

    async void KeyImport_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Import…"), AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(T("OpenPGP keys")) { Patterns = ["*.asc", "*.gpg", "*.pgp", "*.key"] }, FilePickerFileTypes.All],
        });
        var paths = picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count == 0) return;
        var results = await Task.Run(() => paths.Select(p => Pgp.Shared.Import(File.ReadAllBytes(p))).ToList());
        var keys = results.SelectMany(r => r.Keys).DistinctBy(k => k.Fingerprint).ToList();
        var problem = string.Join(" ", results.Select(r => r.Problem).Where(p => p.Length > 0).Distinct());
        SayKeys(keys.Count == 0 ? "" : T("Imported: {0}", string.Join(", ", keys.Select(k => k.Name)))
            + (keys.Any(k => k.IsOwn) ? " " + T("Use the passphrase you set when you exported it.") : ""), problem);
        LoadKeys(keys.FirstOrDefault()?.Fingerprint);
    }

    async void CopyFingerprint_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not KeyRow k || Clipboard is not { } clip) return;
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clip, k.K.Fingerprint);
        SayKeys(T("Fingerprint copied."));
    }

    async void KeyExport_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenKey is not { } k) return;
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = Files.Safe(k.Name) + "-public.asc", Title = T("Export…") });
        if (f?.TryGetLocalPath() is not { } path) return;
        var text = await Task.Run(() => Pgp.Shared.ExportPublic(k.K.Fingerprint));
        await File.WriteAllTextAsync(path, text);
        SayKeys(T("Saved."));
    }

    async void KeyBackup_Click(object? sender, RoutedEventArgs e) { if (ChosenKey is { } k) await BackUp(k); }

    /// <summary>The secret key, still under its passphrase, to a file: after saying what that file is.</summary>
    async Task<bool> BackUp(KeyRow k)
    {
        if (!await Dialogs.Confirm(this, T("This file is your secret key. Anyone who has it and your passphrase can read your encrypted mail. Keep it somewhere safe. Without it, or if you forget the passphrase, mail encrypted to you can't be read."), T("Continue"))) return false;
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = Files.Safe(k.Name) + "-secret.asc", Title = T("Back up secret key…") });
        if (f?.TryGetLocalPath() is not { } path) return false;
        var fpr = k.K.Fingerprint;
        await Task.Run(() =>
        {
            File.WriteAllText(path, Pgp.Shared.ExportSecret(fpr));
            Store.Set("pgp.backup." + fpr, DateTime.Now.ToString("o"));
        });
        SayKeys(T("Saved."));
        LoadKeys();
        return true;
    }

    async void KeyDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (ChosenKey is not { } k) return;
        if (k.K.IsOwn)
        {
            int answer = await Dialogs.Ask(this, T("Delete your own key {0}? Mail encrypted to it can't be read any more, and this can't be undone.", k.K.Name),
                [T("Delete"), T("Back up first"), T("Cancel")], danger: true);
            if (answer == 1) { await BackUp(k); return; }
            if (answer != 0) return;
        }
        else if (!await Dialogs.Confirm(this, T("Delete the key of {0}? This can't be undone.", k.K.Name), T("Delete"), danger: true)) return;
        var fpr = k.K.Fingerprint;
        await Task.Run(() => Pgp.Shared.Delete(fpr));
        SayKeys("");
        LoadKeys();
    }

    void ForgetPassphrases_Click(object? sender, RoutedEventArgs e)
    {
        Pgp.Shared.Forget();
        SayKeys(T("Passphrases forgotten."));
    }

    /// <summary>Per sending account: whether its mail carries your public key (only from addresses that have one).</summary>
    void BuildAutocrypt()
    {
        AutocryptList.Children.Clear();
        var senders = s.Accounts.Where(a => a.Kind != "local").ToList();
        AutocryptTitle.IsVisible = AutocryptHint.IsVisible = senders.Count > 0;
        foreach (var a in senders)
        {
            var box = new CheckBox { Content = a.Title, IsChecked = a.Autocrypt };
            ToolTip.SetTip(box, a.Email);
            box.IsCheckedChanged += (_, _) => { a.Autocrypt = box.IsChecked == true; s.Save(); };
            AutocryptList.Children.Add(box);
        }
        BuildSmime(senders);
    }

    /// <summary>Per sending account: its S/MIME certificate (import or remove) and whether Sign / Encrypt use it.</summary>
    void BuildSmime(List<Account> senders)
    {
        SmimeList.Children.Clear();
        foreach (var a in senders)
        {
            bool has = Smime.HasOwn(a);
            var button = new Button { Content = has ? T("Remove certificate") : T("Import certificate…"), Margin = new Thickness(8, 0, 0, 0) };
            button.Classes.Add("pill");
            DockPanel.SetDock(button, Dock.Right);
            var use = new CheckBox { Content = T("Use S/MIME for {0}", a.Title), IsChecked = a.UseSmime, IsEnabled = has };
            use.IsCheckedChanged += (_, _) => { a.UseSmime = use.IsChecked == true; s.Save(); };
            button.Click += async (_, _) =>
            {
                if (has) Smime.Remove(a);
                else
                {
                    var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        Title = T("Import certificate…"),
                        FileTypeFilter = [new FilePickerFileType(T("Certificates")) { Patterns = ["*.p12", "*.pfx"] }, FilePickerFileTypes.All],
                    });
                    if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } file || await Dialogs.Input(this, T("Import certificate…"), T("Password of the certificate"), password: true) is not { } pass) return;
                    if (Smime.Import(a, File.ReadAllBytes(file), pass) is null) { await Dialogs.Tell(this, T("That certificate couldn't be opened: a wrong password, or no private key in it.")); return; }
                    a.UseSmime = true;
                }
                s.Save();
                BuildSmime(senders);
            };
            var row = new DockPanel();
            row.Children.Add(button);
            row.Children.Add(use);
            SmimeList.Children.Add(row);
        }
    }

    // ---------- appearance ----------

    bool lookReady;

    // Seen at once in the list behind, like the theme.
    void ListLook_Changed(object? sender, RoutedEventArgs e)
    {
        if (!lookReady || DensityBox.SelectedItem is not Choice { Value: Density d }) return;
        s.ListDensity = d;
        s.ShowAvatars = AvatarsBox.IsChecked == true;
        s.BimiLogos = BimiBox.IsChecked == true;
        s.SiteIcons = SiteIconsBox.IsChecked == true;
        s.Animations = AnimationsBox.IsChecked == true;
        Motion.Use(s.Animations);
        if (FolderZoomBox.SelectedItem is Choice { Value: int f }) s.FolderZoom = f;
        if (ListZoomBox.SelectedItem is Choice { Value: int l }) s.ListZoom = l;
        if (ReaderZoomBox.SelectedItem is Choice { Value: int r }) s.ReaderZoom = r;
        s.Save();
        (Owner as MainWindow)?.ApplyListLook();
    }

    void Views_Changed(object? sender, RoutedEventArgs e)
    {
        // Senders and Attachments aren't in this sidebar: a choice made for them on Windows stays.
        s.HiddenViews = [.. s.HiddenViews.Where(r => r is "senders" or "attachments"), .. ViewsPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked != true).Select(c => (string)c.Tag!)];
        s.Save();
        (Owner as MainWindow)?.BuildFolders();
    }

    static bool IsHex(string? c) => System.Text.RegularExpressions.Regex.IsMatch((c ?? "").Trim(), "^#[0-9A-Fa-f]{6}$");

    Palette? CustomFromForm() =>
        IsHex(CustomAccent.Text) && IsHex(CustomGround.Text) && IsHex(CustomCard.Text)
            ? new Palette("custom", T("My theme"), CustomDark.IsChecked == true, CustomAccent.Text!.Trim(), CustomGround.Text!.Trim(), CustomCard.Text!.Trim())
            : null;

    void CustomColor_Changed(object? sender, TextChangedEventArgs e) => CustomError.Text = CustomFromForm() is null ? T("Colours as #RRGGBB, for example #0068D9.") : "";

    void CustomTheme_Click(object? sender, RoutedEventArgs e)
    {
        if (CustomFromForm() is not { } p) { CustomError.Text = T("Colours as #RRGGBB, for example #0068D9."); return; }
        s.CustomTheme = p;
        s.Theme = "custom";
        s.Save();
        AppTheme.Apply("custom");
        BuildThemePicker();
    }

    void ShowGroups()
    {
        GroupsPanel.Children.Clear();
        foreach (var g in s.AccountGroups)
        {
            var b = new Button { Content = g.Name, Classes = { "pill" }, Margin = new Thickness(0, 0, 8, 6) };
            ToolTip.SetTip(b, T("Edit"));
            b.Click += async (_, _) => await EditGroup(g);
            GroupsPanel.Children.Add(b);
        }
        var add = new Button { Content = T("New group…"), Classes = { "pill" }, Margin = new Thickness(0, 0, 8, 6), IsEnabled = s.Accounts.Count > 1 };
        add.Click += async (_, _) => await EditGroup(null);
        GroupsPanel.Children.Add(add);
    }

    async Task EditGroup(AccountGroup? g)
    {
        var edit = new AccountGroup { Name = g?.Name ?? "", Accounts = [.. g?.Accounts ?? []] };
        var r = await Dialogs.EditGroup(this, edit, s.Accounts.Where(a => a.Id != "local").ToList());
        if (r is false) return;
        if (r is null) s.AccountGroups.Remove(g!);
        else if (g is null) s.AccountGroups.Add(edit);
        else { g.Name = edit.Name; g.Accounts = edit.Accounts; }
        s.Save();
        ShowGroups();
        (Owner as MainWindow)?.BuildFolders();
    }

    void ShowPin()
    {
        SetPinButton.Content = s.LockPin.Length == 0 ? T("Set a PIN…") : T("Change PIN…");
        RemovePinButton.IsVisible = s.LockPin.Length > 0;
    }

    async void SetPin_Click(object? sender, RoutedEventArgs e)
    {
        if (s.LockPin.Length > 0)
        {
            if (await Dialogs.Input(this, T("App lock"), T("Current PIN"), password: true) is not { } old) return;
            if (!s.PinMatches(old)) { await Dialogs.Tell(this, T("Wrong PIN.")); return; }
        }
        if (await Dialogs.Input(this, T("App lock"), T("New PIN (at least 4 characters)"), password: true) is not { } pin) return;
        if (pin.Length < 4) { await Dialogs.Tell(this, T("The PIN needs at least 4 characters.")); return; }
        if (await Dialogs.Input(this, T("App lock"), T("The same PIN again"), password: true) != pin) { await Dialogs.Tell(this, T("The two PINs aren't the same.")); return; }
        s.LockPin = Settings.HashPin(pin);
        s.Save();
        ShowPin();
    }

    async void RemovePin_Click(object? sender, RoutedEventArgs e)
    {
        if (await Dialogs.Input(this, T("App lock"), T("Current PIN"), password: true) is not { } old) return;
        if (!s.PinMatches(old)) { await Dialogs.Tell(this, T("Wrong PIN.")); return; }
        s.LockPin = "";
        s.Save();
        ShowPin();
    }

    void BuildThemePicker()
    {
        ThemePicker.Children.Clear();
        foreach (var p in Palette.With(s.CustomTheme))
        {
            var chosen = p.Key == s.Theme;
            var t = AppTheme.Resolve(p);
            var swatch = new Grid { Width = 112, Height = 64 };
            swatch.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = AppTheme.GroundBrush(t) });
            swatch.Children.Add(new Border { CornerRadius = new CornerRadius(7), Margin = new Thickness(10, 10, 34, 10), Background = new SolidColorBrush(t.Dark ? AppTheme.Mix(AppTheme.C(t.Ground), Colors.White, 0.1) : Colors.White) });
            swatch.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(AppTheme.C(t.Accent)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 10, 0) });
            if (p.Key == "system")
                swatch.Children.Add(new TextBlock { Text = Icons.Desktop, Classes = { "icon" }, FontSize = 14, Foreground = t.Dark ? Brushes.White : Brushes.Black, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 10, 10) });
            var tile = new StackPanel();
            var frame = new Border { Child = swatch, CornerRadius = new CornerRadius(13), Padding = new Thickness(3), BorderThickness = new Thickness(2), BorderBrush = chosen ? (IBrush?)Application.Current!.FindResource(Application.Current!.ActualThemeVariant, "Accent") : Brushes.Transparent };
            tile.Children.Add(frame);
            tile.Children.Add(new TextBlock { Text = p.Name, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), FontWeight = chosen ? FontWeight.SemiBold : FontWeight.Normal });
            var b = new Button { Content = tile, Margin = new Thickness(0, 0, 12, 14), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
            ToolTip.SetTip(b, p.Name);
            var key = p.Key;
            b.Click += (_, _) => { s.Theme = key; AppTheme.Apply(key); s.Save(); BuildThemePicker(); };
            ThemePicker.Children.Add(b);
        }
    }

    void SaveAll()
    {
        if (restored) return;
        s.SpamFilter = SpamOn.IsChecked == true;
        if ((DeepLKeyBox.Text ?? "").Trim() != (s.DeepLKey ?? "")) s.DeepLKey = DeepLKeyBox.Text;
        s.SpamThreshold = (int)Threshold.Value;
        s.CloseToTray = CloseToTray.IsChecked == true;
        s.InboxCategories = InboxCategories.IsChecked == true;
        s.McpEnabled = McpEnabled.IsChecked == true;
        s.McpSendUnasked = McpSendUnasked.IsChecked == true;
        if (UndoSeconds.SelectedItem is Choice { Value: int u }) s.UndoSeconds = u;
        if (MarkReadBox.SelectedItem is Choice { Value: MarkReadWhen mr }) s.MarkRead = mr;
        if (TrashDaysBox.SelectedItem is Choice { Value: int td }) s.TrashDays = td;
        if (ArchiveByBox.SelectedItem is Choice { Value: int ab }) s.ArchiveBy = ab;
        if (int.TryParse(SyncMinutes.Text, out var m) && m is >= 1 and <= 1440) s.SyncMinutes = m;
        foreach (var r in s.Rules)
        {
            r.Conds.RemoveAll(c => c.Value.Length == 0 && c.Field != Field.HasAttachment);
            r.Actions.RemoveAll(a => a.Kind is Act.Move or Act.Copy or Act.Tag or Act.CronJob && a.Value.Length == 0);
        }
        s.Templates.RemoveAll(t => t.Text.Trim().Length == 0);
        foreach (var x in s.Signatures.Where(x => x.Name.Trim().Length == 0)) x.Name = Sig.UniqueName(s, "");
        s.ScreenerOn = ScreenerOn.IsChecked == true;
        s.VipOnly = VipOnly.IsChecked == true;
        s.BlockedToSpam = BlockedToSpam.IsChecked == true;
        foreach (var q in s.QuickSteps) q.Actions.RemoveAll(a => a.Kind is Act.Move or Act.Copy or Act.Tag or Act.CronJob && a.Value.Length == 0);
        foreach (var r in s.ColorRules) r.Conds.RemoveAll(c => c.Value.Length == 0 && !IsFlag(c.Field));
        s.Save();
    }

    // Every word on screen was read when its window was built, so a new language means starting again.
    async void Language_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is not Choice { Value: string code } || code == Strings.Setting) return;
        s.Language = code;
        s.Save();
        if (!await Dialogs.Confirm(this, T("Mail Labs restarts to show the new language."), T("Restart now"))) return;
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow w } desktop)
        {
            w.Quitting = true;
            desktop.Shutdown();
        }
    }
}
