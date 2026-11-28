using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using static MailLabs.Strings;

namespace MailLabs;

public sealed record Choice(string Text, object Value)
{
    public override string ToString() => Text;
}

/// <summary>Accounts, filters, privacy, general, quick text and themes, as on Windows.</summary>
public partial class SettingsWindow : Window
{
    readonly Settings s;
    Account? account;
    Rule? rule;
    QuickText? quick;
    bool loadingRule, loadingQuick;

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
        Threshold.Value = s.SpamThreshold;
        var (good, bad) = Spam.Trained;
        Trained.Text = T("Trained on {0:N0} good and {1:N0} spam messages.", good, bad) + (good == 0 || bad == 0 ? " " + T("It starts deciding once it has seen some of each.") : "");
        TrustedList.ItemsSource = s.TrustedSenders.ToList();
        CloseToTray.IsChecked = s.CloseToTray;
        if (!Desktop.HasTray) { CloseToTray.IsEnabled = false; ToolTip.SetTip(CloseToTray, T("GNOME shows no notification-area icons without an extension.")); }
        InboxCategories.IsChecked = s.InboxCategories;
        var languages = Strings.Available.Select(l => new Choice(l.Name, l.Code)).Prepend(new Choice(T("Same as the system"), "auto")).ToList();
        LanguageBox.ItemsSource = languages;
        LanguageBox.SelectedItem = languages.FirstOrDefault(c => (string)c.Value == Strings.Setting) ?? languages[0];
        LanguageBox.SelectionChanged += Language_Changed;
        var undo = new[] { new Choice(T("Off"), 0), new Choice(N(5, "{0} second", "{0} seconds"), 5), new Choice(N(10, "{0} second", "{0} seconds"), 10), new Choice(N(20, "{0} second", "{0} seconds"), 20), new Choice(N(30, "{0} second", "{0} seconds"), 30) };
        UndoSeconds.ItemsSource = undo;
        UndoSeconds.SelectedItem = undo.FirstOrDefault(c => (int)c.Value == s.UndoSeconds) ?? undo[2];
        SyncMinutes.Text = s.SyncMinutes.ToString();
        DataPath.Text = Settings.Folder;
        VersionText.Text = T("Mail Labs {0}. New versions are announced from github.com/limburatorul/mail-labs.", Updater.Current);
        QuickTextList.ItemsSource = s.Templates.ToList();
        BuildThemePicker();
        Closing += (_, _) => SaveAll();
        if (s.Accounts.Count > 0) AccountList.SelectedIndex = 0;
        if (newRule is not null)
        {
            s.Rules.Add(newRule);
            RuleList.ItemsSource = s.Rules.ToList();
            TabFilters.IsChecked = true;
            RuleList.SelectedItem = newRule;
        }
        if (tab == "Quick text") TabQuick.IsChecked = true;
    }

    void Tab_Changed(object? sender, RoutedEventArgs e)
    {
        if (PageAccounts is null) return;
        PageAccounts.IsVisible = TabAccounts.IsChecked == true;
        PageFilters.IsVisible = TabFilters.IsChecked == true;
        PagePrivacy.IsVisible = TabPrivacy.IsChecked == true;
        PageGeneral.IsVisible = TabGeneral.IsChecked == true;
        PageQuick.IsVisible = TabQuick.IsChecked == true;
        PageLook.IsVisible = TabLook.IsChecked == true;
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
        AKind.SelectedIndex = a.Kind switch { "pop3" => 1, "local" => 2, _ => 0 };
        AInHost.Text = a.InHost; AInPort.Text = a.InPort.ToString(); Select(AInSec, a.InSec); AUser.Text = a.User;
        AOutHost.Text = a.OutHost; AOutPort.Text = a.OutPort.ToString(); Select(AOutSec, a.OutSec); AOutUser.Text = a.OutUser;
        ALeave.IsChecked = a.LeaveOnServer; ASignature.Text = a.Signature;
        AccountStatus.Text = DetectStatus.Text = "";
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
        ServerFields.IsVisible = SaveNoCheck.IsVisible = kind != "local";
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
        var user = (AUser.Text ?? "").Trim();
        var a = new Account
        {
            Id = account.Id, Kind = kind, Email = email, DisplayName = (ADisplay.Text ?? "").Trim(), Name = (AName.Text ?? "").Trim(),
            InHost = (AInHost.Text ?? "").Trim(), InPort = int.TryParse(AInPort.Text, out var p1) ? p1 : 993, InSec = Chosen(AInSec, Sec.Ssl), User = user.Length > 0 ? user : email,
            OutHost = (AOutHost.Text ?? "").Trim(), OutPort = int.TryParse(AOutPort.Text, out var p2) ? p2 : 465, OutSec = Chosen(AOutSec, Sec.Ssl), OutUser = (AOutUser.Text ?? "").Trim(),
            LeaveOnServer = ALeave.IsChecked == true, Signature = ASignature.Text ?? "",
        };
        a.Password = APassword.Text;
        return a;
    }

    async void SaveAccount_Click(object? sender, RoutedEventArgs e) => await Save(check: true);
    async void SaveAccountNoCheck_Click(object? sender, RoutedEventArgs e) => await Save(check: false);

    async Task Save(bool check)
    {
        if (ReadForm() is not { } a) return;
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

    static ComboBox Combo(IEnumerable<Choice> items, object value, double width, Action<object> set)
    {
        var box = new ComboBox { ItemsSource = items.ToList(), Width = width, Margin = new Thickness(0, 0, 8, 10) };
        box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => c.Value.Equals(value));
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is Choice c) set(c.Value); };
        return box;
    }

    Button RemoveButton(Action remove)
    {
        var b = new Button { Content = Icons.Dismiss, Classes = { "icon" }, Margin = new Thickness(6, 0, 0, 10) };
        ToolTip.SetTip(b, T("Remove"));
        b.Click += (_, _) => { remove(); BuildRows(); };
        return b;
    }

    /// <summary>The rule's conditions and actions as rows of pickers, rebuilt whenever one is added, removed or changes kind.</summary>
    void BuildRows()
    {
        if (rule is null) return;
        CondList.Children.Clear();
        foreach (var c in rule.Conds)
        {
            var row = new DockPanel();
            var remove = RemoveButton(() => rule.Conds.Remove(c));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var field = Combo(Fields, c.Field, 140, v => c.Field = (Field)v);
            var op = Combo(Ops, c.Op, 150, v => c.Op = (Op)v);
            DockPanel.SetDock(field, Dock.Left); DockPanel.SetDock(op, Dock.Left);
            row.Children.Add(field); row.Children.Add(op);
            var value = new TextBox { Text = c.Value };
            value.TextChanged += (_, _) => c.Value = value.Text ?? "";
            row.Children.Add(value);
            CondList.Children.Add(row);
        }
        ActList.Children.Clear();
        foreach (var a in rule.Actions)
        {
            var row = new DockPanel();
            var remove = RemoveButton(() => rule.Actions.Remove(a));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var kind = Combo(Acts, a.Kind, 180, v => { a.Kind = (Act)v; Avalonia.Threading.Dispatcher.UIThread.Post(BuildRows); });
            DockPanel.SetDock(kind, Dock.Left);
            row.Children.Add(kind);
            if (a.Kind is Act.Move or Act.Copy) { var pick = Combo(folderChoices, a.Value, double.NaN, v => a.Value = (string)v); pick.HorizontalAlignment = HorizontalAlignment.Stretch; row.Children.Add(pick); }
            else if (a.Kind == Act.Tag) { var pick = Combo(TagChoices, a.Value, double.NaN, v => a.Value = (string)v); pick.HorizontalAlignment = HorizontalAlignment.Stretch; row.Children.Add(pick); }
            else row.Children.Add(new Panel());
            ActList.Children.Add(row);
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

    void RemoveRule_Click(object? sender, RoutedEventArgs e)
    {
        if (rule is null) return;
        s.Rules.Remove(rule);
        RuleList.ItemsSource = s.Rules.ToList();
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

    // ---------- appearance ----------

    void BuildThemePicker()
    {
        ThemePicker.Children.Clear();
        foreach (var p in Palette.All)
        {
            var chosen = p.Key == s.Theme;
            var t = AppTheme.Resolve(p);
            var swatch = new Grid { Width = 112, Height = 64 };
            swatch.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(AppTheme.C(t.Ground)) });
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
        s.SpamFilter = SpamOn.IsChecked == true;
        s.SpamThreshold = (int)Threshold.Value;
        s.CloseToTray = CloseToTray.IsChecked == true;
        s.InboxCategories = InboxCategories.IsChecked == true;
        if (UndoSeconds.SelectedItem is Choice { Value: int u }) s.UndoSeconds = u;
        if (int.TryParse(SyncMinutes.Text, out var m) && m is >= 1 and <= 1440) s.SyncMinutes = m;
        foreach (var r in s.Rules)
        {
            r.Conds.RemoveAll(c => c.Value.Length == 0 && c.Field != Field.HasAttachment);
            r.Actions.RemoveAll(a => a.Kind is Act.Move or Act.Copy or Act.Tag && a.Value.Length == 0);
        }
        s.Templates.RemoveAll(t => t.Text.Trim().Length == 0);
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
