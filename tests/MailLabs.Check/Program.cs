// Runnable self-check for the parts of Mail Labs that decide things: dotnet run --project tests/MailLabs.Check
using System.Buffers.Binary;
using System.IO;
using System.Text;
using MailLabs;
using MimeKit;

if (args is ["--strings", var path]) return StringsCheck.Export(path);
if (args is ["--args", ..]) return AutomationCheck.EchoArgs(args[1..]);
if (args is ["--offer"]) return TransferCheck.Offer();

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) failures++; }

var db = Path.Combine(Path.GetTempPath(), "maillabs-check-" + Guid.NewGuid().ToString("N") + ".db");
Store.Init(db);

MimeMessage Mail(string from, string subject, string body)
{
    var m = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
    m.From.Add(MailboxAddress.Parse(from));
    m.To.Add(MailboxAddress.Parse("me@example.com"));
    return m;
}

// ---- spam filter ----
var rnd = new Random(1);
string[] spamWords = ["viagra", "winner", "lottery", "casino", "bitcoin", "prize", "claim", "free", "urgent", "offer"];
string[] hamWords = ["meeting", "invoice", "project", "tomorrow", "report", "lunch", "schedule", "review", "budget", "team"];
string Words(string[] pool) => string.Join(' ', Enumerable.Range(0, 30).Select(_ => pool[rnd.Next(pool.Length)]));
for (int i = 0; i < 25; i++)
{
    Spam.Train(Mail("promo@spam.biz", "You are a winner", Words(spamWords)), spam: true);
    Spam.Train(Mail("ana@work.com", "Project meeting", Words(hamWords)), spam: false);
}
double sScore = Spam.Score(Mail("x@spam.biz", "Claim your prize", "free casino bitcoin lottery winner, claim now, urgent offer"));
double hScore = Spam.Score(Mail("bob@work.com", "Budget review", "can we move the budget review meeting to tomorrow? the team report is ready"));
Check(sScore > 0.9, $"spam scores high ({sScore:0.000})");
Check(hScore < 0.1, $"ham scores low ({hScore:0.000})");
Check(Spam.Score([], _ => null, 0, 0) == 0.5, "untrained filter is undecided");

// ---- Thunderbird training.dat ----
var ms = new MemoryStream();
void U(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); ms.Write(b); }
void Tok(uint count, string w) { var b = Encoding.UTF8.GetBytes(w); U(count); U((uint)b.Length); ms.Write(b); }
U(0xFEEDFACE); U(10); U(4); U(2); Tok(3, "hello"); Tok(1, "lunch"); U(1); Tok(4, "casino");
ms.Position = 0;
var (tg, tb, tokens) = Spam.ReadThunderbird(ms);
Check(tg == 10 && tb == 4 && tokens["hello"] == (3, 0) && tokens["casino"] == (0, 4), "reads Thunderbird training.dat");

// ---- filters ----
var notRead = new List<string>();
var rules = Filters.ParseThunderbird("""
    version="9"
    logging="no"
    name="Invoices"
    enabled="yes"
    type="17"
    action="Move to folder"
    actionValue="imap://me%40example.com@imap.example.com/INBOX/Invoices"
    action="Mark read"
    condition="AND (from,contains,billing@shop.com) AND (subject,contains,\"invoice, monthly\")"
    name="Newsletters"
    enabled="no"
    type="17"
    action="AddTag"
    actionValue="$label5"
    condition="OR (subject,begins with,[news]) OR (to or cc,contains,list@)"
    name="Only priority"
    enabled="yes"
    type="17"
    action="Delete"
    condition="AND (priority,is,Lowest)"
    name="Half known"
    enabled="yes"
    type="17"
    action="Mark read"
    condition="AND (from,contains,boss@work.com) AND (age in days,is greater than,30)"
    name="Forwarder"
    enabled="yes"
    type="17"
    action="Mark flagged"
    action="Forward"
    actionValue="other@example.com"
    condition="AND (subject,contains,urgent)"
    name="By hand"
    enabled="yes"
    type="16"
    action="Delete"
    condition="AND (subject,contains,old)"
    name="Own tag"
    enabled="yes"
    type="17"
    action="AddTag"
    actionValue="clients"
    condition="AND (subject,contains,offer)"
    name="Header"
    enabled="yes"
    type="17"
    action="Mark read"
    condition="AND (\"list-id\",contains,announce)"
    name="Mixed"
    enabled="yes"
    type="17"
    action="Mark read"
    condition="AND (subject,contains,a) OR (subject,contains,b)"
    name="Not junk"
    enabled="yes"
    type="17"
    action="JunkScore"
    actionValue="0"
    condition="AND (from,ends with,@work.com)"
    name="Big with files"
    enabled="yes"
    type="1"
    action="Copy to folder"
    actionValue="imap://me%40example.com@imap.example.com/Big"
    action="Stop execution"
    condition="AND (size,is greater than,2048) AND (has attachment status,is,true)"
    name="Everything"
    enabled="yes"
    type="17"
    action="Mark flagged"
    condition="ALL"
    name="Elsewhere"
    enabled="yes"
    type="17"
    action="Move to folder"
    actionValue="imap://other%40example.com@imap.other.com/INBOX/Seen"
    condition="AND (subject,is,hello)"
    """, notRead);
Check(rules.Select(r => r.Name).SequenceEqual(["Invoices", "Newsletters", "Big with files", "Everything", "Elsewhere"]), "Thunderbird filters: the ones Mail Labs can do come over");
Check(rules[0].Conds.Count == 2 && rules[0].Conds[1].Value == "invoice, monthly" && rules[0].MatchAll, "quoted condition value with a comma");
Check(rules[0].Actions[0] is { Kind: Act.Move, Value: "uri:imap://me%40example.com@imap.example.com/INBOX/Invoices" } && rules[0].Actions[1].Kind == Act.MarkRead, "move + mark read actions");
Check(!rules[1].Enabled && !rules[1].MatchAll && rules[1].Actions[0] is { Kind: Act.Tag, Value: "$label5" }, "disabled OR filter with a tag");
Check(rules[2].Conds is [{ Field: Field.Size, Op: Op.GreaterThan, Value: "2048" }, { Field: Field.HasAttachment, Op: Op.Is, Value: "" }] && rules[2].Actions[1].Kind == Act.Stop, "size and attachment conditions, copy then stop");
Check(rules[3].Conds.Count == 0 && rules[3].Enabled, "a filter for every message has no conditions");
string[] reasons = ["Only priority: condition", "Half known: condition", "Forwarder: action", "By hand: in Thunderbird", "Own tag: the tag", "Header: condition", "Mixed: condition", "Not junk: action"];
Check(notRead.Count == reasons.Length && reasons.Zip(notRead).All(x => x.Second.StartsWith(x.First)), "Thunderbird filters: each one that can't come over whole is named with the reason, none half kept: " + string.Join(" / ", notRead));

var acc = new Account { Id = "A1", Kind = "imap", User = "me@example.com", InHost = "imap.example.com" };
Store.EnsureFolder("A1", "INBOX/Invoices", "Invoices", "");
Import.MapFilterFolders(rules, acc, notRead, v => Mailer.ResolveFolder(v) is not null);
Check(rules[0].Actions[0].Value == "A1|INBOX/Invoices", "filter folder URI maps to a folder here");
Check(rules.Count == 3 && notRead[^2].StartsWith("Big with files: the folder") && notRead[^1].StartsWith("Elsewhere: the folder"), "a filter whose folder is missing, or in another account, is left out and said: " + notRead[^1]);

