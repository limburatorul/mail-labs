using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using MimeKit;

namespace MailLabs;

public sealed record AttachmentItem(string Label, MimeEntity Part)
{
    public string FileName => Files.Safe((Part as MimePart)?.FileName ?? ((Part as MessagePart)?.Message?.Subject is { } s ? s + ".eml" : "attachment"));
}

/// <summary>What WPF did with DataTriggers: a value in, a weight, a glyph or a theme brush out.</summary>
static class Conv
{
    static IBrush? Res(string key) => Application.Current?.FindResource(Application.Current.ActualThemeVariant, key) as IBrush;

    public static readonly IValueConverter Bold = new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.SemiBold : FontWeight.Normal);

    public static readonly IValueConverter FolderGlyph = new FuncValueConverter<string?, string>(role => role switch
    {
        "inbox" => Icons.Inbox, "sent" => Icons.Send, "drafts" => Icons.Drafts, "trash" => Icons.Delete, "spam" => Icons.Spam,
        "archive" => Icons.Archive, "account" => Icons.Person, "all" => Icons.AllMail, "flagged" => Icons.Star,
        "scheduled" => Icons.Scheduled, "snoozed" => Icons.Snooze, "waiting" => Icons.Waiting, "screener" => Icons.Screener,
        "senders" => Icons.People, "attachments" => Icons.Attach, "searches" => Icons.Search, "search" => Icons.SavedSearch, _ => Icons.Folder,
    });

    public static readonly IValueConverter FileName = new FuncValueConverter<string?, string>(p => Path.GetFileName(p ?? ""));
    public static readonly IValueConverter FileSize = new FuncValueConverter<long, string>(b => b > 0 ? Files.Size(b) : "");
    public static readonly IValueConverter Day = new FuncValueConverter<DateTimeOffset, string>(d => d.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
    public static readonly IValueConverter KindGlyph = new FuncValueConverter<AttachmentKind, string>(k => k switch
    {
        AttachmentKind.Image => Icons.Image, AttachmentKind.Pdf => Icons.Pdf, AttachmentKind.Document => Icons.Document, AttachmentKind.Archive => Icons.Zip, _ => Icons.Attach,
    });

    /// <summary>A colour rule's "#RRGGBB" (data, not theme), or nothing.</summary>
    public static readonly IValueConverter RuleColor = new FuncValueConverter<string?, IBrush?>(c => c is not null && Color.TryParse(c, out var col) ? new SolidColorBrush(col) : null);

    // An event in the calendar's colour (data): a tint of it behind, a bar of it at the start. Without one, the accent.
    public static IBrush? EventTint(string color) => Color.TryParse(color, out var c) ? new SolidColorBrush(Color.FromArgb((byte)(AppTheme.Current.Dark ? 0x40 : 0x29), c.R, c.G, c.B)) : Res("AccentTint");
    public static IBrush? EventText(string color) => Res(Color.TryParse(color, out _) ? "Text0" : "AccentText");
    public static readonly IValueConverter EventTintOf = new FuncValueConverter<string?, IBrush?>(c => EventTint(c ?? ""));
    public static readonly IValueConverter EventTextOf = new FuncValueConverter<string?, IBrush?>(c => EventText(c ?? ""));
    public static readonly IValueConverter EventBarOf = new FuncValueConverter<string?, IBrush?>(c => Dialogs.CalendarBrush(c ?? ""));

    public static readonly IValueConverter StatusBrush =new FuncValueConverter<bool, IBrush?>(error => Res(error ? "Danger" : "Text2"));
    public static readonly IValueConverter OverdueBack = new FuncValueConverter<bool, IBrush?>(o => Res(o ? "DangerTint" : "Well"));
    public static readonly IValueConverter OverdueFore = new FuncValueConverter<bool, IBrush?>(o => Res(o ? "Danger" : "Text1"));
    public static readonly IValueConverter DoneFore = new FuncValueConverter<bool, IBrush?>(d => Res(d ? "Text2" : "Text0"));
    public static readonly IValueConverter DoneStrike = new FuncValueConverter<bool, TextDecorationCollection?>(d => d ? TextDecorations.Strikethrough : null);
}

public sealed class TagName : IValueConverter
{
    public static readonly TagName Instance = new();
    public object Convert(object? value, Type t, object? p, CultureInfo c) => Tags.Name(value as string ?? "");
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class TagBrush : IValueConverter
{
    public static readonly TagBrush Instance = new();
    public object Convert(object? value, Type t, object? p, CultureInfo c) => new SolidColorBrush(Color.Parse(Tags.Color(value as string ?? "")));
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary><c>{local:T 'English text'}</c> in XAML: the text in the current language, read when the element is built. A new language restarts the app.</summary>
public sealed class TExtension(string text) : Avalonia.Markup.Xaml.MarkupExtension
{
    public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider services) => Strings.T(Text);
}

/// <summary>For bound values that are the app's own English words (a view's name), shown translated.</summary>
public sealed class TConverter : IValueConverter
{
    public static readonly TConverter Instance = new();
    public object? Convert(object? value, Type t, object? p, CultureInfo c) => value is string s ? Strings.T(s) : value;
    public object? ConvertBack(object? value, Type t, object? p, CultureInfo c) => value;
}
