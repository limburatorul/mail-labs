using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Rounded corners for a WebView2. Its page is a window of its own drawn over WPF (airspace), so no WPF clip or rounded
/// card cuts it: its window gets a region with the corners cut round, in device pixels, made again on every size or DPI
/// change. A region's edge is not antialiased, so the radius is set a little larger than the card's and a white rounded
/// backing sits behind (MainWindow's reader): the smooth corner that shows is WPF's.
/// <c>local:WebCorners.Radius="0,0,18,18"</c> in XAML.
/// </summary>
public static class WebCorners
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached("Radius", typeof(CornerRadius), typeof(WebCorners),
        new PropertyMetadata(new CornerRadius(), (d, _) =>
        {
            if (d is not WebView2 v) return;
            v.SizeChanged -= Changed; v.SizeChanged += Changed;
            v.DpiChanged -= Changed; v.DpiChanged += Changed;
            v.Loaded -= Changed; v.Loaded += Changed;
            v.CoreWebView2InitializationCompleted -= Changed; v.CoreWebView2InitializationCompleted += Changed;
            Apply(v);
        }));
    public static CornerRadius GetRadius(DependencyObject d) => (CornerRadius)d.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject d, CornerRadius r) => d.SetValue(RadiusProperty, r);

    static void Changed(object? sender, EventArgs e) { if (sender is WebView2 v) Apply(v); }

    static void Apply(WebView2 v)
    {
        if (v.Handle == IntPtr.Zero || v.ActualWidth <= 0 || v.ActualHeight <= 0) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(v);
        int w = (int)Math.Round(v.ActualWidth * dpi.DpiScaleX), h = (int)Math.Round(v.ActualHeight * dpi.DpiScaleY);
        var r = GetRadius(v);
        var rgn = CreateRectRgn(0, 0, w, h);
        void Cut(double radius, int x, int y, int cx, int cy)   // (x, y): the corner; (cx, cy): which way is inside
        {
            int d = (int)Math.Round(radius * dpi.DpiScaleX);
            if (d <= 0) return;
            int x0 = cx > 0 ? x : x - d, y0 = cy > 0 ? y : y - d;
            var square = CreateRectRgn(x0, y0, x0 + d, y0 + d);
            var round = CreateEllipticRgn(cx > 0 ? x : x - 2 * d, cy > 0 ? y : y - 2 * d, cx > 0 ? x + 2 * d + 1 : x + 1, cy > 0 ? y + 2 * d + 1 : y + 1);
            CombineRgn(square, square, round, 4);   // RGN_DIFF: what lies outside the curve
            CombineRgn(rgn, rgn, square, 4);
            DeleteObject(square); DeleteObject(round);
        }
        Cut(r.TopLeft, 0, 0, 1, 1); Cut(r.TopRight, w, 0, -1, 1); Cut(r.BottomRight, w, h, -1, -1); Cut(r.BottomLeft, 0, h, 1, -1);
        if (SetWindowRgn(v.Handle, rgn, true) == 0) DeleteObject(rgn);   // on success the window owns the region
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateEllipticRgn(int l, int t, int r, int b);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern int CombineRgn(IntPtr dest, IntPtr a, IntPtr b, int mode);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
}

