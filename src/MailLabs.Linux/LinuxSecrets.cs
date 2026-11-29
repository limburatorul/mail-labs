using System.Runtime.InteropServices;

namespace MailLabs;

/// <summary>
/// Passwords in the desktop's keyring through libsecret (GNOME Keyring, KWallet, KeePassXC…), the way browsers keep
/// them on Linux. Settings only hold the word "keyring". The non-variadic libsecret calls are used (…v_sync with a
/// GHashTable), since .NET can't call C varargs portably. With no keyring running, a password lives for the session
/// only and is asked for again at the next start.
/// </summary>
static class LinuxSecrets
{
    const string Lib = "libsecret-1.so.0", GLib = "libglib-2.0.so.0";
    const string Token = "keyring";
    static readonly Dictionary<string, string> cache = [];   // a keyring call is a D-Bus round trip: once per account per run
    static readonly Lock gate = new();
    static IntPtr schema;

    [DllImport(Lib)] static extern int secret_password_storev_sync(IntPtr schema, IntPtr attributes, string collection, string label, string password, IntPtr cancellable, out IntPtr error);
    [DllImport(Lib)] static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
    [DllImport(Lib)] static extern int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
    [DllImport(Lib)] static extern void secret_password_free(IntPtr password);
    [DllImport(GLib)] static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
    [DllImport(GLib)] static extern void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [DllImport(GLib)] static extern void g_hash_table_unref(IntPtr table);
    [DllImport(GLib)] static extern void g_error_free(IntPtr error);

    public static void Use()
    {
        Secrets.Save = (id, email, password) =>
        {
            lock (gate) cache[id] = password;
            Call((s, a) => { secret_password_storev_sync(s, a, "default", $"Mail Labs: {email}", password, IntPtr.Zero, out var e); return e; }, id);
            return Token;
        };
        Secrets.Load = (id, secret) =>
        {
            lock (gate) if (cache.TryGetValue(id, out var known)) return known;
            if (secret != Token) return null;
            var found = Lookup(id);
            if (found is not null) lock (gate) cache[id] = found;
            return found;
        };
        Secrets.Durable = id => Lookup(id) is not null;   // really in the keyring, not only remembered for this run
    }

    static string? Lookup(string id)
    {
        string? found = null;
        Call((s, a) =>
        {
            var p = secret_password_lookupv_sync(s, a, IntPtr.Zero, out var e);
            if (p != IntPtr.Zero) { found = Marshal.PtrToStringUTF8(p); secret_password_free(p); }
            return e;
        }, id);
        return found;
    }

    public static void Forget(string id)
    {
        lock (gate) cache.Remove(id);
        Call((s, a) => { secret_password_clearv_sync(s, a, IntPtr.Zero, out var e); return e; }, id);
    }

    /// <summary>Runs one libsecret call with the schema and an {"account": id} attribute table; a failure is only logged.</summary>
    static void Call(Func<IntPtr, IntPtr, IntPtr> call, string id)
    {
        IntPtr table = IntPtr.Zero, key = IntPtr.Zero, value = IntPtr.Zero;
        try
        {
            var glib = NativeLibrary.Load(GLib);
            table = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
            key = Marshal.StringToCoTaskMemUTF8("account");
            value = Marshal.StringToCoTaskMemUTF8(id);
            g_hash_table_insert(table, key, value);
            var error = call(Schema(), table);
            if (error != IntPtr.Zero)
            {
                Console.Error.WriteLine("keyring: " + Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)));
                g_error_free(error);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine("keyring: libsecret isn't installed; passwords last for this session only");
        }
        finally
        {
            if (table != IntPtr.Zero) g_hash_table_unref(table);
            Marshal.FreeCoTaskMem(key);
            Marshal.FreeCoTaskMem(value);
        }
    }

    /// <summary>
    /// SecretSchema laid out by hand (x86-64): name pointer, flags, 32 attributes of {name pointer, type} (16 bytes each),
    /// a reserved int and seven reserved pointers — 592 bytes. One string attribute, "account"; built once, kept for the run.
    /// </summary>
    static IntPtr Schema()
    {
        if (schema != IntPtr.Zero) return schema;
        var s = Marshal.AllocHGlobal(592);
        for (int i = 0; i < 592; i += 8) Marshal.WriteInt64(s, i, 0);
        Marshal.WriteIntPtr(s, 0, Marshal.StringToHGlobalAnsi("app.protagonistlabs.MailLabs"));
        Marshal.WriteInt32(s, 8, 0);                                             // SECRET_SCHEMA_NONE
        Marshal.WriteIntPtr(s, 16, Marshal.StringToHGlobalAnsi("account"));     // attributes[0].name
        Marshal.WriteInt32(s, 24, 0);                                            // SECRET_SCHEMA_ATTRIBUTE_STRING
        return schema = s;
    }
}
