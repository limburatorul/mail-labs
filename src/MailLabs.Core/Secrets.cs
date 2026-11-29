namespace MailLabs;

/// <summary>
/// How passwords are kept, set by each app at start: the Windows app encrypts them for the Windows user (DPAPI),
/// the Linux app keeps them in the desktop's keyring (libsecret: GNOME Keyring, KWallet). Settings only ever hold
/// what <see cref="Save"/> returned.
/// </summary>
public static class Secrets
{
    /// <summary>(account id, address, password) → what settings.json keeps.</summary>
    public static Func<string, string, string, string?> Save = (_, _, _) => null;
    /// <summary>(account id, what settings.json kept) → the password, or null when it can't be had (another user, no keyring).</summary>
    public static Func<string, string, string?> Load = (_, _) => null;
    /// <summary>account id → its password will still be there after a restart. Linux: false when the keyring didn't take it (it then lasts for the session only).</summary>
    public static Func<string, bool> Durable = _ => true;
    /// <summary>Windows only: decrypts a DPAPI blob another app (Outlook) saved for this user.</summary>
    public static Func<byte[], byte[]?> Dpapi = _ => null;
}
