using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MailLabs;

/// <summary>
/// Bringing the accounts, passwords included, from the computer to the phone with one scan. The code on the screen
/// holds no password: only a random key made for this one hand-over and where the computer listens on the local
/// network. The phone connects, proves it has the key (HMAC over both sides' nonces), and only then is sent the
/// accounts, encrypted under that key (AES-256-GCM, bound to the same nonces). The offer answers one phone, once, and
/// ends after <see cref="Life"/>. What is left: someone who photographs the code, is on the same network and gets in
/// before the phone does, within that time — the phone is then refused, which shows.
/// </summary>
public static class Transfer
{
    public static readonly TimeSpan Life = TimeSpan.FromMinutes(2);
    const string Prefix = "MAILLABS1";
    const int MaxPayload = 1 << 20, MaxAccounts = 100;
    static readonly TimeSpan Step = TimeSpan.FromSeconds(10), Connect = TimeSpan.FromSeconds(4);
    static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    // ---- what is carried ----

    /// <summary>The mail accounts as they are in settings, each with its password (or Google refresh token) in clear
    /// instead of this computer's own way of keeping it. Folders that live only on this computer stay here.</summary>
    public static byte[] Pack(IEnumerable<Account> accounts)
    {
        var list = new JsonArray();
        foreach (var a in accounts.Where(a => a.Kind != "local"))
        {
            var o = JsonSerializer.SerializeToNode(a, Json)!.AsObject();
            o.Remove(nameof(Account.Secret));
            if (a.Password is { } password) o["Password"] = password;
            list.Add(o);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["v"] = 1, ["accounts"] = list });
    }

    /// <summary>The accounts out of what <see cref="Fetch"/> brought, their passwords kept the way this device keeps
    /// them (<see cref="Secrets"/>). Throws <see cref="FormatException"/> when it isn't what <see cref="Pack"/> makes.</summary>
    public static List<Account> Unpack(byte[] payload)
    {
        try
        {
            var root = JsonNode.Parse(payload) as JsonObject ?? throw new FormatException("not an object");
            if ((int?)root["v"] != 1 || root["accounts"] is not JsonArray list || list.Count > MaxAccounts) throw new FormatException("unknown version or no accounts");
            var found = new List<Account>();
            foreach (var node in list)
            {
                var o = node as JsonObject ?? throw new FormatException("an account isn't an object");
                var password = (string?)o["Password"];
                o.Remove("Password");
                o.Remove(nameof(Account.Secret));
                var a = o.Deserialize<Account>(Json) ?? throw new FormatException("an empty account");
                bool ok = a.Kind is "imap" or "pop3" && a.Email.Trim().Length > 0 && a.InHost.Trim().Length > 0
                    && a.InPort is > 0 and < 65536 && a.OutPort is > 0 and < 65536 && a.Auth is "" or "google" or "microsoft";
                if (!ok) throw new FormatException("an account is missing its address or server");
                if (a.Id.Length != 32 || !a.Id.All(char.IsAsciiHexDigit) || found.Any(x => x.Id == a.Id)) a.Id = Guid.NewGuid().ToString("N");   // the id names files and rows
                a.Password = password;
                found.Add(a);
            }
            return found;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) { throw new FormatException(e.Message, e); }
    }

    // ---- the code ----

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Code(byte[] key, int port, IEnumerable<IPAddress> hosts) => $"{Prefix}:{B64(key)}:{port}:{string.Join(',', hosts)}";

    /// <summary>Throws <see cref="FormatException"/> for anything that isn't a Mail Labs code (another QR, a damaged scan).</summary>
    internal static (byte[] Key, int Port, IPAddress[] Hosts) ParseCode(string code)
    {
        var p = code.Trim().Split(':');
        if (p.Length != 4 || p[0] != Prefix || p[1].Length != 43 || !int.TryParse(p[2], out int port) || port is <= 0 or >= 65536) throw new FormatException();
        var key = Convert.FromBase64String(p[1].Replace('-', '+').Replace('_', '/') + "=");
        var hosts = p[3].Split(',');
        if (hosts.Length is 0 or > 8) throw new FormatException();
        // Local addresses only: a code can't send the phone knocking on some address on the internet.
        var ips = hosts.Select(h => IPAddress.TryParse(h, out var ip) && Local(ip) ? ip : throw new FormatException()).ToArray();
        return (key, port, ips);
    }

    static bool Local(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128);
    }

    /// <summary>This computer's addresses on its local networks, the ones with a way out (Wi-Fi, Ethernet) first.</summary>
    static IPAddress[] Addresses() =>
    [.. NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(n => n.GetIPProperties())
        .OrderByDescending(p => p.GatewayAddresses.Count > 0)
        .SelectMany(p => p.UnicastAddresses.Select(u => u.Address))
        .Where(ip => Local(ip) && !IPAddress.IsLoopback(ip))
        .Distinct().Take(4)];

    // ---- both ends ----

    static (byte[] Auth, byte[] Enc) Keys(byte[] key) =>
        (HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "maillabs transfer auth"u8.ToArray()), HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "maillabs transfer data"u8.ToArray()));

    /// <summary>What the computer shows for one hand-over. Dispose it when the window closes.</summary>
    public sealed class Offer : IDisposable
    {
        readonly TcpListener listener;
        readonly CancellationTokenSource life;
        /// <summary>The text of the QR code.</summary>
        public string Code { get; }
        /// <summary>True: a phone took the accounts and said so. False: it was sent them but the line dropped before it
        /// answered. Cancelled: nobody came in time, or the window was closed.</summary>
        public Task<bool> Sent { get; }

        internal Offer(byte[] payload, IPAddress listenOn, IEnumerable<IPAddress>? hosts, TimeSpan? lasts = null)
        {
            life = new(lasts ?? Life);
            var key = RandomNumberGenerator.GetBytes(32);
            listener = new TcpListener(listenOn, 0);
            listener.Start();
            Code = Transfer.Code(key, ((IPEndPoint)listener.LocalEndpoint).Port, hosts ?? Addresses());
            Sent = Task.Run(() => Serve(key, payload, life.Token));
        }

        async Task<bool> Serve(byte[] key, byte[] payload, CancellationToken ct)
        {
            var (auth, enc) = Keys(key);
            using var stop = ct.Register(listener.Stop);
            // ponytail: one caller at a time, each given 10 seconds; someone on the network who holds connections open
            // can keep the phone waiting but learns nothing. Serve callers side by side if that is ever seen.
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(ct); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { throw new OperationCanceledException(ct); }
                using var _ = client;
                using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
                step.CancelAfter(Step);
                bool given = false;
                try
                {
                    var s = client.GetStream();
                    byte[] mine = RandomNumberGenerator.GetBytes(16), hello = new byte[48];
                    await s.WriteAsync(mine, step.Token);
                    await s.ReadExactlyAsync(hello, step.Token);
                    byte[] session = [.. mine, .. hello.AsSpan(0, 16)];
                    if (!CryptographicOperations.FixedTimeEquals(hello.AsSpan(16), HMACSHA256.HashData(auth, session))) continue;   // no key: not the phone

                    given = true;
                    listener.Stop();   // once
                    await s.WriteAsync(Seal(enc, payload, session), step.Token);
                    var ack = new byte[1];
                    return await s.ReadAsync(ack, step.Token) == 1 && ack[0] == 1;
                }
                catch (Exception e) when (e is IOException or EndOfStreamException or SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    if (given) return false;
                }
            }
        }

        public void Dispose()
        {
            life.Cancel();
            listener.Stop();
        }
    }

    /// <summary>Starts listening and makes the code. Nothing is readable from the network without the code.
    /// Null when this computer is on no local network a phone could reach it through.</summary>
    public static Offer? Open(Settings settings) => Addresses() is { Length: > 0 } hosts ? new(Pack(settings.Accounts), IPAddress.Any, hosts) : null;

    /// <summary>The code as a picture (PNG, black on white with its quiet margin) for the window to show.</summary>
    public static byte[] Picture(string code)
    {
        using var data = QRCoder.QRCodeGenerator.GenerateQrCode(code, QRCoder.QRCodeGenerator.ECCLevel.M);
        return new QRCoder.PngByteQRCode(data).GetGraphic(8);
    }

    static byte[] Seal(byte[] enc, byte[] plain, byte[] session)
    {
        // nonce (12) · length of the text (4) · the text encrypted · tag (16)
        var packet = new byte[12 + 4 + plain.Length + 16];
        RandomNumberGenerator.Fill(packet.AsSpan(0, 12));
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12), plain.Length);
        using var gcm = new AesGcm(enc, 16);
        gcm.Encrypt(packet.AsSpan(0, 12), plain, packet.AsSpan(16, plain.Length), packet.AsSpan(16 + plain.Length), session);
        return packet;
    }

    /// <summary>
    /// The phone's side: goes to the computer the code names and comes back with what <see cref="Unpack"/> reads.
    /// Throws <see cref="FormatException"/> when the text isn't a Mail Labs code, <see cref="IOException"/> when the
    /// computer can't be reached or hangs up (another network, the code already used or run out), and
    /// <see cref="CryptographicException"/> when what came isn't from the computer that showed the code.
    /// </summary>
    public static async Task<byte[]> Fetch(string code, CancellationToken ct)
    {
        var (key, port, hosts) = ParseCode(code);
        var (auth, enc) = Keys(key);
        foreach (var host in hosts)
        {
            using var client = new TcpClient();
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(Connect);
            try { await client.ConnectAsync(host, port, step.Token); }
            catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { continue; }   // not on that network: the next address

            step.CancelAfter(Step);
            try
            {
                var s = client.GetStream();
                byte[] theirs = new byte[16], mine = RandomNumberGenerator.GetBytes(16), head = new byte[16];
                await s.ReadExactlyAsync(theirs, step.Token);
                byte[] session = [.. theirs, .. mine];
                await s.WriteAsync((byte[])[.. mine, .. HMACSHA256.HashData(auth, session)], step.Token);
                await s.ReadExactlyAsync(head, step.Token);
                int length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(12));
                if (length is < 0 or > MaxPayload) throw new CryptographicException("length");
                byte[] rest = new byte[length + 16], plain = new byte[length];
                await s.ReadExactlyAsync(rest, step.Token);
                using var gcm = new AesGcm(enc, 16);
                gcm.Decrypt(head.AsSpan(0, 12), rest.AsSpan(0, length), rest.AsSpan(length), plain, session);
                await s.WriteAsync((byte[])[1], step.Token);
                return plain;
            }
            catch (Exception e) when (e is EndOfStreamException or SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new IOException(e.Message, e); }
        }
        throw new IOException("unreachable");
    }
}
