namespace MailLabs;

/// <summary>
/// HEY's Screener: while it is on, new mail from someone who never wrote before waits out of the inbox (it stays in the
/// Inbox on the server) until the sender is approved or blocked. Mail already here is never held: only new arrivals
/// go through it (Mailer.Process → MailTools.Arrived).
/// </summary>
public static class Screener
{
    /// <summary>The view's name in the folder tree.</summary>
    public const string ViewName = /*T*/ "Screener";

    /// <summary>
    /// Nobody known: not one of my addresses, not allowed, not in the contacts (which hold everyone written to from here),
    /// not in Sent's recipients, not answering a conversation from Sent, and no earlier mail from them that isn't held
    /// itself. "Earlier" is a lower row id, so mail of one sender arriving together is all held.
    /// </summary>
    public static bool FirstTime(Msg msg)
    {
        var addr = msg.FromAddr.Trim();
        if (addr.Length == 0 || MailTools.IsAllowed(addr)) return false;
        if (Mailer.S.Accounts.ToArray().Any(a => a.Email.Equals(addr, StringComparison.OrdinalIgnoreCase))) return false;
        if (Store.Scalar("SELECT 1 FROM contacts WHERE email=$1", addr) is not null) return false;
        if (Store.Scalar("SELECT 1 FROM messages m JOIN folders f ON f.id=m.folder WHERE f.role='sent' AND (instr(lower(m.to_addr), lower($1)) > 0 OR instr(lower(m.cc), lower($1)) > 0) LIMIT 1", addr) is not null) return false;
        if (msg.Thread.Length > 0 && Store.Scalar("SELECT 1 FROM messages m JOIN folders f ON f.id=m.folder WHERE f.role='sent' AND (m.thread=$1 OR m.msgid=$1) LIMIT 1", msg.Thread) is not null) return false;
        return Store.Scalar("SELECT 1 FROM messages WHERE from_addr=$1 COLLATE NOCASE AND id < $2 AND id NOT IN (SELECT id FROM held) LIMIT 1", addr, msg.Id) is null;
    }

    internal static void Hold(Msg msg)
    {
        Store.Run("INSERT OR REPLACE INTO held(id, addr) VALUES($1,$2)", msg.Id, msg.FromAddr);
        Store.Touch(msg.Folder); Store.Touch(0);
    }

    public static bool IsHeld(long id) => Store.Scalar("SELECT 1 FROM held WHERE id=$1", id) is not null;

    /// <summary>The held mail, newest first (rows of messages deleted meanwhile are dropped).</summary>
    public static List<Msg> List()
    {
        Store.Run("DELETE FROM held WHERE id NOT IN (SELECT id FROM messages)");
        return Store.MessagesWhere("m.id IN (SELECT id FROM held)", 5000);
    }

    /// <summary>For the view's badge: how many messages wait.</summary>
    public static int Count() => Store.Scalar("SELECT count(*) FROM held h JOIN messages m ON m.id=h.id") is long n ? (int)n : 0;

    /// <summary>Let the sender in: allowed from now on, and their held mail goes to the inbox list. The caller saves Settings.</summary>
    public static void Approve(string addr)
    {
        if (!MailTools.IsAllowed(addr)) Mailer.S.ScreenerAllowed.Add(addr.Trim());
        Release(addr);
    }

    /// <summary>Keep the sender out: blocked from now on, and their mail (held or not) to Trash or Spam. The caller saves Settings.</summary>
    public static void Block(string addr) => Senders.Block(addr);

    internal static void Release(string addr)
    {
        var rows = Store.Query("SELECT h.id, h.addr, m.folder FROM held h JOIN messages m ON m.id=h.id", r => (Id: r.GetInt64(0), Addr: r.GetString(1), Folder: r.GetInt64(2)))
            .Where(x => MailTools.Covers(addr.Trim(), x.Addr)).ToList();
        using (var c = Store.Open())
            foreach (var x in rows) Store.Exec(c, "DELETE FROM held WHERE id=$1", x.Id);
        foreach (var f in rows.Select(x => x.Folder).Distinct()) Store.Touch(f);
        Store.Touch(0);
        // Mail let in now is new to the user, and to Cron Labs' "new mail" trigger: an invoice from a new supplier
        // reaches it once the sender is allowed. Its filters ran when it arrived, so none are named.
        foreach (var x in rows)
            if (Mailer.AccountOf(x.Folder) is { } a && Store.Message(x.Id) is { } m) Family.NewMail(a, m, []);
    }
}
