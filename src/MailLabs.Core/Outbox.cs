using System.IO;
using System.Net.Http;
using MailKit;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Everything sent goes through here. A message waits in the outbox (in the cache, so it survives a restart) until
/// its time: a few seconds for Undo, or the time Send later picked. The window ticks this every second.
/// ponytail: scheduled mail goes out only while Mail Labs runs (it keeps running in the tray); a message due while it
/// was closed goes at the next start, which is how desktop clients without a server-side outbox all work.
/// </summary>
public static class Outbox
{
    /// <summary>The queue changed (something added, sent, cancelled).</summary>
    public static event Action? Changed;
    /// <summary>A message couldn't be sent: (subject, why). It stays queued and is tried again in two minutes.</summary>
    public static event Action<string, string>? Failed;
    /// <summary>A scheduled message went out (subject): it left the Scheduled view, so the user is told where it went.</summary>
    public static event Action<string>? Sent;
    static bool busy;
    /// <summary>The message on its way now: it stays in the queue until the server has it, so closing the app meanwhile can't lose it, and can't be taken back.</summary>
    static long sending;

    public static long Queue(Account a, MimeMessage m, DateTime at, Msg? original, MF originalFlag, int watchDays)
    {
        var id = Store.Enqueue(a.Id, Html.Bytes(m), at, original?.Id ?? 0, originalFlag);
        if (watchDays > 0 && m.MessageId is { } mid)
            Store.Watch(mid, a.Id, m.Subject ?? "", string.Join(", ", m.To.Mailboxes.Select(x => x.Name is { Length: > 0 } n ? n : x.Address)), at.AddDays(watchDays));
        Changed?.Invoke();
        return id;
    }

    /// <summary>Takes it back. False when it is already on its way.</summary>
    public static bool Cancel(long id)
    {
        bool ok = id != sending && Store.Unqueue(id);
        if (ok) Changed?.Invoke();
        return ok;
    }

    public static async Task Tick()
    {
        if (busy) return;
        busy = true;
        try
        {
            foreach (var o in Store.Due(DateTime.Now))
            {
                sending = o.Id;
                if (Store.Outgoing(o.Id) is null) continue;   // undone at the last moment
                var mime = Html.Parse(o.Raw);
                try
                {
                    if (Mailer.S.Accounts.FirstOrDefault(x => x.Id == o.Account) is not { } acc) throw new IOException(T("Its account is no longer in Mail Labs."));
                    await Mailer.Send(acc, mime);
                }
                catch (Exception e)   // any reason at all: the message stays, with it
                {
                    Store.Retry(o.Id, e.Message, DateTime.Now.AddMinutes(2));
                    if (o.Error != e.Message) Failed?.Invoke(mime.Subject ?? "", e.Message);   // the same reason again isn't news
                    Changed?.Invoke();
                    continue;
                }
                Store.Unqueue(o.Id);
                Changed?.Invoke();
                if (o.SendAt - mime.Date.LocalDateTime > TimeSpan.FromMinutes(1)) Sent?.Invoke(mime.Subject ?? "");   // not the Undo seconds
                if (o.Original > 0 && o.OriginalFlag != MF.None && Store.Message(o.Original) is { } m) Mailer.SetFlag([m], o.OriginalFlag, true);
            }
        }
        finally { busy = false; sending = 0; }
    }

    static bool SendFailure(Exception e) => e is IOException or ProtocolException or CommandException or MailKit.Security.AuthenticationException
        or MailKit.Security.SslHandshakeException or System.Net.Sockets.SocketException or OperationCanceledException or ServiceNotConnectedException or PgpSendException;

    /// <summary>
    /// For the command line (Automation.cs): sends now, without the queue, and says why it couldn't (null: sent). Nothing
    /// is kept for a retry: the caller was told it failed, a later surprise delivery would be a second message.
    /// </summary>
    public static async Task<string?> SendNow(Account a, MimeMessage m, CancellationToken ct = default, bool copy = true)
    {
        try { await Mailer.Send(a, m, ct, copy); return null; }
        catch (Exception e) when (SendFailure(e)) { return e.Message; }
    }

