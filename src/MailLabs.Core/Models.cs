using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static MailLabs.Strings;

namespace MailLabs;

public enum Sec { Ssl, StartTls, None }

/// <summary>A mail account. "local" holds folders that live only on this computer (POP mail, imported mbox).</summary>
public sealed partial class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "imap";   // imap | pop3 | local
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string InHost { get; set; } = "";
    public int InPort { get; set; } = 993;
    public Sec InSec { get; set; } = Sec.Ssl;
    public string User { get; set; } = "";
    public string OutHost { get; set; } = "";
    public int OutPort { get; set; } = 465;
    public Sec OutSec { get; set; } = Sec.Ssl;
    /// <summary>Empty: the same user name as for incoming mail.</summary>
    public string OutUser { get; set; } = "";
    public bool LeaveOnServer { get; set; } = true;
    /// <summary>From before the signature library (<see cref="Sig.Migrate"/>): kept for an older Mail Labs, no longer edited.</summary>
    public string Signature { get; set; } = "";
    /// <summary>Where the password is: on Windows the password itself, encrypted for this Windows user (DPAPI); on Linux a
    /// reference to it in the desktop's keyring. <see cref="Secrets"/> knows which.</summary>
    public string? Secret { get; set; }
    /// <summary>"google": signed in with Google, and the secret is a refresh token (<see cref="GoogleAuth"/>). "microsoft": the same with Microsoft. Empty: a password.</summary>
    public string Auth { get; set; } = "";
    /// <summary>Minutes between checks of what IDLE doesn't watch (the other folders, or everything without IDLE); 0: as in Settings.</summary>
    public int SyncMinutes { get; set; }
    [JsonIgnore] public int Every => Math.Max(1, SyncMinutes > 0 ? SyncMinutes : Mailer.S.SyncMinutes);

    [JsonIgnore]
    public string? Password
    {
        get => Secret is null ? null : Secrets.Load(Id, Secret);
        set => Secret = string.IsNullOrEmpty(value) ? null : Secrets.Save(Id, Email, value);
    }

    /// <summary>Sign and encrypt with S/MIME (this account's certificate, <see cref="Smime"/>) instead of OpenPGP.</summary>
    public bool UseSmime { get; set; }
    /// <summary>Paused: not checked until it is resumed; its mail stays readable here, and mail can still be sent from it.</summary>
    public bool Paused { get; set; }
    /// <summary>"#RRGGBB" its messages are marked with in the list (when no colour rule says otherwise); "" = none.</summary>
    public string Color { get; set; } = "";
    /// <summary>The password of this account's .p12 certificate, as <see cref="Secrets.Save"/> kept it.</summary>
    public string? SmimeSecret { get; set; }
    /// <summary>Addresses every new message, reply and forward from this account starts with in Cc / Bcc ("" for none).</summary>
    public string AutoCc { get; set; } = "";
    public string AutoBcc { get; set; } = "";

    [JsonIgnore] public string Title => Name.Length > 0 ? Name : Email;

    /// <summary>What tells this account from the others in a few letters, under its picture on the phone: its address up
    /// to the @, or what follows it when another account starts the same (office@one.com, office@two.com).</summary>
    public string Short(IEnumerable<Account> all)
    {
        int at = Email.LastIndexOf('@');
        if (at <= 0) return Title;
        return all.Any(a => a.Id != Id && a.Email.StartsWith(Email[..(at + 1)], StringComparison.OrdinalIgnoreCase)) ? Email[(at + 1)..] : Email[..at];
    }
    [JsonIgnore] public string Where => Kind == "local" ? T("On this computer") : $"{Kind.ToUpperInvariant()} · {InHost}";
}

