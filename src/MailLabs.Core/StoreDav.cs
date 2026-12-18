using Microsoft.Data.Sqlite;

namespace MailLabs;

/// <summary>
/// Repeating events and CalDAV / CardDAV sync in the cache. Events and contacts say which calendar or address book
/// they are in ("local" = this computer only); those from a server also keep where they are there (href), their
/// version (etag), the text the server sent (raw), and a counter of local changes not yet uploaded (dirty).
/// </summary>
public static partial class Store
{
    /// <summary>A change was made to something on a server: <see cref="DavSync"/> uploads it soon.</summary>
    public static event Action? DavDirty;

    const string EventCols = "id, uid, title, start, end, allday, location, notes, calendar, rrule, exdates, tzid, href, etag, raw, dirty, alarm, organizer, attendees, seq";
    const string ContactCols = "id, name, email, phone, notes, uses, book, uid, href, etag, raw, dirty, company, address, birthday, labels";

    static partial void InitDav(SqliteConnection c)
    {
        // The first tables kept one event per UID and one contact per address in the whole cache; a server's calendars
        // and address books need them per collection, which SQLite can only change by copying the table once.
        if (!Query(c, "SELECT name FROM pragma_table_info('events')", r => r.GetString(0)).Contains("calendar"))
            Atomically(c, """
                CREATE TABLE events_v2(id INTEGER PRIMARY KEY, uid TEXT NOT NULL, title TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL,
                    allday INTEGER NOT NULL, location TEXT NOT NULL, notes TEXT NOT NULL, calendar TEXT NOT NULL DEFAULT 'local',
                    rrule TEXT NOT NULL DEFAULT '', exdates TEXT NOT NULL DEFAULT '', tzid TEXT NOT NULL DEFAULT '', href TEXT NOT NULL DEFAULT '',
                    etag TEXT NOT NULL DEFAULT '', raw TEXT NOT NULL DEFAULT '', dirty INTEGER NOT NULL DEFAULT 0, UNIQUE(calendar, uid));
                INSERT INTO events_v2(id, uid, title, start, end, allday, location, notes) SELECT id, uid, title, start, end, allday, location, notes FROM events;
                DROP TABLE events;
                ALTER TABLE events_v2 RENAME TO events;
                CREATE INDEX events_start ON events(start);
                CREATE INDEX events_href ON events(calendar, href);
                """);
        if (!Query(c, "SELECT name FROM pragma_table_info('contacts')", r => r.GetString(0)).Contains("book"))
            Atomically(c, """
                CREATE TABLE contacts_v2(id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL COLLATE NOCASE,
                    phone TEXT NOT NULL DEFAULT '', notes TEXT NOT NULL DEFAULT '', uses INTEGER NOT NULL DEFAULT 0,
                    book TEXT NOT NULL DEFAULT 'local', uid TEXT NOT NULL DEFAULT '', href TEXT NOT NULL DEFAULT '', etag TEXT NOT NULL DEFAULT '',
                    raw TEXT NOT NULL DEFAULT '', dirty INTEGER NOT NULL DEFAULT 0);
                INSERT INTO contacts_v2(id, name, email, phone, notes, uses) SELECT id, name, email, phone, notes, uses FROM contacts;
                DROP TABLE contacts;
                ALTER TABLE contacts_v2 RENAME TO contacts;
                CREATE UNIQUE INDEX contacts_local_email ON contacts(email) WHERE book='local';
                CREATE INDEX contacts_href ON contacts(book, href);
                """);
        Exec(c, """
            CREATE TABLE IF NOT EXISTS event_overrides(series INTEGER NOT NULL, recur INTEGER NOT NULL, title TEXT NOT NULL, start INTEGER NOT NULL,
                end INTEGER NOT NULL, allday INTEGER NOT NULL, location TEXT NOT NULL, notes TEXT NOT NULL, PRIMARY KEY(series, recur)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS dav_collections(id TEXT PRIMARY KEY, account TEXT NOT NULL, kind TEXT NOT NULL, url TEXT NOT NULL,
                name TEXT NOT NULL, color TEXT NOT NULL DEFAULT '', readonly INTEGER NOT NULL DEFAULT 0, enabled INTEGER NOT NULL DEFAULT 1,
                components TEXT NOT NULL DEFAULT '', ctag TEXT NOT NULL DEFAULT '', token TEXT NOT NULL DEFAULT '', synced INTEGER NOT NULL DEFAULT 0,
                error TEXT NOT NULL DEFAULT '', UNIQUE(account, url)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS dav_deleted(collection TEXT NOT NULL, href TEXT NOT NULL, etag TEXT NOT NULL, PRIMARY KEY(collection, href)) WITHOUT ROWID;
            """);
        InitDavTasks(c);
        // Reminders, meetings, task priority and repeat, contacts' company, address and birthday came later.
        void Add(string table, string col, string type)
        {
            if (!Query(c, $"SELECT name FROM pragma_table_info('{table}')", r => r.GetString(0)).Contains(col)) Exec(c, $"ALTER TABLE {table} ADD COLUMN {col} {type}");
        }
        Add("events", "alarm", "INTEGER");
        Add("events", "organizer", "TEXT NOT NULL DEFAULT ''");
        Add("events", "attendees", "TEXT NOT NULL DEFAULT ''");
        Add("events", "seq", "INTEGER NOT NULL DEFAULT 0");
        Add("tasks", "priority", "INTEGER NOT NULL DEFAULT 0");
        Add("tasks", "rrule", "TEXT NOT NULL DEFAULT ''");
        Add("tasks", "msgid", "TEXT NOT NULL DEFAULT ''");
        Add("contacts", "company", "TEXT NOT NULL DEFAULT ''");
        Add("contacts", "address", "TEXT NOT NULL DEFAULT ''");
        Add("contacts", "birthday", "TEXT NOT NULL DEFAULT ''");
        Add("contacts", "labels", "TEXT NOT NULL DEFAULT ''");
    }

