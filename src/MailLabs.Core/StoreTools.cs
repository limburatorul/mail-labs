using System.IO;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace MailLabs;

/// <summary>The cache's part for the mail tools (Tools.cs): held, muted, notes, reminders, and the attachments index.</summary>
public static partial class Store
{
    static partial void InitTools(SqliteConnection c) => Exec(c, """
        CREATE TABLE IF NOT EXISTS held(id INTEGER PRIMARY KEY, addr TEXT NOT NULL COLLATE NOCASE);
        CREATE TABLE IF NOT EXISTS muted(thread TEXT PRIMARY KEY) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS notes(msgid TEXT PRIMARY KEY, text TEXT NOT NULL, updated INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS reminders(msgid TEXT PRIMARY KEY, at INTEGER NOT NULL, fired INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS attachments(msg INTEGER NOT NULL, part INTEGER NOT NULL, name TEXT NOT NULL, mime TEXT NOT NULL,
            size INTEGER NOT NULL, cid TEXT NOT NULL, inline INTEGER NOT NULL, kind INTEGER NOT NULL, PRIMARY KEY(msg, part)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS messages_from ON messages(from_addr COLLATE NOCASE);
        CREATE TABLE IF NOT EXISTS verified(id INTEGER PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS verdicts(msgid TEXT PRIMARY KEY, verdict INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS trash_since(folder INTEGER NOT NULL, key TEXT NOT NULL, since INTEGER NOT NULL, PRIMARY KEY(folder, key)) WITHOUT ROWID;
        """);

    /// <summary>What was already decided about a message: 1 the user said Spam, 0 Not spam, -1 it was taken back out of Spam on its own; null nothing yet.</summary>
    public static int? Verdict(Msg m) => Scalar("SELECT verdict FROM verdicts WHERE msgid=$1", MessageNotes.Key(m)) is long v ? (int)v : null;
    public static void SetVerdict(Msg m, int verdict) => Run("INSERT OR REPLACE INTO verdicts(msgid, verdict) VALUES($1,$2)", MessageNotes.Key(m), verdict);

    /// <summary>
    /// Trash's messages that have been there longer than <paramref name="age"/>, counted from the first time this was
    /// asked with them in it (by Message-ID, which survives the move's new uid). Those gone from Trash are forgotten.
    /// </summary>
    public static List<Msg> AgedInTrash(long folder, TimeSpan age)
    {
        static string Key(Msg m) => m.MessageId.Length > 0 ? m.MessageId : "id:" + m.Id;
        var all = List([folder], "", Quick.None);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var known = Query("SELECT key, since FROM trash_since WHERE folder=$1", r => (Key: r.GetString(0), Since: r.GetInt64(1)), folder).ToDictionary(x => x.Key, x => x.Since);
        var here = all.Select(Key).ToHashSet();
        foreach (var k in here.Where(k => !known.ContainsKey(k))) Run("INSERT OR IGNORE INTO trash_since(folder, key, since) VALUES($1,$2,$3)", folder, k, now);
        foreach (var k in known.Keys.Where(k => !here.Contains(k))) Run("DELETE FROM trash_since WHERE folder=$1 AND key=$2", folder, k);
        var before = now - (long)age.TotalSeconds;
        return [.. all.Where(m => known.TryGetValue(Key(m), out var since) && since < before)];
    }

    /// <summary>
    /// A row id SQLite hands out again (the newest message was deleted) must not inherit the old message's held mark or
    /// attachments; and a body arriving is indexed (<paramref name="m"/>: the body, parsed before the transaction began;
    /// null when there is none, or it isn't MIME). Called inside Insert's and SaveBody's transaction.
    /// </summary>
    static void ToolsOnBody(SqliteConnection c, long id, MimeMessage? m, bool fresh)
    {
        if (fresh) Exec(c, "DELETE FROM held WHERE id=$1", id);
        Exec(c, "DELETE FROM attachments WHERE msg=$1", id);
        Exec(c, "DELETE FROM verified WHERE id=$1", id);
        if (m is null) return;
        if (Safety.DmarcPassed(m.Headers)) Exec(c, "INSERT OR IGNORE INTO verified(id) VALUES($1)", id);
        foreach (var a in AttachmentIndex.PartsOf(m))
            Exec(c, "INSERT OR REPLACE INTO attachments(msg, part, name, mime, size, cid, inline, kind) VALUES($1,$2,$3,$4,$5,$6,$7,$8)",
                id, a.Part, a.Name, a.Mime, a.Size, a.Cid, a.Inline ? 1 : 0, (int)a.Kind);
    }