/// <summary>What Mail Labs remembers between runs, next to the other Protagonist Labs apps.</summary>
public sealed partial class Settings
{
    public List<Account> Accounts { get; set; } = [];
    public List<Rule> Rules { get; set; } = [];
    /// <summary>Senders (addresses or @domains) whose remote images load without asking.</summary>
    public List<string> TrustedSenders { get; set; } = [];
    public bool CloseToTray { get; set; } = true;
    /// <summary>Folders (and unified views) shown one message per row; everywhere else the list groups conversations.</summary>
    public List<string> FlatFolders { get; set; } = [];
    /// <summary>Seconds a sent message waits so Send can be undone; 0 sends at once.</summary>
    public int UndoSeconds { get; set; } = 10;
    /// <summary>Inbox split into People, Newsletters and Notifications. Off unless chosen: not everyone likes it.</summary>
    public bool InboxCategories { get; set; }
    /// <summary>AI clients (Claude and others) may read and search mail and ask to send through <c>mail-labs --mcp</c>. Off unless chosen.</summary>
    public bool McpEnabled { get; set; }
    /// <summary>What an AI client sends goes without the approval dialog: the user agreed to that once, when ticking it.</summary>
    public bool McpSendUnasked { get; set; }
    public List<QuickText> Templates { get; set; } = [new() { Name = "Thanks", Text = "Thank you, I'll get back to you soon." }];
    /// <summary>One of Theme.All's keys; "system" follows Windows' light or dark.</summary>
    public string Theme { get; set; } = "system";
    /// <summary>One of PhoneTheme.All's keys, on the phone, where <see cref="Theme"/> is only system, light or dark.</summary>
    public string PhoneTheme { get; set; } = "";
    /// <summary>"auto" follows the system's language; otherwise a translation's code (Strings.Available).</summary>
    public string Language { get; set; } = "auto";
    public bool SpamFilter { get; set; } = true;
    /// <summary>Messages scoring above this go to Spam (0..100), like Thunderbird's junk threshold.</summary>
    public int SpamThreshold { get; set; } = 90;
    /// <summary>Senders (addresses) whose mail the user marked Not spam: it isn't judged here again, and what their server puts in Spam comes back (<see cref="Mailer.Rescue"/>). Spam takes them off.</summary>
    public List<string> NotSpam { get; set; } = [];
    public int SyncMinutes { get; set; } = 5;
    /// <summary>Days a message stays in Trash before it goes for good (Mailer.PurgeTrash); 0: until Trash is emptied by hand.</summary>
    public int TrashDays { get; set; }
    /// <summary>Archive puts mail straight in Archive (0), in a folder per year (1) or per year and month (2), as Thunderbird's.</summary>
    public int ArchiveBy { get; set; }
    /// <summary>The folder opened at start (<see cref="FolderNode.Key"/>); "" = the first inbox.</summary>
    public string StartFolder { get; set; } = "";
    public double SidebarWidth { get; set; } = 250;
    public double ListWidth { get; set; } = 400;
    /// <summary>Where the main window was when it closed: left, top, width, height (not maximized), and 1 when it was maximized. Null: never closed yet.</summary>
    public double[]? Window { get; set; }
    /// <summary>Sidebar folders the user opened or closed, by <see cref="FolderNode.Key"/>; the rest keep their default.</summary>
    public Dictionary<string, bool> Expanded { get; set; } = [];

