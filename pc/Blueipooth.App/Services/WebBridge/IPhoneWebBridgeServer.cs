using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Blueipooth.Protocol.Discovery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace Blueipooth.App.Services.WebBridge;

/// <summary>
/// Serves a Safari web app (PWA) so an iPhone can act as a wireless speaker/mic for the PC:
///  - PC audio (WASAPI loopback, 48 kHz stereo) -> WebSocket raw PCM16 -> Web Audio on iPhone.
///  - iPhone mic (48 kHz mono PCM16) -> WebSocket -> VB-CABLE virtual mic on Windows.
/// HTTP (:49560) works for listening; HTTPS (:49561, local CA) is needed for the microphone.
/// </summary>
public sealed class IPhoneWebBridgeServer : IAsyncDisposable
{
    public const int HttpPort = 49560;
    public const int HttpsPort = 49561;
    private const int MaxIncomingMessageBytes = 64 * 1024;

    private static readonly string StoreDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blueipooth");

    private readonly ConcurrentDictionary<Guid, WebClient> _clients = new();
    private readonly object _certLock = new();
    private readonly X509Certificate2 _rootCa;
    private X509Certificate2 _leafCert;
    private HashSet<string> _leafIps;
    private readonly byte[]? _iconPng;
    private WebApplication? _app;
    private volatile bool _paused;
    private volatile PcMediaSessionSnapshot? _latestMedia;
    private string _lastBroadcastKey = "";
    private bool _lastBroadcastPlaying;
    private bool _lastBroadcastHasArt;
    private long _lastBroadcastTickMs;

    public string AccessToken { get; }
    public bool IsRunning => _app is not null;
    public bool IsPaused => _paused;
    public int ClientCount => _clients.Count;
    public int ListeningClientCount => _clients.Values.Count(c => c.Listening);
    public int MicClientCount => _clients.Values.Count(c => c.MicActive);

    public event Action<string>? Log;
    public event Action? ClientsChanged;
    public event Action<short[]>? MicPcmReceived;
    public event Action<string>? MediaKeyReceived;

    public IPhoneWebBridgeServer()
    {
        AccessToken = LoadOrCreateToken();
        _rootCa = WebBridgeCertificates.LoadOrCreateRootCa();
        (_leafCert, _leafIps) = BuildLeafForCurrentIps(extraIp: null);
        _iconPng = TryRenderIconPng();
    }

