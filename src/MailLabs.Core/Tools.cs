using System.Globalization;
using System.Text.RegularExpressions;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>The mail tools' settings. The window that changes them saves them (Settings.Save), as everywhere else.</summary>
public sealed partial class Settings
{
    /// <summary>Hold mail from first-time senders out of the inbox until approved. Off unless chosen.</summary>
    public bool ScreenerOn { get; set; }
    /// <summary>Senders (addresses or @domains) the Screener lets through.</summary>
    public List<string> ScreenerAllowed { get; set; } = [];
    /// <summary>Senders (addresses or @domains) whose new mail goes straight to Trash (or Spam).</summary>
    public List<string> Blocked { get; set; } = [];
    public bool BlockedToSpam { get; set; }
    /// <summary>VIP senders (addresses or @domains): their new mail always notifies, in a quiet folder too.</summary>
    public List<string> VipSenders { get; set; } = [];
    /// <summary>Notify only for VIP senders.</summary>
    public bool VipOnly { get; set; }
    /// <summary>The last out-of-office reply written (<see cref="Sieve"/>), to start from next time.</summary>
    public string VacationSubject { get; set; } = "";
    public string VacationText { get; set; } = "";
    /// <summary>Accounts whose out-of-office reply is on (on their server, <see cref="Sieve"/>).</summary>
    public List<string> VacationOn { get; set; } = [];
    /// <summary>Accounts whose filters also run on their server (Sieve), so they work while this computer is off.</summary>
    public List<string> ServerFilters { get; set; } = [];
    /// <summary>Folders ("account|path") whose own setting differs from the default: an inbox here is quiet, any other folder notifies.</summary>
    public List<string> NotifyToggled { get; set; } = [];
    public List<SavedSearch> SavedSearches { get; set; } = [];
    /// <summary>Whole messages to start from; <see cref="Templates"/> keeps the Quick text snippets.</summary>
    public List<MessageTemplate> MessageTemplates { get; set; } = [];
    public List<QuickStep> QuickSteps { get; set; } = [];
    public List<ColorRule> ColorRules { get; set; } = [];
}

/// <summary>What a list row knows besides its headers (filled by Store.List and the tools' own lists).</summary>
public sealed partial class Msg
{
    bool hasNote, muted;
    string? color;
    public bool HasNote { get => hasNote; set { hasNote = value; Raise(); } }
    /// <summary>In a muted conversation.</summary>
    public bool Muted { get => muted; set { muted = value; Raise(); } }
    /// <summary>"#RRGGBB" from the first colour rule that matches, or null.</summary>
    public string? Color { get { Load(); return color; } set { color = value; Raise(); } }
    DateTime? remindAt;
    /// <summary>When "Remind me" brings it back (<see cref="Reminders"/>), local time; null without a reminder.</summary>
    public DateTime? RemindAt { get => remindAt; set { remindAt = value; Raise(); Raise(nameof(HasReminder)); Raise(nameof(ReminderTip)); } }
    /// <summary>The row's bell: this message, or one in its conversation, has a reminder.</summary>
    public bool HasReminder => (Members ?? [this]).Any(x => x.remindAt is not null);
    public string ReminderTip => (Members ?? [this]).Select(x => x.remindAt).FirstOrDefault(t => t is not null) is { } at ? T("Reminder: {0}", DayAndTime(at)) : "";
    /// <summary>"Mark as read" or "Mark as unread": what the row's toggle does (<see cref="ReadMarker.MarksRead"/>).</summary>
    public string ReadLabel => ReadMarker.Label(Members ?? [this]);
}

/// <summary>Kept by name in settings.json: new values go at the END.</summary>
public enum MarkReadWhen { Opened, AfterDelay, Never }

