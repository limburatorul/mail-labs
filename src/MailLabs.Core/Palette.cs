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

/// <summary>The label with a message's folder on its row (Msg.Place): dark text on one of these bright colours, the same in every theme.</summary>
public static class FolderLabel
{
    public const string Ink = "#1D1D1F";
    /// <summary>The first is the one until another is chosen.</summary>
    public static readonly (string Hex, string Name)[] Colors =
    [
        ("#FFD60A", /*T*/ "Yellow"), ("#FF9A1F", /*T*/ "Orange"), ("#FF5A4F", /*T*/ "Red"), ("#FF5FB0", /*T*/ "Pink"), ("#B47CFF", /*T*/ "Purple"),
        ("#3DA5FF", /*T*/ "Blue"), ("#14D3C5", /*T*/ "Teal"), ("#3DDC5A", /*T*/ "Green"), ("#A9B0BA", /*T*/ "Gray"),
    ];
    /// <summary>The same colours as 0.20.9 and 0.20.10 saved them, paler: a choice made there is still that colour.</summary>
    static readonly string[] Paler = ["#FFE58A", "#FFC78A", "#FFB3AD", "#FFBFDC", "#DCC6FF", "#B5D8FF", "#A3E4E0", "#B5E8B0", "#D5D8DD"];
    /// <summary>The chosen colour; the first for none, or for one typed by hand into settings.json that isn't here.</summary>
    public static string Of(Settings s) => Colors.Where((c, i) => c.Hex == s.FolderLabelColor || Paler[i] == s.FolderLabelColor).Append(Colors[0]).First().Hex;
}

/// <summary>
/// A theme of the phone's app, light and dark. The first is the app's own look; iOS and Material are looks of their own, drawn
/// differently throughout (App.cs), and the four between are the colours of one more. Material's colours are Material Design 3's baseline.
/// </summary>
public sealed record PhoneTheme(string Key, string Name, PhoneTheme.Tones Light, PhoneTheme.Tones Dark)
{
    /// <summary>Accent: icons, dots and links; Button: a filled button, with OnButton written on it; Ground: the page; Pane: the drawer and menus; Chosen: under what is selected.</summary>
    public sealed record Tones(string Accent, string Button, string OnButton, string Ground, string Pane, string Text, string Muted, string Chosen);

    public static readonly PhoneTheme[] All =
    [
        new("", "Mail Labs", new("#0F6CBD", "#0F6CBD", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#000000", "#80848B", "#300F6CBD"),
                             new("#0F6CBD", "#0F6CBD", "#FFFFFF", "#000000", "#000000", "#FFFFFF", "#80848B", "#300F6CBD")),
        new("blue", T("Blue"), new("#0B63CE", "#0B63CE", "#FFFFFF", "#FFFFFF", "#F3F3F1", "#1F2021", "#64676B", "#DCE9FA"),
                               new("#6CABF7", "#1363C6", "#FFFFFF", "#17181A", "#101113", "#F1F2F2", "#9DA1A6", "#22364F")),
        new("teal", T("Teal"), new("#0A6775", "#0A6775", "#FFFFFF", "#FAFEFE", "#EBF4F6", "#18303A", "#526B75", "#D0E9EE"),
                               new("#66C0D0", "#0A6775", "#FFFFFF", "#121F25", "#0B1418", "#E4EFF2", "#90A7AF", "#1B3F49")),
        new("green", T("Green"), new("#2C6B43", "#2C6B43", "#FFFFFF", "#FCFDFB", "#F0F5EE", "#1F2F25", "#5B6C60", "#D6EADB"),
                                 new("#7CC796", "#2C6B43", "#FFFFFF", "#171F19", "#0F1611", "#E8F0E6", "#97A89B", "#23422E")),
        new("purple", T("Purple"), new("#75408A", "#75408A", "#FFFFFF", "#FDFBFE", "#F5F0F7", "#322536", "#705F76", "#EBDCF1"),
                                   new("#CE9BE0", "#75408A", "#FFFFFF", "#1F1722", "#161018", "#F1E8F4", "#AE9BB4", "#432C4D")),
        new("ios", "iOS", new("#0060C8", "#0060C8", "#FFFFFF", "#FFFFFF", "#F2F2F7", "#000000", "#636367", "#DCE9FB"),
                          new("#4DA3FF", "#0A6CDB", "#FFFFFF", "#000000", "#1C1C1E", "#FFFFFF", "#A0A0A7", "#1F3654")),
        new("material", "Material", new("#6750A4", "#6750A4", "#FFFFFF", "#FEF7FF", "#F7F2FA", "#1D1B20", "#49454F", "#E8DEF8"),
                                    new("#D0BCFF", "#D0BCFF", "#381E72", "#141218", "#211F26", "#E6E0E9", "#CAC4D0", "#4A4458")),
    ];
}
