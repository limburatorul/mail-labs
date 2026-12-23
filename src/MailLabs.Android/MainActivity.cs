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

    protected override void OnResume() { base.OnResume(); Current = this; App.PaintBars(); App.Resumed(); }
    protected override void OnDestroy() { if (Current == this) Current = null; base.OnDestroy(); }

    // An emulator has no camera to scan with and no mail server: adb shell am start -n app.protagonistlabs.maillabs/…
    //   --es code "MAILLABS1:…"     as if that code were scanned
    //   --es eml <file in the app's files folder>   that message put in a folder on the phone, to read
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Background.Schedule(this);
        // Android 13 and later: notifications need the person's yes, asked once.
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 1);
#if DEBUG
        Debug(Intent);
#endif
    }

#if DEBUG
    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        Debug(intent);
    }

    static void Debug(Android.Content.Intent? intent)
    {
        if (intent?.GetStringExtra("code") is { } code) App.Receive(code);
        if (intent?.GetStringExtra("eml") is { } eml) App.ImportForTest(eml);
    }
#endif
}
