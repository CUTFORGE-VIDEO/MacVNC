using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MacVNC.Rfb;

namespace MacVNC.Turbo;

public readonly record struct TurboStreamProfile(string Label, int Width, int Height, int Fps, int BitrateKbps);

public sealed class MacLockedException : InvalidOperationException
{
    public MacLockedException(string message) : base(message) { }
}

/// <summary>
/// High-speed 60-120 FPS client for MacVNCServer (ScreenCaptureKit + VideoToolbox H.264 -> RTX 4090 NVDEC D3D11).
/// Includes automatic sleeping-display wake, adaptive anti-congestion bitrate, and real-time RTT telemetry.
/// </summary>
public sealed class TurboClient : IDisposable
{
    public static readonly TurboStreamProfile[] Presets =
    {
        new("2.5K · 120 FPS", 2560, 1440, 120, 42000),
        new("4K · 120 FPS",   3840, 2160, 120, 70000),
        new("4K · 60 FPS",    3840, 2160, 60,  55000),
        new("2.5K · 60 FPS",  2560, 1440, 60,  30000),
        new("1080p · 120 FPS",1920, 1080, 120, 24000),
    };

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private Thread? _recvThread;
    private Timer? _pingTimer;
    private Timer? _wakeKeepAliveTimer;
    private volatile bool _running;
    private readonly object _sendLock = new();

    private RfbFramebuffer? _framebuffer;
    private D3D11VideoPresenter? _gpuPresenter;
    private TurboStreamProfile _baseProfile = Presets[0];
    private int _currentBitrateKbps = 42000;
    private int _highRttStreak;
    private int _lowRttStreak;
    private long _lastReconfigTicks;
    private double _lastRttMs;
    private long _lastFrameTicks;
    private long _lastInputTicks;
    private long _lastRecoveryAttemptTicks;
    private int _recoveryAttempts;
    private string _connectedHost = "";
    private int _connectedPort = 5950;
    private string _lastModeTag = "NVDEC D3D11 240Hz";

    public RfbFramebuffer? Framebuffer => _framebuffer;
    public bool IsConnected => _running && _tcp is { Connected: true };
    public int FramebufferWidth => _framebuffer?.Width ?? 0;
    public int FramebufferHeight => _framebuffer?.Height ?? 0;
    public bool MacAccessibilityGranted { get; private set; } = true;
    public bool IsHardwareNvdecActive { get; private set; }
    public bool AdaptiveBitrate { get; set; } = false;
    public bool IsNetworkCongested { get; private set; }
    public double LastRttMs => _lastRttMs;

    public void SetGpuPresenter(D3D11VideoPresenter? presenter) => _gpuPresenter = presenter;

    public event Action<int, int, string>? Connected;
    public event Action<int, int>? ResolutionChanged;
    public event Action? FrameUpdated;
    public event Action<string>? ServerClipboardReceived;
    public event Action<RfbStats>? StatsUpdated;
    public event Action<string>? Disconnected;

    public void Connect(
        string host,
        int port,
        string password,
        TurboStreamProfile profile,
        int timeoutMs = 5000)
    {
        Disconnect(silent: true);
        _baseProfile = profile;
        _currentBitrateKbps = profile.BitrateKbps;
        _highRttStreak = 0;
        _lowRttStreak = 0;
        IsNetworkCongested = false;

        // Wake sleeping Mac display automatically via wake-helper (port + 1 = 5951) if present
        string wakeReply = TryWakeMacDisplay(host, port + 1, waitForReply: true);
        if (wakeReply.StartsWith("LOCKED", StringComparison.OrdinalIgnoreCase))
        {
            throw new MacLockedException(
                "Le Mac est verrouillé (écran de verrouillage macOS) : déverrouille-le en 1 clic via VNC/ARD, puis repasse en ⚡ Turbo 120 FPS.");
        }

        ConnectInternal(host, port, password, profile, timeoutMs, allowWakeRetry: true);
    }

    private static string TryWakeMacDisplay(string host, int wakePort, bool waitForReply)
    {
        if (wakePort is < 1 or > 65535) return "";
        try
        {
            using var wakeTcp = new TcpClient { NoDelay = true };
            if (!wakeTcp.ConnectAsync(host, wakePort).Wait(800)) return "";
            if (waitForReply)
            {
                using var ns = wakeTcp.GetStream();
                ns.ReadTimeout = 1500;
                byte[] buf = new byte[16];
                int n = ns.Read(buf, 0, buf.Length);
                return n > 0 ? Encoding.ASCII.GetString(buf, 0, n).Trim() : "";
            }
        }
        catch { }
        return "";
    }

