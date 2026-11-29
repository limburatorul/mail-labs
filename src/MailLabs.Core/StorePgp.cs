using Microsoft.Data.Sqlite;

namespace MailLabs;

/// <summary>Autocrypt: whose key came in which mail header. The keys themselves are in the key ring (<see cref="Pgp"/>).</summary>
public sealed record AutocryptPeer(string Address, string Fingerprint, DateTimeOffset LastSeen, bool Mutual);

public static partial class Store
{
    static partial void InitPgp(SqliteConnection c) => Exec(c, """
        CREATE TABLE IF NOT EXISTS autocrypt(addr TEXT PRIMARY KEY COLLATE NOCASE, fingerprint TEXT NOT NULL,
            last_seen INTEGER NOT NULL, mutual INTEGER NOT NULL) WITHOUT ROWID;
        """);

    public static AutocryptPeer? Autocrypt(string address) =>
        Query("SELECT addr, fingerprint, last_seen, mutual FROM autocrypt WHERE addr=$1",
            r => new AutocryptPeer(r.GetString(0), r.GetString(1), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)), r.GetInt64(3) != 0), address).FirstOrDefault();

    public static void SaveAutocrypt(AutocryptPeer p) =>
        Run("INSERT OR REPLACE INTO autocrypt(addr, fingerprint, last_seen, mutual) VALUES($1,$2,$3,$4)", p.Address, p.Fingerprint, p.LastSeen.ToUnixTimeSeconds(), p.Mutual ? 1 : 0);

    public static bool IsAutocryptKey(string fingerprint) => Scalar("SELECT 1 FROM autocrypt WHERE fingerprint=$1", fingerprint) is not null;

    public static void ForgetAutocrypt(string fingerprint) => Run("DELETE FROM autocrypt WHERE fingerprint=$1", fingerprint);
}
