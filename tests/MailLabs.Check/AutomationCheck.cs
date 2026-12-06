using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MailLabs;
using MimeKit;

/// <summary>
/// Checks for the command line and the sister-app files (Automation.cs, Family.cs); called from Program.cs after the
/// database is set up. No network, and nothing outside a temporary folder: the pipe, the log and the shared folder
/// are pointed there first, so the real Mail Labs of whoever runs this is never met.
/// </summary>
static class AutomationCheck
{
    static MimeMessage Mail(string from, string subject, string body = "x", string to = "me@northfield.example")
    {
        var m = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body }, Date = DateTimeOffset.Now };
        m.From.Add(MailboxAddress.Parse(from));
        m.To.AddRange(InternetAddressList.Parse(to));
        return m;
    }

    static MimeMessage WithFile(string from, string subject, string file, string content)
    {
        var m = Mail(from, subject);
        var b = new BodyBuilder { TextBody = "see attached" };
        b.Attachments.Add(file, Encoding.UTF8.GetBytes(content), ContentType.Parse("application/octet-stream"));
        m.Body = b.ToMessageBody();
        return m;
    }

    static long Put(long folder, MimeMessage m, MF flags = MF.None)
    {
        var raw = Html.Bytes(m);
        return Store.Insert(folder, [NewMsg.From(m, Store.NextLocalUid(folder), flags, raw.Length)], [raw])[0];
    }

    /// <summary>Program.cs answers "--args …" with the arguments it got, as JSON: how a command line reaches a .NET program.</summary>
    public static int EchoArgs(string[] args)
    {
        using var o = Console.OpenStandardOutput();
        o.Write(JsonSerializer.SerializeToUtf8Bytes(args));
        return 0;
    }

    public static void Run(Action<bool, string> check)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "maillabs-check-auto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        Automation.PipeName = "mail-labs-check-" + Guid.NewGuid().ToString("N");
        Automation.LogFile = Path.Combine(tmp, "automation.log");
        Family.Root = null;
        Automation.Result Do(params string[] a) => Automation.Run(a, tmp).GetAwaiter().GetResult();

        var s = new Settings();
        var acc = new Account { Id = "AU1", Kind = "local", Name = "Studio", Email = "ana@northfield.example", DisplayName = "Ana" };
        s.Accounts.Add(acc);
        Mailer.Start(s);   // a local account: its folders, no server
        long inbox = Store.FolderByRole("AU1", "inbox")!.Id, trash = Store.FolderByRole("AU1", "trash")!.Id;

        // ---- arguments ----
        var a = Automation.Parse(["LIST", "--folder", "Sofia's menus", "--id", "3", "--id", "4", "--unread", "--timeout", "7"], tmp);
        check(a is { Command: "list", Timeout: 7 } && a.One("folder") == "Sofia's menus" && a.All("id") is ["3", "4"] && a.Has("unread") && !a.Has("json"),
            "cli: a command, its options with values, repeated ones, switches, --timeout");
        check(Do("frobnicate") is { Code: 2 } u1 && u1.Err.Contains("Usage") && Do("list", "--bogus") is { Code: 2 } u2 && u2.Err.Contains("--bogus") && u2.Err.Contains("Usage")
            && Do("list", "--search") is { Code: 2 } && Do("list", "stray") is { Code: 2 } && Do() is { Code: 2 } && Do("list", "--timeout", "0") is { Code: 2 },
            "cli: an unknown command or option, a missing value, a stray word are exit 2 with the usage line");
        check(Do("mark", "--json", "--read") is { Code: 2 } && Do("empty", "--id", "1") is { Code: 2 }, "cli: an option of another command is refused");
        check(Do("export-secrets", "--to", "x.json") is { Code: 2 } && Do("import-secrets", "--from", "x.json") is { Code: 2 }, "cli: the running app never exports or imports passwords");

        // What a caller that quotes by the Windows rules passes arrives whole: quotes, backslashes, spaces, a trailing backslash.
        string[] tricky = ["--subject", "He said \"hi\" \\ and left", "C:\\Program Files\\Mail Labs\\", "a\\\"b", "", "tab\there", "ünï — 日本"];
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!) == "dotnet") psi.ArgumentList.Add(typeof(AutomationCheck).Assembly.Location);
        psi.ArgumentList.Add("--args");
        foreach (var t in tricky) psi.ArgumentList.Add(t);
        using (var p = Process.Start(psi)!)
        {
            var echoed = JsonSerializer.Deserialize<string[]>(p.StandardOutput.ReadToEnd()) ?? [];
            p.WaitForExit();
            check(echoed.SequenceEqual(tricky), "cli: the runtime's own arguments keep quotes, backslashes, spaces and non-ASCII text as given");
        }

        // ---- which messages ----
        long m1 = Put(inbox, Mail("Sofia Radu <sofia@harborcoffee.example>", "Menu boards", "the new menu boards are ready")),
             m2 = Put(inbox, Mail("billing@shop.example", "Invoice 1042", "your invoice"), MF.Seen),
             m3 = Put(inbox, WithFile("billing@shop.example", "Receipt: May / June", "receipt.pdf", "PDF-1")),
             m4 = Put(trash, Mail("sofia@harborcoffee.example", "Menu boards (old)"));
        var old = Mail("sofia@harborcoffee.example", "Menu last year");
        old.Date = DateTimeOffset.Now.AddDays(-400);
        long m5 = Put(inbox, old, MF.Seen);
        List<long> Ids(params string[] opts) => Automation.Parse(["list", .. opts], tmp) is var la ? [.. Automation.Select(la, sort: Automation.SortOf(la)).Select(m => m.Id)] : [];
        check(Ids("--search", "menu").Order().SequenceEqual(new[] { m1, m5 }.Order()), "cli: a search looks everywhere but Trash and Spam");
        check(Ids("--search", "menu", "--folder", "trash") is [var t1] && t1 == m4 && Ids("--search", "from:billing subject:invoice") is [var t2] && t2 == m2, "cli: --folder names one; from: and subject: narrow the search");
        check(Ids("--id", m2.ToString(), "--id", m4.ToString(), "--id", "999999").Order().SequenceEqual(new[] { m2, m4 }.Order()), "cli: --id takes those messages, a number that isn't there is left out");
        check(Ids("--unread").Order().SequenceEqual(new[] { m1, m3 }.Order()) && Ids("--attachments") is [var t3] && t3 == m3, "cli: --unread and --attachments");
        check(Ids("--search", "menu", "--since", "30d") is [var t4] && t4 == m1 && Ids("--since", DateTime.Today.AddDays(-500).ToString("yyyy-MM-dd")).Count == 4 && Ids("--limit", "2").Count == 2,
            "cli: --since by days or date, --limit");
        check(Ids("--account", "ana@northfield.example", "--folder", "Inbox").Count == 4 && Do("list", "--account", "nobody") is { Code: 2 } && Do("list", "--folder", "Nowhere") is { Code: 2 }
            && Do("list", "--since", "soon") is { Code: 2 } && Do("list", "--id", "x") is { Code: 2 } && Do("list", "--id", "1", "--search", "x") is { Code: 2 },
            "cli: --account by name or address; no such account or folder, a bad date or id are exit 2");
        s.SavedSearches.Add(new SavedSearch { Name = "Unread invoices", Query = "from:billing", Quick = Store.Quick.Unread, AccountId = "AU1" });
        check(Ids("--saved-search", "unread INVOICES") is [var t5] && t5 == m3 && Do("list", "--saved-search", "none") is { Code: 2 }, "cli: a saved search by its name");
        Store.Sort SortOf(params string[] opts) => Automation.SortOf(Automation.Parse(["list", .. opts], tmp));
        check(SortOf() == default && SortOf("--sort", "FROM") == new Store.Sort(Store.SortKey.From, true) && SortOf("--sort", "from", "--desc") == new Store.Sort(Store.SortKey.From, false)
            && SortOf("--sort", "subject") == new Store.Sort(Store.SortKey.Subject, true) && SortOf("--sort", "size") == new Store.Sort(Store.SortKey.Size, false)
            && SortOf("--asc") == new Store.Sort(Store.SortKey.Date, true) && SortOf("--sort", "date", "--desc") == default,
            "cli: --sort date|from|subject|size in each key's own direction (from, subject A to Z), --asc and --desc turn it");
        check(Do("list", "--sort", "colour") is { Code: 2 } && Do("list", "--asc", "--desc") is { Code: 2 } && Do("list", "--sort") is { Code: 2 }
            && Do("list", "--id", m1.ToString(), "--sort", "from") is { Code: 2 } && Do("mark", "--read", "--folder", "inbox", "--sort", "from") is { Code: 2 } r9 && r9.Err.Contains("Unknown option"),
            "cli: an unknown --sort, --asc with --desc, --sort with --id or outside list are exit 2");
        check(Do("remind", "--id", m1.ToString(), "--at", "2030-01-02 08:00") is { Code: 0, Out: "1 set" } && Reminders.List().Single().At == new DateTime(2030, 1, 2, 8, 0, 0)
            && Do("remind", "--id", m1.ToString(), "--clear") is { Code: 0, Out: "1 cleared" } && !Reminders.Any()
            && Do("remind", "--id", m1.ToString()) is { Code: 2 } && Do("remind", "--id", m1.ToString(), "--at", "tomorrow") is { Code: 2 } && Do("remind", "--at", "2030-01-02 08:00") is { Code: 2 }
            && Do("remind", "--id", m1.ToString(), "--clear", "--at", "2030-01-02 08:00") is { Code: 2 } && Do("remind", "--id", "999999", "--clear") is { Code: 1 },
            "cli: remind --id --at sets a reminder, --clear takes it off; neither, both, a bad time or no --id are exit 2");
        check(Ids("--search", "menu") is [var s1, var s2] && s1 == m1 && s2 == m5 && Ids("--search", "menu", "--sort", "subject", "--desc") is [var s3, var s4] && s3 == m5 && s4 == m1,
            "cli: list --sort orders the selection");

        // ---- list ----
        var line = Do("list", "--id", m1.ToString());
        check(line.Code == 0 && line.Out.Split('\t') is [var c0, var c1, "sofia@harborcoffee.example", "Menu boards"] && c0 == m1.ToString() && c1.Length == 16, "cli: list prints id, date, from, subject between tabs");
        var json = JsonDocument.Parse(Do("list", "--json", "--id", m3.ToString()).Out).RootElement[0];
        check(json.GetProperty("id").GetInt64() == m3 && json.GetProperty("account").GetString() == "Studio" && json.GetProperty("folder").GetString() == "Inbox"
            && json.GetProperty("from").GetString() == "billing@shop.example" && json.GetProperty("to").GetString() == "me@northfield.example" && json.GetProperty("unread").GetBoolean()
            && json.GetProperty("attachments").GetInt32() == 1 && json.GetProperty("date").GetString()!.EndsWith('Z') && json.TryGetProperty("fromName", out _) && json.TryGetProperty("subject", out _),
            "cli: list --json has id, date, account, folder, from, fromName, to, subject, unread, attachments");
        // A signed message: the server's summary gave it a paperclip for its signature, the body has nothing to save.
        var signedRaw = Html.Bytes(Mail("victor@fernfield.example", "Signed, no files"));
        long signed = Store.Insert(inbox, [NewMsg.From(Html.Parse(signedRaw), Store.NextLocalUid(inbox), MF.Seen, signedRaw.Length) with { Attach = true }], [signedRaw])[0];
        long unfetched = Store.Insert(inbox, [NewMsg.From(Mail("victor@fernfield.example", "Not downloaded yet"), Store.NextLocalUid(inbox), MF.Seen, 10) with { Attach = true }])[0];
        var withFiles = Ids("--attachments");
        check(!withFiles.Contains(signed) && withFiles.Contains(unfetched) && withFiles.Contains(m3) && Do("list", "--json", "--id", signed.ToString()).Out.Contains("\"attachments\": 0")
            && Do("save-attachments", "--id", signed.ToString(), "--to", "none") is { Code: 1 }, "cli: --attachments, the attachments count and save-attachments agree: a signature's paperclip is not a file");
        Store.DeleteMessages([signed, unfetched]);
        check(Do("list", "--search", "zzzznothing") is { Code: 1, Out: "" } && Do("list", "--json", "--search", "zzzznothing") is { Code: 1 } none && none.Out.Trim() == "[]", "cli: nothing matched is exit 1");

        // ---- save-attachments ----
        var dir = Path.Combine(tmp, "files");
        var first = Do("save-attachments", "--id", m3.ToString(), "--to", "files");
        var second = Do("save-attachments", "--search", "receipt", "--to", dir, "--mark-read");
        check(first.Code == 0 && first.Out.Trim() == Path.Combine(dir, "receipt.pdf") && File.ReadAllText(Path.Combine(dir, "receipt.pdf")) == "PDF-1"
            && second.Out.Trim() == Path.Combine(dir, "receipt (2).pdf"), "cli: attachments saved into the folder (made, relative to the caller); a file already there is never replaced: (2)");
        check(Store.Message(m3)!.Flags.HasFlag(MF.Seen), "cli: --mark-read marks the message whose files were saved");
        var named = Do("save-attachments", "--id", m3.ToString(), "--to", dir, "--name", "{date}-{from}-{subject}-{name}", "--types", "PDF,xlsx");
        check(Path.GetFileName(named.Out.Trim()) == $"{DateTime.Today:yyyy-MM-dd}-billing@shop.example-Receipt_ May _ June-receipt.pdf", "cli: --name fills {date} {from} {subject} {name}; nothing in them starts a folder");
        var m3row = Store.Message(m3)!;
        check(Automation.AttachmentName("{subject}", m3row, "a.PDF") == "Receipt_ May _ June.PDF" && Automation.AttachmentName(@"..\..\{name}", m3row, @"..\evil.exe") == "evil.exe"
            && Automation.AttachmentName("{subject}", m3row, new string('x', 300) + ".pdf").EndsWith(".pdf"), "cli: a name without {name} keeps the extension; a pattern or file name can't leave the folder");
        check(Do("save-attachments", "--id", m3.ToString(), "--to", dir, "--types", "docx") is { Code: 1 } && Do("save-attachments", "--id", m1.ToString(), "--to", dir) is { Code: 1 }
            && Do("save-attachments", "--id", m3.ToString()) is { Code: 2 }, "cli: no attachment of that type, or none at all, is exit 1; no --to is exit 2");

        // ---- export ----
        var eml = Do("export", "--id", m1.ToString(), "--id", m3.ToString(), "--to", "out");
        var files = Directory.GetFiles(Path.Combine(tmp, "out")).Select(Path.GetFileName).Order().ToList();
        check(eml is { Code: 0, Out: "2 exported" } && files.SequenceEqual(new[] { $"{DateTime.Today:yyyy-MM-dd}-Menu boards.eml", $"{DateTime.Today:yyyy-MM-dd}-Receipt_ May _ June.eml" })
            && MimeMessage.Load(Path.Combine(tmp, "out", files[0]!)).Subject == "Menu boards", "cli: export writes date-subject.eml, one per message, as the server sent it");
        Do("export", "--id", m1.ToString(), "--to", "out");
        check(Directory.GetFiles(Path.Combine(tmp, "out")).Length == 3, "cli: exporting again doesn't replace the file that is there");
        long tricked = Put(inbox, Mail("x@y.example", "From lines", "hello\nFrom here on\n>From before\nbye"), MF.Seen);
        var box = Path.Combine(tmp, "box", "all.mbox");
        var mb = Do("export", "--id", m1.ToString(), "--id", tricked.ToString(), "--format", "mbox", "--to", box);
        using (var f = File.OpenRead(box))
        {
            var parser = new MimeParser(f, MimeFormat.Mbox);
            var back = new List<MimeMessage>();
            while (!parser.IsEndOfStream) back.Add(parser.ParseMessage());
            var text = File.ReadAllText(box);
            check(mb is { Code: 0, Out: "2 exported" } && back.Count == 2 && back.Select(x => x.Subject).Order().SequenceEqual(["From lines", "Menu boards"])
                && text.StartsWith("From ") && text.Contains("\n>From here on") && text.Contains("\n>>From before"), "cli: export --format mbox writes one file a mail app reads back; From lines inside are quoted");
        }
        check(Do("export", "--search", "zzzznothing", "--to", "out") is { Code: 1 } && Do("export", "--id", "1", "--format", "pst", "--to", "out") is { Code: 2 }, "cli: export of nothing is exit 1, an unknown format exit 2");

        // ---- mark, apply, empty, status ----
        check(Do("mark", "--read") is { Code: 2 } && Do("mark", "--id", "1") is { Code: 2 } && Do("mark", "--star", "--unstar", "--id", "1") is { Code: 2 }, "cli: mark wants one action and to be told which messages");
        check(Do("mark", "--unread", "--id", m2.ToString()) is { Code: 0, Out: "1 marked" } && !Store.Message(m2)!.Flags.HasFlag(MF.Seen)
            && Do("mark", "--star", "--search", "invoice") is { Code: 0 } && Store.Message(m2)!.Flags.HasFlag(MF.Flagged)
            && Do("mark", "--read", "--unread", "--folder", "inbox").Code == 0 && Store.List([inbox], "", Store.Quick.Unread).Count == 0
            && Do("mark", "--read", "--search", "zzzznothing") is { Code: 1 }, "cli: mark --unread, --star; --read --unread marks the unread ones read; nothing matched is exit 1");
        s.QuickSteps.Add(new QuickStep { Name = "Bin it", Actions = [new RuleAction { Kind = Act.Flag }, new RuleAction { Kind = Act.Delete }] });
        s.Rules.Add(new Rule { Name = "Receipts", Conds = [new Cond { Field = Field.Subject, Value = "never matches anything" }], Actions = [new RuleAction { Kind = Act.Tag, Value = "$label2" }] });
        check(Do("apply", "--quick-step", "bin IT", "--id", m5.ToString()) is { Code: 0, Out: "1 done" } && Store.Message(m5) is { Flagged: true } gone && gone.Folder == trash, "cli: apply runs a Quick Step's actions");
        check(Do("apply", "--filter", "Receipts", "--id", m3.ToString()) is { Code: 0 } && Store.Message(m3)!.Tags == "$label2", "cli: apply runs a filter's actions on the chosen messages, whatever its conditions");
        check(Do("apply", "--quick-step", "nope", "--id", "1") is { Code: 2 } && Do("apply", "--filter", "nope", "--id", "1") is { Code: 2 } && Do("apply", "--id", "1") is { Code: 2 }
            && Do("apply", "--quick-step", "Bin it") is { Code: 2 } && Do("apply", "--quick-step", "Bin it", "--search", "zzzznothing") is { Code: 1 }, "cli: apply: an unknown name is exit 2, no selection exit 2, nothing matched exit 1");
        check(Do("empty") is { Code: 2 } && Do("empty", "--trash", "--spam", "--account", "Studio") is { Code: 0, Out: "2 deleted" } && Store.List([trash], "", Store.Quick.None).Count == 0, "cli: empty --trash deletes what is in Trash, for good");
        var st = JsonDocument.Parse(Do("status", "--json").Out).RootElement;
        check(st.GetProperty("running").GetBoolean() && st.GetProperty("accounts").GetInt32() == 1 && st.GetProperty("version").GetString()!.Split('.').Length == 3 && st.GetProperty("data").GetString()!.Length > 0, "cli: status --json says running, version, data, accounts");
        check(Do("quit") is { Code: 2 }, "cli: quit needs an app that can close");

        // ---- send: the message, and the ways it can't be made ----
        check(Do("send", "--to", "x@y.example") is { Code: 2 } e1 && e1.Err.Contains("no account") && Do("send", "--account", "Studio", "--to", "x@y.example") is { Code: 2 }, "cli: send without an account that has a server is exit 2");
        var work = new Account { Id = "AU2", Kind = "imap", Name = "Work", Email = "ana@work.example", DisplayName = "Ana Pop", Signature = "<b>Ana</b>", OutHost = "127.0.0.1", OutPort = 9 };
        work.Aliases.Add(new Identity { Name = "Sales", Email = "sales@work.example", ReplyTo = "office@work.example" });
        s.Accounts.Add(work);   // after Mailer.Start: it is never connected
        Sig.Adopt(s, work);     // its signature from before the library, as the first start moves it
        s.MessageTemplates.Add(new MessageTemplate { Name = "Offer", Subject = "Offer for {name}", To = "Dan Pop <dan@client.example>", Body = "<p>Hello {first name}, from {my name}</p>" });
        var attach = Path.Combine(tmp, "note.txt");
        File.WriteAllText(attach, "hi");
        var (from1, msg1) = Automation.Compose(Automation.Parse(["send", "--to", "a@x.example, b@x.example", "--to", "c@x.example", "--cc", "d@x.example", "--subject", "Hi", "--body", "line 1\nline <2>", "--attach", "note.txt"], tmp));
        check(from1 == work && msg1.From.Mailboxes.Single() is { Address: "ana@work.example", Name: "Ana Pop" } && msg1.To.Count == 3 && msg1.Cc.Count == 1 && msg1.Subject == "Hi"
            && msg1.HtmlBody!.Contains("line 1<br>line &lt;2&gt;") && msg1.HtmlBody.Contains("<b>Ana</b>") && msg1.TextBody!.Contains("line <2>") && msg1.Attachments.Single() is MimePart { FileName: "note.txt" },
            "cli: send builds what compose would: the first account, recipients repeated or comma-separated, text made HTML, the signature, attachments");
        var (_, msg2) = Automation.Compose(Automation.Parse(["send", "--from", "sales@work.example", "--template", "offer", "--no-signature", "--sign", "--encrypt"], tmp));
        check(msg2.From.Mailboxes.Single().Address == "sales@work.example" && msg2.ReplyTo.Mailboxes.Single().Address == "office@work.example" && msg2.To.Mailboxes.Single().Address == "dan@client.example"
            && msg2.Subject == "Offer for Dan Pop" && msg2.HtmlBody!.Contains("Hello Dan, from Sales") && !msg2.HtmlBody.Contains("<b>Ana</b>") && Pgp.Requested(msg2) == (true, true),
            "cli: send --from an identity, --template fills what the options leave out, --no-signature, --sign --encrypt asked for");
        var (_, msg3) = Automation.Compose(Automation.Parse(["send", "--to", "x@y.example", "--html", "--body", "<i>hi</i>", "--template", "Offer", "--subject", "Mine"], tmp));
        check(msg3.Subject == "Mine" && msg3.HtmlBody!.Contains("<i>hi</i>") && !msg3.HtmlBody.Contains("Hello") && msg3.To.Mailboxes.Single().Address == "x@y.example", "cli: what the options give wins over the template; --html is taken as it is");
        check(Do("send", "--subject", "x") is { Code: 2 } && Do("send", "--to", "not an address") is { Code: 2 } && Do("send", "--to", "x@y.example", "--attach", "missing.pdf") is { Code: 2 }
            && Do("send", "--to", "x@y.example", "--body-file", "missing.txt") is { Code: 2 } && Do("send", "--to", "x@y.example", "--template", "nope") is { Code: 2 }
            && Do("send", "--to", "x@y.example", "--from", "stranger@x.example") is { Code: 2 } && Do("send", "--to", "x@y.example", "--body", "a", "--body-file", "note.txt") is { Code: 2 },
            "cli: send with nobody to send to, a bad address, a missing file, an unknown template or identity is exit 2");
        var unsent = Do("send", "--to", "x@y.example", "--subject", "x", "--body", "x", "--timeout", "20");
        check(unsent.Code == 2 && unsent.Err.StartsWith("Not sent: ") && Store.Outbox().Count == 0, "cli: a server that can't be reached is exit 2 with the reason, and nothing is left queued");
        SignaturesCheck.Cli(check, s, work, tmp, a => Do(a) is var r ? (r.Code, r.Out, r.Err) : default);

        // ---- MCP: an AI client's commands (mail-labs --mcp) ----
        Automation.Result Ai(params string[] a) => Automation.Run(a, tmp, mcp: true).GetAwaiter().GetResult();
        check(Do("read", "--id", m1.ToString()) is { Code: 0 } rd && rd.Out.Contains("Subject: Menu boards") && rd.Out.Contains("the new menu boards are ready")
            && Do("read") is { Code: 2 } && Do("read", "--id", "1", "--id", "2") is { Code: 2 } && Do("read", "--id", "999999") is { Code: 1 },
            "cli: read prints one message's headers and text; no --id or two are exit 2");
        check(Ai("list") is { Code: 2 } off && off.Err.Contains("off"), "mcp: refused while AI access is off (the default)");
        s.McpEnabled = true;
        int approvals = 0;
        string shown = "";
        Automation.ConfirmSend = text => { approvals++; shown = text; return Task.FromResult(false); };
        var declined = Ai("send", "--to", "x@y.example", "--subject", "From the AI", "--body", "hello there");
        check(Ai("list", "--id", m1.ToString()) is { Code: 0 } && Ai("empty", "--trash") is { Code: 2 } e2 && e2.Err.Contains("isn't available") && Ai("export", "--to", "x") is { Code: 2 }
            && Ai("apply", "--filter", "x", "--id", "1") is { Code: 2 }, "mcp: lists and reads, but never empties, exports or runs rules");
        check(declined.Code == 2 && declined.Err.Contains("didn't approve") && approvals == 1 && shown.Contains("To: x@y.example") && shown.Contains("Subject: From the AI") && shown.Contains("hello there")
            && Store.Outbox().Count == 0, "mcp: send shows the whole message to the user first; declined, nothing is sent or queued");
        s.McpSendUnasked = true;
        var unasked = Ai("send", "--to", "x@y.example", "--subject", "x", "--body", "x", "--timeout", "20");
        check(approvals == 1 && unasked.Code == 2 && unasked.Err.StartsWith("Not sent: ") && !unasked.Err.Contains("approve"),
            "mcp: with sending allowed once in Settings, it goes to the server without the dialog");
        s.McpSendUnasked = false;
        Automation.ConfirmSend = null;
        check(Ai("send", "--to", "x@y.example", "--subject", "x", "--body", "x") is { Code: 2 } && approvals == 1, "mcp: with nobody to ask, nothing is sent");
        check(Mcp.Command("send_message", new() { ["to"] = "a@x.example", ["subject"] = "s", ["body"] = "b" }) is ["send", "--timeout", "600", "--to", "a@x.example", "--subject", "s", "--body", "b"]
            && Mcp.Command("mark_messages", new() { ["ids"] = new System.Text.Json.Nodes.JsonArray(3, 4), ["as"] = "star" }) is ["mark", "--id", "3", "--id", "4", "--star"]
            && Mcp.Command("list_messages", new() { ["unread"] = true, ["search"] = "menu" }) is ["list", "--json", "--limit", "50", "--search", "menu", "--unread"],
            "mcp: tools become the commands they stand for");
        bool Throws(Action f) { try { f(); return false; } catch (FormatException) { return true; } }
        check(Throws(() => Mcp.Command("mark_messages", new() { ["ids"] = new System.Text.Json.Nodes.JsonArray(1), ["as"] = "delete" })) && Throws(() => Mcp.Command("empty_trash", new()))
            && Throws(() => Mcp.Command("send_message", new() { ["to"] = 5 })), "mcp: an unknown tool or a wrong argument is refused");
        var init = Mcp.Handle(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""")!.AsObject()).GetAwaiter().GetResult()!;
        var tools = Mcp.Handle(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!.AsObject()).GetAwaiter().GetResult()!;
        check(init["result"]!["protocolVersion"]!.GetValue<string>() == "2025-06-18" && tools["result"]!["tools"]!.AsArray() is { Count: 5 } tl
            && tl.All(t => t!["annotations"]!["destructiveHint"]!.GetValue<bool>() == false)
            && tl.Where(t => t!["annotations"]!["readOnlyHint"]!.GetValue<bool>()).Select(t => t!["name"]!.GetValue<string>()).SequenceEqual(["list_messages", "read_message", "check_mail"])
            && Mcp.Handle(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")!.AsObject()).GetAwaiter().GetResult() is null
            && Mcp.Handle(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","id":3,"method":"nope"}""")!.AsObject()).GetAwaiter().GetResult()!["error"]!["code"]!.GetValue<int>() == -32601,
            "mcp: initialize, tools/list (reading tools marked read-only, none destructive), notifications, unknown methods");
        s.McpEnabled = false;
        s.Accounts.Remove(work);

        // ---- the pipe: one request, one answer ----
        Automation.Serve();
        var viaPipe = Automation.Ask(["list", "--json", "--id", m1.ToString()], tmp, 30, "no answer").GetAwaiter().GetResult();
        var bad = Automation.Ask(["list", "--nonsense"], tmp, 30, "no answer").GetAwaiter().GetResult();
        var both = Task.WhenAll(Automation.Ask(["status"], tmp, 30, ""), Automation.Ask(["status", "--json"], tmp, 30, "")).GetAwaiter().GetResult();
        check(viaPipe.Code == 0 && JsonDocument.Parse(viaPipe.Out).RootElement[0].GetProperty("subject").GetString() == "Menu boards" && bad.Code == 2 && bad.Err.Contains("Usage")
            && both.All(r => r.Code == 0), "cli: a command sent over the pipe comes back with its exit code and text; two at once are both answered");

        // ---- the program that was started: a mistake never reaches the app ----
        // "Not running" (a mutex nobody holds), starting the app is counted, and the pipe is one nobody answers: a
        // mistake that got past the arguments would start the app, wait 30 s for it and come back without the usage.
        Automation.MutexName += "-check-" + Guid.NewGuid().ToString("N");
        int started = 0;
        Automation.StartApp = () => started++;
        Automation.Result Client(params string[] a) => Automation.Client(a, tmp).GetAwaiter().GetResult();
        string[][] wrong =
        [
            [], ["frobnicate"], ["list", "--bogus"], ["list", "stray"], ["list", "--limit"], ["list", "--limit", "0"], ["list", "--id", "x"], ["list", "--since", "soon"],
            ["list", "--id", "1", "--search", "x"], ["list", "--search", "a", "--search", "b"], ["status", "--timeout", "0"], ["quit", "--now"],
            ["mark"], ["mark", "--read"], ["mark", "--id", "1"], ["mark", "--id", "1", "--read", "--star"],
            ["apply", "--id", "1"], ["apply", "--quick-step", "a"], ["apply", "--id", "1", "--quick-step", "a", "--filter", "b"],
            ["empty"], ["empty", "--account", "Studio"], ["save-attachments", "--id", "1"], ["export", "--id", "1"], ["export", "--to", "x", "--format", "zip"],
            ["send"], ["send", "--subject", "x"], ["send", "--to", "nobody"], ["send", "--to", "a@x.example", "--body", "a", "--body-file", "-"],
            ["send", "--to", "a@x.example", "--signature", "a", "--no-signature"], ["export-secrets"], ["import-secrets"], ["import-secrets", "--to", "x"],
        ];
        var served = Automation.PipeName;
        Automation.PipeName = "mail-labs-check-nobody-" + Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var refused = wrong.Select(Client).ToList();
        check(refused.All(r => r.Code == 2 && r.Err.Contains("Usage: ")) && started == 0 && clock.Elapsed < TimeSpan.FromSeconds(10),
            $"cli: wrong arguments are refused by the program that was started, exit 2 with the usage: the app is neither started nor asked ({refused.Count(r => r.Code == 2 && r.Err.Contains("Usage: "))}/{wrong.Length}, started {started}, {clock.ElapsedMilliseconds} ms)");
        Automation.PipeName = served;
        var asked = Client("list", "--id", m1.ToString());
        check(asked.Code == 0 && asked.Out.Contains("Menu boards") && started == 1, "cli: a right command starts the app when it isn't running, once, and asks it");
        check(Automation.IsCommandLine(["--do"]) && Automation.IsCommandLine(["--version", "x"]) && Automation.IsCommandLine(["--help"])
            && !Automation.IsCommandLine([]) && !Automation.IsCommandLine(["--tray"]) && !Automation.IsCommandLine(["mailto:ana@northfield.example"])
            && Automation.Commands.Keys.All(c => Automation.Help.Contains("\n" + c + " ")) && Automation.Commands.Keys.All(Automation.Usage.Contains),
            "cli: --do, --version and --help are the command line, anything else opens the app; --help and the usage name every command");

        // ---- portable passwords ----
        var (oldSave, oldLoad) = (Secrets.Save, Secrets.Load);
        Secrets.Save = (id, _, pw) => "enc:" + id + ":" + pw;                       // stands for DPAPI or the keyring
        Secrets.Load = (id, secret) => secret.StartsWith("enc:" + id + ":") ? secret[(5 + id.Length)..] : null;
        var src = new Settings();
        src.Accounts.Add(new Account { Id = "P1", Email = "ana@northfield.example", Password = "pä$$ \"w\\ord" });
        src.Accounts.Add(new Account { Id = "P2", Email = "nopass@northfield.example" });
        src.DavAccounts.Add(new DavAccount { Id = "D1", User = "ana", Password = "cal-secret" });
        var portable = Automation.PortableSecrets(src, out int exported);
        var pj = JsonDocument.Parse(portable.ToJsonString()).RootElement;
        check(exported == 2 && pj.GetProperty("schema").GetInt32() == 1 && pj.GetProperty("app").GetString() == "maillabs"
            && pj.GetProperty("accounts")[0] is var pa && pa.GetProperty("id").GetString() == "P1" && pa.GetProperty("email").GetString() == "ana@northfield.example" && pa.GetProperty("password").GetString() == "pä$$ \"w\\ord"
            && pj.GetProperty("accounts").GetArrayLength() == 1 && pj.GetProperty("dav")[0] is var pd && pd.GetProperty("id").GetString() == "D1" && pd.GetProperty("user").GetString() == "ana" && pd.GetProperty("password").GetString() == "cal-secret",
            "secrets: export writes schema, app, and each account's id, address and readable password; accounts without one are left out");
        var dst = new Settings();   // the same accounts on another computer: nothing there can read the old secrets
        dst.Accounts.Add(new Account { Id = "P1", Email = "ana@northfield.example", Secret = "from-another-pc" });
        dst.Accounts.Add(new Account { Id = "P9", Email = "other@northfield.example" });
        dst.DavAccounts.Add(new DavAccount { Id = "D1", User = "ana" });
        var (imported, durable) = Automation.ImportSecrets(dst, portable.ToJsonString());
        check(imported == 2 && durable && dst.Accounts[0].Password == "pä$$ \"w\\ord" && dst.Accounts[0].Secret!.StartsWith("enc:P1:") && dst.DavAccounts[0].Password == "cal-secret" && dst.Accounts[1].Secret is null,
            "secrets: import stores each password the way this computer keeps them, matched by account id");
        bool Damaged(string text) { var keep = dst.Accounts[0].Secret; try { Automation.ImportSecrets(dst, text); return false; } catch (FormatException) { return dst.Accounts[0].Secret == keep; } }
        check(Damaged("{ not json") && Damaged("[]") && Damaged("""{"schema":2,"app":"maillabs","accounts":[],"dav":[]}""") && Damaged("""{"schema":1,"app":"other","accounts":[],"dav":[]}""")
            && Damaged("""{"schema":1,"app":"maillabs","accounts":[{"id":"P1","password":"new"},{"id":"P9"}],"dav":[]}"""), "secrets: a damaged or foreign file is refused whole, nothing changed");
        Secrets.Durable = id => id != "D1";
        check(Automation.ImportSecrets(dst, portable.ToJsonString()) is (2, false), "secrets: a keyring that didn't keep a password is reported, so the file isn't deleted");

        // A backup made on the other system, restored with nothing stripped: settings.json still has that system's
        // password fields, the portable file replaces them for the accounts it names, the others just have no password.
        Settings Restored(string field)
        {
            var r = new Settings();
            r.Accounts.Add(new Account { Id = "P1", Email = "ana@northfield.example", Secret = field });
            r.Accounts.Add(new Account { Id = "P7", Email = "notinfile@northfield.example", Secret = field });
            r.DavAccounts.Add(new DavAccount { Id = "D1", User = "ana", Secret = field });
            return r;
        }
        // On Windows (passwords encrypted for the user), settings from Linux: every field is the word "keyring".
        Secrets.Durable = _ => true;
        Secrets.Save = (_, _, pw) => Convert.ToBase64String(Encoding.UTF8.GetBytes("dpapi:" + pw));
        Secrets.Load = (_, secret) => { try { return Encoding.UTF8.GetString(Convert.FromBase64String(secret)) is var t && t.StartsWith("dpapi:") ? t[6..] : null; } catch (FormatException) { return null; } };
        var onWindows = Restored("keyring");
        bool before = onWindows.Accounts.All(x => x.Password is null) && onWindows.DavAccounts[0].Password is null;
        var win = Automation.ImportSecrets(onWindows, portable.ToJsonString());
        check(before && win is (2, true) && onWindows.Accounts[0].Password == "pä$$ \"w\\ord" && onWindows.Accounts[0].Secret != "keyring" && onWindows.DavAccounts[0].Password == "cal-secret"
            && onWindows.Accounts[1] is { Password: null, Secret: "keyring" }, "secrets: settings from Linux on Windows: the file's passwords replace the keyring marks; an account not in it has no password, nothing fails");
        // On Linux (the keyring), settings from Windows: every field is an encrypted blob nothing here can read.
        var ring = new Dictionary<string, string>();
        Secrets.Save = (id, _, pw) => { ring[id] = pw; return "keyring"; };
        Secrets.Load = (id, secret) => secret == "keyring" ? ring.GetValueOrDefault(id) : null;
        Secrets.Durable = ring.ContainsKey;
        var onLinux = Restored("AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA");
        before = onLinux.Accounts.All(x => x.Password is null) && onLinux.DavAccounts[0].Password is null;
        var lin = Automation.ImportSecrets(onLinux, portable.ToJsonString());
        check(before && lin is (2, true) && onLinux.Accounts[0] is { Secret: "keyring", Password: "pä$$ \"w\\ord" } && onLinux.DavAccounts[0] is { Secret: "keyring", Password: "cal-secret" }
            && onLinux.Accounts[1].Password is null && ring.Count == 2, "secrets: settings from Windows on Linux: the file's passwords go to the keyring; an account not in it has no password, nothing fails");
        (Secrets.Save, Secrets.Load, Secrets.Durable) = (oldSave, oldLoad, _ => true);

        // ---- the card and the shared files ----
        var card = JsonDocument.Parse(Family.Card("0.14.0", Path.Combine(tmp, "MailLabs.exe"), tmp).ToJsonString()).RootElement;
        check(card.GetProperty("schema").GetInt32() == 1 && card.GetProperty("id").GetString() == "maillabs" && card.GetProperty("name").GetString() == "Mail Labs" && card.GetProperty("version").GetString() == "0.14.0"
            && card.GetProperty("exe").GetString() == Path.Combine(tmp, "MailLabs.exe") && card.GetProperty("console").GetString() == Path.Combine(tmp, "mail-labs.exe") && card.GetProperty("data").GetString() == tmp && card.GetProperty("edition").GetString() == "free" && !card.GetProperty("paid").GetBoolean()
            && card.GetProperty("page").GetString() == "https://protagonistlabs.app/maillabs/" && card.GetProperty("updated").GetString()!.EndsWith('Z')
            && card.GetProperty("commands").GetProperty("compose")[0].GetString() == "mailto:{address}" && new[] { "cli", "console" }.All(k => card.GetProperty("commands").GetProperty(k).EnumerateArray().Select(x => x.GetString()).SequenceEqual(["--do", "{command}", "…"])),
            "family: the card has the fields the other apps read: exe is MailLabs.exe, console the mail-labs.exe next to it");
        s.MessageTemplates.Clear();
        s.MessageTemplates.Add(new MessageTemplate { Name = "Offer" });
        var info = JsonDocument.Parse(Family.Info(s).ToJsonString()).RootElement;
        string[] Strs(JsonElement e, string key) => [.. e.GetProperty(key).EnumerateArray().Select(x => x.GetString()!)];
        check(info.GetProperty("accounts")[0] is var ia && ia.GetProperty("id").GetString() == "AU1" && ia.GetProperty("name").GetString() == "Studio" && ia.GetProperty("email").GetString() == "ana@northfield.example"
            && Strs(info, "quickSteps") is ["Bin it"] && Strs(info, "filters") is ["Receipts"] && Strs(info, "savedSearches") is ["Unread invoices"] && Strs(info, "templates") is ["Offer"] && Strs(info, "signatures") is ["Work"]
            && !info.ToString().Contains("ecret") && !info.ToString().Contains("assword") && !info.ToString().Contains("<b>Ana</b>"), "family: the info file has names only: accounts, Quick Steps, filters, saved searches, templates, signatures");

        // ---- new mail, for Cron Labs ----
        var root = Path.Combine(tmp, "ProtagonistLabs");
        Directory.CreateDirectory(Path.Combine(root, "apps"));
        Family.Root = root;
        var feedFile = Path.Combine(root, "data", "maillabs.newmail.json");
        s.Rules.Clear();
        s.SpamFilter = false;
        Msg Arrive(MimeMessage mime, bool feed = true)
        {
            var msg = Store.Message(Put(inbox, mime))!;
            Mailer.Process(acc, msg, mime, feed);
            return msg;
        }
        Mailer.SinceLastCheck(acc.Id);   // start counting from here
        Arrive(Mail("early@bird.example", "Before Cron Labs"));
        check(!File.Exists(feedFile), "family: without Cron Labs' card nothing about mail is written");
        // --do check counts what arrived since the previous check, also mail the open connection (IDLE) had already
        // brought in before the check ran; a second check right after reports none.
        check(Mailer.SinceLastCheck(acc.Id) == 1 && Mailer.SinceLastCheck(acc.Id) == 0,
              "check: new mail since the previous check is counted even when IDLE fetched it first");
        File.WriteAllText(Path.Combine(root, "apps", "cronlabs.json"), """{ "schema": 1, "id": "cronlabs" }""");
        s.Rules.Add(new Rule { Name = "Receipts", Conds = [new Cond { Field = Field.Subject, Op = Op.Contains, Value = "receipt" }], Actions = [new RuleAction { Kind = Act.Flag }] });
        s.Rules.Add(new Rule { Name = "Junk it", Conds = [new Cond { Field = Field.Subject, Op = Op.Contains, Value = "lottery" }], Actions = [new RuleAction { Kind = Act.Delete }] });
        s.Rules.Add(new Rule { Name = "To Projects", Conds = [new Cond { Field = Field.Subject, Op = Op.Contains, Value = "project" }], Actions = [new RuleAction { Kind = Act.Move, Value = "AU1|Projects" }] });
        Store.EnsureFolder("AU1", "Projects", "Projects", "");
        s.Blocked.Add("@blocked.example");
        var lastWeek = WithFile("Sofia Radu <sofia@harborcoffee.example>", "Receipt for the menu boards", "r.pdf", new string('p', 10));
        lastWeek.Date = DateTimeOffset.Now.AddDays(-7);   // what the sender's clock said; the file says when it got here
        var arrived = Arrive(lastWeek);
        Arrive(Mail("promo@lotto.example", "You won the lottery"));        // a filter deletes it: Trash
        Arrive(Mail("anyone@blocked.example", "Blocked sender"));         // blocked
        var thread = Arrive(Mail("chatty@list.example", "Endless thread"));
        Mute.Add(thread);
        var reply = Mail("chatty@list.example", "Re: Endless thread");
        reply.InReplyTo = "none"; reply.References.Add(thread.Thread.Length > 0 ? thread.Thread : "none");
        var mutedOne = Arrive(reply);
        Arrive(Mail("first@pop.example", "Was there before"), feed: false);   // a POP mailbox's first download
        var moved = Arrive(Mail("pm@work.example", "Project plan", new string('w', 500)));
        s.ScreenerOn = true;
        Arrive(Mail("stranger@nowhere.example", "Hello from a stranger"));   // held by the Screener
        s.ScreenerOn = false;
        var feed = JsonDocument.Parse(File.ReadAllText(feedFile)).RootElement;
        var entries = feed.GetProperty("messages").EnumerateArray().ToList();
        var subjects = entries.Select(x => x.GetProperty("subject").GetString()).ToList();
        check(feed.GetProperty("schema").GetInt32() == 1 && subjects.SequenceEqual(["Receipt for the menu boards", "Endless thread", "Project plan"]),
            "family: the new-mail file lists what arrived, newest last; not Trash, blocked, muted, held by the Screener, or a first download: " + string.Join(" | ", subjects));
        var fe = entries[0];
        check(fe.GetProperty("id").GetInt64() == arrived.Id && fe.GetProperty("account").GetString() == "Studio" && fe.GetProperty("accountEmail").GetString() == "ana@northfield.example"
            && fe.GetProperty("folder").GetString() == "Inbox" && fe.GetProperty("from").GetString() == "sofia@harborcoffee.example" && fe.GetProperty("fromName").GetString() == "Sofia Radu"
            && fe.GetProperty("to").GetString() == "me@northfield.example" && fe.GetProperty("preview").GetString() == "see attached" && fe.GetProperty("attachments").GetInt32() == 1
            && Strs(fe, "filters") is ["Receipts"] && fe.GetProperty("time").GetString()!.EndsWith('Z'), "family: an entry has id, time, account, folder, from, to, subject, preview, attachments and the filters that matched");
        check(Math.Abs((DateTimeOffset.Parse(fe.GetProperty("time").GetString()!) - DateTimeOffset.UtcNow).TotalMinutes) < 5, "family: time is when the message arrived on this computer, not its Date header");
        check(entries[2].GetProperty("folder").GetString() == "Projects" && Strs(entries[2], "filters") is ["To Projects"] && entries[2].GetProperty("preview").GetString()!.Length == 200 && entries[2].GetProperty("id").GetInt64() == moved.Id,
            "family: a message a filter moved is listed in its new folder; the preview is 200 characters at most");
        Screener.Approve("stranger@nowhere.example");   // let in now: it is new to the user, and to Cron Labs
        var afterAllow = JsonDocument.Parse(File.ReadAllText(feedFile)).RootElement.GetProperty("messages").EnumerateArray().ToList();
        check(afterAllow.Count == entries.Count + 1 && afterAllow[^1].GetProperty("subject").GetString() == "Hello from a stranger",
              "family: mail the Screener held reaches the new-mail file when its sender is allowed");
        s.Rules.Clear();
        for (int i = 0; i < 205; i++) Arrive(Mail("bulk@news.example", "Bulk " + i));
        var capped = JsonDocument.Parse(File.ReadAllText(feedFile)).RootElement.GetProperty("messages");
        check(capped.GetArrayLength() == 200 && capped[199].GetProperty("subject").GetString() == "Bulk 204" && capped[0].GetProperty("subject").GetString() == "Bulk 5"
            && !File.Exists(feedFile + ".tmp") && File.ReadAllBytes(feedFile)[0] == '{', "family: the last 200 are kept; written whole, UTF-8 without a BOM");
        File.WriteAllText(feedFile, "damaged {");
        Arrive(Mail("after@damage.example", "After damage"));
        check(JsonDocument.Parse(File.ReadAllText(feedFile)).RootElement.GetProperty("messages").GetArrayLength() == 1, "family: a damaged new-mail file is started again, not an error");

        // ---- starting a Cron Labs job ----
        check((int)Act.Move == 0 && (int)Act.Copy == 1 && (int)Act.MarkRead == 2 && (int)Act.Flag == 3 && (int)Act.Tag == 4 && (int)Act.Delete == 5 && (int)Act.Spam == 6 && (int)Act.NotSpam == 7
            && (int)Act.Stop == 8 && (int)Act.CronJob == 9, "family: the new action is the last value; the stored ones keep their numbers");
        var opts = new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        check(JsonSerializer.Deserialize<RuleAction>("""{"Kind":"Stop","Value":""}""", opts)!.Kind == Act.Stop && JsonSerializer.Deserialize<RuleAction>("""{"Kind":8}""", opts)!.Kind == Act.Stop
            && JsonSerializer.Serialize(new RuleAction { Kind = Act.CronJob, Value = "j1" }, opts).Contains("\"CronJob\""), "family: actions in settings.json read as before, by name or number");
        check(Family.CronCli is null && !Family.OfferJobs(new Settings()), "family: a card without cli: the action isn't offered");
        var cli = Path.Combine(root, "cronlabs.exe");
        File.WriteAllText(cli, "");
        void CardWith(string path) => File.WriteAllText(Path.Combine(root, "apps", "cronlabs.json"), JsonSerializer.Serialize(new { schema = 1, id = "cronlabs", cli = path }));
        CardWith(Path.Combine(root, "gone.exe"));
        bool missing = Family.CronCli is null;
        CardWith(Path.ChangeExtension(cli, ".cmd"));
        File.WriteAllText(Path.ChangeExtension(cli, ".cmd"), "");
        bool script = Family.CronCli is null;
        CardWith(cli);
        check(missing && script && Family.CronCli == cli && Family.OfferJobs(new Settings()), "family: the action is offered when the card's cli is a program that exists; a script is not taken");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "data", "cronlabs.jobs.json"), """{ "schema": 1, "jobs": [ { "id": "j-2", "name": "Upload", "enabled": true }, { "id": "j-1", "name": "Archive PDFs", "enabled": false }, { "name": "no id" }, 7 ] }""");
        check(Family.CronJobs() is [("j-1", "Archive PDFs"), ("j-2", "Upload")] && Family.JobName("J-2") == "Upload" && Family.JobName("typed by hand") == "typed by hand", "family: Cron Labs' jobs are listed by name and kept by id");
        File.WriteAllText(Path.Combine(root, "data", "cronlabs.jobs.json"), "nonsense");
        check(Family.CronJobs().Count == 0, "family: an unreadable job list is an empty one");
        var nasty = Mail("\"Eve \\\"x\\\" & co\" <eve@evil.example>", "a \"quoted\" & piped | subject\nsecond line", "pre\0view " + new string('z', 400), "me@northfield.example, Bob <bob@x.example>");
        var nm = Store.Message(Put(inbox, WithAttachment(nasty)))!;
        var jobArgs = Family.JobArguments("j-\02", acc, nm);
        string Arg(string name) => jobArgs.Single(x => x.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
        check(jobArgs[0] == "run" && jobArgs[1] == "j-2" && jobArgs.Count == 12 && !jobArgs.Contains("--wait") && jobArgs.All(x => !x.Contains('\0'))
            && Arg("MailId") == nm.Id.ToString() && Arg("MailFrom") == "eve@evil.example" && Arg("MailFromName") == "Eve \"x\" & co" && Arg("MailTo") == "me@northfield.example, bob@x.example"
            && Arg("MailSubject") == nm.Subject && Arg("MailAccount") == "Studio" && Arg("MailFolder") == "Inbox" && Arg("MailDate").EndsWith('Z') && Arg("MailAttachments") == "1" && Arg("MailPreview").Length <= 200,
            "family: the job gets run, its id and one Name=value argument per field, as written by the sender, without NUL, the preview cut at 200");
        var shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
        string[] failing = OperatingSystem.IsWindows() ? ["/c", "echo Cron Labs is not installed for this account. 1>&2 & exit 1"] : ["-c", "echo Cron Labs is not installed for this account. >&2; exit 1"];
        var why = Family.RunCli(shell, failing).GetAwaiter().GetResult();
        var three = Family.RunCli(shell, OperatingSystem.IsWindows() ? ["/c", "echo cannot read its token & exit 3"] : ["-c", "echo cannot read its token; exit 3"]).GetAwaiter().GetResult();
        check(three is not null && three.Contains("cannot read its token") && three.Contains("exit code 3"), "family: any exit code but 0 is a failure, with what was said on stdout too");
        check(why is not null && why.Contains("Cron Labs is not installed for this account.") && why.Contains("exit code 1")
            && Family.RunCli(shell, OperatingSystem.IsWindows() ? ["/c", "echo Started."] : ["-c", "echo Started."]).GetAwaiter().GetResult() is null
            && Family.RunCli(Path.Combine(root, "gone.exe"), []).GetAwaiter().GetResult() is { Length: > 0 }, "family: what the command line answers with a non-zero exit is kept, with its exit code; 0 is quiet; a missing program is said");
        string? said = null;
        void Hear(string id, string text, bool error, double? bar) { if (error && id == "AU1") said = text; }
        Mailer.Status += Hear;
        File.Delete(cli);   // Cron Labs uninstalled since the filter was made
        Mailer.Apply(acc, [nm], [new RuleAction { Kind = Act.CronJob, Value = "j-2" }, new RuleAction { Kind = Act.Flag }]);
        Mailer.Status -= Hear;
        check(said is not null && said.Contains("j-2") && File.ReadAllText(Automation.LogFile).Contains("Cron Labs job \"j-2\"") && Store.Message(nm.Id)!.Flagged, "family: a job that can't be started is logged and shown under the account; the other actions still run");

        Family.Root = null;
        s.Blocked.Clear();
        try { Directory.Delete(tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static MimeMessage WithAttachment(MimeMessage m)
    {
        var b = new BodyBuilder { TextBody = m.TextBody };
        b.Attachments.Add("a.txt", "x"u8.ToArray(), ContentType.Parse("text/plain"));
        m.Body = b.ToMessageBody();
        return m;
    }
}
