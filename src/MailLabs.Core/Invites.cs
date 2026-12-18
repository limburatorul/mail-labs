using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Meeting invitations by mail (iTIP, RFC 5546): an invitation received is answered Accept / Maybe / Decline, the
/// answer going to the organizer; answers and cancellations received update the calendar; events with people invited
/// send them the invitation, its changes and its cancellation.
/// </summary>
public static class Invites
{
    public sealed record Invite(string Method, CalEvent Event);

    /// <summary>The invitation, answer or cancellation in a message; null when it has no calendar part.</summary>
    public static Invite? Read(MimeMessage m)
    {
        var part = m.BodyParts.OfType<TextPart>().FirstOrDefault(p => p.ContentType.IsMimeType("text", "calendar"))
            ?? m.BodyParts.OfType<TextPart>().FirstOrDefault(p => (p.FileName ?? "").EndsWith(".ics", StringComparison.OrdinalIgnoreCase));
        if (part is null || Pim.ReadIcs(part.Text).FirstOrDefault() is not { } ev) return null;
        var method = Pim.Method(part.Text);
        return new(method.Length > 0 ? method : "PUBLISH", ev);
    }

    static bool Mine(string address) => Mailer.S.Accounts.Any(a => a.Email.Equals(address, StringComparison.OrdinalIgnoreCase));
    static Account? Sender(string address) => Mailer.S.Accounts.FirstOrDefault(a => a.Kind != "local" && a.Email.Equals(address, StringComparison.OrdinalIgnoreCase));

    /// <summary>The account invited (one of ours among the attendees); null when none is.</summary>
    public static Account? Invited(CalEvent ev) => ev.Attendees.Select(a => Sender(a.Email)).FirstOrDefault(a => a is not null);

    /// <summary>We organize it: no organizer yet, or it is one of our addresses.</summary>
    public static bool Organizing(CalEvent ev) => ev.Organizer.Length == 0 || Mine(ev.Organizer);

    /// <summary>What the reader says about it, and which buttons: "answer" (Accept / Maybe / Decline), "add", "remove" or "".</summary>
    public static (string Text, string Buttons) Describe(Invite i)
    {
        var e = i.Event;
        var when = (e.AllDay ? e.Start.ToString("D") : e.Start.ToString("f")) + (e.Location.Length > 0 ? " · " + e.Location : "");
        var have = Store.EventByUid(e.Uid);
        switch (i.Method)
        {
            case "CANCEL":
                return (T("Cancelled: {0}", e.Title) + " · " + when, have is null ? "" : "remove");
            case "REPLY":
                var who = e.Attendees.FirstOrDefault();
                if (who is null) return ("", "");
                return (who.Status switch
                {
                    "ACCEPTED" => T("{0} accepted: {1}", who.Shown, e.Title),
                    "TENTATIVE" => T("{0} might come: {1}", who.Shown, e.Title),
                    "DECLINED" => T("{0} declined: {1}", who.Shown, e.Title),
                    _ => T("{0} answered: {1}", who.Shown, e.Title),
                }, "");
            case "REQUEST" when Invited(e) is { } a:
                var mine = (have?.Attendees ?? e.Attendees).FirstOrDefault(x => x.Email.Equals(a.Email, StringComparison.OrdinalIgnoreCase));
                var said = mine?.Status switch
                {
                    "ACCEPTED" => " · " + T("You accepted"), "TENTATIVE" => " · " + T("You said maybe"), "DECLINED" => " · " + T("You declined"), _ => "",
                };
                return ($"{e.Title} · {when}{said}", "answer");
            default:
                return ($"{e.Title} · {when}", have is null ? "add" : "");
        }
    }

