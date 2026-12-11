using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Xml;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Two-way calendar and contacts sync with CalDAV / CardDAV servers, in the background: at <see cref="Start"/>, every
/// <see cref="Settings.SyncMinutes"/>, a few seconds after a local change, and on <see cref="SyncNow"/>. Per collection:
/// local deletions go up (DELETE If-Match), local changes go up (PUT If-Match, or If-None-Match * for new ones), then
/// what changed on the server comes down (sync-collection with a token when the server has it, else the ctag and
/// every etag compared), fetched with multiget. When both sides changed the same item the server wins and the local
/// version is kept as a copy on this computer, so nothing typed is lost. Nothing here throws into the app.
/// </summary>
public static class DavSync
{
    /// <summary>(account id, text, is error): what the settings show under each calendar account; "" when all is well.</summary>
    public static event Action<string, string, bool>? Status;
    /// <summary>Sync changed events or contacts: the calendar and contacts views refresh (raised on a background thread).</summary>
    public static event Action? Changed;

    static readonly ConcurrentDictionary<string, (string Text, bool Error)> last = new();
    static readonly SemaphoreSlim wake = new(0);
    static CancellationTokenSource? cts;
    static Settings S = new();

    /// <summary>The last status of an account, for a view opened after it was reported.</summary>
    public static (string Text, bool Error) StatusOf(string accountId) => last.GetValueOrDefault(accountId, ("", false));

    public static bool Running => cts is not null;

    public static void Start(Settings s)
    {
        S = s;
        if (cts is not null) { SyncNow(); return; }
        cts = new();
        Store.DavDirty += Soon;
        var ct = cts.Token;
        _ = Task.Run(() => Loop(ct));
    }

    public static void Stop()
    {
        Store.DavDirty -= Soon;
        cts?.Cancel();
        cts = null;
    }

    public static void SyncNow() => wake.Release();

    // a burst of edits goes up together, a few seconds after the first
    static int soon;
    static void Soon()
    {
        if (Interlocked.Exchange(ref soon, 1) == 1) return;
        _ = Task.Delay(3000).ContinueWith(_ => { soon = 0; wake.Release(); }, TaskScheduler.Default);
    }

