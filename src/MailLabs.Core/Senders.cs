namespace MailLabs;

public enum SenderSort { Count, Unread, Size, Newest, Name }

/// <summary>One sender in the cleanup view. Newsletter: some of their mail is a mailing list's (List-Unsubscribe, List-Id or bulk).</summary>
public sealed record SenderStat(string Address, string Name, int Count, int Unread, long Size, DateTimeOffset Newest, bool Newsletter, bool Blocked);

/// <summary>Everything known about one address, for the contact pane.</summary>
public sealed record ContactProfile(string Address, string Name, Contact? Contact, DateTimeOffset? First, DateTimeOffset? Last,
    int Received, int Sent, List<Msg> Recent, List<AttachmentRow> Attachments, bool Blocked, bool Allowed, int Held);

/// <summary>Mail grouped by who sent it, and what can be done to all of it at once.</summary>
public static class Senders
{
    /// <summary>The view's name in the folder tree.</summary>
    public const string ViewName = /*T*/ "Senders";

    /// <summary>Where a sender's mail is counted: every folder but Sent, Drafts, Trash, Spam (and Gmail's All Mail / Starred copies).</summary>
    const string Counted = "f.role NOT IN ('sent','drafts','trash','spam','all','flagged')";

    /// <summary>Senders by how much mail they left here, in every account or one.</summary>
    public static List<SenderStat> List(string? account = null, SenderSort sort = SenderSort.Count, int limit = 2000)
    {
        var order = sort switch
        {
            SenderSort.Unread => "unread DESC, n DESC", SenderSort.Size => "bytes DESC", SenderSort.Newest => "newest DESC",
            SenderSort.Name => "CASE WHEN name='' THEN addr ELSE name END COLLATE NOCASE", _ => "n DESC, newest DESC",
        };
        // from_name, max(date): SQLite takes the bare column from the newest row, so the name is the one used last.
        var rows = Store.Query($"""
            SELECT m.from_addr AS addr, m.from_name AS name, max(m.date) AS newest, count(*) AS n, sum((m.flags & 1)=0) AS unread,
                   sum(m.size) AS bytes, max(m.category=1) AS news
            FROM messages m JOIN folders f ON f.id=m.folder
            WHERE {Counted} AND m.from_addr<>'' AND ($1 IS NULL OR f.account=$1)
            GROUP BY m.from_addr COLLATE NOCASE ORDER BY {order} LIMIT $2
            """, r => new SenderStat(r.GetString(0), r.GetString(1), r.GetInt32(3), r.GetInt32(4), r.GetInt64(5),
                DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)), r.GetInt64(6) != 0, MailTools.IsBlocked(r.GetString(0))), account, limit);
        return rows;
    }

    /// <summary>A sender's mail where it is counted (see List), newest first: what Delete/Archive/MarkRead act on.</summary>
    public static List<Msg> Messages(string addr, string? account = null) =>
        Store.MessagesWhere($"m.from_addr=$1 COLLATE NOCASE AND {Counted} AND ($2 IS NULL OR f.account=$2)", 100_000, addr.Trim(), account);

    /// <summary>
    /// To Trash through Mailer.Delete, as the Delete key does: where an account has no Trash, that is for good, so the
    /// window asks first (Messages, then Mailer.Delete) when it matters. Returns the messages, for the window to drop from its list.
    /// </summary>
    public static List<Msg> Delete(string addr, string? account = null) { var l = Messages(addr, account); Mailer.Delete(l); return l; }

    /// <summary>To each account's Archive; mail already there, or in accounts without one, stays.</summary>
    public static List<Msg> Archive(string addr, string? account = null) { var l = Messages(addr, account); _ = Mailer.Archive(l); return l; }

    public static void MarkRead(string addr, string? account = null) => Mailer.SetFlag(Messages(addr, account), MF.Seen, true);

    /// <summary>Unsubscribes using their newest message (Outbox.Unsubscribe: one-click, by mail, or their page). Null when there is no message or it can't be downloaded.</summary>
    public static async Task<string?> Unsubscribe(string addr, string? account = null)
    {
        var newest = await Task.Run(() => Messages(addr, account).FirstOrDefault());
        if (newest is null || Mailer.AccountOf(newest.Folder) is not { } a || await Mailer.LoadBody(newest) is not { } mime) return null;
        return await Outbox.Unsubscribe(a, mime);
    }

    /// <summary>
    /// Blocks an address or "@domain": its new mail goes to Trash (or Spam, Settings.BlockedToSpam), and with
    /// <paramref name="existing"/> so does the mail already here. Leaves the Screener's allowed list. The caller saves Settings.
    /// </summary>
    public static void Block(string entry, bool existing = true)
    {
        entry = entry.Trim();
        if (entry.Length == 0) return;
        if (!Mailer.S.Blocked.Contains(entry, StringComparer.OrdinalIgnoreCase)) Mailer.S.Blocked.Add(entry);
        Mailer.S.ScreenerAllowed.RemoveAll(x => x.Equals(entry, StringComparison.OrdinalIgnoreCase));
        if (existing)
        {
            var mail = entry.StartsWith('@')
                ? Store.MessagesWhere($"m.from_addr LIKE $1 AND {Counted}", 100_000, "%" + entry).Where(m => MailTools.Covers(entry, m.FromAddr)).ToList()
                : Messages(entry);
            foreach (var g in mail.GroupBy(m => Store.Folder(m.Folder)?.Account ?? "")) if (g.Key.Length > 0) MailTools.Bin(g.Key, g.ToList());
        }
        Screener.Release(entry);
    }

    public static void Unblock(string entry) => Mailer.S.Blocked.RemoveAll(x => x.Equals(entry.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The contact pane for an address: who, since when, how much each way, the latest conversations, files exchanged, Screener state.</summary>
    public static ContactProfile Profile(string addr, int recent = 10)
    {
        addr = addr.Trim();
        var contact = Store.Query("SELECT id, name, email, phone, notes, uses FROM contacts WHERE email=$1",
            r => new Contact { Id = r.GetInt64(0), Name = r.GetString(1), Email = r.GetString(2), Phone = r.GetString(3), Notes = r.GetString(4), Uses = r.GetInt32(5) }, addr).FirstOrDefault();
        // Mail from them anywhere but Sent, and mail to them in Sent: by address inside To/Cc, which hold "Name <addr>, …".
        const string FromThem = "m.from_addr=$1 COLLATE NOCASE AND f.role NOT IN ('sent','drafts')";
        const string ToThem = "f.role='sent' AND (instr(lower(m.to_addr), lower($1)) > 0 OR instr(lower(m.cc), lower($1)) > 0)";
        var stats = Store.Query($"SELECT sum({FromThem}), sum({ToThem}), min(m.date), max(m.date), (SELECT from_name FROM messages WHERE from_addr=$1 COLLATE NOCASE AND from_name<>'' ORDER BY date DESC LIMIT 1) FROM messages m JOIN folders f ON f.id=m.folder WHERE ({FromThem}) OR ({ToThem})",
            r => (Received: r.IsDBNull(0) ? 0 : r.GetInt32(0), Sent: r.IsDBNull(1) ? 0 : r.GetInt32(1),
                  First: r.IsDBNull(2) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)),
                  Last: r.IsDBNull(3) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(3)), Name: r.IsDBNull(4) ? "" : r.GetString(4)), addr)[0];
        var threads = Store.MessagesWhere($"({FromThem}) OR ({ToThem})", 500, addr)
            .GroupBy(m => m.Thread.Length > 0 ? m.Thread : m.MessageId).Select(g => g.First()).Take(recent).ToList();
        var held = Store.Scalar("SELECT count(*) FROM held h JOIN messages m ON m.id=h.id WHERE h.addr=$1", addr) is long n ? (int)n : 0;
        return new ContactProfile(addr, contact is { Name.Length: > 0 } ? contact.Name : stats.Name, contact, stats.First, stats.Last, stats.Received, stats.Sent,
            threads, AttachmentIndex.Find(person: addr, limit: 20), MailTools.IsBlocked(addr), MailTools.IsAllowed(addr), held);
    }
}
