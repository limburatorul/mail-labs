using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>The update bar in the sidebar.</summary>
public partial class MainWindow
{
    Updater.Release? update;
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };

    void InitUpdates()
    {
        updateTimer.Tick += async (_, _) => await CheckForUpdate(manual: false);
        updateTimer.Start();
        Loaded += async (_, _) => { await Task.Delay(3000); await CheckForUpdate(manual: false); };
        Theme.Changed += RefreshCalendar;   // the month grid is drawn in code with the theme's brushes
    }

    /// <summary>For Settings' "Check for updates": a sentence for the user. Automatic checks stay quiet when they fail.</summary>
    public async Task<string> CheckForUpdate(bool manual)
    {
        Updater.Release? found;
        try { found = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            return T("Couldn't check for updates: no connection, or GitHub is busy. Try again later.");
        }
        if (found is null) return T("Mail Labs {0} is the latest version.", Updater.Current);
        update = found;
        UpdateText.Text = T("Mail Labs {0} is available", found.Version);
        UpdateNotes.Text = found.Notes.Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ')).FirstOrDefault(l => l.Length > 0) ?? "";
        UpdateButtons.Visibility = Visibility.Visible;
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateBar.Visibility = Visibility.Visible;
        return T("Mail Labs {0} is available (you have {1}). Install it from the bar in the sidebar.", found.Version, Updater.Current);
    }

    void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        if (update is not null) Updater.Dismiss(update);
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (update is null) return;
        UpdateButtons.Visibility = Visibility.Collapsed;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateNotes.Text = T("Downloading…");
        try
        {
            var path = await Updater.Download(update, new Progress<double>(p => { UpdateProgress.Value = p; UpdateNotes.Text = $"{T("Downloading…")} {p:P0}"; }), CancellationToken.None);
            UpdateNotes.Text = T("Installing… Mail Labs restarts by itself.");
            RememberWindow();   // Setup ends this copy without closing its window
            s.Save();
            Updater.Install(path);   // Setup closes this copy, replaces it and starts the new one
        }
        catch (Exception ex) when (Updater.Failed(ex) || ex is Win32Exception or UnauthorizedAccessException)
        {
            UpdateNotes.Text = T("The update didn't install: {0}", ex.Message);
            UpdateButtons.Visibility = Visibility.Visible;
            UpdateProgress.Visibility = Visibility.Collapsed;
        }
    }
}
