using MailLabs;
using MimeKit;

/// <summary>Checks for its feature; called from Program.cs after the database is set up.</summary>
static class PgpCheck
{
    public static void Run(Action<bool, string> check)
    {
        // ---- identities ----
        var work = new Account { Id = "W", Email = "ana@work.com", DisplayName = "Ana", Signature = "<b>Ana</b>",
            Aliases = [new Identity { Name = "Ana (sales)", Email = "sales@work.com", ReplyTo = "orders@work.com" }] };
        var home = new Account { Id = "H", Email = "ana@home.org", DisplayName = "Ana P." };
        check(work.Identities.Count == 2 && work.Identities[0] is { IsDefault: true, Email: "ana@work.com", Signature: "<b>Ana</b>" } && work.Identities[1].Account == work,
            "identities: the account's own address first, aliases after it");

        MimeMessage To(string to, string? deliveredTo = null)
        {
            var m = new MimeMessage { Subject = "Order" };
            m.From.Add(MailboxAddress.Parse("client@shop.com"));
            m.To.Add(MailboxAddress.Parse(to));
            if (deliveredTo is not null) m.Headers.Add("Delivered-To", deliveredTo);
            return m;
        }
        Account[] all = [work, home];
        check(Identity.ForReply(all, work, To("Sales <SALES@work.com>")).Email == "sales@work.com", "identities: a reply goes out from the alias it was sent to");
        check(Identity.ForReply(all, work, To("list@lists.org", "sales@work.com")).Email == "sales@work.com", "identities: Delivered-To finds the alias when To is a list");
        check(Identity.ForReply(all, work, To("ana@home.org")) is { Email: "ana@home.org" } i && i.Account == home, "identities: mail sent to another account's address is answered from it");
        check(Identity.ForReply(all, work, To("someone@else.com")).IsDefault, "identities: otherwise the account's own address");

        var reply = new MimeMessage();
        work.Identities[1].ApplyTo(reply);
        check(reply.From.Mailboxes.Single().Address == "sales@work.com" && reply.ReplyTo.Mailboxes.Single().Address == "orders@work.com", "identities: From and Reply-To set from the identity");
        check(work.Owns("Sales@Work.com") && !work.Owns("ana@home.org"), "identities: an alias counts as the account's own address");

        OpenPgp(check).GetAwaiter().GetResult();
    }