    /// <summary>The people invited, one a line: status, address, name.</summary>
    static string People(List<Attendee> list) => string.Join("\n", list.Select(a => a.Status + "\t" + a.Email + "\t" + a.Name.Replace("\n", " ").Replace("\t", " ")));
    static List<Attendee> People(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Split('\t')).Where(p => p.Length == 3).Select(p => new Attendee(p[1], p[2], p[0])).ToList();

    // Tasks came first as this computer's only; a CalDAV task list (VTODO) needs where each one is on the server.
    static void InitDavTasks(SqliteConnection c)
    {
        var cols = Query(c, "SELECT name FROM pragma_table_info('tasks')", r => r.GetString(0));
        if (cols.Contains("list")) return;
        Atomically(c, """
            ALTER TABLE tasks ADD COLUMN list TEXT NOT NULL DEFAULT 'local';
            ALTER TABLE tasks ADD COLUMN uid TEXT NOT NULL DEFAULT '';
            ALTER TABLE tasks ADD COLUMN href TEXT NOT NULL DEFAULT '';
            ALTER TABLE tasks ADD COLUMN etag TEXT NOT NULL DEFAULT '';
            ALTER TABLE tasks ADD COLUMN raw TEXT NOT NULL DEFAULT '';
            ALTER TABLE tasks ADD COLUMN dirty INTEGER NOT NULL DEFAULT 0;
            UPDATE tasks SET uid = lower(hex(randomblob(16)));
            CREATE INDEX tasks_href ON tasks(list, href);
            """);
    }

    static void Atomically(SqliteConnection c, string sql)
    {
        try { Exec(c, "BEGIN;\n" + sql + "\nCOMMIT;"); }
        catch (SqliteException)
        {
            if (SQLitePCL.raw.sqlite3_get_autocommit(c.Handle) == 0) Exec(c, "ROLLBACK");
            throw;
        }
    }

