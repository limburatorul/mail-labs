using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Read receipts (RFC 8098: Disposition-Notification-To; one is sent back only when the user says so) and delivery
/// notices (RFC 3461: asked of the sending server, which mails back whether each recipient's server took the message).
/// What comes back is an ordinary message; the reader says in a line what it reports (<see cref="Summary"/>).
/// </summary>
public static class Receipts
{
    /// <summary>Compose's choice, kept in the queued message (and a draft) until it goes out; Mailer.Send takes it off.</summary>
    const string Delivery = "X-MailLabs-DSN";

    public static void SetRequest(MimeMessage m, bool read, bool delivery)
    {
        m.Headers.Remove(HeaderId.DispositionNotificationTo);
        m.Headers.Remove(Delivery);
        if (read && m.From.Mailboxes.FirstOrDefault() is { } me) m.Headers.Add(HeaderId.DispositionNotificationTo, "<" + me.Address + ">");
        if (delivery) m.Headers.Add(Delivery, "1");
    }

    /// <summary>What a draft or an undone message had asked for.</summary>
    public static (bool Read, bool Delivery) Requested(MimeMessage m) => (m.Headers.Contains(HeaderId.DispositionNotificationTo), m.Headers.Contains(Delivery));

    /// <summary>Takes the delivery request off the message about to be sent: true when there was one.</summary>
    internal static bool TakeDelivery(MimeMessage m) => m.Headers.Remove(Delivery);

    /// <summary>Sends, asking for a notice on success, failure and delay; a server without DSN just doesn't send any.</summary>
    internal static Task SendNotified(SmtpClient smtp, MimeMessage m, CancellationToken ct) =>
        smtp.SendAsync(FormatOptions.Default, new SmtpSendRequest(m)
        {
            EnvelopeId = m.MessageId,
            DeliveryStatusNotifications = DeliveryStatusNotification.Success | DeliveryStatusNotification.Failure | DeliveryStatusNotification.Delay,
        }, ct);

    // ---------- read receipts asked of us ----------

    static string Key(MimeMessage m, Msg row) => "mdn:" + (m.MessageId ?? row.Id.ToString());

    /// <summary>Where the sender wants a read receipt: null when they don't, it was answered here, or the message is ours.</summary>
    public static MailboxAddress? Asked(MimeMessage m, Msg row)
    {
        if (m.Headers[HeaderId.DispositionNotificationTo] is not { } v || !InternetAddressList.TryParse(v, out var list)) return null;
        if (list.Mailboxes.FirstOrDefault() is not { } to || Store.Folder(row.Folder) is not { } f || f.Role is "sent" or "drafts" or "spam" or "trash") return null;
        if (Mailer.S.Accounts.Any(a => a.Email.Equals(to.Address, StringComparison.OrdinalIgnoreCase))) return null;
        return Store.Get(Key(m, row)) is null ? to : null;
    }

    /// <summary>Not asked again for this message, sent or not.</summary>
    public static void Answered(MimeMessage m, Msg row) => Store.Set(Key(m, row), "1");

    /// <summary>The receipt, sent now (not kept in Sent): null, or why it couldn't go.</summary>
    public static Task<string?> Send(Account a, MimeMessage original, MailboxAddress to)
    {
        var me = new MailboxAddress(a.DisplayName, a.Email);
        var mdn = new MessageDispositionNotification();
        mdn.Fields.Add("Reporting-UA", "Mail Labs");
        mdn.Fields.Add("Final-Recipient", "rfc822; " + a.Email);
        if (original.MessageId is { } id) mdn.Fields.Add("Original-Message-ID", "<" + id + ">");
        mdn.Fields.Add("Disposition", "manual-action/MDN-sent-manually; displayed");
        var report = new MultipartReport("disposition-notification")
        {
            new TextPart("plain") { Text = T("Your message “{0}” was read on {1}.", original.Subject ?? "", DateTime.Now.ToString("f")) },
            mdn,
        };
        var m = new MimeMessage { Subject = T("Read: {0}", original.Subject ?? ""), Body = report };
        m.From.Add(me);
        m.To.Add(to);
        if (original.MessageId is { } mid) { m.InReplyTo = mid; m.References.Add(mid); }
        return Outbox.SendNow(a, m, copy: false);
    }

    // ---------- notices that came back ----------

    /// <summary>What a delivery notice or read receipt reports, a line per recipient: null when the message is neither.</summary>
    public static string? Summary(MimeMessage m)
    {
        if (m.Body is not MultipartReport report) return null;
        var lines = new List<string>();
        foreach (var part in report)
        {
            if (part is MessageDeliveryStatus ds)
                foreach (var g in ds.StatusGroups.Skip(1))   // the first group is about the whole message
                {
                    var who = Addr(g["Final-Recipient"] ?? g["Original-Recipient"]);
                    lines.Add((g["Action"] ?? "").Trim().ToLowerInvariant() switch
                    {
                        "delivered" or "expanded" => T("Delivered to {0}", who),
                        "relayed" => T("Passed on for {0}; that server doesn't confirm delivery", who),
                        "delayed" => T("Not delivered to {0} yet; the server keeps trying", who),
                        "failed" => T("Couldn't be delivered to {0}", who) + (g["Diagnostic-Code"] is { } why ? ": " + Addr(why) : ""),
                        _ => "",
                    });
                }
            else if (part is MessageDispositionNotification n)
            {
                var who = Addr(n.Fields["Final-Recipient"]);
                var d = n.Fields["Disposition"] ?? "";
                lines.Add(d.Contains("displayed", StringComparison.OrdinalIgnoreCase) ? T("Read by {0}", who)
                    : d.Contains("deleted", StringComparison.OrdinalIgnoreCase) ? T("Deleted unread by {0}", who) : "");
            }
        }
        lines.RemoveAll(l => l.Length == 0);
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>"rfc822; a@b" → "a@b".</summary>
    static string Addr(string? v) => (v ?? "").Split(';', 2).Last().Trim();
}
