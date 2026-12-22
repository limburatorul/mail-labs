using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// A backup in one file (.mlbackup, a zip): the parts asked for, each restorable on its own, here or on another computer.
/// Passwords travel only encrypted under a passphrase the user picks (PBKDF2 + AES-GCM); without it accounts come back
/// without them. The mail database and the OpenPGP keys can't be swapped under a running app: they wait next to the
/// data (".restore") and take their place at the next start (<see cref="FinishRestore"/>).
/// </summary>
public static class Backup
{
    [Flags]
    public enum Part { None = 0, Accounts = 1, Signatures = 2, Filters = 4, Mail = 8, Settings = 16, All = 31 }

    public static readonly (Part Part, string Name)[] Parts =
    [
        (Part.Accounts, /*T*/ "Accounts"), (Part.Signatures, /*T*/ "Signatures"), (Part.Filters, /*T*/ "Filters"),
        (Part.Mail, /*T*/ "Mail, contacts, calendar and tasks"), (Part.Settings, /*T*/ "Everything else: settings, templates, rules, OpenPGP keys"),
    ];

    const int Format = 1, Rounds = 600_000;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>Writes the parts to <paramref name="file"/>. A passphrase, when given, carries the accounts' passwords.</summary>
    public static void Create(string file, Settings s, Part parts, string? passphrase)
    {
        var tmp = file + ".tmp";
        File.Delete(tmp);   // left by a backup that was cut short
        try { Fill(tmp, s, parts, passphrase); }
        catch { File.Delete(tmp); throw; }
        File.Move(tmp, file, overwrite: true);
    }