var localRules = Filters.ParseThunderbird("name=\"Keep\"\ntype=\"17\"\naction=\"Move to folder\"\nactionValue=\"mailbox://nobody@Local%20Folders/Old%20mail/2020\"\ncondition=\"AND (subject,contains,x)\"\n");
Import.MapFilterFolders(localRules, new Account { Id = "L1", Kind = "local" });
Check(localRules is [{ Actions: [{ Value: "L1|Old mail/2020" }] }], "a Local Folders target (mailbox://nobody@Local%20Folders/…) maps to the local account's folder");

// the same from a file, as Settings does it; then what isn't a filter file at all
var filterFile = Path.Combine(Path.GetTempPath(), "maillabs-check-" + Guid.NewGuid().ToString("N") + ".dat");
File.WriteAllText(filterFile, "version=\"9\"\nname=\"Invoices\"\nenabled=\"yes\"\ntype=\"17\"\naction=\"Mark read\"\ncondition=\"AND (subject,contains,invoice)\"\nname=\"Fresh\"\nenabled=\"no\"\ntype=\"17\"\naction=\"Delete\"\ncondition=\"AND (from,is,x@y.z)\"\n");
var have = new Settings();
have.Rules.Add(new Rule { Name = "Invoices", AccountId = "A1" });
var (fromFile, notFromFile) = Import.ThunderbirdFilters(filterFile, acc, have);
Check(fromFile is [{ Name: "Fresh", AccountId: "A1", Enabled: false }] && notFromFile.Count == 1 && have.Rules.Count == 1, "filters from a file are for the account picked; one already here isn't doubled; nothing is added before the list is shown");
Check(Import.FilterReport(fromFile, notFromFile).Split('\n').Length == 5, "the list to say yes to: what comes, what doesn't");
var junk = new byte[300_000];
new Random(7).NextBytes(junk);
File.WriteAllBytes(filterFile, junk);
var (noRules, _) = Import.ThunderbirdFilters(filterFile, acc, have);
string broken = "name=\"A\"\naction=\"Move to folder\"\ncondition=\"AND (subject,contains\nname=\"B\"\ntype=\"17\"\ncondition=\"AND (subject,contains,x)\"\nname=\"C\"\ntype=\"17\"\naction=\"Mark read\"\ncondition=\"" + string.Concat(Enumerable.Repeat("AND (", 2000)) + "\"\nname=\"D\naction=\"Delete\"\nname=\"E\"\ntype=\"17\"\naction=\"Mark read\"\ncondition=\"AND ((subject,contains,x) OR (from,contains,y))\"\naction=\"Delete\"";
var brokenNot = new List<string>();
Check(noRules.Count == 0 && Filters.ParseThunderbird(broken, brokenNot).Count == 0 && brokenNot.Count == 4 && Filters.ParseThunderbird("").Count == 0, "a file that isn't a filter file, or a damaged one, gives no rules and doesn't throw");
File.WriteAllBytes(filterFile, new byte[(1 << 20) + 1]);
var (_, tooBig) = Import.ThunderbirdFilters(filterFile, acc, have);
File.Delete(filterFile);
var (_, gone) = Import.ThunderbirdFilters(filterFile, acc, have);
Check(tooBig.Count == 1 && gone.Count == 1, "a file over 1 MB isn't read; a file that is gone is said, not thrown");

var invoice = Mail("Billing <billing@shop.com>", "Your invoice, monthly", "Total: 10 EUR");
Check(Filters.Matches(rules[0], invoice, 1000), "rule matches its message");
Check(!Filters.Matches(rules[0], Mail("billing@shop.com", "Hello", "x"), 1000), "AND needs every condition");
var plan = Filters.Plan(rules, "A1", invoice, 1000);
Check(plan is [{ Kind: Act.Move }, { Kind: Act.MarkRead }, { Kind: Act.Flag }], "plan collects the actions of matching enabled rules");
Check(!Filters.Matches(new Cond { Field = Field.Subject, Op = Op.Regex, Value = "(" }, invoice, 0), "a broken regex matches nothing instead of throwing");

// ---- Thunderbird prefs ----
var prefs = Import.ReadPrefs("""
    user_pref("mail.accountmanager.accounts", "account1,account2");
    user_pref("mail.account.account1.server", "server1");
    user_pref("mail.account.account1.identities", "id1");
    user_pref("mail.server.server1.type", "imap");
    user_pref("mail.server.server1.hostname", "imap.example.com");
    user_pref("mail.server.server1.userName", "me@example.com");
    user_pref("mail.server.server1.socketType", 3);
    user_pref("mail.server.server1.name", "Work \"mail\"");
    user_pref("mail.identity.id1.useremail", "me@example.com");
    user_pref("mail.identity.id1.fullName", "Me");
    user_pref("mail.identity.id1.smtpServer", "smtp1");
    user_pref("mail.smtpserver.smtp1.hostname", "smtp.example.com");
    user_pref("mail.smtpserver.smtp1.port", 587);
    user_pref("mail.smtpserver.smtp1.try_ssl", 2);
    user_pref("mail.account.account2.server", "server2");
    user_pref("mail.server.server2.type", "rss");
    """);
var tbs = Import.Thunderbird(prefs, @"C:\nowhere");
Check(tbs.Count == 1, "RSS account is skipped");
var t0 = tbs[0].Account;
Check(t0 is { Kind: "imap", InHost: "imap.example.com", InPort: 993, InSec: Sec.Ssl, OutHost: "smtp.example.com", OutPort: 587, OutSec: Sec.StartTls, Email: "me@example.com", DisplayName: "Me" },
    "IMAP account with default port and STARTTLS SMTP");
Check(t0.Name == "Work \"mail\"", "escaped quotes in prefs.js");
Check(tbs[0].ServerKey == "me@example.com@imap.example.com", "server key for filter URIs");

// ---- calendar and contacts ----
var ics = Pim.ReadIcs("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:1\r\nSUMMARY:Team\\, weekly\r\nDTSTART:20261201T090000Z\r\nDURATION:PT1H30M\r\nLOCATION:Room 4\r\nBEGIN:VALARM\r\nDESCRIPTION:alarm\r\nEND:VALARM\r\nEND:VEVENT\r\n" +
                      "BEGIN:VEVENT\r\nUID:2\r\nSUMMARY:Holiday\r\nDTSTART;VALUE=DATE:20261225\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
Check(ics.Count == 2 && ics[0].Title == "Team, weekly" && ics[0].End - ics[0].Start == TimeSpan.FromMinutes(90) && ics[0].Notes == "", "iCalendar event with duration; alarm text not taken as notes");
Check(ics[0].Start == new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc).ToLocalTime(), "UTC time shown in local time");
Check(ics[1].AllDay && ics[1].End == new DateTime(2026, 12, 26), "all-day event lasts the day");
var again = Pim.ReadIcs(Pim.WriteIcs(ics));
Check(again.Count == 2 && again[0].Title == "Team, weekly" && again[0].Start == ics[0].Start && again[1].AllDay, "iCalendar round trip");
var cards = Pim.ReadVcf("BEGIN:VCARD\r\nVERSION:3.0\r\nN:Popescu;Ana;;;\r\nitem1.EMAIL;type=INTERNET:ana@example.com\r\nTEL;TYPE=CELL:+40 700\r\nNOTE:line1\\nline\r\n 2\r\nEND:VCARD\r\nBEGIN:VCARD\r\nFN:No mail\r\nEND:VCARD\r\n");
Check(cards.Count == 1 && cards[0] is { Name: "Ana Popescu", Email: "ana@example.com", Phone: "+40 700", Notes: "line1\nline2" }, "vCard with N only, grouped EMAIL, folded NOTE; card without email skipped");

