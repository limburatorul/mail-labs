using System.IO;
using System.Windows;
using System.Windows.Controls;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Settings, Signatures: the library, each signature edited as it will look, and which address starts with which.</summary>
public partial class SettingsWindow
{
    MailSignature? signature;   // the one in the editor
    bool signatureReady;        // its page is loaded: what the editor holds is this signature's
    bool loadingSignature, editorStarted, closingAsked, signaturesOpen;
    int signatureLoads;

    /// <summary>(none), then the library: what every signature picker offers.</summary>
    List<Choice> SignatureChoices() => [new(T("(none)"), ""), .. s.Signatures.Select(x => new Choice(x.Name, x.Id))];

    /// <summary>A picker shows the library as it is now, on the given signature (none when it is gone).</summary>
    void SetPicker(ComboBox box, string id)
    {
        var choices = SignatureChoices();
        box.DisplayMemberPath = "Text";
        box.SelectedValuePath = "Value";
        box.ItemsSource = choices;
        box.SelectedValue = choices.Any(c => (string)c.Value == id) ? id : "";
    }

    void InitSignatures()
    {
        SignatureList.ItemsSource = s.Signatures;
        ImportOutlookButton.Visibility = Directory.Exists(Sig.OutlookFolder) ? Visibility.Visible : Visibility.Collapsed;
        if (s.Signatures.Count > 0) SignatureList.SelectedIndex = 0;
        ShowDefaults();
    }

    // ---------- the editor ----------

    async void SignatureEditor_Loaded(object sender, RoutedEventArgs e)
    {
        if (editorStarted) return;   // the tab shows it again each time it is opened
        editorStarted = true;
        await StartSignatureEditor();
    }

    async Task StartSignatureEditor()
    {
        await WebEditor.Init(SignatureEditor, () => signature?.Html ?? "", async gone =>
        {
            // WebView2's process died: the signature is shown again as last kept (the control made anew when it is gone).
            signatureReady = false;
            if (gone) SignatureEditor = await WebEditor.Restart(SignatureEditor, fresh => { SignatureEditor = fresh; return StartSignatureEditor(); });
            else LoadSignature();
        });
        SignatureEditor.CoreWebView2.NavigationCompleted += (_, _) => signatureReady = true;
        LoadSignature();
    }

    void LoadSignature()
    {
        signatureReady = false;
        SignatureEditor.CoreWebView2?.Navigate(WebEditor.Page + "?" + ++signatureLoads);
    }

    /// <summary>
    /// What the editor holds goes into the signature it shows. Called before anything that needs it: another signature
    /// picked, a copy made, the tab or the window left. A pasted picture over the limit is left out, and said.
    /// </summary>
    async Task KeepSignature()
    {
        if (signature is not { } shown || !signatureReady) return;
        var html = Sig.WithoutBigPictures(await WebEditor.Read(SignatureEditor, shown.Html), out bool dropped);
        shown.Html = html == "<br>" ? "" : html;   // what an emptied editor holds
        if (dropped) SignatureStatus.Text = T("A picture over {0} was left out: a signature's pictures go with every message.", Files.Size(Sig.MaxPicture));
    }

