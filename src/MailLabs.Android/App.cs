using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using static MailLabs.Strings;

namespace MailLabs;

public class App : Avalonia.Application
{
    public static Settings S { get; private set; } = new();
    static ContentControl? root;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        AndroidSecrets.Use();
        Store.Init();
        S = Settings.Load();
        Strings.Use(S.Language);
        Strings.UseCulture();
        if (ApplicationLifetime is ISingleViewApplicationLifetime single) single.MainView = root = new ContentControl { Content = Home() };
        base.OnFrameworkInitializationCompleted();
    }

    static TextBlock Text(string text, double size = 16, FontWeight weight = FontWeight.Normal) => new() { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };

    /// <summary>The accounts when there are any; before that, how to bring them over from the computer.</summary>
    static Control Home(string? status = null)
    {
        var page = new StackPanel { Margin = new Thickness(24), Spacing = 14 };
        page.Children.Add(Text("Mail Labs", 28, FontWeight.SemiBold));
        if (S.Accounts.Count == 0) page.Children.Add(Text(T("In Mail Labs on your computer, open Settings, then Accounts, and choose Send to phone. Scan the code it shows with this phone.")));
        foreach (var a in S.Accounts)
            page.Children.Add(new StackPanel { Children = { Text(a.Title, 17, FontWeight.SemiBold), Text(a.Where, 14) } });
        if (status is not null)
        {
            var line = Text(status);
            Avalonia.Automation.AutomationProperties.SetLiveSetting(line, Avalonia.Automation.AutomationLiveSetting.Polite);
            page.Children.Add(line);
        }
        return new ScrollViewer { Content = page };
    }

    /// <summary>What the scanned code leads to: the accounts fetched from the computer that shows it, and kept.</summary>
    public static async void Receive(string code)
    {
        if (root is null) return;
        root.Content = Home(T("Getting the accounts…"));
        string unreadable = T("What the computer sent couldn't be read. Show a new code and scan again.");
        try
        {
            var data = await Transfer.Fetch(code, default);
            List<Account> got;
            try { got = Transfer.Unpack(data); }
            catch (FormatException) { root.Content = Home(unreadable); return; }
            foreach (var a in got)
            {
                S.Accounts.RemoveAll(x => x.Id == a.Id);   // scanned again: the newer one
                S.Accounts.Add(a);
            }
            S.Save();
            root.Content = Home();
        }
        catch (FormatException) { root.Content = Home(T("This isn't a Mail Labs code.")); }
        catch (IOException) { root.Content = Home(T("The computer couldn't be reached. Check that the phone is on the same Wi-Fi network, then show a new code and scan again.")); }
        catch (CryptographicException) { root.Content = Home(unreadable); }
    }
}