    /// <summary>
    /// Whether a remembered window can be put back there: enough of its title bar (100 by 30) is on one of the screens
    /// there are now. A monitor unplugged since would otherwise leave the window where nothing shows it.
    /// </summary>
    public static bool OnScreen(double[]? w, IEnumerable<(double Left, double Top, double Width, double Height)> screens) =>
        w is { Length: 5 } && w.All(double.IsFinite) && w[2] >= 200 && w[3] >= 150 && screens.Any(sc =>
            Math.Min(w[0] + w[2], sc.Left + sc.Width) - Math.Max(w[0], sc.Left) >= 100 && w[1] >= sc.Top - 10 && w[1] + 30 <= sc.Top + sc.Height);
    /// <summary>Each folder's or view's list order, by the same key as <see cref="FlatFolders"/>; missing: newest first.</summary>
    public Dictionary<string, Store.Sort> Sorts { get; set; } = [];
    /// <summary>When the reader marks an opened message read (Outlook's reading-pane option).</summary>
    public MarkReadWhen MarkRead { get; set; }
    /// <summary>How much of each message the list shows (Thunderbird's density): sender and subject, plus a preview line, or two.</summary>
    public Density ListDensity { get; set; } = Density.Normal;
    /// <summary>The folder label's colour, one of <see cref="FolderLabel.Colors"/>; empty: the first.</summary>
    public string FolderLabelColor { get; set; } = "";
    /// <summary>A coloured circle with the sender's initials beside each row, as Outlook shows.</summary>
    public bool ShowAvatars { get; set; }
    /// <summary>Views above the accounts that the user took out of the sidebar, by role: "inbox" (All inboxes), "all" (Unread), "flagged", "tags", "senders", "attachments".</summary>
    public List<string> HiddenViews { get; set; } = [];
    /// <summary>Folders taken out of the sidebar, as "accountId|path" (FolderNode.Key); their subfolders go with them.</summary>
    public List<string> HiddenFolders { get; set; } = [];
    public string CalendarView { get; set; } = "month";   // day, week, month
    /// <summary>Accounts gathered under one name in the sidebar (Work, Personal): their inboxes shown together.</summary>
    /// <summary>The user's own theme (Settings > Appearance), shown after the built-in ones as "custom"; null until made.</summary>
    public Palette? CustomTheme { get; set; }
    public List<AccountGroup> AccountGroups { get; set; } = [];
    public List<string> HiddenQuickActions { get; set; } = [];   // a message row's hover buttons left out: archive, snooze, remind, read, pin, delete
    public string LockPin { get; set; } = "";
    public static string HashPin(string pin, byte[]? salt = null)
    {
        salt ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(pin, salt, 200_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(hash);
    }
    public bool PinMatches(string pin)
    {
        var parts = LockPin.Split(':');
        if (parts.Length != 2) return false;
        var again = HashPin(pin, Convert.FromBase64String(parts[0])).Split(':')[1];
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(again), Convert.FromBase64String(parts[1]));
    }        // "salt:hash" (PBKDF2); empty = Mail Labs opens without asking
    public int Backdrop { get; set; } = 3;            // behind the main window on Windows 11: 1 solid, 2 tint (Mica), 3 blur (acrylic)
    public int Transparency { get; set; } = 75;       // 0–90 % of the theme's ground left out over the backdrop
    public int GlassBrightness { get; set; }          // −100 darker … +100 lighter
    /// <summary>Companies' logos (BIMI) for mail that passed DMARC: looked up in the company's DNS and fetched from its server, once a month.</summary>
    public bool BimiLogos { get; set; }
    /// <summary>For any mail without a BIMI logo, the company site's own icon, from twenty-icons.com (a third party learns the domain), once a month.</summary>
    public bool SiteIcons { get; set; }
    /// <summary>Some logo is wanted, so the rows need to know which mail is verified.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Logos => BimiLogos || SiteIcons;
    /// <summary>Views, folders, messages and pages come in with a short fade and slide; off: they change at once. The desktop's own "animations off" turns them off too.</summary>
    public bool Animations { get; set; } = true;
    /// <summary>Text size, in percent, of the folders and accounts, the message list and the message itself.</summary>
    public int FolderZoom { get; set; } = 100;
    public int ListZoom { get; set; } = 100;
    public int ReaderZoom { get; set; } = 100;
    /// <summary>The message shown on a dark background, whatever the app's theme (the reader's moon/sun button).</summary>
    public bool ReaderDark { get; set; }
    /// <summary>The user's DeepL API key for Translate, kept like the accounts' passwords; null: none.</summary>
    public string? DeepLSecret { get; set; }

    [JsonIgnore]
    public string? DeepLKey
    {
        get => DeepLSecret is null ? null : Secrets.Load("deepl", DeepLSecret);
        set => DeepLSecret = string.IsNullOrWhiteSpace(value) ? null : Secrets.Save("deepl", "DeepL", value.Trim());
    }
    /// <summary>The text sizes on offer: 50 to 150 percent in steps of 5.</summary>
    public static readonly int[] Zooms = [.. Enumerable.Range(0, 21).Select(i => 50 + i * 5)];

    /// <summary>
    /// %APPDATA%\ProtagonistLabs\Mail Labs on Windows, next to the other Protagonist Labs apps; ~/.local/share/mail-labs on Linux.
    /// MAILLABS_DATA points a test run somewhere else, so trying things out never touches the real mail.
    /// </summary>
    public static readonly string Folder = Environment.GetEnvironmentVariable("MAILLABS_DATA") is { Length: > 0 } dir ? dir
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProtagonistLabs", "Mail Labs")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mail-labs");
    static readonly string File_ = Path.Combine(Folder, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load()
    {
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_), Json) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { s = new(); }   // first run, or a damaged file: start clean
        Sig.Migrate(s);   // the signatures from before the library, once
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var tmp = File_ + ".tmp";   // write then swap: a crash mid-save never leaves half a settings file
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, File_, overwrite: true);
        Family.WriteInfo(this);   // the names the sister apps offer in their pickers (Family.cs)
    }
}

