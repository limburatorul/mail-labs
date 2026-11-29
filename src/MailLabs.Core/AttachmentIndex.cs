using System.IO;
using MimeKit;

namespace MailLabs;

public enum AttachmentKind { Image = 1, Pdf = 2, Document = 3, Archive = 4, Other = 5 }

/// <summary>
/// One file in a cached message. To open or save it: load the message (Mailer.LoadBody(Store.Message(MessageId))) and
/// take <see cref="AttachmentIndex.Part"/>(mime, Part), the same MimeEntity the reader's attachment list shows.
/// </summary>
public sealed record AttachmentRow(long MessageId, int Part, string Name, string MimeType, long Size, bool Inline, AttachmentKind Kind,
    long Folder, string FromName, string FromAddr, string Subject, DateTimeOffset Date);

/// <summary>Every attachment of the bodies in the cache, indexed when a body is stored (Store.Insert with raws, Store.SaveBody).</summary>
public static class AttachmentIndex
{
    internal sealed record Found(int Part, string Name, string Mime, long Size, string Cid, bool Inline, AttachmentKind Kind);

    static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".odt", ".rtf", ".txt", ".md", ".xls", ".xlsx", ".xlsm", ".ods", ".csv", ".ppt", ".pptx", ".odp", ".pages", ".numbers", ".key", ".epub",
    };
    static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z", ".gz", ".tgz", ".tar", ".bz2", ".xz", ".zst", ".cab" };

    public static AttachmentKind KindOf(string name, string mime)
    {
        var ext = Path.GetExtension(name);
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return AttachmentKind.Image;
        if (mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return AttachmentKind.Pdf;
        if (Archives.Contains(ext) || mime.Contains("zip", StringComparison.OrdinalIgnoreCase) || mime.Contains("compressed", StringComparison.OrdinalIgnoreCase)) return AttachmentKind.Archive;
        if (Documents.Contains(ext) || mime.Contains("officedocument", StringComparison.OrdinalIgnoreCase) || mime.Contains("opendocument", StringComparison.OrdinalIgnoreCase)
            || mime is "application/msword" or "application/vnd.ms-excel" or "application/vnd.ms-powerpoint") return AttachmentKind.Document;
        return AttachmentKind.Other;
    }

    /// <summary>
    /// The files of a message: parts marked as attachments, parts with a file name, inline pictures (Content-ID), attached
    /// messages. Part is the index in MimeMessage.BodyParts. The body's own text and HTML are not files.
    /// </summary>
    internal static IEnumerable<Found> PartsOf(MimeMessage m)
    {
        if (Encrypted(m)) yield break;   // its files are inside the ciphertext: none until it's opened
        int i = -1;
        foreach (var e in m.BodyParts)
        {
            i++;
            if (CryptoPart(e)) continue;
            if (e is MessagePart mp)
            {
                yield return new(i, (mp.Message?.Subject is { Length: > 0 } s ? s : "message") + ".eml", "message/rfc822", 0, "", false, AttachmentKind.Other);
                continue;
            }
            if (e is not MimePart p) continue;
            bool named = p.FileName is { Length: > 0 }, cid = p.ContentId is { Length: > 0 };
            if (!p.IsAttachment && !named && !(cid && p is not TextPart)) continue;
            var mime = p.ContentType.MimeType;
            var name = named ? p.FileName! : (cid ? p.ContentId!.Trim('<', '>') : "attachment");
            // The encoded length is at hand without decoding; base64 is about 4/3 of the file.
            long size = p.Content?.Stream is { CanSeek: true } st ? st.Length : 0;
            if (p.ContentTransferEncoding == ContentEncoding.Base64) size = size * 3 / 4;
            bool inline = !p.IsAttachment && cid;
            yield return new(i, name, mime, size, cid ? p.ContentId!.Trim('<', '>') : "", inline, KindOf(name, mime));
        }
    }

    /// <summary>The whole message is PGP/MIME or S/MIME encrypted.</summary>
    public static bool Encrypted(MimeMessage m) => m.Body?.ContentType is { } t
        && (t.IsMimeType("multipart", "encrypted") || t.IsMimeType("application", "pkcs7-mime") || t.IsMimeType("application", "x-pkcs7-mime"));

    /// <summary>A signature or the PGP/MIME control part: belongs to the signing or encryption, not a file the sender attached.</summary>
    public static bool CryptoPart(MimeEntity e) => e.ContentType.MimeType.ToLowerInvariant() is "application/pgp-signature" or "application/pgp-encrypted"
        or "application/pkcs7-signature" or "application/x-pkcs7-signature";

    /// <summary>Files the sender attached, as the list's paperclip means it.</summary>
    /// <summary>The files the reader lists under a message (and Save all writes): none while it is encrypted, never the signature parts.</summary>
    public static IEnumerable<MimeEntity> Files(MimeMessage m) => Encrypted(m) ? [] : m.Attachments.Where(a => !CryptoPart(a));

    public static bool HasFiles(MimeMessage m) => !Encrypted(m) && m.Attachments.Any(a => !CryptoPart(a));

    /// <summary>The part an AttachmentRow points at, in the loaded message.</summary>
    public static MimeEntity? Part(MimeMessage m, int part) => m.BodyParts.ElementAtOrDefault(part);

    /// <summary>
    /// Attachments, newest message first. Account and folder narrow where; kind by type; sender matches the From address
    /// or name; person is anyone the file went between (from them, or sent to them); name searches the file name.
    /// Inline pictures (logos, signatures) only with <paramref name="inline"/>. Trash and Spam are left out unless a folder is given.
    /// </summary>
    public static List<AttachmentRow> Find(string? account = null, long folder = 0, AttachmentKind? kind = null, string? sender = null,
        string? person = null, string? name = null, bool inline = false, int limit = 500)
    {
        var where = new List<string> { folder > 0 ? "m.folder=$2" : "f.role NOT IN ('trash','spam')" };
        if (account is not null) where.Add("f.account=$1");
        if (kind is not null) where.Add("a.kind=$3");
        if (sender is { Length: > 0 }) where.Add("(instr(lower(m.from_addr), lower($4)) > 0 OR instr(lower(m.from_name), lower($4)) > 0)");
        if (person is { Length: > 0 }) where.Add("(m.from_addr=$5 COLLATE NOCASE OR (f.role='sent' AND (instr(lower(m.to_addr), lower($5)) > 0 OR instr(lower(m.cc), lower($5)) > 0)))");
        if (name is { Length: > 0 }) where.Add("instr(lower(a.name), lower($6)) > 0");
        if (!inline) where.Add("a.inline=0");
        return Store.Query($"""
            SELECT a.msg, a.part, a.name, a.mime, a.size, a.inline, a.kind, m.folder, m.from_name, m.from_addr, m.subject, m.date
            FROM attachments a JOIN messages m ON m.id=a.msg JOIN folders f ON f.id=m.folder
            WHERE {string.Join(" AND ", where)} ORDER BY m.date DESC, a.part LIMIT $7
            """, r => new AttachmentRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5) != 0, (AttachmentKind)r.GetInt32(6),
                r.GetInt64(7), r.GetString(8), r.GetString(9), r.GetString(10), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(11))),
            account, folder, (int?)kind, sender, person, name, limit);
    }
}
