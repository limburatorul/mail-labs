using static MailLabs.Strings;

namespace MailLabs;

/// <summary>A colour theme in four values: dark or light, the accent, the window's ground and the cards on it. Each app derives the rest.</summary>
public sealed record Palette(string Key, string Name, bool Dark, string Accent, string Ground, string Card)
{
    public static readonly Palette[] All =
    [
        new("system", T("Follow the system"), false, "#0068D9", "#EEF1F6", "#B3FFFFFF"),
        new("light", T("Light"), false, "#0068D9", "#EEF1F6", "#B3FFFFFF"),
        new("dark", T("Dark"), true, "#3B8EF0", "#1C1C1E", "#D92C2C2E"),
        new("midnight", T("Midnight"), true, "#5E9EFF", "#0D1424", "#D9172036"),
        new("graphite", T("Graphite"), true, "#FF9F0A", "#1F2023", "#D92B2C30"),
        new("forest", T("Forest"), true, "#34C77B", "#111C17", "#D91B2A23"),
        new("ocean", T("Ocean"), false, "#00808A", "#E4F1F2", "#B3FFFFFF"),
        new("rose", T("Rose"), false, "#C2185B", "#F6EBEE", "#B3FFFFFF"),
        new("lavender", T("Lavender"), false, "#6E56CF", "#EEEBF8", "#B3FFFFFF"),
        new("sand", T("Sand"), false, "#A86200", "#F2EDE4", "#B3FFFFFF"),
    ];
}