    /// <summary>An answer received: the attendee's status in our copy of the meeting changes. False when we don't have it.</summary>
    public static bool ApplyReply(Invite i)
    {
        if (i.Method != "REPLY" || i.Event.Attendees.FirstOrDefault() is not { } who || Store.EventByUid(i.Event.Uid) is not { } ev) return false;
        var list = ev.Attendees.ToList();
        int at = list.FindIndex(a => a.Email.Equals(who.Email, StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && list[at].Status == who.Status) return false;
        if (at >= 0) list[at] = list[at] with { Status = who.Status }; else list.Add(who);
        ev.Attendees = list;
        Store.SaveEvent(ev);
        return true;
    }

    /// <summary>A cancellation received: the event leaves the calendar.</summary>
    public static void Remove(Invite i)
    {
        if (Store.EventByUid(i.Event.Uid) is { } ev) Store.DeleteEvent(ev.Id);
    }

    /// <summary>
    /// Accept ("ACCEPTED"), Maybe ("TENTATIVE") or Decline ("DECLINED"): the event goes into <paramref name="calendar"/>
    /// (or stays where it is) or leaves it, and the answer is mailed to the organizer. Null, or why it couldn't be sent.
    /// </summary>
    public static async Task<string?> Answer(Invite i, string status, string calendar)
    {
        var ev = i.Event;
        if (Invited(ev) is not { } me) return T("None of your accounts is invited.");
        var have = Store.EventByUid(ev.Uid);
        var list = ev.Attendees.Select(a => a.Email.Equals(me.Email, StringComparison.OrdinalIgnoreCase) ? a with { Status = status } : a).ToList();
        if (status == "DECLINED") { if (have is not null) Store.DeleteEvent(have.Id); }
        else
        {
            var keep = have ?? ev;
            if (have is not null)
            {
                // a changed invitation: its time, place and text replace ours
                (keep.Title, keep.Start, keep.End, keep.AllDay, keep.Location, keep.Notes, keep.Rule, keep.ExDates, keep.Sequence) =
                    (ev.Title, ev.Start, ev.End, ev.AllDay, ev.Location, ev.Notes, ev.Rule, ev.ExDates, ev.Sequence);
                keep.Organizer = ev.Organizer;
            }
            else keep.Calendar = calendar;
            keep.Attendees = list;
            Store.SaveEvent(keep);
        }
        if (ev.Organizer.Length == 0 || Mine(ev.Organizer)) return null;
        var reply = ev.Clone();
        reply.Raw = ""; reply.Overrides = null; reply.Alarm = null;
        reply.Attendees = [list.First(a => a.Email.Equals(me.Email, StringComparison.OrdinalIgnoreCase))];
        var subject = status switch { "ACCEPTED" => T("Accepted: {0}", ev.Title), "TENTATIVE" => T("Maybe: {0}", ev.Title), _ => T("Declined: {0}", ev.Title) };
        return await Outbox.SendNow(me, Mail(me, reply, "REPLY", subject, [new MailboxAddress("", ev.Organizer)]));
    }

    /// <summary>The account a meeting is sent from: the organizer's, the calendar's server account's, or the first that can send.</summary>
    public static Account? From(CalEvent ev)
    {
        if (Sender(ev.Organizer) is { } o) return o;
        var col = Store.DavCollections().FirstOrDefault(c => c.Id == ev.Calendar);
        return Mailer.S.Accounts.FirstOrDefault(a => a.Id == col?.Account && a.Kind != "local") ?? Mailer.S.Accounts.FirstOrDefault(a => a.Kind != "local");
    }

    /// <summary>The invitation (or its change) to everyone invited, from <paramref name="a"/>, which becomes the organizer. Null, or why not.</summary>
    public static Task<string?> SendInvitation(Account a, CalEvent ev)
    {
        ev.Organizer = a.Email;
        ev.Sequence++;
        Store.SaveEvent(ev);
        return Outbox.SendNow(a, Mail(a, ev, "REQUEST", T("Invitation: {0}", ev.Title), ev.Attendees.Select(x => new MailboxAddress(x.Name, x.Email))));
    }

    /// <summary>Tells everyone invited the meeting is off.</summary>
    public static Task<string?> SendCancel(Account a, CalEvent ev)
    {
        var off = ev.Clone();
        off.Sequence++;
        return Outbox.SendNow(a, Mail(a, off, "CANCEL", T("Cancelled: {0}", ev.Title), ev.Attendees.Select(x => new MailboxAddress(x.Name, x.Email))));
    }

    /// <summary>"a@b.c, Name &lt;d@e.f&gt;" → attendees, keeping the answers of those already invited; null when an address is wrong.</summary>
    public static List<Attendee>? Parse(string text, List<Attendee> before)
    {
        if (text.Trim().Length == 0) return [];
        if (!InternetAddressList.TryParse(text, out var list) || list.Mailboxes.Any(m => !m.Address.Contains('@'))) return null;
        return list.Mailboxes.Select(m => before.FirstOrDefault(b => b.Email.Equals(m.Address, StringComparison.OrdinalIgnoreCase)) ?? new Attendee(m.Address, m.Name ?? "", "NEEDS-ACTION"))
            .DistinctBy(x => x.Email.ToLowerInvariant()).ToList();
    }

    public static string Format(List<Attendee> list) => string.Join(", ", list.Select(a => new MailboxAddress(a.Name, a.Email).ToString()));

    /// <summary>"Ana accepted, Bob declined, 2 haven't answered".</summary>
    public static string Answers(List<Attendee> list)
    {
        var parts = list.Where(a => a.Status is "ACCEPTED" or "TENTATIVE" or "DECLINED").Select(a => a.Status switch
        {
            "ACCEPTED" => T("{0} accepted", a.Shown), "TENTATIVE" => T("{0} might come", a.Shown), _ => T("{0} declined", a.Shown),
        }).ToList();
        int waiting = list.Count(a => a.Status is not ("ACCEPTED" or "TENTATIVE" or "DECLINED"));
        if (waiting > 0) parts.Add(N(waiting, "{0} hasn't answered", "{0} haven't answered"));
        return string.Join(", ", parts);
    }

    static MimeMessage Mail(Account a, CalEvent ev, string method, string subject, IEnumerable<MailboxAddress> to)
    {
        var ics = Pim.WriteIcs([ev], method);
        var when = ev.AllDay ? ev.Start.ToString("D") : ev.Start.ToString("f") + " – " + ev.End.ToString(ev.End.Date == ev.Start.Date ? "t" : "f");
        var text = string.Join("\n", new[] { ev.Title, when, ev.Location, "", ev.Notes }.Where(x => x is not null)).Trim();
        var cal = new TextPart("calendar") { Text = ics };
        cal.ContentType.Parameters.Add("method", method);
        cal.ContentType.Charset = "utf-8";
        // the calendar part inside the message (Outlook, Gmail, Thunderbird read it there) and as a file for the rest
        var file = new MimePart("application", "ics") { FileName = "invite.ics", Content = new MimeContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ics))), ContentTransferEncoding = ContentEncoding.Base64 };
        var m = new MimeMessage
        {
            Subject = subject,
            Body = new Multipart("mixed") { new MultipartAlternative { new TextPart("plain") { Text = text }, cal }, file },
        };
        m.From.Add(new MailboxAddress(a.DisplayName, a.Email));
        m.To.AddRange(to);
        return m;
    }
}
