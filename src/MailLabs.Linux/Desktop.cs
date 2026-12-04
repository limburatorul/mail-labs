using System.Diagnostics;

namespace MailLabs;

/// <summary>The few things done through the Linux desktop rather than the window: notifications, opening files and links.</summary>
static class Desktop
{
    /// <summary>
    /// A desktop notification (libnotify's notify-send, present on GNOME, KDE, Cinnamon, Xfce). Quietly nothing without it.
    /// <paramref name="actions"/>: its buttons ("default" is a click on it); <paramref name="chosen"/> hears the one pressed.
    /// A notify-send older than 0.7.10 doesn't know buttons: then it shows without them.
    /// </summary>
    public static async void Notify(string title, string body, (string Key, string Label)[]? actions = null, Action<string>? chosen = null)
    {
        try
        {
            var p = new ProcessStartInfo("notify-send") { UseShellExecute = false, RedirectStandardOutput = actions is not null, RedirectStandardError = actions is not null };
            p.ArgumentList.Add("--app-name=Mail Labs"); p.ArgumentList.Add("--icon=mail-labs");
            if (actions is not null)
            {
                p.ArgumentList.Add("--wait");   // stays to say which button, if any, was pressed
                foreach (var (key, label) in actions) p.ArgumentList.Add($"--action={key}={label}");
            }
            p.ArgumentList.Add(title); p.ArgumentList.Add(body);
            using var run = Process.Start(p);
            if (run is null || actions is null) return;
            var errors = run.StandardError.ReadToEndAsync();
            var pressed = (await run.StandardOutput.ReadToEndAsync()).Trim();
            await run.WaitForExitAsync();
            if (pressed.Length == 0 && (await errors).Contains("--action", StringComparison.Ordinal)) Notify(title, body);
            else if (pressed.Length > 0) chosen?.Invoke(pressed);
        }
        catch (System.ComponentModel.Win32Exception) { }   // no notify-send on this system
    }

    /// <summary>A file or a web address in the program the desktop uses for it (xdg-open).</summary>
    public static void Open(string target)
    {
        try
        {
            var p = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            p.ArgumentList.Add(target);
            Process.Start(p)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>
    /// The desktop's "enable animations" (GNOME's, or Cinnamon's on Cinnamon), which is what GTK's gtk-enable-animations
    /// follows. On when there is no such setting.
    /// </summary>
    public static bool Animations { get; } = ReadAnimations();

    static bool ReadAnimations()
    {
        var schema = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("Cinnamon", StringComparison.OrdinalIgnoreCase)
            ? "org.cinnamon.desktop.interface" : "org.gnome.desktop.interface";
        try
        {
            var p = new ProcessStartInfo("gsettings") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "get", schema, "enable-animations" }) p.ArgumentList.Add(a);
            using var gs = Process.Start(p);
            return gs is null || gs.StandardOutput.ReadToEnd().Trim() != "false";
        }
        catch (System.ComponentModel.Win32Exception) { return true; }   // no gsettings on this system
    }

    /// <summary>GNOME shows no notification-area icons without an extension, so closing to the tray would hide the app for good.</summary>
    public static bool HasTray => !(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("GNOME", StringComparison.OrdinalIgnoreCase);
}
