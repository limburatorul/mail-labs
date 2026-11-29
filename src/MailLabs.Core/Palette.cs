using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// A colour theme in four values: dark or light, the accent, the window's ground and the cards on it. Each app derives the
/// rest (docs/design.md). Cards are opaque and lift off a slightly deeper ground: the shadow, not transparency, separates them.
/// </summary>
public sealed record Palette(string Key, string Name, bool Dark, string Accent, string Ground, string Card)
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
    ];
}