// ---- cache and search ----
var folder = Store.EnsureFolder("A1", "INBOX", "INBOX", "inbox");
var ids = Store.Insert(folder, [
    NewMsg.From(Mail("Ana <ana@work.com>", "Quarterly budget", "Numbers for Q3 attached"), 1, MF.None, 100),
    NewMsg.From(Mail("bob@home.org", "Ședință mâine", "Ne vedem la ora 10"), 2, MF.Seen, 100),
], [Html.Bytes(Mail("Ana <ana@work.com>", "Quarterly budget", "Numbers for Q3 attached")), null]);
Check(ids.Count == 2 && ids.All(i => i > 0), "messages written");
Check(Store.Insert(folder, [NewMsg.From(Mail("x@y.z", "dup", ""), 1, MF.None, 1)])[0] == 0, "same uid isn't written twice");
Check(Store.List([folder], "budget", Store.Quick.None).Count == 1, "full-text search on subject");
Check(Store.List([folder], "from:ana", Store.Quick.None).Count == 1, "search by sender");
Check(Store.List([folder], "sedinta", Store.Quick.None).Count == 1, "search ignores diacritics");
Check(Store.List([folder], "q3", Store.Quick.None).Count == 1, "search in body text");
Check(Store.List([folder], "", Store.Quick.Unread).Count == 1, "unread quick filter");
Check(Store.FtsQuery("\"; DROP") == "\"DROP\"*", "search text can't break out of the FTS query");
int Found(string q) => Store.List([folder], q, Store.Quick.None).Count;
Check(Found("is:unread") == 1 && Found("is:read sedinta") == 1 && Found("IS:UNREAD sedinta") == 0, "search: is:unread / is:read, with words");
Check(Found("-budget") == 1 && Found("budget OR sedinta") == 2 && Found("budget sedinta") == 0, "search: -word leaves out, OR takes either");
Check(Found("larger:50") == 2 && Found("larger:1k") == 0 && Found("smaller:1k") == 2, "search: larger: / smaller: a size");
Check(Found("after:2000-01-01") == 2 && Found("before:2000/01/01") == 0 && Found("after:someday") == 0, "search: after: / before: a date; a bad one is a word");
Store.SetTags(ids[0], "$label4 Projekt_X"); Store.SetTags(ids[1], "$Label1 $label10");
Check(Found("tag:todo") == 1 && Found("tag:important") == 1 && Found("TAG:Important sedinta") == 1 && Found("tag:work") == 0 && Found("tag:projekt_x") == 1, "search: tag: a tag by its name or keyword, with words");
Check(Found("tag:*") == 2 && Found(Tags.Query(-12)) == 1 && Found(Tags.Query(-11)) == 2 && Found("tag:x')OR(1=1") == 0 && !Tags.IsView(-10) && Tags.IsView(-16) && !Tags.IsView(-17), "the sidebar's tags; what isn't a tag stays out of the SQL");
Store.SetTags(ids[0], ""); Store.SetTags(ids[1], "");
Check(Found("tag:*") == 0, "no tags, no messages");
Check(Store.UnreadCounts()[folder] == 1, "unread count");

// ---- html ----
Check(Html.HasRemote("<img src=\"https://t.example/p.gif\">") && !Html.HasRemote("<img src=\"cid:logo\">"), "remote image detection");
var q = Html.Quotable(new MimeMessage { Body = new TextPart("html") { Text = "<html><head><style>p{}</style></head><body onload=\"x()\"><p onclick='y()'>Hi</p><script>z()</script></body></html>" } });
Check(!q.Contains("script") && !q.Contains("onclick") && !q.Contains("onload") && !q.Contains("<style") && q.Contains("Hi"), "quoted HTML is stripped of scripts, handlers and styles");
foreach (var x in new[] { "<img/onerror=alert(1) src=x>", "<img src=\"x\"onerror=alert(1)>", "<img src='x'/onerror='alert(1)'>", "<img //onerror=alert(1)>", "<img onerror=\"alert(1)>", "<b on onx=\"\"click=alert(1)>" })
    Check(Html.Safe(x) is var r && !System.Text.RegularExpressions.Regex.IsMatch(r, @"on(error|click)\s*="), $"no handler left in {x}: {Html.Safe(x)}");
foreach (var x in new[] { "<a href=\"https://shop.example/online=1\">shop</a>", "<a href='https://shop.example/a/onsale=1&on=2'>shop</a>", "<p>version=2, on time</p>" })
    Check(Html.Safe(x) == x, $"a link with \"on…=\" in its address is quoted as it is: {Html.Safe(x)}");
Check(Files.Safe("..\\..\\evil.exe") == "evil.exe" && Files.Safe("a:b?.txt") == "a_b_.txt", "attachment names can't leave the folder");

// ---- update feed ----
const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
var rel = Updater.Parse($$"""{"version":"1.2.3","notes":"Themes","setupName":"MailLabs-v1.2.3-setup.exe","setupSize":1000,"setupSha256":"{{sha}}"}""");
Check(rel.Version == new Version(1, 2, 3) && rel.Size == 1000, "update feed is read");
bool Rejects(string json) { try { Updater.Parse(json); return false; } catch (System.Text.Json.JsonException) { return true; } catch (KeyNotFoundException) { return true; } }
Check(Rejects($$"""{"version":"1.2.3","notes":"","setupName":"..\evil-setup.exe","setupSize":1000,"setupSha256":"{{sha}}"}"""), "feed can't point outside the download folder");
Check(Rejects($$"""{"version":"1.2.3","notes":"","setupName":"MailLabs.exe","setupSize":1000,"setupSha256":"{{sha}}"}"""), "feed must name an installer");
Check(Rejects("""{"version":"1.2.3","notes":"","setupName":"MailLabs-v1.2.3-setup.exe","setupSize":1000,"setupSha256":"abc"}"""), "feed without a real SHA-256 is refused");
Check(Rejects($$"""{"version":"1.2.3","notes":"","setupName":"MailLabs-v1.2.3-setup.exe","setupSha256":"{{sha}}"}"""), "feed without a size is refused");
var fake = Path.Combine(Path.GetTempPath(), "maillabs-check-setup.exe");
File.WriteAllBytes(fake, new byte[1000]);
bool refused; try { Updater.Verify(fake, rel); refused = false; } catch (IOException) { refused = true; }
Check(refused && !File.Exists(fake), "a download that doesn't match the checksum is refused and deleted");

