using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace MailLabs;

/// <summary>
/// The same themes as on Windows (<see cref="Palette"/>), applied to Avalonia's resources with the same names the
/// windows use as DynamicResource, so switching is live. "Follow the system" reads the desktop's light/dark setting
/// (the freedesktop appearance portal, through Avalonia) and follows it when it changes.
/// </summary>
static class AppTheme
{
    public static Palette Current { get; private set; } = Palette.All[1];
    public static event Action? Changed;
    static bool listening;

    static bool SystemIsDark() => Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark;

    public static void Apply(string key)
    {
        var app = Application.Current!;
        var t = Palette.With(App.S.CustomTheme).FirstOrDefault(x => x.Key == key) ?? Palette.All[0];
        if (t.Key == "system")
        {
            t = SystemIsDark() ? Palette.All[2] : Palette.All[1];
            if (!listening && app.PlatformSettings is { } ps)
            {
                listening = true;
                ps.ColorValuesChanged += (_, _) => { if (Mailer.S.Theme == "system") Avalonia.Threading.Dispatcher.UIThread.Post(() => Apply("system")); };
            }
        }
        Current = t;
        app.RequestedThemeVariant = t.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var r = app.Resources;
        Color accent = C(t.Accent), ground = C(t.Ground), card = C(t.Card);
        Color Shade(double by) => Mix(accent, t.Dark ? Colors.White : Colors.Black, by);
        void B(string name, Color c) => r[name] = new SolidColorBrush(c);
        void A(string name, string hex) => B(name, C(hex));

        // The tokens of docs/design.md, the same values as the Windows app's Theme.cs.
        B("Accent", accent);
        B("AccentHover", Mix(accent, Colors.White, 0.12));
        B("AccentTint", WithAlpha(accent, (byte)(t.Dark ? 0x47 : 0x26)));
        B("AccentTintHover", WithAlpha(accent, (byte)(t.Dark ? 0x5C : 0x38)));
        B("AccentText", Shade(t.Dark ? 0.35 : 0.25));
        B("FocusBrush", WithAlpha(t.Dark ? Mix(accent, Colors.White, 0.25) : accent, 0xB3));
        r["Ground"] = GroundBrush(t);
        A("FolderLabel", FolderLabel.Of(App.S)); A("FolderLabelInk", FolderLabel.Ink);
        B("Glass", card);
        B("ReaderCard", card);
        if (t.Dark)
        {
            A("Text0", "#F5F5F7"); A("Text1", "#CCFFFFFF"); A("Text2", "#99FFFFFF"); A("Hairline", "#1AFFFFFF"); A("Muted", "#66FFFFFF");
            A("RowHover", "#0FFFFFFF"); A("Well", "#14FFFFFF"); A("Capsule", "#14FFFFFF"); A("CapsuleHover", "#29FFFFFF");
            A("HoverFill", "#1FFFFFFF"); A("PressFill", "#33FFFFFF");
            B("GlassStrong", Mix(card, Colors.White, 0.07)); B("Raised", Mix(card, Colors.White, 0.2)); A("ShadowRing", "#59000000");
            A("ScrollThumb", "#59FFFFFF"); A("ScrollThumbHover", "#8CFFFFFF"); A("Field", "#29FFFFFF");
            A("Danger", "#FF6B63"); A("DangerTint", "#29FF6B63"); A("Success", "#32D74B"); A("Amber", "#FFB340"); A("AmberTint", "#24FFB340"); A("Star", "#FFB340");
        }
        else
        {
            A("Text0", "#1D1D1F"); A("Text1", "#BD000000"); A("Text2", "#99000000"); A("Hairline", "#17000000"); A("Muted", "#5C000000");
            A("RowHover", "#0A000000"); A("Well", "#0F000000"); A("Capsule", "#0F000000"); A("CapsuleHover", "#1A000000");
            A("HoverFill", "#14000000"); A("PressFill", "#24000000");
            A("GlassStrong", "#FFFFFFFF"); A("Raised", "#FFFFFFFF"); A("ShadowRing", "#0F000000");
            A("ScrollThumb", "#4D000000"); A("ScrollThumbHover", "#80000000"); A("Field", "#21000000");
            A("Danger", "#D70015"); A("DangerTint", "#17D70015"); A("Success", "#1A7F37"); A("Amber", "#A05A00"); A("AmberTint", "#1FE0A000"); A("Star", "#E08A00");
        }
        // Card edge: light catching the top of the surface; on dark grounds it is what separates a card from the window.
        r["GlassEdge"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(C(t.Dark ? "#24FFFFFF" : "#00FFFFFF"), 0), new GradientStop(C(t.Dark ? "#0DFFFFFF" : "#00FFFFFF"), 1) },
        };

