using System.Diagnostics;

namespace MailLabs;

/// <summary>The few things done through the Linux desktop rather than the window: notifications, opening files and links.</summary>
static class Desktop
{
    /// <summary>A desktop notification (libnotify's notify-send, present on GNOME, KDE, Cinnamon, Xfce). Quietly nothing without it.</summary>
    public static void Notify(string title, string body)
    {
        try
        {
            var p = new ProcessStartInfo("notify-send") { UseShellExecute = false };
            foreach (var a in new[] { "--app-name=Mail Labs", "--icon=mail-labs", title, body }) p.ArgumentList.Add(a);
            Process.Start(p)?.Dispose();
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

    /// <summary>GNOME shows no notification-area icons without an extension, so closing to the tray would hide the app for good.</summary>
    public static bool HasTray => !(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("GNOME", StringComparison.OrdinalIgnoreCase);
}