public enum Density { Compact, Normal, Spacious }

[Flags]
public enum MF { None = 0, Seen = 1, Flagged = 2, Answered = 4, Deleted = 8, Draft = 16, Forwarded = 32 }

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new(null));
}

/// <summary>One row of the message list.</summary>
public sealed partial class Msg : Notify
{
    public long Id { get; init; }
    public long Folder { get; set; }
    public long Uid { get; set; }
    public string MessageId { get; init; } = "";
    public string Thread { get; init; } = "";
    string subject = "", fromName = "", fromAddr = "", to = "", cc = "", preview = "";
    public string Subject { get { Load(); return subject; } init => subject = value; }
    public string FromName { get { Load(); return fromName; } init => fromName = value; }
    public string FromAddr { get { Load(); return fromAddr; } init => fromAddr = value; }
    public string To { get { Load(); return to; } init => to = value; }
    public string Cc { get { Load(); return cc; } init => cc = value; }
    public DateTimeOffset Date { get; init; }
    public string Preview { get { Load(); return preview; } set => preview = value; }

    /// <summary>
    /// A row of a big list (Store.List with words: false), read with what the list sorts, groups and acts by and without
    /// its words: subject, people, preview and colour are read when first asked for, which is when the row is drawn.
    /// One query a row: what looks through a whole list for its words skips the wordless rows or asks the store instead.
    /// </summary>
    public bool Wordless { get; internal set; }

    void Load()
    {
        if (!Wordless) return;
        Wordless = false;
        if (Store.Message(Id) is not { } m) return;   // deleted meanwhile: an empty row until the list is read again
        (subject, fromName, fromAddr, to, cc, preview) = (m.subject, m.fromName, m.fromAddr, m.to, m.cc, m.preview);
        color = ColorRule.Of(this);
    }

    /// <summary>The same message read again for the list (<paramref name="n"/>): its preview and colour as they are now.</summary>
    public void Renew(Msg n)
    {
        if (n.Wordless) Wordless = true;   // read again when next drawn
        else { preview = n.preview; color = n.color; }
    }
    public bool HasAttachments { get; init; }
    public int Category { get; set; } = -1;
    bool pinned;
    public bool Pinned { get => pinned; set { pinned = value; Raise(); } }
    /// <summary>Set for a message waiting in the outbox (scheduled or in its Undo seconds); it has no row in the cache yet.</summary>
    public long OutboxId { get; init; }
    public DateTime? SnoozedUntil { get; init; }
    public long Size { get; init; }

    MF flags;
    public MF Flags { get => flags; set { flags = value; RaiseAll(); } }
    string tags = "";
    public string Tags { get => tags; set { tags = value; Raise(); Raise(nameof(TagList)); } }

    /// <summary>With conversations on, the list shows one row per conversation: its messages here, newest first (this one too).</summary>
    public List<Msg>? Members { get; set; }
    /// <summary>The list goes through several folders (a search, Unread, Starred): each row says which one its message is in.</summary>
    public bool ShowPlace { get; set; }
    /// <summary>The folder, for the row; a conversation's messages can be in more than one. Empty where the list is one folder's.</summary>
    public string Place => !ShowPlace ? "" : string.Join(", ", (Members ?? [this]).Select(m => m.Folder).Distinct().Select(Store.Folder).OfType<Store.FolderRow>().Select(f => f.Place).Distinct());
    public int Count => Members?.Count ?? 1;
    public string CountText => Count > 1 ? Count.ToString(CultureInfo.CurrentCulture) : "";
    public bool Unread => Members?.Any(x => !x.flags.HasFlag(MF.Seen)) ?? !flags.HasFlag(MF.Seen);
    public bool Flagged => Members?.Any(x => x.flags.HasFlag(MF.Flagged)) ?? flags.HasFlag(MF.Flagged);
    public bool Clip => Members?.Any(x => x.HasAttachments) ?? HasAttachments;
    public void Refresh() => RaiseAll();
    public bool Answered => flags.HasFlag(MF.Answered);
    public string Sender => FromName.Length > 0 ? FromName : FromAddr;
    // a logo shows the list behind it, so no coloured circle or initials under it
    public string Initials => Bimi.Logo(FromAddr, Verified) is null ? Html.Initials(Sender) : "";
    public string? AvatarColor => Bimi.Logo(FromAddr, Verified) is null ? Html.AvatarColor(FromAddr) : null;
    /// <summary>This mailbox's server saw DMARC pass for the sender's domain (Safety.DmarcPassed); set with the list.</summary>
    public bool Verified { get; set; }
    /// <summary>The sender's picture from their contact card, else, for verified mail, their company's logo (Bimi); null for initials.</summary>
    public string? AvatarPhoto => Avatars.Photo(FromAddr) ?? Bimi.Logo(FromAddr, Verified);
    public string ShownSubject => Subject.Length > 0 ? Subject : T("(no subject)");
    public string[] TagList => tags.Length == 0 ? [] : tags.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public string When
    {
        get
        {
            var d = Date.ToLocalTime();
            var now = DateTimeOffset.Now;
            if (d.Date == now.Date) return d.ToString("t", CultureInfo.CurrentCulture);
            if ((now.Date - d.Date).TotalDays < 7) return d.ToString("ddd", CultureInfo.CurrentCulture) + " " + d.ToString("t", CultureInfo.CurrentCulture);
            return d.Year == now.Year ? d.ToString("d MMM", CultureInfo.CurrentCulture) : d.ToString("d", CultureInfo.CurrentCulture);
        }
    }
}

