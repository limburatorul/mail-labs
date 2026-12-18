using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Large attachments as links: the file goes to the user's Nextcloud / ownCloud (the calendar and contacts account already
/// added, its WebDAV under remote.php) into a "Mail Labs" folder, and a public read-only link is made for it (OCS share API).
/// </summary>
public static class Cloud
{
    /// <summary>Files bigger than this are offered as a link instead.</summary>
    public const long Large = 10 * 1024 * 1024;
    const string FolderName = "Mail Labs";

    /// <summary>A calendar and contacts account on Nextcloud / ownCloud (its address goes through remote.php), or null.</summary>
    public static DavAccount? Account() => Mailer.S.DavAccounts.FirstOrDefault(d => !d.Feed && !d.Google && d.Password is not null
        && d.Url.Contains("/remote.php", StringComparison.OrdinalIgnoreCase) && d.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>The server's root: what comes before remote.php.</summary>
    public static string Root(string url) => url[..url.IndexOf("/remote.php", StringComparison.OrdinalIgnoreCase)];

    /// <summary>Uploads the file and returns its public link; throws <see cref="DavException"/> with the reason when it can't.</summary>
    public static async Task<string> Share(DavAccount d, string file, CancellationToken ct = default)
    {
        var root = Root(d.Url);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(d.User + ":" + d.Password)));
        http.DefaultRequestHeaders.Add("OCS-APIRequest", "true");
        var name = Path.GetFileName(file);
        var folder = $"{root}/remote.php/dav/files/{Uri.EscapeDataString(d.User)}/{Uri.EscapeDataString(FolderName)}";
        await http.SendAsync(new HttpRequestMessage(new HttpMethod("MKCOL"), folder), ct);   // 405 when it is already there
        // The same name twice: a stamp keeps the earlier link pointing at its own file.
        var stored = $"{Path.GetFileNameWithoutExtension(name)} {DateTime.Now:yyyy-MM-dd HHmmss}{Path.GetExtension(name)}";
        await using (var stream = File.OpenRead(file))
        {
            using var put = await http.PutAsync($"{folder}/{Uri.EscapeDataString(stored)}", new StreamContent(stream), ct);
            if (!put.IsSuccessStatusCode) throw new DavException(T("The file couldn't be uploaded: {0}", (int)put.StatusCode + " " + put.ReasonPhrase));
        }
        using var share = await http.PostAsync($"{root}/ocs/v2.php/apps/files_sharing/api/v1/shares?format=json",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["path"] = $"/{FolderName}/{stored}", ["shareType"] = "3", ["permissions"] = "1" }), ct);
        var json = await share.Content.ReadAsStringAsync(ct);
        try
        {
            if (JsonDocument.Parse(json).RootElement.GetProperty("ocs").GetProperty("data").GetProperty("url").GetString() is { Length: > 0 } url) return url;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new DavException(T("The file was uploaded but no link could be made: {0}", (int)share.StatusCode + " " + share.ReasonPhrase));
    }

    /// <summary>What goes into the message for a shared file.</summary>
    public static string Html(string file, string url) =>
        $"<p>📎 <a href=\"{System.Net.WebUtility.HtmlEncode(url)}\">{System.Net.WebUtility.HtmlEncode(Path.GetFileName(file))}</a> ({Files.Size(new FileInfo(file).Length)})</p>";
}
