using System.Net;
using System.Security.Cryptography;
using System.Text;
using MailLabs;

/// <summary>
/// The update that downloads itself, against a feed on this PC: fetched without a question, announced once, reused,
/// checked again before it is run. Nothing is ever started (Updater.Launch is replaced).
/// </summary>
static class UpdaterCheck
{
    public static async Task Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "maillabs-updater-check-" + Guid.NewGuid().ToString("N"));
        var listener = new HttpListener();
        var free = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        string site = $"http://localhost:{port}/";
        listener.Prefixes.Add(site);
        listener.Start();

        byte[] setup = Encoding.ASCII.GetBytes("the installer of version 99.0.0");
        byte[] served = setup;
        string sha = Convert.ToHexString(SHA256.HashData(setup)), name = "MailLabs-v99.0.0-setup.exe";
        int downloads = 0, status = 200;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext c;
                try { c = await listener.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                byte[] body;
                c.Response.StatusCode = 200;
                if (c.Request.Url!.AbsolutePath.EndsWith("latest.json"))
                    body = Encoding.UTF8.GetBytes($$"""{"version":"99.0.0","notes":"Faster","setupName":"{{name}}","setupSha256":"{{sha}}","setupSize":{{setup.Length}}}""");
                else
                {
                    Interlocked.Increment(ref downloads);
                    c.Response.StatusCode = status;
                    body = served;
                }
                try { c.Response.ContentLength64 = body.Length; await c.Response.OutputStream.WriteAsync(body); c.Response.Close(); }
                catch (Exception e) when (e is HttpListenerException or IOException) { }
            }
        });

        var (feed, releases, folder, launch) = (Updater.Feed, Updater.Releases, Updater.Folder, Updater.Launch);
        Updater.Feed = site + "latest.json";
        Updater.Releases = site;
        Updater.Folder = Path.Combine(root, "temp");
        int launched = 0;
        Updater.Launch = _ => { launched++; return Task.CompletedTask; };   // a setup that ends at once, having installed nothing
        Updater.Restart();

        async Task<Exception?> Fails(Func<Task> act) { try { await act(); return null; } catch (Exception ex) { return ex; } }
        bool Empty() => !Directory.Exists(Updater.Folder) || Directory.GetFiles(Updater.Folder).Length == 0;
        try
        {
            var release = (await Updater.Check(manual: false))!;
            Updater.Installed = false;
            check(!await Updater.Prepare(release) && downloads == 0, "update download: a copy Setup didn't install downloads nothing by itself");
            Updater.Installed = true;

            served = Encoding.ASCII.GetBytes("THE INSTALLER OF VERSION 99.0.0");
            var wrong = await Fails(() => Updater.Prepare(release));
            check(wrong is IOException && Empty() && Updater.Waiting is null && launched == 0, "update download: a wrong checksum is deleted, nothing run");
            served = setup;

            status = 500;
            var failed = await Fails(() => Updater.Prepare(release));
            check(failed is not null && Updater.Failed(failed) && Empty(), "update download: a failed download is a quiet failure");
            status = 200;
            downloads = 0;

            var both = await Task.WhenAll(Updater.Prepare(release), Updater.Prepare(release));
            check(both is [true, true] && downloads == 1 && File.ReadAllBytes(Updater.PathFor(release)).SequenceEqual(setup)
                  && Directory.GetFiles(Updater.Folder).Length == 1 && launched == 0,
                  "update download: found, it is downloaded by itself (once, even when two ask), not run; tried again after a failure");

            release = (await Updater.Check(manual: false))!;
            await Updater.Prepare(release);
            check(downloads == 1, "update download: the next check downloads nothing");

            Updater.Restart();
            release = (await Updater.Check(manual: false))!;
            await Updater.Prepare(release);
            check(downloads == 1 && Updater.Waiting?.Version == release.Version, "update download: after a restart the file is reused");

            Updater.Dismiss(release);
            Updater.Restart();
            release = (await Updater.Check(manual: false))!;
            await Updater.Prepare(release);
            var newer = release with { Version = new Version(99, 1, 0) };
            check(Updater.IsLater(release) && Updater.Waiting is not null && File.Exists(Updater.PathFor(release)) && !Updater.IsLater(newer),
                  "update download: \"Later\" keeps the small entry, after a restart too; a newer version comes back whole");

            File.WriteAllBytes(Updater.PathFor(release), Encoding.ASCII.GetBytes("something else put here instead"));
            var changed = await Fails(() => { Updater.Install(Updater.PathFor(release), release); return Task.CompletedTask; });
            check(changed is IOException && launched == 0 && !File.Exists(Updater.PathFor(release)) && Updater.Waiting is null,
                  "update download: a file changed after the download is deleted, never run");

            await Updater.Prepare(release);
            var ended = await Fails(() => Updater.Install(Updater.PathFor(release), release));
            check(downloads == 2 && launched == 1, "update download: it is fetched again, and the whole file is what Install runs");
            check(ended is IOException && Updater.Waiting is not null && File.Exists(Updater.PathFor(release)),
                  "update download: a setup that ends without installing is said, and the version stays on offer");

            File.WriteAllText(Path.Combine(Updater.Folder, "MailLabs-v0.0.1-setup.exe"), "old");
            await Updater.Check(manual: true);
            check(Directory.GetFiles(Updater.Folder, "*.exe").Select(Path.GetFileName).SequenceEqual([name]),
                  "update download: setups of other versions are deleted");
        }
        finally
        {
            listener.Close();
            (Updater.Feed, Updater.Releases, Updater.Folder, Updater.Launch) = (feed, releases, folder, launch);
            Updater.Restart();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