    public async Task StartAsync()
    {
        if (_app is not null) return;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = [],
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(HttpPort);
            k.ListenAnyIP(HttpsPort, lo => lo.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificateSelector = (conn, _) => SelectCertificate(conn),
            }));
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

        string html = LoadIndexHtml();
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Content(html, "text/html; charset=utf-8");
        });
        app.MapGet("/manifest.webmanifest", (HttpContext ctx) =>
        {
            string token = ctx.Request.Query["t"].ToString();
            var manifest = new
            {
                name = "Blueipooth iPhone",
                short_name = "Blueipooth",
                start_url = "/?t=" + Uri.EscapeDataString(token),
                display = "standalone",
                background_color = "#0E1118",
                theme_color = "#0E1118",
                icons = new[] { new { src = "/icon.png", sizes = "256x256", type = "image/png" } },
            };
            return Results.Content(JsonSerializer.Serialize(manifest), "application/manifest+json");
        });
        app.MapGet("/icon.png", () => _iconPng is null ? Results.NotFound() : Results.File(_iconPng, "image/png"));
        app.MapGet("/media-art", (HttpContext ctx) =>
        {
            if (!IsValidToken(ctx)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            byte[]? art = _latestMedia?.ThumbnailBytes;
            if (art is { Length: > 0 })
            {
                ctx.Response.Headers.CacheControl = "public, max-age=300";
                string mime = IsPng(art) ? "image/png" : "image/jpeg";
                return Results.File(art, mime);
            }
            return _iconPng is null ? Results.NotFound() : Results.File(_iconPng, "image/png");
        });
        app.MapGet("/ca.cer", () => Results.File(_rootCa.RawData, "application/x-x509-ca-cert", "Blueipooth-CA.cer"));
        app.Map("/ws", HandleWebSocketAsync);

        await app.StartAsync().ConfigureAwait(false);
        _app = app;
        Log?.Invoke($"Web App cho iPhone đang chạy: {GetPhoneUrl()} (HTTPS :{HttpsPort} cho mic)");
    }

    /// <summary>Base HTTP URL (e.g. http://192.168.1.203:49560) for unified QR generation.</summary>
    public string GetHttpBaseUrl() => $"http://{PickLanIp()}:{HttpPort}";

    /// <summary>URL encoded into the iPhone QR code (HTTP: works without installing anything).</summary>
    public string GetPhoneUrl(bool https = false)
    {
        string ip = PickLanIp();
        return https
            ? $"https://{ip}:{HttpsPort}/?t={Uri.EscapeDataString(AccessToken)}"
            : $"http://{ip}:{HttpPort}/?t={Uri.EscapeDataString(AccessToken)}";
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused) return;
        foreach (var c in _clients.Values)
        {
            c.Disconnect();
        }
    }

    public void UpdatePcMedia(PcMediaSessionSnapshot snap)
    {
        _latestMedia = snap;
        if (_clients.IsEmpty) return;

        bool hasArt = snap.ThumbnailBytes is { Length: > 0 };
        string key = $"{snap.HasSession}|{snap.SourceApp}|{snap.TrackKey}|{snap.DurationSeconds:0.##}";
        long now = Environment.TickCount64;
        bool majorChange = key != _lastBroadcastKey || snap.IsPlaying != _lastBroadcastPlaying || hasArt != _lastBroadcastHasArt;
        if (!majorChange && (!snap.IsPlaying || now - _lastBroadcastTickMs < 2500)) return;

        _lastBroadcastKey = key;
        _lastBroadcastPlaying = snap.IsPlaying;
        _lastBroadcastHasArt = hasArt;
        _lastBroadcastTickMs = now;

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildMediaPayload(snap));
        var msg = new Outgoing(json, WebSocketMessageType.Text);
        foreach (var c in _clients.Values)
        {
            c.Enqueue(msg);
        }
    }

    private static object BuildMediaPayload(PcMediaSessionSnapshot snap)
    {
        double livePos = snap.IsPlaying && snap.DurationSeconds > 0
            ? Math.Min(snap.DurationSeconds, snap.PositionSeconds + Math.Max(0, (DateTime.UtcNow - snap.SampledAtUtc).TotalSeconds))
            : snap.PositionSeconds;
        bool hasArt = snap.ThumbnailBytes is { Length: > 0 };
        string artKey = hasArt ? $"{snap.TrackKey}|{snap.ThumbnailBytes!.Length}" : "";
        return new
        {
            type = "media_state",
            hasSession = snap.HasSession,
            title = snap.Title,
            artist = snap.Artist,
            sourceApp = snap.SourceApp,
            isPlaying = snap.IsPlaying,
            pos = Math.Round(livePos, 2),
            dur = Math.Round(snap.DurationSeconds, 2),
            hasArt,
            artKey,
        };
    }

    private bool IsValidToken(HttpContext ctx)
    {
        byte[] given = Encoding.UTF8.GetBytes(ctx.Request.Query["t"].ToString());
        byte[] expected = Encoding.UTF8.GetBytes(AccessToken);
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private static bool IsPng(byte[] data) =>
        data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;

    public void BroadcastStereoPcm(ReadOnlySpan<float> interleavedStereo48k)
    {
        if (_clients.IsEmpty || interleavedStereo48k.IsEmpty) return;

        bool anyListener = false;
        foreach (var c in _clients.Values)
        {
            if (c.Listening) { anyListener = true; break; }
        }
        if (!anyListener) return;

        byte[] bytes = new byte[interleavedStereo48k.Length * 2];
        Span<short> dst = MemoryMarshal.Cast<byte, short>(bytes.AsSpan());
        for (int i = 0; i < interleavedStereo48k.Length; i++)
        {
            float v = interleavedStereo48k[i];
            if (v > 1f) v = 1f;
            else if (v < -1f) v = -1f;
            dst[i] = (short)(v * 32767f);
        }

        var msg = new Outgoing(bytes, WebSocketMessageType.Binary);
        foreach (var c in _clients.Values)
        {
            if (c.Listening) c.Enqueue(msg);
        }
    }

    private async Task HandleWebSocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (_paused)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (!IsValidToken(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var id = Guid.NewGuid();
        string remote = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var client = new WebClient(ws, remote, cts);
        _clients[id] = client;
        Log?.Invoke($"iPhone/Safari kết nối từ {remote} ({(ctx.Request.IsHttps ? "HTTPS" : "HTTP")}).");
        ClientsChanged?.Invoke();

        client.EnqueueJson(new
        {
            type = "hello",
            pc = Environment.MachineName,
            sampleRate = 48000,
            channels = 2,
            httpsPort = HttpsPort,
        });
        if (_latestMedia is { } curMedia)
        {
            client.EnqueueJson(BuildMediaPayload(curMedia));
        }

        Task sendTask = client.RunSendLoopAsync(cts.Token);
        try
        {
            await ReceiveLoopAsync(client, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
        }
        finally
        {
            _clients.TryRemove(id, out _);
            client.Complete();
            cts.Cancel();
            try { await sendTask.ConfigureAwait(false); } catch { }
            cts.Dispose();
            Log?.Invoke($"iPhone/Safari {remote} đã ngắt kết nối.");
            ClientsChanged?.Invoke();
        }

        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task ReceiveLoopAsync(WebClient client, CancellationToken ct)
    {
        WebSocket ws = client.Socket;
        byte[] buf = new byte[MaxIncomingMessageBytes];

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            int count = 0;
            bool oversized = false;
            ValueWebSocketReceiveResult r;
            do
            {
                if (count >= buf.Length)
                {
                    oversized = true;
                    count = 0;
                }
                r = await ws.ReceiveAsync(buf.AsMemory(count), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return;
                count += r.Count;
            }
            while (!r.EndOfMessage);

            if (oversized) continue;

            if (r.MessageType == WebSocketMessageType.Binary)
            {
                if (count < 2) continue;
                var pcm = new short[count / 2];
                Buffer.BlockCopy(buf, 0, pcm, 0, pcm.Length * 2);
                if (!client.MicActive)
                {
                    client.MicActive = true;
                    ClientsChanged?.Invoke();
                }
                MicPcmReceived?.Invoke(pcm);
            }
            else
            {
                HandleTextMessage(client, Encoding.UTF8.GetString(buf, 0, count));
            }
        }
    }

    private void HandleTextMessage(WebClient client, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "listen":
                    client.Listening = root.TryGetProperty("on", out var on) && on.GetBoolean();
                    Log?.Invoke(client.Listening
                        ? $"iPhone {client.Remote} bắt đầu nghe âm thanh PC."
                        : $"iPhone {client.Remote} dừng nghe.");
                    ClientsChanged?.Invoke();
                    break;
                case "mic":
                    bool micOn = root.TryGetProperty("on", out var m) && m.GetBoolean();
                    if (!micOn && client.MicActive)
                    {
                        client.MicActive = false;
                        ClientsChanged?.Invoke();
                    }
                    Log?.Invoke(micOn ? $"iPhone {client.Remote} bật mic." : $"iPhone {client.Remote} tắt mic.");
                    break;
                case "media":
                    string key = root.TryGetProperty("key", out var k) ? k.GetString() ?? "" : "";
                    if (key.Length > 0) MediaKeyReceived?.Invoke(key);
                    break;
                case "ping":
                    double ts = root.TryGetProperty("ts", out var tsEl) ? tsEl.GetDouble() : 0;
                    client.EnqueueJson(new { type = "pong", ts });
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    private X509Certificate2 SelectCertificate(ConnectionContext? conn)
    {
        lock (_certLock)
        {
            if (conn?.LocalEndPoint is IPEndPoint lep)
            {
                IPAddress addr = lep.Address.IsIPv4MappedToIPv6 ? lep.Address.MapToIPv4() : lep.Address;
                if (!_leafIps.Contains(addr.ToString()))
                {
                    // LAN IP changed since startup: reissue the leaf so iOS still validates it.
                    var old = _leafCert;
                    (_leafCert, _leafIps) = BuildLeafForCurrentIps(addr);
                    _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => old.Dispose());
                }
            }
            return _leafCert;
        }
    }

    private (X509Certificate2 Cert, HashSet<string> Ips) BuildLeafForCurrentIps(IPAddress? extraIp)
    {
        var ips = new List<IPAddress> { IPAddress.Loopback };
        foreach (var c in NetworkDiscoveryService.GetLocalCandidates())
        {
            if (IPAddress.TryParse(c.IpAddress, out var ip)) ips.Add(ip);
        }
        if (extraIp is not null) ips.Add(extraIp);
        var cert = WebBridgeCertificates.CreateLeaf(_rootCa, ips);
        return (cert, ips.Select(i => i.ToString()).ToHashSet());
    }

    private static string PickLanIp()
    {
        var candidates = NetworkDiscoveryService.GetLocalCandidates();
        var lan = candidates.FirstOrDefault(c => !c.IsUsbInterface) ?? candidates.FirstOrDefault();
        return lan?.IpAddress ?? "127.0.0.1";
    }

    private static string LoadOrCreateToken()
    {
        string path = Path.Combine(StoreDir, "iphone-web-token.txt");
        try
        {
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 16) return existing;
            }
        }
        catch { }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        try
        {
            Directory.CreateDirectory(StoreDir);
            File.WriteAllText(path, token);
        }
        catch { }
        return token;
    }

    private static string LoadIndexHtml()
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Blueipooth.iphone.html");
        if (s is null) return "<h1>Blueipooth: thiếu tài nguyên iphone.html</h1>";
        using var reader = new StreamReader(s, Encoding.UTF8);
        return reader.ReadToEnd()
            .Replace("{{HTTPS_PORT}}", HttpsPort.ToString())
            .Replace("{{PC_NAME}}", WebUtility.HtmlEncode(Environment.MachineName));
    }

    private static byte[]? TryRenderIconPng()
    {
        try
        {
            var sri = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
            if (sri?.Stream is null) return null;
            using var icon = new System.Drawing.Icon(sri.Stream, 256, 256);
            using var bmp = icon.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _clients.Values) c.Complete();
        if (_app is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch { }
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
        _leafCert.Dispose();
        _rootCa.Dispose();
    }

    private readonly record struct Outgoing(byte[] Data, WebSocketMessageType Type);

    private sealed class WebClient(WebSocket socket, string remote, CancellationTokenSource cts)
    {
        private readonly Channel<Outgoing> _queue = Channel.CreateBounded<Outgoing>(new BoundedChannelOptions(48)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        public WebSocket Socket { get; } = socket;
        public string Remote { get; } = remote;
        public volatile bool Listening;
        public volatile bool MicActive;

        public void Enqueue(Outgoing msg) => _queue.Writer.TryWrite(msg);

        public void EnqueueJson(object payload) =>
            Enqueue(new Outgoing(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text));

        public void Complete() => _queue.Writer.TryComplete();

        public void Disconnect()
        {
            Complete();
            try { cts.Cancel(); } catch { }
        }

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            await foreach (var msg in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (Socket.State != WebSocketState.Open) break;
                await Socket.SendAsync(msg.Data, msg.Type, true, ct).ConfigureAwait(false);
            }
        }
    }
}
