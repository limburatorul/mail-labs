using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailKit.Security;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// Google sign-in for Gmail (OAuth 2.0 for installed apps: the system browser, a loopback redirect, PKCE). The account
/// keeps a refresh token where a password would be (<see cref="Account.Auth"/> = "google"); IMAP and SMTP are given a
/// short-lived access token (XOAUTH2). Nothing goes anywhere but Google's two addresses below.
/// https://developers.google.com/identity/protocols/oauth2/native-app
/// </summary>
public static partial class GoogleAuth
{
    // The OAuth client of Mail Labs' Google Cloud project ("Desktop app"), set by GoogleAuth.Keys.cs: a file kept out of
    // the repository (.gitignore), because the client's secret ships inside every copy but isn't to be published as text.
    // Without that file (a build from source): empty, sign-in isn't offered and Gmail takes an app password.
    public static string ClientId { get; internal set; } = "";
    public static string ClientSecret { get; internal set; } = "";
    internal static string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth", TokenUrl = "https://oauth2.googleapis.com/token";
    const string Scope = "https://mail.google.com/";   // the only scope Google gives IMAP and SMTP
    /// <summary>Calendar (CalDAV) and contacts (CardDAV), for a calendar account.</summary>
    public const string DavScope = "https://www.googleapis.com/auth/calendar https://www.googleapis.com/auth/carddav";

    // Microsoft 365 and Outlook.com: the same sign-in (OAuth with PKCE, a browser, a port on this computer), another
    // provider. The client is a "public client" app registered in Microsoft Entra; set by MicrosoftAuth.Keys.cs, kept
    // out of the repository like Google's. Without it, Microsoft sign-in isn't offered.
    public static string MicrosoftClientId { get; internal set; } = MicrosoftId();
    static string MicrosoftId() { string id = ""; MicrosoftKeys(ref id); return id; }
    static partial void MicrosoftKeys(ref string id);   // MicrosoftAuth.Keys.cs, when it is there
    internal static string MsAuthUrl = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", MsTokenUrl = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
    public const string MicrosoftScope = "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access";

    /// <summary>Whether "Sign in with Microsoft" is shown for this address or incoming server.</summary>
    public static bool MicrosoftOffered(string email, string inHost)
    {
        if (MicrosoftClientId.Length == 0) return false;
        var domain = email.Trim()[(email.Trim().LastIndexOf('@') + 1)..].ToLowerInvariant();
        var host = inHost.Trim().ToLowerInvariant();
        return domain is "outlook.com" or "hotmail.com" or "live.com" or "msn.com" || domain.StartsWith("outlook.") || domain.StartsWith("hotmail.")
            || host.EndsWith("office365.com") || host.EndsWith("outlook.com");
    }

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly ConcurrentDictionary<string, (string Token, DateTime Until)> access = new();   // by refresh token

