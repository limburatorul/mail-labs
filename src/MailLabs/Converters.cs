using System.Globalization;

namespace MailLabs;

/// <summary>Value converters the WPF windows bind through.</summary>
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

/// <summary>A colour rule's "#RRGGBB" as a brush, one per colour, so every row of the list shares it; null for none.</summary>
public sealed class ColorBrush : System.Windows.Data.IValueConverter
{
    public static readonly ColorBrush Instance = new();
    static readonly Dictionary<string, System.Windows.Media.Brush> made = [];
    public static System.Windows.Media.Brush? Of(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return null;
        if (made.TryGetValue(hex, out var b)) return b;
        try { b = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)); }
        catch (FormatException) { return null; }   // a colour typed by hand into settings.json
        b.Freeze();
        return made[hex] = b;
    }
    public object? Convert(object? value, Type t, object p, CultureInfo c) => Of(value as string);
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>An avatar file (Avatars.Photo) as a small brush filling the circle, decoded once per file; null for initials.</summary>
public sealed class AvatarBrush : System.Windows.Data.IValueConverter
{
    public static readonly AvatarBrush Instance = new();
    static readonly Dictionary<string, System.Windows.Media.TileBrush?> made = [];
    public object? Convert(object? value, Type t, object p, CultureInfo c)
    {
        if (value is not string file) return null;
        if (made.TryGetValue(file, out var b)) return b;
        try
        {
            if (file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))   // a company's logo (Bimi), already checked to draw nothing from outside
            {
                using var svg = new SharpVectors.Converters.FileSvgReader(new SharpVectors.Renderers.Wpf.WpfDrawingSettings { IncludeRuntime = false, TextAsGeometry = true });
                var drawing = svg.Read(file);
                b = drawing is null ? null : new System.Windows.Media.DrawingBrush(new System.Windows.Media.DrawingGroup { Children = {   // whole, on white, its corners inside the circle
                    new System.Windows.Media.GeometryDrawing(System.Windows.Media.Brushes.White, null, new System.Windows.Media.RectangleGeometry(new(0, 0, 100, 100))),
                    new System.Windows.Media.ImageDrawing(new System.Windows.Media.DrawingImage(drawing), new(20, 20, 60, 60)) } });
                b?.Freeze();
                return made[file] = b;
            }
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(file);
            img.DecodePixelWidth = 96;   // 32 px at 300 %
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.EndInit();
            b = new System.Windows.Media.ImageBrush(img) { Stretch = System.Windows.Media.Stretch.UniformToFill };
            if (file.EndsWith(".site.png", StringComparison.OrdinalIgnoreCase))   // a site's icon (Bimi): its mark, on white
            {
                var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(img, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                int w = bgra.PixelWidth, h = bgra.PixelHeight;
                var px = new byte[w * h * 4];
                bgra.CopyPixels(px, w * 4, 0);
                var (x, y, side) = Bimi.Mark(px, w, h);
                double k = 60 / side;   // the mark fills 60 of the circle's 100, so its corners stay inside
                b = new System.Windows.Media.DrawingBrush(new System.Windows.Media.DrawingGroup { ClipGeometry = new System.Windows.Media.RectangleGeometry(new(0, 0, 100, 100)), Children = {
                    new System.Windows.Media.GeometryDrawing(System.Windows.Media.Brushes.White, null, new System.Windows.Media.RectangleGeometry(new(0, 0, 100, 100))),
                    new System.Windows.Media.ImageDrawing(img, new(20 - x * k, 20 - y * k, w * k, h * k)) } });
            }
            b.Freeze();
        }
        catch (Exception e) when (e is System.IO.IOException or NotSupportedException or ArgumentException or System.Xml.XmlException or InvalidOperationException or FormatException)
        { b = null; }   // not a picture WPF reads: initials
        return made[file] = b;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>A folder row's icon, with the window's own views (Screener, Senders, Attachments, saved searches) added to the core's.</summary>
public sealed class FolderIcon : System.Windows.Data.IValueConverter
{
    public static readonly FolderIcon Instance = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => value is not FolderNode n ? "" : n.Role switch
    {
        "screener" => "", "senders" => "", "attachments" => "", "search" => "", "header" => "", _ => n.Icon,
    };
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>
/// A capsule's corner radius: half its shorter side (WPF draws a larger radius as an ellipse, not a capsule). One value
/// (the height of a button) or several (width and height of a scroll thumb, which may stand either way).
/// </summary>
public sealed class Capsule : System.Windows.Data.IValueConverter, System.Windows.Data.IMultiValueConverter
{
    public static readonly Capsule Instance = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => new System.Windows.CornerRadius(value is double h ? h / 2 : 0);
    public object Convert(object[] values, Type t, object p, CultureInfo c) =>
        new System.Windows.CornerRadius(values.OfType<double>().DefaultIfEmpty(0).Min() / 2);
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
    public object[] ConvertBack(object value, Type[] t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>
/// The page size a scroll bar's track is given, so its thumb is never shorter than <see cref="Min"/> pixels. WPF's Track
/// sizes the thumb from the page and the range alone and leaves its MinHeight out: with thousands of messages it was a
/// dot. Values: viewport size, minimum, maximum, the track's length.
/// </summary>
public sealed class ThumbPage : System.Windows.Data.IMultiValueConverter
{
    public static readonly ThumbPage Instance = new();
    public const double Min = 32;
    public object Convert(object[] values, Type t, object p, CultureInfo c)
    {
        if (values is not [double page, double min, double max, double length] || double.IsNaN(page)) return values.Length > 0 ? values[0] : 0.0;
        double range = max - min;
        if (range <= 0 || length <= Min * 1.5) return page;
        // thumb = length * page / (range + page)  ≥  Min   ⇔   page ≥ Min * range / (length - Min)
        return Math.Max(page, Min * range / (length - Min));
    }
    public object[] ConvertBack(object value, Type[] t, object p, CultureInfo c) => throw new NotSupportedException();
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

/// <summary><c>{local:T 'English text'}</c> in XAML: the text in the current language, read when the element is built. A new language restarts the app.</summary>
[System.Windows.Markup.MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : System.Windows.Markup.MarkupExtension
{
    public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider services) => Strings.T(Text);
}

/// <summary>For bound values that are the app's own English words (a view's name), shown translated.</summary>
public sealed class TConverter : System.Windows.Data.IValueConverter
{
    public static readonly TConverter Instance = new();
    public object? Convert(object? value, Type t, object p, CultureInfo c) => value is string s ? Strings.T(s) : value;
    public object? ConvertBack(object? value, Type t, object p, CultureInfo c) => value;
}