    static async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            List<DavAccount> accounts;
            try { accounts = [.. S.DavAccounts]; }
            catch (InvalidOperationException) { accounts = []; }   // the list was being changed: next round
            foreach (var a in accounts)
            {
                if (ct.IsCancellationRequested) return;
                await SyncAccount(a, ct);
            }
            try { await wake.WaitAsync(TimeSpan.FromMinutes(Math.Max(1, S.SyncMinutes)), ct); }
            catch (OperationCanceledException) { return; }
            while (wake.CurrentCount > 0) wake.Wait(0);
        }
    }

    static void Report(DavAccount a, string text, bool error = false)
    {
        last[a.Id] = (text, error);
        Status?.Invoke(a.Id, text, error);
    }

    // ---------- what the settings and the editors use ----------

    /// <summary>The calendars or address books of an account (all accounts when null), switched on or off.</summary>
    public static List<DavCollection> Collections(string? accountId = null) => Store.DavCollections(accountId);

    /// <summary>"On this computer", as a collection, for the pickers.</summary>
    public static DavCollection Local(bool contacts) => new("local", "", contacts ? "contacts" : "calendar", "", T("On this computer"), "", false, true, "", "", "", null, "");

    /// <summary>Where a new event can go: this computer first, then every calendar switched on that can be written.</summary>
    public static List<DavCollection> Calendars() => [Local(false), .. Store.DavCollections().Where(c => c.Kind == "calendar" && c.Enabled && !c.ReadOnly && Holds(c, "VEVENT"))];

    /// <summary>Where a new task can go: this computer, then every calendar or task list on a server that takes tasks (VTODO).</summary>
    public static List<DavCollection> TaskLists() => [Local(false), .. Store.DavCollections().Where(c => c.Kind == "calendar" && c.Enabled && !c.ReadOnly && Holds(c, "VTODO"))];

    /// <summary>A server that doesn't say which components a calendar takes is taken to take both.</summary>
    static bool Holds(DavCollection c, string comp) => c.Components.Length == 0 || c.Components.Split(',').Contains(comp);

    /// <summary>Where a new contact can go, the same way.</summary>
    public static List<DavCollection> AddressBooks() => [Local(true), .. Store.DavCollections().Where(c => c.Kind == "contacts" && c.Enabled && !c.ReadOnly)];

    /// <summary>False for a read-only calendar or address book (a subscription, a shared one): no edit or delete there.</summary>
    public static bool CanEdit(string collection) => collection == "local" || Store.DavCollections().FirstOrDefault(c => c.Id == collection) is { ReadOnly: false };

    /// <summary>Switched off, a collection's items leave this computer (they stay on the server); on again, they come back at the next sync.</summary>
    public static void SetEnabled(string collectionId, bool on)
    {
        Store.SetDavCollection(collectionId, on, null);
        if (!on) { Store.ClearDavCollection(collectionId); Changed?.Invoke(); }
        else SyncNow();
    }

    /// <summary>The colour the calendar is drawn in here (#RRGGBB). It isn't sent to the server.</summary>
    public static void SetColor(string collectionId, string color) => Store.SetDavCollection(collectionId, null, color);

    /// <summary>
    /// After an account is removed from <see cref="Settings.DavAccounts"/>: its calendars and contacts leave this
    /// computer (changes not yet uploaded are lost). The password stays wherever <see cref="Secrets"/> put it, as for mail accounts.
    /// </summary>
    public static void Forget(string accountId)
    {
        foreach (var c in Store.DavCollections(accountId)) Store.DeleteDavCollection(c.Id);
        last.TryRemove(accountId, out _);
        Changed?.Invoke();
    }

    /// <summary>
    /// Signs in and finds the account's calendars and address books (they are listed in <see cref="Collections"/>
    /// right away). Null when it worked, else what to tell the user. For the Test button and before saving an account.
    /// </summary>
    public static async Task<string?> Test(DavAccount a, CancellationToken ct = default)
    {
        try
        {
            if (Problem(a) is { } p) return p;
            if (a.Feed) { await SyncFeed(a, ct); return null; }
            using var http = Http(a);
            await Discover(http, a, ct);
            return null;
        }
        catch (Exception e) { return Explain(e); }
    }

    static DavHttp Http(DavAccount a) => a.Google
        ? new DavHttp(a.User, "", async ct => await GoogleAuth.AccessToken(a.Password!, ct))
        : new DavHttp(a.User, a.Password!);

    static string? Problem(DavAccount a)
    {
        if (a.Feed) return FeedUrl(a.Url) is null ? T("That doesn't look like a calendar address.") : null;
        bool google = DavPresets.IsGoogle(a.Url) || DavPresets.IsGoogle(a.CardUrl) || DavPresets.IsGoogle(a.User);
        if (google && !a.Google) return T("Google Calendar and Contacts need Sign in with Google.");
        if (a.Password is null) return T("Password needed");
        if (ServiceUrl(a, false) is null) return T("That doesn't look like a server address.");
        return null;
    }

    static string Explain(Exception e) => e switch
    {
        DavAuthException => T("The server didn't accept the user name or password. iCloud, Fastmail and Yahoo need an app password."),
        DavException d => d.Message,
        OperationCanceledException or HttpRequestException or IOException => T("Can't reach the server, trying again"),
        XmlException => T("The server's answer couldn't be read: {0}", e.Message),
        _ => T("Sync failed: {0}", e.Message),
    };

    // ---------- one account ----------

    static async Task SyncAccount(DavAccount a, CancellationToken ct)
    {
        try
        {
            if (Problem(a) is { } p) { Report(a, p, true); return; }
            Report(a, T("Syncing…"));
            if (a.Feed) { await SyncFeed(a, ct); return; }
            using var http = Http(a);
            var notes = new List<string>();
            bool changed = false;
            foreach (var (col, found) in await Discover(http, a, ct))
            {
                if (!col.Enabled) continue;
                try { changed |= await SyncCollection(http, col, found, notes, ct); }
                catch (Exception e) when (e is DavException or XmlException or HttpRequestException or FormatException)
                {
                    Store.SetDavError(col.Id, Explain(e));
                    notes.Add(T("{0}: {1}", col.Name, Explain(e)));
                }
            }
            if (changed) Changed?.Invoke();
            Report(a, notes.FirstOrDefault() ?? "", notes.Count > 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Report(a, Explain(e), true); }   // anything at all: shown, and tried again next round
    }

    // ---------- calendar subscriptions (.ics feeds) ----------

    static readonly HttpClient feeds = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>webcal:// is https:// (http:// stays http://); anything else isn't a feed.</summary>
    public static Uri? FeedUrl(string url)
    {
        url = url.Trim();
        if (url.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[10..];
        else if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? u : null;
    }

    static async Task<string> FetchFeed(DavAccount a, CancellationToken ct)
    {
        using var r = await feeds.GetAsync(FeedUrl(a.Url)!, ct);
        if (!r.IsSuccessStatusCode) throw new DavException(T("The calendar address answered {0}.", (int)r.StatusCode));
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw new DavException(T("That address isn't a calendar (.ics)."));
        return text;
    }

    /// <summary>A subscription is read again whole; when it changed, its events here are replaced by the feed's.</summary>
    static async Task SyncFeed(DavAccount a, CancellationToken ct)
    {
        var url = FeedUrl(a.Url)!.AbsoluteUri;
        var text = await FetchFeed(a, ct);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        if (Store.DavCollections(a.Id).Count == 0)
            Store.SaveDavCollections(a.Id, ["calendar"], [("calendar", new Dav.Found(url, a.Title, "", true, "VEVENT", "", ""))]);
        var col = Store.DavCollections(a.Id)[0];
        if (col.Enabled && col.CTag != hash)
        {
            var events = Pim.ReadIcs(text);
            Store.ClearDavCollection(col.Id);
            foreach (var e in events)
            {
                e.Calendar = col.Id;
                Store.PutServerEvent(col.Id, e.Uid, hash, "", e);
            }
            Store.SetDavState(col.Id, hash, "", "", true);
            Changed?.Invoke();
        }
        Report(a, "");
    }

    /// <summary>The account's CalDAV and CardDAV servers: the preset's for an email address, else the address given.</summary>
    internal static Uri? ServiceUrl(DavAccount a, bool card)
    {
        var s = (card && a.CardUrl.Length > 0 ? a.CardUrl : a.Url).Trim();
        if (s.Length == 0) s = a.User.Trim();
        if (!s.Contains("://") && s.Contains('@'))
            s = DavPresets.ForAddress(s) is { } p && (card ? p.CardDavFor(s) : p.CalDavFor(s)) is { Length: > 0 } u ? u : "https://" + s[(s.LastIndexOf('@') + 1)..];
        else if (!s.Contains("://")) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? url : null;
    }

    /// <summary>Finds the homes and lists them; the collections are saved and returned with what the listing said now (ctag, token).</summary>
    static async Task<List<(DavCollection Col, Dav.Found Found)>> Discover(DavHttp http, DavAccount a, CancellationToken ct)
    {
        var found = new List<(string Kind, Dav.Found F)>();
        var listed = new List<string>();
        foreach (bool card in new[] { false, true })
        {
            if (ServiceUrl(a, card) is not { } start || await FindHome(http, start, card, ct) is not { } home) continue;
            var r = await http.Send("PROPFIND", home, Dav.ListBody(card), "1", ct);
            if (!r.Ok) continue;
            listed.Add(card ? "contacts" : "calendar");
            found.AddRange(Dav.Collections(r.Body, r.Url, card).Select(f => (card ? "contacts" : "calendar", f)));
        }
        if (found.Count == 0) throw new DavException(T("No calendars or address books were found at this address."));
        Store.SaveDavCollections(a.Id, listed, found);
        return Store.DavCollections(a.Id).Select(c => (c, found.FirstOrDefault(f => f.F.Url == c.Url).F)).Where(x => x.Item2 is not null).ToList()!;
    }

    /// <summary>
    /// Where the user's calendars (or address books) are: from the address given, its /.well-known/caldav (RFC 6764),
    /// the server's root, or Nextcloud's /remote.php/dav; through the principal to its home set. An address that is
    /// itself a calendar is taken as it is. Null when the server has none.
    /// </summary>
    static async Task<Uri?> FindHome(DavHttp http, Uri start, bool card, CancellationToken ct)
    {
        var tries = new List<Uri>();
        if (start.AbsolutePath.Length > 1) tries.Add(start);
        tries.Add(new Uri(start, "/.well-known/" + (card ? "carddav" : "caldav")));
        tries.Add(new Uri(start, "/"));
        tries.Add(new Uri(start, "/remote.php/dav/"));
        foreach (var u in tries.Distinct())
        {
            var r = await http.Send("PROPFIND", u, Dav.FindBody(card), "0", ct);
            if (r.Status != 207) continue;
            var (principal, home, isCollection) = Dav.Discovery(r.Body, r.Url, card);
            if (home is not null) return home;
            if (principal is not null)
            {
                var p = await http.Send("PROPFIND", principal, Dav.FindBody(card), "0", ct);
                if (p.Status == 207 && Dav.Discovery(p.Body, p.Url, card).Home is { } h) return h;
            }
            if (isCollection) return r.Url;
        }
        return null;
    }

    // ---------- one collection ----------

    static async Task<bool> SyncCollection(DavHttp http, DavCollection col, Dav.Found now, List<string> notes, CancellationToken ct)
    {
        bool card = col.Kind == "contacts", events = !card;
        var url = new Uri(col.Url);
        bool changed = false;

        // 1. deleted here
        foreach (var (href, etag) in Store.DavDeleted(col.Id))
        {
            var r = await http.Send("DELETE", Res(url, href), null, null, ct, ifMatch: etag);
            if (r.Status >= 500) throw new DavException(T("The server answered {0}", r.Status));
            // gone (404), changed there since (412: its version comes back below), or refused: either way it's settled
            if (!r.Ok && r.Status is not (404 or 410 or 412)) notes.Add(T("{0}: the server didn't let an item be deleted ({1}), so it is back.", col.Name, r.Status));
            Store.DavUndelete(col.Id, href);
        }

        // 2. changed here (a calendar's tasks go with its events: CalDAV keeps both in one collection)
        var kind = events ? Store.DavKind.Events : Store.DavKind.Contacts;
        var versions = Store.DavRows(kind, col.Id).ToDictionary(r => (r.Id, kind), r => r.Dirty);
        if (events) foreach (var r in Store.DavRows(Store.DavKind.Tasks, col.Id)) versions[(r.Id, Store.DavKind.Tasks)] = r.Dirty;
        var dirty = events
            ? Store.DirtyEvents(col.Id).Select(e => (e.Id, Kind: kind, e.Href, e.ETag, Body: Pim.WriteIcs([e]), Copy: (Action)(() => Store.KeepOnThisComputer(e))))
                .Concat(Store.DirtyTasks(col.Id).Select(t => (t.Id, Kind: Store.DavKind.Tasks, t.Href, t.ETag, Body: Pim.WriteTodo(t), Copy: (Action)(() => Store.KeepOnThisComputer(t)))))
            : Store.DirtyContacts(col.Id).Select(k => (k.Id, Kind: kind, k.Href, k.ETag, Body: Pim.WriteVcf([k]), Copy: (Action)(() => Store.KeepOnThisComputer(k))));
        foreach (var item in dirty.ToList())
        {
            bool isNew = item.Href.Length == 0;
            var href = isNew ? Uri.UnescapeDataString(url.AbsolutePath).TrimEnd('/') + "/" + Guid.NewGuid().ToString("N") + (card ? ".vcf" : ".ics") : item.Href;
            var r = await http.Send("PUT", Res(url, href), item.Body, null, ct, card ? "text/vcard; charset=utf-8" : "text/calendar; charset=utf-8",
                ifMatch: isNew ? null : item.ETag, ifNoneMatch: isNew);
            if (r.Ok) { Store.DavUploaded(item.Kind, item.Id, versions.GetValueOrDefault((item.Id, item.Kind)), href, r.ETag, item.Body); continue; }
            if (r.Status >= 500) throw new DavException(T("The server answered {0}", r.Status));
            // 412: changed on the server meanwhile; 403: read-only; anything else refused. The server's version wins,
            // the one made here stays on this computer.
            if (isNew) Store.MoveToThisComputer(item.Kind, item.Id);
            else { item.Copy(); Store.DavDiscard(item.Kind, item.Id); }
            notes.Add(r.Status == 412
                ? T("{0}: an item changed here and on the server; the server's version is shown, yours is kept in On this computer.", col.Name)
                : T("{0}: the server didn't take a change ({1}); it is kept in On this computer.", col.Name, r.Status));
            changed = true;
        }

        // 3. changed there
        var local = Store.DavRows(kind, col.Id).Concat(events ? Store.DavRows(Store.DavKind.Tasks, col.Id) : [])
            .Where(r => r.Href.Length > 0).GroupBy(r => r.Href).ToDictionary(g => g.Key, g => g.First().ETag);
        var fetch = new List<string>();
        var gone = new List<string>();
        string token = col.Token, ctag = now.CTag;
        bool listed = false;
        if (now.Token.Length > 0)
        {
            for (int round = 0; round < 50; round++)
            {
                bool full = token.Length == 0;
                var r = await http.Send("REPORT", url, Dav.SyncBody(token), "0", ct);
                if (!r.Ok && !full) { token = ""; continue; }   // the token ran out (403/409 valid-sync-token): start again from nothing
                if (!r.Ok) break;                                // the server has tokens but no sync-collection: compare etags below
                var (ch, del, next, truncated) = Dav.Changes(r.Body, r.Url);
                fetch.AddRange(ch.Where(x => x.ETag.Length == 0 || local.GetValueOrDefault(x.Href) != x.ETag).Select(x => x.Href));
                gone.AddRange(del);
                if (full) gone.AddRange(local.Keys.Except(ch.Select(x => x.Href)));
                token = next;
                listed = true;
                if (!truncated || next.Length == 0) break;
            }
        }
        if (!listed && (ctag.Length == 0 || ctag != col.CTag || col.Synced is null))
        {
            var r = await http.Send(card ? "PROPFIND" : "REPORT", url, Dav.ETagsBody(card), "1", ct);
            if (!r.Ok) throw new DavException(T("The server answered {0}", r.Status));
            var there = Dav.ETags(r.Body, r.Url).Where(x => x.Href.TrimEnd('/') != Dav.Key(url, url.AbsoluteUri).TrimEnd('/')).ToList();
            fetch.AddRange(there.Where(x => local.GetValueOrDefault(x.Href) != x.ETag).Select(x => x.Href));
            gone.AddRange(local.Keys.Except(there.Select(x => x.Href)));
            token = "";
        }

        foreach (var batch in fetch.Distinct().Chunk(50))
        {
            var r = await http.Send("REPORT", url, Dav.MultigetBody(card, batch), "1", ct);
            if (!r.Ok) throw new DavException(T("The server answered {0}", r.Status));
            var (found, missing) = Dav.Resources(r.Body, r.Url, card);
            foreach (var (href, etag, data) in found)
            {
                if (events)
                {
                    if (Pim.ReadIcs(data).FirstOrDefault() is { } e) Store.PutServerEvent(col.Id, href, etag, data, e);
                    else if (Pim.ReadTodo(data).FirstOrDefault() is { } t) Store.PutServerTask(col.Id, href, etag, data, t);
                }
                else if (Pim.ReadVcf(data, withoutEmail: true).FirstOrDefault() is { } k) Store.PutServerContact(col.Id, href, etag, data, k);
            }
            gone.AddRange(missing);
            changed |= found.Count + missing.Count > 0;
        }
        foreach (var href in gone.Distinct())
        {
            Store.DavRemove(kind, col.Id, href);
            if (events) Store.DavRemove(Store.DavKind.Tasks, col.Id, href);
        }
        changed |= gone.Count > 0;
        Store.SetDavState(col.Id, ctag, token, "", synced: true);
        return changed;
    }

    static Uri Res(Uri collection, string href) => new(collection, Dav.EscapePath(href));
}