/// <summary>A folder in the sidebar. Account roots and the unified views use the same class.</summary>
public sealed class AccountGroup
{
    public string Name { get; set; } = "";
    public List<string> Accounts { get; set; } = [];
}

public sealed class FolderNode : Notify
{
    public long Id { get; init; }           // 0 for an account root, negative for unified views
    public string AccountId { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";  // inbox sent drafts trash spam archive, or ""
    /// <summary>A tag's colour, drawn as a dot in the icon's place; empty for the rest.</summary>
    public string Color { get; init; } = "";
    public List<FolderNode> Children { get; } = [];
    bool expanded = true;
    public bool IsExpanded { get => expanded; set { if (expanded == value) return; expanded = value; Raise(); Folded?.Invoke(this); } }
    /// <summary>A folder was opened or closed in the sidebar, by the user or on the way to a selected folder.</summary>
    public static event Action<FolderNode>? Folded;
    /// <summary>What <see cref="Settings.Expanded"/> remembers it by: the path for real folders, the id for the rest.</summary>
    public string Key => Path.Length > 0 ? AccountId + "|" + Path : AccountId + "|#" + Id;

    int unread;
    public int Unread { get => unread; set { unread = value; Raise(); Raise(nameof(UnreadText)); } }
    public string UnreadText => unread > 0 ? unread.ToString(CultureInfo.CurrentCulture) : "";
    public string Icon => Role switch
    {
        "inbox" => "", "sent" => "", "drafts" => "", "trash" => "",
        "spam" => "", "archive" => "", "account" => "", "all" => "", "flagged" => "", "scheduled" => "", "snoozed" => "", "waiting" => "", "reminders" => "",
        "group" => "\uE716",
        _ => "",
    };
    public bool IsAccount => Role == "account";
    string status = "";
    /// <summary>Under an account: "Connecting…", "Offline", "Wrong password".</summary>
    public string Status { get => status; set { status = value; Raise(); Raise(nameof(Busy)); Raise(nameof(StatusLine)); } }
    bool statusError;
    public bool StatusError { get => statusError; set { statusError = value; Raise(); Raise(nameof(Busy)); Raise(nameof(StatusLine)); } }
    double? bar;
    /// <summary>Under an account while a long sync runs: how far it is, 0 to 1; -1 while the total isn't known; null for no bar.</summary>
    public double? Bar { get => bar; set { bar = value; Raise(); Raise(nameof(BarUnknown)); Raise(nameof(Busy)); Raise(nameof(StatusLine)); } }
    /// <summary>An ordinary check under way ("Checking for new messages…"): a turning icon beside the name, the words in its tooltip, no line of its own.</summary>
    public bool Busy => status.Length > 0 && !statusError && bar is null;
    /// <summary>What has a line under the name: a problem, or a long sync with its numbers and bar.</summary>
    public bool StatusLine => status.Length > 0 && !Busy;
    public bool BarUnknown => bar < 0;
}

/// <summary>A snippet inserted while writing (eM Client calls it Quick Text).</summary>
public sealed class QuickText
{
    public string Name { get; set; } = T("New quick text");
    public string Text { get; set; } = "";
}

/// <summary>Tags, Unread and Flagged are for colour rules (Tools.cs), which look at list rows; new mail has none of them yet.</summary>
public enum Field { From, To, Cc, AnyRecipient, Subject, Body, AnyText, HasAttachment, Size, Tags, Unread, Flagged }
public enum Op { Contains, NotContains, Is, IsNot, StartsWith, EndsWith, Regex, GreaterThan, LessThan }
/// <summary>Settings keep these by name; anything that kept the number relies on the order: new values go at the END.</summary>
public enum Act { Move, Copy, MarkRead, Flag, Tag, Delete, Spam, NotSpam, Stop, CronJob }

public sealed class Cond
{
    public Field Field { get; set; } = Field.From;
    public Op Op { get; set; } = Op.Contains;
    public string Value { get; set; } = "";
}

/// <summary>
/// A place in the menu a filter's folder is picked from: an account, then its folders nested as on the server. Value is
/// what the action keeps ("accountId|path"); null for what can't be chosen (an account, "[Gmail]").
/// </summary>
public sealed record FolderPick(string Name, string? Value, List<FolderPick> Children, string Account = "")
{
    /// <summary>The accounts in their order, each with its folders as a tree by <paramref name="delimiter"/> (of an account id).</summary>
    public static List<FolderPick> Tree(IEnumerable<(string Id, string Title)> accounts, IReadOnlyCollection<(string Account, string Path)> folders, Func<string, string> delimiter)
    {
        var roots = new List<FolderPick>();
        foreach (var (id, title) in accounts)
        {
            var root = new FolderPick(title, null, [], id);
            var delim = delimiter(id) is { Length: > 0 } d ? d : "/";
            var paths = folders.Where(f => f.Account == id).Select(f => f.Path).ToHashSet();
            foreach (var path in paths.OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase))
            {
                var at = root;
                var parts = path.Split(delim);
                for (int i = 0; i < parts.Length; i++)
                {
                    var upTo = string.Join(delim, parts[..(i + 1)]);
                    var value = paths.Contains(upTo) ? id + "|" + upTo : null;
                    var next = at.Children.FirstOrDefault(c => c.Name == parts[i] && c.Value == value);
                    if (next is null) at.Children.Add(next = new FolderPick(parts[i], value, [], id));
                    at = next;
                }
            }
            if (root.Children.Count > 0) roots.Add(root);
        }
        return roots;
    }
}

