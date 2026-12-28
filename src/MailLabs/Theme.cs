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
    public static Palette[] All => Palette.With(S.CustomTheme);

    public static Palette Current { get; private set; } = Palette.All[1];
    public static event Action? Changed;
    static bool listening;
    static Settings? settings;
    static Settings S => settings ?? Mailer.S;
    /// <summary>The settings the theme reads (own theme, backdrop), before <see cref="Mailer.Start"/> has them.</summary>
    public static void Use(Settings s) => settings = s;
    public static readonly bool Mica = Environment.OSVersion.Version.Build >= 22621;   // DWMWA_SYSTEMBACKDROP_TYPE arrived in 22H2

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
                    if (e.Category == UserPreferenceCategory.General && S.Theme == "system")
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
        B("AccentPressed", Mix(accent, Colors.Black, 0.14));
        B("AccentTint", WithAlpha(accent, (byte)(t.Dark ? 0x47 : 0x26)));
        B("AccentTintHover", WithAlpha(accent, (byte)(t.Dark ? 0x5C : 0x38)));
        B("AccentText", Shade(t.Dark ? 0.35 : 0.25));
        B("FocusBrush", WithAlpha(t.Dark ? Mix(accent, Colors.White, 0.25) : accent, 0xB3));
        B("Ground", ground);
        if (t.Sky is { } sky)
            r["Ground"] = Frozen(new LinearGradientBrush(C(sky), ground, 90));
        // The main window's ground lets Windows 11's acrylic through (sidebar and the gaps between cards), tinted with the theme.
        ApplyGlass();
        A("FolderLabel", FolderLabel.Of(S)); A("FolderLabelInk", FolderLabel.Ink);
        B("Glass", card);
        B("ReaderCard", card);
        if (t.Dark)
        {
            A("Text0", "#F5F5F7"); A("Text1", "#CCFFFFFF"); A("Text2", "#99FFFFFF"); A("Hairline", "#1AFFFFFF"); A("Muted", "#66FFFFFF");
            A("RowHover", "#0FFFFFFF"); A("Well", "#14FFFFFF"); A("Capsule", "#14FFFFFF"); A("CapsuleHover", "#29FFFFFF");
            A("HoverFill", "#1FFFFFFF"); A("PressFill", "#33FFFFFF"); A("PillHover", "#29FFFFFF"); A("HoverRing", "#40FFFFFF");
            B("GlassStrong", Mix(card, Colors.White, 0.07)); B("Raised", Mix(card, Colors.White, 0.2)); A("ShadowRing", "#59000000");
            A("ScrollThumb", "#59FFFFFF"); A("ScrollThumbHover", "#8CFFFFFF");
            A("Danger", "#FF6B63"); A("DangerTint", "#29FF6B63"); A("Success", "#32D74B"); A("Amber", "#FFB340"); A("AmberTint", "#24FFB340"); A("Star", "#FFB340");
        }
        else
        {
            A("Text0", "#1D1D1F"); A("Text1", "#BD000000"); A("Text2", "#99000000"); A("Hairline", "#17000000"); A("Muted", "#5C000000");
            A("RowHover", "#0A000000"); A("Well", "#0F000000"); A("Capsule", "#0F000000"); A("CapsuleHover", "#1A000000");
            A("HoverFill", "#14000000"); A("PressFill", "#24000000"); A("PillHover", "#1A000000"); A("HoverRing", "#29000000");
            A("GlassStrong", "#FFFFFFFF"); A("Raised", "#FFFFFFFF"); A("ShadowRing", "#0F000000");
            A("ScrollThumb", "#4D000000"); A("ScrollThumbHover", "#80000000");
            A("Danger", "#D70015"); A("DangerTint", "#17D70015"); A("Success", "#1A7F37"); A("Amber", "#A05A00"); A("AmberTint", "#1FE0A000"); A("Star", "#E08A00");
        }
        // Card edge: light catching the top of the surface; on dark grounds it is what separates a card from the window.
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        edge.GradientStops.Add(new GradientStop(C(t.Dark ? "#24FFFFFF" : "#00FFFFFF"), 0));
        edge.GradientStops.Add(new GradientStop(C(t.Dark ? "#0DFFFFFF" : "#00FFFFFF"), 1));
        r["GlassEdge"] = Frozen(edge);

        // Elevation (docs/design.md): a wide, soft ambient shadow plus a tight contact shadow, both black. Level 1: cards on
        // the window. Level 2: floating chrome (popups, menus, the undo capsule). Level 3: dialogs. Black on a dark ground needs
        // more opacity to read at all, so dark themes use stronger values and lean on the edge light.
        double strength = t.Dark ? 3.6 : 1;
        void Shadow(string name, double blur, double depth, double opacity) =>
            r[name] = Frozen(new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = blur, ShadowDepth = depth, Direction = 270, Color = Colors.Black, Opacity = Math.Min(opacity * strength, 0.6),
                RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance,
            });
        // Cards: a short, denser shadow (blur 16, 5 down): it reads as lift and stays within the 12 px between cards, so two
        // cards' shadows barely meet and the gap doesn't darken; the views keep 18 px below for it (MainWindow.xaml).
        Shadow("Ambient1", 16, 5, 0.17); Shadow("Contact1", 3, 1, 0.12);
        Shadow("Ambient2", 36, 12, 0.12); Shadow("Contact2", 5, 1, 0.10);
        Shadow("Ambient3", 56, 20, 0.16); Shadow("Contact3", 8, 2, 0.12);
        Shadow("AmbientLift", 8, 2, 0.10);   // the raised segment of a segmented control, with Contact1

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
        // Fluent's text boxes and combo boxes in the same shape as ours: radius 6, a quiet hairline all round, the accent
        // all round when focused (Fluent's default is a darker bottom line, a Windows tell).
        r["ControlCornerRadius"] = new CornerRadius(6);   // our buttons, chips and segments take it from here too
        r["OverlayCornerRadius"] = new CornerRadius(12);
        var field = C(t.Dark ? "#29FFFFFF" : "#21000000");
        foreach (var k in new[] { "TextControlElevationBorderBrush", "ControlElevationBorderBrush", "CircleElevationBorderBrush" }) B(k, field);
        B("TextControlElevationBorderFocusedBrush", accent); B("TextControlBorderBrushFocused", accent);
        r["TextControlBorderThemeThicknessFocused"] = new Thickness(1);   // the same 1 px edge, in the accent
        Changed?.Invoke();
    }

    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    /// <summary>Only the main window's ground over the backdrop: the settings sliders call it on every move, without rebuilding the theme.</summary>
    public static void ApplyGlass()
    {
        var t = Current; var r = Application.Current.Resources; var s = S; Color ground = C(t.Ground);
        byte see = (byte)Math.Round(255 * (1 - Math.Clamp(s.Transparency, 0, 90) / 100.0));
        double lit = Math.Clamp(s.GlassBrightness, -100, 100) / 100.0;
        Color Glassy(Color c) => WithAlpha(Mix(c, lit < 0 ? Colors.Black : Colors.White, Math.Abs(lit)), see);
        r["GroundGlass"] = !Mica || s.Backdrop == 1 ? r["Ground"] : t.Sky is { } sky
            ? Frozen(new LinearGradientBrush(Glassy(C(sky)), Glassy(ground), 90))
            : Frozen(new SolidColorBrush(Glassy(ground)));
    }

    static Color Mix(Color a, Color b, double by) =>
        Color.FromArgb(a.A, (byte)(a.R + (b.R - a.R) * by), (byte)(a.G + (b.G - a.G) * by), (byte)(a.B + (b.B - a.B) * by));
    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>A small picture of the theme for the picker: its ground, a card, and the accent.</summary>
    public static FrameworkElement Swatch(Palette p)
    {
        var t = p.Key == "system" ? (WindowsIsDark() ? All[2] : All[1]) : p;
        var g = new System.Windows.Controls.Grid { Width = 112, Height = 64 };
        g.Children.Add(new System.Windows.Controls.Border { CornerRadius = new CornerRadius(10), Background = t.Sky is { } sky ? new LinearGradientBrush(C(sky), C(t.Ground), 90) : new SolidColorBrush(C(t.Ground)) });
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
