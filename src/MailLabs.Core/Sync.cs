using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading.Channels;
using System.Xml.Linq;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Everything that talks to mail servers. The window never waits for a server: an action changes the local cache at
/// once (so the list updates instantly) and a job is queued for the account's connection, which runs it in the
/// background and puts things back if the server refuses.
/// </summary>
public static class Mailer
{
    public static Settings S { get; private set; } = new();
    /// <summary>How many of each inbox's newest messages are downloaded ahead; the others come when they are opened. -1, the computer's: every message of every folder.</summary>
    public static int KeepNewest { get; set; } = -1;
    static readonly Dictionary<string, AccountSync> syncs = [];

    /// <summary>
    /// accountId, text, isError, bar — what the sidebar shows under each account. The bar is a long sync's progress: 0 to 1,
    /// -1 while the total isn't known, null when there is nothing to wait for.
    /// </summary>
    public static event Action<string, string, bool, double?>? Status;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Text, bool Error, double? Bar)> said = new();
    /// <summary>What was last said about an account: the sidebar is rebuilt (a new account, new folders) while a sync is under way.</summary>
    public static (string Text, bool Error, double? Bar) Said(string accountId) => said.GetValueOrDefault(accountId, ("", false, null));
    /// <summary>New mail that stayed in an inbox: (account, sender, subject) for the notification.</summary>
    public static event Action<string, List<Msg>>? NewMail;

    public static void Report(Account a, string text, bool error = false, double? bar = null)
    {
        said[a.Id] = (text, error, bar);
        Status?.Invoke(a.Id, text, error, bar);
    }
    internal static void Announce(Account a, List<Msg> items) { if (items.Count > 0) NewMail?.Invoke(a.Title, items); }

    public static void Start(Settings s)
    {
        S = s;
        foreach (var a in s.Accounts) Restart(a);
        // A restored backup whose passwords couldn't be taken in (Automation.ImportPortableAtStart): said where "Password needed" will be.
        if (Automation.StartProblem is { } problem && s.Accounts.FirstOrDefault() is { } first) Report(first, problem, true);
    }

    public static void Restart(Account a)
    {
        Stop(a.Id);
        EnsureLocalFolders(a);
        if (a.Kind == "local" || a.Paused) return;
        var sync = new AccountSync(a);
        syncs[a.Id] = sync;
        sync.Start();
    }

    public static void Stop(string accountId)
    {
        if (syncs.Remove(accountId, out var s)) s.Stop();
    }

    public static void SyncNow() { foreach (var s in syncs.Values) s.Kick(full: true); }

    /// <summary>Back in the app on a phone: looked at now, unless it just was. An account waiting to try its server again tries at once.</summary>
    public static void Resume() { foreach (var s in syncs.Values) s.Resume(); }

    /// <summary>Before the process ends: every connection is told to stop.</summary>
    public static void StopAll() { foreach (var id in syncs.Keys.ToList()) Stop(id); }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> arrivals = new();
    // What the last Check told its caller, per account: new mail is counted from there.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> reported = new();

    /// <summary>
    /// Checks the accounts now (one, or all that have a server) and waits for it: how many new messages arrived since the
    /// previous Check of that account (or since Mail Labs started), whether this check fetched them or the open connection
    /// (IDLE) already had; and what went wrong, per account that couldn't be checked.
    /// </summary>
    public static async Task<(int New, int Accounts, List<string> Problems)> Check(string? accountId, CancellationToken ct)
    {
        var which = syncs.Values.Where(s => accountId is null || s.Account.Id == accountId).ToList();
        var results = await Task.WhenAll(which.Select(s => s.Check())).WaitAsync(ct);
        var problems = which.Zip(results).Where(x => x.Second is not null).Select(x => $"{x.First.Account.Title}: {x.Second}").ToList();
        return (which.Sum(s => SinceLastCheck(s.Account.Id)), which.Count, problems);
    }

    /// <summary>Arrivals on an account since the previous call for it; the count then starts again from here.</summary>
    internal static int SinceLastCheck(string accountId)
    {
        int now = arrivals.GetValueOrDefault(accountId);
        int before = reported.GetValueOrDefault(accountId);
        reported[accountId] = now;
        return Math.Max(0, now - before);
    }

    public static Account? AccountOf(long folderId) => Store.Folder(folderId) is { } f ? S.Accounts.FirstOrDefault(a => a.Id == f.Account) : null;

    /// <summary>POP and local accounts keep their folders here; give them the usual set.</summary>
    static void EnsureLocalFolders(Account a)
    {
        if (a.Kind == "imap") return;
        foreach (var (path, role) in new[] { ("Inbox", "inbox"), ("Sent", "sent"), ("Drafts", "drafts"), ("Trash", "trash"), ("Spam", "spam") })
            if (Store.FolderByRole(a.Id, role) is null) Store.EnsureFolder(a.Id, path, path, role);
        Store.Touch(0);
    }

    static bool IsImap(long folderId, out AccountSync sync, out Store.FolderRow row)
    {
        row = Store.Folder(folderId)!;
        sync = null!;
        return row is not null && syncs.TryGetValue(row.Account, out sync!) && sync.Account.Kind == "imap";
    }

    /// <summary>
    /// A new folder in an account, at the top (<paramref name="parentPath"/> null) or inside a folder: on the server for
    /// an IMAP account, here for the others. Returns what a filter keeps for it ("accountId|path"), or a sentence saying why not.
    /// </summary>
    public static async Task<(string? Value, string? Error)> CreateFolder(Account a, string? parentPath, string name)
    {
        name = name.Trim();
        var delim = Store.Get("delim." + a.Id) is { Length: > 0 } d ? d : "/";
        if (name.Length is 0 or > 100 || name.Contains(delim) || name.Any(char.IsControl)) return (null, T("That isn't a name a folder can have."));
        var path = parentPath is null ? name : parentPath + delim + name;
        if (Store.FolderByPath(a.Id, path) is not null) return (a.Id + "|" + path, null);   // there already: that is the one meant
        if (a.Kind == "imap")
        {
            if (!syncs.TryGetValue(a.Id, out var sync)) return (null, T("Can't reach the server, trying again"));
            var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Enqueue(async (c, ct) =>
            {
                try
                {
                    var parent = parentPath is null ? c.GetFolder(c.PersonalNamespaces.Count > 0 ? c.PersonalNamespaces[0] : new FolderNamespace('/', "")) : await c.GetFolderAsync(parentPath, ct);
                    if (await parent.CreateAsync(name, true, ct) is not { } made) { done.TrySetResult(T("Couldn't create the folder: {0}", name)); return; }
                    path = made.FullName;
                    Store.EnsureFolder(a.Id, made.FullName, made.Name, "");
                    done.TrySetResult(null);
                }
                catch (Exception e) when (e is ImapCommandException or FolderNotFoundException or ArgumentException) { done.TrySetResult(T("Couldn't create the folder: {0}", e.Message)); }
            });
            // The account's connection takes it between two steps of whatever it is doing; with no connection it waits there.
            if (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(20))) != done.Task) return (null, T("Can't reach the server, trying again"));
            if (await done.Task is { } error) return (null, error);
        }
        else Store.EnsureFolder(a.Id, path, name, "");
        Store.Touch(0);
        return (a.Id + "|" + path, null);
    }

    /// <summary>Whether a folder is one the user made and may delete: not the inbox, Sent, Drafts, Trash, Spam, Archive or Gmail's views.</summary>
    public static bool CanDeleteFolder(Store.FolderRow? f) => f is { Role: "" };

    /// <summary>
    /// Deletes a folder with the mail in it: on the server for an IMAP account, here for the others. Null when done, or a
    /// sentence saying why not. A folder with folders inside is refused: what a server does with those differs.
    /// </summary>
    public static async Task<string?> DeleteFolder(long folderId)
    {
        if (Store.Folder(folderId) is not { } row || !CanDeleteFolder(row)) return T("This folder can't be deleted.");
        var delim = Store.Get("delim." + row.Account) is { Length: > 0 } d ? d : "/";
        if (Store.Folders(row.Account).Any(f => f.Path.StartsWith(row.Path + delim, StringComparison.Ordinal))) return T("Delete the folders inside it first.");
        if (syncs.TryGetValue(row.Account, out var sync) && sync.Account.Kind == "imap")
        {
            var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Enqueue(async (c, ct) =>
            {
                try
                {
                    var f = await c.GetFolderAsync(row.Path, ct);
                    if (f.IsOpen) await f.CloseAsync(false, ct);
                    await f.DeleteAsync(ct);
                    done.TrySetResult(null);
                }
                catch (FolderNotFoundException) { done.TrySetResult(null); }   // gone from the server already: only this copy is left to remove
                catch (Exception e) when (e is ImapCommandException or ArgumentException or InvalidOperationException) { done.TrySetResult(T("Couldn't delete the folder: {0}", e.Message)); }
            });
            if (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(20))) != done.Task) return T("Can't reach the server, trying again");
            if (await done.Task is { } error) return error;
        }
        else if (S.Accounts.FirstOrDefault(a => a.Id == row.Account) is { Kind: "imap" }) return T("Can't reach the server, trying again");
        Store.DeleteFolder(folderId);
        Store.Touch(0);
        return null;
    }

    /// <summary>
    /// Renames a folder the user made (as <see cref="CanDeleteFolder"/>): on the server for an IMAP account, where the
    /// folders inside go with it, here for the others. Filters, quick steps and saved searches that name it, and whether it
    /// is open in the sidebar, follow it. Null when done, or a sentence saying why not.
    /// </summary>
    public static async Task<string?> RenameFolder(long folderId, string name)
    {
        if (Store.Folder(folderId) is not { } row || !CanDeleteFolder(row)) return T("This folder can't be renamed.");
        name = name.Trim();
        var delim = Store.Get("delim." + row.Account) is { Length: > 0 } d ? d : "/";
        if (name.Length is 0 or > 100 || name.Contains(delim) || name.Any(char.IsControl)) return T("That isn't a name a folder can have.");
        int cut = row.Path.LastIndexOf(delim, StringComparison.Ordinal);
        var path = cut < 0 ? name : row.Path[..(cut + delim.Length)] + name;
        if (path == row.Path) return null;
        if (Store.FolderByPath(row.Account, path) is not null) return T("There is already a folder with that name.");
        if (syncs.TryGetValue(row.Account, out var sync) && sync.Account.Kind == "imap")
        {
            var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.Enqueue(async (c, ct) =>
            {
                try
                {
                    var f = await c.GetFolderAsync(row.Path, ct);
                    if (f.IsOpen) await f.CloseAsync(false, ct);
                    await f.RenameAsync(f.ParentFolder, name, ct);
                    path = f.FullName;
                    done.TrySetResult(null);
                }
                catch (Exception e) when (e is ImapCommandException or FolderNotFoundException or ArgumentException or InvalidOperationException) { done.TrySetResult(T("Couldn't rename the folder: {0}", e.Message)); }
            });
            if (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(20))) != done.Task) return T("Can't reach the server, trying again");
            if (await done.Task is { } error) return error;
        }
        else if (S.Accounts.FirstOrDefault(a => a.Id == row.Account) is { Kind: "imap" }) return T("Can't reach the server, trying again");
        Store.RenameFolder(row.Account, row.Path, path, name, delim);

        var (from, to) = (row.Account + "|" + row.Path, row.Account + "|" + path);
        string? Follow(string? v) => v is null ? null : v == from ? to : v.StartsWith(from + delim, StringComparison.Ordinal) ? to + v[from.Length..] : v;
        foreach (var a in S.Rules.SelectMany(r => r.Actions).Concat(S.QuickSteps.SelectMany(q => q.Actions)).Where(a => a.Kind is Act.Move or Act.Copy)) a.Value = Follow(a.Value)!;
        foreach (var ss in S.SavedSearches) ss.Folder = Follow(ss.Folder);
        S.Expanded = S.Expanded.ToDictionary(kv => Follow(kv.Key)!, kv => kv.Value);
        foreach (var keys in new[] { S.HiddenFolders, S.NotifyToggled, S.FlatFolders })
            for (int i = 0; i < keys.Count; i++) keys[i] = Follow(keys[i])!;
        S.StartFolder = Follow(S.StartFolder)!;
        S.Save();
        Store.Touch(0);
        if (S.Accounts.FirstOrDefault(a => a.Id == row.Account) is { } owner && Sieve.Stale(S, owner)) _ = Sieve.Update(S, owner);   // the server's filters name folders too
        return null;
    }

    // ---------- actions on messages ----------

    public static void SetFlag(IReadOnlyList<Msg> msgs, MF flag, bool on)
    {
        var changed = msgs.Where(m => m.Flags.HasFlag(flag) != on).ToList();
        if (changed.Count == 0) return;
        foreach (var m in changed) m.Flags = on ? m.Flags | flag : m.Flags & ~flag;
        Store.SetFlags(changed.Select(m => (m.Id, m.Flags)));
        foreach (var g in changed.GroupBy(m => m.Folder))
        {
            Store.Touch(0);
            if (!IsImap(g.Key, out var sync, out var row)) continue;
            var uids = g.Where(m => m.Uid > 0).Select(m => new UniqueId((uint)m.Uid)).ToList();
            var mf = flag switch { MF.Seen => MessageFlags.Seen, MF.Flagged => MessageFlags.Flagged, MF.Answered => MessageFlags.Answered, _ => MessageFlags.None };
            var keyword = flag == MF.Forwarded ? "$Forwarded" : null;
            sync.Enqueue(async (c, ct) =>
            {
                var f = await sync.Open(c, row.Path, FolderAccess.ReadWrite, ct);
                var req = new StoreFlagsRequest(on ? StoreAction.Add : StoreAction.Remove, mf) { Silent = true };
                if (keyword is not null) req.Keywords.Add(keyword);
                await f.StoreAsync(uids, req, ct);
            });
        }
    }

    /// <summary>
    /// The reader opening unread mail: read on screen at once; the cache and the server are told off the window's thread,
    /// because a big body being saved holds the cache's write lock for a moment. Each step looks at the message's flags
    /// as they are by then, so marking it unread again right away is never undone by this.
    /// </summary>
    public static void MarkRead(IReadOnlyList<Msg> msgs)
    {
        var unread = msgs.Where(m => !m.Flags.HasFlag(MF.Seen)).ToList();
        if (unread.Count == 0) return;
        foreach (var m in unread) m.Flags |= MF.Seen;
        var servers = unread.GroupBy(m => m.Folder).Select(g => IsImap(g.Key, out var sync, out var row) ? (sync, row, g.ToList()) : default).Where(x => x.sync is not null).ToList();
        _ = Task.Run(() =>
        {
            Store.SetFlags(unread.Select(m => (m.Id, m.Flags)));   // read inside the transaction: the flags as they are now
            Store.Touch(0);
            foreach (var (sync, row, list) in servers)
                sync.Enqueue(async (c, ct) =>
                {
                    var uids = list.Where(m => m.Uid > 0 && m.Flags.HasFlag(MF.Seen)).Select(m => new UniqueId((uint)m.Uid)).ToList();
                    if (uids.Count == 0) return;
                    var f = await sync.Open(c, row.Path, FolderAccess.ReadWrite, ct);
                    await f.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen) { Silent = true }, ct);
                });
        });
    }

    public static void SetTag(IReadOnlyList<Msg> msgs, string tag, bool on)
    {
        foreach (var m in msgs)
        {
            var tags = m.TagList.ToList();
            if (on == tags.Contains(tag)) continue;
            if (on) tags.Add(tag); else tags.Remove(tag);
            m.Tags = string.Join(' ', tags);
            Store.SetTags(m.Id, m.Tags);
        }
        foreach (var g in msgs.GroupBy(m => m.Folder))
        {
            if (!IsImap(g.Key, out var sync, out var row)) continue;
            var uids = g.Where(m => m.Uid > 0).Select(m => new UniqueId((uint)m.Uid)).ToList();
            sync.Enqueue(async (c, ct) =>
            {
                var f = await sync.Open(c, row.Path, FolderAccess.ReadWrite, ct);
                var req = new StoreFlagsRequest(on ? StoreAction.Add : StoreAction.Remove, MessageFlags.None) { Silent = true };
                req.Keywords.Add(tag);
                await f.StoreAsync(uids, req, ct);
            });
        }
    }

    /// <summary>(folder, uid) of messages taken out of a folder here whose move or delete hasn't reached the server yet.
    /// A sync of that folder in between still sees them there: without this it added them back, and they had to be deleted twice.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<(long Folder, long Uid), byte> Leaving = new();

    /// <summary>
    /// The messages that can be moved or deleted now: not a paused account's, whose server wouldn't hear of it (they would
    /// come back when it is resumed). Those stay where they are, and the account's line says why. What only waits here to
    /// be uploaded isn't the server's yet.
    /// </summary>
    static List<Msg> Reachable(IReadOnlyList<Msg> msgs)
    {
        var held = msgs.Where(m => m.Uid > 0).GroupBy(m => m.Folder).Where(g => AccountOf(g.Key) is { Paused: true, Kind: "imap" }).ToList();
        foreach (var g in held)
        {
            var a = AccountOf(g.Key)!;
            Report(a, T("{0} is paused: resume it to move or delete its mail.", a.Title), true);
            Store.Touch(g.Key);   // the list took the row out already: it comes back
        }
        return [.. msgs.Except(held.SelectMany(g => g))];
    }

    public static void Move(IReadOnlyList<Msg> msgs, long dest)
    {
        msgs = Reachable(msgs);
        if (Store.Folder(dest) is not { } to) return;
        foreach (var g in msgs.Where(m => m.Folder != dest).GroupBy(m => m.Folder).ToList())
        {
            var list = g.ToList();
            bool imap = IsImap(g.Key, out var sync, out var from);
            if (from is null || from.Account != to.Account) continue;   // between accounts: not offered
            if (!imap && AccountOf(dest) is not { Paused: true, Kind: "imap" })
            {
                foreach (var m in list) { Store.MoveRow(m.Id, dest, Store.NextLocalUid(dest)); m.Folder = dest; }
                Store.Touch(g.Key); Store.Touch(dest); Store.Touch(0);
                continue;
            }
            var old = list.Select(m => (m.Id, m.Uid)).ToList();
            foreach (var m in list) { Store.MoveRow(m.Id, dest, -m.Id); m.Folder = dest; }   // placeholder uid until the server says
            Store.Touch(g.Key); Store.Touch(dest); Store.Touch(0);
            old = [.. old.Where(o => o.Uid > 0)];   // what waits to be uploaded (StoreUploads.cs) goes up into the folder it is in by then
            if (old.Count == 0 || !imap) continue;
            foreach (var o in old) Leaving[(g.Key, o.Uid)] = 0;
            sync.Enqueue(async (c, ct) =>
            {
                try
                {
                    var target = await c.GetFolderAsync(to.Path, ct);
                    var f = await sync.Open(c, from.Path, FolderAccess.ReadWrite, ct);
                    var map = await f.MoveToAsync(old.Select(o => new UniqueId((uint)o.Uid)).ToList(), target, ct);
                    foreach (var (src, dst) in map.Source.Zip(map.Destination))
                        if (old.FirstOrDefault(o => o.Uid == src.Id) is { Id: > 0 } o) Store.MoveRow(o.Id, dest, dst.Id);
                }
                catch (Exception e) when (e is ImapCommandException or FolderNotFoundException)
                {
                    foreach (var (id, uid) in old) Store.MoveRow(id, g.Key, uid);   // refused: put them back
                    Report(sync.Account, T("Couldn't move: {0}", e.Message), true);
                }
                finally { foreach (var o in old) Leaving.TryRemove((g.Key, o.Uid), out _); }
                Store.Touch(g.Key); Store.Touch(dest); Store.Touch(0);
            });
        }
    }

    /// <summary>
    /// Trash kept to Settings.TrashDays: a message goes for good that many days after this computer first saw it in
    /// Trash. Not by its date: turning this on must not take at once an old message deleted a minute ago.
    /// </summary>
    internal static void PurgeTrash(Account a)
    {
        if (S.TrashDays <= 0 || Store.FolderByRole(a.Id, "trash") is not { } f) return;
        if (Store.AgedInTrash(f.Id, TimeSpan.FromDays(S.TrashDays)) is { Count: > 0 } old) Delete(old, permanent: true);
    }

    /// <summary>To Trash; from Trash or Spam (or with no Trash), gone for good.</summary>
    public static void Delete(IReadOnlyList<Msg> msgs, bool permanent = false)
    {
        msgs = Reachable(msgs);
        foreach (var g in msgs.GroupBy(m => m.Folder).ToList())
        {
            var row = Store.Folder(g.Key);
            if (row is null) continue;
            var trash = Store.FolderByRole(row.Account, "trash");
            if (!permanent && trash is not null && row.Role is not ("trash" or "spam")) { Move(g.ToList(), trash.Id); continue; }
            var list = g.ToList();
            Store.DeleteMessages(list.Select(m => m.Id));   // and what was waiting to be uploaded is no longer
            foreach (var m in list) uploading.TryRemove(m.Id, out _);
            Store.Touch(g.Key); Store.Touch(0);
            if (!IsImap(g.Key, out var sync, out _)) continue;
            var uids = list.Where(m => m.Uid > 0).Select(m => new UniqueId((uint)m.Uid)).ToList();
            if (uids.Count == 0) continue;
            foreach (var u in uids) Leaving[(g.Key, u.Id)] = 0;
            sync.Enqueue(async (c, ct) =>
            {
                try
                {
                    var f = await sync.Open(c, row.Path, FolderAccess.ReadWrite, ct);
                    await f.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, ct);
                    await f.ExpungeAsync(uids, ct);
                }
                finally { foreach (var u in uids) Leaving.TryRemove((g.Key, u.Id), out _); }
            });
        }
    }

    public static async Task MarkSpam(IReadOnlyList<Msg> msgs, bool spam)
    {
        foreach (var m in msgs)
        {
            var before = Store.Verdict(m);
            if (before == (spam ? 1 : 0) || await LoadBody(m) is not { } mime) continue;   // learned already
            await Task.Run(() => Spam.Train(mime, spam, undo: before == (spam ? 0 : 1)));   // taken back only if it was learned the other way
            Store.SetVerdict(m, spam ? 1 : 0);
        }
        var senders = msgs.Select(m => m.FromAddr.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        S.NotSpam = [.. S.NotSpam.Where(x => !senders.Contains(x, StringComparer.OrdinalIgnoreCase)), .. spam ? [] : senders];
        S.Save();
        foreach (var g in msgs.GroupBy(m => m.Folder).ToList())
        {
            var acc = Store.Folder(g.Key)?.Account;
            if (acc is null) continue;
            if (Store.FolderByRole(acc, spam ? "spam" : "inbox") is { } dest) Move(g.ToList(), dest.Id);
            else if (S.Accounts.FirstOrDefault(a => a.Id == acc) is { } a) Report(a, T("This account has no Spam folder; the filter still learned from it."));
        }
    }

    /// <summary>Does <paramref name="how"/> (a move, a delete, an archive) and says where the messages went: "Moved to Archive". Empty when none
    /// moved (a paused account, a deletion for good). A server that refuses later says so on the account's line, and they come back.</summary>
    public static async Task<string> Moved(IReadOnlyList<Msg> msgs, Func<Task> how)
    {
        var from = msgs.Select(m => m.Folder).ToList();
        await how();
        var to = msgs.Where((m, i) => m.Folder != from[i]).Select(m => m.Folder).Distinct().Select(Store.Folder).OfType<Store.FolderRow>().Select(f => f.Place).Distinct().ToList();
        return to.Count == 0 ? "" : T("Moved to {0}", string.Join(", ", to));
    }

    public static Task Archive(IReadOnlyList<Msg> msgs)
    {
        if (S.ArchiveBy == 0)
        {
            foreach (var g in msgs.GroupBy(m => m.Folder).ToList())
                if (Store.Folder(g.Key) is { } row && Store.FolderByRole(row.Account, "archive") is { } dest) Move(g.ToList(), dest.Id);
            return Task.CompletedTask;
        }
        return ArchiveByDate(msgs.ToList());
    }

    /// <summary>Archive/2026 (or Archive/2026/12) by the message's date, the folders made when missing; Archive itself when one can't be.</summary>
    static async Task ArchiveByDate(List<Msg> msgs)
    {
        foreach (var g in msgs.GroupBy(m => (Account: Store.Folder(m.Folder)?.Account, m.Date.LocalDateTime.Year, Month: S.ArchiveBy == 2 ? m.Date.LocalDateTime.Month : 0)).ToList())
        {
            if (g.Key.Account is not { } acc || Store.FolderByRole(acc, "archive") is not { } root || S.Accounts.FirstOrDefault(a => a.Id == acc) is not { } a) continue;
            var dest = root;
            var made = await CreateFolder(a, root.Path, g.Key.Year.ToString(CultureInfo.InvariantCulture));
            if (made.Value is { } y && Store.FolderByPath(acc, y[(acc.Length + 1)..]) is { } year)
            {
                dest = year;
                if (g.Key.Month > 0 && (await CreateFolder(a, year.Path, g.Key.Month.ToString("00", CultureInfo.InvariantCulture))).Value is { } mo
                    && Store.FolderByPath(acc, mo[(acc.Length + 1)..]) is { } month) dest = month;
            }
            var move = g.Where(m => m.Folder != dest.Id).ToList();
            if (move.Count > 0) Move(move, dest.Id);
        }
    }

    /// <summary>
    /// The whole message: from the cache (read and parsed off the caller's thread), or fetched now on the account's
    /// reader connection, which nothing else uses (AccountSync.FetchNow). Null when it can't be had now (offline, gone).
    /// </summary>
    public static async Task<MimeMessage?> LoadBody(Msg m)
    {
        if (await Task.Run(() => Cached(m.Id)) is { } cached) return cached;
        if (!IsImap(m.Folder, out var sync, out var row) || m.Uid <= 0) return null;
        try { if (!await sync.FetchNow(row.Path, [(m.Id, m.Uid)], urgent: true)) return null; }
        catch (Exception e) when (Unreachable(e)) { return null; }
        return await Task.Run(() => Cached(m.Id));
    }

    static MimeMessage? Cached(long id) => Store.Body(id) is { } raw ? Html.Parse(raw) : null;

    static bool Unreachable(Exception e) => e is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or SslHandshakeException
        or TimeoutException or AuthenticationException or ServiceNotConnectedException or OperationCanceledException or MessageNotFoundException or FolderNotFoundException;

    /// <summary>
    /// Messages the window may show next (the shown one's neighbours in the list): those whose body isn't here yet are
    /// fetched now, one at a time, while the reader connection has nothing else to do. Small ones only: a click must
    /// never wait long behind them.
    /// </summary>
    public static void Prefetch(IEnumerable<Msg> msgs)
    {
        var wanted = new List<(AccountSync Sync, string Path, long Id, long Uid)>();
        foreach (var m in msgs)
            if (m.Uid > 0 && m.OutboxId == 0 && m.Size < 1 << 20 && IsImap(m.Folder, out var sync, out var row)) wanted.Add((sync, row.Path, m.Id, m.Uid));
        if (wanted.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var (sync, path, id, uid) in wanted)
                try { if (!Store.HasBody(id) && !await sync.FetchNow(path, [(id, uid)], urgent: false)) return; }
                catch (Exception e) when (Unreachable(e)) { return; }
        });
    }

    // ---------- sending ----------

    // Android: .NET can't ask whether a certificate was revoked there, and MailKit would then refuse every server; the
    // chain and the name are still checked, as Android's own apps do (CheckCertificateRevocation on each client).
    static SecureSocketOptions Opt(Sec s) => s switch { Sec.Ssl => SecureSocketOptions.SslOnConnect, Sec.StartTls => SecureSocketOptions.StartTls, _ => SecureSocketOptions.None };

    /// <param name="copy">False: nothing in Sent (a read receipt).</param>
    public static async Task Send(Account a, MimeMessage message, CancellationToken ct = default, bool copy = true)
    {
        // An account without an outgoing server (half set up, or receive-only): a send failure the outbox shows and
        // retries, not a crash of the window that ticks it.
        if (a.OutHost.Trim().Length == 0 || a.OutPort is <= 0 or > 65535) throw new IOException(T("This account has no SMTP server set."));
        bool notify = Receipts.TakeDelivery(message);
        message = await Pgp.Shared.Outgoing(a, message, ct);   // Autocrypt header; signed / encrypted when compose asked (Pgp.cs)
        using (var smtp = new SmtpClient { Timeout = 60_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() })
        {
            await smtp.ConnectAsync(a.OutHost, a.OutPort, Opt(a.OutSec), ct);
            if (a.Password is not null && smtp.Capabilities.Contains(SmtpCapability.Authentication))
                await SignIn(smtp, a, a.OutUser.Length > 0 ? a.OutUser : a.User, ct);
            await (notify ? Receipts.SendNotified(smtp, message, ct) : smtp.SendAsync(message, ct));
            try { await smtp.DisconnectAsync(true, ct); }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or OperationCanceledException) { }   // the server has the message: a failed goodbye mustn't send it again
        }
        Store.Collect(message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes));
        // Gmail files what it sends by itself; everyone else needs a copy put in Sent.
        if (copy && !a.OutHost.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase)) _ = SaveCopy(a, message, "sent", MF.Seen);
    }

    /// <summary>
    /// A copy in one of the account's folders: a draft, or what was just sent. It is in the cache, on disk, when this
    /// returns. An IMAP server gets it once the account is connected, now or after a restart (UploadPending): the task
    /// ends then, with null, or with why the server refused it. Null: there is no server to wait for (or no such folder).
    /// </summary>
    public static Task<string?>? SaveCopy(Account a, MimeMessage message, string role, MF flags)
    {
        var folder = Store.FolderByRole(a.Id, role);
        // An account that hasn't listed its folders yet: a draft still needs a place. It moves to the server's Drafts when that is known.
        if (folder is null && a.Kind == "imap" && role == "drafts") folder = Store.Folder(Store.EnsureFolder(a.Id, "Drafts", "Drafts", "drafts"));
        if (folder is null) return null;
        var raw = Html.Bytes(message);
        if (a.Kind != "imap")
        {
            Store.Insert(folder.Id, [NewMsg.From(message, Store.NextLocalUid(folder.Id), flags, raw.Length)], [raw]);
            Store.Touch(folder.Id); Store.Touch(0);
            return null;
        }
        var id = Store.InsertPending(folder.Id, message, flags, raw);
        Store.Touch(folder.Id); Store.Touch(0);
        var done = uploading[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (syncs.TryGetValue(a.Id, out var sync)) sync.Kick(full: false);
        return done.Task;
    }

    /// <summary>Whoever saved a copy in this run and waits to hear that the server has it (SaveCopy's task).</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<string?>> uploading = new();

    /// <summary>
    /// Sends the server what was saved here while it couldn't be reached (StoreUploads.cs), each message once. A message
    /// the server refuses stays here, with the reason, and is offered again at the next full check (<paramref name="again"/>).
    /// Returns the folders that got something, and what to tell the user ("" when nothing was refused).
    /// </summary>
    /// <param name="append">Puts the message in the folder; returns its uid there (0: the server didn't say). Throws what the server answered when it refuses.</param>
    /// <param name="remove">Takes an uploaded copy back: the message was deleted or sent while it was going up.</param>
    internal static async Task<(List<string> Paths, string Problem)> UploadPending(Account a, bool again, Func<string, bool> onServer,
        Func<Store.FolderRow, MimeMessage, MF, Task<long>> append, Func<Store.FolderRow, long, Task> remove)
    {
        var paths = new List<string>();
        string problem = "";
        foreach (var (id, error) in Store.Uploads(a.Id))
        {
            if (error.Length > 0 && !again) continue;
            if (Store.Message(id) is not { } m || Store.Folder(m.Folder) is not { } home || Store.Body(id) is not { } raw) continue;
            // Saved before the account knew its folders (or the folder was renamed since): the server's folder for the same thing.
            var dest = onServer(home.Path) ? home
                : Store.Folders(a.Id).Where(f => f.Role == home.Role && f.Role.Length > 0 && onServer(f.Path)).MinBy(f => f.Path.Length);
            string? why = null;
            long uid = 0;
            if (dest is null) why = T("The server has no folder for it.");
            else
                try
                {
                    if (dest.Id != home.Id) { Store.MoveRow(id, dest.Id, -id); Store.Touch(home.Id); Store.Touch(0); }
                    uid = await append(dest, Html.Parse(raw), m.Flags);
                }
                catch (Exception e) when (e is ImapCommandException or FolderNotFoundException) { why = e.Message; }
            if (why is not null)
            {
                Store.UploadFailed(id, why);
                problem = T("{0} is kept on this computer; the server didn't take it: {1}", m.ShownSubject, why);
                Report(a, problem, true);
                if (uploading.TryRemove(id, out var refused)) refused.TrySetResult(why);
                continue;
            }
            // ponytail: a crash right here uploads it a second time at the next start; a draft replaces its older copy (AccountSync.Upload), a sent copy would be there twice.
            if (!Store.Uploaded(id)) { if (uid > 0) await remove(dest!, uid); continue; }
            if (uid > 0) Store.MoveRow(id, dest!.Id, uid);   // else the next sync of the folder finds it by its Message-ID
            Store.Touch(dest!.Id);
            paths.Add(dest.Path);
            if (uploading.TryRemove(id, out var done)) done.TrySetResult(null);
        }
        return (paths, problem);
    }

    // ---------- what happens to new mail ----------

    /// <summary>
    /// New mail the server put in Spam, from a sender the user marked Not spam: treated as if it had come to the inbox
    /// (<see cref="Process"/>). Only when its DKIM signature says it is really theirs, and once per message: marked as spam
    /// afterwards, on the phone say, it stays there. Returns whether to announce it.
    /// </summary>
    internal static async Task<bool> Rescue(Account a, Msg msg, MimeMessage mime, Func<string, Task<List<string>?>>? dns = null)
    {
        if (!MailTools.IsNotSpam(msg.FromAddr) || MailTools.IsBlocked(msg.FromAddr) || Store.Verdict(msg) is not null || !await Safety.Signed(mime, dns)) return false;
        Store.SetVerdict(msg, -1);
        return Process(a, msg, mime);
    }

    /// <summary>Spam filter, then the user's filters. Returns true when the message stayed where it arrived.</summary>
    internal static bool Process(Account a, Msg msg, MimeMessage mime, bool feed = true)
    {
        arrivals.AddOrUpdate(a.Id, 1, (_, n) => n + 1);   // counted for --do check, also when IDLE brought it
        if (MailTools.Blocked(a, msg)) return false;   // blocked senders go to Trash or Spam (Tools.cs)
        if (S.SpamFilter && !MailTools.IsNotSpam(msg.FromAddr) && Spam.Score(mime) * 100 >= S.SpamThreshold && Store.FolderByRole(a.Id, "spam") is { } spamFolder)
        {
            Move([msg], spamFolder.Id);
            return false;
        }
        Pgp.Shared.Collect(mime);   // Autocrypt: the sender's key from its header (Pgp.cs)
        var matched = new List<string>();
        var acts = Filters.Plan(Sieve.Here(S, a), a.Id, mime, msg.Size, matched);
        bool stays = Apply(a, [msg], acts);
        bool shown = !stays || MailTools.Arrived(a, msg, mime);   // muted conversations, the Screener: no notification (Tools.cs)
        if (stays && Store.Folder(msg.Folder)?.Role == "spam" && Store.FolderByRole(a.Id, "inbox") is { } inbox) Move([msg], inbox.Id);   // Rescue
        if (shown && feed) Family.NewMail(a, msg, matched);       // what Cron Labs' "new mail" trigger reads (Family.cs)
        return stays && shown;
    }

    public static bool Apply(Account a, IReadOnlyList<Msg> msgs, List<RuleAction> acts)
    {
        bool stays = true;
        foreach (var act in acts)
        {
            switch (act.Kind)
            {
                case Act.MarkRead: SetFlag(msgs, MF.Seen, true); break;
                case Act.Flag: SetFlag(msgs, MF.Flagged, true); break;
                case Act.Tag when act.Value.Length > 0: SetTag(msgs, act.Value, true); break;
                case Act.Delete: Delete(msgs); stays = false; break;
                case Act.Spam when Store.FolderByRole(a.Id, "spam") is { } sp: Move(msgs, sp.Id); stays = false; break;
                case Act.Move or Act.Copy when ResolveFolder(act.Value) is { } dest && dest.Account == a.Id:
                    if (act.Kind == Act.Move) { Move(msgs, dest.Id); stays = false; }
                    else Copy(msgs, dest);
                    break;
            }
            if (!stays) break;
        }
        Family.StartJobs(a, msgs, acts);   // "Start a Cron Labs job": after the rest, so it is told where the message ended up
        return stays;
    }

    public static Store.FolderRow? ResolveFolder(string value)
    {
        var bar = value.IndexOf('|');
        if (bar <= 0) return null;
        string account = value[..bar], path = value[(bar + 1)..];
        if (Store.FolderByPath(account, path) is { } exact) return exact;
        // Imported filters write folders with "/" (Thunderbird's URIs); the server may use "." between levels.
        var delim = Store.Get("delim." + account) ?? "/";
        return Store.Folders(account).FirstOrDefault(f => f.Path.Replace(delim, "/").Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    // ---------- Gmail labels ----------

    /// <summary>A Gmail account: its folders are labels, and one message can carry several.</summary>
    public static bool IsGmail(string accountId) => S.Accounts.FirstOrDefault(a => a.Id == accountId) is { Kind: "imap" } a
        && (a.Auth == "google" || a.InHost.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase) || a.InHost.EndsWith("googlemail.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>The labels the user made (Gmail's own [Gmail]/… views and the special folders left out).</summary>
    public static List<Store.FolderRow> GmailLabels(string accountId) =>
        [.. Store.Folders(accountId).Where(f => f.Role == "" && !f.Path.StartsWith("[Gmail]", StringComparison.Ordinal) && !f.Path.StartsWith("[Google Mail]", StringComparison.Ordinal)).OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>The labels a message carries here: those of its account's labels that hold a copy with its Message-ID.</summary>
    public static HashSet<long> LabelsOf(Msg m) => m.MessageId.Length == 0 ? [] :
        [.. Store.Query("SELECT DISTINCT folder FROM messages WHERE msgid=$1", r => r.GetInt64(0), m.MessageId)];

    /// <summary>
    /// Puts a label on messages, or takes it off, without moving them: on adds a copy there (Gmail's way of labelling
    /// over IMAP); off expunges only the copy in that label, which in Gmail takes off the label and nothing else.
    /// </summary>
    public static void SetLabel(IReadOnlyList<Msg> msgs, Store.FolderRow label, bool on)
    {
        msgs = Reachable(msgs);
        if (on) { Copy([.. msgs.Where(m => m.Folder != label.Id)], label); return; }
        var copies = Store.CopiesIn(label.Id, [.. msgs.Select(m => m.MessageId).Where(id => id.Length > 0)]);
        if (copies.Count == 0) return;
        Store.DeleteMessages(copies.Select(x => x.Id));
        Store.Touch(label.Id);
        if (!IsImap(label.Id, out var sync, out var row)) return;
        var uids = copies.Where(x => x.Uid > 0).Select(x => new UniqueId((uint)x.Uid)).ToList();
        foreach (var x in copies) Leaving[(row.Id, x.Uid)] = 0;   // a sync in between mustn't bring them back
        sync.Enqueue(async (c, ct) =>
        {
            var f = await sync.Open(c, row.Path, FolderAccess.ReadWrite, ct);
            await f.AddFlagsAsync(uids, MessageFlags.Deleted, true, ct);
            await f.ExpungeAsync(uids, ct);
            foreach (var x in copies) Leaving.TryRemove((row.Id, x.Uid), out _);
        });
    }

    static void Copy(IReadOnlyList<Msg> msgs, Store.FolderRow dest)
    {
        msgs = Reachable(msgs);
        foreach (var g in msgs.GroupBy(m => m.Folder))
        {
            if (IsImap(g.Key, out var sync, out var row))
            {
                var uids = g.Where(m => m.Uid > 0).Select(m => new UniqueId((uint)m.Uid)).ToList();
                sync.Enqueue(async (c, ct) =>
                {
                    var target = await c.GetFolderAsync(dest.Path, ct);
                    var f = await sync.Open(c, row.Path, FolderAccess.ReadOnly, ct);
                    await f.CopyToAsync(uids, target, ct);
                    sync.Kick(full: false, dest.Path);
                });
                continue;
            }
            foreach (var m in g)
                if (Store.Body(m.Id) is { } raw)
                    Store.Insert(dest.Id, [NewMsg.From(Html.Parse(raw), Store.NextLocalUid(dest.Id), m.Flags, raw.Length)], [raw]);
            Store.Touch(dest.Id);
        }
    }

    /// <summary>"Run filters now" on a folder: on bodies already here, and on headers for the rest.</summary>
    public static async Task<int> RunFilters(long folderId, IReadOnlyList<Rule> rules)
    {
        if (AccountOf(folderId) is not { } a) return 0;
        var msgs = await Task.Run(() => Store.List([folderId], "", Store.Quick.None));
        int hits = 0;
        foreach (var m in msgs)
        {
            var mime = await Task.Run(() => Store.Body(m.Id) is { } raw ? Html.Parse(raw) : Headers(m));
            var acts = Filters.Plan(rules, a.Id, mime, m.Size);
            if (acts.Count == 0) continue;
            hits++;
            Apply(a, [m], acts);
        }
        return hits;
    }

    static MimeMessage Headers(Msg m)
    {
        var mime = new MimeMessage { Subject = m.Subject, Body = new TextPart("plain") { Text = m.Preview } };
        mime.From.Add(new MailboxAddress(m.FromName, m.FromAddr));
        if (InternetAddressList.TryParse(m.To, out var to)) mime.To.AddRange(to);
        if (InternetAddressList.TryParse(m.Cc, out var cc)) mime.Cc.AddRange(cc);
        return mime;
    }

    /// <summary>The account's password, or for one signed in with Google a fresh access token (XOAUTH2).</summary>
    internal static async Task SignIn(IMailService server, Account a, string user, CancellationToken ct)
    {
        if (a.Auth is "google" or "microsoft") await server.AuthenticateAsync(new SaslMechanismOAuth2(user, await GoogleAuth.AccessToken(a.Password ?? "", ct, a.Auth == "microsoft")), ct);
        else await server.AuthenticateAsync(user, a.Password ?? "", ct);
    }

    // ---------- checking an account before saving it ----------

    public static async Task<string?> Test(Account a, CancellationToken ct)
    {
        try
        {
            if (a.Kind == "imap")
            {
                using var c = new ImapClient { Timeout = 30_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() };
                await c.ConnectAsync(a.InHost, a.InPort, Opt(a.InSec), ct);
                await SignIn(c, a, a.User, ct);
                await c.DisconnectAsync(true, ct);
            }
            else if (a.Kind == "pop3")
            {
                using var p = new Pop3Client { Timeout = 30_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() };
                await p.ConnectAsync(a.InHost, a.InPort, Opt(a.InSec), ct);
                await SignIn(p, a, a.User, ct);
                await p.DisconnectAsync(true, ct);
            }
            using var s = new SmtpClient { Timeout = 30_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() };
            await s.ConnectAsync(a.OutHost, a.OutPort, Opt(a.OutSec), ct);
            if (s.Capabilities.Contains(SmtpCapability.Authentication)) await SignIn(s, a, a.OutUser.Length > 0 ? a.OutUser : a.User, ct);
            await s.DisconnectAsync(true, ct);
            return null;
        }
        catch (AuthenticationException e) when (a.Auth is "google" or "microsoft") { return e.Message; }
        catch (AuthenticationException) { return T("The server didn't accept the user name or password. Gmail, Yahoo and iCloud need an app password; Outlook.com and Microsoft 365 need Microsoft sign-in, which Mail Labs doesn't support yet."); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or SslHandshakeException or ProtocolException or CommandException or OperationCanceledException or TimeoutException)
        { return e.Message; }
    }

    internal static SecureSocketOptions Options(Sec s) => Opt(s);

    /// <summary>Whether a server of the account is reached without encryption over a network (a server on this computer, like a mail bridge, needs none).</summary>
    public static bool Unencrypted(Account a) => a.Kind != "local" &&
        new[] { (a.InHost, a.InSec), (a.OutHost, a.OutSec) }.Any(x => x.Item2 == Sec.None && x.Item1.Length > 0 && x.Item1 is not ("localhost" or "127.0.0.1" or "::1"));
}

/// <summary>
/// One account's connection: a work loop (folder sync, jobs, then downloading every body); for IMAP also a second
/// connection idling on the inbox, and a third, opened after the first check, that fetches only what the reader asks for.
/// </summary>
public sealed class AccountSync(Account account)
{
    public Account Account { get; } = account;
    readonly Channel<Func<ImapClient, CancellationToken, Task>> jobs = Channel.CreateUnbounded<Func<ImapClient, CancellationToken, Task>>();
    readonly SemaphoreSlim wake = new(0);
    readonly CancellationTokenSource cts = new();
    volatile bool fullDue = true;
    readonly HashSet<string> dirty = [];
    string delimiter = "/";
    HashSet<string> onServer = [];   // the folders the server listed at the last full check
    string problem = "";             // something the server refused that is still waiting here: stays under the account's name
    readonly HashSet<long> unfetchable = [];   // the server sent no body for these (gone meanwhile): not asked again until the next full check
    int bodiesTotal = -1, bodiesHere;          // for "1,240 of 8,500 · downloading messages"; -1: to be counted
    // A first reading of the message lists: what the server says each folder holds, and the messages of the folders
    // already read. Null on an ordinary check, which says nothing; listTotalKnown is false when a folder's count was refused.
    Dictionary<string, int>? listCounts;
    bool listTotalKnown;
    int listed;
    DateTime lastFull;

    public void Start() => _ = Task.Run(Loop);

    public void Stop()
    {
        cts.Cancel(); wake.Release(); CheckFailed("stopped");
        _ = Task.Run(async () => { await readerLock.WaitAsync(); reader?.Dispose(); reader = null; readerLock.Release(); });
    }

    // "Check now and tell me when it's done" (the command line's check): asked before a full sync starts, answered when
    // that sync ends, with null or what went wrong.
    readonly List<TaskCompletionSource<string?>> waiters = [];
    List<TaskCompletionSource<string?>> checking = [];

    public Task<string?> Check()
    {
        var t = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (waiters) waiters.Add(t);
        if (cts.IsCancellationRequested) CheckFailed("stopped");
        Kick(full: true);
        return t.Task;
    }

    List<TaskCompletionSource<string?>> Waiting() { lock (waiters) { var w = waiters.ToList(); waiters.Clear(); return w; } }
    static void Checked(List<TaskCompletionSource<string?>> who, string? problem) { foreach (var t in who) t.TrySetResult(problem); }
    void CheckFailed(string problem) { Checked(checking, problem); Checked(Waiting(), problem); }

    public void Enqueue(Func<ImapClient, CancellationToken, Task> job)
    {
        jobs.Writer.TryWrite(job);
        wake.Release();
    }

    public void Kick(bool full, string? path = null)
    {
        if (full) fullDue = true;
        if (path is not null) lock (dirty) dirty.Add(path);
        wake.Release();
    }

    public void Resume() { if (DateTime.UtcNow - lastFull > TimeSpan.FromMinutes(1)) Kick(full: true); }

    async Task Loop()
    {
        var ct = cts.Token;
        var backoff = TimeSpan.FromSeconds(5);
        // Servers, mobile networks and a sleeping device drop quiet connections all the time: the first failure after a
        // connection that had held is made good without a word. It is said, and waited out longer and longer, from the second on.
        int failed = 0;
        DateTime? up = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Account.Password is null) { Mailer.Report(Account, T("Password needed"), true); CheckFailed("Password needed"); await wake.WaitAsync(ct); continue; }
                if (Account.Kind == "pop3") { checking = Waiting(); await PopOnce(ct); Checked(checking, null); Mailer.PurgeTrash(Account); (failed, backoff) = (0, TimeSpan.FromSeconds(5)); await Wait(null, ct); continue; }
                up = null;
                using var c = await Connect(ct, report: failed == 0);
                up = DateTime.UtcNow;
                using var idle = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
                Task? idler = null;
                try
                {
                    while (!ct.IsCancellationRequested && c.IsConnected)
                    {
                        await RunJobs(c, ct);
                        if (fullDue)
                        {
                            fullDue = false;
                            checking = Waiting();
                            await SyncAll(c, ct);
                            Checked(checking, null);
                            Mailer.PurgeTrash(Account);
                            if (idler is null) _ = WarmReader();
                            idler ??= c.Capabilities.Contains(ImapCapability.Idle) ? Task.Run(() => Idle(linked.Token)) : null;
                            continue;
                        }
                        foreach (var p in await Upload(c, again: false, ct)) lock (dirty) dirty.Add(p);
                        string[] paths;
                        lock (dirty) { paths = [.. dirty]; dirty.Clear(); }
                        foreach (var p in paths)
                            if (Store.FolderByPath(Account.Id, p) is { } row) await SyncFolder(c, row, ct);
                        if (paths.Length > 0) continue;
                        if (await Download(c, ct)) continue;
                        Mailer.Report(Account, problem, problem.Length > 0);
                        await Wait(c, ct);
                    }
                }
                finally { idle.Cancel(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (AuthenticationException e) when (!Busy(e))
            {
                Mailer.Report(Account, Account.Auth == "google" ? T("Google sign-in has expired: sign in again in Settings, Accounts.") : Account.Auth == "microsoft" ? T("Microsoft sign-in has expired: sign in again in Settings, Accounts.") : T("Wrong password"), true);
                CheckFailed("Wrong password");
                await wake.WaitAsync(ct).ContinueWith(_ => { });   // until the password is changed (Restart) or Sync is pressed
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or SslHandshakeException or TimeoutException or OperationCanceledException or ServiceNotConnectedException || Busy(e))
            {
                Asked();
                bool held = DateTime.UtcNow - up > Held;
                up = null;
                if (held) (failed, backoff) = (0, TimeSpan.FromSeconds(5));
                if (++failed == 1)
                {
                    lock (waiters) waiters.AddRange(checking);   // who asked for this check is answered by the next try
                    checking = [];
                    fullDue = true;
                    if (!held) try { await Pause(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
                    continue;
                }
                Mailer.Report(Account, T("Can't reach the server, trying again"), true);
                CheckFailed("Can't reach the server: " + e.Message);
                try { await Pause(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
                fullDue = true;
            }
            catch (Exception e)
            {
                // Anything unforeseen (a message this app can't take in, the cache refusing a write): said under the account
                // and tried again. Unhandled, it ended this loop without a word and the account stopped syncing until a restart.
                Asked();
                Mailer.Report(Account, T("Sync stopped: {0}", e.Message), true);
                CheckFailed("Sync stopped: " + e.Message);
                try { await Pause(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
                fullDue = true;
            }
        }
    }

    /// <summary>How long a connection has to last for its loss to be an ordinary one.</summary>
    internal static TimeSpan Held = TimeSpan.FromSeconds(30);
    /// <summary>After this long unused a connection is tried before it is trusted: a dead one takes a minute to say so.</summary>
    internal static TimeSpan Quiet = TimeSpan.FromMinutes(1);

    /// <summary>Until a job, a change on the server, or the next periodic sync.</summary>
    async Task Wait(ImapClient? c, CancellationToken ct)
    {
        var since = DateTime.UtcNow;
        if (await wake.WaitAsync(TimeSpan.FromMinutes(Account.Every), ct) is false) fullDue = true;
        if (c is not null && DateTime.UtcNow - since > Quiet) await Ping(c, ct);
    }

    static async Task Ping(ImapClient c, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        await c.NoOpAsync(limit.Token);
    }

    /// <summary>Before trying the server again; asking for a check, or doing anything that needs it, tries at once.</summary>
    Task Pause(TimeSpan time, CancellationToken ct) => wake.WaitAsync(time, ct);

    /// <summary>As a try fails, before that is said: what was asked until now had its answer in it, what is asked from now on cuts the pause short.</summary>
    void Asked() { while (wake.Wait(0)) { } }

    /// <summary>A sign-in refused because too many connections are open (the dropped ones count until the server notices): not a wrong password.</summary>
    static bool Busy(Exception e) => e is AuthenticationException &&
        System.Text.RegularExpressions.Regex.IsMatch(e.Message, "too many|simultaneous|maximum number|unavailable|temporar|try again", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    async Task<ImapClient> Connect(CancellationToken ct, bool report = true)
    {
        if (report) Mailer.Report(Account, T("Connecting…"));
        var c = new ImapClient { Timeout = 60_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() };
        try
        {
            await c.ConnectAsync(Account.InHost, Account.InPort, Mailer.Options(Account.InSec), ct);
            await Mailer.SignIn(c, Account, Account.User, ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    async Task RunJobs(ImapClient c, CancellationToken ct)
    {
        while (jobs.Reader.TryRead(out var j))
        {
            try { await j(c, ct); }
            catch (Exception e) when (e is ImapCommandException or FolderNotFoundException or MessageNotFoundException)
            {
                Mailer.Report(Account, e.Message, true);
            }
            catch (Exception e) when (!c.IsConnected || e is IOException or ProtocolException)
            {
                // The connection dropped mid-job: the job runs again after reconnecting. Unless the server did it and only its answer
                // couldn't be read: doing it again would do it twice.
                if (!Garbled(e)) jobs.Writer.TryWrite(j);
                throw;
            }
        }
    }

    /// <summary>What was saved here while the server couldn't be reached goes up now (Mailer.UploadPending). Returns the folders to look at again.</summary>
    async Task<List<string>> Upload(ImapClient c, bool again, CancellationToken ct)
    {
        var (paths, said) = await Mailer.UploadPending(Account, again, onServer.Contains, async (folder, m, flags) =>
        {
            var f = await Open(c, folder.Path, FolderAccess.ReadWrite, ct);
            // A draft saved again replaces the server's older copy, also when deleting that one was never sent (the app was closed first).
            IList<UniqueId> older = folder.Role == "drafts" && m.MessageId is { Length: > 0 } mid ? await f.SearchAsync(SearchQuery.HeaderContains("Message-ID", mid), ct) : [];
            var mflags = (flags.HasFlag(MF.Seen) ? MessageFlags.Seen : 0) | (flags.HasFlag(MF.Draft) ? MessageFlags.Draft : 0) | (flags.HasFlag(MF.Flagged) ? MessageFlags.Flagged : 0);
            UniqueId? uid;
            // Stored, but the answer can't be read (SmarterMail): it isn't sent again; the next sync finds it by its Message-ID.
            try { uid = await f.AppendAsync(new AppendRequest(m, mflags), ct); }
            catch (ImapProtocolException e) when (Garbled(e)) { return 0; }
            if (older.Count > 0) await Expunge(f, older, ct);
            return uid?.Id ?? 0;
        }, async (folder, uid) => await Expunge(await Open(c, folder.Path, FolderAccess.ReadWrite, ct), [new UniqueId((uint)uid)], ct));
        if (again || said.Length > 0) problem = said;
        return paths;
    }

    /// <summary>
    /// The server did what was asked but its answer is malformed: SmarterMail ends a command with an empty response code,
    /// "OK [] …", which MailKit can't read, and the connection is dropped. What was asked mustn't be asked again.
    /// </summary>
    static bool Garbled(Exception e) => e is ImapProtocolException && e.Message.StartsWith("Syntax error in", StringComparison.Ordinal) && e.Message.Contains("response code", StringComparison.Ordinal);

    static async Task Expunge(IMailFolder f, IList<UniqueId> uids, CancellationToken ct)
    {
        await f.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, ct);
        await f.ExpungeAsync(uids, ct);
    }

    public async Task<IMailFolder> Open(ImapClient c, string path, FolderAccess access, CancellationToken ct)
    {
        var f = await c.GetFolderAsync(path, ct);
        if (!f.IsOpen || (access == FolderAccess.ReadWrite && f.Access != FolderAccess.ReadWrite)) await f.OpenAsync(access, ct);
        return f;
    }

    public async Task<byte[]> Fetch(ImapClient c, string path, long id, uint uid, CancellationToken ct)
    {
        var f = await Open(c, path, FolderAccess.ReadOnly, ct);
        using var s = await f.GetStreamAsync(new UniqueId(uid), ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        var raw = ms.ToArray();
        Store.SaveBody(id, raw);
        return raw;
    }

    /// <summary>
    /// The bodies of several messages of one folder in one FETCH (BODY.PEEK[]: nothing is marked read), each saved as
    /// it arrives. Returns the ids saved; a message the server sent nothing for (expunged meanwhile) isn't among them.
    /// </summary>
    internal static async Task<HashSet<long>> FetchMany(IMailFolder f, IReadOnlyList<(long Id, long Uid)> msgs, CancellationToken ct)
    {
        var byUid = msgs.ToDictionary(m => (uint)m.Uid, m => m.Id);
        var got = new HashSet<long>();
        await ((ImapFolder)f).GetStreamsAsync([.. msgs.Select(m => new UniqueId((uint)m.Uid))], async (_, _, uid, stream, token) =>
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, token);
            if (!byUid.TryGetValue(uid.Id, out var id)) return;
            Store.SaveBody(id, ms.ToArray());
            got.Add(id);
        }, ct);
        return got;
    }

    // The reader's own connection: what the window opens is fetched at once, never queued behind the work loop's sync
    // or download. Opened after the first check (WarmReader), then kept; a dropped one is opened again.
    ImapClient? reader;
    DateTime readerUsed;
    readonly SemaphoreSlim readerLock = new(1, 1);

    /// <summary>
    /// Fetches these messages of one folder on the reader connection, unless their bodies are here already. Urgent (the
    /// message being shown) waits for the connection; otherwise (its neighbours) it is fetched only if the connection is
    /// free, else false. True when the bodies are here.
    /// </summary>
    public async Task<bool> FetchNow(string path, IReadOnlyList<(long Id, long Uid)> msgs, bool urgent)
    {
        if (Account.Password is null || cts.IsCancellationRequested) return false;
        if (urgent) await readerLock.WaitAsync(cts.Token);
        else if (!await readerLock.WaitAsync(0)) return false;
        try
        {
            msgs = [.. msgs.Where(m => !Store.HasBody(m.Id))];   // came meanwhile (the download, a neighbour's fetch)
            if (msgs.Count == 0) return true;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (reader is not { IsConnected: true, IsAuthenticated: true })
                    {
                        reader?.Dispose();
                        reader = null;
                        reader = await Connect(cts.Token, report: false);
                    }
                    else if (DateTime.UtcNow - readerUsed > Quiet) await Ping(reader, cts.Token);
                    readerUsed = DateTime.UtcNow;
                    var f = await Open(reader, path, FolderAccess.ReadOnly, cts.Token);
                    return (await FetchMany(f, msgs, cts.Token)).Count == msgs.Count;
                }
                // The server closed the connection while it waited (servers drop quiet ones): once more, on a new one.
                catch (Exception e) when (attempt == 0 && !cts.IsCancellationRequested && e is IOException or ProtocolException or ServiceNotConnectedException or OperationCanceledException)
                {
                    reader?.Dispose();
                    reader = null;
                }
            }
        }
        finally { readerLock.Release(); }
    }

    /// <summary>The reader connection opened ahead, after the first check: the first message opened doesn't wait for a login.</summary>
    async Task WarmReader()
    {
        if (!await readerLock.WaitAsync(0)) return;
        try { if (reader is null) { reader = await Connect(cts.Token, report: false); readerUsed = DateTime.UtcNow; } }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or SslHandshakeException
                                  or TimeoutException or AuthenticationException or OperationCanceledException) { }   // FetchNow tries again when it is needed
        finally { readerLock.Release(); }
    }

    /// <summary>Folders in the order their bodies are downloaded: inbox, sent, the rest, Spam and Trash last. Gmail's "All Mail" and "Starred" repeat the others (and aren't synced).</summary>
    internal static List<Store.FolderRow> DownloadOrder(IEnumerable<Store.FolderRow> folders) =>
        [.. folders.Where(f => Mailer.KeepNewest < 0 ? f.Role is not ("all" or "flagged") : f.Role == "inbox")
            .OrderBy(f => f.Role switch { "inbox" => 0, "sent" => 1, "drafts" => 2, "" => 3, "archive" => 4, "spam" => 6, "trash" => 7, _ => 5 })
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];

    internal const int BatchCount = 25;
    internal const long BatchBytes = 8 << 20;

    /// <summary>How many of these messages (their sizes, in order) go in one FETCH: up to 25 and about 8 MB; a bigger one goes alone.</summary>
    internal static int BatchSize(IReadOnlyList<long> sizes)
    {
        int n = 0;
        long bytes = 0;
        while (n < sizes.Count && n < BatchCount && (n == 0 || bytes + sizes[n] <= BatchBytes)) bytes += sizes[n++];
        return n;
    }

    /// <summary>
    /// The full local copy (on a phone only the inbox's newest, Mailer.KeepNewest): one batch of bodies that aren't here yet, from the first folder in DownloadOrder that has
    /// any, newest first. False when every message has its body. The loop runs jobs between batches; the reader never
    /// waits for it (FetchNow has its own connection).
    /// </summary>
    async Task<bool> Download(ImapClient c, CancellationToken ct)
    {
        if (DateTime.UtcNow - lastFull > TimeSpan.FromMinutes(Account.Every)) { fullDue = true; return true; }   // a long download doesn't put off the periodic check
        foreach (var row in DownloadOrder(Store.Folders(Account.Id)))
        {
            if (!onServer.Contains(row.Path)) continue;
            var want = Store.WithoutBody(row.Id, BatchCount + unfetchable.Count, Mailer.KeepNewest).Where(w => !unfetchable.Contains(w.Id)).ToList();
            if (want.Count == 0) continue;
            var batch = want.Take(BatchSize([.. want.Select(w => w.Size)])).ToList();
            // While the reader fetches a message the user is waiting for, the line is its own.
            if (readerLock.CurrentCount == 0) { await readerLock.WaitAsync(ct); readerLock.Release(); }
            if (Mailer.KeepNewest < 0)
            {
                if (bodiesTotal < 0) (bodiesTotal, bodiesHere) = Store.BodyCounts(Account.Id);
                // The bar is for a long download; the last batch (a few new messages, most days) only has the words.
                Mailer.Report(Account, T("{0:N0} of {1:N0} · downloading messages", Math.Min(bodiesHere, bodiesTotal), bodiesTotal),
                    bar: bodiesTotal - bodiesHere > BatchCount ? Fraction(bodiesHere, bodiesTotal) : null);
            }
            HashSet<long> got;
            try { got = await FetchMany(await Open(c, row.Path, FolderAccess.ReadOnly, ct), [.. batch.Select(b => (b.Id, b.Uid))], ct); }
            catch (Exception e) when (e is ImapCommandException or FolderNotFoundException) { got = []; }   // refused: tried again after the next full check
            bodiesHere += got.Count;
            foreach (var b in batch) if (!got.Contains(b.Id)) unfetchable.Add(b.Id);
            return true;
        }
        return false;
    }

    /// <summary>Where a progress bar stands, 0 to 1; -1 when the total isn't known (the bar then moves without a length).</summary>
    internal static double Fraction(long done, long total) => total > 0 ? Math.Clamp((double)done / total, 0, 1) : -1;

    /// <summary>
    /// What is said while the message lists are first read (senders and subjects; the messages themselves are downloaded
    /// after): how many of the account's messages are listed, out of what the server counted, and the folder being read.
    /// </summary>
    internal static (string Text, double Bar) ListStatus(string folder, int done, int? total) => total is { } t
        ? (T("{0:N0} of {1:N0} · message list ({2})", Math.Min(done, t), t, folder), Fraction(done, t))
        : (T("{0:N0} · message list ({1})", done, folder), -1);

    static string RoleOf(IMailFolder f, IMailFolder inbox)
    {
        if (f == inbox || f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return "inbox";
        var a = f.Attributes;
        if (a.HasFlag(FolderAttributes.Sent)) return "sent";
        if (a.HasFlag(FolderAttributes.Drafts)) return "drafts";
        if (a.HasFlag(FolderAttributes.Trash)) return "trash";
        if (a.HasFlag(FolderAttributes.Junk)) return "spam";
        if (a.HasFlag(FolderAttributes.Archive)) return "archive";
        if (a.HasFlag(FolderAttributes.All)) return "all";
        if (a.HasFlag(FolderAttributes.Flagged)) return "flagged";
        return f.Name.ToLowerInvariant() switch
        {
            "sent" or "sent items" or "sent mail" or "sent messages" or "trimise" => "sent",
            "drafts" or "draft" or "ciorne" => "drafts",
            "trash" or "deleted items" or "deleted messages" or "deleted" or "bin" or "gunoi" => "trash",
            "junk" or "spam" or "junk e-mail" or "junk email" or "bulk mail" => "spam",
            "archive" or "archives" or "arhivă" => "archive",
            _ => "",
        };
    }

    async Task SyncAll(ImapClient c, CancellationToken ct)
    {
        Mailer.Report(Account, T("Checking folders…"));
        var ns = c.PersonalNamespaces.Count > 0 ? c.PersonalNamespaces[0] : new FolderNamespace('/', "");
        delimiter = ns.DirectorySeparator.ToString();
        Store.Set("delim." + Account.Id, delimiter);
        var all = await c.GetFoldersAsync(ns, StatusItems.None, subscribedOnly: false, ct);
        var seen = new HashSet<string>();
        foreach (var f in all.Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent)))
        {
            Store.EnsureFolder(Account.Id, f.FullName, f.Name, RoleOf(f, c.Inbox));
            seen.Add(f.FullName);
        }
        if (!seen.Contains(c.Inbox.FullName)) { Store.EnsureFolder(Account.Id, c.Inbox.FullName, "Inbox", "inbox"); seen.Add(c.Inbox.FullName); }
        onServer = seen;
        await Upload(c, again: true, ct);   // before the folders are read: a draft saved offline is there when Drafts is
        // A folder the server doesn't have goes, unless it holds something the server refused: that is the only copy.
        foreach (var gone in Store.Folders(Account.Id).Where(f => !seen.Contains(f.Path) && !Store.HasPending(f.Id))) Store.DeleteFolder(gone.Id);
        Store.Touch(0);

        // Inbox first, then the folders people look at; Gmail's "All Mail" and "Starred" repeat every other folder, so they are skipped.
        var order = Store.Folders(Account.Id).Where(f => f.Role is not ("all" or "flagged") && seen.Contains(f.Path))
            .OrderBy(f => f.Role switch { "inbox" => 0, "sent" => 1, "drafts" => 2, "" => 3, "archive" => 4, _ => 5 }).ToList();
        listCounts = null;
        listed = 0;
        if (order.Any(f => !f.Synced))
        {
            // A new account, or a reading that was cut short: one STATUS per folder tells how much there is to list.
            var counts = new Dictionary<string, int>();
            listTotalKnown = true;
            foreach (var row in order)
                try
                {
                    var f = await c.GetFolderAsync(row.Path, ct);
                    await f.StatusAsync(StatusItems.Count, ct);
                    counts[row.Path] = f.Count;
                }
                catch (Exception e) when (e is ImapCommandException or FolderNotFoundException or NotSupportedException) { listTotalKnown = false; }
            // A new folder with a few messages is read in a moment: nothing to show.
            if (!listTotalKnown || counts.Values.Sum() - Store.BodyCounts(Account.Id).Total > 250) listCounts = counts;
        }
        foreach (var row in order)
        {
            await RunJobs(c, ct);
            await SyncFolder(c, row, ct);
        }
        listCounts = null;
        lastFull = DateTime.UtcNow;
        unfetchable.Clear();
        bodiesTotal = -1;
        Mailer.Report(Account, problem, problem.Length > 0);
    }

    /// <summary>
    /// Whether the server's BODYSTRUCTURE shows a file: a part marked as an attachment, or one with a file name (many senders
    /// name a PDF only in Content-Type, without Content-Disposition, and MailKit's Attachments leaves those out). Signatures
    /// and the PGP/MIME control part are not files; an encrypted body counts as none until it is opened.
    /// </summary>
    internal static bool HasFiles(IMessageSummary s)
    {
        if (s.Body is BodyPartMultipart { ContentType: var t } && (t.IsMimeType("multipart", "encrypted"))) return false;
        foreach (var p in s.BodyParts)
        {
            var mime = p.ContentType.MimeType.ToLowerInvariant();
            if (mime is "application/pgp-signature" or "application/pgp-encrypted" or "application/pkcs7-signature" or "application/x-pkcs7-signature") continue;
            if (!p.IsAttachment && !string.IsNullOrEmpty(p.ContentId)) continue;   // a picture inside the HTML, not a file
            if (p.IsAttachment || !string.IsNullOrEmpty(p.FileName) || !string.IsNullOrEmpty(p.ContentType.Name)) return true;
        }
        return s.Body is BodyPartMessage || s.BodyParts.Any(p => p.ContentType.IsMimeType("message", "rfc822"));
    }

    static MF FlagsOf(IMessageSummary s)
    {
        var f = s.Flags ?? MessageFlags.None;
        var mf = MF.None;
        if (f.HasFlag(MessageFlags.Seen)) mf |= MF.Seen;
        if (f.HasFlag(MessageFlags.Flagged)) mf |= MF.Flagged;
        if (f.HasFlag(MessageFlags.Answered)) mf |= MF.Answered;
        if (f.HasFlag(MessageFlags.Deleted)) mf |= MF.Deleted;
        if (f.HasFlag(MessageFlags.Draft)) mf |= MF.Draft;
        if (s.Keywords?.Contains("$Forwarded") == true) mf |= MF.Forwarded;
        return mf;
    }

    static readonly HashSet<string> SystemKeywords = new(StringComparer.OrdinalIgnoreCase) { "$Forwarded", "$Junk", "$NotJunk", "NonJunk", "Junk", "$MDNSent", "$Phishing", "$SubmitPending", "$Submitted" };
    static string TagsOf(IMessageSummary s) => s.Keywords is null ? "" : string.Join(' ', s.Keywords.Where(k => !SystemKeywords.Contains(k) && !k.Contains(' ')));

    async Task SyncFolder(ImapClient c, Store.FolderRow row, CancellationToken ct)
    {
        var f = await c.GetFolderAsync(row.Path, ct);
        await f.OpenAsync(FolderAccess.ReadOnly, ct);
        bool fresh = !row.Synced;
        if (row.UidValidity != 0 && row.UidValidity != f.UidValidity) { Store.ClearFolder(row.Id); fresh = true; }

        var server = f.Count == 0 ? [] : await f.SearchAsync(SearchQuery.All, ct);
        var local = Store.UidMap(row.Id);
        var serverSet = server.Select(u => (long)u.Id).ToHashSet();
        var gone = local.Where(kv => kv.Key > 0 && !serverSet.Contains(kv.Key)).Select(kv => kv.Value.Id).ToList();
        if (gone.Count > 0) { Store.DeleteMessages(gone); Store.Touch(row.Id); }

        // Messages this app moved here before the server reported their new uid: matched by Message-Id instead of added twice.
        var placeholders = Store.Query("SELECT msgid, id FROM messages WHERE folder=$1 AND uid < 0 AND id NOT IN (SELECT msg FROM uploads)", r => (r.GetString(0), r.GetInt64(1)), row.Id)
            .GroupBy(x => x.Item1).ToDictionary(g => g.Key, g => g.First().Item2);

        var fresher = server.Where(u => !local.ContainsKey(u.Id) && !Mailer.Leaving.ContainsKey((row.Id, u.Id))).OrderByDescending(u => u.Id).ToList();
        if (listCounts is not null) listCounts[row.Path] = server.Count;   // exactly, now that the folder is open
        var arrived = new List<(Msg Msg, uint Uid)>();
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size
                    | MessageSummaryItems.BodyStructure | MessageSummaryItems.References | MessageSummaryItems.PreviewText;
        for (int i = 0; i < fresher.Count; i += 250)
        {
            if (listCounts is not null)
            {
                var (text, bar) = ListStatus(row.Role == "inbox" ? T("Inbox") : f.Name, listed + server.Count - fresher.Count + i, listTotalKnown ? listCounts.Values.Sum() : null);
                Mailer.Report(Account, text, bar: bar);
            }
            else if (fresher.Count > 250) Mailer.Report(Account, $"{f.Name}: {Math.Min(i + 250, fresher.Count):N0} / {fresher.Count:N0}");
            var batch = fresher.Skip(i).Take(250).ToList();
            var sums = await f.FetchAsync(batch, new FetchRequest(items, Kinds.Headers), ct);
            var rows = new List<NewMsg>();
            foreach (var s in sums)
            {
                var env = s.Envelope;
                var from = env?.From.Mailboxes.FirstOrDefault();
                var nm = new NewMsg(s.UniqueId.Id, env?.MessageId ?? "", NewMsg.ThreadKey(env?.MessageId, env?.InReplyTo, s.References?.ToList()),
                    env?.Subject ?? "", from?.Name ?? "", from?.Address ?? "", env is null ? "" : NewMsg.Addrs(env.To), env is null ? "" : NewMsg.Addrs(env.Cc),
                    env?.Date ?? s.InternalDate ?? DateTimeOffset.Now, FlagsOf(s), s.Size ?? 0, (s.PreviewText ?? "").Trim(), HasFiles(s),
                    Kinds.Of(from?.Address ?? "", h => s.Headers?[h]));
                if (nm.MessageId.Length > 0 && placeholders.Remove(nm.MessageId, out var pid)) { Store.MoveRow(pid, row.Id, nm.Uid); continue; }
                rows.Add(nm);
            }
            var ids = Store.Insert(row.Id, rows);
            Store.Touch(row.Id); Store.Touch(0);
            bodiesTotal = -1;   // more to download: counted again
            if (!fresh && (row.Role is "inbox" or "spam" || MailTools.Notifies(row)))
                for (int k = 0; k < rows.Count; k++)
                    if (ids[k] > 0 && !rows[k].Flags.HasFlag(MF.Seen) && (row.Role != "spam" || MailTools.IsNotSpam(rows[k].FromAddr))) arrived.Add((Store.Message(ids[k])!, (uint)rows[k].Uid));
            // Let a click on a message (or any other job) in between, then carry on where we were.
            if (jobs.Reader.Count > 0) { await RunJobs(c, ct); f = await Open(c, row.Path, FolderAccess.ReadOnly, ct); }
        }

        listed += server.Count;

        // Flag changes made elsewhere (read on the phone, starred on the web).
        IList<IMessageSummary> changed;
        var flagReq = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;
        changed = [];
        bool asked = false;
        // An empty folder has no 1:*: SmarterMail answers that with BAD. Some servers also refuse CHANGEDSINCE itself; then the plain way below.
        if (!fresh && row.ModSeq > 0 && f.Supports(FolderFeature.ModSequences) && (f.Count == 0 || f.HighestModSeq == (ulong)row.ModSeq)) asked = true;
        else if (!fresh && row.ModSeq > 0 && f.Supports(FolderFeature.ModSequences))
            try { changed = await f.FetchAsync(0, -1, new FetchRequest(flagReq) { ChangedSince = (ulong)row.ModSeq }, ct); asked = true; }
            catch (ImapCommandException e) when (e.Response == ImapCommandResponse.Bad) { }
        if (!asked)
        {
            var recent = server.OrderByDescending(u => u.Id).Take(1000).Where(u => local.ContainsKey(u.Id)).ToList();
            changed = recent.Count == 0 ? [] : await f.FetchAsync(recent, new FetchRequest(flagReq), ct);
        }
        var updates = new List<(long, MF)>();
        foreach (var s in changed)
            if (local.TryGetValue(s.UniqueId.Id, out var l) && l.Flags != FlagsOf(s)) updates.Add((l.Id, FlagsOf(s)));
        if (updates.Count > 0) { Store.SetFlags(updates); Store.Touch(row.Id); Store.Touch(0); }

        Store.SetFolderState(row.Id, f.UidValidity, (long)f.HighestModSeq, true);

        // Inbox mail cached before it was sorted into people / newsletters / notifications: a few headers each, newest first.
        if (row.Role == "inbox")
        {
            var unsorted = Store.Query("SELECT uid, id, from_addr FROM messages WHERE folder=$1 AND category=-1 AND uid>0 ORDER BY date DESC LIMIT 2000",
                r => (Uid: r.GetInt64(0), Id: r.GetInt64(1), From: r.GetString(2)), row.Id);
            for (int i = 0; i < unsorted.Count; i += 500)
            {
                var part = unsorted.Skip(i).Take(500).ToList();
                var byUid = part.ToDictionary(x => (uint)x.Uid);
                var heads = await f.FetchAsync(part.Select(x => new UniqueId((uint)x.Uid)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId, Kinds.Headers), ct);
                Store.SetCategories(heads.Where(h => byUid.ContainsKey(h.UniqueId.Id))
                    .Select(h => (byUid[h.UniqueId.Id].Id, Kinds.Of(byUid[h.UniqueId.Id].From, n => h.Headers?[n]))).ToList());
                if (jobs.Reader.Count > 0) { await RunJobs(c, ct); f = await Open(c, row.Path, FolderAccess.ReadOnly, ct); }
            }
            if (unsorted.Count > 0) Store.Touch(row.Id);
        }

        if (arrived.Count > 0)
        {
            var notify = new List<Msg>();
            foreach (var (msg, uid) in arrived)
            {
                var raw = await Fetch(c, row.Path, msg.Id, uid, ct);
                // Filters run on the inbox only (and on what comes back from Spam); mail the server filed elsewhere is just announced where it is.
                bool stayed = row.Role switch { "inbox" => Mailer.Process(Account, msg, Html.Parse(raw)), "spam" => await Mailer.Rescue(Account, msg, Html.Parse(raw)), _ => true };
                if (Store.Message(msg.Id) is { } now && (stayed || now.Folder != msg.Folder) && MailTools.Announces(now)) notify.Add(now);   // where a filter moved it, too
            }
            Mailer.Announce(Account, notify);
        }
    }

    /// <summary>A second connection waits on the inbox (IMAP IDLE): new mail shows up within seconds instead of at the next check.</summary>
    async Task Idle(CancellationToken ct)
    {
        int failed = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var c = await Connect(ct, report: false);
                await c.Inbox.OpenAsync(FolderAccess.ReadOnly, ct);
                if (failed > 0) Kick(full: false, c.Inbox.FullName);   // what came while nothing listened
                failed = 0;
                while (!ct.IsCancellationRequested)
                {
                    using var done = new CancellationTokenSource(TimeSpan.FromMinutes(9));   // servers drop IDLE after ~30 min; restart it well before
                    void Changed(object? s, EventArgs e) { Kick(full: false, c.Inbox.FullName); done.Cancel(); }
                    c.Inbox.CountChanged += Changed;
                    c.Inbox.MessageFlagsChanged += Changed;
                    try { await c.IdleAsync(done.Token, ct); }
                    finally { c.Inbox.CountChanged -= Changed; c.Inbox.MessageFlagsChanged -= Changed; }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ProtocolException or CommandException or AuthenticationException or OperationCanceledException or ServiceNotConnectedException)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(failed++ == 0 ? 2 : 30), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    async Task PopOnce(CancellationToken ct)
    {
        Mailer.Report(Account, T("Checking mail…"));
        using var p = new Pop3Client { Timeout = 60_000, CheckCertificateRevocation = !OperatingSystem.IsAndroid() };
        await p.ConnectAsync(Account.InHost, Account.InPort, Mailer.Options(Account.InSec), ct);
        await Mailer.SignIn(p, Account, Account.User, ct);
        var inbox = Store.FolderByRole(Account.Id, "inbox")!;
        var seen = Store.PopSeen(Account.Id);
        bool firstTime = seen.Count == 0;   // the mailbox as it was when the account was added isn't "new mail" for the other apps
        var uidls = p.Capabilities.Contains(Pop3Capability.UIDL) ? await p.GetMessageUidsAsync(ct) : null;
        var notify = new List<Msg>();
        for (int i = p.Count - 1; i >= 0; i--)
        {
            var uidl = uidls?[i];
            if (uidl is not null && seen.Contains(uidl)) continue;
            var mime = await p.GetMessageAsync(i, ct);
            var raw = Html.Bytes(mime);
            var id = Store.Insert(inbox.Id, [NewMsg.From(mime, Store.NextLocalUid(inbox.Id), MF.None, raw.Length)], [raw])[0];
            if (uidl is not null) Store.AddPopSeen(Account.Id, uidl);
            if (!Account.LeaveOnServer || uidl is null) await p.DeleteMessageAsync(i, ct);   // without UIDL the only way not to download it twice
            Store.Touch(inbox.Id); Store.Touch(0);
            if (id > 0 && Store.Message(id) is { } msg && (Mailer.Process(Account, msg, mime, feed: !firstTime) || Store.Message(id)?.Folder != msg.Folder)
                && Store.Message(id) is { } now && MailTools.Announces(now)) notify.Add(now);
        }
        await p.DisconnectAsync(true, ct);
        Mailer.Announce(Account, notify);
        Mailer.Report(Account, "");
    }
}

/// <summary>Finds the servers for an address, like Thunderbird's account setup: well-known providers, then Mozilla's ISP database, then a guess.</summary>
public static class Autoconfig
{
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public static async Task<Account> Find(string email, CancellationToken ct)
    {
        var domain = email[(email.IndexOf('@') + 1)..].Trim().ToLowerInvariant();
        var a = new Account { Email = email, User = email, Kind = "imap" };
        foreach (var url in new[] { $"https://autoconfig.thunderbird.net/v1.1/{Uri.EscapeDataString(domain)}", $"https://autoconfig.{domain}/mail/config-v1.1.xml?emailaddress={Uri.EscapeDataString(email)}" })
        {
            try
            {
                var xml = XDocument.Parse(await http.GetStringAsync(url, ct));
                var inc = xml.Descendants("incomingServer").FirstOrDefault(x => (string?)x.Attribute("type") == "imap")
                          ?? xml.Descendants("incomingServer").FirstOrDefault(x => (string?)x.Attribute("type") == "pop3");
                var outg = xml.Descendants("outgoingServer").FirstOrDefault(x => (string?)x.Attribute("type") == "smtp");
                if (inc is null || outg is null) continue;
                a.Kind = (string)inc.Attribute("type")!;
                (a.InHost, a.InPort, a.InSec, a.User) = Server(inc, email);
                (a.OutHost, a.OutPort, a.OutSec, a.OutUser) = Server(outg, email);
                if (a.OutUser == a.User) a.OutUser = "";
                // An answer from the internet never sets up a connection that sends the password unencrypted: the next source, or the usual guess.
                if (a.InSec == Sec.None || a.OutSec == Sec.None) continue;
                return a;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { }   // not listed there: try the next source
        }
        a.InHost = "imap." + domain; a.InPort = 993; a.InSec = Sec.Ssl;
        a.OutHost = "smtp." + domain; a.OutPort = 465; a.OutSec = Sec.Ssl;
        return a;
    }

    static (string, int, Sec, string) Server(XElement x, string email)
    {
        var sec = ((string?)x.Element("socketType"))?.ToUpperInvariant() switch { "SSL" => Sec.Ssl, "STARTTLS" => Sec.StartTls, _ => Sec.None };
        var user = ((string?)x.Element("username") ?? "%EMAILADDRESS%")
            .Replace("%EMAILADDRESS%", email).Replace("%EMAILLOCALPART%", email[..email.IndexOf('@')]).Replace("%EMAILDOMAIN%", email[(email.IndexOf('@') + 1)..]);
        return ((string?)x.Element("hostname") ?? "", (int?)x.Element("port") ?? 0, sec, user);
    }
}
