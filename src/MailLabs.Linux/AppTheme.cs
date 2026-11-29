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
        var t = Palette.All.FirstOrDefault(x => x.Key == key) ?? Palette.All[0];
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
            A("Danger", "#D70015"); A("DangerTint", "#1AD70015"); A("Success", "#1A7F37"); A("Amber", "#A05A00"); A("AmberTint", "#14E08A00");
        }
        // Fluent's own controls (text boxes, check boxes, combo boxes, selection) follow the accent too.
        r["SystemAccentColor"] = accent;
        for (int i = 1; i <= 3; i++)
        {
            r[$"SystemAccentColorLight{i}"] = Mix(accent, Colors.White, 0.15 * i);
            r[$"SystemAccentColorDark{i}"] = Mix(accent, Colors.Black, 0.15 * i);
        }
        Changed?.Invoke();
    }

    public static Color C(string hex) => Color.Parse(hex);
    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    public static Color Mix(Color a, Color b, double by) =>
        Color.FromArgb(a.A, (byte)(a.R + (b.R - a.R) * by), (byte)(a.G + (b.G - a.G) * by), (byte)(a.B + (b.B - a.B) * by));

    /// <summary>The palette "Follow the system" stands for right now.</summary>
    public static Palette Resolve(Palette p) => p.Key == "system" ? (SystemIsDark() ? Palette.All[2] : Palette.All[1]) : p;
}