    /// <summary>Whether "Sign in with Google" is shown for this address or incoming server. While no server is written yet, always:
    /// a new account has to show it before the address is typed, and a company's own domain can be Gmail too.</summary>
    public static bool Offered(string email, string inHost) => ClientId.Length > 0 && (inHost.Trim().Length == 0 ||
        new[] { email.Trim(), inHost.Trim() }.Any(x => x.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase) || x.EndsWith("googlemail.com", StringComparison.OrdinalIgnoreCase)));

    static string Refused(bool microsoft, string why) => microsoft ? T("Microsoft didn't sign you in: {0}", why) : T("Google didn't sign you in: {0}", why);

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Opens Google's sign-in page with <paramref name="open"/> and waits for the browser to come back to this computer.
    /// Returns the refresh token. Throws <see cref="AuthenticationException"/> with a sentence for the user when Google
    /// says no, and <see cref="OperationCanceledException"/> when <paramref name="ct"/> ends the wait.
    /// </summary>
    public static async Task<string> SignIn(string email, Action<string> open, CancellationToken ct, string scope = Scope, bool microsoft = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        string verifier = B64(RandomNumberGenerator.GetBytes(32)), state = B64(RandomNumberGenerator.GetBytes(16));
        open((microsoft ? MsAuthUrl : AuthUrl) + "?" + Form(new()
        {
            ["client_id"] = microsoft ? MicrosoftClientId : ClientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = scope, ["state"] = state,
            ["code_challenge"] = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
            ["access_type"] = "offline", ["prompt"] = microsoft ? "select_account" : "consent", ["login_hint"] = email.Trim(),
        }));

        string? code = null;
        while (code is null)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            stream.ReadTimeout = stream.WriteTimeout = 5000;
            // "GET /?state=…&code=… HTTP/1.1": only the first line is read, and no more than a browser would send.
            var buffer = new byte[4096];
            int n = 0;
            try { while (n < buffer.Length && Array.IndexOf(buffer, (byte)'\n', 0, n) < 0 && await stream.ReadAsync(buffer.AsMemory(n), ct) is > 0 and var got) n += got; }
            catch (IOException) { continue; }
            var line = Encoding.ASCII.GetString(buffer, 0, n).Split('\n')[0].Split(' ');
            var query = line.Length > 1 && line[1].IndexOf('?') is >= 0 and var q
                ? line[1][(q + 1)..].Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')))
                : [];
            // Anything else that knocks on the port (a favicon, another program) isn't the answer.
            bool ours = query.GetValueOrDefault("state") == state;
            string? error = ours ? query.GetValueOrDefault("error") : null;
            if (ours && error is null) code = query.GetValueOrDefault("code");
            var page = code is not null ? T("Signed in. You can close this page and go back to Mail Labs.") : ours ? Refused(microsoft, error ?? "?") : "";
            var body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Mail Labs</title><body style=\"font:16px system-ui;margin:3em\">{WebUtility.HtmlEncode(page)}");
            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), ct);
                await stream.WriteAsync(body, ct);
            }
            catch (IOException) { }   // the browser left: the answer is had all the same
            if (ours && code is null) throw new AuthenticationException(Refused(microsoft, error ?? "?"));
        }

        var json = await Token(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirect }, ct, microsoft);
        if (!json.TryGetProperty("refresh_token", out var refresh) || refresh.GetString() is not { Length: > 0 } token)
            throw new AuthenticationException(Refused(microsoft, "no refresh token"));
        Keep(token, json);
        return token;
    }

    /// <summary>An access token for IMAP and SMTP, asked again a minute before it runs out.</summary>
    public static async Task<string> AccessToken(string refreshToken, CancellationToken ct, bool microsoft = false)
    {
        if (access.TryGetValue(refreshToken, out var have) && have.Until > DateTime.UtcNow.AddMinutes(1)) return have.Token;
        var json = await Token(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }, ct, microsoft);
        // Microsoft may hand out a new refresh token; the old one keeps working until it expires, which is what is kept.
        return Keep(refreshToken, json);
    }

    static string Keep(string refreshToken, JsonElement json)
    {
        var token = json.GetProperty("access_token").GetString()!;
        access[refreshToken] = (token, DateTime.UtcNow.AddSeconds(json.TryGetProperty("expires_in", out var s) && s.TryGetInt32(out var secs) ? secs : 300));
        return token;
    }

    static string Form(Dictionary<string, string> fields) => string.Join("&", fields.Select(f => f.Key + "=" + Uri.EscapeDataString(f.Value)));

    /// <summary>Google's answer to a token request. A refusal (the sign-in was withdrawn, or ran out) is an AuthenticationException, as a wrong password is.</summary>
    static async Task<JsonElement> Token(Dictionary<string, string> fields, CancellationToken ct, bool microsoft = false)
    {
        fields["client_id"] = microsoft ? MicrosoftClientId : ClientId;
        if (!microsoft && ClientSecret.Length > 0) fields["client_secret"] = ClientSecret;   // Microsoft's public client has none
        if (microsoft && fields["grant_type"] == "refresh_token") fields["scope"] = MicrosoftScope;
        try
        {
            using var answer = await http.PostAsync(microsoft ? MsTokenUrl : TokenUrl, new FormUrlEncodedContent(fields), ct);
            var text = await answer.Content.ReadAsStringAsync(ct);
            if (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                throw new AuthenticationException(microsoft ? T("Microsoft sign-in has expired: sign in again in Settings, Accounts.") : T("Google sign-in has expired: sign in again in Settings, Accounts."));
            answer.EnsureSuccessStatusCode();
            var json = JsonDocument.Parse(text).RootElement.Clone();
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("access_token", out var t) || t.ValueKind != JsonValueKind.String) throw new JsonException();
            return json;
        }
        catch (JsonException) { throw new IOException("Google: unexpected answer"); }   // as a connection that went wrong: tried again later
        catch (HttpRequestException e) { throw new IOException(e.Message, e); }
    }
}
