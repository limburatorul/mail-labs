using MailKit.Net.Imap;
using MailLabs;
using MimeKit;

/// <summary>
/// Checks that a draft saved while its IMAP server can't be reached is on disk at once and goes up once when the
/// account connects (Mailer.SaveCopy, Mailer.UploadPending, StoreUploads.cs). No server: the upload is a function here.
/// </summary>
static class DraftsCheck
{
    static MimeMessage Draft(string id, string text)
    {
        var m = new MimeMessage { Subject = "Plan", MessageId = id, Body = new TextPart("plain") { Text = text } };
        m.From.Add(MailboxAddress.Parse("me@example.com"));
        m.To.Add(MailboxAddress.Parse("ana@example.com"));
        return m;
    }

    public static void Run(Action<bool, string> check, string db)
    {
        // An IMAP account that is never started: nothing here opens a connection.
        var acc = new Account { Id = "D1", Kind = "imap", Email = "me@example.com" };
        long drafts = Store.EnsureFolder("D1", "Drafts", "Drafts", "drafts"), sent = Store.EnsureFolder("D1", "Sent", "Sent", "sent");
        List<Msg> In(long folder) => Store.List([folder], "", Store.Quick.None);
        string Text(Msg m) => (Html.Parse(Store.Body(m.Id)!).TextBody ?? "").Trim();
        int appended = 0, removed = 0;
        Task<long> Append(Store.FolderRow f, MimeMessage m, MF flags) { appended++; return Task.FromResult(77L + appended); }
        Task Remove(Store.FolderRow f, long uid) { removed++; return Task.CompletedTask; }
        (List<string> Paths, string Problem) Connect(bool again = true, Func<Store.FolderRow, MimeMessage, MF, Task<long>>? append = null, Func<string, bool>? onServer = null) =>
            Mailer.UploadPending(acc, again, onServer ?? (_ => true), append ?? Append, Remove).GetAwaiter().GetResult();

        var waiting = Mailer.SaveCopy(acc, Draft("d1@x", "first words"), "drafts", MF.Seen | MF.Draft)!;
        var saved = In(drafts);
        check(saved.Count == 1 && saved[0].Uid < 0 && Text(saved[0]) == "first words" && saved[0].Flags.HasFlag(MF.Draft), "drafts: saved offline, it is in Drafts with its text");
        check(Store.Uploads("D1").Count == 1 && Store.IsPending(saved[0].Id) && !waiting.IsCompleted, "drafts: and waits to be uploaded");

        // Saved again, as the compose window does: the older copy goes, the new one comes.
        Mailer.Delete(saved, permanent: true);
        waiting = Mailer.SaveCopy(acc, Draft("d1@x", "second words"), "drafts", MF.Seen | MF.Draft)!;
        saved = In(drafts);
        check(saved.Count == 1 && Text(saved[0]) == "second words" && Store.Uploads("D1").Single().Msg == saved[0].Id, "drafts: saving again replaces it, one draft and one upload");

        Store.Close();
        Store.Init(db);   // the app was closed and started again
        saved = In(drafts);
        check(saved.Count == 1 && Text(saved[0]) == "second words" && Store.Uploads("D1").Single().Msg == saved[0].Id, "drafts: after a restart the draft and its upload are still there");

        var (paths, problem) = Connect();
        var up = Store.Message(saved[0].Id);
        check(appended == 1 && paths is ["Drafts"] && problem == "" && Store.Uploads("D1").Count == 0 && up is { Uid: 78 } && up.Folder == drafts, "drafts: connecting uploads it once and it takes the server's uid");
        check(waiting.IsCompleted && waiting.Result is null, "drafts: whoever saved it hears that the server has it");
        Connect();
        check(appended == 1 && In(drafts).Count == 1, "drafts: a second connection uploads nothing again");
        Store.DeleteMessages([saved[0].Id]);

        // Deleted, or sent (the compose window deletes the draft then), before the server had it.
        Mailer.SaveCopy(acc, Draft("d2@x", "never mind"), "drafts", MF.Seen | MF.Draft);
        Mailer.Delete(In(drafts), permanent: true);
        Connect();
        check(appended == 1 && Store.Uploads("D1").Count == 0 && In(drafts).Count == 0, "drafts: deleting or sending it cancels the upload");

        // Deleted while it was going up: the copy the server just got is taken back.
        Mailer.SaveCopy(acc, Draft("d3@x", "too late"), "drafts", MF.Seen | MF.Draft);
        Connect(append: (f, m, fl) => { Mailer.Delete(In(drafts), permanent: true); return Task.FromResult(90L); });
        check(removed == 1 && In(drafts).Count == 0 && Store.Uploads("D1").Count == 0, "drafts: deleted during the upload, the server's copy is removed");

        // The server refuses it.
        waiting = Mailer.SaveCopy(acc, Draft("d4@x", "keep me"), "drafts", MF.Seen | MF.Draft)!;
        (paths, problem) = Connect(append: (_, _, _) => throw new ImapCommandException(ImapCommandResponse.No, "Quota exceeded"));
        saved = In(drafts);
        check(saved.Count == 1 && Text(saved[0]) == "keep me" && Store.Uploads("D1").Single().Error.Length > 0 && paths.Count == 0, "drafts: a refused upload keeps the draft here");
        check(problem.Contains("Plan") && waiting.IsCompleted && waiting.Result is { Length: > 0 }, "drafts: and says so");
        Connect(again: false);
        check(appended == 1, "drafts: a refused upload isn't tried again at once");
        Store.ClearFolder(drafts);   // the server's folder starts over (new uids)
        check(In(drafts).Count == 1 && Store.Body(saved[0].Id) is not null, "drafts: what the server doesn't have survives the folder being read anew");
        Connect();
        check(appended == 2 && Store.Uploads("D1").Count == 0 && Store.Message(saved[0].Id)!.Uid > 0, "drafts: it goes up at the next full check, when the server takes it");
        Store.DeleteMessages([saved[0].Id]);

        // The copy of a sent message waits the same way.
        Mailer.SaveCopy(acc, Draft("s1@x", "sent text"), "sent", MF.Seen);
        check(In(sent).Count == 1 && Store.Uploads("D1").Count == 1, "drafts: a sent copy is kept and waits for the server too");
        Connect();
        check(appended == 3 && Store.Uploads("D1").Count == 0, "drafts: and goes up once");

        // An account that never listed its folders: the draft gets a place, and follows to the server's Drafts.
        var fresh = new Account { Id = "D2", Kind = "imap", Email = "new@example.com" };
        Mailer.SaveCopy(fresh, Draft("d5@x", "early"), "drafts", MF.Seen | MF.Draft);
        var local = Store.FolderByRole("D2", "drafts");
        check(local is not null && In(local!.Id).Count == 1, "drafts: saved before the account ever connected, it is kept");
        long real = Store.EnsureFolder("D2", "INBOX.Drafts", "Drafts", "drafts");
        Mailer.UploadPending(fresh, true, p => p == "INBOX.Drafts", Append, Remove).GetAwaiter().GetResult();
        check(appended == 4 && In(real).Count == 1 && In(local!.Id).Count == 0 && !Store.HasPending(local.Id), "drafts: and goes to the server's Drafts folder");
        Mailer.SaveCopy(fresh, Draft("d6@x", "nowhere"), "drafts", MF.Seen | MF.Draft);
        var (_, none) = Mailer.UploadPending(fresh, true, _ => false, Append, Remove).GetAwaiter().GetResult();
        check(appended == 4 && none.Length > 0 && Store.Uploads("D2").Count == 1, "drafts: no such folder on the server, it stays here");
    }
}
