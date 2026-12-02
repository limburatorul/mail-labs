using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace MailLabs;

/// <summary>
/// Passwords sealed with a key that lives in the Android Keystore and never leaves it (AES-256-GCM): settings hold
/// only the sealed text, as on Windows with DPAPI. Another app, or a copy of the files, can't open it.
/// </summary>
static class AndroidSecrets
{
    const string Alias = "mail-labs-secrets", Store = "AndroidKeyStore", Kind = "AES/GCM/NoPadding";

    static IKey? key;

    /// <summary>Asked of the Keystore once: opening it for every password cost a sixth of a second at each start.</summary>
    static IKey Key() => key ??= Open();

    static IKey Open()
    {
        var store = KeyStore.GetInstance(Store)!;
        store.Load(null);
        if (store.GetKey(Alias, null) is { } key) return key;
        var maker = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Store)!;
        maker.Init(new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!.SetKeySize(256)!.Build());
        return maker.GenerateKey()!;
    }

    public static void Use()
    {
        Secrets.Save = (_, _, password) =>
        {
            var c = Cipher.GetInstance(Kind)!;
            c.Init(CipherMode.EncryptMode, Key());   // the Keystore picks the nonce (12 bytes)
            return Convert.ToBase64String([.. c.GetIV()!, .. c.DoFinal(Encoding.UTF8.GetBytes(password))!]);
        };
        Secrets.Load = (_, secret) =>
        {
            try
            {
                var b = Convert.FromBase64String(secret);
                var c = Cipher.GetInstance(Kind)!;
                c.Init(CipherMode.DecryptMode, Key(), new GCMParameterSpec(128, b, 0, 12));
                return Encoding.UTF8.GetString(c.DoFinal(b, 12, b.Length - 12)!);
            }
            catch (Exception e) when (e is FormatException or GeneralSecurityException or Java.Lang.IllegalArgumentException) { return null; }   // not ours, or the key is gone (the app's data was restored elsewhere)
        };
    }
}
