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
