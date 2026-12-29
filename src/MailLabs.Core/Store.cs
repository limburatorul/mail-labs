using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A message as it is written into the cache, from the server's summary or from a whole MIME message.</summary>
public sealed record NewMsg(long Uid, string MessageId, string Thread, string Subject, string FromName, string FromAddr,
    string To, string Cc, DateTimeOffset Date, MF Flags, long Size, string Preview, bool Attach, int Category = Kinds.Unknown)
{
    public static NewMsg From(MimeMessage m, long uid, MF flags, long size)
    {
        var from = m.From.Mailboxes.FirstOrDefault();
        return new(uid, m.MessageId ?? "", ThreadKey(m.MessageId, m.InReplyTo, m.References), m.Subject ?? "",
            from?.Name ?? "", from?.Address ?? "", Addrs(m.To), Addrs(m.Cc), m.Date, flags, size,
            Html.Preview(m), AttachmentIndex.HasFiles(m), Kinds.Of(from?.Address ?? "", h => m.Headers[h]));
    }

    public static string Addrs(InternetAddressList l) => string.Join(", ", l.Mailboxes.Select(a => a.Name is { Length: > 0 } n ? $"{n} <{a.Address}>" : a.Address));

    /// <summary>The first message of a conversation: the oldest reference, else what it answers, else itself.</summary>
    public static string ThreadKey(string? id, string? inReplyTo, IList<string>? refs) =>
        (refs is { Count: > 0 } ? refs[0] : inReplyTo is { Length: > 0 } ? inReplyTo : id) ?? "";
}

/// <summary>What kind of mail a message is, from its headers: from a person, a newsletter (a mailing list), or a notification.</summary>
public static class Kinds
{
    public const int Unknown = -1, People = 0, Newsletters = 1, Notifications = 2;
    public static readonly string[] Headers = ["List-Id", "List-Unsubscribe", "Precedence", "Auto-Submitted"];

    static readonly HashSet<string> Robots = new(StringComparer.OrdinalIgnoreCase)
    {
        "noreply", "no-reply", "no_reply", "donotreply", "do-not-reply", "do_not_reply", "notifications", "notification", "notify",
        "alerts", "alert", "mailer-daemon", "postmaster", "bounce", "bounces", "automated", "system",
    };

    // ponytail: header rules only; a learned classifier would also catch marketing sent from a person's address.
    public static int Of(string fromAddr, Func<string, string?> header)
    {
        var local = fromAddr.Contains('@') ? fromAddr[..fromAddr.IndexOf('@')] : fromAddr;
        bool auto = header("Auto-Submitted") is { Length: > 0 } a && !a.Trim().Equals("no", StringComparison.OrdinalIgnoreCase);
        if (auto || Robots.Contains(local)) return Notifications;
        bool list = !string.IsNullOrWhiteSpace(header("List-Unsubscribe")) || !string.IsNullOrWhiteSpace(header("List-Id"))
                    || header("Precedence")?.Trim().ToLowerInvariant() is "bulk" or "list" or "junk";
        return list ? Newsletters : People;
    }
}

/// <summary>A message waiting to go out: during the seconds Undo is offered, or until the time it was scheduled for.</summary>
public sealed record Outgoing(long Id, string Account, byte[] Raw, DateTime SendAt, long Original, MF OriginalFlag, string Error);

public sealed class TaskItem : Notify
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public DateTime? Due { get; set; }
    bool done;
    public bool Done { get => done; set { done = value; RaiseAll(); } }
    public string Notes { get; set; } = "";
    /// <summary>The task list it is in: "local" (this computer) or a CalDAV collection's id; the rest as for <see cref="CalEvent"/>.</summary>
    public string List { get; set; } = "local";
    public string Uid { get; set; } = Guid.NewGuid().ToString();
    public string Href { get; set; } = "";
    public string ETag { get; set; } = "";
    public string Raw { get; set; } = "";
    /// <summary>iCalendar PRIORITY: 0 none, 1–4 high, 5 medium, 6–9 low.</summary>
    public int Priority { get; set; }
    /// <summary>RRULE: done, a repeating task comes back with its next due date (<see cref="Advance"/>).</summary>
    public string Rule { get; set; } = "";
    /// <summary>The Message-ID of the mail it was made from; "" for none.</summary>
    public string MsgId { get; set; } = "";
    public string PriorityText => Priority switch { 0 => "", < 5 => "!! ", 5 => "! ", _ => "" };
    public bool High => Priority is > 0 and < 5;

    /// <summary>The priorities offered: none, high, medium, low (iCalendar 0, 1, 5, 9).</summary>
    public static List<(int Value, string Text)> Priorities => [(0, T("None")), (1, T("High")), (5, T("Medium")), (9, T("Low"))];
    /// <summary>The repeats offered (RRULE), with the task's own when it is another one ("Custom", kept as it is).</summary>
    public static List<(string Rule, string Text)> Repeats(string current)
    {
        List<(string, string)> list = [("", T("Never")), ("FREQ=DAILY", T("Every day")), ("FREQ=WEEKLY", T("Every week")), ("FREQ=MONTHLY", T("Every month")), ("FREQ=YEARLY", T("Every year"))];
        if (!list.Any(x => x.Item1 == current)) list.Add((current, T("Custom")));
        return list;
    }
    public int PriorityChoice => Priority switch { 0 => 0, < 5 => 1, 5 => 5, _ => 9 };

    /// <summary>A repeating task ticked done gets its next due date and stays to do: true when it did.</summary>
    public bool Advance()
    {
        if (!done || Due is not { } d || RRule.Parse(Rule) is not { } r) return false;
        int n = Math.Max(1, r.Interval);
        var next = r.Freq switch
        {
            "DAILY" => d.AddDays(n), "WEEKLY" => d.AddDays(7 * n), "MONTHLY" => d.AddMonths(n), "YEARLY" => d.AddYears(n), _ => (DateTime?)null,
        };
        if (next is null) return false;
        Due = next; Done = false;
        return true;
    }

    public string DueText => Due is { } d ? (d.Date == DateTime.Today ? T("Today, {0}", d.ToString("t")) : DayAndTime(d)) : "";
    public bool Overdue => !done && Due is { } d && d < DateTime.Now;
}

/// <summary>
/// The local cache: every folder and message, with its body (downloaded in the background), full-text search, contacts,
/// calendar, spam training. SQLite in WAL mode, so the sync threads write while the window reads without waiting.
/// </summary>
public static partial class Store
{
    public static readonly string DbPath = Path.Combine(Settings.Folder, "mail.db");
    static string cs = "", file = DbPath;

    /// <summary>Something changed in these folders (0 = folder list or counts): the window refreshes what it shows.</summary>
    public static event Action<long>? Changed;
    public static void Touch(long folder) => Changed?.Invoke(folder);

