using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A key in the key ring, as the keys list shows it.</summary>
public sealed record PgpKey(string Fingerprint, IReadOnlyList<string> UserIds, DateTime Created, DateTime? Expires,
    bool CanEncrypt, bool CanSign, bool IsOwn, bool Revoked, bool FromAutocrypt)
{
    public string Name => UserIds.FirstOrDefault() ?? "";
    /// <summary>"0BB9 2BF1 20C2 …": what people compare by phone.</summary>
    public string FingerprintShown => string.Join(" ", Enumerable.Range(0, Fingerprint.Length / 4).Select(i => Fingerprint.Substring(i * 4, 4)));
    public bool Expired => Expires is { } e && e < DateTime.UtcNow;
}

/// <summary>What an import took in; <see cref="Problem"/> (translated, "" when none) says what it left out and why.</summary>
public sealed record PgpImport(IReadOnlyList<PgpKey> Keys, string Problem);

public enum PgpEncryption { None, Decrypted, NoKey, WrongPassphrase, NoPassphrase, Failed }
public enum PgpSignature { None, Valid, Invalid, UnknownKey }

/// <summary>What the reader's banner shows. <see cref="Text"/> is translated and ready to show; empty for plain mail.</summary>
public sealed record PgpStatus(PgpEncryption Encryption, PgpSignature Signature, string Signer, string SignerFingerprint, string Text)
{
    public static readonly PgpStatus Plain = new(PgpEncryption.None, PgpSignature.None, "", "", "");
    public bool Encrypted => Encryption != PgpEncryption.None;
    /// <summary>Something the reader should see in warning colours: not decrypted, or a signature that doesn't hold.</summary>
    public bool Problem => Encryption is not (PgpEncryption.None or PgpEncryption.Decrypted) || Signature is PgpSignature.Invalid;
}

/// <summary>Why a message that asked for signing or encryption couldn't be sent; it stays in the outbox.</summary>
public sealed class PgpSendException(string message, Exception? inner = null) : Exception(message, inner);

public sealed partial class Account
{
    /// <summary>Autocrypt: outgoing mail from an address that has a key of yours carries that public key in a header.</summary>
    public bool Autocrypt { get; set; } = true;
}

/// <summary>
/// OpenPGP (PGP/MIME, RFC 3156) and Autocrypt (Level 1). The key rings are Mail Labs' own (pubring.gpg and secring.gpg in
/// Settings.Folder\pgp), not GnuPG's: MimeKit can't read GnuPG 2.1's keybox. Imported keys are trusted as they are; the
/// fingerprint is shown so people can compare it. Secret keys stay encrypted with their passphrase; passphrases live in
/// memory only, for the session, after the first one that works.
/// </summary>
public sealed partial class Pgp
{
    static readonly Lazy<Pgp> shared = new(() => new Pgp(Path.Combine(Settings.Folder, "pgp")));
    public static Pgp Shared => shared.Value;

    const string Request = "X-MailLabs-OpenPGP";
    readonly Ring ctx;
    readonly object gate = new();
    readonly Dictionary<long, string> passphrases = [];

    /// <summary>
    /// Asked when a secret key is needed: (key, as "Name &lt;address&gt; (fingerprint)"; true when the last one was wrong)
    /// → the passphrase, or null when the user cancels. Asked at most three times in a row. Called on the thread that
    /// called <see cref="Open"/> or <see cref="Outgoing"/> (the UI thread for the reader, the outbox timer for sending).
    /// </summary>
    public Func<string, bool, Task<string?>>? AskPassphrase { get; set; }

    public Pgp(string folder)
    {
        Directory.CreateDirectory(folder);
        ctx = new Ring(folder, passphrases);
    }

    sealed class Ring(string folder, Dictionary<long, string> passphrases) : GnuPGContext(folder)
    {
        protected override string GetPasswordForKey(PgpSecretKey key) => passphrases.GetValueOrDefault(key.KeyId, "");
        public void Save() { SavePublicKeyRingBundle(); SaveSecretKeyRingBundle(); }
    }

    /// <summary>Drops the passphrases remembered this session.</summary>
    public void Forget() { lock (gate) passphrases.Clear(); }

    // ---------- keys ----------

