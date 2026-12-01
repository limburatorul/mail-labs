using System.Security.Cryptography;

namespace MailLabs;

/// <summary>
/// Pictures for the message list's avatars (Settings.ShowAvatars): the photo in a contact's card, which came with the
/// address book, so nothing is fetched for it. Kept as files under avatars\ for the windows to show; no picture: initials.
/// </summary>
public static class Avatars
{
    static readonly string Dir = Path.Combine(Settings.Folder, "avatars");
    static readonly Lock gate = new();
    static Dictionary<string, string>? photos;

    /// <summary>The contacts changed: read their pictures again when next asked.</summary>
    public static void Forget() { lock (gate) photos = null; }

    /// <summary>The file with the sender's picture, or null.</summary>
    public static string? Photo(string address)
    {
        if (address.Length == 0) return null;
        lock (gate)
        {
            photos ??= Load();
            return photos.GetValueOrDefault(address.ToLowerInvariant());
        }
    }

    static Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>();
        foreach (var (email, raw) in Store.ContactCards())
        {
            if (map.ContainsKey(email) || Pim.Photo(raw) is not { Length: > 0 } bytes) continue;
            var file = Path.Combine(Dir, Convert.ToHexString(SHA256.HashData(bytes))[..32] + ".img");
            try
            {
                if (!File.Exists(file)) { Directory.CreateDirectory(Dir); File.WriteAllBytes(file, bytes); }
                map[email] = file;
            }
            catch (IOException) { }   // a full or read-only disk: initials for this one
        }
        return map;
    }
}
