using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Settings for the mail tools: Quick Steps, colour rules, saved searches, templates, blocked and allowed senders.</summary>
public partial class SettingsWindow
{
    QuickStep? step;
    ColorRule? color;
    SavedSearch? saved;
    MessageTemplate? template;
    bool loadingTool;
    TextBox? placeholderBox;

    /// <summary>The colours a rule can paint a row with (data colours, the same in every theme).</summary>
    static readonly (string Hex, string Name)[] Swatches =
    [
        ("#D70015", /*T*/ "Red"), ("#E08A00", /*T*/ "Orange"), ("#C9A400", /*T*/ "Yellow"), ("#1A7F37", /*T*/ "Green"), ("#0F8C8C", /*T*/ "Teal"),
        ("#0068D9", /*T*/ "Blue"), ("#8E44AD", /*T*/ "Purple"), ("#C2185B", /*T*/ "Pink"), ("#6E6E73", /*T*/ "Gray"),
    ];

    void InitTools()
    {
        StepList.ItemsSource = s.QuickSteps;
        ColorList.ItemsSource = s.ColorRules;
        SearchList.ItemsSource = s.SavedSearches;
        TemplateList.ItemsSource = s.MessageTemplates;
        SearchAccount.ItemsSource = new List<object> { new Account { Name = T("Every account"), Id = "" } }.Concat(s.Accounts).ToList();
        ScreenerOn.IsChecked = s.ScreenerOn;
        VipOnly.IsChecked = s.VipOnly;
        VacationAccount.ItemsSource = s.Accounts.Where(a => a.Kind == "imap").ToList();
        VacationAccount.SelectedIndex = 0;
        VacationSubject.Text = s.VacationSubject.Length > 0 ? s.VacationSubject : T("Out of office");
        VacationText.Text = s.VacationText;
        (LdapUrl.Text, LdapBase.Text, LdapUser.Text) = (s.LdapUrl, s.LdapBase, s.LdapUser);
        if (s.LdapSecret is not null) LdapPassword.Password = Ldap.Password(s) ?? "";
        BlockedToSpam.IsChecked = s.BlockedToSpam;
        ShowEntries();
        foreach (var (hex, name) in Swatches)
        {
            var b = new RadioButton { Style = (Style)FindResource("Swatch"), Background = ColorBrush.Of(hex), Tag = hex, GroupName = "Swatch", ToolTip = T(name) };
            AutomationProperties.SetName(b, T(name));
            b.Checked += (_, _) =>
            {
                if (color is null || loadingTool) return;
                color.Color = hex;
                Relist(ColorList, color);
            };
            ColorPicker.Children.Add(b);
        }
    }

    /// <summary>A list shows a changed name (or order) and keeps its selection.</summary>
    static void Relist(ListBox list, object keep)
    {
        list.Items.Refresh();
        list.SelectedItem = keep;
    }

    static void Shift<T>(List<T> list, T? item, int by, ListBox box) where T : class
    {
        if (item is null) return;
        int i = list.IndexOf(item), j = i + by;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        Relist(box, item);
    }

    // ---------- Quick Steps ----------

