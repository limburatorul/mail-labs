using System.Security.Cryptography.X509Certificates;
using MimeKit;
using MimeKit.Cryptography;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// S/MIME, beside OpenPGP: an account's own certificate (a .p12 the user imports; its password kept as passwords are)
/// signs and decrypts; the certificates of others come from the signed mail they send. Files sit in the pgp folder, so a
/// backup takes them along (the .p12 password doesn't travel: it is asked for again after a restore).
/// </summary>
public static class Smime
{
    static string Folder => Path.Combine(Settings.Folder, "pgp");
    static string OwnFile(Account a) => Path.Combine(Folder, $"smime-{a.Id}.p12");
    static string TheirFile(string address) => Path.Combine(Folder, "smime-" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(address.ToLowerInvariant())) + ".cer");

    public static bool HasOwn(Account a) => File.Exists(OwnFile(a));

    /// <summary>The certificate's subject, or null when the file or its password is wrong or it holds no private key.</summary>
    public static string? Import(Account a, byte[] p12, string password)
    {
        try
        {
            using var cert = X509CertificateLoader.LoadPkcs12(p12, password, X509KeyStorageFlags.EphemeralKeySet);
            if (!cert.HasPrivateKey) return null;
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(OwnFile(a), p12);
            a.SmimeSecret = Secrets.Save(a.Id + ".smime", a.Email, password);
            return cert.Subject;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    public static void Remove(Account a) { File.Delete(OwnFile(a)); a.SmimeSecret = null; a.UseSmime = false; }

    /// <summary>Addresses with no certificate here, so mail to them can't be encrypted.</summary>
    public static List<MailboxAddress> Missing(IEnumerable<MailboxAddress> people) => [.. people.Where(p => !File.Exists(TheirFile(p.Address)))];

    /// <summary>A context holding the account's own certificate and every collected one.</summary>
    static TemporarySecureMimeContext Context(Account? a)
    {
        var ctx = new TemporarySecureMimeContext();
        if (a is not null && HasOwn(a))
        {
            var pass = a.SmimeSecret is null ? null : Secrets.Load(a.Id + ".smime", a.SmimeSecret);
            using var f = File.OpenRead(OwnFile(a));
            ctx.Import(f, pass ?? "");
        }
        if (Directory.Exists(Folder))
            foreach (var cer in Directory.GetFiles(Folder, "smime-*.cer"))
                ctx.Import(new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(File.ReadAllBytes(cer)));
        return ctx;
    }

    /// <summary>Signs and/or encrypts (to every recipient and the sender). Throws <see cref="PgpSendException"/> when it can't: the message then isn't sent.</summary>
    public static MimeMessage Outgoing(Account a, MimeMessage m, bool sign, bool encrypt)
    {
        if (!sign && !encrypt) return m;
        var from = m.From.Mailboxes.First();
        if (!HasOwn(a)) throw new PgpSendException(T("There is no S/MIME certificate for {0}, so the message can't be signed or encrypted.", from.Address));
        var people = m.To.Mailboxes.Concat(m.Cc.Mailboxes).Concat(m.Bcc.Mailboxes).ToList();
        if (encrypt && Missing(people.Where(p => !p.Address.Equals(from.Address, StringComparison.OrdinalIgnoreCase))) is { Count: > 0 } missing)
            throw new PgpSendException(T("There is no S/MIME certificate for {0}, so the message can't be encrypted.", string.Join(", ", missing.Select(x => x.Address))));
        try
        {
            // Signer and recipients given whole, not looked up by address: the lookup wants a chain to a trusted root.
            using var ctx = Context(a);
            var pass = a.SmimeSecret is null ? null : Secrets.Load(a.Id + ".smime", a.SmimeSecret);
            using var f = File.OpenRead(OwnFile(a));
            var signer = new CmsSigner(f, pass ?? "") { DigestAlgorithm = DigestAlgorithm.Sha256 };
            var recipients = new CmsRecipientCollection { new CmsRecipient(signer.Certificate) };
            foreach (var p in people.Where(p => !p.Address.Equals(from.Address, StringComparison.OrdinalIgnoreCase)).DistinctBy(p => p.Address.ToLowerInvariant()))
                recipients.Add(new CmsRecipient(new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(File.ReadAllBytes(TheirFile(p.Address)))));
            var body = m.Body ?? new TextPart("plain") { Text = "" };
            m.Body = !encrypt ? MultipartSigned.Create(ctx, signer, body)
                : !sign ? ApplicationPkcs7Mime.Encrypt(ctx, recipients, body)
                : ApplicationPkcs7Mime.SignAndEncrypt(ctx, signer, recipients, body);
            return m;
        }
        catch (Exception e) { throw new PgpSendException(T("The message couldn't be signed or encrypted: {0}", e.Message), e); }
    }

    /// <summary>Whether a message is S/MIME (signed or encrypted); <see cref="Open"/> handles it.</summary>
    public static bool Is(MimeMessage m) => m.Body is ApplicationPkcs7Mime
        || m.Body is MultipartSigned s && (s.ContentType.Parameters["protocol"] ?? "").Contains("pkcs7-signature", StringComparison.OrdinalIgnoreCase);

    /// <summary>The message to show, decrypted with the receiving account's certificate, its signature checked and the signer's certificate kept. Never throws.</summary>
    public static (MimeMessage Message, PgpStatus Status) Open(MimeMessage m, Account? a)
    {
        try
        {
            using var ctx = Context(a);
            var enc = PgpEncryption.None;
            MimeEntity body = m.Body;
            if (body is ApplicationPkcs7Mime p7 && p7.SecureMimeType == SecureMimeType.EnvelopedData)
            {
                if (a is null || !HasOwn(a)) return (m, new(PgpEncryption.NoKey, PgpSignature.None, "", "", T("This message is encrypted to a key you don't have.")));
                body = p7.Decrypt(ctx);
                enc = PgpEncryption.Decrypted;
            }
            DigitalSignatureCollection? sigs = null;
            byte[] cms = [];
            if (body is ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.SignedData } opaque) { cms = Bytes(opaque); sigs = opaque.Verify(ctx, out var inner); body = inner; }
            else if (body is MultipartSigned signed) { if (signed.Count > 1 && signed[1] is MimePart p) cms = Bytes(p); sigs = signed.Verify(ctx); body = signed[0]; }
            return (Shown(m, body), Judge(enc, sigs, m, cms));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { return (m, new(PgpEncryption.Failed, PgpSignature.None, "", "", T("This message couldn't be checked: {0}", e.Message))); }
    }

    static byte[] Bytes(MimePart p) { using var ms = new MemoryStream(); p.Content?.DecodeTo(ms); return ms.ToArray(); }

    /// <summary>
    /// Whether a certificate may stand for its address here. Anyone can make one with any address in it, so: the first one
    /// seen for an address is taken (as Autocrypt keys are), and another one after it only when an authority this computer
    /// trusts vouches for it, or the known one has expired.
    /// </summary>
    static bool Accept(string address, byte[] cert, byte[] cms)
    {
        var file = TheirFile(address);
        if (!File.Exists(file)) return true;
        var known = File.ReadAllBytes(file);
        if (known.SequenceEqual(cert)) return true;
        using var old = X509CertificateLoader.LoadCertificate(known);
        if (old.NotAfter < DateTime.Now) return true;
        using var now = X509CertificateLoader.LoadCertificate(cert);
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;   // opening a message fetches nothing
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.4"));   // for email
        foreach (var c in new Org.BouncyCastle.Cms.CmsSignedData(cms).GetCertificates().EnumerateMatches(null)) chain.ChainPolicy.ExtraStore.Add(X509CertificateLoader.LoadCertificate(c.GetEncoded()));
        return chain.Build(now);
    }

    static PgpStatus Judge(PgpEncryption e, DigitalSignatureCollection? sigs, MimeMessage m, byte[] cms)
    {
        string words = e == PgpEncryption.Decrypted ? T("Encrypted.") : "";
        if (sigs is not { Count: > 0 }) return new(e, PgpSignature.None, "", "", words);
        var s = sigs[0];
        var cert = s.SignerCertificate as SecureMimeDigitalCertificate;
        var who = cert?.Email ?? cert?.Name ?? "";
        PgpSignature sig;
        // ponytail: a first certificate isn't checked against an authority (as with OpenPGP keys from mail); one that replaces it is (Accept).
        try { sig = s.Verify(true) ? PgpSignature.Valid : PgpSignature.Invalid; }
        catch (DigitalSignatureVerifyException) { sig = PgpSignature.Invalid; }
        string? doubt = null;
        if (sig == PgpSignature.Valid)
        {
            if (cert?.Email is not { Length: > 0 } addr || !m.From.Mailboxes.Any(f => f.Address.Equals(addr, StringComparison.OrdinalIgnoreCase)))
                doubt = T("Signed by {0}, which isn't the sender's address.", who);
            else if (!Accept(addr, cert.Certificate.GetEncoded(), cms)) doubt = T("Signed as {0}, but with another certificate than before: it may be someone else.", who);
            else   // their certificate, for mail encrypted to them later
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllBytes(TheirFile(addr), cert.Certificate.GetEncoded());
            }
            if (doubt is not null) sig = PgpSignature.UnknownKey;
        }
        var text = doubt ?? (sig == PgpSignature.Valid ? T("Signed by {0}.", who) : T("The signature by {0} doesn't match: the message was changed after it was signed.", who));
        return new(e, sig, who, cert?.Fingerprint.ToUpperInvariant() ?? "", (words + " " + text).Trim());
    }

    static MimeMessage Shown(MimeMessage m, MimeEntity body)
    {
        var shown = new MimeMessage();
        shown.Headers.Clear();
        foreach (var h in m.Headers) shown.Headers.Add(h.Clone());
        shown.Body = body;
        return shown;
    }
}