    static async Task OpenPgp(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "maillabs-pgp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Pgp alice = new(Path.Combine(dir, "alice")), bob = new(Path.Combine(dir, "bob")), carol = new(Path.Combine(dir, "carol"));
            var t = System.Diagnostics.Stopwatch.StartNew();
            var ka = await alice.Generate("Alice", "alice@example.com", "alice-pw");
            var kb = await bob.Generate("Bob", "bob@example.com", "bob-pw");
            var kc = await carol.Generate("Ștefan Carol", "carol@example.com", "carol-pw");
            check(ka is { IsOwn: true, CanSign: true, CanEncrypt: true, Fingerprint.Length: 40 } && ka.UserIds.Single() == "Alice <alice@example.com>" && kc.Name == "Ștefan Carol <carol@example.com>",
                $"pgp: three ed25519/cv25519 key pairs made in {t.ElapsedMilliseconds} ms, able to sign and encrypt ({ka.Name}; {kc.Name})");

            var aliceAcc = new Account { Email = "alice@example.com", DisplayName = "Alice" };
            MimeMessage Letter(string from, string to, string text)
            {
                var m = new MimeMessage { Subject = "Plans", Date = DateTimeOffset.Now, Body = new TextPart("plain") { Text = text } };
                m.From.Add(MailboxAddress.Parse(from));
                m.To.Add(MailboxAddress.Parse(to));
                return m;
            }
            MimeMessage Wire(MimeMessage m) => Html.Parse(Html.Bytes(m));   // as it arrives: bytes, parsed again

            // Bob's key reaches Alice as a file; hers reaches Bob in her mail's Autocrypt header.
            check(alice.Import(System.Text.Encoding.ASCII.GetBytes(bob.ExportPublic(kb.Fingerprint))) is { Keys: [{ IsOwn: false, CanEncrypt: true } got], Problem: "" } && got.Fingerprint == kb.Fingerprint,
                "pgp: an exported public key (armored) is imported");
            check(alice.MissingKeys([MailboxAddress.Parse("bob@example.com"), MailboxAddress.Parse("dave@example.com")]) is [{ Address: "dave@example.com" }],
                "pgp: recipients without a key are reported");

            var secret = Letter("Alice <alice@example.com>", "bob@example.com", "The safe code is 4711.");
            Pgp.SetRequest(secret, sign: true, encrypt: true);
            check(Pgp.Requested(secret) == (true, true), "pgp: compose's sign + encrypt request is kept on the message");
            var sent = Wire(await alice.Outgoing(aliceAcc, secret));
            var raw = Html.Bytes(sent);
            check(sent.Body is MimeKit.Cryptography.MultipartEncrypted && sent.Headers["X-MailLabs-OpenPGP"] is null && sent.Headers["Autocrypt"]?.Contains("addr=alice@example.com") == true,
                "pgp: outgoing mail is PGP/MIME encrypted, with an Autocrypt header and without the private request header");
            check(!System.Text.Encoding.ASCII.GetString(raw).Contains("4711") && !Html.TextOf(raw).Contains("4711"), "pgp: the encrypted message (as cached and indexed) has no plaintext in it");

            int asked = 0;
            bob.Forget();
            bob.AskPassphrase = (_, _) => { asked++; return Task.FromResult<string?>("bob-pw"); };
            var (shown, st) = await bob.Open(sent);
            check(st is { Encryption: PgpEncryption.Decrypted, Signature: PgpSignature.Valid } && shown.TextBody?.Contains("4711") == true && st.SignerFingerprint == ka.Fingerprint && asked == 1,
                $"pgp: Bob decrypts after one passphrase and Alice's signature is valid: \"{st.Text}\"");
            check(Store.Autocrypt("alice@example.com")?.Fingerprint == ka.Fingerprint && bob.Keys().Any(k => k.Fingerprint == ka.Fingerprint && k.FromAutocrypt),
                "pgp: Alice's key came to Bob in her Autocrypt header");
            await bob.Open(sent);
            check(asked == 1, "pgp: the passphrase is remembered for the session");

            bob.Forget();
            bob.AskPassphrase = (_, _) => { asked++; return Task.FromResult<string?>("not it"); };
            asked = 0;
            var wrong = (await bob.Open(sent)).Status;
            check(wrong.Encryption == PgpEncryption.WrongPassphrase && wrong.Problem && asked == 3, $"pgp: a wrong passphrase gives a status, not an exception, after three tries: \"{wrong.Text}\"");
            bob.AskPassphrase = (_, _) => Task.FromResult<string?>(null);
            check((await bob.Open(sent)).Status.Encryption == PgpEncryption.NoPassphrase, "pgp: cancelling the passphrase leaves it encrypted");
            check((await carol.Open(sent)).Status.Encryption == PgpEncryption.NoKey, "pgp: mail encrypted to someone else says so");

            // signed only: valid, then changed on the way
            var note = Letter("alice@example.com", "bob@example.com", "Meet at noon.");
            Pgp.SetRequest(note, sign: true, encrypt: false);
            var signedRaw = Html.Bytes(await alice.Outgoing(aliceAcc, note));
            check((await bob.Open(Html.Parse(signedRaw))).Status.Signature == PgpSignature.Valid, "pgp: a signed message checks out");
            var tampered = Html.Parse(System.Text.Encoding.ASCII.GetBytes(System.Text.Encoding.ASCII.GetString(signedRaw).Replace("Meet at noon.", "Meet at nine.")));
            var bad = (await bob.Open(tampered)).Status;
            check(bad is { Signature: PgpSignature.Invalid, Problem: true }, $"pgp: a message changed after signing is invalid: \"{bad.Text}\"");

            var fromCarol = Letter("carol@example.com", "bob@example.com", "Hi Bob");
            Pgp.SetRequest(fromCarol, sign: true, encrypt: false);
            var carolMail = Wire(await carol.Outgoing(new Account { Email = "carol@example.com", Autocrypt = false }, fromCarol));
            var unknown = (await bob.Open(carolMail)).Status;
            check(unknown.Signature == PgpSignature.UnknownKey && carolMail.Headers["Autocrypt"] is null, $"pgp: a signer whose key Bob lacks is unknown: \"{unknown.Text}\"");

            var withKey = Letter("carol@example.com", "bob@example.com", "My key");
            withKey.Body = new Multipart("mixed") { new TextPart("plain") { Text = "My key" }, carol.KeyAttachment(kc.Fingerprint) };
            check(Pgp.HasAttachedKey(Wire(withKey)) && bob.ImportAttached(Wire(withKey)) is [{ } ck] && ck.Fingerprint == kc.Fingerprint, "pgp: a key attached to a message is imported");
            var carolOk = (await bob.Open(carolMail)).Status;
            check(carolOk.Signature == PgpSignature.Valid && carolOk.Signer == "Ștefan Carol <carol@example.com>", $"pgp: and then Carol's signature checks out, her name in UTF-8: \"{carolOk.Text}\"");

            check(new Pgp(Path.Combine(dir, "bob")).Keys().Count == 3, "pgp: the key ring is read back from its folder");
            bob.Delete(kc.Fingerprint);
            check(bob.Keys().All(k => k.Fingerprint != kc.Fingerprint) && new Pgp(Path.Combine(dir, "bob")).Keys().Count == 2, "pgp: a deleted key is gone, on disk too");

            var toDave = Letter("alice@example.com", "dave@example.com", "x");
            Pgp.SetRequest(toDave, sign: false, encrypt: true);
            bool refused;
            try { await alice.Outgoing(aliceAcc, toDave); refused = false; } catch (PgpSendException) { refused = true; }
            check(refused, "pgp: encrypting to someone without a key refuses to send instead of sending it in clear");

            var plain = Letter("x@example.com", "bob@example.com", "hello");
            var (same, ps) = await bob.Open(plain);
            check(same == plain && ps == PgpStatus.Plain && ps.Text == "", "pgp: ordinary mail is shown as it is, with no banner");
            var junk = bob.Import([1, 2, 3]);
            check(junk.Keys.Count == 0 && junk.Problem.Length > 0, $"pgp: data that isn't a key imports nothing and says why: \"{junk.Problem}\"");

            // backup: Alice's secret key out (still under her passphrase), the key deleted, the backup back in
            var backup = alice.ExportSecret(ka.Fingerprint);
            check(backup.StartsWith("-----BEGIN PGP PRIVATE KEY BLOCK-----") && !backup.Contains("alice-pw"), "pgp: the secret key backup is armored");
            alice.Delete(ka.Fingerprint);
            alice.AskPassphrase = (_, _) => Task.FromResult<string?>("alice-pw");
            check(!alice.HasOwnKey("alice@example.com") && (await alice.Open(sent)).Status.Encryption == PgpEncryption.NoKey, "pgp: without her key Alice can't read her own sent mail");
            var back = alice.Import(System.Text.Encoding.ASCII.GetBytes(backup));
            check(back is { Keys: [{ IsOwn: true, CanSign: true, CanEncrypt: true } k], Problem: "" } && k.Fingerprint == ka.Fingerprint, "pgp: the backup imports as her own key, with its public part");
            var again = await alice.Open(sent);
            check(again.Status is { Encryption: PgpEncryption.Decrypted, Signature: PgpSignature.Valid } && again.Message.TextBody?.Contains("4711") == true,
                "pgp: and decrypts again with the passphrase it was exported with");
            alice.Forget();
            alice.AskPassphrase = (_, _) => Task.FromResult<string?>("not it");
            check((await alice.Open(sent)).Status.Encryption == PgpEncryption.WrongPassphrase, "pgp: the imported key still wants its old passphrase");

            // a secret key without a passphrase (gpg --export-secret-keys of an unprotected key) is refused
            var rnd = new Org.BouncyCastle.Security.SecureRandom();
            var edGen = new Org.BouncyCastle.Crypto.Generators.Ed25519KeyPairGenerator();
            edGen.Init(new Org.BouncyCastle.Crypto.Parameters.Ed25519KeyGenerationParameters(rnd));
            var open = new Org.BouncyCastle.Bcpg.OpenPgp.PgpKeyRingGenerator(Org.BouncyCastle.Bcpg.OpenPgp.PgpSignature.PositiveCertification,
                new Org.BouncyCastle.Bcpg.OpenPgp.PgpKeyPair(Org.BouncyCastle.Bcpg.PublicKeyAlgorithmTag.EdDsa_Legacy, edGen.GenerateKeyPair(), DateTime.UtcNow),
                "Eve <eve@example.com>", Org.BouncyCastle.Bcpg.SymmetricKeyAlgorithmTag.Null, Array.Empty<char>(), true, null, null, rnd).GenerateSecretKeyRing();
            var refusedOpen = bob.Import(open.GetEncoded());
            check(refusedOpen.Keys.Count == 0 && refusedOpen.Problem.Contains("Eve") && !bob.HasOwnKey("eve@example.com"), $"pgp: an unprotected secret key is refused: \"{refusedOpen.Problem}\"");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }

        // Signatures and the encrypted body are not files: no paperclip, nothing in the Attachments list.
        var signedOnly = new MimeKit.MimeMessage();
        signedOnly.From.Add(MimeKit.MailboxAddress.Parse("a@x.example"));
        var mixed = new MimeKit.Multipart("signed") { new MimeKit.TextPart("plain") { Text = "hi" } };
        mixed.Add(new MimeKit.MimePart("application", "pgp-signature") { FileName = "signature.asc", Content = new MimeKit.MimeContent(new MemoryStream(new byte[] { 1, 2 })) });
        signedOnly.Body = mixed;
        var encOnly = new MimeKit.MimeMessage();
        encOnly.Body = new MimeKit.Multipart("encrypted") { new MimeKit.MimePart("application", "pgp-encrypted"), new MimeKit.MimePart("application", "octet-stream") { FileName = "encrypted.asc", Content = new MimeKit.MimeContent(new MemoryStream(new byte[] { 1 })) } };
        check(!AttachmentIndex.HasFiles(signedOnly) && !AttachmentIndex.HasFiles(encOnly) && !NewMsg.From(signedOnly, 1, MF.None, 10).Attach,
              "pgp: signature.asc and encrypted.asc don't count as attachments");
    }
}
