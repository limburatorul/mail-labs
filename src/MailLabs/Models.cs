using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailLabs;

public enum Sec { Ssl, StartTls, None }

/// <summary>A mail account. "local" holds folders that live only on this computer (POP mail, imported mbox).</summary>
public sealed class Account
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
    public string Signature { get; set; } = "";
    /// <summary>The password, encrypted with Windows (DPAPI) for this Windows user only.</summary>
    public string? Secret { get; set; }

    [JsonIgnore]
    public string? Password
    {
        get
        {
            if (Secret is null) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret), null, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }   // copied from another Windows user: ask again
        }
        set => Secret = string.IsNullOrEmpty(value) ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    [JsonIgnore] public string Title => Name.Length > 0 ? Name : Email;
    [JsonIgnore] public string Where => Kind == "local" ? "On this computer" : $"{Kind.ToUpperInvariant()} · {InHost}";
}

/// <summary>What Mail Labs remembers between runs, next to the other Protagonist Labs apps.</summary>
public sealed class Settings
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
    public List<QuickText> Templates { get; set; } = [new() { Name = "Thanks", Text = "Thank you, I'll get back to you soon." }];
    /// <summary>One of Theme.All's keys; "system" follows Windows' light or dark.</summary>
    public string Theme { get; set; } = "system";
    public bool SpamFilter { get; set; } = true;
    /// <summary>Messages scoring above this go to Spam (0..100), like Thunderbird's junk threshold.</summary>
    public int SpamThreshold { get; set; } = 90;
    public int SyncMinutes { get; set; } = 5;
    public double SidebarWidth { get; set; } = 250;
    public double ListWidth { get; set; } = 400;

    /// <summary>MAILLABS_DATA points a test run somewhere else, so trying things out never touches the real mail.</summary>
    public static readonly string Folder = Environment.GetEnvironmentVariable("MAILLABS_DATA") is { Length: > 0 } dir ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProtagonistLabs", "Mail Labs");
    static readonly string File_ = Path.Combine(Folder, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_), Json) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }   // first run, or a damaged file: start clean
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var tmp = File_ + ".tmp";   // write then swap: a crash mid-save never leaves half a settings file
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, File_, overwrite: true);
    }
}

[Flags]
public enum MF { None = 0, Seen = 1, Flagged = 2, Answered = 4, Deleted = 8, Draft = 16, Forwarded = 32 }

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new(null));
}

/// <summary>One row of the message list.</summary>
public sealed class Msg : Notify
{
    public long Id { get; init; }
    public long Folder { get; set; }
    public long Uid { get; set; }
    public string MessageId { get; init; } = "";
    public string Thread { get; init; } = "";
    public string Subject { get; init; } = "";
    public string FromName { get; init; } = "";
    public string FromAddr { get; init; } = "";
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    public DateTimeOffset Date { get; init; }
    public string Preview { get; set; } = "";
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
    public int Count => Members?.Count ?? 1;
    public string CountText => Count > 1 ? Count.ToString(CultureInfo.CurrentCulture) : "";
    public bool Unread => Members?.Any(x => !x.flags.HasFlag(MF.Seen)) ?? !flags.HasFlag(MF.Seen);
    public bool Flagged => Members?.Any(x => x.flags.HasFlag(MF.Flagged)) ?? flags.HasFlag(MF.Flagged);
    public bool Clip => Members?.Any(x => x.HasAttachments) ?? HasAttachments;
    public void Refresh() => RaiseAll();
    public bool Answered => flags.HasFlag(MF.Answered);
    public string Sender => FromName.Length > 0 ? FromName : FromAddr;
    public string ShownSubject => Subject.Length > 0 ? Subject : "(no subject)";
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
public sealed class FolderNode : Notify
{
    public long Id { get; init; }           // 0 for an account root, negative for unified views
    public string AccountId { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";  // inbox sent drafts trash spam archive, or ""
    public List<FolderNode> Children { get; } = [];
    public bool IsExpanded { get; set; } = true;

    int unread;
    public int Unread { get => unread; set { unread = value; Raise(); Raise(nameof(UnreadText)); } }
    public string UnreadText => unread > 0 ? unread.ToString(CultureInfo.CurrentCulture) : "";
    public string Icon => Role switch
    {
        "inbox" => "", "sent" => "", "drafts" => "", "trash" => "",
        "spam" => "", "archive" => "", "account" => "", "all" => "", "flagged" => "", "scheduled" => "", "snoozed" => "", "waiting" => "",
        _ => "",
    };
    public bool IsAccount => Role == "account";
    string status = "";
    /// <summary>Under an account: "Connecting…", "Offline", "Wrong password".</summary>
    public string Status { get => status; set { status = value; Raise(); } }
    bool statusError;
    public bool StatusError { get => statusError; set { statusError = value; Raise(); } }
}

/// <summary>A snippet inserted while writing (eM Client calls it Quick Text).</summary>
public sealed class QuickText
{
    public string Name { get; set; } = "New quick text";
    public string Text { get; set; } = "";
}

public enum Field { From, To, Cc, AnyRecipient, Subject, Body, AnyText, HasAttachment, Size }
public enum Op { Contains, NotContains, Is, IsNot, StartsWith, EndsWith, Regex, GreaterThan, LessThan }
public enum Act { Move, Copy, MarkRead, Flag, Tag, Delete, Spam, NotSpam, Stop }

public sealed class Cond
{
    public Field Field { get; set; } = Field.From;
    public Op Op { get; set; } = Op.Contains;
    public string Value { get; set; } = "";
}

public sealed class RuleAction
{
    public Act Kind { get; set; } = Act.Move;
    /// <summary>Folder (as "accountId|path"), tag name, or empty.</summary>
    public string Value { get; set; } = "";
}

/// <summary>A message filter, Thunderbird style: conditions, then actions, on new mail or when run by hand.</summary>
public sealed class Rule
{
    public string Name { get; set; } = "New filter";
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
    public int Uses { get; set; }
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
    public string Time => AllDay ? "All day" : Start.ToString("t", CultureInfo.CurrentCulture);
}

/// <summary>Thunderbird's five standard tags are IMAP keywords $label1…$label5; any other keyword is shown as it is.</summary>
public static class Tags
{
    public static readonly (string Key, string Name, string Color)[] Standard =
    [
        ("$label1", "Important", "#D70015"), ("$label2", "Work", "#E08A00"), ("$label3", "Personal", "#1A7F37"),
        ("$label4", "To Do", "#0068D9"), ("$label5", "Later", "#8E44AD"),
    ];
    public static string Name(string key) => Standard.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Name ?? key.TrimStart('$');
    public static string Color(string key) => Standard.FirstOrDefault(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Color ?? "#6E6E73";
}

public sealed class TagName : System.Windows.Data.IValueConverter
{
    public static readonly TagName Instance = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => Tags.Name(value as string ?? "");
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class TagBrush : System.Windows.Data.IValueConverter
{
    public static readonly TagBrush Instance = new();
    public object Convert(object value, Type t, object p, CultureInfo c) =>
        new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Tags.Color(value as string ?? "")));
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Visible when the value is there (the conversation count badge).</summary>
public sealed class NotNull : System.Windows.Data.IValueConverter
{
    public static readonly NotNull Instance = new();
    public object Convert(object? value, Type t, object p, CultureInfo c) => value is null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class NotConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is not true;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => value is not true;
}
