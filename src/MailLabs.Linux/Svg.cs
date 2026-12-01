using System.Runtime.InteropServices;

namespace MailLabs;

/// <summary>
/// An SVG drawn into a PNG by gdk-pixbuf (its SVG loader is librsvg), which GTK, and so the reader's WebKitGTK, already
/// loads: nothing new to install. Without the SVG loader: null, and the avatar keeps its initials.
/// </summary>
static class Svg
{
    const string Pixbuf = "libgdk_pixbuf-2.0.so.0", GObject = "libgobject-2.0.so.0", GLib = "libglib-2.0.so.0";

    [DllImport(Pixbuf)] static extern IntPtr gdk_pixbuf_new_from_file_at_scale([MarshalAs(UnmanagedType.LPUTF8Str)] string file, int width, int height, int keepRatio, out IntPtr error);
    [DllImport(Pixbuf)] static extern int gdk_pixbuf_savev(IntPtr pixbuf, [MarshalAs(UnmanagedType.LPUTF8Str)] string file, [MarshalAs(UnmanagedType.LPUTF8Str)] string type, IntPtr keys, IntPtr values, out IntPtr error);
    [DllImport(GObject)] static extern void g_object_unref(IntPtr o);
    [DllImport(GLib)] static extern void g_error_free(IntPtr e);

    /// <summary>The PNG for <paramref name="svg"/> at <paramref name="size"/> px, made again when the SVG is newer; null when it can't be drawn.</summary>
    public static string? ToPng(string svg, int size)
    {
        var png = Path.ChangeExtension(svg, ".png");
        if (File.Exists(png) && File.GetLastWriteTimeUtc(png) >= File.GetLastWriteTimeUtc(svg)) return png;
        try
        {
            var pb = gdk_pixbuf_new_from_file_at_scale(svg, size, size, 1, out var err);
            if (err != IntPtr.Zero) g_error_free(err);
            if (pb == IntPtr.Zero) return null;
            try
            {
                bool ok = gdk_pixbuf_savev(pb, png, "png", IntPtr.Zero, IntPtr.Zero, out var saveErr) != 0;
                if (saveErr != IntPtr.Zero) g_error_free(saveErr);
                return ok ? png : null;
            }
            finally { g_object_unref(pb); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}
