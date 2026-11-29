using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MailLabs;

/// <summary>
/// Applies a <see cref="Palette"/> to the WPF windows. Every other colour (text, hairlines, hover, tints) follows from
/// the palette's four, so a theme is one line. Switching is live: the windows use the brushes as DynamicResource.
/// Mail itself keeps its white page, as senders designed it.
/// </summary>
public static class Theme
{
    public static Palette[] All => Palette.All;

    public static Palette Current { get; private set; } = Palette.All[1];
    public static event Action? Changed;
    static bool listening;

    static bool WindowsIsDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    public static void Apply(string key)
    {
        var t = All.FirstOrDefault(x => x.Key == key) ?? All[0];
        if (t.Key == "system")
        {
            t = WindowsIsDark() ? All.First(x => x.Key == "dark") : All.First(x => x.Key == "light");
            if (!listening)
            {
                listening = true;
                SystemEvents.UserPreferenceChanged += (_, e) =>
                {
                    if (e.Category == UserPreferenceCategory.General && Mailer.S.Theme == "system")
                        Application.Current.Dispatcher.BeginInvoke(() => Apply("system"));
                };
            }
        }
        Current = t;
        var r = Application.Current.Resources;
#pragma warning disable WPF0001   // ThemeMode is marked experimental; it is how WPF's own Fluent controls switch light/dark
        Application.Current.ThemeMode = t.Dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001

        Color accent = C(t.Accent), ground = C(t.Ground), card = C(t.Card);
        Color Shade(double by) => Mix(accent, t.Dark ? Colors.White : Colors.Black, by);
        void B(string name, Color c) => r[name] = Frozen(new SolidColorBrush(c));
        void A(string name, string hex) => B(name, C(hex));

        B("Accent", accent);
        B("AccentHover", Mix(accent, Colors.White, 0.12));
        B("AccentTint", WithAlpha(accent, (byte)(t.Dark ? 0x40 : 0x29)));
        B("AccentText", Shade(t.Dark ? 0.35 : 0.25));
        B("Ground", ground);
        B("Glass", card);
        B("ReaderCard", t.Dark ? WithAlpha(card, 0xF2) : C("#E6FFFFFF"));
        if (t.Dark)
        {
            A("Text0", "#F2F2F7"); A("Text1", "#CCFFFFFF"); A("Text2", "#99FFFFFF"); A("Hairline", "#1FFFFFFF"); A("Muted", "#66FFFFFF");
            A("RowHover", "#14FFFFFF"); A("Well", "#14FFFFFF"); A("Capsule", "#1FFFFFFF"); A("CapsuleHover", "#33FFFFFF");
            A("HoverFill", "#24FFFFFF"); A("PressFill", "#36FFFFFF"); A("PillHover", "#3DFFFFFF"); A("HoverRing", "#40FFFFFF");
            B("GlassStrong", Mix(ground, Colors.White, 0.08)); A("ShadowRing", "#33000000");
            A("Danger", "#FF453A"); A("DangerTint", "#26FF453A"); A("Success", "#32D74B"); A("Amber", "#FFB340"); A("AmberTint", "#24FFB340");
        }
        else
        {
            A("Text0", "#1D1D1F"); A("Text1", "#BD000000"); A("Text2", "#99000000"); A("Hairline", "#1A000000"); A("Muted", "#5C000000");
            A("RowHover", "#0D000000"); A("Well", "#0F000000"); A("Capsule", "#C7FFFFFF"); A("CapsuleHover", "#F2FFFFFF");
            A("HoverFill", "#17000000"); A("PressFill", "#26000000"); A("PillHover", "#FFFFFFFF"); A("HoverRing", "#29000000");
            A("GlassStrong", "#FFF6F7FA"); A("ShadowRing", "#0D000000");
            A("Danger", "#D70015"); A("DangerTint", "#1AD70015"); A("Success", "#1A7F37"); A("Amber", "#A05A00"); A("AmberTint", "#1FE0A000");
        }
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        edge.GradientStops.Add(new GradientStop(C(t.Dark ? "#26FFFFFF" : "#F2FFFFFF"), 0));
        edge.GradientStops.Add(new GradientStop(C(t.Dark ? "#08FFFFFF" : "#66FFFFFF"), 1));
        r["GlassEdge"] = Frozen(edge);

        // Fluent's own controls (text boxes, check boxes, combo boxes) take the accent from these.
        r["SystemAccentColor"] = accent;
        for (int i = 1; i <= 3; i++)
        {
            r[$"SystemAccentColorLight{i}"] = Mix(accent, Colors.White, 0.15 * i);
            r[$"SystemAccentColorDark{i}"] = Mix(accent, Colors.Black, 0.15 * i);
        }
        r[SystemColors.AccentColorKey] = accent;
        r[SystemColors.AccentColorBrushKey] = Frozen(new SolidColorBrush(accent));
        foreach (var k in new[] { "AccentFillColorDefaultBrush", "AccentFillColorSelectedTextBackgroundBrush", "TextControlFocusedBorderBrush", "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked" })
            B(k, accent);
        B("AccentTextFillColorPrimaryBrush", Shade(0.3));
        Changed?.Invoke();
    }

    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    static Color Mix(Color a, Color b, double by) =>
        Color.FromArgb(a.A, (byte)(a.R + (b.R - a.R) * by), (byte)(a.G + (b.G - a.G) * by), (byte)(a.B + (b.B - a.B) * by));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>A small picture of the theme for the picker: its ground, a card, and the accent.</summary>
    public static FrameworkElement Swatch(Palette p)
    {
        var t = p.Key == "system" ? (WindowsIsDark() ? All[2] : All[1]) : p;
        var g = new System.Windows.Controls.Grid { Width = 112, Height = 64 };
        g.Children.Add(new System.Windows.Controls.Border { CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(C(t.Ground)) });
        g.Children.Add(new System.Windows.Controls.Border
        {
            CornerRadius = new CornerRadius(7), Margin = new Thickness(10, 10, 34, 10),
            Background = new SolidColorBrush(t.Dark ? Mix(C(t.Ground), Colors.White, 0.1) : Colors.White),
        });
        g.Children.Add(new System.Windows.Shapes.Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(C(t.Accent)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 10, 0) });
        if (p.Key == "system")
            g.Children.Add(new System.Windows.Controls.TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Foreground = new SolidColorBrush(t.Dark ? Colors.White : Colors.Black), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 10, 10) });
        return g;
    }
}
