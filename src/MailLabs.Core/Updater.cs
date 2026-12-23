using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Self-update from the public GitHub releases. packaging\build-release.ps1 -Publish puts two files on each release:
///
///   latest.json              which version it is, what changed, the installer's name, size and SHA-256
///   MailLabs-v&lt;v&gt;-setup.exe   the installer
///
/// "releases/latest/download/latest.json" always answers with the newest release's copy, without the API's rate limit.
///   • a check 3 s after launch and every hour (the app lives in the tray for days);
///   • a failed check (offline, 404, 5xx, a feed that doesn't read) throws, so it is never taken for "nothing newer";
///   • "Later" silences that version for this session only;
///   • the installer is downloaded only from this repository's release of that version, by a bare file name, and run
///     only when its size and SHA-256 are the ones the feed published. It installs for this Windows user, so no UAC.
/// </summary>
public static class Updater
{
    const string Repo = "https://github.com/limburatorul/mail-labs/releases/";

    public record Release(Version Version, string Notes, string SetupName, long Size, string Sha256);

    // The core library carries the app's version (Directory.Build.props). Until 0.14.4 it had none and read 1.0.0, so the
    // installed app thought itself newer than every release and never offered one.
    public static Version Current => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);
    static Version? dismissed;   // deliberately not persisted

    // No client-wide timeout: it would cut a slow installer download short. Each call brings its own.
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The check program points this elsewhere.</summary>
    public static string Feed = Repo + "latest/download/latest.json";

    public static bool Failed(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IOException;

    /// <summary>The latest release when it is newer than what's running, else null. Throws when the check itself failed.</summary>
    public static async Task<Release?> Check(bool manual)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, Feed);
        request.Headers.UserAgent.ParseAdd("MailLabs/" + Current);
        using var response = await Http.SendAsync(request, cts.Token);
        response.EnsureSuccessStatusCode();
        var release = Parse(await response.Content.ReadAsStringAsync(cts.Token));
        if (release.Version <= Current) return null;
        if (!manual && release.Version == dismissed) return null;
        return release;
    }

    /// <summary>Reads the feed. Anything missing or odd is a JsonException: a feed that can't be trusted is a failed check.</summary>
    public static Release Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Text(string name) => root.GetProperty(name).GetString() ?? "";
        if (!Version.TryParse(Text("version"), out var version)) throw new JsonException($"version \"{Text("version")}\" is not a version");
        // The phone's package sits beside the Windows installer in the same feed (apkName, apkSize, apkSha256); a release
        // without one is a failed check on the phone, never "nothing newer".
        string kind = OperatingSystem.IsAndroid() ? "apk" : "setup", ending = OperatingSystem.IsAndroid() ? ".apk" : "setup.exe";
        string setup = Text(kind + "Name"), sha = Text(kind + "Sha256");
        // The name becomes part of a download address and of a file path: a bare installer name, nothing else.
        if (setup != Path.GetFileName(setup) || setup.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !setup.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
            throw new JsonException($"\"{setup}\" is not an installer's file name");
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit)) throw new JsonException("the feed has no SHA-256 for the installer");
        long size = root.GetProperty(kind + "Size").GetInt64();
        if (size <= 0) throw new JsonException("the feed has no size for the installer");
        return new Release(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), Text("notes"), setup, size, sha);
    }

    public static void Dismiss(Release release) => dismissed = release.Version;

    /// <summary>Downloads the installer, reporting 0..1, and returns its path; one already here and whole is used. Throws IOException when it isn't what was published.</summary>
    public static async Task<string> Download(Release release, IProgress<double> progress, CancellationToken token)
    {
        string path = Path.Combine(Path.GetTempPath(), release.SetupName);
        if (File.Exists(path) && new FileInfo(path).Length == release.Size)
            try { Verify(path, release); return path; }
            catch (IOException) { }   // not what was published: downloaded again
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMinutes(30));
        var url = $"{Repo}download/v{release.Version}/{Uri.EscapeDataString(release.SetupName)}";
        using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var file = File.Create(path);
            var buffer = new byte[128 * 1024];
            long done = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, cts.Token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), cts.Token);
                done += n;
                if (done > release.Size) break;   // more than was published: stop, Verify refuses it
                progress.Report((double)done / release.Size);
            }
        }
        Verify(path, release);
        return path;
    }

    public static void Verify(string path, Release release)
    {
        long length = new FileInfo(path).Length;
        string? problem = length != release.Size ? T("The download is {0:N0} bytes, expected {1:N0}.", length, release.Size)
            : !Hash(path).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase) ? T("The download doesn't match the checksum published for it.")
            : null;
        if (problem is null) return;
        File.Delete(path);
        throw new IOException(problem);

        static string Hash(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    /// <summary>Runs the installer silently; it closes this copy, replaces it and starts the new one.</summary>
    public static void Install(string installer) =>
        Process.Start(new ProcessStartInfo(installer, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = true });
}