        // Elevation (docs/design.md): a 1 px ring, a tight contact shadow and a wide soft ambient one, black, straight down.
        // Avalonia draws BoxShadow under the Border alone, so the text on it is never rendered through an effect, and the
        // shadow is not redrawn when a list scrolls inside the card. Dark grounds need far more opacity for black to read.
        double strength = t.Dark ? 3.6 : 1;
        string Black(double opacity) => $"#{(int)Math.Round(Math.Min(opacity * strength, 0.6) * 255):X2}000000";
        string ring = t.Dark ? "#59000000" : "#0F000000";
        string Shadow(double blur, double depth, double opacity) => $"0 {depth} {blur} 0 {Black(opacity)}";
        r["Elevation1"] = BoxShadows.Parse($"0 0 0 1 {ring}, {Shadow(3, 1, 0.12)}, {Shadow(16, 5, 0.17)}");
        r["Elevation2"] = BoxShadows.Parse($"0 0 0 1 {ring}, {Shadow(5, 1, 0.10)}, {Shadow(36, 12, 0.12)}");
        r["Elevation3"] = BoxShadows.Parse($"0 0 0 1 {ring}, {Shadow(8, 2, 0.12)}, {Shadow(56, 20, 0.16)}");
        r["Lift"] = BoxShadows.Parse($"0 0 0 1 {ring}, {Shadow(3, 1, 0.10)}, {Shadow(8, 2, 0.10)}");   // the raised segment
        r["LiftAccent"] = BoxShadows.Parse(Shadow(8, 2, 0.10));   // a chip that is on: no ring around the accent

        // Fluent's own controls (text boxes, check boxes, combo boxes, selection) follow the accent too.
        r["SystemAccentColor"] = accent;
        for (int i = 1; i <= 3; i++)
        {
            r[$"SystemAccentColorLight{i}"] = Mix(accent, Colors.White, 0.15 * i);
            r[$"SystemAccentColorDark{i}"] = Mix(accent, Colors.Black, 0.15 * i);
        }
        // Text boxes and combo boxes as on Windows: a quiet hairline all round, the accent all round when focused (App.axaml),
        // and their drop-downs on the popup surface.
        var field = (IBrush)r["Field"]!;
        foreach (var k in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "ComboBoxBorderBrush", "ComboBoxBorderBrushPointerOver" }) r[k] = field;
        r["TextControlBorderBrushFocused"] = r["Accent"];
        r["ComboBoxDropDownBackground"] = r["GlassStrong"];
        r["SystemControlFocusVisualPrimaryBrush"] = r["FocusBrush"];   // the focus ring of every other control
        r["SystemControlFocusVisualSecondaryBrush"] = Brushes.Transparent;
        Changed?.Invoke();
    }

    public static Color C(string hex) => Color.Parse(hex);
    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    public static Color Mix(Color a, Color b, double by) =>
        Color.FromArgb(a.A, (byte)(a.R + (b.R - a.R) * by), (byte)(a.G + (b.G - a.G) * by), (byte)(a.B + (b.B - a.B) * by));

    /// <summary>The window's ground: a plain colour, or a gradient from the theme's sky at the top.</summary>
    public static IBrush GroundBrush(Palette t) => t.Sky is { } sky
        ? new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(C(sky), 0), new GradientStop(C(t.Ground), 1) },
        }
        : new SolidColorBrush(C(t.Ground));

    /// <summary>The palette "Follow the system" stands for right now.</summary>
    public static Palette Resolve(Palette p) => p.Key == "system" ? (SystemIsDark() ? Palette.All[2] : Palette.All[1]) : p;
}