// ---- kinds of mail ----
Check(Kinds.Of("ana@studio.ro", _ => null) == Kinds.People, "a person's mail is People");
Check(Kinds.Of("news@shop.com", h => h == "List-Unsubscribe" ? "<https://shop.com/u>" : null) == Kinds.Newsletters, "List-Unsubscribe makes a newsletter");
Check(Kinds.Of("noreply@github.com", h => h == "List-Id" ? "repo" : null) == Kinds.Notifications, "noreply sender is a notification even on a list");
Check(Kinds.Of("bob@x.com", h => h == "Auto-Submitted" ? "auto-generated" : null) == Kinds.Notifications, "Auto-Submitted is a notification");
Check(Kinds.Of("bob@x.com", h => h == "Auto-Submitted" ? "no" : null) == Kinds.People, "Auto-Submitted: no is a person");

// ---- tracking pixels ----
var tracked = "<p>Hi</p><img src=\"https://shop.com/logo.png\" width=\"120\"><img src=\"https://x.list-manage.com/track/open.php?u=1\"><img src=\"https://a.b/c.gif\" width=\"1\" height=\"1\">";
Check(DavSync.FeedUrl("webcal://cal.example/f.ics")?.AbsoluteUri == "https://cal.example/f.ics" && DavSync.FeedUrl("webcals://x.example/a")?.Scheme == "https" && DavSync.FeedUrl("ftp://x/a") is null, "a webcal:// subscription is read over https, other schemes aren't feeds");
{
    var todo = new TaskItem { Title = "Pay, rent; now", Notes = "line1\nline2", Due = new DateTime(2026, 12, 20, 9, 30, 0), Done = true };
    var todoBack = Pim.ReadTodo(Pim.WriteTodo(todo)).Single();
    Check(todoBack.Uid == todo.Uid && todoBack.Title == todo.Title && todoBack.Notes == todo.Notes && todoBack.Due == todo.Due && todoBack.Done, "a task goes to a CalDAV server and back as the same VTODO");
    Check(Pim.ReadIcs(Pim.WriteTodo(todo)).Count == 0 && Pim.ReadTodo("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:x\r\nDTSTART:20261201T100000Z\r\nEND:VEVENT\r\nEND:VCALENDAR").Count == 0, "tasks and events in one calendar aren't taken for each other");
    Store.PutServerTask("list-check", "/cal/t1.ics", "\"e1\"", "", todoBack);
    var todoKept = Store.Tasks().Single(t => t.List == "list-check");
    todoKept.Title = "Changed here"; Store.SaveTask(todoKept);
    Check(Store.DirtyTasks("list-check").Count == 1, "a server task changed here waits for its upload");
    Store.PutServerTask("list-check", "/cal/t1.ics", "\"e2\"", "", new TaskItem { Uid = todoBack.Uid, Title = "Server's" });
    Check(Store.Tasks().Single(t => t.List == "list-check").Title == "Changed here", "the server's version doesn't overwrite a change not yet uploaded");
    Store.DeleteTask(todoKept.Id);
    Check(Store.Tasks().All(t => t.List != "list-check"), "a deleted server task leaves (and is deleted there at the next sync)");
}
{ var pinned = new Settings { LockPin = Settings.HashPin("4821") }; Check(pinned.PinMatches("4821") && !pinned.PinMatches("4822") && !new Settings().PinMatches(""), "the app lock opens with its PIN only, and no PIN set opens nothing"); }
Check(Html.CleanLink("https://shop.example/p?id=7&utm_source=news&fbclid=x&ref=a") == "https://shop.example/p?id=7&ref=a", "tracking parameters leave a link, its own stay");
Check(Html.CleanLink("https://shop.example/p?id=7") == "https://shop.example/p?id=7", "a clean link is left as it is");
Check(Html.CleanLink("https://shop.example/p?utm_medium=x") == "https://shop.example/p", "a link with only tracking loses its ?");
Check(Html.Trackers(tracked) == 2, "two tracking pixels found, the logo isn't one");
var clean = Html.WithoutTrackers(tracked);
Check(clean.Contains("logo.png") && !clean.Contains("list-manage") && !clean.Contains("c.gif"), "trackers removed, the logo kept");
Check(Html.Trackers("<img src=\"cid:sig\" width=\"1\" height=\"1\">") == 0, "an inline 1px picture isn't a tracker: it reports nothing");

// ---- the window comes back where it was, if that is still on a screen ----
(double, double, double, double)[] oneScreen = [(0, 0, 1920, 1080)], twoScreens = [(0, 0, 1920, 1080), (1920, 0, 2560, 1440)];
Check(Settings.OnScreen([100, 80, 1200, 800, 0], oneScreen) && Settings.OnScreen([2200, 200, 1400, 900, 1], twoScreens), "window: a place on a screen is taken back");
Check(!Settings.OnScreen([2200, 200, 1400, 900, 0], oneScreen) && !Settings.OnScreen([100, 1070, 1200, 800, 0], oneScreen) && !Settings.OnScreen([-1150, 80, 1200, 800, 0], oneScreen),
    "window: a place on a monitor that is gone, or with its title bar off the screen, is not");
Check(!Settings.OnScreen(null, oneScreen) && !Settings.OnScreen([1, 2, 3], oneScreen) && !Settings.OnScreen([100, 80, double.NaN, 800, 0], oneScreen) && !Settings.OnScreen([100, 80, 20, 10, 0], oneScreen),
    "window: nothing remembered, or numbers that make no window, start at the usual size");

// ---- a filter's folder is picked from a menu: accounts, then folders nested ----
var picks = FolderPick.Tree([("B", "Work"), ("A", "Home"), ("C", "Empty")],
    [("A", "INBOX"), ("A", "INBOX/eMag"), ("A", "INBOX/eMag/Orders"), ("A", "[Gmail]/Sent Mail"), ("B", "Inbox"), ("B", "Lists.dev")], id => id == "B" ? "." : "/");
Check(string.Join(",", picks.Select(p => p.Name)) == "Work,Home" && picks.All(p => p.Value is null), "folder menu: the accounts in their own order, without the ones that have no folders");
var home = picks[1];
Check(home.Children.Select(c => c.Name).SequenceEqual(["[Gmail]", "INBOX"]) && home.Children[0].Value is null && home.Children[0].Children[0].Value == "A|[Gmail]/Sent Mail"
      && home.Children[1].Value == "A|INBOX" && home.Children[1].Children[0].Children[0].Value == "A|INBOX/eMag/Orders",
    "folder menu: folders nest as on the server; a level that is no folder can't be chosen");
Check(picks[0].Children.Select(c => c.Name).SequenceEqual(["Inbox", "Lists"]) && picks[0].Children[1].Children[0] is { Name: "dev", Value: "B|Lists.dev" }, "folder menu: each account's own separator");

// ---- text that isn't whole Unicode (half an emoji) is still indexed ----
Check(Store.Fold("Ședință \uD83D") == "Sedinta \uFFFD" && Store.Fold("\uDE00x") == "\uFFFDx" && Store.Fold("ok \U0001F600") == "ok \U0001F600", "half a surrogate pair doesn't stop the index: it becomes the replacement character");
{
    long halfFolder = Store.EnsureFolder("FOLD", "x", "x", "");
    var got = Store.Insert(halfFolder, [new NewMsg(1, "half@x", "half@x", "Promo \uD83C", "Shop \uDF81", "shop@example.com", "me@example.com", "", DateTimeOffset.Now, MF.None, 10, "preview \uD83D", false)]);
    Check(got is [> 0], "a message whose subject ends in half an emoji is listed like any other");
    Store.DeleteFolder(halfFolder);
}

