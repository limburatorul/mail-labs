using System.Diagnostics;
using System.Text;
using MailLabs;

// mail-labs.exe (Windows): "mail-labs --do <command> …" from PowerShell, cmd or a script. A console program, so the
// shell waits for it, shows what it prints, gives it its input and gets its exit code. It is the same client
// MailLabs.exe is when started with --do (Automation.cs): it asks the running app over the pipe, and starts
// MailLabs.exe from its own folder in the notification area when a command needs the app. It never opens the window.

var app = Path.Combine(AppContext.BaseDirectory, "MailLabs.exe");
if (File.Exists(Path.ChangeExtension(app, ".dll")) && System.Reflection.AssemblyName.GetAssemblyName(Path.ChangeExtension(app, ".dll")).Version is { } v)
    Automation.Version = v.ToString(3);
// A console is written to as Unicode whatever its code page (a subject in Polish or Japanese); the code page is left alone.
if (!Console.IsOutputRedirected || !Console.IsErrorRedirected) Console.OutputEncoding = Encoding.Unicode;

// Passwords are encrypted for the Windows user by the app (DPAPI, App.xaml.cs): these two it does itself, without a
// window, and its answer is passed on. Wrong arguments are refused there the same way, before anything starts.
if (args is ["--do", var command, ..] && command.ToLowerInvariant() is "export-secrets" or "import-secrets")
{
    var psi = new ProcessStartInfo(app) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
    foreach (var a in args) psi.ArgumentList.Add(a);
    try
    {
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        Automation.Print(p.StandardOutput.ReadToEnd(), error: false);
        Automation.Print(err.Result, error: true);
        p.WaitForExit();
        return p.ExitCode;
    }
    catch (System.ComponentModel.Win32Exception e) { Automation.Print("Mail Labs couldn't start: " + e.Message, error: true); return 2; }
}
return Automation.CommandLine(args);