/// <summary>
/// Marking read: what "Mark as read / unread" does to a selection, and the reader's mark-read-when-opened, which may wait
/// a few seconds on the message (cancelled when another one is opened or the message is marked by hand) or never come.
/// </summary>
public sealed class ReadMarker(Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);
    readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    CancellationTokenSource? pending;

    /// <summary>The toggle marks read only when every one is unread; any read one makes it "Mark as unread" (Outlook's choice for a mixed selection).</summary>
    public static bool MarksRead(IEnumerable<Msg> msgs) => msgs.All(m => !m.Flags.HasFlag(MF.Seen));
    public static string Label(IEnumerable<Msg> msgs) => MarksRead(msgs) ? T("Mark as read") : T("Mark as unread");

    /// <summary>
    /// A message was opened: <paramref name="mark"/> runs now, after <see cref="Delay"/> (on the caller's context, unless
    /// another message is opened or <see cref="Cancel"/> comes first), or never. True when it ran.
    /// </summary>
    public async Task<bool> Opened(MarkReadWhen when, Action mark)
    {
        Cancel();
        if (when == MarkReadWhen.Never) return false;
        if (when == MarkReadWhen.AfterDelay)
        {
            var cts = pending = new CancellationTokenSource();
            try { await wait(Delay, cts.Token); }
            catch (OperationCanceledException) { return false; }
            if (cts.IsCancellationRequested) return false;
            pending = null;
        }
        mark();
        return true;
    }

    /// <summary>The wait is off: another message, or the reader marked this one by hand.</summary>
    public void Cancel() { pending?.Cancel(); pending = null; }
}

/// <summary>What new mail goes through besides spam and filters; called from Mailer.Process.</summary>
public static class MailTools
{
    /// <summary>
    /// The short answer written under a message: to whoever its replies go to, plain text, in its thread.
    /// ponytail: no quote and no signature, but the account's Always Cc / Bcc; the full reply window has both.
    /// </summary>
    public static MimeMessage QuickReply(Identity me, MimeMessage om, string text)
    {
        var subject = om.Subject ?? "";
        var m = new MimeMessage
        {
            Subject = Regex.IsMatch(subject, @"^\s*re\s*:", RegexOptions.IgnoreCase) ? subject : "Re: " + subject,
            Date = DateTimeOffset.Now,
            Body = new TextPart("plain") { Text = text },
        };
        me.ApplyTo(m);
        var to = (om.ReplyTo.Mailboxes.Any() ? om.ReplyTo.Mailboxes : om.From.Mailboxes).ToList();
        if (to.All(x => x.Address.Equals(me.Email, StringComparison.OrdinalIgnoreCase)) && om.To.Mailboxes.Any()) to = [.. om.To.Mailboxes];   // an answer to your own mail
        m.To.AddRange(to);
        foreach (var (always, list) in new[] { (me.Account.AutoCc, m.Cc), (me.Account.AutoBcc, m.Bcc) })
            if (always.Length > 0 && InternetAddressList.TryParse(always.Replace(';', ','), out var more)) list.AddRange(more);
        m.InReplyTo = om.MessageId;
        foreach (var r in om.References) m.References.Add(r);
        if (om.MessageId is not null) m.References.Add(om.MessageId);
        return m;
    }

    /// <summary>A list entry covers an address: the same address, or "@domain" for everyone there.</summary>
    public static bool Covers(string entry, string addr) => addr.Length > 0 && entry.Length > 0 &&
        (entry.StartsWith('@') ? addr.EndsWith(entry, StringComparison.OrdinalIgnoreCase) : addr.Equals(entry, StringComparison.OrdinalIgnoreCase));

    static bool Listed(List<string> list, string addr) => list.ToArray().Any(t => Covers(t.Trim(), addr));

    public static bool IsBlocked(string addr) => Listed(Mailer.S.Blocked, addr);
    public static bool IsAllowed(string addr) => Listed(Mailer.S.ScreenerAllowed, addr);
    public static bool IsVip(string addr) => Listed(Mailer.S.VipSenders, addr);

    public static bool IsNotSpam(string addr) => Listed(Mailer.S.NotSpam, addr);