    static CalEvent ReadEvent(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Uid = r.GetString(1), Title = r.GetString(2), Start = new DateTime(r.GetInt64(3)), End = new DateTime(r.GetInt64(4)),
        AllDay = r.GetInt64(5) != 0, Location = r.GetString(6), Notes = r.GetString(7), Calendar = r.GetString(8), Rule = r.GetString(9),
        ExDates = r.GetString(10).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => new DateTime(long.Parse(t, System.Globalization.CultureInfo.InvariantCulture))).ToList(),
        TimeZone = r.GetString(11), Href = r.GetString(12), ETag = r.GetString(13), Raw = r.GetString(14), Dirty = r.GetInt64(15) > 0,
        Alarm = r.IsDBNull(16) ? null : r.GetInt32(16), Organizer = r.GetString(17), Attendees = People(r.GetString(18)), Sequence = r.GetInt32(19),
    };

    static string Ticks(IEnumerable<DateTime> dates) => string.Join(' ', dates.Distinct().Order().Select(d => d.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    static Contact ReadContact(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Name = r.GetString(1), Email = r.GetString(2), Phone = r.GetString(3), Notes = r.GetString(4), Uses = r.GetInt32(5),
        Book = r.GetString(6), Uid = r.GetString(7), Href = r.GetString(8), ETag = r.GetString(9), Raw = r.GetString(10), Dirty = r.GetInt64(11) > 0,
        Company = r.GetString(12), Address = r.GetString(13), Birthday = r.GetString(14), Labels = r.GetString(15),
    };

    // ---------- repeating events ----------

    /// <summary>
    /// What the calendar shows between two local times: single events and each occurrence of repeating ones, with the
    /// calendar's colour. <paramref name="search"/> keeps only events whose title, place or notes have those words
    /// (diacritics ignored), picked before a series is unrolled, so a search over years stays quick.
    /// </summary>
    public static List<CalEvent> Occurrences(DateTime from, DateTime to, string search = "")
    {
        using var c = Open();
        var list = Query(c, $"SELECT {EventCols} FROM events WHERE start < $2 AND (rrule <> '' OR end >= $1)", ReadEvent, from.Ticks, to.Ticks);
        var words = Fold(search.Trim());
        bool Has(CalEvent e) => words.Length == 0 || Fold(e.Title + " " + e.Location + " " + e.Notes).Contains(words, StringComparison.OrdinalIgnoreCase);
        if (words.Length > 0) list = list.Where(Has).ToList();
        LoadOverrides(c, list);
        var colors = Query(c, "SELECT id, color FROM dav_collections", r => (Id: r.GetString(0), Color: r.GetString(1))).ToDictionary(x => x.Id, x => x.Color);
        var shown = list.SelectMany(e => Recurrence.Occurrences(e, from, to)).ToList();
        foreach (var e in shown) e.Color = colors.GetValueOrDefault(e.Calendar, "");
        shown.AddRange(Birthdays(c, from, to).Where(Has));
        return shown.OrderByDescending(e => e.AllDay).ThenBy(e => e.Start).ToList();
    }

    /// <summary>Contacts' birthdays as all-day events (read-only, in no calendar of their own).</summary>
    static IEnumerable<CalEvent> Birthdays(SqliteConnection c, DateTime from, DateTime to)
    {
        foreach (var (id, name, bday) in Query(c, "SELECT id, CASE WHEN name<>'' THEN name ELSE email END, birthday FROM contacts WHERE birthday<>''", r => (r.GetInt64(0), r.GetString(1), r.GetString(2))))
        {
            if (!int.TryParse(bday[^5..^3], out var m) || !int.TryParse(bday[^2..], out var d) || m is < 1 or > 12 || d is < 1 or > 31) continue;
            for (int y = from.Year; y <= to.Year; y++)
            {
                var at = new DateTime(y, m, Math.Min(d, DateTime.DaysInMonth(y, m)));
                if (at < from.Date || at >= to) continue;
                yield return new CalEvent { Uid = "birthday-" + id, Title = Strings.T("Birthday: {0}", name), Start = at, End = at.AddDays(1), AllDay = true, Calendar = Birthday };
            }
        }
    }

    /// <summary>The calendar birthdays are shown in: no one edits them there (the contact holds them).</summary>
    public const string Birthday = "birthdays";

    /// <summary>The event with that UID in any calendar (an invitation already answered, a meeting being replied to); null when there's none.</summary>
    public static CalEvent? EventByUid(string uid)
    {
        using var c = Open();
        var list = Query(c, $"SELECT {EventCols} FROM events WHERE uid=$1 LIMIT 1", ReadEvent, uid);
        LoadOverrides(c, list);
        return list.FirstOrDefault();
    }

    /// <summary>One event (a series as stored, with its changed occurrences), or null when it's gone.</summary>
    public static CalEvent? Event(long id)
    {
        using var c = Open();
        var list = Query(c, $"SELECT {EventCols} FROM events WHERE id=$1", ReadEvent, id);
        LoadOverrides(c, list);
        return list.FirstOrDefault();
    }

    static void LoadOverrides(SqliteConnection c, List<CalEvent> events)
    {
        foreach (var e in events.Where(e => e.Repeats))
            e.Overrides = Query(c, "SELECT recur, title, start, end, allday, location, notes FROM event_overrides WHERE series=$1 ORDER BY recur", r => new CalEvent
            {
                Uid = e.Uid, OccurrenceStart = new DateTime(r.GetInt64(0)), Title = r.GetString(1), Start = new DateTime(r.GetInt64(2)),
                End = new DateTime(r.GetInt64(3)), AllDay = r.GetInt64(4) != 0, Location = r.GetString(5), Notes = r.GetString(6), Calendar = e.Calendar,
            }, e.Id);
    }

    static void SaveOverrides(SqliteConnection c, CalEvent e)
    {
        Exec(c, "DELETE FROM event_overrides WHERE series=$1", e.Id);
        foreach (var o in e.Overrides ?? [])
            if (o.OccurrenceStart is { } slot)
                Exec(c, "INSERT OR REPLACE INTO event_overrides(series, recur, title, start, end, allday, location, notes) VALUES($1,$2,$3,$4,$5,$6,$7,$8)",
                    e.Id, slot.Ticks, o.Title, o.Start.Ticks, o.End.Ticks, o.AllDay ? 1 : 0, o.Location, o.Notes);
    }

    /// <summary>
    /// "All events" after editing one occurrence: its title, place, notes, repeat rule and calendar go to the series,
    /// and moving it moves the whole series by as much (skipped and changed occurrences move with it).
    /// </summary>
    public static void SaveSeries(CalEvent occurrence)
    {
        if (Event(occurrence.Id) is not { } m) return;
        var delta = occurrence.Start - (occurrence.OccurrenceStart ?? m.Start);
        if (delta != TimeSpan.Zero)
        {
            m.Start += delta;
            m.ExDates = m.ExDates.Select(x => x + delta).ToList();
            foreach (var o in m.Overrides ?? []) o.OccurrenceStart += delta;
        }
        m.End = m.Start + (occurrence.End - occurrence.Start);
        m.Title = occurrence.Title; m.Location = occurrence.Location; m.Notes = occurrence.Notes; m.AllDay = occurrence.AllDay;
        m.Rule = occurrence.Rule; m.Calendar = occurrence.Calendar;
        m.Alarm = occurrence.Alarm; m.Organizer = occurrence.Organizer; m.Attendees = occurrence.Attendees; m.Sequence = occurrence.Sequence;
        SaveEvent(m);
        occurrence.Id = m.Id;
    }

    /// <summary>"This event" after editing one occurrence: only it changes (RECURRENCE-ID), the rest of the series stays.</summary>
    public static void SaveOccurrence(CalEvent occurrence)
    {
        if (Event(occurrence.Id) is not { } m) return;
        if (!m.Repeats || occurrence.OccurrenceStart is not { } slot) { occurrence.OccurrenceStart = null; SaveEvent(occurrence); return; }
        var changed = new CalEvent
        {
            Uid = m.Uid, OccurrenceStart = slot, Title = occurrence.Title, Start = occurrence.Start, End = occurrence.End,
            AllDay = occurrence.AllDay, Location = occurrence.Location, Notes = occurrence.Notes,
        };
        m.Overrides = [.. (m.Overrides ?? []).Where(o => o.OccurrenceStart != slot), changed];
        SaveEvent(m);
    }

    /// <summary>"This event" on Delete: the occurrence is left out of its series (EXDATE). A single event is deleted.</summary>
    public static void DeleteOccurrence(CalEvent occurrence)
    {
        if (Event(occurrence.Id) is not { } m) return;
        if (!m.Repeats || occurrence.OccurrenceStart is not { } slot) { DeleteEvent(m.Id); return; }
        if (!m.ExDates.Contains(slot)) m.ExDates.Add(slot);
        m.Overrides = (m.Overrides ?? []).Where(o => o.OccurrenceStart != slot).ToList();
        SaveEvent(m);
    }

    /// <summary>Before saving an event into another calendar: the old one loses it (on a server, by a DELETE at the next sync).</summary>
    static void LeaveCalendar(SqliteConnection c, CalEvent e)
    {
        if (e.Id == 0) return;
        var row = Query(c, "SELECT calendar, href, etag FROM events WHERE id=$1", r => (Cal: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), e.Id).FirstOrDefault();
        if (row.Cal is null || row.Cal == e.Calendar) return;
        if (row.Href.Length > 0) Tombstone(c, row.Cal, row.Href, row.ETag);
        Exec(c, "DELETE FROM event_overrides WHERE series=$1", e.Id);
        Exec(c, "DELETE FROM events WHERE id=$1", e.Id);
        e.Id = 0; e.Href = ""; e.ETag = "";
        e.Overrides ??= [];
    }

    /// <summary>Before deleting an event: a server's copy is deleted there at the next sync.</summary>
    static void ForgetEvent(SqliteConnection c, long id)
    {
        var row = Query(c, "SELECT calendar, href, etag FROM events WHERE id=$1", r => (Cal: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), id).FirstOrDefault();
        if (row.Href is { Length: > 0 }) Tombstone(c, row.Cal, row.Href, row.ETag);
        Exec(c, "DELETE FROM event_overrides WHERE series=$1", id);
    }

    static void LeaveBook(SqliteConnection c, Contact k)
    {
        if (k.Id == 0) return;
        var row = Query(c, "SELECT book, href, etag FROM contacts WHERE id=$1", r => (Book: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), k.Id).FirstOrDefault();
        if (row.Book is null || row.Book == k.Book) return;
        if (row.Href.Length > 0) Tombstone(c, row.Book, row.Href, row.ETag);
        Exec(c, "DELETE FROM contacts WHERE id=$1", k.Id);
        k.Id = 0; k.Href = ""; k.ETag = "";
    }

    static void ForgetContact(SqliteConnection c, long id)
    {
        var row = Query(c, "SELECT book, href, etag FROM contacts WHERE id=$1", r => (Book: r.GetString(0), Href: r.GetString(1), ETag: r.GetString(2)), id).FirstOrDefault();
        if (row.Href is { Length: > 0 }) Tombstone(c, row.Book, row.Href, row.ETag);
    }

    static void Tombstone(SqliteConnection c, string collection, string href, string etag)
    {
        Exec(c, "INSERT OR REPLACE INTO dav_deleted(collection, href, etag) VALUES($1,$2,$3)", collection, href, etag);
        DavDirty?.Invoke();
    }

    // ---------- what DavSync reads and writes ----------

    internal sealed record DavRow(long Id, string Href, string ETag, long Dirty);

    /// <summary>Which table: events, contacts or tasks (a calendar collection holds both events and tasks).</summary>
    internal enum DavKind { Events, Contacts, Tasks }
    static (string Table, string Col) Of(bool events) => Of(events ? DavKind.Events : DavKind.Contacts);
    static (string Table, string Col) Of(DavKind k) => k switch { DavKind.Events => ("events", "calendar"), DavKind.Contacts => ("contacts", "book"), _ => ("tasks", "list") };

    internal static List<DavRow> DavRows(DavKind kind, string collection)
    {
        var (t, col) = Of(kind);
        return Query($"SELECT id, href, etag, dirty FROM {t} WHERE {col}=$1", r => new DavRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3)), collection);
    }

    internal static List<CalEvent> DirtyEvents(string calendar)
    {
        using var c = Open();
        var list = Query(c, $"SELECT {EventCols} FROM events WHERE calendar=$1 AND dirty > 0", ReadEvent, calendar);
        LoadOverrides(c, list);
        return list;
    }

    internal static List<TaskItem> DirtyTasks(string list) => Query($"SELECT {TaskCols} FROM tasks WHERE list=$1 AND dirty > 0", ReadTask, list);

    internal static void KeepOnThisComputer(TaskItem t) =>
        SaveTask(new TaskItem { Title = t.Title, Due = t.Due, Done = t.Done, Notes = t.Notes, Priority = t.Priority, Rule = t.Rule, MsgId = t.MsgId });

    /// <summary>A task as the server has it now; one changed here meanwhile is left for its upload.</summary>
    internal static void PutServerTask(string list, string href, string etag, string raw, TaskItem t)
    {
        using var c = Open();
        var rows = Query(c, "SELECT id, dirty FROM tasks WHERE list=$1 AND href=$2", r => (Id: r.GetInt64(0), Dirty: r.GetInt64(1)), list, href);
        if (rows.Any(r => r.Dirty > 0)) return;
        object? due = t.Due?.Ticks;
        if (rows.Count > 0)
            Exec(c, "UPDATE tasks SET title=$2, due=$3, done=$4, notes=$5, uid=$6, etag=$7, raw=$8, dirty=0, priority=$9, rrule=$10 WHERE id=$1",
                rows[0].Id, t.Title, due, t.Done ? 1 : 0, t.Notes, t.Uid, etag, raw, t.Priority, t.Rule);
        else
            Exec(c, "INSERT INTO tasks(title, due, done, notes, created, list, uid, href, etag, raw, priority, rrule) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
                t.Title, due, t.Done ? 1 : 0, t.Notes, DateTime.Now.Ticks, list, t.Uid, href, etag, raw, t.Priority, t.Rule);
    }

    internal static List<Contact> DirtyContacts(string book) => Query($"SELECT {ContactCols} FROM contacts WHERE book=$1 AND dirty > 0", ReadContact, book);

    /// <summary>An upload went through: where it is and its version now. A change made meanwhile (dirty moved on) still waits.</summary>
    internal static void DavUploaded(DavKind kind, long id, long dirty, string href, string etag, string raw)
    {
        var (t, _) = Of(kind);
        Run($"UPDATE {t} SET href=$2, etag=$3, raw=$4, dirty=CASE WHEN dirty=$5 THEN 0 ELSE dirty END WHERE id=$1", id, href, etag, raw, dirty);
    }

    /// <summary>The server refused a local change: forget it and take the server's version at the next download.</summary>
    internal static void DavDiscard(DavKind kind, long id)
    {
        var (t, _) = Of(kind);
        Run($"UPDATE {t} SET dirty=0, etag='' WHERE id=$1", id);
    }

    /// <summary>A local change the server didn't take, kept on this computer so it isn't lost.</summary>
    internal static void KeepOnThisComputer(CalEvent e)
    {
        var copy = e.Clone();
        copy.Id = 0; copy.Calendar = "local"; copy.Uid = Guid.NewGuid().ToString(); copy.Href = ""; copy.ETag = ""; copy.Raw = "";
        copy.Overrides = e.Overrides?.Select(o => { var x = o.Clone(); x.Uid = copy.Uid; return x; }).ToList();
        SaveEvent(copy);
    }

    internal static void KeepOnThisComputer(Contact k) =>
        SaveContact(new Contact { Name = k.Name, Email = k.Email, Phone = k.Phone, Notes = k.Notes, Company = k.Company, Address = k.Address, Birthday = k.Birthday, Labels = k.Labels, Raw = k.Raw, Uid = Guid.NewGuid().ToString() });

    /// <summary>A resource as the server has it now. A row changed here since (dirty) is left alone: its upload finds the clash.</summary>
    internal static void PutServerEvent(string calendar, string href, string etag, string raw, CalEvent e)
    {
        using var c = Open();
        var rows = Query(c, "SELECT id, uid, dirty FROM events WHERE calendar=$1 AND href=$2", r => (Id: r.GetInt64(0), Uid: r.GetString(1), Dirty: r.GetInt64(2)), calendar, href);
        if (rows.Any(r => r.Dirty > 0)) return;
        foreach (var r in rows.Where(r => r.Uid != e.Uid)) { Exec(c, "DELETE FROM event_overrides WHERE series=$1", r.Id); Exec(c, "DELETE FROM events WHERE id=$1", r.Id); }
        e.Id = Query(c, """
            INSERT INTO events(uid, title, start, end, allday, location, notes, calendar, rrule, exdates, tzid, href, etag, raw, dirty, alarm, organizer, attendees, seq)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,0,$15,$16,$17,$18)
            ON CONFLICT(calendar, uid) DO UPDATE SET title=$2, start=$3, end=$4, allday=$5, location=$6, notes=$7, rrule=$9, exdates=$10, tzid=$11,
                href=$12, etag=$13, raw=$14, dirty=0, alarm=$15, organizer=$16, attendees=$17, seq=$18
            RETURNING id
            """, r => r.GetInt64(0), e.Uid, e.Title, e.Start.Ticks, e.End.Ticks, e.AllDay ? 1 : 0, e.Location, e.Notes, calendar, e.Rule, Ticks(e.ExDates), e.TimeZone, href, etag, raw,
            e.Alarm ?? -1, e.Organizer, People(e.Attendees), e.Sequence)[0];
        e.Overrides ??= [];
        SaveOverrides(c, e);
    }

    internal static void PutServerContact(string book, string href, string etag, string raw, Contact k)
    {
        using var c = Open();
        var rows = Query(c, "SELECT id, dirty FROM contacts WHERE book=$1 AND href=$2", r => (Id: r.GetInt64(0), Dirty: r.GetInt64(1)), book, href);
        if (rows.Any(r => r.Dirty > 0)) return;
        if (rows.Count > 0)
            Exec(c, "UPDATE contacts SET name=$2, email=$3, phone=$4, notes=$5, uid=$6, etag=$7, raw=$8, dirty=0, company=$9, address=$10, birthday=$11, labels=$12 WHERE id=$1",
                rows[0].Id, k.Name, k.Email, k.Phone, k.Notes, k.Uid, etag, raw, k.Company, k.Address, k.Birthday, k.Labels);
        else
            Exec(c, "INSERT INTO contacts(name, email, phone, notes, book, uid, href, etag, raw, company, address, birthday, labels) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)",
                k.Name, k.Email, k.Phone, k.Notes, book, k.Uid, href, etag, raw, k.Company, k.Address, k.Birthday, k.Labels);
        Avatars.Forget();
    }

    /// <summary>Gone from the server. Changed here meanwhile: kept on this computer instead of lost.</summary>
    internal static void DavRemove(DavKind kind, string collection, string href)
    {
        var (t, col) = Of(kind);
        using var c = Open();
        foreach (var (id, dirty) in Query(c, $"SELECT id, dirty FROM {t} WHERE {col}=$1 AND href=$2", r => (r.GetInt64(0), r.GetInt64(1)), collection, href))
        {
            if (dirty > 0) { Exec(c, $"UPDATE OR REPLACE {t} SET {col}='local', href='', etag='', raw='', dirty=0 WHERE id=$1", id); continue; }
            if (kind == DavKind.Events) Exec(c, "DELETE FROM event_overrides WHERE series=$1", id);
            Exec(c, $"DELETE FROM {t} WHERE id=$1", id);
        }
    }

    /// <summary>A new item the server wouldn't take: it stays, on this computer.</summary>
    internal static void MoveToThisComputer(DavKind kind, long id)
    {
        var (t, col) = Of(kind);
        Run($"UPDATE OR REPLACE {t} SET {col}='local', href='', etag='', raw='', dirty=0 WHERE id=$1", id);
    }

    internal static List<(string Href, string ETag)> DavDeleted(string collection) =>
        Query("SELECT href, etag FROM dav_deleted WHERE collection=$1", r => (r.GetString(0), r.GetString(1)), collection);

    internal static void DavUndelete(string collection, string href) => Run("DELETE FROM dav_deleted WHERE collection=$1 AND href=$2", collection, href);

    // ---------- collections ----------

    static DavCollection ReadCollection(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6) != 0, r.GetInt64(7) != 0, r.GetString(8), r.GetString(9), r.GetString(10), r.GetInt64(11) == 0 ? null : new DateTime(r.GetInt64(11)), r.GetString(12));

    internal static List<DavCollection> DavCollections(string? account = null) => Query(
        "SELECT id, account, kind, url, name, color, readonly, enabled, components, ctag, token, synced, error FROM dav_collections WHERE $1 IS NULL OR account=$1 ORDER BY kind, name COLLATE NOCASE",
        ReadCollection, account);

    /// <summary>
    /// The collections found on an account's server, per kind ("calendar", "contacts") that could be listed. New ones
    /// come in switched on; known ones keep their switch and colour; ones the server no longer has go, with their items.
    /// </summary>
    internal static void SaveDavCollections(string account, IReadOnlyCollection<string> listedKinds, IEnumerable<(string Kind, Dav.Found F)> found)
    {
        var known = DavCollections(account);
        var seen = new HashSet<string>();
        using (var c = Open())
            foreach (var (kind, f) in found)
            {
                var id = known.FirstOrDefault(k => k.Url == f.Url)?.Id ?? Guid.NewGuid().ToString("N");
                seen.Add(id);
                Exec(c, """
                    INSERT INTO dav_collections(id, account, kind, url, name, color, readonly, components) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                    ON CONFLICT(id) DO UPDATE SET name=$5, readonly=$7, components=$8, color=CASE WHEN color='' THEN $6 ELSE color END
                    """, id, account, kind, f.Url, f.Name, f.Color, f.ReadOnly ? 1 : 0, f.Components);
            }
        foreach (var gone in known.Where(k => listedKinds.Contains(k.Kind) && !seen.Contains(k.Id))) DeleteDavCollection(gone.Id);
    }

    internal static void SetDavState(string id, string ctag, string token, string error, bool synced) =>
        Run("UPDATE dav_collections SET ctag=$2, token=$3, error=$4, synced=CASE WHEN $5 THEN $6 ELSE synced END WHERE id=$1", id, ctag, token, error, synced, DateTime.Now.Ticks);

    internal static void SetDavError(string id, string error) => Run("UPDATE dav_collections SET error=$2 WHERE id=$1", id, error);

    internal static void SetDavCollection(string id, bool? enabled, string? color)
    {
        if (enabled is { } on) Run("UPDATE dav_collections SET enabled=$2 WHERE id=$1", id, on ? 1 : 0);
        if (color is not null) Run("UPDATE dav_collections SET color=$2 WHERE id=$1", id, color);
    }

    /// <summary>Its events or contacts leave this computer (the server keeps them) and the next sync starts from scratch.</summary>
    internal static void ClearDavCollection(string id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM event_overrides WHERE series IN (SELECT id FROM events WHERE calendar=$1)", id);
        Exec(c, "DELETE FROM events WHERE calendar=$1", id);
        Exec(c, "DELETE FROM contacts WHERE book=$1", id);
        Exec(c, "DELETE FROM tasks WHERE list=$1", id);
        Exec(c, "DELETE FROM dav_deleted WHERE collection=$1", id);
        Exec(c, "UPDATE dav_collections SET ctag='', token='', synced=0, error='' WHERE id=$1", id);
    }

    internal static void DeleteDavCollection(string id)
    {
        ClearDavCollection(id);
        Run("DELETE FROM dav_collections WHERE id=$1", id);
    }
}