    /// <summary>A consistent copy of the whole database in <paramref name="path"/>, taken while it stays in use.</summary>
    public static void CopyTo(string path)
    {
        using var c = Open();
        Exec(c, "VACUUM INTO $1", path);
    }

    public static void Init(string? path = null)
    {
        path ??= DbPath;
        file = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        cs = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 30, Pooling = true }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS folders(id INTEGER PRIMARY KEY, account TEXT NOT NULL, path TEXT NOT NULL, name TEXT NOT NULL,
                role TEXT NOT NULL DEFAULT '', uidvalidity INTEGER NOT NULL DEFAULT 0, modseq INTEGER NOT NULL DEFAULT 0,
                synced INTEGER NOT NULL DEFAULT 0, UNIQUE(account, path));
            CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY, folder INTEGER NOT NULL, uid INTEGER NOT NULL,
                msgid TEXT NOT NULL, thread TEXT NOT NULL, subject TEXT NOT NULL, from_name TEXT NOT NULL, from_addr TEXT NOT NULL,
                to_addr TEXT NOT NULL, cc TEXT NOT NULL, date INTEGER NOT NULL, flags INTEGER NOT NULL, size INTEGER NOT NULL,
                preview TEXT NOT NULL, attach INTEGER NOT NULL, tags TEXT NOT NULL DEFAULT '');
            CREATE UNIQUE INDEX IF NOT EXISTS messages_uid ON messages(folder, uid);
            CREATE INDEX IF NOT EXISTS messages_date ON messages(folder, date DESC);
            CREATE INDEX IF NOT EXISTS messages_thread ON messages(thread);
            CREATE INDEX IF NOT EXISTS messages_msgid ON messages(msgid);
            CREATE INDEX IF NOT EXISTS messages_unread ON messages(folder) WHERE (flags & 1)=0;
            CREATE TABLE IF NOT EXISTS bodies(id INTEGER PRIMARY KEY, raw BLOB NOT NULL);
            CREATE VIRTUAL TABLE IF NOT EXISTS fts USING fts5(subject, sender, recipients, body, tokenize='unicode61 remove_diacritics 2');
            CREATE TABLE IF NOT EXISTS contacts(id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL COLLATE NOCASE UNIQUE,
                phone TEXT NOT NULL DEFAULT '', notes TEXT NOT NULL DEFAULT '', uses INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS events(id INTEGER PRIMARY KEY, uid TEXT NOT NULL UNIQUE, title TEXT NOT NULL, start INTEGER NOT NULL,
                end INTEGER NOT NULL, allday INTEGER NOT NULL, location TEXT NOT NULL, notes TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS events_start ON events(start);
            CREATE TABLE IF NOT EXISTS bayes(token TEXT PRIMARY KEY, good INTEGER NOT NULL, bad INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS kv(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS pop_seen(account TEXT NOT NULL, uidl TEXT NOT NULL, PRIMARY KEY(account, uidl)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS outbox(id INTEGER PRIMARY KEY, account TEXT NOT NULL, raw BLOB NOT NULL, send_at INTEGER NOT NULL,
                orig INTEGER NOT NULL DEFAULT 0, orig_flag INTEGER NOT NULL DEFAULT 0, error TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS snooze(id INTEGER PRIMARY KEY, until INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS watch(msgid TEXT PRIMARY KEY, account TEXT NOT NULL, subject TEXT NOT NULL, recipients TEXT NOT NULL,
                due INTEGER NOT NULL, notified INTEGER NOT NULL DEFAULT 0) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS tasks(id INTEGER PRIMARY KEY, title TEXT NOT NULL, due INTEGER, done INTEGER NOT NULL DEFAULT 0,
                notes TEXT NOT NULL DEFAULT '', created INTEGER NOT NULL);
            """);
        // Columns added after the first release: older caches get them here.
        var cols = Query(c, "SELECT name FROM pragma_table_info('messages')", r => r.GetString(0));
        if (!cols.Contains("category")) Exec(c, "ALTER TABLE messages ADD COLUMN category INTEGER NOT NULL DEFAULT -1");
        // Pins are this computer's: IMAP has no flag for them.
        if (!cols.Contains("pinned")) Exec(c, "ALTER TABLE messages ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0");
        // Each feature's own tables, in its own file (StorePgp.cs, StoreDav.cs, StoreTools.cs, StoreUploads.cs).
        InitUploads(c);
        InitPgp(c);
        InitDav(c);
        InitTools(c);
    }

    static partial void InitPgp(SqliteConnection c);
    static partial void InitDav(SqliteConnection c);
    static partial void InitTools(SqliteConnection c);
    static partial void InitUploads(SqliteConnection c);

    public static SqliteConnection Open()
    {
        var c = new SqliteConnection(cs);
        c.Open();
        // A connection handed back to the pool by a write that threw may still be inside its BEGIN: end it.
        if (SQLitePCL.raw.sqlite3_get_autocommit(c.Handle) == 0) Exec(c, "ROLLBACK");
        // A write that meets another (the background download saving bodies) waits inside SQLite, a few milliseconds at a
        // time, instead of Microsoft.Data.Sqlite's 150 ms retry: the window's own writes (marking read) don't stall it.
        Exec(c, "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=30000;");
        return c;
    }

    /// <summary>
    /// At exit, once nothing else uses the cache: the write-ahead log goes into mail.db and its files go away, so the
    /// data folder can be copied as plain files (a backup).
    /// </summary>
    public static void Close()
    {
        if (cs.Length == 0) return;
        try { using var c = Open(); Exec(c, "PRAGMA wal_checkpoint(TRUNCATE);"); }
        catch (SqliteException) { }   // a sync thread still writing: closing the last connection below checkpoints too
        SqliteConnection.ClearAllPools();
    }

    public static int Exec(SqliteConnection c, string sql, params object?[] args)
    {
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    static SqliteCommand Cmd(SqliteConnection c, string sql, object?[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        return cmd;
    }

    public static List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var c = Open();
        return Query(c, sql, map, args);
    }

    public static List<T> Query<T>(SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var cmd = Cmd(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static object? Scalar(string sql, params object?[] args)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteScalar();
    }

    public static void Run(string sql, params object?[] args)
    {
        using var c = Open();
        Exec(c, sql, args);
    }

    // ---------- folders ----------

    public sealed record FolderRow(long Id, string Account, string Path, string Name, string Role, long UidValidity, long ModSeq, bool Synced)
    {
        /// <summary>Its name as the sidebar shows it. Local folders keep their English names in the database: shown in the user's language.</summary>
        public string Title
        {
            get
            {
                var english = Role switch { "sent" => /*T*/ "Sent", "drafts" => /*T*/ "Drafts", "trash" => /*T*/ "Trash", "spam" => /*T*/ "Spam", "archive" => /*T*/ "Archive", _ => null };
                return Role == "inbox" ? T("Inbox") : Name == english ? T(Name) : Name;
            }
        }

        /// <summary>Its name where the sidebar isn't there to show what it is in: "Archive › 2026", without the INBOX some servers keep everything under.</summary>
        public string Place
        {
            get
            {
                if (Role.Length > 0) return Title;
                var parts = Path.Split(Get("delim." + Account) is { Length: > 0 } d ? d : "/");
                return string.Join(" › ", parts.Length > 1 && parts[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? parts[1..] : parts);
            }
        }
    }

    static FolderRow ReadFolder(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7) != 0);
    const string FolderCols = "id, account, path, name, role, uidvalidity, modseq, synced";

    public static List<FolderRow> Folders(string? account = null) => account is null
        ? Query($"SELECT {FolderCols} FROM folders", ReadFolder)
        : Query($"SELECT {FolderCols} FROM folders WHERE account=$1", ReadFolder, account);

    public static FolderRow? Folder(long id) => Query($"SELECT {FolderCols} FROM folders WHERE id=$1", ReadFolder, id).FirstOrDefault();

    public static FolderRow? FolderByRole(string account, string role) =>
        Query($"SELECT {FolderCols} FROM folders WHERE account=$1 AND role=$2 ORDER BY length(path)", ReadFolder, account, role).FirstOrDefault();

    public static FolderRow? FolderByPath(string account, string path) =>
        Query($"SELECT {FolderCols} FROM folders WHERE account=$1 AND path=$2", ReadFolder, account, path).FirstOrDefault();

    public static long EnsureFolder(string account, string path, string name, string role)
    {
        using var c = Open();
        Exec(c, "INSERT INTO folders(account, path, name, role) VALUES($1,$2,$3,$4) ON CONFLICT(account, path) DO UPDATE SET name=$3, role=$4", account, path, name, role);
        return Query(c, "SELECT id FROM folders WHERE account=$1 AND path=$2", r => r.GetInt64(0), account, path)[0];
    }

    public static void SetFolderState(long id, long uidValidity, long modSeq, bool synced) =>
        Run("UPDATE folders SET uidvalidity=$2, modseq=$3, synced=$4 WHERE id=$1", id, uidValidity, modSeq, synced ? 1 : 0);

    /// <summary>A folder and the folders inside it take a new path; their mail stays with them.</summary>
    public static void RenameFolder(string account, string from, string to, string name, string delim) =>
        Run("UPDATE folders SET name = CASE WHEN path=$2 THEN $4 ELSE name END, path = $3 || substr(path, length($2) + 1) " +
            "WHERE account=$1 AND (path=$2 OR substr(path, 1, length($2) + length($5)) = $2 || $5)", account, from, to, name, delim);

    public static void DeleteFolder(long id)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "DELETE FROM uploads WHERE msg IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM fts WHERE rowid IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM bodies WHERE id IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM messages WHERE folder=$1", id);
        Exec(c, "DELETE FROM folders WHERE id=$1", id);
        Exec(c, "COMMIT");
    }

    /// <summary>The server's copy of the folder starts over (its uids changed). What waits to be uploaded isn't the server's: it stays.</summary>
    public static void ClearFolder(long id)
    {
        using var c = Open();
        const string its = "(SELECT id FROM messages WHERE folder=$1 AND id NOT IN (SELECT msg FROM uploads))";
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "DELETE FROM fts WHERE rowid IN " + its, id);
        Exec(c, "DELETE FROM bodies WHERE id IN " + its, id);
        Exec(c, "DELETE FROM messages WHERE id IN " + its, id);
        Exec(c, "COMMIT");
    }

    public static void DeleteAccount(string account)
    {
        foreach (var f in Folders(account)) DeleteFolder(f.Id);
        Run("DELETE FROM pop_seen WHERE account=$1", account);
    }

    public static Dictionary<long, int> UnreadCounts() =>
        Query("SELECT folder, count(*) FROM messages WHERE (flags & 1)=0 AND id NOT IN (SELECT id FROM snooze)" + HideHeld("id") + " GROUP BY folder", r => (r.GetInt64(0), r.GetInt32(1)))
            .ToDictionary(x => x.Item1, x => x.Item2);

    // ---------- messages ----------

    const string MsgCols = "id, folder, uid, msgid, thread, subject, from_name, from_addr, to_addr, cc, date, flags, size, preview, attach, tags, category, pinned";
    const string MsgColsM = "m.id, m.folder, m.uid, m.msgid, m.thread, m.subject, m.from_name, m.from_addr, m.to_addr, m.cc, m.date, m.flags, m.size, m.preview, m.attach, m.tags, m.category, m.pinned";

    static Msg ReadMsg(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Folder = r.GetInt64(1), Uid = r.GetInt64(2), MessageId = r.GetString(3), Thread = r.GetString(4),
        Subject = r.GetString(5), FromName = r.GetString(6), FromAddr = r.GetString(7), To = r.GetString(8), Cc = r.GetString(9),
        Date = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)), Flags = (MF)r.GetInt32(11), Size = r.GetInt64(12),
        Preview = r.GetString(13), HasAttachments = r.GetInt64(14) != 0, Tags = r.GetString(15), Category = r.GetInt32(16), Pinned = r.GetInt64(17) != 0,
    };

    /// <summary>A list row without its words (Msg.Wordless): under half the time and a third of the memory of whole rows (50,000: 107 ms and 18 MB for 251 ms and 53 MB).</summary>
    const string RowColsM = "m.id, m.folder, m.uid, m.msgid, m.thread, m.date, m.flags, m.size, m.attach, m.tags, m.category, m.pinned";

    static Msg ReadRow(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Folder = r.GetInt64(1), Uid = r.GetInt64(2), MessageId = r.GetString(3), Thread = r.GetString(4),
        Date = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(5)), Flags = (MF)r.GetInt32(6), Size = r.GetInt64(7),
        HasAttachments = r.GetInt64(8) != 0, Tags = r.GetString(9), Category = r.GetInt32(10), Pinned = r.GetInt64(11) != 0, Wordless = true,
    };

    /// <summary>Writes new messages in one transaction; returns their ids in the same order (0 where the uid was already there).</summary>
    public static List<long> Insert(long folder, IReadOnlyList<NewMsg> msgs, IReadOnlyList<byte[]?>? raws = null)
    {
        var ids = new List<long>(msgs.Count);
        var parsed = raws?.Select(Html.TryParse).ToList();   // before the write lock: parsing takes time others shouldn't wait for
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        using var ins = Cmd(c, $"INSERT OR IGNORE INTO messages(folder, uid, msgid, thread, subject, from_name, from_addr, to_addr, cc, date, flags, size, preview, attach, category) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15) RETURNING id", new object?[15]);
        for (int i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i];
            object[] v = [folder, m.Uid, m.MessageId, m.Thread, m.Subject, m.FromName, m.FromAddr, m.To, m.Cc, m.Date.ToUnixTimeSeconds(), (int)m.Flags, m.Size, m.Preview, m.Attach ? 1 : 0, m.Category];
            for (int k = 0; k < v.Length; k++) ins.Parameters[k].Value = v[k];
            var id = ins.ExecuteScalar() is long l ? l : 0;
            ids.Add(id);
            if (id == 0) continue;
            var raw = raws?[i];
            var mime = parsed?[i];
            Exec(c, "INSERT INTO fts(rowid, subject, sender, recipients, body) VALUES($1,$2,$3,$4,$5)", id, Fold(m.Subject), Fold(m.FromName + " " + m.FromAddr), Fold(m.To + " " + m.Cc),
                Fold(raw is null ? m.Preview : mime is null ? "" : Html.TextOf(mime)));
            if (raw is not null) Exec(c, "INSERT OR REPLACE INTO bodies(id, raw) VALUES($1,$2)", id, raw);
            ToolsOnBody(c, id, mime, fresh: true);   // attachments index (StoreTools.cs)
        }
        Exec(c, "COMMIT");
        return ids;
    }

    public static long MaxUid(long folder) => Scalar("SELECT max(uid) FROM messages WHERE folder=$1", folder) is long l ? l : 0;

    public static Dictionary<long, (long Id, MF Flags)> UidMap(long folder) =>
        Query("SELECT uid, id, flags FROM messages WHERE folder=$1", r => (r.GetInt64(0), r.GetInt64(1), (MF)r.GetInt32(2)), folder)
            .ToDictionary(x => x.Item1, x => (x.Item2, x.Item3));

    public static Msg? Message(long id) => Query($"SELECT {MsgCols} FROM messages WHERE id=$1", ReadMsg, id).FirstOrDefault();

    public static void DeleteMessages(IEnumerable<long> ids)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        foreach (var id in ids)
        {
            Exec(c, "DELETE FROM messages WHERE id=$1", id);
            Exec(c, "DELETE FROM uploads WHERE msg=$1", id);   // deleted (or sent) before the server had it: nothing to upload
            Exec(c, "DELETE FROM bodies WHERE id=$1", id);
            Exec(c, "DELETE FROM fts WHERE rowid=$1", id);
        }
        Exec(c, "COMMIT");
    }

    public static void SetFlags(IEnumerable<(long Id, MF Flags)> rows)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        foreach (var (id, f) in rows) Exec(c, "UPDATE messages SET flags=$2 WHERE id=$1", id, (int)f);
        Exec(c, "COMMIT");
    }

    public static void SetTags(long id, string tags) => Run("UPDATE messages SET tags=$2 WHERE id=$1", id, tags);

    public static void MoveRow(long id, long folder, long uid) => Run("UPDATE OR REPLACE messages SET folder=$2, uid=$3 WHERE id=$1", id, folder, uid);

    /// <summary>Uids of messages moved here locally whose new uid the server didn't tell (negative placeholders).</summary>
    public static long NextLocalUid(long folder) => Scalar("SELECT coalesce(max(uid), 0) + 1 FROM messages WHERE folder=$1", folder) is long l ? l : 1;

    public static byte[]? Body(long id) => Scalar("SELECT raw FROM bodies WHERE id=$1", id) as byte[];

    public static bool HasBody(long id) => Scalar("SELECT 1 FROM bodies WHERE id=$1", id) is not null;

    public static void SaveBody(long id, byte[] raw, string? preview = null)
    {
        // Parsed before the write lock is taken: the window's own writes (marking read) don't wait for a big message.
        var mime = Html.TryParse(raw);
        var text = Fold(mime is null ? "" : Html.TextOf(mime));
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        // Deleted (here, or expunged on the server) while its body was on the way: no body without its row, which the
        // next message given the same id would show.
        if (Exec(c, "INSERT OR REPLACE INTO bodies(id, raw) SELECT $1,$2 WHERE EXISTS(SELECT 1 FROM messages WHERE id=$1)", id, raw) > 0)
        {
            Exec(c, "UPDATE fts SET body=$2 WHERE rowid=$1", id, text);
            if (preview is not null) Exec(c, "UPDATE messages SET preview=$2 WHERE id=$1", id, preview);
            ToolsOnBody(c, id, mime, fresh: false);   // attachments index (StoreTools.cs)
        }
        Exec(c, "COMMIT");
    }

    /// <summary>A folder's messages whose body isn't here yet, newest first; with a number, only among that many of its newest.</summary>
    public static List<(long Id, long Uid, long Size)> WithoutBody(long folder, int limit, int newest = -1) =>
        Query("SELECT m.id, m.uid, m.size FROM (SELECT id, uid, size, date FROM messages WHERE folder=$1 AND uid > 0 ORDER BY date DESC LIMIT $3) m WHERE NOT EXISTS(SELECT 1 FROM bodies b WHERE b.id=m.id) ORDER BY m.date DESC LIMIT $2",
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), folder, limit, newest);

    /// <summary>An account's messages on its server, and how many of them have their body here.</summary>
    public static (int Total, int Here) BodyCounts(string account) =>
        Query("SELECT count(*), count(b.id) FROM messages m JOIN folders f ON f.id=m.folder LEFT JOIN bodies b ON b.id=m.id WHERE f.account=$1 AND m.uid > 0 AND f.role NOT IN ('all','flagged')",
            r => (r.GetInt32(0), r.GetInt32(1)), account)[0];

    /// <summary>The cache's size on disk (mail.db and its write-ahead log).</summary>
    public static long DiskSize() => new[] { file, file + "-wal" }.Where(File.Exists).Sum(p => new FileInfo(p).Length);

    [Flags] public enum Quick { None = 0, Unread = 1, Flagged = 2, Attachments = 4 }

    /// <summary>Settings keep these by name: new keys go at the END.</summary>
    public enum SortKey { Date, From, Subject, Size, Unread, Starred, Attachments }

    /// <summary>
    /// The list's order. The default (Date, descending) is newest first; the second key is always the date, newest first,
    /// and pinned messages stay on top whatever it is.
    /// </summary>
    public readonly record struct Sort(SortKey Key, bool Ascending)
    {
        /// <summary>A key in its natural direction: A to Z for senders and subjects, the rest highest (newest, largest, unread…) first.</summary>
        public static Sort Of(SortKey key) => new(key, key is SortKey.From or SortKey.Subject);

        /// <summary>A key chosen in the menu: the same one again turns the direction round.</summary>
        public Sort Pick(SortKey key) => key == Key ? this with { Ascending = !Ascending } : Of(key);

        public static string Name(SortKey key) => key switch
        {
            SortKey.From => T("From"), SortKey.Subject => T("Subject"), SortKey.Size => T("Size"), SortKey.Unread => T("Unread"),
            SortKey.Starred => T("Starred"), SortKey.Attachments => T("Attachments"), _ => T("Date"),
        };

        /// <summary>The words for a direction of this key: "Newest first", "A to Z", "Largest first", "On top"…</summary>
        public string Direction(bool ascending) => Key switch
        {
            SortKey.Date => ascending ? T("Oldest first") : T("Newest first"),
            SortKey.From or SortKey.Subject => ascending ? T("A to Z") : T("Z to A"),
            SortKey.Size => ascending ? T("Smallest first") : T("Largest first"),
            _ => ascending ? T("At the bottom") : T("On top"),
        };

        /// <summary>"Sort: Date · Newest first", the sort button's tooltip and name.</summary>
        public override string ToString() => T("Sort: {0} · {1}", Name(Key), Direction(Ascending));
    }

    /// <summary>Which conversation a message is in, as the list groups them (the windows' Group).</summary>
    const string ConversationSql = "CASE WHEN m.thread<>'' THEN m.thread WHEN m.msgid<>'' THEN m.msgid ELSE '#'||m.id END";

    /// <summary>What a sort compares, per message.</summary>
    static string SortKeySql(SortKey key) => key switch
    {
        SortKey.From => "sort_text(CASE WHEN m.from_name<>'' THEN m.from_name ELSE m.from_addr END)",
        SortKey.Subject => "sort_text(subject_base(m.subject))",
        SortKey.Size => "m.size",
        SortKey.Unread => "(m.flags & 1)=0",
        SortKey.Starred => "(m.flags & 2)<>0",
        SortKey.Attachments => "m.attach<>0",
        _ => "m.date",
    };

    /// <summary>
    /// The list's query. Flat: ORDER BY the key. With <paramref name="threads"/> each conversation's messages come together,
    /// newest first, the conversation placed by its newest message (Date, From, Subject), its total size (Size), or any of
    /// its messages being unread, starred, with attachments, pinned: window functions over the conversation, on the
    /// messages' ids only (a narrow sort), then the rows joined by id. Newest first needs no windows: the flat order,
    /// grouped by the window in the order rows come, is the same.
    /// </summary>
    static string ListSql(string where, Sort sort, bool threads, int limitArg, string cols)
    {
        var key = SortKeySql(sort.Key);
        var dir = sort.Ascending ? "ASC" : "DESC";
        if (!threads || sort == default)
            return $"SELECT {cols} FROM messages m WHERE {where} ORDER BY m.pinned DESC, {key} {dir}, m.date DESC LIMIT ${limitArg}";
        var whole = sort.Key switch { SortKey.Size => "sum", SortKey.From or SortKey.Subject => "first_value", _ => "max" };
        return $"""
            SELECT {cols} FROM (
                SELECT m.id AS id_, m.date AS date_, max(m.pinned) OVER w AS pin_, {whole}({key}) OVER w AS key_, max(m.date) OVER w AS newest_, {ConversationSql} AS conv_
                FROM messages m WHERE {where}
                WINDOW w AS (PARTITION BY {ConversationSql} ORDER BY m.date DESC ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)
                ORDER BY pin_ DESC, key_ {dir}, newest_ DESC, conv_, date_ DESC LIMIT ${limitArg}) o
            CROSS JOIN messages m ON m.id=o.id_
            """;   // CROSS JOIN: o stays the outer loop, so its order is the rows' order
    }

    /// <summary>"Re: Fwd: AW: Budget" → "Budget": what Subject sorts by.</summary>
    public static string BaseSubject(string subject) => ReplyPrefixes().Replace(subject, "");
    [GeneratedRegex(@"^(\s*(re|fwd?|aw|wg|sv|vs|tr|rv|enc|odp|pd|ynt|rif|res|antw|回复|答复|转发|回覆|答覆|轉寄|轉送)\s*(\[\d+\]|\(\d+\))?\s*[:：])+\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReplyPrefixes();

    /// <summary>What From and Subject compare: no accents and lower case, so "Ștefan" sorts with "Stefan", not after "Z".</summary>
    // ponytail: code-point order after folding (fine for Latin and Cyrillic); a culture collation if a script ever needs it.
    public static string SortText(string s) => Fold(s).ToLowerInvariant();

    /// <summary>The list for some folders, in the given order (newest first by default), optionally narrowed by a full-text
    /// search and quick filters. <paramref name="threads"/>: sorted as conversations, for the windows' Group.
    /// <paramref name="words"/> false, for the windows' list: rows that read their subject, people and preview when drawn.</summary>
    public static List<Msg> List(IReadOnlyCollection<long> folders, string search, Quick quick, int kind = -2, int limit = 200_000, Sort sort = default, bool threads = false, bool words = true)
    {
        // Snoozed messages are away until their time comes; a search still finds them.
        var where = new StringBuilder(search.Trim().Length > 0 ? "1=1" : "m.id NOT IN (SELECT id FROM snooze)" + HideHeld("m.id"));   // and the Screener's held mail (StoreTools.cs)
        if (kind == Kinds.People) where.Append(" AND m.category IN (0,-1)");
        else if (kind >= 0) where.Append($" AND m.category={kind}");
        var args = new List<object?>();
        if (folders.Count > 0) where.Append($" AND m.folder IN ({string.Join(",", folders)})");
        if (quick.HasFlag(Quick.Unread)) where.Append(" AND (m.flags & 1)=0");
        if (quick.HasFlag(Quick.Flagged)) where.Append(" AND (m.flags & 2)<>0");
        if (quick.HasFlag(Quick.Attachments)) where.Append(" AND m.attach<>0");
        var (terms, ops) = Operators(search);
        where.Append(ops);
        var match = FtsQuery(string.Join(' ', terms.Where(w => !IsExclusion(w))));
        if (match.Length > 0)
        {
            args.Add(match);
            where.Append($" AND m.id IN (SELECT rowid FROM fts WHERE fts MATCH ${args.Count})");
        }
        foreach (var w in terms.Where(IsExclusion))
            if (FtsQuery(w[1..]) is { Length: > 0 } not)
            {
                args.Add(not);
                where.Append($" AND m.id NOT IN (SELECT rowid FROM fts WHERE fts MATCH ${args.Count})");
            }
        args.Add(limit);
        List<Msg> rows;
        using (var c = Open())
        {
            c.CreateFunction("sort_text", (string s) => SortText(s), isDeterministic: true);
            c.CreateFunction("subject_base", (string s) => BaseSubject(s), isDeterministic: true);
            // A sort of 60,000 rows that doesn't follow the date spilled to a temp file with the default 2 MB cache (from 250 to 700 ms).
            Exec(c, "PRAGMA cache_size=-65536; PRAGMA temp_store=MEMORY;");
            rows = Query(c, ListSql(where.ToString(), sort, threads, args.Count, words ? MsgColsM : RowColsM), words ? ReadMsg : (Func<SqliteDataReader, Msg>)ReadRow, [.. args]);
        }
        // After the connection went back: Marked takes one too, and a second one open at the same time would grow its own 64 MB cache.
        return Marked(rows);   // notes, muted, colours (StoreTools.cs)
    }

    static bool IsExclusion(string w) => w.Length > 1 && w[0] == '-';

    /// <summary>
    /// The search's operators that aren't words, as SQL on messages m: is:unread / read / starred / pinned, has:attachment, tag: a tag,
    /// after: / before: a date (yyyy-mm-dd, this computer's day), larger: / smaller: a size (5M, 200K). The rest are words.
    /// </summary>
    public static (List<string> Words, string Sql) Operators(string text)
    {
        var words = new List<string>();
        var sql = new StringBuilder();
        foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = raw.IndexOf(':');
            var (key, value) = colon > 0 ? (raw[..colon].ToLowerInvariant(), raw[(colon + 1)..].ToLowerInvariant()) : ("", "");
            string? cond = key switch
            {
                "is" => value switch { "unread" => "(m.flags & 1)=0", "read" => "(m.flags & 1)<>0", "starred" or "flagged" => "(m.flags & 2)<>0", "pinned" => "m.pinned<>0", _ => null },
                "has" when value is "attachment" or "attachments" => "m.attach<>0",
                "tag" => Tags.Sql(value),
                "after" or "before" when DateTime.TryParseExact(value, ["yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d"], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeLocal, out var day) => $"m.date{(key == "after" ? ">=" : "<")}{new DateTimeOffset(day).ToUnixTimeSeconds()}",
                "larger" or "smaller" when Bytes(value) is { } n => $"m.size{(key == "larger" ? ">" : "<")}{n}",
                _ => null,
            };
            if (cond is null) words.Add(raw); else sql.Append(" AND ").Append(cond);
        }
        return (words, sql.ToString());
    }

    /// <summary>"5m" → 5 MB, "200k", "1g", "1500": null when it isn't a size.</summary>
    static long? Bytes(string v)
    {
        long unit = v.EndsWith('k') ? 1L << 10 : v.EndsWith('m') ? 1L << 20 : v.EndsWith('g') ? 1L << 30 : 1;
        return long.TryParse(unit == 1 ? v : v[..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n < 1L << 40 ? n * unit : null;
    }

    /// <summary>"from:ana invoice" → every word must appear, as a prefix; from:/to:/subject: pick the column; OR between two words takes either.</summary>
    public static string FtsQuery(string text)
    {
        var sb = new StringBuilder();
        bool or = false;
        foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == "OR") { or = sb.Length > 0; continue; }
            var parts = new List<string>();
            string col = "", word = raw;
            int colon = raw.IndexOf(':');
            if (colon > 0)
            {
                col = raw[..colon].ToLowerInvariant() switch { "from" => "sender", "to" => "recipients", "subject" => "subject", "body" => "body", _ => "" };
                if (col.Length > 0) word = raw[(colon + 1)..];
            }
            word = new string(Fold(word).Where(ch => char.IsLetterOrDigit(ch) || ch is '@' or '.' or '-' or '_').ToArray());
            var tokens = word.Split(['@', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var tk in tokens) parts.Add((col.Length > 0 ? col + ":" : "") + "\"" + tk + "\"*");
            if (parts.Count == 0) continue;
            if (sb.Length > 0) sb.Append(or ? " OR " : " AND ");
            sb.Append(parts.Count == 1 ? parts[0] : "(" + string.Join(" AND ", parts) + ")");
            or = false;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Letters without their accents, for the index and the query alike: SQLite's own folding misses some (Romanian ș and ț),
    /// so "sedinta" finds "Ședință".
    /// </summary>
    public static string Fold(string s)
    {
        // Half a surrogate pair (a subject cut in the middle of an emoji, a broken encoding) can't be normalized: it
        // threw, and the one message stopped its whole account's sync. It becomes the replacement character.
        if (s.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') >= 0) s = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s));
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static List<Msg> ThreadOf(Msg m) => m.Thread.Length == 0 ? [m]
        : Query($"SELECT {MsgCols} FROM messages WHERE thread=$1 OR msgid=$1 ORDER BY date LIMIT 50", ReadMsg, m.Thread);

    // ---------- contacts ----------

    /// <summary>Contacts matching a name or address, most written-to first; <paramref name="book"/> limits them to one address book ("local" or a CardDAV collection).</summary>
    public static List<Contact> Contacts(string filter = "", string? book = null, string? label = null) => Query(
        $"SELECT {ContactCols} FROM contacts WHERE (name LIKE $1 OR email LIKE $1 OR company LIKE $1) AND ($2 IS NULL OR book=$2)" +
        " AND ($3 IS NULL OR ','||labels||',' LIKE '%,'||$3||',%') ORDER BY uses DESC, name COLLATE NOCASE",
        ReadContact, "%" + filter + "%", book, label);

    /// <summary>The labels offered: the standard ones, then every other one a contact has.</summary>
    public static List<string> ContactLabelNames()
    {
        var used = Query("SELECT DISTINCT labels FROM contacts WHERE labels<>''", r => r.GetString(0)).SelectMany(ContactLabels.Split);
        return ContactLabels.Standard.Select(s => T(s)).Concat(used).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The addresses (lower case) whose card has a picture in it, with the card (Avatars).</summary>
    public static List<(string Email, string Raw)> ContactCards() => Query(
        "SELECT lower(email), raw FROM contacts WHERE email<>'' AND raw LIKE '%PHOTO%' ORDER BY uses DESC",
        r => (r.GetString(0), r.GetString(1)));

    /// <summary>A new or changed contact. In a CardDAV address book it is uploaded at the next sync; moved to another book, it leaves the old one.</summary>
    public static void SaveContact(Contact k)
    {
        using var c = Open();
        LeaveBook(c, k);
        bool local = k.Book == "local";
        if (!local && k.Uid.Length == 0) k.Uid = Guid.NewGuid().ToString();
        if (k.Id == 0 && local)
            k.Id = Query(c, "INSERT INTO contacts(name, email, phone, notes, uses, raw, company, address, birthday, labels) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10) ON CONFLICT(email) WHERE book='local' DO UPDATE SET name=CASE WHEN $1<>'' THEN $1 ELSE name END, phone=CASE WHEN $3<>'' THEN $3 ELSE phone END, notes=CASE WHEN $4<>'' THEN $4 ELSE notes END, company=CASE WHEN $7<>'' THEN $7 ELSE company END, address=CASE WHEN $8<>'' THEN $8 ELSE address END, birthday=CASE WHEN $9<>'' THEN $9 ELSE birthday END, labels=CASE WHEN $10<>'' THEN $10 ELSE labels END RETURNING id",
                r => r.GetInt64(0), k.Name, k.Email, k.Phone, k.Notes, k.Uses, k.Raw, k.Company, k.Address, k.Birthday, k.Labels)[0];
        else if (k.Id == 0)
            k.Id = Query(c, "INSERT INTO contacts(name, email, phone, notes, uses, book, uid, raw, dirty, company, address, birthday, labels) VALUES($1,$2,$3,$4,$5,$6,$7,$8,1,$9,$10,$11,$12) RETURNING id",
                r => r.GetInt64(0), k.Name, k.Email, k.Phone, k.Notes, k.Uses, k.Book, k.Uid, k.Raw, k.Company, k.Address, k.Birthday, k.Labels)[0];
        else Exec(c, "UPDATE contacts SET name=$2, email=$3, phone=$4, notes=$5, dirty=CASE WHEN book='local' THEN 0 ELSE dirty+1 END, company=$6, address=$7, birthday=$8, labels=$9 WHERE id=$1",
            k.Id, k.Name, k.Email, k.Phone, k.Notes, k.Company, k.Address, k.Birthday, k.Labels);
        k.Dirty = !local;
        if (!local) DavDirty?.Invoke();
    }

    public static void DeleteContact(long id)
    {
        using var c = Open();
        ForgetContact(c, id);
        Exec(c, "DELETE FROM contacts WHERE id=$1", id);
    }

    /// <summary>Remembers the people written to, so they come first when completing addresses (Thunderbird's "Collected Addresses").</summary>
    public static void Collect(IEnumerable<MailboxAddress> people)
    {
        using var c = Open();
        foreach (var p in people)
            if (Exec(c, "UPDATE contacts SET uses=uses+1 WHERE email=$1 AND book<>'local'", p.Address) == 0)   // already in a synced address book: no second copy
                Exec(c, "INSERT INTO contacts(name, email, uses) VALUES($1,$2,1) ON CONFLICT(email) WHERE book='local' DO UPDATE SET uses=uses+1, name=CASE WHEN name='' THEN $1 ELSE name END", p.Name ?? "", p.Address);
    }

    // ---------- calendar ----------

    /// <summary>Events as stored (a repeating one once, as its series, with its changed occurrences) starting before <paramref name="to"/> and ending after <paramref name="from"/>. The calendar view wants <see cref="Occurrences"/>.</summary>
    public static List<CalEvent> Events(DateTime from, DateTime to)
    {
        using var c = Open();
        var list = Query(c, $"SELECT {EventCols} FROM events WHERE start < $2 AND end >= $1 ORDER BY allday DESC, start", ReadEvent, from.Ticks, to.Ticks);
        LoadOverrides(c, list);
        return list;
    }

    /// <summary>
    /// A new or changed event (a whole series). In a CalDAV calendar it is uploaded at the next sync; moved to another
    /// calendar, it leaves the old one. Given one occurrence of a series, the series is saved (<see cref="SaveSeries"/>).
    /// </summary>
    public static void SaveEvent(CalEvent e)
    {
        if (e.OccurrenceStart is not null) { SaveSeries(e); return; }
        using var c = Open();
        LeaveCalendar(c, e);
        e.Id = Query(c, """
            INSERT INTO events(uid, title, start, end, allday, location, notes, calendar, rrule, exdates, tzid, raw, dirty, alarm, organizer, attendees, seq)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17)
            ON CONFLICT(calendar, uid) DO UPDATE SET title=$2, start=$3, end=$4, allday=$5, location=$6, notes=$7, rrule=$9, exdates=$10, tzid=$11,
                dirty=CASE WHEN $13 THEN dirty+1 ELSE 0 END, alarm=$14, organizer=$15, attendees=$16, seq=$17
            RETURNING id
            """, r => r.GetInt64(0), e.Uid, e.Title, e.Start.Ticks, e.End.Ticks, e.AllDay ? 1 : 0, e.Location, e.Notes, e.Calendar, e.Rule, Ticks(e.ExDates), e.TimeZone, e.Raw,
            e.Calendar == "local" ? 0 : 1, e.Alarm, e.Organizer, People(e.Attendees), e.Sequence)[0];
        if (e.Overrides is not null) SaveOverrides(c, e);
        e.Dirty = e.Calendar != "local";
        if (e.Dirty) DavDirty?.Invoke();
    }

    /// <summary>An event, or a whole series, gone (from its server too, at the next sync). One occurrence: <see cref="DeleteOccurrence"/>.</summary>
    public static void DeleteEvent(long id)
    {
        using var c = Open();
        ForgetEvent(c, id);
        Exec(c, "DELETE FROM events WHERE id=$1", id);
    }

    public static void SetPinned(IEnumerable<long> ids, bool on)
    {
        using var c = Open();
        foreach (var id in ids) Exec(c, "UPDATE messages SET pinned=$2 WHERE id=$1", id, on ? 1 : 0);
    }

    /// <summary>The copies in one folder of messages with these Message-IDs.</summary>
    public static List<Msg> CopiesIn(long folder, IReadOnlyCollection<string> msgids) =>
        [.. msgids.Distinct().SelectMany(id => Query($"SELECT {MsgCols} FROM messages WHERE folder=$1 AND msgid=$2", ReadMsg, folder, id))];

    public static Msg? MessageByMsgId(string msgid) => Query($"SELECT {MsgCols} FROM messages WHERE msgid=$1 ORDER BY id DESC LIMIT 1", ReadMsg, msgid).FirstOrDefault();

    public static void SetCategories(IEnumerable<(long Id, int Kind)> rows)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        foreach (var (id, k) in rows) Exec(c, "UPDATE messages SET category=$2 WHERE id=$1", id, k);
        Exec(c, "COMMIT");
    }

    /// <summary>Sorts mail cached before categories existed, from the headers of the bodies already here.</summary>
    public static void SortStoredBodies()
    {
        while (true)
        {
            var rows = Query("SELECT m.id, m.from_addr, b.raw FROM messages m JOIN bodies b ON b.id=m.id WHERE m.category=-1 LIMIT 500",
                r => (Id: r.GetInt64(0), From: r.GetString(1), Raw: (byte[])r.GetValue(2)));
            if (rows.Count == 0) { IndexStoredAttachments(); return; }   // and the attachments index, once (StoreTools.cs)
            SetCategories(rows.Select(x =>
            {
                using var ms = new MemoryStream(x.Raw);
                try { var h = HeaderList.Load(ms); return (x.Id, Kinds.Of(x.From, n => h[n])); }
                catch (FormatException) { return (x.Id, Kinds.People); }
            }).ToList());
        }
    }

    // ---------- outbox: undo send, send later ----------

    static Outgoing ReadOut(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), (byte[])r.GetValue(2), new DateTime(r.GetInt64(3)), r.GetInt64(4), (MF)r.GetInt32(5), r.GetString(6));
    const string OutCols = "id, account, raw, send_at, orig, orig_flag, error";

    public static long Enqueue(string account, byte[] raw, DateTime sendAt, long original, MF originalFlag) =>
        (long)Scalar("INSERT INTO outbox(account, raw, send_at, orig, orig_flag) VALUES($1,$2,$3,$4,$5) RETURNING id", account, raw, sendAt.Ticks, original, (int)originalFlag)!;

    public static List<Outgoing> Outbox() => Query($"SELECT {OutCols} FROM outbox ORDER BY send_at", ReadOut);
    public static Outgoing? Outgoing(long id) => Query($"SELECT {OutCols} FROM outbox WHERE id=$1", ReadOut, id).FirstOrDefault();
    public static List<Outgoing> Due(DateTime now) => Query($"SELECT {OutCols} FROM outbox WHERE send_at <= $1 ORDER BY send_at", ReadOut, now.Ticks);

    /// <summary>Takes a message out of the queue; false when it had already gone (the sender won the race against Undo).</summary>
    public static bool Unqueue(long id)
    {
        using var c = Open();
        return Exec(c, "DELETE FROM outbox WHERE id=$1", id) > 0;
    }

    public static void Retry(long id, string error, DateTime at) => Run("UPDATE outbox SET error=$2, send_at=$3 WHERE id=$1", id, error, at.Ticks);

    // ---------- snooze ----------

    public static void Snooze(IEnumerable<long> ids, DateTime until)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        foreach (var id in ids) Exec(c, "INSERT OR REPLACE INTO snooze(id, until) VALUES($1,$2)", id, until.Ticks);
        Exec(c, "COMMIT");
    }

    public static void Unsnooze(IEnumerable<long> ids)
    {
        using var c = Open();
        foreach (var id in ids) Exec(c, "DELETE FROM snooze WHERE id=$1", id);
    }

    public static List<(Msg Msg, DateTime Until)> Snoozed() =>
        Query($"SELECT {MsgColsM}, s.until FROM messages m JOIN snooze s ON s.id=m.id ORDER BY s.until", r => (ReadMsg(r), new DateTime(r.GetInt64(18))));

    /// <summary>Snoozes that are over (they come back); rows of messages deleted meanwhile are dropped.</summary>
    public static List<Msg> WakeUp(DateTime now)
    {
        Run("DELETE FROM snooze WHERE id NOT IN (SELECT id FROM messages)");
        var back = Query($"SELECT {MsgColsM} FROM messages m JOIN snooze s ON s.id=m.id WHERE s.until <= $1", ReadMsg, now.Ticks);
        Unsnooze(back.Select(m => m.Id));
        return back;
    }

    // ---------- watch for replies ----------

    public static void Watch(string msgid, string account, string subject, string recipients, DateTime due) =>
        Run("INSERT OR REPLACE INTO watch(msgid, account, subject, recipients, due) VALUES($1,$2,$3,$4,$5)", msgid, account, subject, recipients, due.Ticks);

    public static List<(string MsgId, string Account, string Subject, string Recipients, DateTime Due, bool Notified)> Watches() =>
        Query("SELECT msgid, account, subject, recipients, due, notified FROM watch ORDER BY due",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), new DateTime(r.GetInt64(4)), r.GetInt64(5) != 0));

    /// <summary>Someone else has written in the conversation this message belongs to.</summary>
    public static bool Answered(string msgid, string myAddress) =>
        Scalar("SELECT count(*) FROM messages WHERE (thread=$1 OR thread IN (SELECT thread FROM messages WHERE msgid=$1)) AND msgid<>$1 AND from_addr<>$2 COLLATE NOCASE",
            msgid, myAddress) is long n && n > 0;

    public static void Unwatch(string msgid) => Run("DELETE FROM watch WHERE msgid=$1", msgid);
    public static void WatchNotified(string msgid) => Run("UPDATE watch SET notified=1 WHERE msgid=$1", msgid);

    // ---------- tasks ----------

    const string TaskCols = "id, title, due, done, notes, list, uid, href, etag, raw, priority, rrule, msgid";
    static TaskItem ReadTask(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Title = r.GetString(1), Due = r.IsDBNull(2) ? null : new DateTime(r.GetInt64(2)), Done = r.GetInt64(3) != 0, Notes = r.GetString(4),
        List = r.GetString(5), Uid = r.GetString(6), Href = r.GetString(7), ETag = r.GetString(8), Raw = r.GetString(9),
        Priority = r.GetInt32(10), Rule = r.GetString(11), MsgId = r.GetString(12),
    };

    public static List<TaskItem> Tasks() => Query($"SELECT {TaskCols} FROM tasks ORDER BY done, due IS NULL, due, priority=0, priority, created DESC", ReadTask);

    /// <summary>A task on a server is marked changed, and uploaded at the next sync; moved to another list, the old one loses it.</summary>
    public static void SaveTask(TaskItem t)
    {
        object? due = t.Due?.Ticks;
        using var c = Open();
        if (t.Id > 0)
        {
            var row = Query(c, "SELECT list, href, etag FROM tasks WHERE id=$1", r => (List: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), t.Id).FirstOrDefault();
            if (row.List is not null && row.List != t.List)
            {
                if (row.Href.Length > 0) Tombstone(c, row.List, row.Href, row.ETag);
                Exec(c, "DELETE FROM tasks WHERE id=$1", t.Id);
                t.Id = 0; t.Href = ""; t.ETag = "";
            }
        }
        int dirty = t.List == "local" ? 0 : 1;
        if (t.Id == 0) t.Id = Query(c, "INSERT INTO tasks(title, due, done, notes, created, list, uid, dirty, priority, rrule, msgid, raw) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) RETURNING id",
            r => r.GetInt64(0), t.Title, due, t.Done ? 1 : 0, t.Notes, DateTime.Now.Ticks, t.List, t.Uid, dirty, t.Priority, t.Rule, t.MsgId, t.Raw)[0];
        else Exec(c, "UPDATE tasks SET title=$2, due=$3, done=$4, notes=$5, dirty=CASE WHEN $6 THEN dirty+1 ELSE 0 END, priority=$7, rrule=$8 WHERE id=$1",
            t.Id, t.Title, due, t.Done ? 1 : 0, t.Notes, dirty, t.Priority, t.Rule);
        if (dirty > 0) DavDirty?.Invoke();
    }

    public static void DeleteTask(long id)
    {
        using var c = Open();
        var row = Query(c, "SELECT list, href, etag FROM tasks WHERE id=$1", r => (List: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), id).FirstOrDefault();
        if (row.Href is { Length: > 0 }) Tombstone(c, row.List, row.Href, row.ETag);
        Exec(c, "DELETE FROM tasks WHERE id=$1", id);
    }

    // ---------- small things ----------

    public static string? Get(string key) => Scalar("SELECT value FROM kv WHERE key=$1", key) as string;
    public static void Set(string key, string value) => Run("INSERT OR REPLACE INTO kv(key, value) VALUES($1,$2)", key, value);

    public static HashSet<string> PopSeen(string account) => [.. Query("SELECT uidl FROM pop_seen WHERE account=$1", r => r.GetString(0), account)];
    public static void AddPopSeen(string account, string uidl) => Run("INSERT OR IGNORE INTO pop_seen(account, uidl) VALUES($1,$2)", account, uidl);
}