    private void ConnectInternal(
        string host,
        int port,
        string password,
        TurboStreamProfile profile,
        int timeoutMs,
        bool allowWakeRetry)
    {

        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = 4 * 1024 * 1024,
            SendBufferSize = 256 * 1024
        };

        var connectTask = tcp.ConnectAsync(host, port);
        if (!connectTask.Wait(timeoutMs))
        {
            tcp.Dispose();
            throw new TimeoutException($"MacVNCServer injoignable sur {host}:{port}. Vérifiez que MacVNCServer est lancé sur le Mac.");
        }
        if (connectTask.IsFaulted)
        {
            tcp.Dispose();
            throw connectTask.Exception?.InnerException ?? new IOException($"Connexion refusée sur {host}:{port}.");
        }

        try
        {
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { }

        _tcp = tcp;
        _stream = tcp.GetStream();
        _stream.ReadTimeout = 8000;
        _stream.WriteTimeout = 5000;

        try
        {
            var reader = new RfbReader(_stream);

            // 1. Read Server Hello (40 bytes: "MVNC" + ver + 3 pad + 32-byte nonce)
            byte[] hello = new byte[40];
            reader.ReadExactly(hello, 0, 40);
            if (hello[0] != (byte)'M' || hello[1] != (byte)'V' || hello[2] != (byte)'N' || hello[3] != (byte)'C')
                throw new InvalidDataException("Le serveur sur ce port n'est pas MacVNCServer (Turbo H.264).");

            byte[] nonce = new byte[32];
            Buffer.BlockCopy(hello, 8, nonce, 0, 32);

            // 2. Send HMAC-SHA256(password, nonce) + requested stream params (42 bytes)
            byte[] key = Encoding.UTF8.GetBytes(password ?? "");
            byte[] mac = HMACSHA256.HashData(key, nonce);

            byte[] reply = new byte[42];
            Buffer.BlockCopy(mac, 0, reply, 0, 32);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(32, 2), (ushort)profile.Width);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(34, 2), (ushort)profile.Height);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(36, 2), (ushort)profile.Fps);
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(38, 4), (uint)profile.BitrateKbps);
            WriteRaw(reply);

            // 3. Read Server Response (12 bytes)
            byte[] resp = new byte[12];
            reader.ReadExactly(resp, 0, 12);
            byte status = resp[0];
            if (status == 1)
                throw new UnauthorizedAccessException("Mot de passe Turbo refusé par MacVNCServer.");
            if (status == 2)
                throw new InvalidOperationException("Permission 'Enregistrement de l'écran' manquante sur le Mac (Réglages Système > Confidentialité et sécurité > Enregistrement de l'écran > MacVNCServer).");
            if (status == 3 && allowWakeRetry)
            {
                // Mac display was asleep — wake it via 5951, wait 700ms, and retry once automatically
                Disconnect(silent: true);
                string reply2 = TryWakeMacDisplay(host, port + 1, waitForReply: true);
                if (reply2.StartsWith("LOCKED", StringComparison.OrdinalIgnoreCase))
                    throw new MacLockedException("Le Mac est verrouillé : déverrouille-le en 1 clic via VNC/ARD puis repasse en ⚡ Turbo 120 FPS.");
                Thread.Sleep(700);
                ConnectInternal(host, port, password ?? "", profile, timeoutMs, allowWakeRetry: false);
                return;
            }
            if (status != 0)
                throw new IOException($"MacVNCServer a renvoyé une erreur de démarrage capture (code {status}).");

            int streamW = BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(1, 2));
            int streamH = BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(3, 2));
            int fpsCap = BinaryPrimitives.ReadUInt16BigEndian(resp.AsSpan(9, 2));
            MacAccessibilityGranted = (resp[11] & 1) != 0;

            _framebuffer = new RfbFramebuffer(streamW, streamH);
            _connectedHost = host;
            _connectedPort = port;
            _lastFrameTicks = Stopwatch.GetTimestamp();
            _lastInputTicks = 0;
            _recoveryAttempts = 0;
            _stream.ReadTimeout = Timeout.Infinite;
            _running = true;

            string title = $"Mac Turbo H.264 ({fpsCap} Hz)";
            Connected?.Invoke(streamW, streamH, title);

            _pingTimer = new Timer(_ => SendPing(), null, 500, 1500);
            _wakeKeepAliveTimer = new Timer(_ => TryWakeMacDisplay(host, port + 1, waitForReply: false), null, 45_000, 45_000);

            _recvThread = new Thread(() => ReceiveLoop(reader, streamW, streamH))
            {
                Name = "MacVNC-Turbo-Decode",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _recvThread.Start();
        }
        catch
        {
            Disconnect(silent: true);
            throw;
        }
    }

    private void ReceiveLoop(RfbReader reader, int initialW, int initialH)
    {
        using var decoder = new MfH264Decoder(initialW, initialH, _gpuPresenter);
        IsHardwareNvdecActive = decoder.IsHardwareNvdecActive;
        byte[] payload = new byte[512 * 1024];
        var swFrame = new Stopwatch();
        var swStats = Stopwatch.StartNew();
        int framesInWindow = 0;
        long bytesAtStart = reader.TotalBytesRead;
        double lastDecodeMs = 0;
        int curW = initialW;
        int curH = initialH;

        try
        {
            while (_running)
            {
                byte msgType = reader.ReadByte();
                int len = (int)reader.ReadUInt32BE();
                if (len < 0 || len > 16 * 1024 * 1024)
                    throw new InvalidDataException($"Trame Turbo invalide (taille {len}).");

                if (len > payload.Length)
                    payload = new byte[Math.Max(len, payload.Length * 2)];
                if (len > 0)
                    reader.ReadExactly(payload, 0, len);

                switch (msgType)
                {
                    case 0x01: // VideoFrame (H.264 Annex-B)
                    {
                        if (len <= 13) break;
                        long tsMicros = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
                        int fw = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(8, 2));
                        int fh = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(10, 2));

                        bool resized = fw > 0 && fh > 0 && (fw != curW || fh != curH);
                        swFrame.Restart();
                        bool ok = decoder.DecodeFrame(payload, 13, len - 13, fw, fh, tsMicros, _framebuffer!, out bool presentedDirectGpu);
                        swFrame.Stop();
                        lastDecodeMs = swFrame.Elapsed.TotalMilliseconds;

                        if (resized)
                        {
                            curW = fw;
                            curH = fh;
                            _framebuffer!.Resize(fw, fh);
                            ResolutionChanged?.Invoke(fw, fh);
                        }

                        if (ok)
                        {
                            framesInWindow++;
                            _lastFrameTicks = Stopwatch.GetTimestamp();
                            _recoveryAttempts = 0;
                            if (!presentedDirectGpu)
                                FrameUpdated?.Invoke();
                        }

                        if (swStats.ElapsedMilliseconds >= 500)
                        {
                            double secs = swStats.Elapsed.TotalSeconds;
                            long nowBytes = reader.TotalBytesRead;
                            double mbps = ((nowBytes - bytesAtStart) * 8.0) / (secs * 1_000_000.0);
                            double fps = framesInWindow / secs;
                            _lastModeTag = decoder.IsHardwareNvdecActive
                                ? (_gpuPresenter?.AllowTearing == true ? "NVDEC D3D11 240Hz" : "NVDEC D3D11")
                                : "H.264 CPU";
                            string congTag = IsNetworkCongested ? $" ⚠ Auto {_currentBitrateKbps / 1000}M" : "";

                            StatsUpdated?.Invoke(new RfbStats
                            {
                                Fps = fps,
                                Mbps = mbps,
                                DecodeMs = lastDecodeMs,
                                Width = curW,
                                Height = curH,
                                DesktopName = "Mac Turbo",
                                AuthMethod = "HMAC-SHA256",
                                LastEncoding = $"{_lastModeTag}{congTag} · {lastDecodeMs:F1}ms · {_lastRttMs:F1}ms"
                            });

                            framesInWindow = 0;
                            bytesAtStart = nowBytes;
                            swStats.Restart();
                        }
                        break;
                    }

                    case 0x02: // ClipboardFromMac
                    {
                        if (len > 0)
                        {
                            string text = Encoding.UTF8.GetString(payload, 0, len);
                            ServerClipboardReceived?.Invoke(text);
                        }
                        break;
                    }

                    case 0x03: // Pong
                    {
                        if (len >= 8)
                        {
                            long sentTicks = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
                            long delta = Stopwatch.GetTimestamp() - sentTicks;
                            _lastRttMs = delta * 1000.0 / Stopwatch.Frequency;
                            EvaluateAdaptiveBitrate(_lastRttMs);

                            // If screen has been static for > 1.5s, refresh telemetry cleanly with live RTT
                            double idleSec = (Stopwatch.GetTimestamp() - _lastFrameTicks) / (double)Stopwatch.Frequency;
                            if (idleSec >= 1.5 && _lastFrameTicks > 0)
                            {
                                string congTag = IsNetworkCongested ? " ⚠ Réseau lent" : "";
                                StatsUpdated?.Invoke(new RfbStats
                                {
                                    Fps = 0,
                                    Mbps = 0,
                                    DecodeMs = lastDecodeMs,
                                    Width = curW,
                                    Height = curH,
                                    DesktopName = "Mac Turbo",
                                    AuthMethod = "HMAC-SHA256",
                                    LastEncoding = $"{_lastModeTag}{congTag} · Image fixe · {_lastRttMs:F1}ms"
                                });
                            }
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (_running)
            {
                _running = false;
                Disconnected?.Invoke(ex.Message);
            }
        }
    }

    public void SendMouseEvent(byte action, float normX, float normY, short scrollDX = 0, short scrollDY = 0)
    {
        if (!_running) return;
        _lastInputTicks = Stopwatch.GetTimestamp();
        Span<byte> msg = stackalloc byte[5 + 13];
        msg[0] = 0x10;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(1, 4), 13);
        msg[5] = action;
        BinaryPrimitives.WriteSingleBigEndian(msg.Slice(6, 4), Math.Clamp(normX, 0f, 1f));
        BinaryPrimitives.WriteSingleBigEndian(msg.Slice(10, 4), Math.Clamp(normY, 0f, 1f));
        BinaryPrimitives.WriteInt16BigEndian(msg.Slice(14, 2), scrollDX);
        BinaryPrimitives.WriteInt16BigEndian(msg.Slice(16, 2), scrollDY);
        TryWrite(msg);
    }

    public void SendKeyEvent(bool isDown, byte modMask, ushort macKeyCode, uint unicodeScalar)
    {
        if (!_running) return;
        _lastInputTicks = Stopwatch.GetTimestamp();
        Span<byte> msg = stackalloc byte[5 + 8];
        msg[0] = 0x11;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(1, 4), 8);
        msg[5] = isDown ? (byte)1 : (byte)0;
        msg[6] = modMask;
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(7, 2), macKeyCode);
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(9, 4), unicodeScalar);
        TryWrite(msg);
    }

    public void SendClipboard(string text)
    {
        if (!_running || string.IsNullOrEmpty(text)) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"));
        SendFramed(0x12, bytes);
    }

    public void ReconfigureStream(TurboStreamProfile profile)
    {
        _baseProfile = profile;
        _currentBitrateKbps = profile.BitrateKbps;
        _highRttStreak = 0;
        _lowRttStreak = 0;
        IsNetworkCongested = false;
        SendReconfigureRaw(profile.Width, profile.Height, profile.Fps, profile.BitrateKbps);
    }

    private void EvaluateAdaptiveBitrate(double rttMs)
    {
        if (!_running) return;

        // Real saturation threshold (> 65 ms sustained across 3 pings; normal 4K keyframe in-band TCP serialization is ~15-30 ms)
        if (rttMs > 65.0)
        {
            _highRttStreak++;
            _lowRttStreak = 0;
            if (_highRttStreak >= 3)
            {
                IsNetworkCongested = true;

                // Only reconfigure ScreenCaptureKit if user explicitly enabled AdaptiveBitrate, RTT is severe (> 120ms),
                // and at least 20 seconds elapsed since last reconfigure (prevents restart storms!).
                double sinceReconfig = (Stopwatch.GetTimestamp() - _lastReconfigTicks) / (double)Stopwatch.Frequency;
                if (AdaptiveBitrate && rttMs > 120.0 && sinceReconfig >= 20.0)
                {
                    int nextBitrate = Math.Max(12000, _currentBitrateKbps / 2);
                    if (nextBitrate < _currentBitrateKbps)
                    {
                        _currentBitrateKbps = nextBitrate;
                        _highRttStreak = 0;
                        _lastReconfigTicks = Stopwatch.GetTimestamp();
                        int safeFps = _currentBitrateKbps <= 15000 ? 60 : _baseProfile.Fps;
                        SendReconfigureRaw(_baseProfile.Width, _baseProfile.Height, safeFps, _currentBitrateKbps);
                    }
                }
            }
        }
        else if (rttMs < 25.0)
        {
            _highRttStreak = 0;
            if (IsNetworkCongested || _currentBitrateKbps < _baseProfile.BitrateKbps)
            {
                _lowRttStreak++;
                double sinceReconfig = (Stopwatch.GetTimestamp() - _lastReconfigTicks) / (double)Stopwatch.Frequency;
                if (_lowRttStreak >= 6)
                {
                    _lowRttStreak = 0;
                    IsNetworkCongested = false;
                    if (AdaptiveBitrate && _currentBitrateKbps < _baseProfile.BitrateKbps && sinceReconfig >= 20.0)
                    {
                        _currentBitrateKbps = _baseProfile.BitrateKbps;
                        _lastReconfigTicks = Stopwatch.GetTimestamp();
                        SendReconfigureRaw(_baseProfile.Width, _baseProfile.Height, _baseProfile.Fps, _baseProfile.BitrateKbps);
                    }
                }
            }
        }
    }

    private void SendReconfigureRaw(int width, int height, int fps, int bitrateKbps)
    {
        if (!_running) return;
        Span<byte> msg = stackalloc byte[5 + 10];
        msg[0] = 0x13;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(1, 4), 10);
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(5, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(9, 2), (ushort)fps);
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(11, 4), (uint)bitrateKbps);
        TryWrite(msg);
    }

    public void RequestKeyframe()
    {
        if (!_running) return;
        Span<byte> msg = stackalloc byte[5];
        msg[0] = 0x14;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(1, 4), 0);
        TryWrite(msg);
    }

    public void SendTypeText(string text)
    {
        if (!_running || string.IsNullOrEmpty(text)) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        SendFramed(0x16, bytes);
    }

    private void SendPing()
    {
        if (!_running) return;

        // Self-healing watchdog: if user sent mouse/keyboard input but macOS SCStream produced 0 frames
        // for > 2.5s (e.g. brief HDMI/display sleep killed SCStream), automatically wake & restart SCStream!
        long now = Stopwatch.GetTimestamp();
        if (_lastInputTicks > _lastFrameTicks && _lastFrameTicks > 0)
        {
            double sinceInput = (now - _lastInputTicks) / (double)Stopwatch.Frequency;
            double sinceFrame = (now - _lastFrameTicks) / (double)Stopwatch.Frequency;
            double sinceRecovery = (now - _lastRecoveryAttemptTicks) / (double)Stopwatch.Frequency;
            if (sinceInput <= 8.0 && sinceFrame >= 2.5 && sinceRecovery >= 3.0)
            {
                _lastRecoveryAttemptTicks = now;
                _recoveryAttempts++;
                if (_recoveryAttempts == 1)
                {
                    // Wake display + ask MacVNCServer to restart SCStream live
                    TryWakeMacDisplay(_connectedHost, _connectedPort + 1, waitForReply: true);
                    SendReconfigureRaw(_baseProfile.Width, _baseProfile.Height, _baseProfile.Fps, _baseProfile.BitrateKbps);
                }
                else
                {
                    // Stream still dead -> disconnect cleanly so AutoReconnect rebuilds fresh session
                    Disconnect(silent: false);
                    return;
                }
            }
        }

        Span<byte> msg = stackalloc byte[5 + 8];
        msg[0] = 0x15;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(1, 4), 8);
        BinaryPrimitives.WriteInt64BigEndian(msg.Slice(5, 8), now);
        TryWrite(msg);
    }

    private void SendFramed(byte type, byte[] data)
    {
        byte[] packet = new byte[5 + data.Length];
        packet[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1, 4), (uint)data.Length);
        Buffer.BlockCopy(data, 0, packet, 5, data.Length);
        TryWrite(packet);
    }

    private void WriteRaw(ReadOnlySpan<byte> data)
    {
        lock (_sendLock)
        {
            if (_stream == null) throw new IOException("Non connecté.");
            _stream.Write(data);
        }
    }

    private void TryWrite(ReadOnlySpan<byte> data)
    {
        try
        {
            lock (_sendLock)
            {
                _stream?.Write(data);
            }
        }
        catch { }
    }

    public void Disconnect(bool silent = false)
    {
        bool wasRunning = _running;
        _running = false;
        _pingTimer?.Dispose();
        _pingTimer = null;
        _wakeKeepAliveTimer?.Dispose();
        _wakeKeepAliveTimer = null;
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); } catch { }
        _stream = null;
        _tcp = null;

        if (wasRunning && !silent)
            Disconnected?.Invoke("Déconnecté.");
    }

    public void Dispose()
    {
        Disconnect(silent: true);
    }
}
