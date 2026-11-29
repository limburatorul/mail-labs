using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>What the compose window and the signature editor in Settings share: the editable page in a WebView2 and its toolbar's commands.</summary>
static class WebEditor
{
    /// <summary>
    /// Makes a WebView2 the editor: the page (<see cref="Html.ComposePage"/> of <paramref name="body"/>, asked for on
    /// every load) can run nothing and go nowhere; the window drives it through ExecuteScriptAsync. The caller navigates
    /// to <see cref="Page"/> when its own handlers are on.
    /// </summary>
    public static async Task Init(WebView2 view, Func<string> body)
    {
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.Folder, "WebView2"));
        await view.EnsureCoreWebView2Async(env);
        var w = view.CoreWebView2;
        w.Settings.AreDevToolsEnabled = false;
        w.Settings.AreHostObjectsAllowed = false;
        w.Settings.IsWebMessageEnabled = false;
        w.Settings.IsGeneralAutofillEnabled = false;
        w.AddWebResourceRequestedFilter("https://mail.local/*", CoreWebView2WebResourceContext.All);
        w.WebResourceRequested += (_, e) =>
            // Scripts off for the page itself (quoted mail can't run anything); the window's own formatting commands come in through ExecuteScriptAsync.
            e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(Html.ComposePage(body()))), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'none'");
        w.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://mail.local/", StringComparison.Ordinal)) e.Cancel = true; };
        w.NewWindowRequested += (_, e) => e.Handled = true;
    }

    public const string Page = "https://mail.local/compose";

    /// <summary>What the page holds now; <paramref name="fallback"/> while there is no page to ask (not loaded yet).</summary>
    public static async Task<string> Read(WebView2 view, string fallback) =>
        view.CoreWebView2 is { } w ? JsonSerializer.Deserialize<string>(await w.ExecuteScriptAsync("document.getElementById('ed').innerHTML")) ?? fallback : fallback;

    /// <summary>
    /// The script for a toolbar button (its Tag): an execCommand, a link asked for, a picture picked. Null when there is
    /// nothing to do. A picture over <paramref name="maxPicture"/> bytes (0: any size) isn't taken, and <paramref name="say"/> is told why.
    /// </summary>
    public static string? Command(Window owner, string cmd, int maxPicture = 0, Action<string>? say = null) => cmd switch
    {
        "quote" => "document.execCommand('formatBlock', false, 'blockquote')",
        "bigger" => "document.execCommand('fontSize', false, '5')",
        "smaller" => "document.execCommand('fontSize', false, '2')",
        "link" => Dialogs.Input(owner, T("Link"), T("Address (https://…)"), "https://") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto"
            ? $"document.execCommand('createLink', false, {JsonSerializer.Serialize(u.AbsoluteUri)})" : null,
        "image" => PickImage(owner, maxPicture, say),
        _ => $"document.execCommand('{cmd}')",
    };

    static string? PickImage(Window owner, int max, Action<string>? say)
    {
        var d = new OpenFileDialog { Filter = T("Pictures") + "|*.png;*.jpg;*.jpeg;*.gif;*.webp" };
        if (d.ShowDialog(owner) != true) return null;
        long size = new FileInfo(d.FileName).Length;
        if (max > 0 && size > max) { say?.Invoke(T("That picture is {0}. A signature's pictures can be up to {1}, as they go with every message.", Files.Size(size), Files.Size(max))); return null; }
        var ext = Path.GetExtension(d.FileName).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg");
        return $"document.execCommand('insertImage', false, 'data:image/{ext};base64,{Convert.ToBase64String(File.ReadAllBytes(d.FileName))}')";
    }
}