    static string Key(Store.FolderRow f) => f.Account + "|" + f.Path;
    /// <summary>Whether new mail in a folder notifies: inboxes do, other folders (where filters or the server file mail) don't, unless switched.</summary>
    public static bool Notifies(Store.FolderRow f) => (f.Role == "inbox") != Mailer.S.NotifyToggled.Contains(Key(f));
    public static void SetNotifies(Store.FolderRow f, bool on)
    {
        Mailer.S.NotifyToggled.Remove(Key(f));
        if (on != (f.Role == "inbox")) Mailer.S.NotifyToggled.Add(Key(f));
    }

    /// <summary>
    /// Whether a new unread message gets a notification: a VIP's always; otherwise not with "VIP only", and only in a
    /// folder that notifies. Muted conversations and held mail never do (<see cref="Arrived"/> already kept them quiet).
    /// </summary>
    public static bool Announces(Msg m)
    {
        if (!m.Unread || Store.Folder(m.Folder) is not { } f || f.Role is "spam" or "trash" || Quiet(m)) return false;
        if (IsVip(m.FromAddr)) return true;
        return !Mailer.S.VipOnly && Notifies(f);
    }

    /// <summary>Mail from a blocked sender: marked read and moved to Trash (or Spam, as set; the other when one is missing). True when it was.</summary>
    public static bool Blocked(Account a, Msg msg)
    {
        if (!IsBlocked(msg.FromAddr)) return false;
        Bin(a.Id, [msg]);
        return true;
    }

    /// <summary>Trash or Spam as the setting says, read, so blocked mail never counts as unread anywhere.</summary>
    internal static void Bin(string account, IReadOnlyList<Msg> msgs)
    {
        string first = Mailer.S.BlockedToSpam ? "spam" : "trash", second = Mailer.S.BlockedToSpam ? "trash" : "spam";
        Mailer.SetFlag(msgs, MF.Seen, true);
        if ((Store.FolderByRole(account, first) ?? Store.FolderByRole(account, second)) is { } dest) Mailer.Move(msgs, dest.Id);
    }

    /// <summary>
    /// After spam and filters, for mail that stayed in the inbox: a muted conversation's mail is marked read and archived
    /// (when the account has an Archive); a first-time sender's is held by the Screener. Returns false for both: no notification.
    /// </summary>
    public static bool Arrived(Account a, Msg msg, MimeMessage mime)
    {
        if (Mute.Matches(msg, mime))
        {
            Mailer.SetFlag([msg], MF.Seen, true);
            if (Store.FolderByRole(a.Id, "archive") is { } arch && arch.Id != msg.Folder) Mailer.Move([msg], arch.Id);
            return false;
        }
        if (Mailer.S.ScreenerOn && Screener.FirstTime(msg))
        {
            Screener.Hold(msg);
            return false;
        }
        return true;
    }

    /// <summary>Whether a message should stay quiet: muted or held. Mailer already doesn't announce such new mail; this is for the window's own decisions.</summary>
    public static bool Quiet(Msg m) => Mute.Is(m) || Screener.IsHeld(m.Id);
}

/// <summary>
/// "Remind me" on received mail (Outlook's follow-up reminder, Apple Mail's Remind Me): the message stays where it is;
/// at the time the window notifies, marks it unread and puts it at the top of the Reminders view. Kept by Message-ID
/// (as notes are), so a reminder follows its message to another folder; one missed while the app was closed fires at the next start.
/// </summary>
public static class Reminders
{
    public const string ViewName = /*T*/ "Reminders";

    public static void Set(IEnumerable<Msg> msgs, DateTime at)
    {
        using (var c = Store.Open())
            foreach (var m in msgs.Where(m => m.OutboxId == 0))
            {
                Store.Exec(c, "INSERT OR REPLACE INTO reminders(msgid, at, fired) VALUES($1,$2,0)", MessageNotes.Key(m), at.Ticks);
                m.RemindAt = at;
            }
        Store.Touch(0);
    }

    public static void Clear(IEnumerable<Msg> msgs)
    {
        using (var c = Store.Open())
            foreach (var m in msgs)
            {
                Store.Exec(c, "DELETE FROM reminders WHERE msgid=$1", MessageNotes.Key(m));
                m.RemindAt = null;
            }
        Store.Touch(0);
    }