public sealed class RuleAction
{
    public Act Kind { get; set; } = Act.Move;
    /// <summary>Folder (as "accountId|path"), tag name, a Cron Labs job (name or id), or empty.</summary>
    public string Value { get; set; } = "";
}

/// <summary>A message filter, Thunderbird style: conditions, then actions, on new mail or when run by hand.</summary>
public sealed class Rule
{
    public string Name { get; set; } = T("New filter");
    public bool Enabled { get; set; } = true;
    public bool MatchAll { get; set; } = true;
    /// <summary>Null: every account.</summary>
    public string? AccountId { get; set; }
    public List<Cond> Conds { get; set; } = [];
    public List<RuleAction> Actions { get; set; } = [];
}

public sealed class Contact : Notify
{
    public long Id { get; set; }
    string name = "", email = "";
    public string Name { get => name; set { name = value; Raise(); Raise(nameof(Shown)); } }
    public string Email { get => email; set { email = value; Raise(); Raise(nameof(Shown)); } }
    public string Phone { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Company { get; set; } = "";
    /// <summary>The postal address as one text (vCard ADR's parts joined).</summary>
    public string Address { get; set; } = "";
    /// <summary>"1990-05-01", or "--05-01" without the year; "" for none.</summary>
    public string Birthday { get; set; } = "";
    /// <summary>Its labels (vCard CATEGORIES), comma-separated: Private, Company, or any other.</summary>
    public string Labels { get; set; } = "";
    public List<LabelDot> LabelDots => ContactLabels.Split(Labels).Select(l => new LabelDot(l, ContactLabels.Color(l))).ToList();
    public int Uses { get; set; }
    /// <summary>The address book it is in: "local" (this computer) or a CardDAV collection's id (<see cref="DavSync.AddressBooks"/>).</summary>
    public string Book { get; set; } = "local";
    // Sync bookkeeping (DavSync): the vCard's UID, where it is on the server, its version there, the card as the
    // server sent it (so fields Mail Labs doesn't show survive an edit), and whether a local change waits to go up.
    public string Uid { get; set; } = "";
    public string Href { get; set; } = "";
    public string ETag { get; set; } = "";
    public string Raw { get; set; } = "";
    public bool Dirty { get; set; }
    public string Shown => name.Length > 0 ? name : email;
    public string Initials => Html.Initials(Shown);
    public override string ToString() => name.Length > 0 ? $"{name} <{email}>" : email;
}

public sealed class CalEvent
{
    public long Id { get; set; }
    public string Uid { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "";
    public DateTime Start { get; set; }   // local time
    public DateTime End { get; set; }
    public bool AllDay { get; set; }
    public string Location { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Time => AllDay ? T("All day") : Start.ToString("t", CultureInfo.CurrentCulture);

    /// <summary>The calendar it is in: "local" (this computer) or a CalDAV collection's id (<see cref="DavSync.Calendars"/>).</summary>
    public string Calendar { get; set; } = "local";
    /// <summary>The calendar's colour (#RRGGBB), filled by <see cref="Store.Occurrences"/>; "" for the default.</summary>
    public string Color { get; set; } = "";
    /// <summary>RFC 5545 RRULE value ("FREQ=WEEKLY;BYDAY=MO,WE"); "" when it doesn't repeat. <see cref="Repeat"/> builds it.</summary>
    public string Rule { get; set; } = "";
    /// <summary>Occurrences left out of the series (EXDATE), by their local start.</summary>
    public List<DateTime> ExDates { get; set; } = [];
    /// <summary>The zone the series repeats in: "" local or floating time, "UTC", or a TZID. A weekly 9:00 stays 9:00 across summer time.</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>
    /// Set on one occurrence of a repeating event (from <see cref="Store.Occurrences"/>): the start it has in the series
    /// (RFC 5545 RECURRENCE-ID). Its <see cref="Id"/> is the series'. In <see cref="Overrides"/>: which occurrence it changes.
    /// </summary>
    public DateTime? OccurrenceStart { get; set; }
    /// <summary>Single occurrences changed on their own (moved, retitled); null when not loaded.</summary>
    public List<CalEvent>? Overrides { get; set; }
    // Sync bookkeeping (DavSync), as on Contact.
    public string Href { get; set; } = "";
    public string ETag { get; set; } = "";
    public string Raw { get; set; } = "";
    public bool Dirty { get; set; }

    /// <summary>Minutes before the start a reminder shows: null the default (15, an all-day event when its day starts), -1 none.</summary>
    public int? Alarm { get; set; }
    /// <summary>A meeting's organizer (an address); "" for an event without people invited.</summary>
    public string Organizer { get; set; } = "";
    public List<Attendee> Attendees { get; set; } = [];
    /// <summary>RFC 5546 SEQUENCE: goes up each time the organizer sends a changed invitation.</summary>
    public int Sequence { get; set; }
    /// <summary>The reminders offered, with <paramref name="current"/> among them (one set in another app stays as it is).</summary>
    public static List<(int Minutes, string Text)> AlarmChoices(int current)
    {
        var list = new[] { -1, 0, 5, 10, 15, 30, 60, 120, 1440, 2880, 10080 }.ToList();
        if (!list.Contains(current)) list.Add(current);
        return list.Order().Select(m => (m, m switch
        {
            -1 => T("No reminder"), 0 => T("At the start"),
            < 60 => N(m, "{0} minute before", "{0} minutes before"),
            _ when m % 1440 == 0 => N(m / 1440, "{0} day before", "{0} days before"),
            _ when m % 60 == 0 => N(m / 60, "{0} hour before", "{0} hours before"),
            _ => N(m, "{0} minute before", "{0} minutes before"),
        })).ToList();
    }
    public int AlarmOrDefault => Alarm ?? (AllDay ? 0 : 15);

    public DateTime RemindAt => Start.AddMinutes(-(Alarm ?? (AllDay ? 0 : 15)));

    public bool Repeats => Rule.Length > 0;
    public bool IsOccurrence => OccurrenceStart is not null;
    /// <summary>"Every 2 weeks on Mon, Wed"; "" when it doesn't repeat.</summary>
    public string RepeatText => Repeats ? Repeat.Summary(Rule, Start) : "";
    public CalEvent Clone() => (CalEvent)MemberwiseClone();
}

public sealed record LabelDot(string Name, string Color);

/// <summary>Contacts' labels: a few offered, each with its colour; any other a label has keeps one picked from its name.</summary>
public static class ContactLabels
{
    public static readonly string[] Standard = [/*T*/ "Private", /*T*/ "Company", /*T*/ "Organization", /*T*/ "Family", /*T*/ "Friends"];
    public static readonly string[] Palette = ["#1A7F37", "#0068D9", "#E08A00", "#D70015", "#8E44AD", "#00838F", "#9E7B00", "#C2185B"];

    public static string Color(string name)
    {
        int i = Array.FindIndex(Standard, s => T(s).Equals(name, StringComparison.OrdinalIgnoreCase) || s.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) return Palette[i];
        int h = 0;
        foreach (var ch in name.ToLowerInvariant()) h = h * 31 + ch;   // the same colour every run, unlike string.GetHashCode
        return Palette[(int)((uint)h % Palette.Length)];
    }

    public static List<string> Split(string labels) =>
        labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public static string Join(IEnumerable<string> labels) => string.Join(",", labels.Select(l => l.Replace(",", " ").Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>Someone invited to a meeting: Status is the iCalendar PARTSTAT (NEEDS-ACTION, ACCEPTED, TENTATIVE, DECLINED).</summary>
public sealed record Attendee(string Email, string Name, string Status)
{
    public string Shown => Name.Length > 0 ? Name : Email;
}

/// <summary>Thunderbird's five standard tags are IMAP keywords $label1…$label5; any other keyword is shown as it is.</summary>
public static class Tags
{
    public static readonly (string Key, string Name, string Color)[] Standard =
    [
        ("$label1", /*T*/ "Important", "#D70015"), ("$label2", /*T*/ "Work", "#E08A00"), ("$label3", /*T*/ "Personal", "#1A7F37"),
        ("$label4", /*T*/ "To Do", "#0068D9"), ("$label5", /*T*/ "Later", "#8E44AD"),
    ];
    public static string Name(string key) => Standard.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Name is { } n ? T(n) : key.TrimStart('$');
    public static string Color(string key) => Standard.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Color ?? "#6E6E73";

    /// <summary>The sidebar's Tags row (every tagged message) and, under it, each tag: ids -11 to -16.</summary>
    const long View = -11;
    public static bool IsView(long? id) => id <= View && id >= View - Standard.Length;
    public static FolderNode Node(Settings s)
    {
        var all = new FolderNode { Id = View, Name = T("Tags"), Role = "tags" };
        for (int i = 0; i < Standard.Length; i++) all.Children.Add(new FolderNode { Id = View - 1 - i, Name = T(Standard[i].Name), Role = "tag", Color = Standard[i].Color });
        all.IsExpanded = s.Expanded.GetValueOrDefault(all.Key, false);
        return all;
    }
    /// <summary>The search a view stands for.</summary>
    public static string Query(long id) => id == View ? "tag:*" : "tag:" + Standard[View - 1 - id].Key;

    /// <summary>
    /// tag: in a search, as SQL on messages m: a standard tag by its English or shown name without spaces ("tag:todo"),
    /// another one by its keyword, * for any of the standard ones. Null when it can't be a tag.
    /// </summary>
    public static string? Sql(string value)
    {
        static string Plain(string s) => new([.. Store.Fold(s).ToLowerInvariant().Where(char.IsLetterOrDigit)]);
        static string Has(string key) => $"instr(' '||lower(replace(m.tags,'$',''))||' ', ' {key} ')>0";
        if (value == "*") return "(m.tags<>'' AND (" + string.Join(" OR ", Standard.Select(t => Has(t.Key[1..]))) + "))";
        if (Plain(value) is { Length: > 0 } v && Standard.FirstOrDefault(t => Plain(t.Name) == v || Plain(T(t.Name)) == v).Key is { } key) value = key;
        value = value.TrimStart('$').ToLowerInvariant();
        return value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? $"(m.tags<>'' AND {Has(value)})" : null;   // nothing that could end the SQL string
    }
}

/// <summary>Why a compose window opened: a new message, an answer, a forward, or a draft (or an undone send) to finish.</summary>
public enum ComposeMode { New, Reply, ReplyAll, Forward, Draft }
