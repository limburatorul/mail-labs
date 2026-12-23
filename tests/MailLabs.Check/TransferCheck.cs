using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailLabs;

/// <summary>
/// Checks for the hand-over of accounts to the phone (Transfer.cs): what is packed, what the phone accepts, the code,
/// and the exchange itself over the loopback address: once, only with the key, only in time.
/// </summary>
static class TransferCheck
{
    public static void Run(Action<bool, string> check)
    {
        var (oldSave, oldLoad) = (Secrets.Save, Secrets.Load);
        Secrets.Save = (id, _, pw) => "kept:" + id + ":" + pw;   // stands for DPAPI, the keyring or the phone's Keystore
        Secrets.Load = (id, secret) => secret.StartsWith("kept:" + id + ":") ? secret[(6 + id.Length)..] : null;
        try { Checks(check); }
        finally { (Secrets.Save, Secrets.Load) = (oldSave, oldLoad); }
    }

    /// <summary>
    /// --offer: stands in for the computer, for the Android app in an emulator (which reaches this machine's loopback
    /// address as 10.0.2.2): offers seven made-up accounts, prints the code, and says what became of it.
    /// </summary>
    public static int Offer()
    {
        var (oldSave, oldLoad) = (Secrets.Save, Secrets.Load);
        Secrets.Save = (_, _, pw) => pw;
        Secrets.Load = (_, secret) => secret;
        Account[] accounts = [new() { Name = "Work", Email = "ana@example.com", InHost = "imap.example.com", OutHost = "smtp.example.com", Password = "made-up" },
                              new() { Email = "ana@gmail.com", InHost = "imap.gmail.com", OutHost = "smtp.gmail.com", Auth = "google", Password = "made-up-token" },
                              .. new[] { "ana@yahoo.com", "a.ban@outlook.com", "office@proton.me", "office@zoho.com", "ana.ban@icloud.com" }.Select(e => new Account { Name = "Ana Ban", Email = e, InHost = "imap.invalid", OutHost = "smtp.invalid", Password = "made-up" })];
        using var offer = new Transfer.Offer(Transfer.Pack(accounts), IPAddress.Loopback, [IPAddress.Parse("10.0.2.2")]);
        (Secrets.Save, Secrets.Load) = (oldSave, oldLoad);
        Console.WriteLine(offer.Code);
        try { Console.WriteLine(offer.Sent.GetAwaiter().GetResult() ? "taken" : "dropped"); return 0; }
        catch (OperationCanceledException) { Console.WriteLine("ran out"); return 1; }
    }

    /// <summary>MAILLABS_QR_SAMPLE=file: the picture is left there, to look at or scan by hand.</summary>
    static bool WriteSample(byte[] png)
    {
        if (Environment.GetEnvironmentVariable("MAILLABS_QR_SAMPLE") is { Length: > 0 } file) File.WriteAllBytes(file, png);
        return true;
    }

