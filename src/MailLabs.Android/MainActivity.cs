using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia.Android;

namespace MailLabs;

[Application]
public class AndroidApp(IntPtr handle, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(handle, transfer);

[Activity(Label = "Mail Labs", Icon = "@mipmap/ic_launcher", Theme = "@style/MailLabs", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    /// <summary>The activity on screen, for what needs one (the code scanner).</summary>
    public static MainActivity? Current { get; private set; }

    protected override void OnResume() { base.OnResume(); Current = this; App.PaintBars(); App.Resumed(); Mailer.Resume(); FastScreen(); }
    protected override void OnDestroy() { if (Current == this) Current = null; base.OnDestroy(); }

    // An emulator has no camera to scan with and no mail server: adb shell am start -n app.protagonistlabs.maillabs/…
    //   --es code "MAILLABS1:…"     as if that code were scanned
    //   --es eml <file in the app's files folder>   that message put in a folder on the phone, to read
    //   --ei notify 2               a notification for each of its newest messages, as if they had just come
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Background.Schedule(this);
        // Android 13 and later: notifications need the person's yes, asked once.
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 1);
        // Made again by the system, or opened from the recent apps: the intent is an old one, its message was seen.
        if (savedInstanceState is null && Intent is { } start && !start.Flags.HasFlag(Android.Content.ActivityFlags.LaunchedFromHistory)) OpenMessage(start);
#if DEBUG
        Debug(Intent);
#endif
    }

    /// <summary>The message a notification is about, in the intent it starts the app with.</summary>
    public const string Message = "message";
    /// <summary>With it, when only the list it is in is wanted.</summary>
    public const string InList = "list";

    static void OpenMessage(Android.Content.Intent? intent) { if (intent?.GetLongExtra(Message, 0) is > 0 and var id) App.OpenById(id, intent.GetBooleanExtra(InList, false)); }

    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        OpenMessage(intent);
#if DEBUG
        Debug(intent);
#endif
    }

    /// <summary>The screen's fastest rate at the size it has now (90, 120, 144, 165 Hz): left to itself Android may keep an app at 60.</summary>
    void FastScreen()
    {
#pragma warning disable CA1422 // the way before Android 11
        var display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
#pragma warning restore CA1422
        if (Window?.Attributes is not { } look || display?.GetMode() is not { } now || display.GetSupportedModes() is not { } modes) return;
        var best = modes.Where(m => m.PhysicalWidth == now.PhysicalWidth && m.PhysicalHeight == now.PhysicalHeight).MaxBy(m => m.RefreshRate);
        if (best is null || best.ModeId == look.PreferredDisplayModeId) return;
        look.PreferredDisplayModeId = best.ModeId;
        Window.Attributes = look;
    }

#if DEBUG
    static void Debug(Android.Content.Intent? intent)
    {
        if (intent?.GetStringExtra("code") is { } code) App.Receive(code);
        if (intent?.GetStringExtra("eml") is { } eml) App.ImportForTest(eml);
        if (intent?.GetIntExtra("notify", 0) is > 0 and var many && Mailer.S.Accounts.FirstOrDefault(a => a.Kind == "local") is { } local)
            Background.Notify(local.Title, [.. Store.List([Store.FolderByRole(local.Id, "inbox")!.Id], "", Store.Quick.None, limit: many)]);
    }
#endif
}