    static void Fill(string tmp, Settings s, Part parts, string? passphrase)
    {
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            var node = JsonSerializer.SerializeToNode(s, Json)!.AsObject();
            var kept = new JsonObject();
            void Keep(string name) { if (node[name] is { } v) kept[name] = v.DeepClone(); }
            if (parts.HasFlag(Part.Settings)) kept = node;
            else
            {
                if (parts.HasFlag(Part.Accounts)) { Keep(nameof(Settings.Accounts)); Keep(nameof(Settings.AccountGroups)); }
                if (parts.HasFlag(Part.Signatures)) Keep(nameof(Settings.Signatures));
                if (parts.HasFlag(Part.Filters)) Keep(nameof(Settings.Rules));
            }
            if (!parts.HasFlag(Part.Accounts)) { kept.Remove(nameof(Settings.Accounts)); kept.Remove(nameof(Settings.AccountGroups)); }
            if (kept[nameof(Settings.Accounts)] is JsonArray accounts)
                foreach (var a in accounts.OfType<JsonObject>()) a.Remove(nameof(Account.Secret));   // this computer's way of keeping it means nothing elsewhere
            kept.Remove(nameof(Settings.DeepLSecret));
            Write(zip, "settings.json", Encoding.UTF8.GetBytes(kept.ToJsonString(Json)));

            if (parts.HasFlag(Part.Accounts) && !string.IsNullOrEmpty(passphrase))
                Write(zip, "passwords.bin", Seal(Transfer.Pack(s.Accounts), passphrase));
            if (parts.HasFlag(Part.Mail))
            {
                var db = Path.Combine(Path.GetTempPath(), $"ml-backup-{Guid.NewGuid():N}.db");
                try
                {
                    Store.CopyTo(db);   // a consistent copy while the app goes on writing
                    zip.CreateEntryFromFile(db, "mail.db", CompressionLevel.Fastest);
                }
                finally { File.Delete(db); }
            }
            if (parts.HasFlag(Part.Settings) && Directory.Exists(PgpFolder))
                foreach (var f in Directory.GetFiles(PgpFolder)) zip.CreateEntryFromFile(f, "pgp/" + Path.GetFileName(f));
            Write(zip, "backup.json", JsonSerializer.SerializeToUtf8Bytes(new Manifest(Format, parts, !string.IsNullOrEmpty(passphrase) && parts.HasFlag(Part.Accounts), DateTimeOffset.Now)));
        }
    }

    public sealed record Manifest(int Format, Part Parts, bool Passwords, DateTimeOffset Made);

    /// <summary>What a backup file holds; null when it isn't one this version can read.</summary>
    public static Manifest? Read(string file)
    {
        try
        {
            using var zip = ZipFile.OpenRead(file);
            if (zip.GetEntry("backup.json") is not { } e) return null;
            using var st = e.Open();
            var m = JsonSerializer.Deserialize<Manifest>(st);
            return m is { Format: <= Format } ? m : null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Brings back the parts asked for into <paramref name="s"/> (saved by the caller). Accounts, signatures and filters
    /// join those here, replacing any with the same id or name; "Everything else" replaces the settings. Null when done,
    /// or why not (a wrong passphrase changes nothing). True in the second value: a restart finishes it.
    /// </summary>
    public static (string? Error, bool Restart) Restore(string file, Settings s, Part parts, string? passphrase)
    {
        using var zip = ZipFile.OpenRead(file);
        var from = JsonNode.Parse(ReadAll(zip, "settings.json") ?? "{}"u8.ToArray())!.AsObject();
        List<Account>? withPasswords = null;
        if (parts.HasFlag(Part.Accounts) && Bytes(zip, "passwords.bin") is { } sealedPasswords && !string.IsNullOrEmpty(passphrase))
        {
            if (Open(sealedPasswords, passphrase) is not { } plain) return (T("That passphrase doesn't open this backup."), false);
            try { withPasswords = Transfer.Unpack(plain); }   // stored here the way this computer keeps them
            catch (FormatException) { return (T("This backup's passwords can't be read."), false); }
        }
        var b = from.Deserialize<Settings>(Json) ?? new();
        bool restart = false;
        if (parts.HasFlag(Part.Settings))
        {
            // Everything but what has a part of its own, which keeps what is here unless that part was asked for too.
            var keep = (s.Accounts, s.AccountGroups, s.Signatures, s.Rules);
            foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanRead && p.CanWrite && from.ContainsKey(p.Name))) p.SetValue(s, p.GetValue(b));
            (s.Accounts, s.AccountGroups, s.Signatures, s.Rules) = keep;
            restart = true;   // the windows read most of them once
            if (zip.Entries.Any(e => e.FullName.StartsWith("pgp/", StringComparison.Ordinal)))
            {
                var dir = PgpFolder + ".restore";
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("pgp/", StringComparison.Ordinal) && e.Name.Length > 0)) e.ExtractToFile(Path.Combine(dir, e.Name));
            }
        }
        if (parts.HasFlag(Part.Accounts))
        {
            foreach (var a in b.Accounts)
            {
                var pw = withPasswords?.FirstOrDefault(x => x.Id == a.Id);
                var here = s.Accounts.FirstOrDefault(x => x.Id == a.Id);
                s.Accounts.RemoveAll(x => x.Id == a.Id);
                a.Secret = pw?.Secret ?? here?.Secret;   // no password in the backup: one that works here stays
                a.SmimeSecret = here?.SmimeSecret ?? a.SmimeSecret;
                s.Accounts.Add(a);
            }
            foreach (var g in b.AccountGroups) { s.AccountGroups.RemoveAll(x => x.Name == g.Name); s.AccountGroups.Add(g); }
            restart = true;   // their connections start with the app
        }
        if (parts.HasFlag(Part.Signatures))
        {
            s.Signatures.RemoveAll(x => b.Signatures.Any(y => y.Name == x.Name));
            s.Signatures.AddRange(b.Signatures);
        }
        if (parts.HasFlag(Part.Filters))
        {
            s.Rules.RemoveAll(x => b.Rules.Any(y => y.Name == x.Name));   // several can share a name ("New filter"): all of them come back
            s.Rules.AddRange(b.Rules);
        }
        if (parts.HasFlag(Part.Mail) && zip.GetEntry("mail.db") is { } db)
        {
            db.ExtractToFile(Store.DbPath + ".restore", overwrite: true);
            restart = true;
        }
        return (null, restart);
    }

    /// <summary>At start, before the database opens: a restored database and keys take the place of the old ones.</summary>
    public static void FinishRestore()
    {
        var db = Store.DbPath + ".restore";
        if (File.Exists(db))
        {
            foreach (var old in new[] { Store.DbPath + "-wal", Store.DbPath + "-shm" }) File.Delete(old);
            File.Move(db, Store.DbPath, overwrite: true);
        }
        var pgp = PgpFolder + ".restore";
        if (Directory.Exists(pgp))
        {
            if (Directory.Exists(PgpFolder)) Directory.Delete(PgpFolder, true);
            Directory.Move(pgp, PgpFolder);
        }
    }

    static string PgpFolder => Path.Combine(Settings.Folder, "pgp");

    static void Write(ZipArchive zip, string name, byte[] data)
    {
        using var st = zip.CreateEntry(name).Open();
        st.Write(data);
    }

    static byte[]? Bytes(ZipArchive zip, string name) => ReadAll(zip, name);
    static byte[]? ReadAll(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } e) return null;
        using var st = e.Open();
        using var ms = new MemoryStream();
        st.CopyTo(ms);
        return ms.ToArray();
    }

    // salt(16) | nonce(12) | tag(16) | ciphertext
    internal static byte[] Seal(byte[] plain, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Rounds, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plain, cipher, tag);
        return [.. salt, .. nonce, .. tag, .. cipher];
    }

    internal static byte[]? Open(byte[] data, string passphrase)
    {
        if (data.Length < 44) return null;
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, data.AsSpan(0, 16), Rounds, HashAlgorithmName.SHA256, 32);
        var plain = new byte[data.Length - 44];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(data.AsSpan(16, 12), data.AsSpan(44), data.AsSpan(28, 16), plain);
            return plain;
        }
        catch (AuthenticationTagMismatchException) { return null; }
    }
}
