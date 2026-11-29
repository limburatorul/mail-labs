using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Writing attachments to disk safely.</summary>
public static class Files
{
    public static string Safe(string name)
    {
        name = Path.GetFileName(name.Replace(':', '_'));   // keeps only the last part of "..\..\x" or "C:\x"
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim(' ', '.');
        return name.Length == 0 ? "attachment" : name.Length > 120 ? name[..120] : name;
    }

    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!; var stem = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        for (int i = 2; ; i++) { var p = Path.Combine(dir, $"{stem} ({i}){ext}"); if (!File.Exists(p)) return p; }
    }

    public static void Save(MimeEntity part, string file)
    {
        using (var f = File.Create(file))
        {
            if (part is MimePart { Content: { } c }) c.DecodeTo(f);
            else if (part is MessagePart { Message: { } m }) m.WriteTo(f);
        }
        // Mark it as downloaded from the internet, like a browser does: Windows then warns before running it and Office opens it in Protected View.
        // Windows only: the mark is an NTFS stream; elsewhere "name:Zone.Identifier" would be a second file beside the attachment.
        if (!OperatingSystem.IsWindows()) return;
        try { File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (IOException) { }   // FAT/exFAT drives have no place for the mark
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => T("{0} B", bytes),
        < 1024 * 1024 => T("{0:0} KB", bytes / 1024.0),
        _ => T("{0:0.0} MB", bytes / 1024.0 / 1024.0),
    };
}
