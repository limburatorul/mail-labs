using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace MailLabs;

/// <summary>A message as it is written into the cache, from the server's summary or from a whole MIME message.</summary>
public sealed record NewMsg(long Uid, string MessageId, string Thread, string Subject, string FromName, string FromAddr,
    string To, string Cc, DateTimeOffset Date, MF Flags, long Size, string Preview, bool Attach)
{
    public static NewMsg From(MimeMessage m, long uid, MF flags, long size)
    {
        var from = m.From.Mailboxes.FirstOrDefault();
        return new(uid, m.MessageId ?? "", ThreadKey(m.MessageId, m.InReplyTo, m.References), m.Subject ?? "",
            from?.Name ?? "", from?.Address ?? "", Addrs(m.To), Addrs(m.Cc), m.Date, flags, size,
            Html.Preview(m), m.Attachments.Any());
    }

    public static string Addrs(InternetAddressList l) => string.Join(", ", l.Mailboxes.Select(a => a.Name is { Length: > 0 } n ? $"{n} <{a.Address}>" : a.Address));

    /// <summary>The first message of a conversation: the oldest reference, else what it answers, else itself.</summary>
    public static string ThreadKey(string? id, string? inReplyTo, IList<string>? refs) =>
        (refs is { Count: > 0 } ? refs[0] : inReplyTo is { Length: > 0 } ? inReplyTo : id) ?? "";
}

/// <summary>
/// The local cache: every folder and message header, bodies once read or prefetched, full-text search, contacts,
/// calendar, spam training. SQLite in WAL mode, so the sync threads write while the window reads without waiting.
/// </summary>
public static class Store
{
    public static readonly string DbPath = Path.Combine(Settings.Folder, "mail.db");
    static string cs = "";

    /// <summary>Something changed in these folders (0 = folder list or counts): the window refreshes what it shows.</summary>
    public static event Action<long>? Changed;
    public static void Touch(long folder) => Changed?.Invoke(folder);

