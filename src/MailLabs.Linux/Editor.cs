using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>What the compose window and the signature editor in Settings share: the editable page in the web view and its toolbar's commands.</summary>
static class WebEditor
{
    /// <summary>The page can go nowhere and open nothing; the window drives it through InvokeScript.</summary>
    public static void Guard(NativeWebView view)
    {
        view.NavigationStarted += (_, e) => { if (e.Request is { } u && u.Scheme is not ("about" or "data") && u.Host != "mail.local") e.Cancel = true; };
        view.NewWindowRequested += (_, e) => e.Handled = true;
    }

    /// <summary>Loads the editable page (<see cref="Html.ComposePage"/>) with this text: scripts off for the page itself, so quoted mail can't run anything.</summary>
    public static void Show(NativeWebView view, string html) => view.NavigateToString(
        "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'none'\">" + Html.ComposePage(html),
        new Uri("https://mail.local/compose"));

    /// <summary>What the page holds now; <paramref name="fallback"/> while there is no page to ask.</summary>
    public static async Task<string> Read(NativeWebView view, string fallback)
    {
        var r = await view.InvokeScript("document.getElementById('ed').innerHTML");
        if (r is null) return fallback;
        // Some engines hand back the value as JSON, some as it is.
        if (r.Length >= 2 && r[0] == '"' && r[^1] == '"') try { return JsonSerializer.Deserialize<string>(r) ?? ""; } catch (JsonException) { }
        return r;
    }

    /// <summary>
    /// The script for a toolbar button (its Tag): an execCommand, a link asked for, a picture picked. Null when there is
    /// nothing to do. A picture over <paramref name="maxPicture"/> bytes (0: any size) isn't taken, and <paramref name="say"/> is told why.
    /// </summary>
    public static async Task<string?> Command(Window owner, string cmd, int maxPicture = 0, Action<string>? say = null) => cmd switch
    {
        "quote" => "document.execCommand('formatBlock', false, 'blockquote')",
        "bigger" => "document.execCommand('fontSize', false, '5')",
        "smaller" => "document.execCommand('fontSize', false, '2')",
        "link" => await Dialogs.Input(owner, T("Link"), T("Address (https://…)"), "https://") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto"
            ? $"document.execCommand('createLink', false, {JsonSerializer.Serialize(u.AbsoluteUri)})" : null,
        "image" => await PickImage(owner, maxPicture, say),
        _ => $"document.execCommand('{cmd}')",
    };

    static async Task<string?> PickImage(Window owner, int max, Action<string>? say)
    {
        var picked = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Picture"), FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } path) return null;
        long size = new FileInfo(path).Length;
        if (max > 0 && size > max) { say?.Invoke(T("That picture is {0}. A signature's pictures can be up to {1}, as they go with every message.", Files.Size(size), Files.Size(max))); return null; }
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg");
        return $"document.execCommand('insertImage', false, 'data:image/{ext};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}')";
    }
}