    /// <summary>The reminders whose time has come, each once (marked as fired in the same statement): their messages, to notify and mark unread.</summary>
    public static List<Msg> Due(DateTime now) =>
        [.. Store.Query("UPDATE reminders SET fired=1 WHERE fired=0 AND at <= $1 RETURNING msgid, at", r => (Key: r.GetString(0), At: new DateTime(r.GetInt64(1))), now.Ticks)
            .Select(x => { var m = Of(x.Key); if (m is not null) m.RemindAt = x.At; return m; }).OfType<Msg>()];

    /// <summary>
    /// The Reminders view: those that came (the latest on top), then those waiting, soonest first. Messages no longer in
    /// the cache are left out; their rows stay (a folder downloaded again brings the message back with its reminder).
    /// </summary>
    public static List<(Msg Msg, DateTime At, bool Fired)> List() =>
        [.. Store.Query("SELECT msgid, at, fired FROM reminders ORDER BY fired DESC, CASE WHEN fired THEN -at ELSE at END", r => (Key: r.GetString(0), At: new DateTime(r.GetInt64(1)), Fired: r.GetInt64(2) != 0))
            .Select(x => (Msg: Of(x.Key), x.At, x.Fired)).Where(x => x.Msg is not null).Select(x => { x.Msg!.RemindAt = x.At; return (x.Msg, x.At, x.Fired); })];

    public static bool Any() => Store.Scalar("SELECT 1 FROM reminders LIMIT 1") is not null;

    /// <summary>The message a reminder's key names: by Message-ID (the newest copy), or "#id" for one without.</summary>
    static Msg? Of(string key) => key.StartsWith('#') ? long.TryParse(key[1..], out var id) ? Store.Message(id) : null : Store.MessageByMsgId(key);

    /// <summary>The Remind me menu's times: Later today (3 hours), This evening (18:00), Tomorrow morning (8:00), Next week (Monday 8:00); the first two only while they are ahead.</summary>
    public static List<(string Label, DateTime At)> Choices(DateTime now)
    {
        var list = new List<(string, DateTime)>();
        if (now.AddHours(3).Date == now.Date) list.Add((T("Later today"), now.AddHours(3)));
        if (now.Hour < 17) list.Add((T("This evening"), now.Date.AddHours(18)));
        list.Add((T("Tomorrow morning"), now.Date.AddDays(1).AddHours(8)));
        int toMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        list.Add((T("Next week"), now.Date.AddDays(toMonday == 0 ? 7 : toMonday).AddHours(8)));
        return list;
    }
}

/// <summary>Private notes on messages, kept by Message-ID so they follow a message to other folders and survive a re-download.</summary>
public static class MessageNotes
{
    /// <summary>Message-ID, or the row for the rare message without one.</summary>
    public static string Key(Msg m) => m.MessageId.Length > 0 ? m.MessageId : "#" + m.Id;

    public static string? Get(Msg m) => Store.Scalar("SELECT text FROM notes WHERE msgid=$1", Key(m)) as string;

    /// <summary>Empty text deletes the note.</summary>
    public static void Set(Msg m, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { Delete(m); return; }
        Store.Run("INSERT OR REPLACE INTO notes(msgid, text, updated) VALUES($1,$2,$3)", Key(m), text, DateTime.UtcNow.Ticks);
        m.HasNote = true;
        Store.Touch(m.Folder);
    }

    public static void Delete(Msg m)
    {
        Store.Run("DELETE FROM notes WHERE msgid=$1", Key(m));
        m.HasNote = false;
        Store.Touch(m.Folder);
    }
}

/// <summary>Muted conversations: their new mail is marked read, archived when the account has an Archive, and never notifies.</summary>
public static class Mute
{
    public static string Key(Msg m) => m.Thread.Length > 0 ? m.Thread : m.MessageId;

    public static void Add(Msg m) => Set(m, true);
    public static void Remove(Msg m) => Set(m, false);
    public static bool Is(Msg m) => Store.Scalar("SELECT 1 FROM muted WHERE thread=$1", Key(m)) is not null;

