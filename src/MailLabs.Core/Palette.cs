using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// A colour theme in four values: dark or light, the accent, the window's ground and the cards on it. Each app derives the
/// rest (docs/design.md). Cards are opaque and lift off a slightly deeper ground: the shadow, not transparency, separates them.
/// A theme with a Sky paints the ground as a gradient from it at the top down to Ground; text on the ground must read on both.
/// Product names are not translated.
/// </summary>
public sealed record Palette(string Key, string Name, bool Dark, string Accent, string Ground, string Card, string? Sky = null)
{
    public static readonly Palette[] All =
    [
        new("system", T("Follow the system"), false, "#0068D9", "#E8EBF0", "#FFFFFF"),
        new("light", T("Light"), false, "#0068D9", "#E8EBF0", "#FFFFFF"),
        new("dark", T("Dark"), true, "#3B8EF0", "#161618", "#28282B"),
        new("midnight", T("Midnight"), true, "#5E9EFF", "#0B1120", "#172036"),
        new("graphite", T("Graphite"), true, "#FF9F0A", "#1A1B1E", "#2A2B2F"),
        new("forest", T("Forest"), true, "#34C77B", "#0E1713", "#1A2922"),
        new("ocean", T("Ocean"), false, "#00808A", "#DCEAEB", "#FFFFFF"),
        new("rose", T("Rose"), false, "#C2185B", "#F1E3E7", "#FFFFFF"),
        new("lavender", T("Lavender"), false, "#6E56CF", "#E7E3F5", "#FFFFFF"),
        new("sand", T("Sand"), false, "#A86200", "#ECE5D9", "#FFFFFF"),
        new("win7", "Windows 7", false, "#1E6FC8", "#DCEAF8", "#F8FBFF", "#A7CDF0"),
        new("xp", "Windows XP", false, "#1F55C3", "#D3E0F6", "#FFFFFF", "#A2BEF0"),
        new("xp-olive", T("Windows XP olive"), false, "#56702A", "#E7EAD5", "#FFFFFF", "#BCC98E"),
        new("xp-silver", T("Windows XP silver"), false, "#4F5F80", "#E8E8EE", "#FFFFFF", "#BDBFCE"),
        new("office", "Office 2021", false, "#185ABD", "#F3F2F1", "#FFFFFF"),
        new("sepia", T("Sepia"), false, "#8A4B1E", "#E9DEC6", "#FBF6EA"),
        new("terminal", T("Terminal"), true, "#1B7F3C", "#050A06", "#0F1A12"),
        new("synthwave", T("Synthwave"), true, "#CC2299", "#140B24", "#1E1233", "#2E0F4A"),
        new("contrast", T("High contrast"), true, "#1F6FEB", "#000000", "#141414"),
    ];

    /// <summary>The built-in themes, then the user's own (Settings > Appearance) when there is one.</summary>
    public static Palette[] With(Palette? own) => own is null ? All : [.. All, own with { Key = "custom", Name = T("My theme") }];
}