    static void Checks(Action<bool, string> check)
    {
        var imap = new Account { Name = "Work", Email = "ana@example.com", InHost = "imap.example.com", OutHost = "smtp.example.com", User = "ana", DisplayName = "Ana \ud83d", Password = "pa:ss \"wörd\"" };
        imap.Aliases.Add(new Identity { Name = "Ana", Email = "sales@example.com" });
        var google = new Account { Email = "ana@gmail.com", InHost = "imap.gmail.com", OutHost = "smtp.gmail.com", Auth = "google", Password = "1//refresh-token" };
        var local = new Account { Kind = "local", Name = "On this computer" };
        var payload = Transfer.Pack([imap, google, local]);
        var text = Encoding.UTF8.GetString(payload);
        check(!text.Contains("kept:") && !text.Contains("\"Secret\"") && !text.Contains("On this computer"),
              "transfer: the payload carries no secret in this computer's own form and no local-only account (and half a surrogate pair in a name doesn't stop it)");

        var got = Transfer.Unpack(payload);
        check(got is [var a, var g] && a.Id == imap.Id && a.Password == "pa:ss \"wörd\"" && a.InHost == "imap.example.com" && a.Aliases is [{ Email: "sales@example.com" }]
              && g.Auth == "google" && g.Password == "1//refresh-token", "transfer: accounts arrive with their passwords, aliases and Google sign-in, kept the receiving device's way");

        bool Refused(string json) { try { Transfer.Unpack(Encoding.UTF8.GetBytes(json)); return false; } catch (FormatException) { return true; } }
        check(Refused("not json") && Refused("[]") && Refused("""{"v":2,"accounts":[]}""") && Refused("""{"v":1,"accounts":[7]}""")
              && Refused("""{"v":1,"accounts":[{"Email":"a@b.c","InHost":""}]}""") && Refused("""{"v":1,"accounts":[{"Email":"a@b.c","InHost":"h","Kind":"local"}]}""")
              && Refused("""{"v":1,"accounts":[{"Email":"a@b.c","InHost":"h","InPort":"x"}]}""") && Refused("""{"v":1,"accounts":[{"Email":"a@b.c","InHost":"h","Auth":"other"}]}"""),
              "transfer: the phone refuses what isn't a list of usable accounts");
        check(Transfer.Unpack(Encoding.UTF8.GetBytes("""{"v":1,"accounts":[{"Id":"..\\x","Email":"a@b.c","InHost":"h"},{"Id":"..\\x","Email":"d@e.f","InHost":"h"}]}""")) is [var b1, var b2]
              && b1.Id.Length == 32 && b1.Id.All(char.IsAsciiHexDigit) && b1.Id != b2.Id && b1.Password is null, "transfer: an id that isn't one (or comes twice) is replaced");

        var key = new byte[32];
        var code = Transfer.Code(key, 5000, [IPAddress.Parse("192.168.1.20"), IPAddress.Parse("10.0.0.3")]);
        bool BadCode(string c) { try { Transfer.ParseCode(c); return false; } catch (FormatException) { return true; } }
        check(Transfer.ParseCode(code) is { Port: 5000, Hosts: [var h1, _], Key.Length: 32 } && h1.ToString() == "192.168.1.20"
              && BadCode("https://example.com") && BadCode(code.Replace("5000", "70000")) && BadCode(code.Replace("192.168.1.20", "8.8.8.8")) && BadCode(code.Replace("10.0.0.3", "example.com"))
              && BadCode(code.Replace("AAAA", "AA")) && BadCode(code.Replace("MAILLABS1", "MAILLABS2")),
              "transfer: a code names a key, a port and local addresses only; another QR, a public address or a host name is refused");

        check(Transfer.Picture(code) is [0x89, (byte)'P', (byte)'N', (byte)'G', ..] png && png.Length > 200 && WriteSample(png), "transfer: the code is drawn as a PNG picture");

        // The exchange, on the loopback address.
        var loop = new[] { IPAddress.Loopback };
        using (var offer = new Transfer.Offer(payload, IPAddress.Loopback, loop))
        {
            var (_, port, _) = Transfer.ParseCode(offer.Code);
            bool Fails(string c) { try { Transfer.Fetch(c, default).GetAwaiter().GetResult(); return false; } catch (IOException) { return true; } }

            // Someone on the network without the code: sees 16 random bytes, and nothing after whatever they answer.
            using (var stranger = new TcpClient())
            {
                stranger.Connect(IPAddress.Loopback, port);
                var s = stranger.GetStream();
                s.ReadTimeout = 5000;
                var seen = new byte[64];
                s.ReadExactly(seen, 0, 16);
                s.Write(new byte[48]);
                int more; try { more = s.Read(seen, 16, 48); } catch (IOException) { more = 0; }
                check(more == 0, "transfer: without the key the computer sends nothing and hangs up");
            }
            check(Fails(Transfer.Code(key, port, loop)) && !offer.Sent.IsCompleted, "transfer: a wrong key is refused and doesn't use the offer up");

            var fetched = Transfer.Fetch(offer.Code, default).GetAwaiter().GetResult();
            check(fetched.AsSpan().SequenceEqual(payload) && offer.Sent.GetAwaiter().GetResult(), "transfer: the phone with the code gets the accounts, and the computer knows it did");
            check(Fails(offer.Code), "transfer: the code works once");
        }

        using (var offer = new Transfer.Offer(payload, IPAddress.Loopback, loop, TimeSpan.FromMilliseconds(150)))
        {
            bool ended; try { offer.Sent.GetAwaiter().GetResult(); ended = false; } catch (OperationCanceledException) { ended = true; }
            bool late; try { Transfer.Fetch(offer.Code, default).GetAwaiter().GetResult(); late = false; } catch (IOException) { late = true; }
            check(ended && late, "transfer: the offer ends when its time is up");
        }
    }
}