/// <summary>What the compose window and the signature editor in Settings share: the editable page in a WebView2 and its toolbar's commands.</summary>
static class WebEditor
{
    /// <summary>
    /// Makes a WebView2 the editor: the page (<see cref="Html.ComposePage"/> of <paramref name="body"/>, asked for on
    /// every load) can run nothing and go nowhere; the window drives it through ExecuteScriptAsync. The caller navigates
    /// to <see cref="Page"/> when its own handlers are on. <paramref name="failed"/>: see <see cref="OnFailure"/>.
    /// <paramref name="dropped"/> gets the paths of files dropped on the page.
    /// </summary>
    public static async Task Init(WebView2 view, Func<string> body, Action<bool> failed, Func<bool>? dark = null, Action<IEnumerable<string>>? dropped = null)
    {
        bool started = owners.TryGetValue(view, out _);
        owners.AddOrUpdate(view, new(body, failed, dark, dropped));
        if (started) return;   // started ahead of time (Warm): it only changes hands
        // Never hidden while it loads (its background colour covers that): shown again, its surface was made anew,
        // which on some graphics cards left a blank box for seconds after the page was ready.
        await Start(view);
        var env = view.CoreWebView2.Environment;
        var w = view.CoreWebView2;
        w.Settings.IsReputationCheckingRequired = false;   // SmartScreen's look-up of mail.local cost each load about 2 s (see the reader)
        w.Settings.AreDevToolsEnabled = false;
        w.Settings.AreHostObjectsAllowed = false;
        w.Settings.IsGeneralAutofillEnabled = false;
        // Pasted HTML is cleaned here, not by Chromium: its own paste can't reach Office's pictures (temp files) and
        // keeps Word's leftovers. The page runs no script of its own, so only this one posts a message.
        await w.AddScriptToExecuteOnDocumentCreatedAsync(
            "document.addEventListener('paste',e=>{const h=e.clipboardData&&e.clipboardData.getData('text/html');if(h){e.preventDefault();chrome.webview.postMessage(h)}},true);" +
            // The page is a window of its own, so files dropped on it never reach WPF: it hands them over. A picture
            // dragged from a page (this one too) comes as HTML as well as a file, and stays Chromium's to insert.
            "const files=e=>{const t=e.dataTransfer.types;return t.includes('Files')&&!t.includes('text/html')};" +
            "document.addEventListener('dragover',e=>{if(files(e)){e.preventDefault();e.dataTransfer.dropEffect='copy'}},true);" +
            "document.addEventListener('drop',e=>{if(files(e)){e.preventDefault();chrome.webview.postMessageWithAdditionalObjects('files',e.dataTransfer.files)}},true)");
        w.WebMessageReceived += async (_, e) =>
        {
            if (e.AdditionalObjects is { Count: > 0 } objects)
            {
                var paths = objects.OfType<CoreWebView2File>().Select(f => f.Path).ToList();
                // Later: what it asks (a large file as a link) can't open a window inside WebView2's own event.
                _ = view.Dispatcher.BeginInvoke(() => { if (owners.TryGetValue(view, out var o)) o.Dropped?.Invoke(paths); });
                return;
            }
            string html;
            try { html = e.TryGetWebMessageAsString(); } catch (ArgumentException) { return; }
            await w.ExecuteScriptAsync($"document.execCommand('insertHTML',false,{JsonSerializer.Serialize(Sig.Pasted(html))})");
        };
        w.AddWebResourceRequestedFilter("https://mail.local/*", CoreWebView2WebResourceContext.All);
        w.WebResourceRequested += (_, e) =>
        {
            if (!owners.TryGetValue(view, out var o)) return;
            // Scripts off for the page itself (quoted mail can't run anything); the window's own formatting commands come in through ExecuteScriptAsync.
            e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(Html.ComposePage(o.Body(), o.Dark?.Invoke() == true))), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'none'");
        };
        w.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://mail.local/", StringComparison.Ordinal)) e.Cancel = true; };
        w.NewWindowRequested += (_, e) => e.Handled = true;
        OnFailure(view, gone => { if (owners.TryGetValue(view, out var o)) o.Failed(gone); });
    }

    /// <summary>Whose editor a WebView2 is now: what its page holds and who hears when it fails. One started ahead of time changes hands.</summary>
    sealed record Owner(Func<string> Body, Action<bool> Failed, Func<bool>? Dark, Action<IEnumerable<string>>? Dropped);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WebView2, Owner> owners = [];

    public const string Page = "https://mail.local/compose";

    /// <summary>
    /// The browser every WebView2 of the app shares (one data folder, so one set of options for all): thin overlay scroll
    /// bars, as the window's own, instead of Chromium's classic ones with arrows.
    /// </summary>
    public static Task<CoreWebView2Environment> Environment() => environment is { IsFaulted: false } ? environment : environment =
        CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.Folder, "WebView2"),
            new CoreWebView2EnvironmentOptions { ScrollBarStyle = CoreWebView2ScrollbarStyle.FluentOverlay });

    static Task<CoreWebView2Environment>? environment;   // made once: a WebView2 started ahead of time has to be of the same one as its window's

    /// <summary>The editor page's ground, dark or light (the reader's own).</summary>
    public static System.Drawing.Color Background(bool dark) => dark ? System.Drawing.Color.FromArgb(0x13, 0x13, 0x13) : System.Drawing.Color.White;

    static WebView2? spare;
    static bool spareReady;   // its empty page is loaded
    static System.Windows.Interop.HwndSource? park;

    /// <summary>
    /// Starts an editor ahead of time, with its page loaded and empty, for the next compose window, which takes it with
    /// <see cref="Spare"/> and only puts its text in: starting the browser's side and loading the page was most of what
    /// a reply waited for. Until then it sits in a message-only window: never on screen, in no list of windows.
    /// </summary>
    public static async void Warm(bool dark)
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);   // after what the user is waiting for
        if (spare is not null) return;
        WebView2? view = null;
        try
        {
            park ??= new(new System.Windows.Interop.HwndSourceParameters("Mail Labs editor") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });   // HWND_MESSAGE
            park.RootVisual = view = spare = new WebView2 { DefaultBackgroundColor = Background(dark) };
            await Init(view, () => "", _ => { if (spare == view) Drop(); }, () => dark);
            view.CoreWebView2.NavigationCompleted += (_, e) => { if (spare == view) spareReady = e.IsSuccess; };
            view.CoreWebView2.Navigate(Page);
        }
        catch (Exception) { if (view is not null && spare == view) Drop(); }   // it is only a head start: without it the window starts its own, and says what is wrong
    }

    static void Drop()
    {
        var view = spare!;
        spare = null;
        spareReady = false;
        park!.RootVisual = null;
        view.Dispose();
    }

    /// <summary>The WebView2 that <see cref="Warm"/> started, when it is ready and of this ground; it is the caller's from here.</summary>
    public static WebView2? Spare(bool dark)
    {
        if (spare is not { } view || !spareReady) return null;   // none, or still starting
        if (view.DefaultBackgroundColor.ToArgb() != Background(dark).ToArgb()) { Drop(); return null; }
        spare = null;
        spareReady = false;
        park!.RootVisual = null;
        return view;
    }

    /// <summary>The browser's side of a WebView2. Its first frame takes the control's colour: DefaultBackgroundColor alone only arrives after it, a white flash on a dark page.</summary>
    static async Task Start(WebView2 view)
    {
        var c = view.DefaultBackgroundColor;
        System.Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", $"{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}");
        await view.EnsureCoreWebView2Async(await Environment());
    }

    /// <summary>
    /// WebView2 runs in processes of its own, and they can die (a crash, the Edge runtime updating itself, low memory).
    /// When the browser process goes, the control is no longer valid and any use of it throws ("The WebView control is
    /// no longer valid"): it has to be replaced (<see cref="Restart"/>). When only the page's process goes, loading the
    /// page again is enough. The others restart by themselves. <paramref name="failed"/> is told which: true for gone.
    /// Also used by the reader, which is the same control showing mail.
    /// </summary>
    public static void OnFailure(WebView2 view, Action<bool> failed) => view.CoreWebView2.ProcessFailed += (_, e) =>
    {
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) environment = null;   // the next WebView2 starts a browser of its own
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
            view.Dispatcher.BeginInvoke(() => failed(e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited));
    };

    /// <summary>
    /// A new WebView2 in the place of one whose browser process died (each sits alone in a Border), started by
    /// <paramref name="start"/>. The dead process may still be letting go of the data folder, so a start that fails is
    /// tried again a few times, each with a fresh control; then it is given up, with the control left empty.
    /// </summary>
    public static async Task<WebView2> Restart(WebView2 old, Func<WebView2, Task> start)
    {
        for (int i = 0; ; i++)
        {
            var fresh = new WebView2 { DefaultBackgroundColor = old.DefaultBackgroundColor };
            WebCorners.SetRadius(fresh, WebCorners.GetRadius(old));
            if (old.Parent is Decorator d) d.Child = fresh;
            old.Dispose();
            try { await start(fresh); return fresh; }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                if (i == 5) return fresh;
                old = fresh;
                await Task.Delay(500);
            }
        }
    }

    /// <summary>What the page holds now; <paramref name="fallback"/> while there is no page to ask (not loaded yet, or its process just died).</summary>
    public static async Task<string> Read(WebView2 view, string fallback)
    {
        try { return view.CoreWebView2 is { } w ? JsonSerializer.Deserialize<string>(await w.ExecuteScriptAsync("document.getElementById('ed').innerHTML")) ?? fallback : fallback; }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { return fallback; }
    }

    /// <summary>
    /// The script for a toolbar button (its Tag): an execCommand, a link asked for, a picture picked. Null when there is
    /// nothing to do. A picture over <paramref name="maxPicture"/> bytes (0: any size) isn't taken, and <paramref name="say"/> is told why.
    /// </summary>
    public static string? Command(Window owner, string cmd, int maxPicture = 0, Action<string>? say = null) => cmd switch
    {
        "quote" => "document.execCommand('formatBlock', false, 'blockquote')",
        "bigger" => "document.execCommand('fontSize', false, '5')",
        "smaller" => "document.execCommand('fontSize', false, '2')",
        "link" => Dialogs.Input(owner, T("Link"), T("Address (https://…)"), "https://") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "mailto"
            ? $"document.execCommand('createLink', false, {JsonSerializer.Serialize(u.AbsoluteUri)})" : null,
        "image" => PickImage(owner, maxPicture, say),
        _ => $"document.execCommand('{cmd}')",
    };

    static string? PickImage(Window owner, int max, Action<string>? say)
    {
        var d = new OpenFileDialog { Filter = T("Pictures") + "|*.png;*.jpg;*.jpeg;*.gif;*.webp" };
        if (d.ShowDialog(owner) != true) return null;
        long size = new FileInfo(d.FileName).Length;
        if (max > 0 && size > max) { say?.Invoke(T("That picture is {0}. A signature's pictures can be up to {1}, as they go with every message.", Files.Size(size), Files.Size(max))); return null; }
        var ext = Path.GetExtension(d.FileName).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg");
        return $"document.execCommand('insertImage', false, 'data:image/{ext};base64,{Convert.ToBase64String(File.ReadAllBytes(d.FileName))}')";
    }
}
