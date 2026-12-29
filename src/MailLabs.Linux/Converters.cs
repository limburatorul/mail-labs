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
        "archive" => Icons.Archive, "account" => Icons.Person, "group" => Icons.People, "all" => Icons.AllMail, "flagged" => Icons.Star,
        "scheduled" => Icons.Scheduled, "snoozed" => Icons.Snooze, "waiting" => Icons.Waiting, "reminders" => Icons.Bell, "screener" => Icons.Screener,
        "senders" => Icons.People, "attachments" => Icons.Attach, "searches" => Icons.Search, "search" => Icons.SavedSearch, "tags" => Icons.Tag, "tag" => "", _ => Icons.Folder,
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

    /// <summary>An avatar file (Avatars.Photo) filling the circle, decoded once per file at 96 px; null for initials.</summary>
    public static readonly IValueConverter AvatarBrush = new FuncValueConverter<string?, IBrush?>(file =>
    {
        if (file is null) return null;
        if (avatars.TryGetValue(file, out var b)) return b;
        try
        {
            // a company's logo (Bimi), already checked to draw nothing from outside: drawn once into a PNG beside it
            var picture = file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? Svg.ToPng(file, 96) : file;
            if (picture is null) return avatars[file] = null;
            using var s = File.OpenRead(picture);
            var bmp = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(s, 96);
            if (picture == file && !file.EndsWith(".site.png", StringComparison.OrdinalIgnoreCase)) b = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
            else   // a company's logo or site icon (Bimi): its whole mark, on nothing (an empty square keeps its place)
            {
                int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height;
                var px = new byte[w * h * 4];
                var buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(px.Length);
                try { bmp.CopyPixels(new PixelRect(0, 0, w, h), buf, px.Length, w * 4); System.Runtime.InteropServices.Marshal.Copy(buf, px, 0, px.Length); }
                finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
                var (x, y, side) = Bimi.Mark(px, w, h);
                double k = 70 / side;   // the mark, its own margins cut, as big as fits whole in the circle
                b = new DrawingBrush(new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, 100, 100)), Children = {
                    new GeometryDrawing { Geometry = new RectangleGeometry(new Rect(0, 0, 100, 100)) },
                    new ImageDrawing { ImageSource = bmp, Rect = new Rect(15 - x * k, 15 - y * k, w * k, h * k) } } });
            }
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException) { b = null; }   // not a picture it reads: initials
        return avatars[file] = b;
    });
    static readonly Dictionary<string, IBrush?> avatars = [];

    /// <summary>An event's calendar colour (data), shown as a dot; the accent for a calendar without one.</summary>
    public static readonly IValueConverter CalendarColor = new FuncValueConverter<string?, IBrush?>(c => Dialogs.CalendarBrush(c ?? ""));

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
