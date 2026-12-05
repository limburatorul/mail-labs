using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Settings, Signatures: the library, each signature edited as it will look, and which address starts with which.</summary>
public partial class SettingsWindow
{
    MailSignature? signature;   // the one in the editor
    bool signatureReady;        // its page is loaded: what the editor holds is this signature's
    bool loadingSignature, signaturesShown, closingAsked;

    /// <summary>(none), then the library: what every signature picker offers.</summary>
    List<Choice> SignatureChoices() => [new(T("(none)"), ""), .. s.Signatures.Select(x => new Choice(x.Name, x.Id))];

    /// <summary>A picker shows the library as it is now, on the given signature (none when it is gone).</summary>
    void SetPicker(ComboBox box, string id)
    {
        var choices = SignatureChoices();
        box.ItemsSource = choices;
        box.SelectedItem = choices.FirstOrDefault(c => (string)c.Value == id) ?? choices[0];
    }

    static string Picked(ComboBox box) => box.SelectedItem is Choice { Value: string id } ? id : "";

    void InitSignatures()
    {
        WebEditor.Guard(SignatureEditor);
        SignatureEditor.NavigationCompleted += (_, _) => signatureReady = true;
        // The web view exists once the window is open and its pane is on screen: asked to load before that, it shows nothing.
        Opened += (_, _) => LoadSignature();
        SignatureEditor.AdapterCreated += (_, _) => LoadSignature();
        SignatureEditor.ProcessTerminated += (_, _) => Dispatcher.UIThread.Post(LoadSignature);   // WebKit's process died: shown again as last kept
        Closing += async (_, e) =>
        {
            // The signature in the editor is asked of its page first, which takes a moment: the window closes right after.
            if (closingAsked || signature is null || !signatureReady) return;
            e.Cancel = true;
            closingAsked = true;
            await KeepSignature();
            Close();
        };
        SignatureList.ItemsSource = s.Signatures.ToList();
        if (s.Signatures.Count > 0) SignatureList.SelectedIndex = 0;
        ShowDefaults();
    }

    /// <summary>Called when a tab or sub-tab is chosen: coming to Signatures loads the editor, leaving it keeps what was written.</summary>
    void SyncSignatures()
    {
        if (TabQuick is null || SubSignatures is null || AliasList is null) return;   // still being built
        bool now = TabQuick.IsChecked == true && SubSignatures.IsChecked == true;
        if (now == signaturesShown) return;
        signaturesShown = now;
        if (now) { ShowDefaults(); Dispatcher.UIThread.Post(LoadSignature, DispatcherPriority.Loaded); }   // once the pane is on screen
        else { _ = KeepSignature(); RefreshAccountPickers(); }
    }

    // ---------- the editor ----------

    void LoadSignature()
    {
        if (signature is null || !signaturesShown) return;
        signatureReady = false;
        WebEditor.Show(SignatureEditor, signature.Html);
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

    async void SignatureList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (loadingSignature) return;   // the list redrawn for a new name: the same one stays in the editor
        await KeepSignature();
        signature = SignatureList.SelectedItem as MailSignature;
        SignatureForm.IsVisible = SignatureFrame.IsVisible = signature is not null;
        if (signature is null) return;
        loadingSignature = true;
        SigName.Text = signature.Name;
        loadingSignature = false;
        signatureReady = false;
        Dispatcher.UIThread.Post(LoadSignature, DispatcherPriority.Loaded);   // after the frame is shown
    }

    void SigName_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (signature is null || loadingSignature) return;
        signature.Name = SigName.Text ?? "";
        loadingSignature = true;
        SignatureList.ItemsSource = s.Signatures.ToList();
        SignatureList.SelectedItem = signature;
        loadingSignature = false;
        ShowDefaultPickers();
    }

    async void SignatureFormat_Click(object? sender, RoutedEventArgs e)
    {
        if (signature is null || (sender as Control)?.Tag is not string cmd) return;
        SignatureStatus.Text = "";
        if (await WebEditor.Command(this, cmd, Sig.MaxPicture, why => SignatureStatus.Text = why) is not { } script) return;
        SignatureEditor.Focus();
        await SignatureEditor.InvokeScript("document.getElementById('ed').focus();" + script);
    }

    // ---------- the library ----------

    void Select(MailSignature? sig)
    {
        SignatureList.ItemsSource = s.Signatures.ToList();
        SignatureList.SelectedItem = sig;
        ShowDefaultPickers();
    }

    void AddSignature_Click(object? sender, RoutedEventArgs e)
    {
        Select(Sig.Add(s, T("New signature"), ""));
        SigName.Focus();
        SigName.SelectAll();
    }

    async void DuplicateSignature_Click(object? sender, RoutedEventArgs e)
    {
        if (signature is not { } from) return;
        await KeepSignature();
        Select(Sig.Add(s, from.Name, from.Html));   // the same name with a number
    }

    async void RemoveSignature_Click(object? sender, RoutedEventArgs e)
    {
        if (signature is not { } gone || !await Dialogs.Confirm(this, T("Delete the signature {0}?", gone.Name), T("Delete"), danger: true)) return;
        signature = null;   // nothing of it to keep
        Sig.Remove(s, gone);
        Select(s.Signatures.FirstOrDefault());
        ShowDefaults();
    }

    static readonly FilePickerFileType SignatureFiles = new(T("Signatures")) { Patterns = ["*.json"] };

    /// <summary>Every signature of the library into one file, pictures inside, for another Mail Labs.</summary>
    async void ExportSignatures_Click(object? sender, RoutedEventArgs e)
    {
        await KeepSignature();
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "Signatures.json", FileTypeChoices = [SignatureFiles] });
        if (f?.TryGetLocalPath() is not { } path) return;
        try { Sig.Export(s, path); SignatureStatus.Text = N(s.Signatures.Count, "{0} signature exported.", "{0} signatures exported."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SignatureStatus.Text = ex.Message; }
    }

    async void ImportSignatures_Click(object? sender, RoutedEventArgs e)
    {
        await KeepSignature();
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Import…"), FileTypeFilter = [SignatureFiles, FilePickerFileTypes.All] });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path) return;
        int before = s.Signatures.Count;
        SignatureStatus.Text = Sig.Import(s, path) switch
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

    void DefaultFor_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (!loadingSignature) ShowDefaultPickers(); }

    void Default_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (loadingSignature || DefaultFor.SelectedItem is not Identity id || sender is not ComboBox { SelectedItem: Choice { Value: string sig } }) return;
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

    /// <summary>The account form's pickers on the library as it is now, keeping what they show.</summary>
    void RefreshAccountPickers()
    {
        SetPicker(ASigNew, Picked(ASigNew));
        SetPicker(ASigReply, Picked(ASigReply));
        BuildAliases();
    }
}