    /// <summary>Bodies cached before the attachments index existed, indexed once (after SortStoredBodies, at start).</summary>
    public static void IndexStoredAttachments()
    {
        IndexAttachments();
        MarkStoredVerified();
    }

    static void IndexAttachments()
    {
        if (Get("attachments.backfill") == "done") return;
        long last = long.TryParse(Get("attachments.backfill"), out var l) ? l : 0;
        while (true)
        {
            using var c = Open();
            var rows = Query(c, "SELECT id, raw FROM bodies WHERE id > $1 ORDER BY id LIMIT 200", r => (Id: r.GetInt64(0), Raw: (byte[])r.GetValue(1)), last);
            if (rows.Count == 0) break;
            Exec(c, "BEGIN IMMEDIATE");
            foreach (var (id, raw) in rows) ToolsOnBody(c, id, Html.TryParse(raw), fresh: false);
            last = rows[^1].Id;
            Exec(c, "INSERT OR REPLACE INTO kv(key, value) VALUES('attachments.backfill', $1)", last.ToString());
            Exec(c, "COMMIT");
        }
        Set("attachments.backfill", "done");
    }

    /// <summary>Bodies cached before the sender check was kept (Safety.DmarcPassed), read once: their headers only.</summary>
    static void MarkStoredVerified()
    {
        if (Get("verified.backfill") == "done") return;
        long last = long.TryParse(Get("verified.backfill"), out var l) ? l : 0;
        while (true)
        {
            using var c = Open();
            var rows = Query(c, "SELECT id, raw FROM bodies WHERE id > $1 ORDER BY id LIMIT 500", r => (Id: r.GetInt64(0), Raw: (byte[])r.GetValue(1)), last);
            if (rows.Count == 0) break;
            Exec(c, "BEGIN IMMEDIATE");
            foreach (var (id, raw) in rows)
            {
                HeaderList? h;
                try { h = HeaderList.Load(new MemoryStream(raw)); }
                catch (FormatException) { h = null; }   // not MIME: no logo
                if (h is not null && Safety.DmarcPassed(h)) Exec(c, "INSERT OR IGNORE INTO verified(id) VALUES($1)", id);
            }
            last = rows[^1].Id;
            Exec(c, "INSERT OR REPLACE INTO kv(key, value) VALUES('verified.backfill', $1)", last.ToString());
            Exec(c, "COMMIT");
        }
        Set("verified.backfill", "done");
    }

    /// <summary>Held mail leaves the lists while the Screener is on (the Screener view shows it); off, it is ordinary mail again.</summary>
    static string HideHeld(string idColumn) => Mailer.S.ScreenerOn ? $" AND {idColumn} NOT IN (SELECT id FROM held)" : "";

    /// <summary>List rows learn whether they have a note, are in a muted conversation, their reminder and their colour.</summary>
    static List<Msg> Marked(List<Msg> list)
    {
        if (list.Count == 0) return list;
        HashSet<string> notes, muted;
        HashSet<long> verified = [];
        Dictionary<string, long> reminders;
        using (var c = Open())
        {
            notes = [.. Query(c, "SELECT msgid FROM notes", r => r.GetString(0))];
            muted = [.. Query(c, "SELECT thread FROM muted", r => r.GetString(0))];
            reminders = Query(c, "SELECT msgid, at FROM reminders", r => (r.GetString(0), r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);
            if (Mailer.S.Logos)   // only the logos need it; a table of numbers, read whole (a list can be every message)
                verified = [.. Query(c, "SELECT id FROM verified", r => r.GetInt64(0))];
        }
        var colors = Mailer.S.ColorRules.Where(r => r.Enabled && r.Conds.Count > 0).ToArray();
        foreach (var m in list)
        {
            m.HasNote = notes.Count > 0 && notes.Contains(MessageNotes.Key(m));
            m.Muted = muted.Count > 0 && muted.Contains(Mute.Key(m));
            m.RemindAt = reminders.Count > 0 && reminders.TryGetValue(MessageNotes.Key(m), out var at) ? new DateTime(at) : null;
            if (!m.Wordless) m.Color = ColorRule.Of(colors, m) ?? ColorRule.AccountColor(m);   // a wordless row finds its colour with its words
            m.Verified = verified.Contains(m.Id);
        }
        return list;
    }

    /// <summary>Messages (with their folder as f) matching a condition, newest first, marked like Store.List's.</summary>
    internal static List<Msg> MessagesWhere(string where, int limit, params object?[] args) =>
        Marked(Query($"SELECT {MsgColsM} FROM messages m JOIN folders f ON f.id=m.folder WHERE {where} ORDER BY m.date DESC LIMIT {limit}", ReadMsg, args));
}
