using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia.Android;

namespace MailLabs;

[Application]
public class AndroidApp(IntPtr handle, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(handle, transfer);

[Activity(Label = "Mail Labs", Theme = "@style/MailLabs", MainLauncher = true, Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
#if DEBUG
    // An emulator has no camera to scan with: adb shell am start -n app.protagonistlabs.maillabs/… --es code "MAILLABS1:…"
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Intent?.GetStringExtra("code") is { } code) App.Receive(code);
    }
#endif
}