    static void Set(Msg m, bool on)
    {
        if (Key(m).Length == 0) return;
        Store.Run(on ? "INSERT OR IGNORE INTO muted(thread) VALUES($1)" : "DELETE FROM muted WHERE thread=$1", Key(m));
        foreach (var x in m.Members ?? [m]) x.Muted = on;
        Store.Touch(m.Folder);
    }

    /// <summary>New mail belongs to a muted conversation: its thread key, or anything it answers or refers to, is muted.</summary>
    internal static bool Matches(Msg msg, MimeMessage mime)
    {
        var keys = new HashSet<string>(mime.References) { msg.Thread };
        if (mime.InReplyTo is { Length: > 0 } r) keys.Add(r);
        keys.Remove("");
        using var c = Store.Open();
        return keys.Any(k => Store.Query(c, "SELECT 1 FROM muted WHERE thread=$1", x => 1, k).Count > 0);
    }
}

/// <summary>A search kept as a folder ("smart folder"): the ordinary search, in a scope, with quick filters.</summary>
public sealed class SavedSearch
{
    public string Name { get; set; } = T("New saved search");
    /// <summary>As typed in the search box (from:, to:, subject:, body:); empty with a quick filter lists that, like Unread.</summary>
    public string Query { get; set; } = "";
    /// <summary>Null: every account.</summary>
    public string? AccountId { get; set; }
    /// <summary>One folder as "accountId|path" (like a filter's Move); null: the whole scope above.</summary>
    public string? Folder { get; set; }
    public Store.Quick Quick { get; set; }

    /// <summary>The folders searched: one, or every folder of the account(s) but Trash and Spam. Empty when the folder is gone.</summary>
    public List<long> Folders()
    {
        if (Folder is { Length: > 0 } f) return Mailer.ResolveFolder(f) is { } row ? [row.Id] : [];
        return [.. Store.Folders(AccountId).Where(r => r.Role is not ("trash" or "spam" or "all" or "flagged")).Select(r => r.Id)];
    }

    public List<Msg> Run(int limit = 5000, Store.Sort sort = default, bool threads = false)
    {
        var folders = Folders();
        return folders.Count == 0 ? [] : Store.List(folders, Query, Quick, limit: limit, sort: sort, threads: threads);
    }

    /// <summary>For the folder tree's badge. A full search: run it off the window's thread, and not on every refresh.</summary>
    public int Unread() => Run(10_000).Count(m => m.Unread);
}

/// <summary>A whole message to start from, with placeholders filled in for the recipient and the sender.</summary>
public sealed class MessageTemplate
{
    public string Name { get; set; } = T("New template");
    public string Subject { get; set; } = "";
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Bcc { get; set; } = "";
    /// <summary>HTML, as the compose editor holds it.</summary>
    public string Body { get; set; } = "";
    /// <summary>Files on this computer, attached when the template is used; ones gone since are the window's to report.</summary>
    public List<string> Attachments { get; set; } = [];

    /// <summary>The placeholders a template may use, with what each becomes. The tokens stay English in every language.</summary>
    public static IReadOnlyList<(string Token, string Meaning)> Placeholders =>
    [
        ("{first name}", T("The recipient's first name")), ("{name}", T("The recipient's full name")), ("{email}", T("The recipient's address")),
        ("{my name}", T("Your name")), ("{my email}", T("Your address")), ("{date}", T("Today's date")), ("{day}", T("The day of the week")),
    ];