    void StepList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        step = StepList.SelectedItem as QuickStep;
        StepForm.Visibility = step is null ? Visibility.Hidden : Visibility.Visible;
        if (step is null) return;
        loadingTool = true;
        StepName.Text = step.Name;
        StepActs.ItemsSource = step.Actions;
        StepActs.Items.Refresh();
        loadingTool = false;
    }

    void StepName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (step is null || loadingTool) return;
        step.Name = StepName.Text;
        Relist(StepList, step);
    }

    void AddStep_Click(object sender, RoutedEventArgs e)
    {
        var q = new QuickStep { Actions = [new RuleAction { Kind = Act.MarkRead }] };
        s.QuickSteps.Add(q);
        Relist(StepList, q);
        StepName.Focus();
        StepName.SelectAll();
    }

    void RemoveStep_Click(object sender, RoutedEventArgs e)
    {
        if (step is null) return;
        s.QuickSteps.Remove(step);
        StepList.Items.Refresh();
    }

    void StepUp_Click(object sender, RoutedEventArgs e) => Shift(s.QuickSteps, step, -1, StepList);
    void StepDown_Click(object sender, RoutedEventArgs e) => Shift(s.QuickSteps, step, 1, StepList);
    void AddStepAct_Click(object sender, RoutedEventArgs e) { step?.Actions.Add(new RuleAction()); StepActs.Items.Refresh(); }

    // ---------- colour rules ----------

    void ColorList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        color = ColorList.SelectedItem as ColorRule;
        ColorForm.Visibility = color is null ? Visibility.Hidden : Visibility.Visible;
        if (color is null) return;
        loadingTool = true;
        ColorName.Text = color.Name;
        ColorAll.IsChecked = color.MatchAll;
        ColorAny.IsChecked = !color.MatchAll;
        foreach (var b in ColorPicker.Children.OfType<RadioButton>()) b.IsChecked = ((string)b.Tag).Equals(color.Color, StringComparison.OrdinalIgnoreCase);
        ColorConds.ItemsSource = color.Conds;
        ColorConds.Items.Refresh();
        loadingTool = false;
    }

    void ColorName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (color is null || loadingTool) return;
        color.Name = ColorName.Text;
        Relist(ColorList, color);
    }

    void ColorMatch_Checked(object sender, RoutedEventArgs e) { if (color is not null && !loadingTool) color.MatchAll = ColorAll.IsChecked == true; }

    void AddColor_Click(object sender, RoutedEventArgs e)
    {
        var r = new ColorRule { Name = T("New color rule"), Conds = [new Cond()] };
        s.ColorRules.Add(r);
        Relist(ColorList, r);
        ColorName.Focus();
        ColorName.SelectAll();
    }

    void RemoveColor_Click(object sender, RoutedEventArgs e)
    {
        if (color is null) return;
        s.ColorRules.Remove(color);
        ColorList.Items.Refresh();
    }

    void ColorUp_Click(object sender, RoutedEventArgs e) => Shift(s.ColorRules, color, -1, ColorList);
    void ColorDown_Click(object sender, RoutedEventArgs e) => Shift(s.ColorRules, color, 1, ColorList);
    void AddColorCond_Click(object sender, RoutedEventArgs e) { color?.Conds.Add(new Cond()); ColorConds.Items.Refresh(); }

    // ---------- saved searches ----------

    void SearchList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        saved = SearchList.SelectedItem as SavedSearch;
        SearchForm.Visibility = saved is null ? Visibility.Hidden : Visibility.Visible;
        if (saved is null) return;
        loadingTool = true;
        SearchName.Text = saved.Name;
        SearchQuery.Text = saved.Query;
        SearchAccount.SelectedItem = SearchAccount.Items.Cast<Account>().FirstOrDefault(a => a.Id == (saved.AccountId ?? ""));
        FillSearchFolders();
        SearchUnread.IsChecked = saved.Quick.HasFlag(Store.Quick.Unread);
        SearchStarred.IsChecked = saved.Quick.HasFlag(Store.Quick.Flagged);
        SearchAttach.IsChecked = saved.Quick.HasFlag(Store.Quick.Attachments);
        loadingTool = false;
    }

    /// <summary>One folder of the account chosen (any account's with Every account), or all of them.</summary>
    void FillSearchFolders()
    {
        if (saved is null) return;
        var account = saved.AccountId;
        SearchFolder.ItemsSource = FolderChoices.Where(c => account is null || ((string)c.Value).StartsWith(account + "|", StringComparison.Ordinal))
            .Prepend(new Choice(T("All folders"), "")).ToList();
        SearchFolder.SelectedValue = saved.Folder ?? "";
    }

    void SearchField_Changed(object sender, RoutedEventArgs e)
    {
        if (saved is null || loadingTool) return;
        saved.Name = SearchName.Text;
        saved.Query = SearchQuery.Text.Trim();
        saved.Quick = (SearchUnread.IsChecked == true ? Store.Quick.Unread : 0) | (SearchStarred.IsChecked == true ? Store.Quick.Flagged : 0) | (SearchAttach.IsChecked == true ? Store.Quick.Attachments : 0);
        if (sender == SearchName) Relist(SearchList, saved);
    }

    void SearchAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (saved is null || loadingTool) return;
        saved.AccountId = SearchAccount.SelectedItem is Account { Id.Length: > 0 } a ? a.Id : null;
        if (saved.AccountId is { } id && saved.Folder is { } f && !f.StartsWith(id + "|", StringComparison.Ordinal)) saved.Folder = null;
        loadingTool = true;
        FillSearchFolders();
        loadingTool = false;
    }

    void SearchFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (saved is null || loadingTool) return;
        saved.Folder = SearchFolder.SelectedValue is string { Length: > 0 } f ? f : null;
    }

    void AddSearch_Click(object sender, RoutedEventArgs e)
    {
        var x = new SavedSearch();
        s.SavedSearches.Add(x);
        Relist(SearchList, x);
        SearchName.Focus();
        SearchName.SelectAll();
    }

    void RemoveSearch_Click(object sender, RoutedEventArgs e)
    {
        if (saved is null) return;
        s.SavedSearches.Remove(saved);
        SearchList.Items.Refresh();
    }

    // ---------- message templates ----------

    void TemplateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        template = TemplateList.SelectedItem as MessageTemplate;
        TemplateForm.Visibility = template is null ? Visibility.Hidden : Visibility.Visible;
        if (template is null) return;
        loadingTool = true;
        TplName.Text = template.Name; TplSubject.Text = template.Subject;
        TplTo.Text = template.To; TplCc.Text = template.Cc; TplBcc.Text = template.Bcc; TplBody.Text = template.Body;
        ShowTplFiles();
        loadingTool = false;
    }

    void ShowTplFiles() => TplFiles.ItemsSource = template?.Attachments.Select(p => new Choice(Path.GetFileName(p), p)).ToList();

    void Template_Changed(object sender, TextChangedEventArgs e)
    {
        if (template is null || loadingTool) return;
        template.Name = TplName.Text; template.Subject = TplSubject.Text;
        template.To = TplTo.Text.Trim(); template.Cc = TplCc.Text.Trim(); template.Bcc = TplBcc.Text.Trim(); template.Body = TplBody.Text;
        if (sender == TplName) Relist(TemplateList, template);
    }

    void TemplateBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e) => placeholderBox = (TextBox)sender;

    /// <summary>The placeholders, each with what it becomes; the one picked goes where the caret was (the text, or the subject).</summary>
    void Placeholder_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (token, meaning) in MessageTemplate.Placeholders)
        {
            var item = new MenuItem { Header = token, InputGestureText = meaning };
            item.Click += (_, _) =>
            {
                var box = placeholderBox ?? TplBody;
                int at = box.CaretIndex;
                box.Text = box.Text.Insert(at, token);
                box.Focus();
                box.CaretIndex = at + token.Length;
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void AddTplFile_Click(object sender, RoutedEventArgs e)
    {
        if (template is null) return;
        var d = new OpenFileDialog { Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        template.Attachments.AddRange(d.FileNames.Where(f => !template.Attachments.Contains(f)));
        ShowTplFiles();
    }

    void RemoveTplFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) template?.Attachments.Remove(path);
        ShowTplFiles();
    }

    void AddTemplate_Click(object sender, RoutedEventArgs e)
    {
        var t = new MessageTemplate();
        s.MessageTemplates.Add(t);
        Relist(TemplateList, t);
        TplName.Focus();
        TplName.SelectAll();
    }

    void RemoveTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (template is null) return;
        s.MessageTemplates.Remove(template);
        TemplateList.Items.Refresh();
    }

    // ---------- out-of-office reply (Sieve, on the server) ----------

    async void Vacation_Click(object sender, RoutedEventArgs e)
    {
        if (VacationAccount.SelectedItem is not Account a) return;
        bool on = (string)((FrameworkElement)sender).Tag == "on";
        if (on && VacationText.Text.Trim().Length == 0) { Dialogs.Tell(this, T("Write the reply first.")); return; }
        s.VacationSubject = VacationSubject.Text.Trim();
        s.VacationText = VacationText.Text;
        s.VacationOn.Remove(a.Id);
        if (on) s.VacationOn.Add(a.Id);
        var why = await Sieve.Update(s, a);
        if (why is not null) { s.VacationOn.Remove(a.Id); if (!on) s.VacationOn.Add(a.Id); }   // as it still is on the server
        Dialogs.Tell(this, why ?? (on ? T("The out-of-office reply is on for {0}.", a.Email) : T("The out-of-office reply is off for {0}.", a.Email)));
    }

    // ---------- company directory (LDAP) ----------

    async void LdapTest_Click(object sender, RoutedEventArgs e)
    {
        (s.LdapUrl, s.LdapBase, s.LdapUser) = (LdapUrl.Text.Trim(), LdapBase.Text.Trim(), LdapUser.Text.Trim());
        Ldap.SetPassword(s, LdapPassword.Password);
        s.Save();
        if (s.LdapUrl.Length == 0) return;
        try
        {
            var found = await Ldap.Search(s, "a", 5);
            Dialogs.Tell(this, T("The directory answered: {0} found for a test search.", found.Count));
        }
        catch (Exception x) when (x is IOException or System.Net.Sockets.SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        { Dialogs.Tell(this, x.Message); }
    }

    // ---------- blocked and allowed senders ----------

    void ShowEntries()
    {
        BlockedList.ItemsSource = s.Blocked.ToList();
        AllowedList.ItemsSource = s.ScreenerAllowed.ToList();
        VipList.ItemsSource = s.VipSenders.ToList();
    }

    void AddEntry_Click(object sender, RoutedEventArgs e) => AddEntry((string)((FrameworkElement)sender).Tag);

    void Entry_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddEntry((string)((FrameworkElement)sender).Tag);
        e.Handled = true;
    }

    /// <summary>An address, or "@domain" for everyone there. Blocking here keeps the mail already received where it is.</summary>
    void AddEntry(string which)
    {
        var box = which switch { "blocked" => BlockedEntry, "vip" => VipEntry, _ => AllowedEntry };
        var entry = box.Text.Trim();
        if (entry.Length == 0) return;
        bool ok = entry.StartsWith('@')
            ? entry.Length > 3 && entry.IndexOf('.') > 1 && !entry[1..].Contains('@') && !entry.Contains(' ')
            : entry.Contains('@') && MimeKit.MailboxAddress.TryParse(entry, out _);
        if (!ok) { Dialogs.Tell(this, T("That email address doesn't look right.")); return; }
        if (which == "blocked") Senders.Block(entry, existing: false);
        else if (which == "vip") { if (!s.VipSenders.Contains(entry, StringComparer.OrdinalIgnoreCase)) s.VipSenders.Add(entry); }
        else Screener.Approve(entry);
        box.Text = "";
        ShowEntries();
    }

    void RemoveEntry_Click(object sender, RoutedEventArgs e)
    {
        var which = (string)((FrameworkElement)sender).Tag;
        foreach (var x in (which switch { "blocked" => BlockedList, "vip" => VipList, _ => AllowedList }).SelectedItems.Cast<string>().ToList())
        {
            if (which == "blocked") Senders.Unblock(x);
            else if (which == "vip") s.VipSenders.Remove(x);
            else s.ScreenerAllowed.Remove(x);
        }
        ShowEntries();
    }
}