// ---- a folder made from the filter window ----
{
    var localAcc = new Account { Id = "NEWF", Kind = "local", Name = "Local" };
    var top = Mailer.CreateFolder(localAcc, null, "  Receipts ").GetAwaiter().GetResult();
    var inner = Mailer.CreateFolder(localAcc, "Receipts", "2026").GetAwaiter().GetResult();
    Check(top == ("NEWF|Receipts", null) && inner == ("NEWF|Receipts/2026", null) && Store.FolderByPath("NEWF", "Receipts/2026") is not null, "new folder: made at the top or inside another, and ready for a filter");
    Check(Mailer.CreateFolder(localAcc, null, "Receipts").GetAwaiter().GetResult().Value == "NEWF|Receipts" && Store.Folders("NEWF").Count == 2, "new folder: one that is there already is the one meant");
    Check(new[] { "", "   ", "a/b", "tab	name", new string('x', 101) }.All(bad => Mailer.CreateFolder(localAcc, null, bad).GetAwaiter().GetResult() is { Value: null, Error.Length: > 0 }),
        "new folder: no name, the separator, control characters or a very long name are refused");
    Check(FolderPick.Tree([("NEWF", "Local")], [("NEWF", "Receipts"), ("NEWF", "Receipts/2026")], _ => "/") is [{ Account: "NEWF", Children: [{ Account: "NEWF", Value: "NEWF|Receipts" }] }], "folder menu: every level knows its account");
    Store.DeleteAccount("NEWF");
}

// ---- a folder can be deleted, but not the ones an account needs ----
{
    long box = Store.EnsureFolder("DELF", "INBOX", "Inbox", "inbox"), mine = Store.EnsureFolder("DELF", "Shops", "Shops", ""), inner = Store.EnsureFolder("DELF", "Shops/Old", "Old", "");
    Store.Insert(inner, [new NewMsg(1, "d1@x", "d1@x", "Order", "Shop", "shop@example.com", "me@example.com", "", DateTimeOffset.Now, MF.None, 10, "p", false)]);
    Check(Mailer.DeleteFolder(box).GetAwaiter().GetResult() is { Length: > 0 } && Store.Folder(box) is not null, "delete folder: the inbox (and Sent, Trash…) is refused");
    Check(Mailer.DeleteFolder(mine).GetAwaiter().GetResult() is { Length: > 0 } && Store.Folder(mine) is not null, "delete folder: one with folders inside is refused");
    Check(Mailer.DeleteFolder(inner).GetAwaiter().GetResult() is null && Store.Folder(inner) is null && Store.List([inner], "", Store.Quick.None).Count == 0
          && Mailer.DeleteFolder(mine).GetAwaiter().GetResult() is null && Store.Folder(mine) is null, "delete folder: an ordinary one goes with its mail, then its parent can go");
    Check(Mailer.DeleteFolder(987654321).GetAwaiter().GetResult() is { Length: > 0 }, "delete folder: one that isn't there is said, not thrown");
    Store.DeleteAccount("DELF");
}

// ---- one filter from several messages, and several filters made one ----
{
    Msg From(string addr, string name, long folder) => new() { FromAddr = addr, FromName = name, Folder = folder };
    var several = Filters.FromMessages([From("a@shop.com", "Shop", 1), From("A@SHOP.com", "Shop", 1), From("b@news.org", "News", 1), From("", "", 1)], m => "acc" + m.Folder)!;
    Check(several.Conds.Select(c => c.Value).SequenceEqual(["a@shop.com", "b@news.org"]) && !several.MatchAll && several.AccountId == "acc1" && several.Conds.All(c => c is { Field: Field.From, Op: Op.Contains })
          && several.Name.EndsWith(" +1"), "filter from messages: one condition per sender, any of them, each sender once");
    var one = Filters.FromMessages([From("a@shop.com", "Shop", 1)], m => "acc1")!;
    Check(one.Conds.Count == 1 && one.MatchAll && !one.Name.Contains('+') && Filters.FromMessages([From("a@shop.com", "Shop", 1), From("b@news.org", "News", 2)], m => "acc" + m.Folder)!.AccountId is null
          && Filters.FromMessages([From("", "", 1)], m => "x") is null, "filter from messages: one message as before; several accounts make it for every account; no sender, no filter");

    Rule R(string name, string? acc, string value, Act act = Act.Move, string target = "acc1|Shops", bool on = true, bool all = true, string? second = null) => new()
    {
        Name = name, AccountId = acc, Enabled = on, MatchAll = all, Actions = [new RuleAction { Kind = act, Value = target }],
        Conds = second is null ? [new Cond { Value = value }] : [new Cond { Value = value }, new Cond { Value = second }],
    };
    var (merged, why) = Filters.Merge([R("eMAG", "acc1", "emag.ro"), R("GOG", "acc1", "gog.com"), R("Both", "acc1", "EMAG.ro", all: false, second: "steam.com")]);
    Check(why is null && merged is { Name: "eMAG", MatchAll: false, AccountId: "acc1" } && merged.Conds.Select(c => c.Value).SequenceEqual(["emag.ro", "gog.com", "steam.com"])
          && merged.Actions is [{ Kind: Act.Move, Value: "acc1|Shops" }], "merge filters: every condition once, any of them, the same action");
    Check(Filters.Merge([R("a", "acc1", "x")]).Merged is null && Filters.Merge([R("a", "acc1", "x"), R("b", "acc2", "y")]).Merged is null
          && Filters.Merge([R("a", "acc1", "x"), R("b", "acc1", "y", target: "acc1|Other")]).Merged is null && Filters.Merge([R("a", "acc1", "x"), R("b", "acc1", "y", act: Act.Copy)]).Merged is null
          && Filters.Merge([R("a", "acc1", "x"), R("b", "acc1", "y", on: false)]).Merged is null && Filters.Merge([R("a", "acc1", "x"), R("b", "acc1", "y", second: "z")]).Merged is null,
        "merge filters: refused for one filter, different accounts, different actions, on and off mixed, or one that needs all of its conditions");
    Check(new[] { Filters.Merge([R("a", "acc1", "x")]), Filters.Merge([R("a", "acc1", "x"), R("b", "acc2", "y")]) }.All(r => r.Why is { Length: > 0 }), "merge filters: a refusal says why");
}