    /// <summary>
    /// A copy with the placeholders filled: the recipient's name from the contacts when known, else from the address as
    /// written ("Ana Pop &lt;ana@x.ro&gt;"); unknown ones become empty. Subject as text, Body HTML-encoded. Recipient
    /// null: the template's own first To.
    /// </summary>
    public MessageTemplate Expand(string? recipient, string myName, string myEmail, DateTime? now = null)
    {
        var when = now ?? DateTime.Now;
        recipient ??= To;
        var who = InternetAddressList.TryParse(recipient, out var l) ? l.Mailboxes.FirstOrDefault() : null;
        var email = who?.Address ?? "";
        var name = email.Length > 0 && Store.Scalar("SELECT name FROM contacts WHERE email=$1", email) is string { Length: > 0 } known ? known : who?.Name ?? "";
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{first name}"] = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
            ["{name}"] = name, ["{email}"] = email, ["{my name}"] = myName, ["{my email}"] = myEmail,
            ["{date}"] = when.ToString("d", CultureInfo.CurrentCulture), ["{day}"] = when.ToString("dddd", CultureInfo.CurrentCulture),
        };
        string Fill(string s, bool html) => Regex.Replace(s, @"\{[a-z ]+\}", m => values.TryGetValue(m.Value, out var v) ? (html ? Html.Encode(v) : v) : m.Value, RegexOptions.IgnoreCase);
        return new MessageTemplate { Name = Name, Subject = Fill(Subject, false), To = To, Cc = Cc, Bcc = Bcc, Body = Fill(Body, true), Attachments = [.. Attachments] };
    }
}

/// <summary>A named chain of filter actions applied to the selected messages in one click (Outlook's Quick Steps).</summary>
public sealed class QuickStep
{
    public string Name { get; set; } = T("New quick step");
    public List<RuleAction> Actions { get; set; } = [];

    /// <summary>
    /// Runs the actions in order on each account's messages, the way filters do (Mailer.Apply: the list changes at once,
    /// the server follows). Spam / Not spam train the filter and move, like the toolbar's buttons; Move, Delete and Spam
    /// end the chain; Cron Labs jobs start after the rest. Returns false when the messages left their folder, so the window takes them off the list.
    /// </summary>
    public async Task<bool> Apply(IReadOnlyList<Msg> msgs)
    {
        bool stays = true;
        foreach (var g in msgs.Where(m => m.OutboxId == 0).GroupBy(m => Mailer.AccountOf(m.Folder)))
        {
            if (g.Key is not { } a) continue;
            var list = g.ToList();
            var acts = Actions.TakeWhile(x => x.Kind != Act.Stop).ToList();
            foreach (var act in acts.Where(x => x.Kind != Act.CronJob))
            {
                if (act.Kind is Act.Spam or Act.NotSpam) { await Mailer.MarkSpam(list, act.Kind == Act.Spam); stays = false; break; }
                if (!Mailer.Apply(a, list, [act])) { stays = false; break; }
            }
            Family.StartJobs(a, list, acts);   // "Start a Cron Labs job", wherever it stands in the chain
        }
        return stays;
    }
}

/// <summary>Colours list rows by conditions on what the row itself knows (no body): from, to, subject, tags, flags, size, attachments.</summary>
public sealed class ColorRule
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool MatchAll { get; set; } = true;
    public List<Cond> Conds { get; set; } = [];
    public string Color { get; set; } = "#0068D9";

    public bool Matches(Msg m) => Conds.Count > 0 && (MatchAll ? Conds.All(c => Filters.Matches(c, m)) : Conds.Any(c => Filters.Matches(c, m)));

    /// <summary>The first enabled rule's colour that matches, or null.</summary>
    public static string? Of(IEnumerable<ColorRule> rules, Msg m) => rules.FirstOrDefault(r => r.Enabled && r.Matches(m))?.Color;
    public static string? Of(Msg m) => Of(Mailer.S.ColorRules.ToArray(), m) ?? AccountColor(m);

    /// <summary>The colour of the message's account, if it has one.</summary>
    public static string? AccountColor(Msg m)
    {
        if (!Mailer.S.Accounts.Any(a => a.Color.Length > 0)) return null;
        // A folder never changes account: asked once per folder, not once per row.
        var account = folderAccount.GetOrAdd(m.Folder, id => Store.Folder(id)?.Account ?? "");
        return Mailer.S.Accounts.FirstOrDefault(a => a.Id == account) is { Color.Length: > 0 } a ? a.Color : null;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> folderAccount = new();
}