    public static void Init(string? path = null)
    {
        path ??= DbPath;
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
            """);
    }

    public static SqliteConnection Open()
    {
        var c = new SqliteConnection(cs);
        c.Open();
        // A connection handed back to the pool by a write that threw may still be inside its BEGIN: end it.
        if (SQLitePCL.raw.sqlite3_get_autocommit(c.Handle) == 0) Exec(c, "ROLLBACK");
        Exec(c, "PRAGMA synchronous=NORMAL;");
        return c;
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

    public sealed record FolderRow(long Id, string Account, string Path, string Name, string Role, long UidValidity, long ModSeq, bool Synced);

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

    public static void DeleteFolder(long id)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "DELETE FROM fts WHERE rowid IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM bodies WHERE id IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM messages WHERE folder=$1", id);
        Exec(c, "DELETE FROM folders WHERE id=$1", id);
        Exec(c, "COMMIT");
    }

    public static void ClearFolder(long id)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "DELETE FROM fts WHERE rowid IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM bodies WHERE id IN (SELECT id FROM messages WHERE folder=$1)", id);
        Exec(c, "DELETE FROM messages WHERE folder=$1", id);
        Exec(c, "COMMIT");
    }

    public static void DeleteAccount(string account)
    {
        foreach (var f in Folders(account)) DeleteFolder(f.Id);
        Run("DELETE FROM pop_seen WHERE account=$1", account);
    }

    public static Dictionary<long, int> UnreadCounts() =>
        Query("SELECT folder, count(*) FROM messages WHERE (flags & 1)=0 GROUP BY folder", r => (r.GetInt64(0), r.GetInt32(1)))
            .ToDictionary(x => x.Item1, x => x.Item2);

    // ---------- messages ----------

    const string MsgCols = "id, folder, uid, msgid, thread, subject, from_name, from_addr, to_addr, cc, date, flags, size, preview, attach, tags";
    const string MsgColsM = "m.id, m.folder, m.uid, m.msgid, m.thread, m.subject, m.from_name, m.from_addr, m.to_addr, m.cc, m.date, m.flags, m.size, m.preview, m.attach, m.tags";

    static Msg ReadMsg(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Folder = r.GetInt64(1), Uid = r.GetInt64(2), MessageId = r.GetString(3), Thread = r.GetString(4),
        Subject = r.GetString(5), FromName = r.GetString(6), FromAddr = r.GetString(7), To = r.GetString(8), Cc = r.GetString(9),
        Date = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(10)), Flags = (MF)r.GetInt32(11), Size = r.GetInt64(12),
        Preview = r.GetString(13), HasAttachments = r.GetInt64(14) != 0, Tags = r.GetString(15),
    };

    /// <summary>Writes new messages in one transaction; returns their ids in the same order (0 where the uid was already there).</summary>
    public static List<long> Insert(long folder, IReadOnlyList<NewMsg> msgs, IReadOnlyList<byte[]?>? raws = null)
    {
        var ids = new List<long>(msgs.Count);
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        using var ins = Cmd(c, $"INSERT OR IGNORE INTO messages(folder, uid, msgid, thread, subject, from_name, from_addr, to_addr, cc, date, flags, size, preview, attach) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14) RETURNING id", new object?[14]);
        for (int i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i];
            object[] v = [folder, m.Uid, m.MessageId, m.Thread, m.Subject, m.FromName, m.FromAddr, m.To, m.Cc, m.Date.ToUnixTimeSeconds(), (int)m.Flags, m.Size, m.Preview, m.Attach ? 1 : 0];
            for (int k = 0; k < v.Length; k++) ins.Parameters[k].Value = v[k];
            var id = ins.ExecuteScalar() is long l ? l : 0;
            ids.Add(id);
            if (id == 0) continue;
            var raw = raws?[i];
            Exec(c, "INSERT INTO fts(rowid, subject, sender, recipients, body) VALUES($1,$2,$3,$4,$5)", id, Fold(m.Subject), Fold(m.FromName + " " + m.FromAddr), Fold(m.To + " " + m.Cc),
                Fold(raw is null ? m.Preview : Html.TextOf(raw)));
            if (raw is not null) Exec(c, "INSERT OR REPLACE INTO bodies(id, raw) VALUES($1,$2)", id, raw);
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

    public static void SaveBody(long id, byte[] raw, string? preview = null)
    {
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "INSERT OR REPLACE INTO bodies(id, raw) VALUES($1,$2)", id, raw);
        Exec(c, "UPDATE fts SET body=$2 WHERE rowid=$1", id, Fold(Html.TextOf(raw)));
        if (preview is not null) Exec(c, "UPDATE messages SET preview=$2 WHERE id=$1", id, preview);
        Exec(c, "COMMIT");
    }

    public static List<long> WithoutBody(long folder, int limit) =>
        Query("SELECT m.id FROM messages m LEFT JOIN bodies b ON b.id=m.id WHERE m.folder=$1 AND b.id IS NULL AND m.uid > 0 ORDER BY m.date DESC LIMIT $2",
            r => r.GetInt64(0), folder, limit);

    [Flags] public enum Quick { None = 0, Unread = 1, Flagged = 2, Attachments = 4 }

    /// <summary>The list for some folders, newest first, optionally narrowed by a full-text search and quick filters.</summary>
    public static List<Msg> List(IReadOnlyCollection<long> folders, string search, Quick quick, int limit = 200_000)
    {
        var where = new StringBuilder("1=1");
        var args = new List<object?>();
        if (folders.Count > 0) where.Append($" AND m.folder IN ({string.Join(",", folders)})");
        if (quick.HasFlag(Quick.Unread)) where.Append(" AND (m.flags & 1)=0");
        if (quick.HasFlag(Quick.Flagged)) where.Append(" AND (m.flags & 2)<>0");
        if (quick.HasFlag(Quick.Attachments)) where.Append(" AND m.attach<>0");
        var match = FtsQuery(search);
        if (match.Length > 0)
        {
            args.Add(match);
            where.Append(" AND m.id IN (SELECT rowid FROM fts WHERE fts MATCH $1)");
        }
        args.Add(limit);
        return Query($"SELECT {MsgColsM} FROM messages m WHERE {where} ORDER BY m.date DESC LIMIT ${args.Count}",
            ReadMsg, [.. args]);
    }

    /// <summary>"from:ana invoice" → every word must appear, as a prefix; from:/to:/subject: pick the column.</summary>
    public static string FtsQuery(string text)
    {
        var parts = new List<string>();
        foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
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
        }
        return string.Join(" AND ", parts);
    }

    /// <summary>
    /// Letters without their accents, for the index and the query alike: SQLite's own folding misses some (Romanian ș and ț),
    /// so "sedinta" finds "Ședință".
    /// </summary>
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static List<Msg> ThreadOf(Msg m) => m.Thread.Length == 0 ? [m]
        : Query($"SELECT {MsgCols} FROM messages WHERE thread=$1 OR msgid=$1 ORDER BY date LIMIT 50", ReadMsg, m.Thread);

    // ---------- contacts ----------

    static Contact ReadContact(SqliteDataReader r) => new() { Id = r.GetInt64(0), Name = r.GetString(1), Email = r.GetString(2), Phone = r.GetString(3), Notes = r.GetString(4), Uses = r.GetInt32(5) };

    public static List<Contact> Contacts(string filter = "") => Query(
        "SELECT id, name, email, phone, notes, uses FROM contacts WHERE name LIKE $1 OR email LIKE $1 ORDER BY uses DESC, name COLLATE NOCASE LIMIT 5000",
        ReadContact, "%" + filter + "%");

    public static void SaveContact(Contact k)
    {
        using var c = Open();
        if (k.Id == 0)
            k.Id = Query(c, "INSERT INTO contacts(name, email, phone, notes, uses) VALUES($1,$2,$3,$4,$5) ON CONFLICT(email) DO UPDATE SET name=CASE WHEN $1<>'' THEN $1 ELSE name END, phone=CASE WHEN $3<>'' THEN $3 ELSE phone END, notes=CASE WHEN $4<>'' THEN $4 ELSE notes END RETURNING id",
                r => r.GetInt64(0), k.Name, k.Email, k.Phone, k.Notes, k.Uses)[0];
        else Exec(c, "UPDATE contacts SET name=$2, email=$3, phone=$4, notes=$5 WHERE id=$1", k.Id, k.Name, k.Email, k.Phone, k.Notes);
    }

    public static void DeleteContact(long id) => Run("DELETE FROM contacts WHERE id=$1", id);

    /// <summary>Remembers the people written to, so they come first when completing addresses (Thunderbird's "Collected Addresses").</summary>
    public static void Collect(IEnumerable<MailboxAddress> people)
    {
        using var c = Open();
        foreach (var p in people)
            Exec(c, "INSERT INTO contacts(name, email, uses) VALUES($1,$2,1) ON CONFLICT(email) DO UPDATE SET uses=uses+1, name=CASE WHEN name='' THEN $1 ELSE name END", p.Name ?? "", p.Address);
    }

    // ---------- calendar ----------

    static CalEvent ReadEvent(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Uid = r.GetString(1), Title = r.GetString(2), Start = new DateTime(r.GetInt64(3)), End = new DateTime(r.GetInt64(4)),
        AllDay = r.GetInt64(5) != 0, Location = r.GetString(6), Notes = r.GetString(7),
    };

    public static List<CalEvent> Events(DateTime from, DateTime to) => Query(
        "SELECT id, uid, title, start, end, allday, location, notes FROM events WHERE start < $2 AND end >= $1 ORDER BY allday DESC, start",
        ReadEvent, from.Ticks, to.Ticks);

    public static void SaveEvent(CalEvent e)
    {
        using var c = Open();
        e.Id = Query(c, "INSERT INTO events(uid, title, start, end, allday, location, notes) VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(uid) DO UPDATE SET title=$2, start=$3, end=$4, allday=$5, location=$6, notes=$7 RETURNING id",
            r => r.GetInt64(0), e.Uid, e.Title, e.Start.Ticks, e.End.Ticks, e.AllDay ? 1 : 0, e.Location, e.Notes)[0];
    }

    public static void DeleteEvent(long id) => Run("DELETE FROM events WHERE id=$1", id);

    // ---------- small things ----------

    public static string? Get(string key) => Scalar("SELECT value FROM kv WHERE key=$1", key) as string;
    public static void Set(string key, string value) => Run("INSERT OR REPLACE INTO kv(key, value) VALUES($1,$2)", key, value);

    public static HashSet<string> PopSeen(string account) => [.. Query("SELECT uidl FROM pop_seen WHERE account=$1", r => r.GetString(0), account)];
    public static void AddPopSeen(string account, string uidl) => Run("INSERT OR IGNORE INTO pop_seen(account, uidl) VALUES($1,$2)", account, uidl);
}

