using System.Text;
using MailLabs;
using MimeKit;

/// <summary>Checks for the mail tools (Tools.cs, Screener.cs, Senders.cs, Safety.cs, AttachmentIndex.cs); called from Program.cs after the database is set up.</summary>
static class ToolsCheck
{
    /// <summary>Before anything asks for Settings.Folder: the checks have a data folder of their own, never the installed app's.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void OwnFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ml-check-data");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Environment.SetEnvironmentVariable("MAILLABS_DATA", dir);
    }

    static MimeMessage Mail(string from, string subject, string body = "x", string to = "me@acme-corp.com")
    {
        var m = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
        m.From.Add(MailboxAddress.Parse(from));
        m.To.Add(MailboxAddress.Parse(to));
        return m;
    }

    static MimeMessage Html(string from, string html)
    {
        var m = Mail(from, "Links");
        m.Body = new TextPart("html") { Text = html };
        return m;
    }

    static MimeMessage WithFile(string from, string subject, string file, byte[] content, string mime = "application/octet-stream")
    {
        var m = Mail(from, subject);
        var b = new BodyBuilder { TextBody = "see attached" };
        b.Attachments.Add(file, content, ContentType.Parse(mime));
        m.Body = b.ToMessageBody();
        return m;
    }

    static long Put(long folder, MimeMessage m, MF flags = MF.None, bool body = true)
    {
        var raw = MailLabs.Html.Bytes(m);
        return Store.Insert(folder, [NewMsg.From(m, Store.NextLocalUid(folder), flags, raw.Length)], body ? [raw] : null)[0];
    }

    /// <summary>What the server puts in Spam from a sender marked Not spam comes back, once, when it is really theirs; and what the filter counts.</summary>
    static void NotSpam(Action<bool, string> check, Settings s, Account acc, long inbox, long spam, long other)
    {
        var keys = new Org.BouncyCastle.Crypto.Generators.RsaKeyPairGenerator();
        keys.Init(new Org.BouncyCastle.Crypto.KeyGenerationParameters(new Org.BouncyCastle.Security.SecureRandom(), 2048));
        var pair = keys.GenerateKeyPair();
        var record = "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(Org.BouncyCastle.X509.SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pair.Public).GetDerEncoded());
        Task<List<string>?> Dns(string name) => Task.FromResult<List<string>?>(name.StartsWith("k1._domainkey.") ? [record] : []);
        MimeMessage Signed(string from, string subject, string domain)
        {
            var m = Mail(from, subject, "New comment on your post");
            m.Prepare(EncodingConstraint.SevenBit);
            new MimeKit.Cryptography.DkimSigner(pair.Private, domain, "k1") { HeaderCanonicalizationAlgorithm = MimeKit.Cryptography.DkimCanonicalizationAlgorithm.Relaxed }
                .Sign(m, new[] { HeaderId.From, HeaderId.To, HeaderId.Subject, HeaderId.Date });
            return m;
        }
        // As it reaches the Spam folder: the message, and whether it was to be announced.
        (Msg Now, bool Told) Comes(MimeMessage m)
        {
            var id = Put(spam, m);
            var told = Mailer.Rescue(acc, Store.Message(id)!, MailLabs.Html.Parse(Store.Body(id)!), Dns).GetAwaiter().GetResult();
            return (Store.Message(id)!, told);
        }
        void Mark(long id, bool asSpam) => Mailer.MarkSpam([Store.Message(id)!], asSpam).GetAwaiter().GetResult();

        check(Comes(Signed("news@blog.com", "Before", "blog.com")).Now.Folder == spam, "not spam: a sender nobody vouched for stays in Spam");
        var (good, bad) = Spam.Trained;
        var first = Put(spam, Signed("news@blog.com", "First", "blog.com"));
        Mark(first, false);
        check(s.NotSpam.SequenceEqual(["news@blog.com"]) && Store.Message(first)!.Folder == inbox && Spam.Trained == (good + 1, bad), "not spam: the sender is remembered, and the spam count stays as it was");
        Mark(first, false);
        check(Spam.Trained == (good + 1, bad) && s.NotSpam.Count == 1, "not spam: said twice, it is learned once");

        var back = Comes(Signed("News <News@Blog.com>", "Second", "blog.com"));
        check(back.Told && back.Now.Folder == inbox, "not spam: their next mail comes back from Spam, and is announced");
        Mailer.Move([back.Now], spam);
        check(!Mailer.Rescue(acc, back.Now, MailLabs.Html.Parse(Store.Body(back.Now.Id)!), Dns).GetAwaiter().GetResult() && Store.Message(back.Now.Id)!.Folder == spam, "not spam: put in Spam again elsewhere, it stays there");
        var marked = Signed("news@blog.com", "Third", "mail.blog.com");
        marked.Headers[marked.Headers.IndexOf(HeaderId.Subject)].SetRawValue(System.Text.Encoding.ASCII.GetBytes("  ***SPAM***  Third\r\n"));
        check(Comes(marked).Now.Folder == inbox, "not spam: also when the server wrote its verdict into the subject, or a part of the domain signed");
        var changed = Signed("news@blog.com", "Fourth", "blog.com");
        changed.Subject = "Pay here";
        check(Comes(changed).Now.Folder == spam && Comes(Signed("news@blog.com", "Fifth", "evil.com")).Now.Folder == spam && Comes(Mail("news@blog.com", "Sixth")).Now.Folder == spam,
            "not spam: changed on the way, signed by someone else or not signed, it stays in Spam");
        var part = Signed("news@blog.com", "Part", "blog.com");
        var sig = part.Headers[HeaderId.DkimSignature]!;
        part.Headers[part.Headers.IndexOf(HeaderId.DkimSignature)].Value = sig.Replace("v=1;", "v=1; l=5;");
        check(Comes(part).Now.Folder == spam, "not spam: a signature over a part of the text doesn't count");

        s.Rules.Add(new Rule { Name = "Blog", Conds = { new Cond { Value = "blog.com" } }, Actions = { new RuleAction { Kind = Act.Move, Value = "T1|" + Store.Folder(other)!.Path } } });
        check(Comes(Signed("news@blog.com", "Seventh", "blog.com")).Now.Folder == other, "not spam: the user's filters apply to what comes back");
        s.Rules.Clear();
        s.Blocked.Add("news@blog.com");
        check(Comes(Signed("news@blog.com", "Eighth", "blog.com")).Now.Folder == spam, "not spam: a blocked sender's mail doesn't come back");
        s.Blocked.Clear();

        Mark(first, true);
        check(s.NotSpam.Count == 0 && Spam.Trained == (good, bad + 1) && Comes(Signed("news@blog.com", "Ninth", "blog.com")).Now.Folder == spam, "not spam: Spam takes it all back");

        // A cache whose spam count was worn down to 0 by older versions: the words put it right at the next start.
        var most = Store.Query("SELECT max(bad) FROM bayes", r => r.GetInt32(0))[0];
        Store.Set("bayes.bad", "0");
        typeof(Spam).GetField("loaded", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, false);
        check(Spam.Trained.Bad == most && most > 0, "spam filter: a count below what its words say is put right");
        foreach (var m in Store.List([inbox, spam, other], "", Store.Quick.None).Where(m => m.FromAddr.Equals("news@blog.com", StringComparison.OrdinalIgnoreCase))) Store.DeleteMessages([m.Id]);
    }

    public static void Run(Action<bool, string> check)
    {
        var s = new Settings();
        var acc = new Account { Id = "T1", Kind = "local", Email = "me@acme-corp.com", DisplayName = "Me" };
        s.Accounts.Add(acc);
        Mailer.Start(s);   // a local account: its Inbox, Sent, Drafts, Trash and Spam, no server
        long inbox = Store.FolderByRole("T1", "inbox")!.Id, trash = Store.FolderByRole("T1", "trash")!.Id, spam = Store.FolderByRole("T1", "spam")!.Id,
             sent = Store.FolderByRole("T1", "sent")!.Id, archive = Store.EnsureFolder("T1", "Archive", "Archive", "archive");

        // ---- sender cleanup ----
        var letter = Mail("Shop News <news@shop.com>", "Deals 1");
        letter.Headers.Add("List-Unsubscribe", "<https://shop.com/u>");
        Put(inbox, letter);
        Put(inbox, Mail("Shop <news@shop.com>", "Deals 2"));
        Put(inbox, Mail("news@shop.com", "Deals 3"), MF.Seen);
        Put(inbox, Mail("Ana Pop <ana@friend.org>", "Lunch"), MF.Seen);
        var stats = Senders.List("T1");
        var shop = stats.FirstOrDefault(x => x.Address == "news@shop.com");
        check(stats[0].Address == "news@shop.com" && shop is { Count: 3, Unread: 2, Newsletter: true } && shop.Size > 0, "tools: senders counted, unread, newsletter, biggest first");
        check(stats.Single(x => x.Address == "ana@friend.org") is { Count: 1, Unread: 0, Newsletter: false }, "tools: a person's mail isn't a newsletter");
        check(Senders.List("T1", SenderSort.Name).First().Address == "ana@friend.org", "tools: senders sorted by name");
        Senders.MarkRead("news@shop.com", "T1");
        check(Senders.List("T1").Single(x => x.Address == "news@shop.com").Unread == 0, "tools: mark all read by sender");
        Senders.Archive("news@shop.com", "T1");
        check(Senders.Messages("news@shop.com", "T1").All(m => m.Folder == archive) && Senders.Messages("news@shop.com").Count == 3, "tools: archive all by sender");
        var gone = Senders.Delete("news@shop.com", "T1");
        check(gone.Count == 3 && gone.All(m => Store.Message(m.Id)!.Folder == trash) && Senders.List("T1").All(x => x.Address != "news@shop.com"), "tools: delete all by sender goes to Trash, out of the counts");

        NotSpam(check, s, acc, inbox, spam, archive);

        // ---- blocking ----
        Senders.Block("@spam.biz");
        var bid = Put(inbox, Mail("x@spam.biz", "Buy"));
        check(MailTools.Blocked(acc, Store.Message(bid)!) && Store.Message(bid) is { Folder: var bf, Flags: var bfl } && bf == trash && bfl.HasFlag(MF.Seen), "tools: new mail from a blocked domain goes to Trash, read");
        s.BlockedToSpam = true;
        var bid2 = Put(inbox, Mail("y@spam.biz", "Buy again"));
        check(MailTools.Blocked(acc, Store.Message(bid2)!) && Store.Message(bid2)!.Folder == spam, "tools: or to Spam when set");
        check(!MailTools.Blocked(acc, Store.Message(Put(inbox, Mail("z@spam.biz.org", "Hello")))!), "tools: another domain that only contains the blocked one isn't blocked");

        // ---- screener ----
        Put(inbox, Mail("old@friends.net", "Before the screener"));
        s.ScreenerOn = true;
        Store.SaveContact(new Contact { Name = "Known", Email = "known@x.com" });
        Store.Collect([new MailboxAddress("W", "written@y.com")]);
        long Arrive(MimeMessage m) { var id = Put(inbox, m); return MailTools.Arrived(acc, Store.Message(id)!, m) ? id : -id; }
        var held1 = Arrive(Mail("Stranger <stranger@z.com>", "Hi"));
        var held2 = Arrive(Mail("stranger@z.com", "Hi again"));
        check(held1 < 0 && held2 < 0 && Screener.IsHeld(-held1) && Screener.Count() == 2, "tools: screener holds a first-time sender's new mail, and their second message too");
        check(Store.List([inbox], "", Store.Quick.None).All(m => m.FromAddr != "stranger@z.com") && Screener.List().Count == 2, "tools: held mail is out of the inbox list, in the Screener view");
        check(!Store.UnreadCounts().TryGetValue(inbox, out var unreadNow) || Store.List([inbox], "", Store.Quick.Unread).Count == unreadNow, "tools: held mail isn't counted unread");
        check(Arrive(Mail("known@x.com", "Hi")) > 0 && Arrive(Mail("written@y.com", "Re")) > 0 && Arrive(Mail("old@friends.net", "Again")) > 0 && Arrive(Mail("me@acme-corp.com", "note to self")) > 0,
            "tools: a contact, someone written to, an earlier sender and my own address aren't held");
        var sentToNew = Mail("me@acme-corp.com", "Offer", to: "Client <client@new.org>");
        Put(sent, sentToNew, MF.Seen);
        check(Arrive(Mail("client@new.org", "Re: Offer")) > 0, "tools: someone in Sent's recipients isn't held");
        Screener.Approve("stranger@z.com");
        check(Screener.Count() == 0 && Store.List([inbox], "", Store.Quick.None).Count(m => m.FromAddr == "stranger@z.com") == 2 && MailTools.IsAllowed("stranger@z.com"),
            "tools: approving releases the held mail and allows the sender");
        check(Arrive(Mail("stranger@z.com", "Third")) > 0, "tools: an approved sender isn't held again");
        var held3 = Arrive(Mail("pest@w.com", "Hi"));
        Screener.Block("pest@w.com");
        check(held3 < 0 && Screener.Count() == 0 && Store.Message(-held3)!.Folder == spam && MailTools.IsBlocked("pest@w.com"), "tools: blocking from the Screener bins their mail and blocks them");
        s.ScreenerOn = false;

        // ---- safety ----
        var ctx = new Safety.Context().Add("ana@friend.org", "Ana Pop").Add("bob@acme-corp.com");
        bool Has(MimeMessage m, Safety.Kind k) => Safety.Check(m, ctx).Any(w => w.Kind == k);
        check(Has(Mail("\"support@paypal.com\" <bad@evil.ru>", "Account"), Safety.Kind.NameAddress) && !Has(Mail("\"ana@friend.org\" <ana@friend.org>", "Hi"), Safety.Kind.NameAddress),
            "safety: a name showing another address");
        check(Has(Mail("Ana Pop <ana.pop.2@gmail.com>", "Urgent"), Safety.Kind.Impersonation) && !Has(Mail("Ana Pop <ana@friend.org>", "Hi"), Safety.Kind.Impersonation),
            "safety: a contact's name with another address");
        check(Has(Mail("x@paypa1.com", "Pay"), Safety.Kind.Lookalike) && Has(Mail("x@acmecorp.com", "Invoice"), Safety.Kind.Lookalike) && Has(Mail("x@acme-c0rp.com", "Invoice"), Safety.Kind.Lookalike),
            "safety: lookalike domains (homoglyph digit, one letter off)");
        check(!Has(Mail("x@mail.paypal.com", "Receipt"), Safety.Kind.Lookalike) && !Has(Mail("x@unrelated.org", "Hi"), Safety.Kind.Lookalike) && !Has(Mail("x@gmx.at", "Hi"), Safety.Kind.Lookalike),
            "safety: the real domain, a subdomain or an unrelated short one aren't lookalikes");
        check(Safety.Check(Mail("x@pаypal.com", "Pay"), ctx).Any(w => w is { Kind: Safety.Kind.Lookalike, Level: Safety.Level.Danger }), "safety: Cyrillic letter in a Latin domain");
        check(Has(Mail("x@xn--mnchen-3ya.de", "Hallo"), Safety.Kind.Lookalike), "safety: punycode domain is pointed out");
        var rt = Mail("a@shop.com", "Order");
        rt.ReplyTo.Add(MailboxAddress.Parse("refunds@other.net"));
        var rtOk = Mail("a@shop.com", "Order");
        rtOk.ReplyTo.Add(MailboxAddress.Parse("help@support.shop.com"));
        check(Has(rt, Safety.Kind.ReplyTo) && !Has(rtOk, Safety.Kind.ReplyTo), "safety: Reply-To on another domain");
        var auth = Mail("ceo@acme-corp.com", "Wire");
        auth.Headers.Add("Authentication-Results", "mx.me.com; spf=pass smtp.mailfrom=acme-corp.com; dkim=fail header.d=acme-corp.com; dmarc=fail");
        var authOk = Mail("ceo@acme-corp.com", "Wire");
        authOk.Headers.Add("Authentication-Results", "mx.me.com; spf=pass; dkim=pass; dmarc=pass");
        authOk.Headers.Add("Authentication-Results", "older.hop; dmarc=fail");
        check(Safety.Check(auth, ctx).Any(w => w is { Kind: Safety.Kind.AuthFailed, Level: Safety.Level.Danger } && w.Text.Contains("DKIM, DMARC")) && !Has(authOk, Safety.Kind.AuthFailed),
            "safety: failed DKIM/DMARC in the topmost Authentication-Results");
        var noSmtp = Outbox.SendNow(new Account { Email = "me@example.com", OutHost = "" }, Mail("me@example.com", "Hi")).GetAwaiter().GetResult();
        check(noSmtp is { Length: > 0 } && noSmtp.Contains("SMTP"), "outbox: an account with no outgoing server is a send failure to show, not a crash");
        var brand = Mail("service@paypal.com", "Receipt");
        brand.Headers.Add("Authentication-Results", "mx.google.com; dkim=pass header.i=@paypal.com; spf=pass; dmarc=pass (p=REJECT sp=REJECT dis=NONE) header.from=paypal.com");
        var forged = Mail("service@paypal.com", "Receipt");
        forged.Headers.Add("Authentication-Results", "mx.google.com; dmarc=fail (p=REJECT) header.from=paypal.com");
        forged.Headers.Add("Authentication-Results", "attacker.example; dmarc=pass header.from=paypal.com");
        var otherDomain = Mail("service@paypal.com", "Receipt");
        otherDomain.Headers.Add("Authentication-Results", "mx.google.com; dmarc=pass header.from=evil.example");
        check(Safety.DmarcPassed(brand.Headers) && !Safety.DmarcPassed(forged.Headers) && !Safety.DmarcPassed(otherDomain.Headers) && !Safety.DmarcPassed(authOk.Headers),
            "bimi: a logo only for DMARC pass in the topmost result, for the From domain itself (a lower header or another domain's pass doesn't count)");
        check(Bimi.LogoUrl("v=BIMI1; l=https://cdn.example.com/logo.svg; a=https://x/vmc.pem")?.Host == "cdn.example.com"
              && Bimi.LogoUrl("v=BIMI1; l=http://cdn.example.com/logo.svg") is null && Bimi.LogoUrl("v=BIMI1; l=;") is null,
            "bimi: the record's l= is the logo, https only; an empty l= declines one");
        check(Bimi.IsPng([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]) && !Bimi.IsPng("<html>not an icon"u8.ToArray()) && Safety.BaseDomain("mail.github.com") == "github.com",
            "site icons: only a PNG is kept, asked for the base domain");
        check(Bimi.Personal("Ana <x@Gmail.com>".Split('<')[1].TrimEnd('>')) && Bimi.Personal("x@outlook.com") && !Bimi.Personal("noreply@github.com"),
            "site icons: none for a person's own mailbox at a big provider");
        {
            var px = new byte[10 * 10 * 4];   // see-through, with a 2×4 dark mark at x 3–4, y 2–5
            for (int y = 2; y < 6; y++) for (int x = 3; x < 5; x++) px[(y * 10 + x) * 4 + 3] = 255;
            check(Bimi.Mark(px, 10, 10) == (2, 2, 4) && Bimi.Mark(new byte[16], 2, 2) == (0, 0, 2), "site icons: the square around the mark, margins left out; all margin is the whole picture");
        }
        const string Logo = "<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.2\" baseProfile=\"tiny-ps\" viewBox=\"0 0 10 10\"><title>X</title><rect width=\"10\" height=\"10\" fill=\"#003087\"/></svg>";
        check(Bimi.Clean(Logo) == Logo
              && Bimi.Clean("<!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd\">" + Logo) == Logo
              && Bimi.Clean(Logo.Replace("<title>", "<script>alert(1)</script><title>")) is null
              && Bimi.Clean(Logo.Replace("<rect", "<rect onload=\"x()\"")) is null
              && Bimi.Clean(Logo.Replace("<rect", "<image href=\"https://track.example/p.png\"/><rect")) is null
              && Bimi.Clean("<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///etc/passwd\">]>" + Logo) is null
              && Bimi.Clean(Logo.Replace("<rect", "<use href = \"http://track.example/p.svg#a\"/><rect")) is null
              && Bimi.Clean(Logo.Replace("<rect", "<use href=\"&#104;ttp://track.example/p.svg#a\"/><rect")) is null
              && Bimi.Clean(Logo.Replace("<rect", "<rect style=\"fill:url( '//track.example/p.svg#a')\"/><rect")) is null
              && Bimi.Clean(Logo.Replace("<rect", "<use href=\"#a\"/><rect style=\"fill:url('#a')\"/><rect")) is not null
              && Bimi.Clean("<html>not a logo</html>") is null,
            "bimi: a logo drawing nothing from outside is kept (a DTD line dropped); scripts, handlers, outside images, entities refused");
        // This project has no WPF to draw with, so the source is read: a square with neither brush nor pen has empty bounds, and the logo is stretched over the whole circle.
        check(!File.ReadAllText(Path.Combine(StringsCheck.SourceFolders()[0], "Converters.cs")).Contains("GeometryDrawing(null, null"), "logos: the square that keeps the margin around a logo has a brush, so it counts in the drawing's bounds");
        // A DNS answer: id 0x1234, one question (default._bimi.x.com TXT), one TXT answer in two strings, the name as a pointer.
        byte[] q = [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, 7, .. "default"u8, 5, .. "_bimi"u8, 1, (byte)'x', 3, .. "com"u8, 0, 0, 16, 0, 1];
        byte[] txt = [8, .. "v=BIMI1;"u8, 9, .. " l=https:"u8];
        byte[] dns = [.. q, 0xC0, 12, 0, 16, 0, 1, 0, 0, 1, 0, 0, (byte)txt.Length, .. txt];
        check(DnsTxt.Parse(dns, 0x1234) is ["v=BIMI1; l=https:"] && DnsTxt.Parse(dns, 0x9999).Count == 0, "dns: a TXT answer's strings joined, behind a name pointer; another query's answer ignored");
        var zipLocked = new byte[] { (byte)'P', (byte)'K', 3, 4, 20, 0, 1, 0, 8, 0, 0, 0 };
        var zipPlain = new byte[] { (byte)'P', (byte)'K', 3, 4, 20, 0, 0, 0, 8, 0, 0, 0 };
        check(Safety.Check(WithFile("ana@friend.org", "Invoice", "invoice.pdf.exe", [1, 2]), ctx).Any(w => w is { Kind: Safety.Kind.Attachment, Level: Safety.Level.Danger } && w.Text.Contains("hides")),
            "safety: double extension .pdf.exe");
        check(Has(WithFile("ana@friend.org", "Tool", "setup.js", [1]), Safety.Kind.Attachment) && !Has(WithFile("ana@friend.org", "Doc", "report.pdf", [1], "application/pdf"), Safety.Kind.Attachment),
            "safety: a script attachment, not a PDF");
        check(Has(WithFile("ana@friend.org", "Zip", "files.zip", zipLocked, "application/zip"), Safety.Kind.Attachment) && !Has(WithFile("ana@friend.org", "Zip", "files.zip", zipPlain, "application/zip"), Safety.Kind.Attachment),
            "safety: password-protected zip, not an ordinary one");
        using (var zs = new MemoryStream())
        {
            using (var za = new System.IO.Compression.ZipArchive(zs, System.IO.Compression.ZipArchiveMode.Create, true)) { za.CreateEntry("docs/readme.txt"); za.CreateEntry("docs/invoice.pdf.lnk"); }
            check(Safety.Check(WithFile("ana@friend.org", "Zip", "files.zip", zs.ToArray(), "application/zip"), ctx).Any(w => w is { Kind: Safety.Kind.Attachment, Level: Safety.Level.Danger } && w.Text.Contains("invoice.pdf.lnk")),
                "safety: a program inside a zip is named");
        }
        check(Has(WithFile("ana@friend.org", "Doc", "offer.xlsm", [1]), Safety.Kind.Attachment) && Has(WithFile("ana@friend.org", "Doc", "login.html", [1], "text/html"), Safety.Kind.Attachment)
            && Has(WithFile("ana@friend.org", "Doc", "desk.rdp", [1]), Safety.Kind.Attachment), "safety: macro documents, web pages as files and remote-desktop files are pointed out");
        check(Safety.Check(Html("ana@friend.org", "<a href=\"https://www.paypal.com@evil.ru/x\">Sign in</a>"), ctx).Any(w => w is { Kind: Safety.Kind.Link, Level: Safety.Level.Danger } && w.Text.Contains("evil.ru"))
            && Safety.Check(Html("ana@friend.org", "<a href=\"http://185.12.3.4/pay\">Pay</a>"), ctx).Any(w => w is { Kind: Safety.Kind.Link, Level: Safety.Level.Warning })
            && Safety.Check(Html("ana@friend.org", "<a href=\"https://paypa1.com/pay\">Pay now</a>"), ctx).Any(w => w is { Kind: Safety.Kind.Link, Level: Safety.Level.Danger } && w.Text.Contains("paypal.com")),
            "safety: links with a name before @, to a bare number, or to a lookalike site");
        var exe = WithFile("ana@friend.org", "Tool", "setup.exe", [1]).BodyParts.OfType<MimePart>().First(p => p.FileName == "setup.exe");
        var pdf = WithFile("ana@friend.org", "Doc", "report.pdf", [1], "application/pdf").BodyParts.OfType<MimePart>().First(p => p.FileName == "report.pdf");
        check(Safety.BeforeOpening(exe, "setup.exe") is { Danger: true } && Safety.BeforeOpening(pdf, "report.pdf") is null, "safety: opening a program asks first, a PDF doesn't");
        check(Mailer.Unencrypted(new Account { Kind = "imap", InHost = "mail.example.com", InSec = Sec.None, OutHost = "mail.example.com", OutSec = Sec.Ssl })
            && !Mailer.Unencrypted(new Account { Kind = "imap", InHost = "127.0.0.1", InSec = Sec.None, OutHost = "127.0.0.1", OutSec = Sec.None })
            && !Mailer.Unencrypted(new Account { Kind = "imap", InHost = "a.example.com", InSec = Sec.StartTls, OutHost = "a.example.com", OutSec = Sec.Ssl }),
            "accounts: no encryption to a server on the network is pointed out, to one on this computer it isn't");
        var redirecting = Html("ana@friend.org", "<meta content=\"0;url=https://evil.ru\" HTTP-EQUIV='refresh'><p>Hi</p>");
        check(!MailLabs.Html.ReaderPage(redirecting, false).Contains("evil.ru") && MailLabs.Html.ReaderPage(redirecting, false).Contains("<p>Hi</p>") && MailLabs.Html.Csp(false).Contains("form-action 'none'") && MailLabs.Html.Csp(true).Contains("form-action 'none'"),
            "reader: a mail can't send the page elsewhere by itself, and its forms post nowhere");
        check(Has(Html("ana@friend.org", "<p><a href=\"https://evil.ru/login\">https://www.paypal.com/signin</a></p>"), Safety.Kind.Link), "safety: a link showing one site and going to another");
        check(!Has(Html("ana@friend.org", "<a href=\"https://www.paypal.com/x\">paypal.com</a> <a href=\"https://evil.ru\">Click here</a> <a href='mailto:a@b.c'>a@b.c</a>"), Safety.Kind.Link),
            "safety: matching links and plain-text links are fine");
        ctx.Received = 0;
        check(Safety.Check(Mail("new@person.com", "Hello"), ctx).Any(w => w is { Kind: Safety.Kind.FirstTime, Level: Safety.Level.Info }) && !Has(Mail("ana@friend.org", "Hi"), Safety.Kind.FirstTime),
            "safety: first-time sender is an info note, a contact isn't");
        ctx.Received = 4;
        check(!Has(Mail("new@person.com", "Hello"), Safety.Kind.FirstTime), "safety: a sender with earlier mail isn't first-time");
        check(Safety.Check(Mail("ana@friend.org", "Hi"), ctx).Count == 0, "safety: an ordinary message from a contact has no warnings");
        check(Safety.CheckRecipients(["Bob <bob@acme-c0rp.com>"], null, ctx).Any(w => w.Kind == Safety.Kind.Recipient) && Safety.CheckRecipients(["bob@acme-corp.com", "ana@friend.org"], null, ctx).Count == 0,
            "safety: compose warns for a recipient on a lookalike domain");
        check(Safety.CheckRecipients(["bob@acme-corp.com", "x@other.com"], "me@acme-corp.com", ctx).Any(w => w.Kind == Safety.Kind.External)
              && !Safety.CheckRecipients(["bob@acme-corp.com", "x@other.com"], "me@gmail.com", ctx).Any(w => w.Kind == Safety.Kind.External), "safety: internal and external recipients mixed, not for a mail provider");
        var page = MailLabs.Html.ReaderPage(Mail("a@b.com", "x", "body"), false, [(Safety.Level.Danger, "<b>careful</b>")]);
        check(page.Contains("&lt;b&gt;careful&lt;/b&gt;") && page.Contains("#D70015") && !MailLabs.Html.ReaderPage(Mail("a@b.com", "x", "body"), false).Contains("role=\"alert\""), "reader: notices shown as banners, encoded; none without");
        MailLabs.Html.Dark = true;
        var dark = MailLabs.Html.ReaderPage(Mail("a@b.com", "x", "body"), false);
        MailLabs.Html.Dark = false;
        check(dark.Contains("html{filter:invert(1);") && dark.Contains("img,video") && dark.Contains(") :is(") && !dark.Contains("hue-rotate") && !MailLabs.Html.ReaderPage(Mail("a@b.com", "x", "body"), false).Contains("invert("),
            "reader: dark background turns the page over and pictures back exactly, once even when nested; light leaves the mail as sent");

        // ---- DeepL ----
        check(DeepL.Target("en") == "EN-US" && DeepL.Target("zh") == "ZH-HANS" && DeepL.Target("zh-Hant") == "ZH-HANT" && DeepL.Target("de") == "DE",
            "deepl: the app's languages by DeepL's codes, English and Chinese with their variant");
        check(DeepL.Endpoint("abc:fx").Host == "api-free.deepl.com" && DeepL.Endpoint(" abc ").Host == "api.deepl.com" && DeepL.Endpoint("abc").Scheme == "https",
            "deepl: a free key (:fx) goes to the free server, any other to Pro, always https");
        var noKey = DeepL.Translate(null, "Hallo", "EN-US").GetAwaiter().GetResult();
        var noText = DeepL.Translate("k:fx", "  \n ", "EN-US").GetAwaiter().GetResult();
        var tooLong = DeepL.Translate("k:fx", new string('ä', DeepL.MaxBytes), "EN-US").GetAwaiter().GetResult();
        check(noKey is { Text: null, Error: not null } && noText is { Text: null, Error: not null } && tooLong is { Text: null, Error: not null },
            "deepl: no key, no text or a text over DeepL's size is refused here, nothing sent");
        var translatedPage = MailLabs.Html.TextPage("<script>x</script> see https://a.example", [(Safety.Level.Info, "Translated")]);
        check(translatedPage.Contains("&lt;script&gt;") && !translatedPage.Contains("<script>") && translatedPage.Contains("<a href=\"https://a.example\">") && translatedPage.Contains("Translated"),
            "deepl: the translation is shown as encoded text with its links and the notice");

        // ---- attachments index ----
        var withFiles = Mail("files@docs.com", "Contract");
        var bb = new BodyBuilder { HtmlBody = "<p>see <img src=\"cid:logo\"></p>" };
        bb.Attachments.Add("contract.pdf", Encoding.ASCII.GetBytes(new string('x', 3000)), ContentType.Parse("application/pdf"));
        var img = bb.LinkedResources.Add("logo.png", new byte[100], ContentType.Parse("image/png"));
        img.ContentId = "logo";
        withFiles.Body = bb.ToMessageBody();
        var fid = Put(inbox, withFiles);
        var pdfs = AttachmentIndex.Find("T1", kind: AttachmentKind.Pdf);
        check(pdfs.Count == 1 && pdfs[0] is { Name: "contract.pdf", MessageId: var pm, Inline: false } && pm == fid && pdfs[0].Size >= 3000 && pdfs[0].Size < 3200, "attachments: indexed on Insert with the body, size about right");
        check(AttachmentIndex.Find("T1", sender: "docs.com").Count == 1 && AttachmentIndex.Find("T1", inline: true).Any(a => a is { Inline: true, Kind: AttachmentKind.Image }), "attachments: inline pictures only when asked");
        check(AttachmentIndex.Part(withFiles, pdfs[0].Part) is MimePart { FileName: "contract.pdf" }, "attachments: the row points at its part");
        var later = WithFile("later@docs.com", "Sheet", "budget.xlsx", [1, 2, 3], "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        var lid = Put(inbox, later, body: false);
        check(AttachmentIndex.Find(name: "budget").Count == 0, "attachments: nothing indexed for a message without its body");
        Store.SaveBody(lid, MailLabs.Html.Bytes(later));
        check(AttachmentIndex.Find(name: "budget") is [{ Kind: AttachmentKind.Document }], "attachments: indexed when the body is saved");
        var old = WithFile("old@docs.com", "Photos", "photos.zip", zipPlain, "application/zip");
        var oid = Put(inbox, old, body: false);
        Store.Run("INSERT INTO bodies(id, raw) VALUES($1,$2)", oid, MailLabs.Html.Bytes(old));   // cached before the index existed
        Store.Set("attachments.backfill", "0");
        Store.IndexStoredAttachments();
        check(AttachmentIndex.Find(kind: AttachmentKind.Archive).Any(a => a.MessageId == oid) && Store.Get("attachments.backfill") == "done", "attachments: bodies already cached are indexed once");

        // ---- saved searches ----
        Put(inbox, Mail("billing@vendor.com", "Invoice 42"));
        var ss = new SavedSearch { Name = "Invoices", Query = "invoice", AccountId = "T1" };
        check(ss.Run().Count == 1 && ss.Unread() == 1, "saved search: runs the search in its account, counts unread");
        check(new SavedSearch { Query = "invoice", Folder = "T1|Archive" }.Run().Count == 0 && new SavedSearch { Query = "invoice", Folder = "T1|Inbox" }.Run().Count == 1
              && new SavedSearch { Folder = "T1|Nowhere" }.Run().Count == 0, "saved search: one folder; a folder that's gone finds nothing");

        // ---- contact profile ----
        Store.SaveContact(new Contact { Name = "Ana Pop", Email = "ana@friend.org" });
        Put(sent, Mail("me@acme-corp.com", "Re: Lunch", to: "Ana Pop <ana@friend.org>"), MF.Seen);
        Put(inbox, WithFile("Ana <ana@friend.org>", "Photos", "beach.jpg", [1, 2], "image/jpeg"));
        var p = Senders.Profile("ana@friend.org");
        check(p is { Name: "Ana Pop", Received: 2, Sent: 1, Blocked: false } && p.Contact is not null && p.First <= p.Last && p.Recent.Count >= 2 && p.Attachments.Any(a => a.Name == "beach.jpg"),
            "profile: name, counts each way, recent conversations, files");

        // ---- templates ----
        var t = new MessageTemplate { Subject = "Hi {first name}", Body = "<p>Dear {Name}, from {my name} on {date} ({day}) {unknown}</p>" };
        var e = t.Expand("ana@friend.org", "Me & Co", "me@acme-corp.com", new DateTime(2026, 11, 30));
        check(e.Subject == "Hi Ana" && e.Body.Contains("Dear Ana Pop") && e.Body.Contains("Me &amp; Co") && e.Body.Contains("{unknown}")
              && e.Body.Contains(new DateTime(2026, 11, 30).ToString("dddd")) && t.Subject == "Hi {first name}", "templates: placeholders from the contact and identity, HTML-encoded, unknown ones kept");
        check(t.Expand("Bob Stone <bob@nowhere.com>", "Me", "me@x.com").Subject == "Hi Bob" && t.Expand(null, "Me", "me@x.com").Subject == "Hi ", "templates: name from the address as written; none known, empty");
        check(MessageTemplate.Placeholders.Any(x => x.Token == "{first name}"), "templates: placeholders listed");

        // ---- colour rules ----
        s.ColorRules.Add(new ColorRule { Conds = [new Cond { Field = Field.From, Op = Op.Contains, Value = "vendor.com" }], Color = "#FF0000" });
        s.ColorRules.Add(new ColorRule { Conds = [new Cond { Field = Field.Unread, Op = Op.Is }, new Cond { Field = Field.HasAttachment, Op = Op.Is }], Color = "#00AA00" });
        var rows = Store.List([inbox], "", Store.Quick.None);
        check(rows.Single(m => m.FromAddr == "billing@vendor.com").Color == "#FF0000" && rows.Single(m => m.FromAddr == "files@docs.com").Color == "#00AA00"
              && rows.Single(m => m.FromAddr == "known@x.com").Color is null, "colour rules: first matching rule colours the row");
        var light = Store.List([inbox], "", Store.Quick.None, words: false);
        check(light.All(m => m.Wordless) && light.Select(m => m.Id).SequenceEqual(rows.Select(m => m.Id))
              && light.Zip(rows).All(x => (x.First.Color, x.First.Subject, x.First.Sender, x.First.To, x.First.Preview, x.First.Flags) == (x.Second.Color, x.Second.Subject, x.Second.Sender, x.Second.To, x.Second.Preview, x.Second.Flags))
              && light.All(m => !m.Wordless), "list: rows read without their words are the same rows, and find words and colour when asked");
        var tagged = rows.Single(m => m.FromAddr == "known@x.com");
        tagged.Tags = "$label1";
        check(Filters.Matches(new Cond { Field = Field.Tags, Op = Op.Is, Value = "$label1" }, tagged) && !Filters.Matches(new Cond { Field = Field.Tags, Op = Op.Is, Value = "$label2" }, tagged)
              && Filters.Matches(new Cond { Field = Field.Size, Op = Op.LessThan, Value = "100" }, tagged), "colour rules: tags and size on the row");
        s.ColorRules.Clear();

        // ---- notes ----
        var noted = Store.Message(Put(inbox, Mail("ana@friend.org", "Plans")))!;
        MessageNotes.Set(noted, "call her back");
        noted.ShowPlace = true;
        check(noted.Place == "Inbox", "search rows: the folder a message is in");
        var told = Mailer.Moved([noted], () => { Mailer.Move([noted], archive); return Task.CompletedTask; }).Result;
        check(noted.Place == "Archive" && told == "Moved to Archive", $"moves: the row and the notice say where it went ({noted.Place}; {told})");
        check(Mailer.Moved([noted], () => Task.CompletedTask).Result == "", "moves: nothing is said when nothing moved");
        long year = Store.EnsureFolder(Store.Folder(archive)!.Account, "INBOX/Archive/2026", "2026", "");
        check(Store.Folder(year)!.Place == "Archive › 2026", "folders: a nested one says what it is in");
        Store.DeleteFolder(year);
        var moved = Store.Message(noted.Id)!;
        check(moved.Folder == archive && MessageNotes.Get(moved) == "call her back" && Store.List([archive], "", Store.Quick.None).Single(m => m.Id == noted.Id).HasNote, "notes: survive a move, shown on the row");
        var again = Mail("ana@friend.org", "Plans");
        again.MessageId = noted.MessageId;
        var copy = Store.Message(Put(trash, again))!;
        check(MessageNotes.Get(copy) == "call her back", "notes: keyed by Message-ID, so another copy has it too");
        MessageNotes.Set(moved, "");
        check(MessageNotes.Get(moved) is null && !Store.List([archive], "", Store.Quick.None).Single(m => m.Id == noted.Id).HasNote, "notes: empty text deletes it");

        // ---- mute ----
        var root = Mail("list@talk.org", "Long thread");
        var rootMsg = Store.Message(Put(inbox, root, MF.Seen))!;
        Mute.Add(rootMsg);
        var reply = Mail("someone@talk.org", "Re: Long thread");
        reply.InReplyTo = root.MessageId;
        reply.References.Add(root.MessageId);
        var rid = Put(inbox, reply);
        bool announced = MailTools.Arrived(acc, Store.Message(rid)!, reply);
        check(!announced && Store.Message(rid) is { Folder: var rf, Flags: var rfl } && rf == archive && rfl.HasFlag(MF.Seen), "mute: new mail in a muted conversation is read, archived, not announced");
        check(Store.List([archive], "", Store.Quick.None).Single(m => m.Id == rid).Muted && MailTools.Quiet(Store.Message(rid)!), "mute: rows know they're muted");
        Mute.Remove(rootMsg);
        check(!Mute.Is(rootMsg), "mute: unmuted");

        // ---- quick steps ----
        var qs = new QuickStep { Name = "Done", Actions = [new RuleAction { Kind = Act.MarkRead }, new RuleAction { Kind = Act.Flag }, new RuleAction { Kind = Act.Move, Value = "T1|Archive" }] };
        var target = Store.Message(Put(inbox, Mail("boss@acme-corp.com", "Report")))!;
        bool stays = qs.Apply([target]).GetAwaiter().GetResult();
        check(!stays && Store.Message(target.Id) is { Folder: var qf, Flags: var qfl } && qf == archive && qfl.HasFlag(MF.Seen) && qfl.HasFlag(MF.Flagged), "quick steps: read, star, move in one go");

        // Address fields: "ends with @domain" and "is address" look at each address, not "Name <address>".
        var named = new MimeKit.MimeMessage(); named.From.Add(new MimeKit.MailboxAddress("Sofia Radu", "sofia@harborcoffee.example"));
        named.To.Add(new MimeKit.MailboxAddress("Ana", "ana@x.example")); named.To.Add(MimeKit.MailboxAddress.Parse("dan@y.example"));
        check(Filters.Matches(new Cond { Field = Field.From, Op = Op.EndsWith, Value = "@harborcoffee.example" }, named, 0)
           && Filters.Matches(new Cond { Field = Field.To, Op = Op.Is, Value = "dan@y.example" }, named, 0)
           && !Filters.Matches(new Cond { Field = Field.From, Op = Op.IsNot, Value = "sofia@harborcoffee.example" }, named, 0)
           && Filters.Matches(new Cond { Field = Field.From, Op = Op.StartsWith, Value = "Sofia" }, named, 0),
              "filters: begins/ends with and is on an address field test each address, with a display name too");
        var row = new Msg { FromName = "Sofia Radu", FromAddr = "sofia@harborcoffee.example", To = "Ana <ana@x.example>, dan@y.example" };
        check(Filters.Matches(new Cond { Field = Field.From, Op = Op.EndsWith, Value = "@harborcoffee.example" }, row)
           && Filters.Matches(new Cond { Field = Field.To, Op = Op.EndsWith, Value = "@x.example" }, row),
              "colour rules: the same on list rows");
        check(Filters.Matches(new Cond { Field = Field.From, Op = Op.Is, Value = "sofia radu" }, named, 0)
           && Filters.Matches(new Cond { Field = Field.From, Op = Op.Is, Value = "Sofia Radu" }, row)
           && !Filters.Matches(new Cond { Field = Field.From, Op = Op.IsNot, Value = "Sofia Radu" }, row),
              "filters: the sender is also their name (from is \"Sofia Radu\")");

        // New mail's paperclip comes from the server's BODYSTRUCTURE: a PDF named only in Content-Type (no
        // Content-Disposition) is a file; a cid picture inside the HTML and a signature are not.
        MailKit.BodyPartBasic Part(string type, string sub, string? name = null, string? disposition = null, string? cid = null)
        {
            var ct = new MimeKit.ContentType(type, sub); if (name is not null) ct.Name = name;
            return new MailKit.BodyPartBasic(ct, "1") { ContentId = cid,
                ContentDisposition = disposition is null ? null : new MimeKit.ContentDisposition(disposition) };
        }
        MailKit.MessageSummary Sum(params MailKit.BodyPart[] parts)
        {
            var mp = new MailKit.BodyPartMultipart(new MimeKit.ContentType("multipart", "mixed"), "");
            foreach (var x in parts) mp.BodyParts.Add(x);
            return new MailKit.MessageSummary(0) { Body = mp };
        }
        check(AccountSync.HasFiles(Sum(Part("text", "plain"), Part("application", "pdf", name: "menu.pdf")))
           && AccountSync.HasFiles(Sum(Part("text", "plain"), Part("application", "pdf", disposition: "attachment")))
           && !AccountSync.HasFiles(Sum(Part("text", "html"), Part("image", "png", name: "logo.png", disposition: "inline", cid: "logo@x")))
           && !AccountSync.HasFiles(Sum(Part("text", "plain"), Part("application", "pgp-signature", name: "signature.asc", disposition: "attachment")))
           && !AccountSync.HasFiles(Sum(Part("text", "plain"))),
              "new mail: a file named only in Content-Type counts as an attachment; inline pictures and signatures don't");

        // Saving an attachment leaves one file: on Windows the "downloaded from the internet" mark is a hidden NTFS
        // stream; on Linux "name.pdf:Zone.Identifier" used to appear as a second file beside it.
        var saveDir = Directory.CreateTempSubdirectory("maillabs-save-").FullName;
        Files.Save(new MimeKit.MimePart("application", "pdf") { FileName = "a.pdf", Content = new MimeKit.MimeContent(new MemoryStream(new byte[] { 37, 80, 68, 70 })) }, Path.Combine(saveDir, "a.pdf"));
        check(Directory.GetFiles(saveDir).Select(Path.GetFileName).SequenceEqual(["a.pdf"]) && File.ReadAllBytes(Path.Combine(saveDir, "a.pdf")).Length == 4,
              "files: a saved attachment is the only file it leaves in the folder");
        Directory.Delete(saveDir, true);

        // ---- read receipts and delivery notices (Receipts.cs) ----
        var asked = Mail("Boss <boss@acme-corp.com>", "Report");
        Receipts.SetRequest(asked, read: true, delivery: true);
        check(Receipts.Requested(asked) == (true, true) && Receipts.TakeDelivery(asked) && Receipts.Requested(asked) == (true, false),
              "receipts: compose's requests survive a draft; the delivery one is taken off before sending");
        Receipts.SetRequest(asked, read: true, delivery: false);
        var askedRow = Store.Message(Put(inbox, asked));
        var askedTo = Receipts.Asked(asked, askedRow!);
        Receipts.Answered(asked, askedRow!);
        check(askedTo?.Address == "boss@acme-corp.com" && Receipts.Asked(asked, askedRow!) is null, "receipts: a read receipt asked for is offered once, then not again");
        var dsn = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(
            "From: MAILER-DAEMON@mx.example\r\nTo: me@acme-corp.com\r\nSubject: Delivery Status\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: multipart/report; report-type=delivery-status; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nhi\r\n" +
            "--b\r\nContent-Type: message/delivery-status\r\n\r\nReporting-MTA: dns; mx.example\r\n\r\n" +
            "Final-Recipient: rfc822; ann@example.com\r\nAction: delivered\r\nStatus: 2.0.0\r\n\r\n" +
            "Final-Recipient: rfc822; bob@example.com\r\nAction: failed\r\nStatus: 5.1.1\r\n\r\n--b--\r\n")));
        check(Receipts.Summary(dsn) == "Delivered to ann@example.com\nCouldn't be delivered to bob@example.com" && Receipts.Summary(asked) is null,
              "receipts: a delivery notice reads as a line per recipient; ordinary mail has none");

        // ---- Trash emptied after N days, counted from when it was first seen there ----
        Put(trash, Mail("Old <old@shop.com>", "Long ago"));
        check(Store.AgedInTrash(trash, TimeSpan.FromDays(1)).Count == 0 && Store.AgedInTrash(trash, TimeSpan.FromSeconds(-10)).Count > 0,
              "trash: a message just seen in Trash isn't old yet, whatever its date");

        // ---- contacts: company, address, birthday ----
        var card = Pim.ReadVcf("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ann Lee\r\nEMAIL:ann@example.com\r\nORG:Acme\\, Inc;Sales\r\n" +
            "ADR;TYPE=WORK:;;1 Main St;Springfield;IL;62701;USA\r\nBDAY:--0501\r\nX-CUSTOM:keep\r\nEND:VCARD\r\n", true)[0];
        check(card.Company == "Acme, Inc" && card.Address == "1 Main St\n62701 Springfield\nIL\nUSA" && card.Birthday == "--05-01",
              "contacts: company, postal address and a birthday without the year are read from a vCard");
        card.Raw = "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ann Lee\r\nEMAIL:ann@example.com\r\nX-CUSTOM:keep\r\nEND:VCARD\r\n";
        card.Company = "Globex"; card.Birthday = "1990-02-03";
        var back = Pim.ReadVcf(Pim.WriteVcf([card]), true)[0];
        check(back.Company == "Globex" && back.Birthday == "1990-02-03" && back.Address == card.Address && Pim.WriteVcf([card]).Contains("X-CUSTOM:keep"),
              "contacts: the new fields are written back, and what Mail Labs doesn't show stays");
        Store.SaveContact(new Contact { Name = "Bday Person", Email = "bday@example.com", Birthday = "--" + DateTime.Today.AddDays(3).ToString("MM-dd") });
        check(Store.Occurrences(DateTime.Today, DateTime.Today.AddDays(7)).Any(e => e.Calendar == Store.Birthday && e.Start == DateTime.Today.AddDays(3) && e.Title.Contains("Bday Person")),
              "contacts: a birthday shows in the calendar as an all-day event");

        // ---- notifications: VIP senders, VIP only, folders that notify ----
        var boss = Store.Message(Put(inbox, Mail("Boss <boss@bigco.com>", "Now")))!;
        var other = Store.Message(Put(inbox, Mail("Someone <x@else.org>", "Hi")))!;
        var filed = Store.Message(Put(archive, Mail("Someone <x@else.org>", "Filed")))!;
        check(MailTools.Announces(other) && !MailTools.Announces(filed), "notify: the inbox notifies, another folder doesn't");
        s.VipSenders.Add("@bigco.com"); s.VipOnly = true;
        check(MailTools.Announces(boss) && !MailTools.Announces(other), "notify: VIP only lets a VIP's mail through");
        s.VipOnly = false;
        MailTools.SetNotifies(Store.Folder(inbox)!, false); MailTools.SetNotifies(Store.Folder(archive)!, true);
        check(!MailTools.Announces(other) && MailTools.Announces(boss) && MailTools.Announces(filed), "notify: a quiet inbox, a folder switched on, a VIP through both");

        {
            var me = new Account { DisplayName = "Ana", Email = "ana@work.example" }.Identities[0];
            var om = new MimeKit.MimeMessage { Subject = "Lunch?", MessageId = "q1@x" };
            om.From.Add(new MimeKit.MailboxAddress("Bob", "bob@x.example"));
            om.ReplyTo.Add(new MimeKit.MailboxAddress("", "list@x.example"));
            om.References.Add("q0@x");
            var r = MailTools.QuickReply(me, om, "Yes");
            check(r.Subject == "Re: Lunch?" && r.To.Mailboxes.Single().Address == "list@x.example" && r.From.Mailboxes.Single().Address == "ana@work.example",
                "quick reply: Re:, to Reply-To, from the identity");
            check(r.InReplyTo == "q1@x" && r.References.SequenceEqual(["q0@x", "q1@x"]) && r.TextBody == "Yes"
                && MailTools.QuickReply(me, r, "ok").Subject == "Re: Lunch?", "quick reply: in the thread, one Re: only");
        }
        MailTools.SetNotifies(Store.Folder(inbox)!, true); MailTools.SetNotifies(Store.Folder(archive)!, false);
        check(s.NotifyToggled.Count == 0, "notify: switched back to the default, nothing is kept");
        s.VipSenders.Clear();

        // ---- account ergonomics: a colour for its mail, paused accounts aren't checked ----
        var coloured = Store.Message(Put(inbox, Mail("Ana Pop <ana@friend.org>", "Tinted")))!;
        acc.Color = "#0068D9";
        check(ColorRule.Of(coloured) == "#0068D9", "accounts: a message takes its account's colour when no rule colours it");
        acc.Color = "";
        check(ColorRule.Of(coloured) is null, "accounts: without a colour, nothing");

        // ---- Gmail labels: a copy in the label folder puts it on, removing that copy takes it off ----
        long work = Store.EnsureFolder("T1", "Work", "Work", "");
        var planned = Store.Message(Put(inbox, Mail("Ana Pop <ana@friend.org>", "Plan")))!;
        Mailer.SetLabel([planned], Store.Folder(work)!, true);
        check(Mailer.LabelsOf(planned).SetEquals([inbox, work]), "labels: put on, the message is in its folder and the label");
        Mailer.SetLabel([planned], Store.Folder(work)!, false);
        check(Mailer.LabelsOf(planned).SetEquals([inbox]) && Store.Message(planned.Id) is not null, "labels: taken off, the message itself stays");
        check(!Mailer.IsGmail("T1"), "labels: a local account isn't Gmail");

        // ---- backup: the parts asked for, passwords only under a passphrase ----
        var (saveSecret, loadSecret) = (Secrets.Save, Secrets.Load);
        Secrets.Save = (id, _, pw) => "enc:" + pw;   // stands for DPAPI or the keyring
        Secrets.Load = (_, secret) => secret.StartsWith("enc:") ? secret[4..] : null;
        // ---- S/MIME: a certificate of yours signs and encrypts; the message opens decrypted with a good signature ----
        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
        {
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Me, E=me@acme-corp.com", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder(); san.AddEmailAddress("me@acme-corp.com");
            req.CertificateExtensions.Add(san.Build());
            using var mine = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            var p12 = mine.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, "pw");
            check(Smime.Import(acc, p12, "wrong") is null && !Smime.HasOwn(acc), "smime: a wrong password imports nothing");
            check(Smime.Import(acc, p12, "pw") is not null && Smime.HasOwn(acc), "smime: the certificate is imported");
            acc.UseSmime = true;
            var outgoing = Mail("Me <me@acme-corp.com>", "Secret plan");
            outgoing.To.Add(new MimeKit.MailboxAddress("Me", "me@acme-corp.com"));
            Smime.Outgoing(acc, outgoing, sign: true, encrypt: true);
            var round = MimeKit.MimeMessage.Load(new MemoryStream(MailLabs.Html.Bytes(outgoing)));
            var (opened, st) = Smime.Open(round, acc);
            check(Smime.Is(round) && st.Encryption == PgpEncryption.Decrypted && st.Signature == PgpSignature.Valid && opened.Body is not MimeKit.Cryptography.ApplicationPkcs7Mime,
                "smime: signed and encrypted to itself, it opens decrypted with a good signature");
            var stranger = Mail("Me <me@acme-corp.com>", "x"); stranger.To.Add(new MimeKit.MailboxAddress("Bob", "bob@nowhere.example"));
            bool refused = false;
            try { Smime.Outgoing(acc, stranger, sign: false, encrypt: true); } catch (PgpSendException) { refused = true; }
            check(refused, "smime: no certificate for a recipient, the message isn't sent unencrypted");
            // Another certificate made for the same address: from someone else's address, then with the address forged too.
            var cer = Directory.GetFiles(Path.Combine(Settings.Folder, "pgp"), "smime-*.cer").Single(f => System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(f).Subject.Contains("me@acme-corp.com"));
            var kept = File.ReadAllBytes(cer);
            using var fake = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
            Smime.Import(acc, fake.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, "pw"), "pw");
            PgpStatus From(string who) { var x = Mail(who, "hi"); Smime.Outgoing(acc, x, sign: true, encrypt: false); return Smime.Open(MimeKit.MimeMessage.Load(new MemoryStream(MailLabs.Html.Bytes(x))), null).Status; }
            check(From("Eve <eve@evil.example>").Signature == PgpSignature.UnknownKey && From("Me <me@acme-corp.com>").Signature == PgpSignature.UnknownKey && File.ReadAllBytes(cer).SequenceEqual(kept),
                "smime: a self-made certificate for a known address isn't believed and doesn't replace the known one");
            File.Delete(cer);
            check(From("Me <me@acme-corp.com>").Signature == PgpSignature.Valid, "smime: the first certificate seen from an address is taken");
            File.Delete(cer);
            Smime.Remove(acc);
        }

        // ---- out-of-office reply over ManageSieve: against a small server on this computer ----
        foreach (var otherActive in new[] { false, true })
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            Sieve.Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var heard = new System.Text.StringBuilder();
            var server = Task.Run(async () =>
            {
                using var cl = await listener.AcceptTcpClientAsync();
                using var st = cl.GetStream();
                var r = new StreamReader(st); var w = new StreamWriter(st) { NewLine = "\r\n", AutoFlush = true };
                await w.WriteLineAsync("\"IMPLEMENTATION\" \"Test\"\r\n\"SASL\" \"PLAIN\"\r\n\"SIEVE\" \"vacation\"\r\nOK");
                while (await r.ReadLineAsync() is { } line)
                {
                    heard.AppendLine(line);
                    if (line.StartsWith("PUTSCRIPT")) { while (await r.ReadLineAsync() is { } body && body.Length > 0) heard.AppendLine(body); }
                    if (line.StartsWith("LISTSCRIPTS")) await w.WriteLineAsync(otherActive ? "\"mine\" ACTIVE\r\nOK" : "OK");
                    else if (line.StartsWith("LOGOUT")) { await w.WriteLineAsync("OK"); break; }
                    else await w.WriteLineAsync("OK");
                }
            });
            var va = new Account { Id = "V1", Kind = "imap", Email = "me@acme-corp.com", User = "me", InHost = "127.0.0.1", Password = "pw" };
            var why = Sieve.Set(va, Sieve.Vacation("Away", "Back \"Monday\".", 7, ["me@acme-corp.com"])).Result;
            server.Wait(5000); listener.Stop();
            if (!otherActive)
                check(why is null && heard.ToString().Contains("PUTSCRIPT \"maillabs\"") && heard.ToString().Contains("SETACTIVE \"maillabs\"") && heard.ToString().Contains("Back \\\"Monday\\\"."),
                    "sieve: the reply is uploaded and switched on, quotes escaped");
            else check(why is not null && !heard.ToString().Contains("PUTSCRIPT"), "sieve: the server's own active filters are left alone");
        }
        {
            var sa = new Account { Id = "SV", Kind = "imap", Email = "me@sv.example" };
            Store.EnsureFolder("SV", "Lists", "Lists", "");
            Store.EnsureFolder("SV", "Trash", "Trash", "trash");
            var sv = new Settings();
            sv.Rules.Add(new Rule { Name = "lists", Conds = [new Cond { Field = Field.From, Op = Op.EndsWith, Value = "@lists.org" }, new Cond { Field = Field.Size, Op = Op.GreaterThan, Value = "500" }],
                Actions = [new RuleAction { Kind = Act.Move, Value = "SV|Lists" }, new RuleAction { Kind = Act.MarkRead }] });
            sv.Rules.Add(new Rule { Name = "body", Conds = [new Cond { Field = Field.Body, Value = "x" }], Actions = [new RuleAction { Kind = Act.Delete }] });
            sv.Rules.Add(new Rule { Name = "junk", MatchAll = false, Conds = [new Cond { Field = Field.Subject, Value = "win*" }], Actions = [new RuleAction { Kind = Act.Delete }] });
            check(Sieve.Script(sv, sa) is null, "sieve: no script while neither the reply nor the server filters are on");
            sv.ServerFilters.Add("SV");
            var script = Sieve.Script(sv, sa) ?? "";
            check(script.StartsWith("require [\"fileinto\", \"imap4flags\"];") && script.Contains("if allof (address :matches \"from\" \"*@lists.org\", size :over 500K) {")
                && script.Contains("fileinto \"Lists\";") && script.Contains("addflag \"\\\\Seen\";") && script.Contains("header :contains \"subject\" \"win*\"")
                && script.Contains("fileinto \"Trash\";") && !script.Contains("# body"), "sieve: filters said in Sieve; one on the body stays on this computer");
            sv.VacationOn.Add("SV"); sv.VacationText = "Away";
            check(Sieve.Script(sv, sa)!.Contains("\"vacation\"") && Sieve.Script(sv, sa)!.IndexOf("vacation :days") < Sieve.Script(sv, sa)!.IndexOf("if "), "sieve: the reply and the filters share the one script");
            sv.VacationOn.Clear();
            sv.Rules.Add(new Rule { Name = "keep", Conds = [new Cond { Field = Field.Subject, Value = "bill" }], Actions = [new RuleAction { Kind = Act.Copy, Value = "SV|Lists" }, new RuleAction { Kind = Act.Flag }] });
            check(System.Text.RegularExpressions.Regex.Matches(Sieve.Script(sv, sa)!, "stop;").Count == 2, "sieve: a moved message goes through no other filter, as here");
            bool CopiesHere() => Sieve.Here(sv, sa).Any(r => r.Actions.Any(x => x.Kind == Act.Copy));
            bool before = CopiesHere();
            Store.Set("sieve.SV", Sieve.Script(sv, sa)!);
            check(before && !CopiesHere() && Sieve.Here(sv, sa).Last().Actions.Single().Kind == Act.Flag && sv.Rules[^1].Actions.Count == 2, "sieve: what the server copied isn't copied again here");
        }
        Sieve.Port = 4190;

        // ---- company directory: a small LDAP server on this computer answers a search ----
        {
            var ld = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); ld.Start();
            int lport = ((System.Net.IPEndPoint)ld.LocalEndpoint).Port;
            byte[] Msg(int id, byte[] op) => Ldap.Tlv(0x30, Ldap.Int(id), op);
            byte[] Done(byte tag) => Ldap.Tlv(tag, Ldap.Enum(0), Ldap.Str(0x04, ""), Ldap.Str(0x04, ""));
            byte[] Attr(string t, string v) => Ldap.Tlv(0x30, Ldap.Str(0x04, t), Ldap.Tlv(0x31, Ldap.Str(0x04, v)));
            var serving = Task.Run(async () =>
            {
                using var cl = await ld.AcceptTcpClientAsync();
                var st = cl.GetStream();
                var buf = new byte[4096];
                await st.ReadAsync(buf);   // bind
                await st.WriteAsync(Msg(1, Done(0x61)));
                await st.ReadAsync(buf);   // search
                await st.WriteAsync(Msg(2, Ldap.Tlv(0x64, Ldap.Str(0x04, "cn=Ana Pop,dc=x"), Ldap.Tlv(0x30, Attr("cn", "Ana Pop"), Attr("mail", "ana.pop@corp.example")))));
                await st.WriteAsync(Msg(2, Ldap.Tlv(0x64, Ldap.Str(0x04, "cn=No Mail,dc=x"), Ldap.Tlv(0x30, Attr("cn", "No Mail")))));
                await st.WriteAsync(Msg(2, Done(0x65)));
            });
            var ls = new Settings { LdapUrl = $"ldap://127.0.0.1:{lport}", LdapBase = "dc=x" };
            var people = Ldap.Search(ls, "ana").Result;
            serving.Wait(5000); ld.Stop();
            check(people is [("Ana Pop", "ana.pop@corp.example")], "ldap: a search finds people with an address");
            ls.LdapUrl = "ldap://127.0.0.1:1"; Ldap.SetPassword(ls, "pw");
            bool kept = false;
            try { Ldap.Search(ls, "ana").Wait(); } catch (AggregateException x) when (x.InnerException is IOException) { kept = true; }
            check(kept, "ldap: a password is never sent without TLS");
        }

        // ---- large attachments as links: uploaded to a Nextcloud-like server on this computer, its public link comes back ----
        check(Cloud.Root("https://cloud.example.com/nc/remote.php/dav") == "https://cloud.example.com/nc", "cloud: the server's root is what comes before remote.php");
        {
            var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); port.Start(); int n = ((System.Net.IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            using var web = new System.Net.HttpListener(); web.Prefixes.Add($"http://127.0.0.1:{n}/"); web.Start();
            var seen = new List<string>();
            var serve = Task.Run(async () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    var cx = await web.GetContextAsync();
                    seen.Add(cx.Request.HttpMethod + " " + cx.Request.Url!.AbsolutePath);
                    var reply = cx.Request.HttpMethod == "POST" ? """{"ocs":{"data":{"url":"https://cloud.example.com/s/abc"}}}""" : "";
                    cx.Response.StatusCode = cx.Request.HttpMethod == "MKCOL" ? 201 : 200;
                    var b = System.Text.Encoding.UTF8.GetBytes(reply); cx.Response.OutputStream.Write(b); cx.Response.Close();
                }
            });
            var big = Path.Combine(Path.GetTempPath(), "ml-cloud-check.bin"); File.WriteAllBytes(big, new byte[1000]);
            var nc = new DavAccount { Url = $"http://127.0.0.1:{n}/remote.php/dav", User = "me" };
            var link = Cloud.Share(nc, big).Result;
            serve.Wait(5000); File.Delete(big);
            check(link == "https://cloud.example.com/s/abc" && seen.Count == 3 && seen[1].StartsWith("PUT /remote.php/dav/files/me/Mail%20Labs/ml-cloud-check%20"), "cloud: the file is uploaded into Mail Labs and shared");
        }

        var bs = new Settings();
        var acct = new Account { Kind = "imap", Name = "Work", Email = "me@work.example", InHost = "imap.work.example", OutHost = "smtp.work.example", Password = "s3cret" };
        bs.Accounts.Add(acct);
        bs.Signatures.Add(new MailSignature { Name = "Work", Html = "<b>Me</b>" });
        bs.Rules.Add(new Rule { Name = "Bills" });
        bs.Theme = "forest";
        var bfile = Path.Combine(Path.GetTempPath(), $"ml-check-{Guid.NewGuid():N}.mlbackup");
        try
        {
            Backup.Create(bfile, bs, Backup.Part.Accounts | Backup.Part.Signatures | Backup.Part.Mail, "pass phrase");
            check(Backup.Read(bfile) is { Parts: Backup.Part.Accounts | Backup.Part.Signatures | Backup.Part.Mail, Passwords: true }, "backup: says what it holds");
            var fresh = new Settings();
            check(Backup.Restore(bfile, fresh, Backup.Part.Accounts, "wrong").Error is not null && fresh.Accounts.Count == 0, "backup: a wrong passphrase brings nothing back");
            var r = Backup.Restore(bfile, fresh, Backup.Part.Accounts | Backup.Part.Signatures, "pass phrase");
            check(r.Error is null && fresh.Accounts.Single().Password == "s3cret" && fresh.Signatures.Any(x => x.Name == "Work") && fresh.Rules.Count == 0 && fresh.Theme != "forest",
                "backup: accounts with their passwords and signatures come back, filters and settings that weren't asked for don't");
            Backup.Create(bfile, bs, Backup.Part.Filters, null);
            var only = new Settings();
            check(Backup.Restore(bfile, only, Backup.Part.Filters, null).Error is null && only.Rules.Single().Name == "Bills" && only.Accounts.Count == 0, "backup: filters alone");
            File.WriteAllText(bfile + ".tmp", "cut short");
            bs.Rules = [new Rule { AccountId = "1" }, new Rule { AccountId = "2" }, new Rule { AccountId = "3" }];
            Backup.Create(bfile, bs, Backup.Part.Filters | Backup.Part.Accounts, null);
            Backup.Restore(bfile, bs, Backup.Part.Filters | Backup.Part.Accounts, null);
            check(bs.Rules.Select(x => x.AccountId).SequenceEqual(["1", "2", "3"]) && !File.Exists(bfile + ".tmp"), "backup: filters that share a name all come back, also after a backup that was cut short");
            check(bs.Accounts.Single().Password == "s3cret", "backup: without a passphrase, a password that is here stays");
        }
        finally { File.Delete(bfile); (Secrets.Save, Secrets.Load) = (saveSecret, loadSecret); }

        // ---- a paused account: nothing moves or goes behind its server's back ----
        var idle = new Account { Id = "PA", Kind = "imap", Email = "me@pause.example", Paused = true };
        Mailer.S.Accounts.Add(idle);
        long pin = Store.EnsureFolder("PA", "INBOX", "Inbox", "inbox"), ptrash = Store.EnsureFolder("PA", "Trash", "Trash", "trash");
        var pmsg = Store.Message(Put(pin, Mail("Ana Pop <ana@friend.org>", "Paused")))!;
        Mailer.Delete([pmsg]); Mailer.Move([pmsg], ptrash); Mailer.Delete([pmsg], permanent: true);
        check(Store.Message(pmsg.Id) is { } still && still.Folder == pin && still.Uid == pmsg.Uid, "paused: mail isn't moved or deleted here while the server can't hear of it");
        idle.Kind = "pop3"; idle.Paused = false;   // a folder kept here, renamed: its settings go with it
        long oldName = Store.EnsureFolder("PA", "Old", "Old", "");
        Mailer.S.HiddenFolders.Add("PA|Old"); Mailer.S.NotifyToggled.Add("PA|Old"); Mailer.S.StartFolder = "PA|Old";
        var renamed = Mailer.RenameFolder(oldName, "New").Result;
        check(renamed is null && Mailer.S.HiddenFolders.Contains("PA|New") && Mailer.S.NotifyToggled.Contains("PA|New") && Mailer.S.StartFolder == "PA|New", "folders: hidden, notifications and opened at start follow a rename");
        Mailer.S.HiddenFolders.Clear(); Mailer.S.NotifyToggled.Clear(); Mailer.S.StartFolder = "";

        // ---- outbox: a message leaves the queue only once a server has it ----
        idle.OutHost = "127.0.0.1"; idle.OutSec = Sec.None;
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); silent.Start();
        idle.OutPort = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
        var qid = Outbox.Queue(idle, MailTools.QuickReply(new Identity { Email = idle.Email, Account = idle }, Mail("Ana Pop <ana@friend.org>", "Hello"), "Yes"), DateTime.Now.AddSeconds(-1), null, MF.None, 0);
        var tick = Outbox.Tick();
        using (silent.AcceptTcpClient()) check(Store.Outgoing(qid) is not null && !Outbox.Cancel(qid), "outbox: on its way, a message is still in the queue and can't be taken back");
        silent.Stop(); tick.Wait(20000);
        check(Store.Outgoing(qid) is { Error.Length: > 0 }, "outbox: not taken by the server, it stays with the reason");
        Mailer.S.Accounts.Remove(idle);
        Store.Retry(qid, "", DateTime.Now.AddSeconds(-1)); Outbox.Tick().Wait();
        check(Store.Outgoing(qid) is { Error.Length: > 0 }, "outbox: with its account gone, it stays with the reason");
        Store.Unqueue(qid);
        idle.AutoCc = "boss@acme-corp.com";
        check(MailTools.QuickReply(new Identity { Email = idle.Email, Account = idle }, Mail("Ana Pop <ana@friend.org>", "Hello"), "Yes").Cc.Mailboxes.Single().Address == "boss@acme-corp.com", "quick reply: the account's Always Cc is on it");
        Store.DeleteAccount("PA");

        // ---- contacts: labels (vCard CATEGORIES), and a list that isn't cut short ----
        var labelled = Pim.ReadVcf("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Lab\r\nEMAIL:lab@example.com\r\nCATEGORIES:Company,R\\,D,Company\r\nEND:VCARD\r\n")[0];
        check(labelled.Labels == "Company,R D" && Pim.WriteVcf([labelled]).Contains("CATEGORIES:Company,R D"), "contacts: labels are read from CATEGORIES and written back");
        Store.SaveContact(labelled);
        check(Store.Contacts("", null, "R D").Select(c => c.Email).SequenceEqual(["lab@example.com"]) && Store.Contacts("", null, "R").Count == 0
              && Store.ContactLabelNames().Contains("R D"), "contacts: the list shows those with one label, and offers every label in use");
        check(ContactLabels.Color("Company") == ContactLabels.Color("company") && ContactLabels.Color("Zeta") == ContactLabels.Color("Zeta"), "contacts: a label keeps its colour");

        // ---- events: reminders and people invited ----
        var invited = Pim.ReadIcs("BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:m1\r\nSEQUENCE:2\r\nDTSTART:20300105T090000Z\r\nDTEND:20300105T100000Z\r\n" +
            "SUMMARY:Plan\r\nORGANIZER;CN=Boss:mailto:boss@acme-corp.com\r\nATTENDEE;CN=Ann;PARTSTAT=ACCEPTED:mailto:ann@example.com\r\n" +
            "ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bob@example.com\r\nBEGIN:VALARM\r\nTRIGGER:-PT30M\r\nACTION:DISPLAY\r\nEND:VALARM\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")[0];
        check(invited.Organizer == "boss@acme-corp.com" && invited.Attendees.Count == 2 && invited.Attendees[0] == new Attendee("ann@example.com", "Ann", "ACCEPTED")
              && invited.Alarm == 30 && invited.Sequence == 2, "events: organizer, people invited with their answers, the reminder and the sequence are read");
        invited.Alarm = 60;
        invited.Attendees[1] = invited.Attendees[1] with { Status = "DECLINED" };
        var reread = Pim.ReadIcs(Pim.WriteIcs([invited], "REPLY"))[0];
        check(reread.Alarm == 60 && reread.Attendees[1].Status == "DECLINED" && Pim.Method(Pim.WriteIcs([invited], "REPLY")) == "REPLY",
              "events: a changed reminder and answer are written back, with the invitation's method");
        Store.SaveEvent(invited);
        var stored = Store.EventByUid("m1");
        check(stored is { Alarm: 60, Organizer: "boss@acme-corp.com", Sequence: 2 } && stored.Attendees.SequenceEqual(invited.Attendees),
              "events: reminder, organizer and people are kept in the cache");
        check(Invites.Parse("Ann <ann@example.com>, carl@example.com", invited.Attendees) is [{ Status: "ACCEPTED" }, { Email: "carl@example.com", Status: "NEEDS-ACTION" }]
              && Invites.Parse("not an address", []) is null, "events: invitees typed in keep the answers of those already invited; a wrong address is refused");
        check(new CalEvent { Start = new DateTime(2030, 1, 1, 9, 0, 0) }.RemindAt == new DateTime(2030, 1, 1, 8, 45, 0)
              && new CalEvent { Start = new DateTime(2030, 1, 1), AllDay = true }.RemindAt == new DateTime(2030, 1, 1),
              "events: without a reminder of its own, 15 minutes before (an all-day event when its day starts)");

        // ---- tasks: priority, repeat, and what other apps put in them ----
        var todo = Pim.ReadTodo("BEGIN:VCALENDAR\r\nBEGIN:VTODO\r\nUID:t1\r\nSUMMARY:Pay rent\r\nPRIORITY:1\r\nRRULE:FREQ=MONTHLY\r\nDUE:20300101T090000Z\r\n" +
            "CATEGORIES:Home\r\nBEGIN:VALARM\r\nTRIGGER:-PT1H\r\nEND:VALARM\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")[0];
        todo.Raw = "BEGIN:VCALENDAR\r\nBEGIN:VTODO\r\nUID:t1\r\nSUMMARY:Pay rent\r\nPRIORITY:1\r\nRRULE:FREQ=MONTHLY\r\nCATEGORIES:Home\r\nBEGIN:VALARM\r\nTRIGGER:-PT1H\r\nEND:VALARM\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var due = todo.Due;
        todo.Done = true;
        check(todo.High && todo.Advance() && !todo.Done && todo.Due == due!.Value.AddMonths(1), "tasks: a repeating task ticked done comes back a month later");
        var written = Pim.WriteTodo(todo);
        check(written.Contains("CATEGORIES:Home") && written.Contains("BEGIN:VALARM") && Pim.ReadTodo(written)[0] is { Priority: 1, Rule: "FREQ=MONTHLY", Done: false },
              "tasks: an edited task keeps its categories and alarm from the other app");
    }
}