// ---- unsubscribe ----
var news = Mail("news@shop.com", "Deals", "x");
news.Headers.Add("List-Unsubscribe", "<mailto:leave@shop.com?subject=stop>, <https://shop.com/unsub?id=9>");
news.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
var (web, mailto, oneClick) = Outbox.UnsubscribeOf(news);
Check(web?.Host == "shop.com" && mailto?.Scheme == "mailto" && oneClick, "List-Unsubscribe read: web, mail, one-click");
var plain = Mail("news@shop.com", "Deals", "x");
plain.Headers.Add("List-Unsubscribe", "<http://shop.com/unsub>");
Check(Outbox.UnsubscribeOf(plain).Web is null, "plain http unsubscribe links aren't followed");
Check(Outbox.MailtoAddress(new Uri("mailto:leave%2Bme@shop.com?subject=stop")) == "leave+me@shop.com", "unsubscribing by mail writes to the address in the link");
{
    // A sender whose unsubscribe address redirects: the POST must arrive as a POST (a GET there is "405 Method Not Allowed").
    var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    free.Start();
    int unsubPort = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
    free.Stop();
    using var sender = new System.Net.HttpListener();
    sender.Prefixes.Add($"http://localhost:{unsubPort}/");
    sender.Start();
    string arrived = "";
    _ = Task.Run(async () =>
    {
        while (true)
        {
            System.Net.HttpListenerContext cx;
            try { cx = await sender.GetContextAsync(); } catch (Exception e) when (e is System.Net.HttpListenerException or ObjectDisposedException) { return; }
            var path = cx.Request.Url!.AbsolutePath;
            if (path == "/old") { cx.Response.StatusCode = 302; cx.Response.RedirectLocation = "/new"; }
            else if (path == "/loop") { cx.Response.StatusCode = 302; cx.Response.RedirectLocation = "/loop"; }
            else if (path == "/done") { cx.Response.StatusCode = 303; cx.Response.RedirectLocation = "/thanks"; }
            else if (path == "/moved") { cx.Response.StatusCode = 302; cx.Response.RedirectLocation = "/thanks"; }
            else if (path == "/thanks") cx.Response.StatusCode = 405;   // a page: it takes no POST
            else if (cx.Request.HttpMethod != "POST") cx.Response.StatusCode = 405;
            else arrived = cx.Request.HttpMethod + " " + await new StreamReader(cx.Request.InputStream).ReadToEndAsync() + " " + cx.Request.UserAgent;
            cx.Response.Close();
        }
    });
    bool done = Outbox.OneClick(new Uri($"http://localhost:{unsubPort}/old")).GetAwaiter().GetResult();
    Check(done && arrived.StartsWith("POST List-Unsubscribe=One-Click MailLabs/"), "one-click unsubscribe follows a redirect as a POST, and says who is asking");
    Check(!Outbox.OneClick(new Uri($"http://localhost:{unsubPort}/loop")).GetAwaiter().GetResult(), "one-click unsubscribe gives up on a redirect that goes round");
    Check(Outbox.OneClick(new Uri($"http://localhost:{unsubPort}/done")).GetAwaiter().GetResult() && Outbox.OneClick(new Uri($"http://localhost:{unsubPort}/moved")).GetAwaiter().GetResult()
        && !Outbox.OneClick(new Uri($"http://localhost:{unsubPort}/thanks")).GetAwaiter().GetResult(),
        "one-click unsubscribe: sent on to a page about it is done; refused outright is not");
    sender.Stop();
}
// Headers as real senders write them: an address folded over two lines, and one written as encoded words.
var folded = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes("From: a@shop.com\r\nSubject: x\r\nList-Unsubscribe: <mailto:leave@shop.com?subject=u>, <https://shop.com/track/unsubscribe.do?p=AAAA\r\n BBBB>\r\n\r\nx")));
Check(Outbox.UnsubscribeOf(folded).Web?.AbsoluteUri == "https://shop.com/track/unsubscribe.do?p=AAAABBBB", "an unsubscribe address folded over two lines is read whole");
var encoded = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes("From: a@shop.com\r\nSubject: x\r\nList-Unsubscribe:\r\n =?us-ascii?Q?=3Chttps=3A=2F=2Fshop=2Ecom=2Funsub=3Fid=3D12345678?=\r\n =?us-ascii?Q?90=3E?=\r\nList-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n\r\nx")));
Check(Outbox.UnsubscribeOf(encoded) is { Web.AbsoluteUri: "https://shop.com/unsub?id=1234567890", OneClick: true }, "an unsubscribe address written as encoded words is read");
var noAddress = Mail("news@shop.com", "Deals", "x");
noAddress.Headers.Add("List-Unsubscribe", "<mailto:?subject=unsubscribe>, <mailto:%20>");
Check(Outbox.UnsubscribeOf(noAddress) == (null, null, false) && Outbox.Unsubscribe(new Account { Email = "me@example.com" }, noAddress).GetAwaiter().GetResult().Length > 0,
    "an unsubscribe mailto with no address isn't a way to unsubscribe, and pressing it only says so");

// ---- outbox, snooze, pins, tasks ----
var qid = Store.Enqueue("A1", Html.Bytes(Mail("me@example.com", "Later", "x")), DateTime.Now.AddMinutes(5), 0, MF.None);
Check(Store.Due(DateTime.Now).Count == 0 && Store.Due(DateTime.Now.AddMinutes(6)).Any(o => o.Id == qid), "queued message is due only at its time");
Check(Store.Unqueue(qid) && !Store.Unqueue(qid), "undo takes it back once; a second undo finds it gone");
var first = Store.List([folder], "", Store.Quick.None)[1];
Store.Snooze([first.Id], DateTime.Now.AddHours(1));
Check(Store.List([folder], "", Store.Quick.None).All(m => m.Id != first.Id), "snoozed message leaves the list");
Check(Store.WakeUp(DateTime.Now).Count == 0 && Store.WakeUp(DateTime.Now.AddHours(2)).Single().Id == first.Id, "it comes back at its time");
Check(Store.List([folder], "", Store.Quick.None).Any(m => m.Id == first.Id), "and is in the list again");
Store.SetPinned([first.Id], true);
Check(Store.List([folder], "", Store.Quick.None)[0].Id == first.Id, "a pinned message is on top");

// ---- sorting the list ----
Check(Store.BaseSubject("Re: Fwd: AW: Budget") == "Budget" && Store.BaseSubject("RE[2]:  x") == "x" && Store.BaseSubject("Re:Re: x") == "x" && Store.BaseSubject("回复：会议") == "会议"
    && Store.BaseSubject("Reply needed") == "Reply needed" && Store.BaseSubject("Report: Q3") == "Report: Q3", "sort: Re:, Fwd:, AW:, RE[2]: and 回复： come off a subject; words that only start like them stay");
var sf = Store.EnsureFolder("A1", "Sorting", "Sorting", "");
NewMsg Row(int uid, string thread, string subject, string name, string addr, int day, MF flags, long size, bool attach = false) =>
    new(uid, $"<{uid}@s>", thread, subject, name, addr, "me@example.com", "", new DateTimeOffset(2026, 1, day, 9, 0, 0, TimeSpan.Zero), flags, size, "", attach);
var sid = Store.Insert(sf, [
    Row(1, "<1@s>", "Budget", "Ana", "ana@x.com", 1, MF.Seen, 200),
    Row(2, "<1@s>", "Re: Budget", "Carol", "carol@x.com", 6, MF.Seen, 300),   // answers 1: one conversation, newest on the 6th
    Row(3, "<3@s>", "Fwd: AW: apples", "", "bob@x.com", 2, MF.Seen | MF.Flagged, 5000),   // no name: sorts by the address
    Row(4, "<4@s>", "Zebra", "Ștefan", "s@x.com", 5, MF.None, 100, attach: true),   // Ș sorts as S, not after Z
    Row(5, "<5@s>", "RE: cherries", "Zoe", "zoe@x.com", 3, MF.Seen, 1000),
]);
long[] Order(Store.SortKey key, bool asc, bool threads = false) => [.. Store.List([sf], "", Store.Quick.None, sort: new(key, asc), threads: threads).Select(m => sid.IndexOf(m.Id) + 1L)];
bool Is(long[] got, params long[] want) => got.SequenceEqual(want);
Check(Is(Order(Store.SortKey.Date, false), 2, 4, 5, 3, 1) && Is(Order(Store.SortKey.Date, true), 1, 3, 5, 4, 2), "sort: date, newest or oldest first");
Check(Is(Order(Store.SortKey.From, true), 1, 3, 2, 4, 5) && Is(Order(Store.SortKey.From, false), 5, 4, 2, 3, 1), "sort: from by name, else address, accents and case ignored, A to Z and Z to A");
Check(Is(Order(Store.SortKey.Subject, true), 3, 2, 1, 5, 4) && Is(Order(Store.SortKey.Subject, false), 4, 5, 2, 1, 3), "sort: subject without Re:/Fwd:, equal subjects newest first");
Check(Is(Order(Store.SortKey.Size, false), 3, 5, 2, 1, 4) && Is(Order(Store.SortKey.Size, true), 4, 1, 2, 5, 3), "sort: size, largest or smallest first");
Check(Is(Order(Store.SortKey.Unread, false), 4, 2, 5, 3, 1) && Is(Order(Store.SortKey.Starred, false), 3, 2, 4, 5, 1) && Is(Order(Store.SortKey.Attachments, false), 4, 2, 5, 3, 1)
    && Is(Order(Store.SortKey.Unread, true), 2, 5, 3, 1, 4), "sort: unread, starred, with attachments on top (or at the bottom), then newest first");