    // ---------- unsubscribe ----------

    // Redirects are followed by hand (OneClick): left to itself, HttpClient turns a POST into a GET on 301, 302 and 303.
    static readonly HttpClient http = Client();
    static HttpClient Client()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MailLabs/" + Automation.Version);   // some servers refuse a request that names no client
        return c;
    }

    /// <summary>What List-Unsubscribe offers: a web address, a mail address, and whether the web one takes a one-click POST (RFC 8058).</summary>
    public static (Uri? Web, Uri? Mail, bool OneClick) UnsubscribeOf(MimeMessage m)
    {
        Uri? web = null, mail = null;
        foreach (var part in (m.Headers["List-Unsubscribe"] ?? "").Split(','))
        {
            // A long address folded over two header lines comes with the fold's space inside it: an address has none.
            var t = string.Concat(part.Where(ch => !char.IsWhiteSpace(ch))).TrimStart('<').TrimEnd('>');
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) continue;
            if (u.Scheme == "https" && web is null) web = u;
            // An address that doesn't parse ("mailto:?subject=…", a broken header) is no way to unsubscribe.
            else if (u.Scheme == "mailto" && mail is null && MailboxAddress.TryParse(MailtoAddress(u), out _)) mail = u;
        }
        bool oneClick = web is not null && (m.Headers["List-Unsubscribe-Post"] ?? "").Contains("List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase);
        return (web, mail, oneClick);
    }

    /// <summary>The address of a mailto: link. Not Uri.AbsolutePath, which is empty for mailto: the app ended on every unsubscribe by mail.</summary>
    internal static string MailtoAddress(Uri u) => Uri.UnescapeDataString(u.OriginalString["mailto:".Length..].Split('?')[0]).Trim();

    /// <summary>
    /// RFC 8058's one-click unsubscribe: a POST of "List-Unsubscribe=One-Click". An address that has moved (301, 302, 307,
    /// 308) is asked again with the same POST, to https only and five times at most. "See other" (303) is the sender
    /// saying it is done and pointing at a page about it; so is a moved-to page that takes no POST (405). Followed as a GET,
    /// as HttpClient does by itself, such a page read as a failure and the address was then opened in the browser.
    /// </summary>
    internal static async Task<bool> OneClick(Uri address)
    {
        for (int hop = 0; hop < 5; hop++)
        {
            using var body = new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]);
            using var r = await http.PostAsync(address, body);
            if ((int)r.StatusCode == 303 || (hop > 0 && (int)r.StatusCode == 405)) return true;
            if ((int)r.StatusCode is not (301 or 302 or 307 or 308) || r.Headers.Location is not { } to) return r.IsSuccessStatusCode;
            var next = to.IsAbsoluteUri ? to : new Uri(address, to);
            if (next.Scheme != "https" && !(next.IsLoopback && address.IsLoopback)) return false;
            address = next;
        }
        return false;
    }

    /// <summary>Unsubscribes the quiet way when the sender allows it; otherwise says what is left to do. Returns a sentence for the user.</summary>
    public static async Task<string> Unsubscribe(Account a, MimeMessage m)
    {
        var (web, mail, oneClick) = UnsubscribeOf(m);
        if (oneClick)
        {
            try { if (await OneClick(web!)) return T("Unsubscribed."); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }   // fall through to the other ways
        }
        if (mail is not null)
        {
            var q = System.Web.HttpUtility.ParseQueryString(mail.Query);
            var msg = new MimeMessage { Subject = q["subject"] ?? "unsubscribe", Body = new TextPart("plain") { Text = q["body"] ?? "unsubscribe" } };
            msg.From.Add(new MailboxAddress(a.DisplayName, a.Email));
            msg.To.Add(MailboxAddress.Parse(MailtoAddress(mail)));
            Queue(a, msg, DateTime.Now, null, MF.None, 0);
            return T("Unsubscribe request sent.");
        }
        if (web is not null)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(web.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { return web.AbsoluteUri; }   // no browser to hand it to: the address, to open by hand
            return T("Finish on the page that opened in your browser.");
        }
        return T("This sender doesn't offer a way to unsubscribe.");
    }
}
