using Microsoft.Data.Sqlite;

namespace MailLabs;

/// <summary>
/// The cache's part for messages written here that an IMAP server doesn't have yet (a saved draft, the copy of a sent
/// message): the message is an ordinary row in its folder, with its body and a negative uid, and a row here says it
/// still has to be uploaded. On disk at once, so quitting while the server can't be reached loses nothing (Mailer.UploadPending).
/// </summary>
public static partial class Store
{
    static partial void InitUploads(SqliteConnection c) =>
        Exec(c, "CREATE TABLE IF NOT EXISTS uploads(msg INTEGER PRIMARY KEY, error TEXT NOT NULL DEFAULT '');");

    /// <summary>A message kept here until the server has it; returns its id.</summary>
    public static long InsertPending(long folder, MimeKit.MimeMessage m, MF flags, byte[] raw)
    {
        // Any negative uid nothing else has; then the usual placeholder, minus its own id (as Mailer.Move does).
        var id = Insert(folder, [NewMsg.From(m, -DateTime.UtcNow.Ticks, flags, raw.Length)], [raw])[0];
        using var c = Open();
        Exec(c, "BEGIN IMMEDIATE");
        Exec(c, "UPDATE messages SET uid=-id WHERE id=$1", id);
        Exec(c, "INSERT OR REPLACE INTO uploads(msg) VALUES($1)", id);
        Exec(c, "COMMIT");
        return id;
    }

    /// <summary>What an account still has to upload, oldest first, with why the server refused it last time ("" when it wasn't tried).</summary>
    public static List<(long Msg, string Error)> Uploads(string account) => Query(
        "SELECT u.msg, u.error FROM uploads u JOIN messages m ON m.id=u.msg JOIN folders f ON f.id=m.folder WHERE f.account=$1 ORDER BY u.msg",
        r => (r.GetInt64(0), r.GetString(1)), account);

    public static bool IsPending(long msg) => Scalar("SELECT 1 FROM uploads WHERE msg=$1", msg) is not null;
    public static bool HasPending(long folder) => Scalar("SELECT 1 FROM uploads u JOIN messages m ON m.id=u.msg WHERE m.folder=$1 LIMIT 1", folder) is not null;

    /// <summary>The server has it (or it isn't wanted there any more). False when it was no longer waiting: deleted or sent meanwhile.</summary>
    public static bool Uploaded(long msg) { using var c = Open(); return Exec(c, "DELETE FROM uploads WHERE msg=$1", msg) > 0; }

    public static void UploadFailed(long msg, string why) => Run("UPDATE uploads SET error=$2 WHERE msg=$1", msg, why);
}