    /// <summary>Every key, yours first.</summary>
    public List<PgpKey> Keys()
    {
        lock (gate)
            return ctx.PublicKeyRingBundle.GetKeyRings().Select(Describe)
                .OrderBy(k => !k.IsOwn).ThenBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    PgpKey Describe(PgpPublicKeyRing ring)
    {
        var master = ring.GetPublicKey();
        var secret = ctx.SecretKeyRingBundle.GetSecretKeyRing(master.KeyId);
        var fpr = Fingerprint(master);
        return new(fpr, UserIds(master).ToList(), master.CreationTime, Expiry(master), EncryptionKey(ring) is not null,
            secret is not null && SigningKey(secret) is not null, secret is not null, master.HasRevocation(), Store.IsAutocryptKey(fpr));
    }

    static string Fingerprint(PgpPublicKey k) => Convert.ToHexString(k.GetFingerprint());
    static DateTime? Expiry(PgpPublicKey k) => k.GetValidSeconds() > 0 ? k.CreationTime.AddSeconds(k.GetValidSeconds()) : null;
    static bool Usable(PgpPublicKey k) => !k.HasRevocation() && !(Expiry(k) < DateTime.UtcNow);

    /// <summary>The newest usable encryption key of a ring, a subkey before the primary key.</summary>
    static PgpPublicKey? EncryptionKey(PgpPublicKeyRing ring) =>
        Usable(ring.GetPublicKey()) ? ring.GetPublicKeys().Where(k => k.IsEncryptionKey && Usable(k)).OrderBy(k => k.IsMasterKey).ThenByDescending(k => k.CreationTime).FirstOrDefault() : null;

    static PgpSecretKey? SigningKey(PgpSecretKeyRing ring) =>
        Usable(ring.GetPublicKey()) ? ring.GetSecretKeys().Where(k => k.IsSigningKey && !k.IsPrivateKeyEmpty && Usable(k.PublicKey)).OrderByDescending(k => k.IsMasterKey).FirstOrDefault() : null;

    /// <summary>User ids are UTF-8 (RFC 4880 §5.11); BouncyCastle's GetUserIds() reads them a byte per character.</summary>
    static IEnumerable<string> UserIds(PgpPublicKey k) => k.GetRawUserIds().OfType<byte[]>().Select(b => Encoding.UTF8.GetString(b));

    static bool Matches(PgpPublicKey master, string address) => UserIds(master).Any(uid =>
        (MailboxAddress.TryParse(uid, out var mb) ? mb.Address : uid).Equals(address, StringComparison.OrdinalIgnoreCase));

    PgpPublicKeyRing? RingOf(string fingerprint) =>
        ctx.PublicKeyRingBundle.GetKeyRings().FirstOrDefault(r => Fingerprint(r.GetPublicKey()) == fingerprint);

    /// <summary>Someone's key to encrypt to: one whose user id has the address, else the one Autocrypt brought for it.</summary>
    PgpPublicKeyRing? RingFor(string address) =>
        ctx.PublicKeyRingBundle.GetKeyRings().Where(r => Matches(r.GetPublicKey(), address) && EncryptionKey(r) is not null)
            .OrderByDescending(r => r.GetPublicKey().CreationTime).FirstOrDefault()
        ?? (Store.Autocrypt(address) is { } p && RingOf(p.Fingerprint) is { } r2 && EncryptionKey(r2) is not null ? r2 : null);

    PgpSecretKeyRing? SecretFor(string address) =>
        ctx.SecretKeyRingBundle.GetKeyRings().Where(r => Matches(r.GetPublicKey(), address) && SigningKey(r) is not null)
            .OrderByDescending(r => r.GetPublicKey().CreationTime).FirstOrDefault();

    /// <summary>True when you have a secret key for this address: Sign can be offered, Autocrypt sends it.</summary>
    public bool HasOwnKey(string address)
    {
        if (SmimeAccount(address) is { } a) return Smime.HasOwn(a);
        lock (gate) return SecretFor(address) is not null;
    }

    /// <summary>The account sending as this address with S/MIME instead of OpenPGP, or null.</summary>
    public static Account? SmimeAccount(string address) => Mailer.S.Accounts.FirstOrDefault(a => a.UseSmime && a.Email.Equals(address, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether Sign and Encrypt are offered at all: an OpenPGP key or an S/MIME certificate of yours.</summary>
    public bool AnyOwn() => Mailer.S.Accounts.Any(a => a.UseSmime && Smime.HasOwn(a)) || Keys().Any(k => k.IsOwn);

    /// <summary>The addresses (recipients, and the sender, so Sent stays readable) with no key to encrypt to.</summary>
    public List<MailboxAddress> MissingKeys(IEnumerable<MailboxAddress> people)
    {
        // The callers put the sender in the list: an S/MIME sender asks for certificates instead of keys.
        if (people.Any(p => SmimeAccount(p.Address) is not null)) return Smime.Missing(people.DistinctBy(p => p.Address.ToLowerInvariant()).Where(p => SmimeAccount(p.Address) is null));
        lock (gate) return people.DistinctBy(p => p.Address.ToLowerInvariant()).Where(p => RingFor(p.Address) is null).ToList();
    }

    /// <summary>Autocrypt's advice: everyone has a key and asked for encryption (prefer-encrypt=mutual), so Encrypt can start on.</summary>
    public bool AllMutual(IEnumerable<MailboxAddress> recipients) =>
        recipients.Any() && recipients.All(r => Store.Autocrypt(r.Address) is { Mutual: true }) && MissingKeys(recipients).Count == 0;

    /// <summary>
    /// A new key pair: ed25519 to sign, cv25519 to encrypt (what GnuPG and Thunderbird make by default), protected by the
    /// passphrase, which is remembered for this session. <paramref name="expires"/> null: it never expires.
    /// </summary>
    public Task<PgpKey> Generate(string name, string email, string passphrase, DateTime? expires = null)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new ArgumentException("A passphrase is needed.", nameof(passphrase));
        return Task.Run(() =>
        {
            var random = new SecureRandom();
            var now = DateTime.UtcNow;
            var ed = new Ed25519KeyPairGenerator();
            ed.Init(new Ed25519KeyGenerationParameters(random));
            var x = new X25519KeyPairGenerator();
            x.Init(new X25519KeyGenerationParameters(random));
            var master = new PgpKeyPair(PublicKeyAlgorithmTag.EdDsa_Legacy, ed.GenerateKeyPair(), now);
            var sub = new PgpKeyPair(PublicKeyAlgorithmTag.ECDH, x.GenerateKeyPair(), now);
            long seconds = expires is { } e ? (long)(e.ToUniversalTime() - now).TotalSeconds : 0;

            var own = new PgpSignatureSubpacketGenerator();
            own.SetKeyFlags(false, PgpKeyFlags.CanSign | PgpKeyFlags.CanCertify);
            own.SetPreferredSymmetricAlgorithms(false, [(int)SymmetricKeyAlgorithmTag.Aes256, (int)SymmetricKeyAlgorithmTag.Aes128]);
            own.SetPreferredHashAlgorithms(false, [(int)HashAlgorithmTag.Sha512, (int)HashAlgorithmTag.Sha256]);
            own.SetPreferredCompressionAlgorithms(false, [(int)CompressionAlgorithmTag.Zip, (int)CompressionAlgorithmTag.Uncompressed]);
            own.SetFeature(false, Org.BouncyCastle.Bcpg.Sig.Features.FEATURE_MODIFICATION_DETECTION);
            if (seconds > 0) own.SetKeyExpirationTime(false, seconds);
            var gen = new PgpKeyRingGenerator(Org.BouncyCastle.Bcpg.OpenPgp.PgpSignature.PositiveCertification, master, name.Length > 0 ? $"{name} <{email}>" : email,   // UTF-8 as it is; MailboxAddress would =?encode?= it
                SymmetricKeyAlgorithmTag.Aes256, passphrase.ToCharArray(), true, own.Generate(), null, random);
            var enc = new PgpSignatureSubpacketGenerator();
            enc.SetKeyFlags(false, PgpKeyFlags.CanEncryptCommunications | PgpKeyFlags.CanEncryptStorage);
            if (seconds > 0) enc.SetKeyExpirationTime(false, seconds);
            gen.AddSubKey(sub, enc.Generate(), null);

            var pub = gen.GeneratePublicKeyRing();
            var sec = gen.GenerateSecretKeyRing();
            lock (gate)
            {
                ctx.Import(pub);
                ctx.Import(sec);
                foreach (var k in sec.GetSecretKeys()) passphrases[k.KeyId] = passphrase;
                return Describe(pub);
            }
        });
    }

    /// <summary>Keys from a .asc or .gpg file (public or secret, one or several): what was taken in, and what wasn't and why.</summary>
    /// <remarks>
    /// Secret keys (a gpg --export-secret-keys file, Thunderbird's "Backup Secret Key(s) to File") keep the passphrase
    /// they were exported with, and bring their public part. One without a passphrase is refused: secret keys are only
    /// ever kept encrypted here. Never throws: what couldn't be taken is in <see cref="PgpImport.Problem"/>.
    /// </remarks>
    public PgpImport Import(byte[] data)
    {
        var text = Encoding.ASCII.GetString(data);
        var blocks = text.Contains("-----BEGIN PGP", StringComparison.Ordinal)
            ? Armor().Matches(text).Select(m => Encoding.ASCII.GetBytes(m.Value)).ToList()
            : [data];
        var done = new List<PgpKey>();
        var problems = new List<string>();
        foreach (var block in blocks)
        {
            try
            {
                var f = new PgpObjectFactory(PgpUtilities.GetDecoderStream(new MemoryStream(block)));
                for (var o = f.NextPgpObject(); o is not null; o = f.NextPgpObject())
                    if (o is PgpPublicKeyRing pub) done.Add(Add(pub));
                    else if (o is PgpSecretKeyRing sec && sec.GetSecretKeys().Any(k => !k.IsPrivateKeyEmpty && k.KeyEncryptionAlgorithm == SymmetricKeyAlgorithmTag.Null))
                        problems.Add(T("The secret key of {0} has no passphrase, so it wasn't imported. Give it one where it came from, export it again and import that.", UserIds(sec.GetPublicKey()).FirstOrDefault() ?? ""));
                    else if (o is PgpSecretKeyRing sec2) done.Add(Add(sec2));
            }
            // a file from anywhere: damaged, not a key, or a kind BouncyCastle can't read (v5/v6 keys) — the rest still counts
            catch (Exception e) when (e is not OutOfMemoryException) { problems.Add(T("Part of this file isn't a key Mail Labs can read: {0}", e.Message)); }
        }
        if (done.Count == 0 && problems.Count == 0) problems.Add(T("No OpenPGP key was found in this file."));
        return new(done.DistinctBy(k => k.Fingerprint).ToList(), string.Join(" ", problems.Distinct()));
    }

    [GeneratedRegex(@"-----BEGIN PGP (PUBLIC|PRIVATE) KEY BLOCK-----.*?-----END PGP \1 KEY BLOCK-----", RegexOptions.Singleline)]
    private static partial Regex Armor();

    /// <summary>A public key ring in, replacing what was there for the same key (so a newer copy brings its new subkeys and dates).</summary>
    PgpKey Add(PgpPublicKeyRing ring)
    {
        lock (gate)
        {
            if (ctx.PublicKeyRingBundle.GetPublicKeyRing(ring.GetPublicKey().KeyId) is { } old) ctx.Delete(old);
            ctx.Import(ring);
            return Describe(ring);
        }
    }

    PgpKey Add(PgpSecretKeyRing ring)
    {
        var pub = PublicOf(ring);
        lock (gate)
        {
            if (ctx.SecretKeyRingBundle.GetSecretKeyRing(ring.GetPublicKey().KeyId) is { } old) ctx.Delete(old);
            ctx.Import(ring);
            if (ctx.PublicKeyRingBundle.GetPublicKeyRing(pub.GetPublicKey().KeyId) is null) ctx.Import(pub);
            return Describe(ctx.PublicKeyRingBundle.GetPublicKeyRing(pub.GetPublicKey().KeyId));
        }
    }

    /// <summary>
    /// The public half of a secret key ring. Read back from its bytes first: a ring fresh from PgpKeyRingGenerator writes
    /// its subkeys' public parts as primary-key packets, which would cut the ring after the first key.
    /// </summary>
    static PgpPublicKeyRing PublicOf(PgpSecretKeyRing ring)
    {
        using var ms = new MemoryStream();
        foreach (var k in new PgpSecretKeyRing(ring.GetEncoded()).GetPublicKeys()) k.Encode(ms);
        return new PgpPublicKeyRing(ms.ToArray());
    }

    /// <summary>Keys attached to a message (application/pgp-keys, as Thunderbird attaches them), imported.</summary>
    public List<PgpKey> ImportAttached(MimeMessage m) => KeyParts(m).SelectMany(p => Import(Decoded(p)).Keys).DistinctBy(k => k.Fingerprint).ToList();

    public static bool HasAttachedKey(MimeMessage m) => KeyParts(m).Any();

    static IEnumerable<MimePart> KeyParts(MimeMessage m) => m.BodyParts.OfType<MimePart>().Where(p => p.ContentType.IsMimeType("application", "pgp-keys") && p.Content is not null);

    static byte[] Decoded(MimePart p)
    {
        using var ms = new MemoryStream();
        p.Content!.DecodeTo(ms);
        return ms.ToArray();
    }

    /// <summary>A public key, armored, to save as .asc or paste somewhere.</summary>
    public string ExportPublic(string fingerprint)
    {
        lock (gate)
        {
            var ring = RingOf(fingerprint) ?? throw new KeyNotFoundException(fingerprint);
            return Armored(ring.Encode);
        }
    }

    /// <summary>
    /// Your secret key, armored, still encrypted with its passphrase (as gpg --export-secret-keys --armor writes it): the
    /// backup. Thunderbird and GnuPG import it; so does <see cref="Import"/>.
    /// </summary>
    public string ExportSecret(string fingerprint)
    {
        lock (gate)
        {
            var id = (RingOf(fingerprint) ?? throw new KeyNotFoundException(fingerprint)).GetPublicKey().KeyId;
            var sec = ctx.SecretKeyRingBundle.GetSecretKeyRing(id) ?? throw new KeyNotFoundException(fingerprint);
            return Armored(sec.Encode);
        }
    }

    static string Armored(Action<Stream> write)
    {
        using var ms = new MemoryStream();
        using (var armor = new ArmoredOutputStream(ms)) write(armor);
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    /// <summary>A public key as an attachment, named the way Thunderbird names it (OpenPGP_0x….asc).</summary>
    public MimePart KeyAttachment(string fingerprint) => new("application", "pgp-keys")
    {
        Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes(ExportPublic(fingerprint)))),
        ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
        ContentTransferEncoding = ContentEncoding.SevenBit,
        FileName = $"OpenPGP_0x{fingerprint[^16..]}.asc",
    };

    /// <summary>Removes a key, the secret part too when it is yours: that can't be undone, so the UI asks first.</summary>
    public void Delete(string fingerprint)
    {
        lock (gate)
        {
            if (RingOf(fingerprint) is not { } ring) return;
            var id = ring.GetPublicKey().KeyId;
            if (ctx.SecretKeyRingBundle.GetSecretKeyRing(id) is { } sec)
            {
                foreach (var k in sec.GetSecretKeys()) passphrases.Remove(k.KeyId);
                ctx.Delete(sec);
            }
            ctx.Delete(ring);
            ctx.Save();
        }
        Store.ForgetAutocrypt(fingerprint);
    }

    // ---------- passphrases ----------

    /// <summary>Set by the command line's send: a passphrase that isn't known yet is not asked for, the message just isn't sent.</summary>
    public static readonly AsyncLocal<bool> Unattended = new();

    enum Unlocked { Yes, Wrong, Cancelled }

    async Task<Unlocked> Unlock(PgpSecretKey key, PgpSecretKeyRing ring)
    {
        lock (gate) if (passphrases.ContainsKey(key.KeyId)) return Unlocked.Yes;
        if (Works(key, "")) { Remember(ring, ""); return Unlocked.Yes; }   // a key without a passphrase
        var master = ring.GetPublicKey();
        var who = $"{UserIds(master).FirstOrDefault()} ({Fingerprint(master)[^16..]})";
        for (int i = 0; i < 3; i++)
        {
            if (Unattended.Value || AskPassphrase is null || await AskPassphrase(who, i > 0) is not { } pass) return i == 0 ? Unlocked.Cancelled : Unlocked.Wrong;
            if (await Task.Run(() => Works(key, pass))) { Remember(ring, pass); return Unlocked.Yes; }
        }
        return Unlocked.Wrong;
    }

    void Remember(PgpSecretKeyRing ring, string pass) { lock (gate) foreach (var k in ring.GetSecretKeys()) passphrases[k.KeyId] = pass; }

    static bool Works(PgpSecretKey key, string pass)
    {
        try { return key.ExtractPrivateKey(pass.ToCharArray()) is not null; }
        catch (PgpException) { return false; }
    }

    // ---------- sending ----------

    /// <summary>What the compose window asks for; kept in a private header until <see cref="Outgoing"/> does it, so Undo and Send later keep the plain text.</summary>
    public static void SetRequest(MimeMessage m, bool sign, bool encrypt)
    {
        m.Headers.Remove(Request);
        if (sign || encrypt) m.Headers.Add(Request, string.Join(", ", new[] { sign ? "sign" : null, encrypt ? "encrypt" : null }.OfType<string>()));
    }

    /// <summary>What a draft or an undone message had asked for.</summary>
    public static (bool Sign, bool Encrypt) Requested(MimeMessage m)
    {
        var v = m.Headers[Request] ?? "";
        return (v.Contains("sign", StringComparison.OrdinalIgnoreCase), v.Contains("encrypt", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Called by <see cref="Mailer.Send"/> just before the message goes: adds the Autocrypt header, then signs and/or
    /// encrypts (to every recipient and the sender) as <see cref="SetRequest"/> asked. Throws <see cref="PgpSendException"/>
    /// when that can't be done (no key, no passphrase): the message is then not sent.
    /// </summary>
    public async Task<MimeMessage> Outgoing(Account a, MimeMessage m, CancellationToken ct = default)
    {
        var (sign, encrypt) = Requested(m);
        m.Headers.Remove(Request);
        if (a.UseSmime) return await Task.Run(() => Smime.Outgoing(a, m, sign, encrypt), ct);
        if (m.From.Mailboxes.FirstOrDefault() is not { } from) return m;
        PgpSecretKeyRing? own;
        lock (gate) own = SecretFor(from.Address);
        m.Headers.Remove("Autocrypt");
        if (a.Autocrypt && own is not null) m.Headers.Add("Autocrypt", AutocryptHeader(from.Address, own));
        if (!sign && !encrypt) return m;

        PgpSecretKey? signer = null;
        if (sign)
        {
            signer = own is null ? null : SigningKey(own);
            if (signer is null || own is null) throw new PgpSendException(T("There is no OpenPGP key of yours for {0}, so the message can't be signed.", from.Address));
            var u = await Unlock(signer, own);
            if (u != Unlocked.Yes) throw new PgpSendException(u == Unlocked.Wrong ? T("Wrong passphrase: the message wasn't signed.") : T("No passphrase given: the message wasn't signed."));
        }
        var keys = new List<PgpPublicKey>();
        if (encrypt)
        {
            var people = m.To.Mailboxes.Concat(m.Cc.Mailboxes).Concat(m.Bcc.Mailboxes).Append(from).ToList();
            if (MissingKeys(people) is { Count: > 0 } missing)
                throw new PgpSendException(T("There is no OpenPGP key for {0}, so the message can't be encrypted.", string.Join(", ", missing.Select(x => x.Address))));
            lock (gate) keys = people.Select(p => EncryptionKey(RingFor(p.Address)!)!).DistinctBy(k => k.KeyId).ToList();
        }
        try
        {
            await Task.Run(() =>
            {
                var body = m.Body ?? new TextPart("plain") { Text = "" };
                lock (gate)
                    m.Body = !encrypt ? MultipartSigned.Create(ctx, signer!, DigestAlgorithm.Sha256, body, ct)
                        : signer is null ? MultipartEncrypted.Encrypt(ctx, keys, body, ct)
                        : MultipartEncrypted.SignAndEncrypt(ctx, signer, DigestAlgorithm.Sha256, keys, body, ct);
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)   // whatever BouncyCastle throws, the outbox must keep the message
        { throw new PgpSendException(T("The message couldn't be signed or encrypted: {0}", e.Message), e); }
        return m;
    }

    /// <summary>Autocrypt Level 1: addr and the public key, base64 in pieces so the header folds under the line limit.</summary>
    static string AutocryptHeader(string address, PgpSecretKeyRing own)
    {
        var b64 = Convert.ToBase64String(PublicOf(own).GetEncoded());   // ponytail: the whole public key; Autocrypt suggests one user id only
        return $"addr={address}; keydata=" + string.Join(" ", Enumerable.Range(0, (b64.Length + 71) / 72).Select(i => b64.Substring(i * 72, Math.Min(72, b64.Length - i * 72))));
    }

    // ---------- receiving ----------

    /// <summary>
    /// Autocrypt: takes the sender's key from an incoming Autocrypt header when the message is newer than the last one
    /// seen from that address. Never throws: the header comes from anyone.
    /// </summary>
    public void Collect(MimeMessage m)
    {
        try
        {
            if (m.From.Mailboxes.ToList() is not [var from]) return;
            var headers = m.Headers.Where(h => h.Field.Equals("Autocrypt", StringComparison.OrdinalIgnoreCase)).ToList();
            if (headers.Count != 1) return;   // none, or more than one: the spec says take none
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in headers[0].Value.Split(';'))
            {
                var eq = part.IndexOf('=');
                if (eq > 0) attrs[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
            if (attrs.Keys.Any(k => k is not ("addr" or "keydata" or "prefer-encrypt") && !k.StartsWith('_'))) return;   // an attribute we don't know that isn't optional
            if (!attrs.TryGetValue("addr", out var addr) || !addr.Equals(from.Address, StringComparison.OrdinalIgnoreCase) || !attrs.TryGetValue("keydata", out var data)) return;
            var date = m.Date > DateTimeOffset.UtcNow ? DateTimeOffset.UtcNow : m.Date;
            var seen = Store.Autocrypt(addr);
            if (seen is not null && seen.LastSeen >= date) return;
            var ring = new PgpPublicKeyRing(Convert.FromBase64String(Regex.Replace(data, @"\s", "")));
            if (EncryptionKey(ring) is null) return;
            var fpr = Fingerprint(ring.GetPublicKey());
            lock (gate)
                if (seen is not null && seen.Fingerprint != fpr && RingOf(seen.Fingerprint) is { } old && ctx.SecretKeyRingBundle.GetSecretKeyRing(old.GetPublicKey().KeyId) is null)
                    ctx.Delete(old);   // the sender changed keys: the old Autocrypt one goes
            Add(ring);
            Store.SaveAutocrypt(new(addr.ToLowerInvariant(), fpr, date, attrs.GetValueOrDefault("prefer-encrypt") == "mutual"));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }   // a broken header from a stranger must never stop the sync
    }

    /// <summary>
    /// The message to show, decrypted when it is encrypted to one of your keys (PGP/MIME, or an inline PGP block in plain
    /// text), with its signature checked. The message given isn't changed: the cache keeps the encrypted original and
    /// search never sees the plaintext. Never throws for ordinary failures; they are in the status.
    /// </summary>
    public async Task<(MimeMessage Message, PgpStatus Status)> Open(MimeMessage m, CancellationToken ct = default)
    {
        Collect(m);
        if (Smime.Is(m))
        {
            var to = m.To.Mailboxes.Concat(m.Cc.Mailboxes).Select(x => x.Address).ToList();
            var acc = Mailer.S.Accounts.FirstOrDefault(x => x.UseSmime && to.Contains(x.Email, StringComparer.OrdinalIgnoreCase))
                ?? Mailer.S.Accounts.FirstOrDefault(Smime.HasOwn);
            return await Task.Run(() => Smime.Open(m, acc), ct);
        }
        try
        {
            if (m.Body is MultipartEncrypted enc && enc.Count == 2 && enc[1] is MimePart { Content: not null } cipher)
                return await Decrypt(m, Decoded(cipher), raw =>
                {
                    MimeEntity body = enc.Decrypt(ctx, out var sigs, ct);
                    if (body is MultipartSigned inner) { sigs = inner.Verify(ctx, ct); body = inner[0]; }   // signed, then encrypted
                    return (body, sigs);
                });
            if (m.Body is MultipartSigned signed && (signed.ContentType.Parameters["protocol"] ?? "").Contains("pgp-signature", StringComparison.OrdinalIgnoreCase))
            {
                DigitalSignatureCollection sigs;
                lock (gate) sigs = signed.Verify(ctx, ct);
                var status = Judge(PgpEncryption.None, sigs);
                return (Shown(m, signed[0]), status);
            }
            if (m.BodyParts.OfType<TextPart>().FirstOrDefault(p => p.IsPlain && !p.IsAttachment && p.Text.Contains("-----BEGIN PGP MESSAGE-----", StringComparison.Ordinal)) is { } inline
                && Inline().Match(inline.Text) is { Success: true } block)
                return await Decrypt(m, Encoding.ASCII.GetBytes(block.Value), raw =>
                {
                    using var output = new MemoryStream();
                    var sigs = ctx.DecryptTo(new MemoryStream(raw), output, ct);
                    var text = Encoding.UTF8.GetString(output.ToArray());
                    return (new TextPart("plain") { Text = inline.Text.Replace(block.Value, text) }, sigs);
                });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { return (m, new(PgpEncryption.Failed, PgpSignature.None, "", "", T("This message couldn't be checked: {0}", e.Message))); }
        return (m, PgpStatus.Plain);
    }

    [GeneratedRegex(@"-----BEGIN PGP MESSAGE-----.*?-----END PGP MESSAGE-----", RegexOptions.Singleline)]
    private static partial Regex Inline();

    async Task<(MimeMessage, PgpStatus)> Decrypt(MimeMessage m, byte[] cipher, Func<byte[], (MimeEntity, DigitalSignatureCollection?)> run)
    {
        PgpSecretKey? key = null;
        PgpSecretKeyRing? ring = null;
        lock (gate)
            foreach (var id in KeyIds(cipher))
                if (ctx.SecretKeyRingBundle.GetSecretKeyRing(id) is { } r) { ring = r; key = r.GetSecretKey(id); break; }
        if (key is null || ring is null) return (m, Status(PgpEncryption.NoKey));
        var u = await Unlock(key, ring);
        if (u != Unlocked.Yes) return (m, Status(u == Unlocked.Wrong ? PgpEncryption.WrongPassphrase : PgpEncryption.NoPassphrase));
        try
        {
            var (body, sigs) = await Task.Run(() => { lock (gate) return run(cipher); });
            return (Shown(m, body), Judge(PgpEncryption.Decrypted, sigs));
        }
        catch (Exception e) when (e is not OperationCanceledException)   // damaged or tampered ciphertext: BouncyCastle has many ways to say so
        { return (m, new(PgpEncryption.Failed, PgpSignature.None, "", "", T("This message couldn't be decrypted: {0}", e.Message))); }
    }

    /// <summary>The keys an OpenPGP message is encrypted to.</summary>
    static List<long> KeyIds(byte[] cipher)
    {
        var f = new PgpObjectFactory(PgpUtilities.GetDecoderStream(new MemoryStream(cipher)));
        for (var o = f.NextPgpObject(); o is not null; o = f.NextPgpObject())
            if (o is PgpEncryptedDataList list) return list.GetEncryptedDataObjects().OfType<PgpPublicKeyEncryptedData>().Select(d => d.KeyId).ToList();
        return [];
    }

    static MimeMessage Shown(MimeMessage m, MimeEntity body)
    {
        var shown = new MimeMessage();
        shown.Headers.Clear();
        foreach (var h in m.Headers) shown.Headers.Add(h.Clone());
        shown.Body = body;
        return shown;
    }

    static PgpStatus Status(PgpEncryption e) => new(e, PgpSignature.None, "", "", Words(e, PgpSignature.None, ""));

    static PgpStatus Judge(PgpEncryption e, DigitalSignatureCollection? sigs)
    {
        if (sigs is not { Count: > 0 }) return new(e, PgpSignature.None, "", "", Words(e, PgpSignature.None, ""));
        var s = sigs[0];
        var cert = s.SignerCertificate as OpenPgpDigitalCertificate;
        var who = cert is null ? "" : UserIds(cert.KeyRing.GetPublicKey()).FirstOrDefault() ?? cert.Email ?? "";   // not cert.Name: it reads UTF-8 names as Latin-1
        PgpSignature sig;
        try { sig = s.Verify() ? PgpSignature.Valid : PgpSignature.Invalid; }
        catch (DigitalSignatureVerifyException) { sig = cert is null ? PgpSignature.UnknownKey : PgpSignature.Invalid; }
        return new(e, sig, who, cert?.Fingerprint.ToUpperInvariant() ?? "", Words(e, sig, who));
    }

    static string Words(PgpEncryption e, PgpSignature s, string who) => string.Join(" ", new[]
    {
        e switch
        {
            PgpEncryption.Decrypted => T("Encrypted."),
            PgpEncryption.NoKey => T("This message is encrypted to a key you don't have."),
            PgpEncryption.WrongPassphrase => T("Wrong passphrase: the message stays encrypted."),
            PgpEncryption.NoPassphrase => T("The message stays encrypted until you give the passphrase."),
            _ => "",
        },
        s switch
        {
            PgpSignature.Valid => T("Signed by {0}.", who),
            PgpSignature.Invalid => T("The signature by {0} doesn't match: the message was changed after it was signed.", who),
            PgpSignature.UnknownKey => T("Signed with a key you don't have, so the signature can't be checked."),
            _ => "",
        },
    }.Where(x => x.Length > 0));
}