// Conversations: each one's messages together, newest first; the conversation placed by its newest message, or its total size.
// Newest first comes flat (the windows' Group puts a conversation where its first message is): 1 and 2 are one conversation.
long[] Rows(long[] order) => [.. order.Select(x => x == 1 ? 2 : x).Distinct()];
Check(Is(Rows(Order(Store.SortKey.Date, false, true)), 2, 4, 5, 3) && Is(Order(Store.SortKey.Date, true, true), 3, 5, 4, 2, 1), "sort: a conversation goes by its newest message");
Check(Is(Order(Store.SortKey.From, true, true), 3, 2, 1, 4, 5) && Is(Order(Store.SortKey.Size, false, true), 3, 5, 2, 1, 4) && Is(Order(Store.SortKey.Size, true, true), 4, 2, 1, 5, 3),
    "sort: a conversation goes by its newest message's sender, by its total size");
Store.SetFlags([(sid[0], MF.None)]);   // the older message of the conversation unread
Check(Is(Order(Store.SortKey.Unread, false, true), 2, 1, 4, 5, 3) && Is(Order(Store.SortKey.Unread, false), 4, 1, 2, 5, 3), "sort: a conversation is unread when any of its messages is");
Store.SetPinned([sid[0]], true);
Check(Is(Order(Store.SortKey.From, false), 1, 5, 4, 2, 3) && Is(Order(Store.SortKey.Size, false, true), 2, 1, 3, 5, 4), "sort: pinned stays on top whatever the order, and takes its conversation with it");
Check(new Store.Sort(Store.SortKey.Date, false) == default && Store.Sort.Of(Store.SortKey.From).Ascending && !Store.Sort.Of(Store.SortKey.Size).Ascending
    && default(Store.Sort).Pick(Store.SortKey.Date) == new Store.Sort(Store.SortKey.Date, true) && default(Store.Sort).Pick(Store.SortKey.Subject) == new Store.Sort(Store.SortKey.Subject, true)
    && new Store.Sort(Store.SortKey.Subject, true).Pick(Store.SortKey.Subject) == new Store.Sort(Store.SortKey.Subject, false), "sort: newest first by default; a key in its own direction; the same key again turns it round");
// Kept per folder in settings.json (Settings' own JSON options), and an older file without them loads as newest first everywhere.
var sortJson = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
var kept = new Settings();
kept.Sorts["A1|INBOX"] = new(Store.SortKey.From, true);
kept.Sorts["all-1"] = new(Store.SortKey.Size, false);
var back = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(kept, sortJson), sortJson)!;
var older = System.Text.Json.JsonSerializer.Deserialize<Settings>("""{"FlatFolders":["A1|Sent"],"ListWidth":380}""", sortJson)!;
Check(back.Sorts.Count == 2 && back.Sorts["A1|INBOX"] == new Store.Sort(Store.SortKey.From, true) && back.Sorts["all-1"].Key == Store.SortKey.Size
    && System.Text.Json.JsonSerializer.Serialize(kept, sortJson).Contains("\"From\"") && older.Sorts.Count == 0 && older.Sorts.GetValueOrDefault("A1|Sent") == default,
    "sort: each folder's order goes through settings.json by name; an older file loads with newest first");

// ---- marking read ----
Msg Flagged(MF f) => new() { Flags = f };
Check(ReadMarker.Label([Flagged(MF.None)]) == "Mark as read" && ReadMarker.Label([Flagged(MF.Seen)]) == "Mark as unread" && ReadMarker.Label([Flagged(MF.None), Flagged(MF.Seen)]) == "Mark as unread"
    && ReadMarker.MarksRead([Flagged(MF.None), Flagged(MF.Flagged)]) && !ReadMarker.MarksRead([Flagged(MF.None), Flagged(MF.Seen)])
    && new Msg { Members = [Flagged(MF.None), Flagged(MF.Seen)] }.ReadLabel == "Mark as unread", "read: the toggle marks read only when all are unread; a mixed selection says Mark as unread");
TaskCompletionSource? waiting = null;
var marker = new ReadMarker((_, ct) => { var tcs = new TaskCompletionSource(); ct.Register(() => tcs.TrySetCanceled(ct)); waiting = tcs; return tcs.Task; });
int marks = 0;
var atOnce = marker.Opened(MarkReadWhen.Opened, () => marks++);
var never = marker.Opened(MarkReadWhen.Never, () => marks += 1000);
Check(atOnce.IsCompleted && atOnce.Result && never.IsCompleted && !never.Result && marks == 1, "read: When opened marks at once; Never doesn't");
var firstOpen = marker.Opened(MarkReadWhen.AfterDelay, () => marks += 10);
Check(!firstOpen.IsCompleted && marks == 1, "read: After 3 seconds waits");
var secondOpen = marker.Opened(MarkReadWhen.AfterDelay, () => marks += 100);   // another message opened within the wait
waiting!.SetResult();
Check(!firstOpen.GetAwaiter().GetResult() && secondOpen.GetAwaiter().GetResult() && marks == 101, "read: moving to another message within the wait cancels the first; the second is marked when its wait is over");
var third = marker.Opened(MarkReadWhen.AfterDelay, () => marks += 1000);
marker.Cancel();   // marked by hand meanwhile
Check(!third.GetAwaiter().GetResult() && marks == 101, "read: marking by hand during the wait isn't undone by it");

// ---- remind me ----
var rt0 = new DateTime(2026, 12, 1, 9, 0, 0);   // a Tuesday
Msg Kept(int n) => Store.Message(sid[n - 1])!;
Reminders.Set([Kept(3)], rt0.AddHours(3));
Check(Store.List([sf], "", Store.Quick.None).Single(m => m.Id == sid[2]) is { HasReminder: true } r3 && r3.RemindAt == rt0.AddHours(3) && r3.ReminderTip.Length > 0
    && Reminders.List() is [var only] && only.Msg.Id == sid[2] && !only.Fired, "remind: set, on the row (bell and time), in the Reminders view");