    async void SignatureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingSignature) return;   // the list redrawn for a new name: the same one stays in the editor
        await KeepSignature();
        signature = SignatureList.SelectedItem as MailSignature;
        SignatureForm.Visibility = SignatureFrame.Visibility = signature is null ? Visibility.Hidden : Visibility.Visible;
        if (signature is null) return;
        loadingSignature = true;
        SigName.Text = signature.Name;
        loadingSignature = false;
        LoadSignature();
    }

    void SigName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (signature is null || loadingSignature) return;
        signature.Name = SigName.Text;
        loadingSignature = true;   // the list is redrawn with the same one selected: nothing to load again
        Relist(SignatureList, signature);
        loadingSignature = false;
        ShowDefaultPickers();
    }

    async void SignatureFormat_Click(object sender, RoutedEventArgs e)
    {
        if (SignatureEditor.CoreWebView2 is not { } w || signature is null || (sender as FrameworkElement)?.Tag is not string cmd) return;
        SignatureStatus.Text = "";
        if (WebEditor.Command(this, cmd, Sig.MaxPicture, why => SignatureStatus.Text = why) is not { } script) return;
        SignatureEditor.Focus();
        await w.ExecuteScriptAsync("document.getElementById('ed').focus();" + script);
    }

    // ---------- the library ----------

    void Select(MailSignature sig)
    {
        SignatureList.Items.Refresh();
        SignatureList.SelectedItem = sig;
        ShowDefaultPickers();
    }

    void AddSignature_Click(object sender, RoutedEventArgs e)
    {
        Select(Sig.Add(s, T("New signature"), ""));
        SigName.Focus();
        SigName.SelectAll();
    }

    async void DuplicateSignature_Click(object sender, RoutedEventArgs e)
    {
        if (signature is not { } from) return;
        await KeepSignature();
        Select(Sig.Add(s, from.Name, from.Html));   // the same name with a number
    }

    void RemoveSignature_Click(object sender, RoutedEventArgs e)
    {
        if (signature is not { } gone || !Dialogs.Confirm(this, T("Delete the signature {0}?", gone.Name), T("Delete"), danger: true)) return;
        signature = null;   // nothing of it to keep
        Sig.Remove(s, gone);
        SignatureList.Items.Refresh();
        SignatureList.SelectedIndex = s.Signatures.Count > 0 ? 0 : -1;
        ShowDefaults();
    }

    async void ImportOutlook_Click(object sender, RoutedEventArgs e)
    {
        await KeepSignature();
        int before = s.Signatures.Count, n = Sig.ImportOutlook(s);
        SignatureStatus.Text = n == 0 ? T("Nothing new to import from Outlook.") : N(n, "{0} signature imported from Outlook.", "{0} signatures imported from Outlook.");
        if (n == 0) return;
        var added = s.Signatures.Skip(before).ToList();
        var hosts = added.SelectMany(x => Sig.WebPictureHosts(x.Html)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hosts.Count > 0 && Dialogs.Confirm(this, T("Some pictures in these signatures are on the web ({0}). Download them once and keep them in the signature, so they show here and go with every message?", string.Join(", ", hosts)), T("Download")))
        {
            foreach (var x in added) x.Html = await Sig.EmbedWebPictures(x.Html);
            if (added.Any(x => Sig.WebPictureHosts(x.Html).Count > 0)) SignatureStatus.Text = T("Some pictures could not be downloaded; they stay links to the web.");
        }
        Select(s.Signatures[before]);
    }

    /// <summary>Every signature of the library into one file, pictures inside, for another Mail Labs.</summary>
    async void ExportSignatures_Click(object sender, RoutedEventArgs e)
    {
        await KeepSignature();
        var d = new Microsoft.Win32.SaveFileDialog { Filter = T("Signatures") + "|*.json", FileName = "Signatures.json" };
        if (d.ShowDialog(this) != true) return;
        try { Sig.Export(s, d.FileName); SignatureStatus.Text = N(s.Signatures.Count, "{0} signature exported.", "{0} signatures exported."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SignatureStatus.Text = ex.Message; }
    }

    async void ImportSignatures_Click(object sender, RoutedEventArgs e)
    {
        await KeepSignature();
        var d = new Microsoft.Win32.OpenFileDialog { Filter = T("Signatures") + "|*.json|" + T("All files") + "|*.*" };
        if (d.ShowDialog(this) != true) return;
        int before = s.Signatures.Count;
        SignatureStatus.Text = Sig.Import(s, d.FileName) switch
        {
            null => T("This isn't a Mail Labs signatures file, or it can't be read."),
            0 => T("Nothing new in this file."),
            var n => N(n.Value, "{0} signature imported.", "{0} signatures imported."),
        };
        if (s.Signatures.Count > before) Select(s.Signatures[before]);
        ShowDefaults();   // addresses here that used them there
    }

    // ---------- defaults: which address starts with which signature ----------

    /// <summary>Every address that sends, the one shown kept; then its two pickers.</summary>
    void ShowDefaults()
    {
        var ids = s.Accounts.Where(a => a.Kind != "local").SelectMany(a => a.Identities).ToList();
        var keep = DefaultFor.SelectedItem as Identity;
        loadingSignature = true;
        DefaultFor.ItemsSource = ids;
        DefaultFor.SelectedItem = ids.FirstOrDefault(i => keep is not null && i.Account.Id == keep.Account.Id && i.Email.Equals(keep.Email, StringComparison.OrdinalIgnoreCase)) ?? ids.FirstOrDefault();
        loadingSignature = false;
        DefaultsBox.IsEnabled = ids.Count > 0;
        ShowDefaultPickers();
    }

    void ShowDefaultPickers()
    {
        var id = DefaultFor.SelectedItem as Identity;
        loadingSignature = true;
        SetPicker(DefaultNew, id?.SignatureNew ?? "");
        SetPicker(DefaultReply, id?.SignatureReply ?? "");
        loadingSignature = false;
    }

    void DefaultFor_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!loadingSignature) ShowDefaultPickers(); }

    void Default_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loadingSignature || DefaultFor.SelectedItem is not Identity id || (sender as ComboBox)?.SelectedValue is not string sig) return;
        bool forNew = sender == DefaultNew;
        void Set(Identity x) { if (forNew) x.SignatureNew = sig; else x.SignatureReply = sig; }
        Set(id);
        // The account's own address is made anew from the account on every read: the account keeps its defaults.
        if (id.IsDefault) { if (forNew) id.Account.SignatureNew = sig; else id.Account.SignatureReply = sig; }
        s.Save();
        // The same account open in the Accounts tab shows the same, so saving it there doesn't put the old choice back.
        if (account?.Id != id.Account.Id) return;
        if (id.IsDefault) SetPicker(forNew ? ASigNew : ASigReply, sig);
        else if (aliases.FirstOrDefault(x => x.Email.Trim().Equals(id.Email, StringComparison.OrdinalIgnoreCase)) is { } copy) Set(copy);
    }

    // ---------- the same two pickers where the account and its identities are edited ----------

    /// <summary>The account form's pickers on the library as it is now, keeping what they show.</summary>
    void RefreshAccountPickers()
    {
        SetPicker(ASigNew, ASigNew.SelectedValue as string ?? "");
        SetPicker(ASigReply, ASigReply.SelectedValue as string ?? "");
        IdentityList.Items.Refresh();   // its rows fill their pickers as they load
    }

    void IdentitySignature_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox { DataContext: Identity x } box) SetPicker(box, (string)box.Tag == "New" ? x.SignatureNew : x.SignatureReply);
    }

    void IdentitySignature_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: Identity x, IsLoaded: true, SelectedValue: string sig } box) return;
        if ((string)box.Tag == "New") x.SignatureNew = sig; else x.SignatureReply = sig;
    }

    /// <summary>A tab or a sub-tab of Accounts was opened: coming to Signatures shows who uses which, leaving it keeps what was written.</summary>
    async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs && e.OriginalSource != AccountTabs) return;   // not a list or a picker inside a tab
        if (((TabControl)e.OriginalSource).SelectedItem is TabItem { Content: UIElement page }) Motion.Enter(page, dx: 12, dy: 0);   // SelectedContent is still the old page here
        bool now = Tabs.SelectedItem == AccountsTab && AccountTabs.SelectedItem == SignaturesTab;
        if (now == signaturesOpen) return;
        signaturesOpen = now;
        if (now) ShowDefaults();
        else { await KeepSignature(); RefreshAccountPickers(); }
    }
}
