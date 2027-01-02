using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailLabs;
using MimeKit;

/// <summary>
/// Checks the full local copy and the reader's own connection (AccountSync.Download's choices, AccountSync.FetchNow):
/// which folders and messages come first, how many go in one FETCH, that what is here is skipped, and that the reader
/// asks with BODY.PEEK (nothing marked read) on a connection the background work doesn't hold. The server is a few
/// lines of IMAP on 127.0.0.1, nothing leaves the computer.
/// </summary>
static class SyncCheck
{
    public static void Run(Action<bool, string> check)
    {
        // ---- the order and the batches ----
        Store.FolderRow F(string path, string role) => new(0, "S1", path, path, role, 0, 0, true);
        var order = AccountSync.DownloadOrder([F("Trash", "trash"), F("Work", ""), F("Junk", "spam"), F("Sent", "sent"), F("INBOX", "inbox"),
            F("[Gmail]/All Mail", "all"), F("Archive", "archive"), F("Drafts", "drafts"), F("Starred", "flagged")]);
        check(string.Join(",", order.Select(f => f.Path)) == "INBOX,Sent,Drafts,Work,Archive,Junk,Trash",
            "download: inbox, sent, the other folders, Spam and Trash last; All Mail and Starred not at all");
        const long KB = 1024, MB = 1024 * KB;
        check(AccountSync.BatchSize([.. Enumerable.Repeat(100 * KB, 30)]) == 25, "download: at most 25 messages in one FETCH");
        check(AccountSync.BatchSize([.. Enumerable.Repeat(MB, 12)]) == 8, "download: and about 8 MB");
        check(AccountSync.BatchSize([20 * MB, KB]) == 1 && AccountSync.BatchSize([KB, 20 * MB]) == 1 && AccountSync.BatchSize([]) == 0,
            "download: a message bigger than that goes alone");

        // ---- how far a first sync is ----
        check(AccountSync.Fraction(1240, 8300) is > 0.149 and < 0.15 && AccountSync.Fraction(0, 8300) == 0 && AccountSync.Fraction(9000, 8300) == 1,
            "progress: the bar is what is done of the total, never past the end");
        check(AccountSync.Fraction(40, 0) == -1 && AccountSync.Fraction(0, -1) == -1, "progress: with no total the bar has no length");
        var (listText, listBar) = AccountSync.ListStatus("Inbox", 1240, 8300);
        check(listText.Contains(1240.ToString("N0")) && listText.Contains(8300.ToString("N0")) && listText.Contains("Inbox") && listBar is > 0.149 and < 0.15,
            "progress: the message list says how many are listed, of how many, and in which folder");
        var (unknownText, unknownBar) = AccountSync.ListStatus("Inbox", 1240, null);
        check(unknownText.Contains(1240.ToString("N0")) && !unknownText.Contains(8300.ToString("N0")) && unknownBar == -1, "progress: a total the server didn't give isn't made up");
        check(!AccountSync.ListStatus("Work", 8400, 8300).Text.Contains(8400.ToString("N0")), "progress: mail arriving meanwhile doesn't show more than there is");
        string heard = "";
        double? heardBar = null;
        void Hear(string id, string text, bool error, double? bar) { if (id == "S1") (heard, heardBar) = (text, bar); }
        Mailer.Status += Hear;
        Mailer.Report(new Account { Id = "S1" }, "half", bar: 0.5);
        check(heard == "half" && heardBar == 0.5 && Mailer.Said("S1") == ("half", false, 0.5), "progress: what is said about an account is kept for a sidebar built later");
        Mailer.Report(new Account { Id = "S1" }, "");
        Mailer.Status -= Hear;
        check(heardBar is null && Mailer.Said("S1").Bar is null && Mailer.Said("nobody") == ("", false, null), "progress: the bar goes when the sync says anything else");

        // ---- Google sign-in: the browser comes back to this computer, the code is exchanged with its PKCE proof ----
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var google = new HttpListener();
            google.Prefixes.Add($"http://localhost:{port}/");
            google.Start();
            string challenge = "", proved = "";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext cx;
                    try { cx = await google.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                    var form = System.Web.HttpUtility.ParseQueryString(await new StreamReader(cx.Request.InputStream).ReadToEndAsync());
                    string answer = "{\"error\":\"invalid_grant\"}";
                    if (form["grant_type"] == "authorization_code" && form["code"] == "c0de" && form["client_id"] == "check-client")
                    {
                        proved = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? ""))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                        answer = "{\"access_token\":\"A1\",\"refresh_token\":\"R1\",\"expires_in\":3600}";
                    }
                    else if (form["grant_type"] == "refresh_token" && form["refresh_token"] == "R2") answer = "{\"access_token\":\"A2\",\"expires_in\":3600}";
                    cx.Response.StatusCode = answer.Contains("error") ? 400 : 200;
                    await cx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                    cx.Response.Close();
                }
            });
            var (realId, realSecret) = (GoogleAuth.ClientId, GoogleAuth.ClientSecret);   // from GoogleAuth.Keys.cs, when the build has it
            GoogleAuth.ClientId = GoogleAuth.ClientSecret = "";
            check(!GoogleAuth.Offered("ana@gmail.com", ""), "google: with no client id the sign-in isn't offered");
            GoogleAuth.ClientId = "check-client";
            GoogleAuth.TokenUrl = $"http://localhost:{port}/token";
            check(GoogleAuth.Offered("", "") && GoogleAuth.Offered("ana@firma.example", ""), "google: offered on a new account before its address or server is known");
            check(GoogleAuth.Offered("ana@gmail.com", "") && GoogleAuth.Offered("ana@firma.example", "imap.gmail.com") && !GoogleAuth.Offered("ana@example.com", "mail.example.com"),
                "google: offered for a Gmail address or Gmail's server, and for no other");
            using var browser = new System.Net.Http.HttpClient();
            string stranger = "";
            void Browser(string url)
            {
                var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
                challenge = q["code_challenge"] ?? "";
                var back = q["redirect_uri"]!;
                _ = Task.Run(async () =>
                {
                    stranger = ((int)(await browser.GetAsync(back + "/?state=someone-else&code=stolen")).StatusCode).ToString();
                    await browser.GetAsync(back + "/?state=" + Uri.EscapeDataString(q["state"]!) + "&code=c0de");
                });
            }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var refresh = GoogleAuth.SignIn("ana@gmail.com", Browser, limit.Token).GetAwaiter().GetResult();
            check(refresh == "R1" && challenge.Length > 40 && proved == challenge, "google: the code is exchanged with the proof of the challenge that was sent");
            check(stranger == "404", "google: an answer with another state isn't taken");
            check(GoogleAuth.AccessToken("R1", limit.Token).GetAwaiter().GetResult() == "A1" && GoogleAuth.AccessToken("R2", limit.Token).GetAwaiter().GetResult() == "A2",
                "google: the access token is kept while it lasts, and asked for with the refresh token");
            bool refused = false;
            try { GoogleAuth.AccessToken("withdrawn", limit.Token).GetAwaiter().GetResult(); } catch (MailKit.Security.AuthenticationException) { refused = true; }
            check(refused, "google: a sign-in Google has withdrawn is a failed sign-in, not a lost connection");
            void Denied(string url)
            {
                var q = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
                _ = browser.GetAsync(q["redirect_uri"] + "/?state=" + Uri.EscapeDataString(q["state"]!) + "&error=access_denied");
            }
            string said = "";
            try { GoogleAuth.SignIn("ana@gmail.com", Denied, limit.Token).GetAwaiter().GetResult(); } catch (MailKit.Security.AuthenticationException e) { said = e.Message; }
            check(said.Contains("access_denied"), "google: a refusal in the browser is said");
            (GoogleAuth.ClientId, GoogleAuth.ClientSecret, GoogleAuth.TokenUrl) = (realId, realSecret, "https://oauth2.googleapis.com/token");
            google.Stop();
        }

        // ---- resume: what has its body is skipped, the newest first ----
        long inbox = Store.EnsureFolder("S1", "INBOX", "Inbox", "inbox");
        var now = DateTimeOffset.Now;
        NewMsg Row(long uid, int daysAgo) => new(uid, $"s{uid}@x", $"s{uid}@x", $"Mail {uid}", "Ana", "ana@example.com", "me@example.com", "",
            now.AddDays(-daysAgo), MF.None, 300, "", false);
        var ids = Store.Insert(inbox, [Row(1, 3), Row(2, 2), Row(3, 1), Row(4, 0)]);
        byte[] Raw(long uid)
        {
            var m = new MimeMessage { Subject = $"Mail {uid}", MessageId = $"s{uid}@x", Body = new TextPart("plain") { Text = $"body of {uid}" } };
            m.From.Add(MailboxAddress.Parse("ana@example.com"));
            return Html.Bytes(m);
        }
        Store.SaveBody(ids[3], Raw(4));
        check(Store.WithoutBody(inbox, 25).Select(w => w.Uid).SequenceEqual([3L, 2L, 1L]), "download: resumes with what has no body, newest first");
        check(Store.WithoutBody(inbox, 25, 2).Select(w => w.Uid).SequenceEqual([3L]) && Store.WithoutBody(inbox, 25, 1).Count == 0, "download: on a phone only what is missing among the newest");
        Mailer.KeepNewest = 20;
        check(AccountSync.DownloadOrder([F("Sent", "sent"), F("Work", ""), F("INBOX", "inbox")]).Select(f => f.Path).SequenceEqual(["INBOX"]), "download: on a phone the inbox only");
        Mailer.KeepNewest = -1;
        var (total, here) = Store.BodyCounts("S1");
        check(total == 4 && here == 1, "download: counts what is here, for the progress");
        long gone = Store.Insert(inbox, [Row(9, 5)])[0];
        Store.DeleteMessages([gone]);
        Store.SaveBody(gone, Raw(9));
        check(!Store.HasBody(gone), "download: a body arriving for a message deleted meanwhile isn't kept");

        // ---- the reader's connection ----
        var (save, load) = (Secrets.Save, Secrets.Load);
        Secrets.Save = (_, _, p) => p;
        Secrets.Load = (_, s) => s;
        using var server = new FakeImap();
        foreach (var uid in new uint[] { 1, 2, 3 }) server.Messages[uid] = Raw(uid);
        var acc = new Account { Id = "S1", Kind = "imap", InHost = "127.0.0.1", InPort = server.Port, InSec = Sec.None, User = "u", Password = "p" };
        var sync = new AccountSync(acc);   // never started: its work loop doesn't run, so a job queued here would wait forever
        bool jobRan = false;
        sync.Enqueue((_, _) => { jobRan = true; return Task.CompletedTask; });
        try
        {
            server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var shown = sync.FetchNow("INBOX", [(ids[0], 1)], urgent: true);
            bool asked = SpinWait.SpinUntil(() => server.Commands.Any(c => c.Contains("FETCH")), 10_000);
            var t0 = Environment.TickCount64;
            var neighbour = sync.FetchNow("INBOX", [(ids[1], 2)], urgent: false);
            check(asked && neighbour.Wait(5_000) && !neighbour.Result && !Store.HasBody(ids[1]) &&Environment.TickCount64 - t0 < 2_000, "reader: a neighbour isn't fetched while the shown message is on the way (it doesn't wait either)");
            server.Hold.SetResult();
            check(shown.Wait(10_000) && shown.Result && Store.HasBody(ids[0]) && !jobRan, "reader: the shown message comes on its own connection, not behind the work loop's queue");
            check(sync.FetchNow("INBOX", [(ids[1], 2), (ids[2], 3)], urgent: true).Wait(10_000) && Store.HasBody(ids[1]) && Store.HasBody(ids[2]),
                "reader: several messages arrive and are saved");
            var fetches = server.Commands.Where(c => c.Contains("FETCH")).ToList();
            check(fetches.Count == 2 && fetches[1].Contains("UID FETCH 2:3 "), "reader: several messages are one FETCH");
            check(fetches.All(c => c.Contains("BODY.PEEK[]")) && !server.Commands.Any(c => c.Contains(" STORE ") || c.Contains(" SELECT ")),
                "reader: bodies are asked for with BODY.PEEK in a folder opened read-only: nothing is marked read");
            int before = server.Commands.Count;
            check(sync.FetchNow("INBOX", [(ids[0], 1)], urgent: true).Result && server.Commands.Count == before, "reader: what is here isn't asked for again");
            check(server.Connections == 1, "reader: one connection, kept open between messages");
        }
        finally
        {
            sync.Stop();
            Dropped(check);
            (Secrets.Save, Secrets.Load) = (save, load);
        }
    }

    /// <summary>Connections that go: made again without a word when they had held, and never taken for a wrong password.</summary>
    static void Dropped(Action<bool, string> check)
    {
        using var server = new FakeImap();
        var sync = new AccountSync(new Account { Id = "S9", Kind = "imap", InHost = "127.0.0.1", InPort = server.Port, InSec = Sec.None, User = "u", Password = "p" });
        var errors = new ConcurrentQueue<string>();
        void Hear(string id, string text, bool error, double? bar) { if (id == "S9" && error) errors.Enqueue(text); }
        string? Ask() { var t = sync.Check(); return t.Wait(15_000) ? t.Result : "no answer"; }
        var held = AccountSync.Held;
        Mailer.Status += Hear;
        try
        {
            AccountSync.Held = TimeSpan.Zero;
            sync.Start();
            string? first = Ask();
            int before = server.Connections;
            server.Drop();
            check(first is null && Ask() is null && errors.IsEmpty && server.Connections > before, "connection: one that was dropped is made again without a word, and the check asked for is answered");
            AccountSync.Held = held;
            server.Login = "NO [UNAVAILABLE] Maximum number of connections from user+IP exceeded";
            server.Drop();
            check(Ask() is { } refused && refused.StartsWith("Can't reach") && errors.Count > 0, "connection: too many open ones is a server to try again, not a wrong password");
            server.Login = null;
            var t0 = Environment.TickCount64;
            check(Ask() is null && Environment.TickCount64 - t0 < 3_000, "connection: asking for a check doesn't wait for the next try's time");
        }
        finally { AccountSync.Held = held; Mailer.Status -= Hear; sync.Stop(); Store.DeleteFolder(Store.FolderByRole("S9", "inbox")?.Id ?? -1); }
    }

    /// <summary>Just enough IMAP for MailKit to log in, open a folder read-only and fetch whole messages. Each command is kept.</summary>
    sealed class FakeImap : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public readonly ConcurrentQueue<string> Commands = new();
        public readonly Dictionary<uint, byte[]> Messages = [];
        public TaskCompletionSource Hold = new();   // a FETCH is answered once this is done
        public int Connections;
        public string? Login;   // the answer to a sign-in, when it isn't yes
        readonly ConcurrentBag<TcpClient> clients = [];
        public void Drop() { while (clients.TryTake(out var c)) c.Close(); }

        public FakeImap()
        {
            Hold.SetResult();
            listener.Start();
            _ = Accept();
        }

        public void Dispose() => listener.Stop();

        async Task Accept()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                Interlocked.Increment(ref Connections);
                clients.Add(client);
                _ = Serve(client);
            }
        }

        async Task Serve(TcpClient client)
        {
            using var _ = client;
            var s = client.GetStream();
            var r = new StreamReader(s, Encoding.ASCII);
            Task Say(string text) => s.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();
            try
            {
                await Say("* OK [CAPABILITY IMAP4rev1] ready\r\n");
                while (await r.ReadLineAsync() is { } line)
                {
                    Commands.Enqueue(line);
                    var parts = line.Split(' ');
                    string tag = parts[0], verb = parts[1].ToUpperInvariant();
                    if (verb == "UID" && parts[2].Equals("FETCH", StringComparison.OrdinalIgnoreCase))
                    {
                        await Hold.Task;
                        foreach (var uid in Set(parts[3]))
                            if (Messages.TryGetValue(uid, out var raw))
                            {
                                await Say($"* {uid} FETCH (UID {uid} BODY[] {{{raw.Length}}}\r\n");
                                await s.WriteAsync(raw);
                                await Say(")\r\n");
                            }
                        await Say($"{tag} OK done\r\n");
                    }
                    else if (verb is "EXAMINE" or "SELECT") await Say($"* {Messages.Count} EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n{tag} OK [READ-ONLY] done\r\n");
                    else if (verb == "LIST") await Say((line.EndsWith("\"\"") ? "* LIST (\\Noselect) \"/\" \"\"\r\n" : "* LIST (\\HasNoChildren) \"/\" INBOX\r\n") + $"{tag} OK done\r\n");
                    else if (verb == "LOGIN" && Login is { } no) await Say($"{tag} {no}\r\n");
                    else if (verb == "LOGIN") await Say($"{tag} OK [CAPABILITY IMAP4rev1] logged in\r\n");
                    else if (verb == "LOGOUT") { await Say($"* BYE\r\n{tag} OK done\r\n"); return; }
                    else await Say($"{tag} OK done\r\n");
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }   // the client went away
        }

        static IEnumerable<uint> Set(string set)
        {
            foreach (var piece in set.Split(','))
                if (piece.Split(':') is [var a, var b]) for (uint u = uint.Parse(a); u <= uint.Parse(b); u++) yield return u;
                else yield return uint.Parse(piece);
        }
    }
}