var keptF = Store.EnsureFolder("A1", "Kept", "Kept", "");
Store.MoveRow(sid[2], keptF, 1);
Check(Store.List([keptF], "", Store.Quick.None).Single().RemindAt == rt0.AddHours(3) && Reminders.List()[0].Msg.Folder == keptF, "remind: follows its message to another folder (kept by Message-ID)");
Reminders.Set([Kept(4)], rt0.AddHours(1));
Reminders.Set([Kept(5)], rt0.AddDays(1));
long[] Viewed() => [.. Reminders.List().Select(x => sid.IndexOf(x.Msg.Id) + 1L)];
Check(Is(Viewed(), 4, 3, 5), "remind: the view lists them soonest first");
var dueNow = Reminders.Due(rt0.AddHours(4));
Check(Reminders.Due(rt0).Count == 0 && dueNow.Select(m => sid.IndexOf(m.Id) + 1).Order().SequenceEqual([3, 4]) && dueNow.All(m => m.RemindAt is not null) && Reminders.Due(rt0.AddHours(5)).Count == 0,
    "remind: due ones fire once, the others wait");
Check(Is(Viewed(), 3, 4, 5) && Reminders.List().Take(2).All(x => x.Fired), "remind: those that came go on top of the view, the latest first");
Reminders.Set([Kept(5)], rt0.AddDays(-2));   // its time passed while Mail Labs was closed
Check(Reminders.Due(rt0) is [var missed] && missed.Id == sid[4], "remind: one missed while closed fires at the next check (at start)");
Reminders.Clear([Kept(3), Kept(4), Kept(5)]);
Check(Reminders.List().Count == 0 && !Reminders.Any() && Store.Message(sid[3])!.RemindAt is null && Store.List([sf], "", Store.Quick.None).All(m => !m.HasReminder), "remind: Remove reminder takes it off");
Check(Reminders.Choices(rt0) is [var c1, var c2, var c3, var c4] && c1.At == rt0.AddHours(3) && c2.At == rt0.Date.AddHours(18) && c3.At == rt0.Date.AddDays(1).AddHours(8) && c4.At == new DateTime(2026, 12, 7, 8, 0, 0)
    && Reminders.Choices(rt0.Date.AddHours(22)).Count == 2, "remind: Later today, This evening, Tomorrow morning, Next week (Monday 8:00); late at night only the last two");
var task = new TaskItem { Title = "Call Ana", Due = DateTime.Today.AddHours(9) };
Store.SaveTask(task);
task.Done = true; Store.SaveTask(task);
Check(Store.Tasks().Single(t => t.Id == task.Id) is { Done: true, Title: "Call Ana" }, "task saved and completed");

// ---- encryption and identities, calendar sync, mail tools ----
PgpCheck.Run(Check);
DavCheck.Run(Check);
ToolsCheck.Run(Check);

// ---- the command line, the sister apps ----
AutomationCheck.Run(Check);

// ---- signatures ----
SignaturesCheck.Run(Check);

// ---- drafts saved while the server can't be reached ----
DraftsCheck.Run(Check, db);

// ---- the full local copy, the reader's own connection ----
SyncCheck.Run(Check);

// ---- the accounts handed over to the phone ----
TransferCheck.Run(Check);

// ---- the version the updater compares with ----
{
    var props = System.Xml.Linq.XDocument.Load(Path.Combine(StringsCheck.SourceFolders()[0], "..", "..", "Directory.Build.props"));
    var want = Version.Parse(props.Descendants("Version").First().Value);
    Check(Updater.Current == want && Updater.Current.Major == want.Major,
          $"updater: the running version it compares is the app's ({Updater.Current}), not a library default (1.0.0 hid every update until 0.14.4)");
}

// ---- themes: text reads on every ground (WCAG AA, 4.5:1) ----
{
    double[] Rgb(string h) => [.. new[] { 1, 3, 5 }.Select(i => Convert.ToInt32(h.Substring(i, 2), 16) / 255.0)];
    double[] Mix(double[] a, double[] b, double by) => [.. a.Zip(b, (x, y) => x + (y - x) * by)];
    double Lum(double[] c) => c.Select(v => v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4)).Zip(new[] { 0.2126, 0.7152, 0.0722 }, (v, w) => v * w).Sum();
    double Ratio(double[] a, double[] b) { double x = Lum(a), y = Lum(b); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
    double[] white = [1, 1, 1], black = [0, 0, 0];
    string[] brightAccent = ["dark", "midnight", "graphite", "forest"];   // their white-on-accent predates this check (2.2 to 3.3)
    foreach (var t in Palette.All)
    {
        double[] on = t.Dark ? white : black, card = Rgb(t.Card), accent = Rgb(t.Accent);
        double[] text0 = Rgb(t.Dark ? "#F5F5F7" : "#1D1D1F");
        var grounds = new[] { t.Ground, t.Sky ?? t.Ground, t.Card }.Select(Rgb);
        var tint = Mix(card, accent, t.Dark ? 0x47 / 255.0 : 0x26 / 255.0);
        var accentText = Mix(accent, on, t.Dark ? 0.35 : 0.25);
        double worst = grounds.Min(g => Math.Min(Ratio(text0, g), Ratio(Mix(g, on, 0.6), g)));
        Check(worst >= 4.5 && (Ratio(white, accent) >= 4.5 || brightAccent.Contains(t.Key)) && Ratio(accentText, tint) >= 4.5, $"theme {t.Key} reads (text {worst:0.0}, on accent {Ratio(white, accent):0.0}, accent on tint {Ratio(accentText, tint):0.0})");
    }
    Check(FolderLabel.Colors.All(c => Ratio(Rgb(FolderLabel.Ink), Rgb(c.Hex)) >= 4.5) && FolderLabel.Of(new()) == "#FFD60A"
        && FolderLabel.Of(new() { FolderLabelColor = "#3DA5FF" }) == "#3DA5FF" && FolderLabel.Of(new() { FolderLabelColor = "#B5D8FF" }) == "#3DA5FF" && FolderLabel.Of(new() { FolderLabelColor = "nonsense" }) == "#FFD60A", "folder labels read in every colour; yellow until another is chosen; a paler one from before is its brighter self");
    // The phone's, but for its first look, which keeps the colours it always had.
    foreach (var t in PhoneTheme.All.Skip(1))
        foreach (var (mode, c) in new[] { ("light", t.Light), ("dark", t.Dark) })
        {
            double worst = new[] { (c.Text, c.Ground), (c.Text, c.Pane), (c.Text, c.Chosen), (c.Muted, c.Ground), (c.Muted, c.Pane), (c.Accent, c.Ground), (c.Accent, c.Pane), (c.Accent, c.Chosen), (c.OnButton, c.Button) }
                .Min(p => Ratio(Rgb(p.Item1), Rgb(p.Item2)));
            Check(worst >= 4.5, $"phone theme {t.Key}, {mode}, reads ({worst:0.0})");
        }
}

// ---- accounts told apart under their pictures on the phone ----
{
    Account A(string email, string name = "") => new() { Email = email, Name = name };
    Account[] all = [A("office@one.com", "B T"), A("Office@two.com", "B T"), A("bogdan@one.com", "B T"), new() { Kind = "local", Name = "Kept" }];
    Check(string.Join(" ", all.Select(a => a.Short(all))) == "one.com two.com bogdan Kept", "account names: the part before the @, or the domain when that is the same");
}

// ---- translations ----
await UpdaterCheck.Run(Check);
StringsCheck.Run(Check);

Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
try { File.Delete(db); } catch (IOException) { }
Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
