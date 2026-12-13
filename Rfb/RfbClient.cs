using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MacVNC.Rfb;

public enum EncodingPreset
{
    AutoZrle,       // ZRLE + CopyRect + Hextile + Zlib + Raw (best balance on LAN/Wi-Fi)
    LanUltraFast,   // CopyRect + Hextile + Raw + ZRLE (lowest CPU, ultra crisp & fast on Gigabit LAN)
    LanRaw          // CopyRect + Raw + ZRLE (zero compression latency on wired 1Gbps+ LAN)
}

public sealed class RfbStats
{
    public double Fps { get; init; }
    public double Mbps { get; init; }
    public double DecodeMs { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string DesktopName { get; init; } = "";
    public string AuthMethod { get; init; } = "";
    public string LastEncoding { get; init; } = "";
}

/// <summary>
/// Ultra-fast, macOS-first RFB 3.8 client (compatible with macOS Screen Sharing RFB 003.889).
/// Supports Apple ARD Security Type 30, VNC Auth Type 2, and None Type 1.
/// </summary>
public sealed class RfbClient : IDisposable
{
    private const int EncRaw = 0;
    private const int EncCopyRect = 1;
    private const int EncHextile = 5;
    private const int EncZlib = 6;
    private const int EncZrle = 16;
    private const int PseudoCursor = -239;
    private const int PseudoDesktopSize = -223;
    private const int PseudoLastRect = -224;
    private const int PseudoExtendedDesktopSize = -308;
    private const int PseudoFence = -312;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private Thread? _recvThread;
    private volatile bool _running;
    private readonly object _sendLock = new();

    private RfbFramebuffer? _framebuffer;
    private EncodingPreset _preset = EncodingPreset.AutoZrle;
    private volatile bool _encodingsDirty;
    private volatile bool _fullRefreshRequested;

    public RfbFramebuffer? Framebuffer => _framebuffer;
    public bool IsConnected => _running && _tcp is { Connected: true };
    public string DesktopName { get; private set; } = "";
    public string AuthMethod { get; private set; } = "";
    public int FramebufferWidth => _framebuffer?.Width ?? 0;
    public int FramebufferHeight => _framebuffer?.Height ?? 0;

    public event Action<int, int, string>? Connected;
    public event Action<int, int>? ResolutionChanged;
    public event Action? FrameUpdated;
    public event Action<RemoteCursorData>? CursorChanged;
    public event Action<string>? ServerClipboardReceived;
    public event Action<RfbStats>? StatsUpdated;
    public event Action<string>? Disconnected;

    public void Connect(
        string host,
        int port,
        string username,
        string password,
        EncodingPreset preset = EncodingPreset.AutoZrle,
        int timeoutMs = 6000)
    {
        Disconnect(silent: true);
        _preset = preset;

        var tcp = new TcpClient();
        tcp.NoDelay = true;
        tcp.ReceiveBufferSize = 4 * 1024 * 1024;
        tcp.SendBufferSize = 256 * 1024;

        var connectTask = tcp.ConnectAsync(host, port);
        if (!connectTask.Wait(timeoutMs))
        {
            tcp.Dispose();
            throw new TimeoutException($"Impossible de joindre {host}:{port} (délai dépassé). Vérifiez que le Mac est allumé et que le Partage d'écran est actif.");
        }
        if (connectTask.IsFaulted)
        {
            tcp.Dispose();
            throw connectTask.Exception?.InnerException ?? new IOException($"Échec de connexion à {host}:{port}.");
        }

        // Enable TCP KeepAlive to detect silent disconnects quickly
        try
        {
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { /* optional socket options */ }

        _tcp = tcp;
        _stream = tcp.GetStream();
        _stream.ReadTimeout = 10000;
        _stream.WriteTimeout = 5000;

        try
        {
            var reader = new RfbReader(_stream);
            PerformHandshake(reader, username, password);

            // Switch to normal operation timeout (allow idle screen with no updates)
            _stream.ReadTimeout = Timeout.Infinite;

            _running = true;
            Connected?.Invoke(_framebuffer!.Width, _framebuffer.Height, DesktopName);

            _recvThread = new Thread(() => ReceiveLoop(reader))
            {
                Name = "MacVNC-RFB-Recv",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _recvThread.Start();
        }
        catch
        {
            Disconnect(silent: true);
            throw;
        }
    }

    private void PerformHandshake(RfbReader reader, string username, string password)
    {
        // 1. Server ProtocolVersion (12 bytes: e.g. "RFB 003.889\n" on macOS)
        byte[] verBuf = new byte[12];
        reader.ReadExactly(verBuf, 0, 12);
        string serverVer = Encoding.ASCII.GetString(verBuf).Trim();
        if (!serverVer.StartsWith("RFB ", StringComparison.Ordinal))
            throw new InvalidDataException($"Réponse serveur non-RFB : {serverVer}");

        // Respond with standard RFB 3.8 (macOS 3.889 falls back cleanly and offers ARD Type 30)
        byte[] clientVer = Encoding.ASCII.GetBytes("RFB 003.008\n");
        WriteRaw(clientVer);

        // 2. Security Types
        byte secCount = reader.ReadByte();
        if (secCount == 0)
        {
            string reason = ReadStringBE(reader);
            throw new IOException($"Le serveur a refusé la connexion : {reason}");
        }

        byte[] secTypes = new byte[secCount];
        reader.ReadExactly(secTypes, 0, secCount);

        bool hasArd = Array.IndexOf(secTypes, (byte)30) >= 0;
        bool hasVncAuth = Array.IndexOf(secTypes, (byte)2) >= 0;
        bool hasNone = Array.IndexOf(secTypes, (byte)1) >= 0;

        byte chosen;
        if (hasArd && !string.IsNullOrWhiteSpace(username))
        {
            chosen = 30;
        }
        else if (hasVncAuth && string.IsNullOrWhiteSpace(username))
        {
            chosen = 2;
        }
        else if (hasArd)
        {
            chosen = 30;
        }
        else if (hasVncAuth)
        {
            chosen = 2;
        }
        else if (hasNone)
        {
            chosen = 1;
        }
        else
        {
            throw new NotSupportedException(
                $"Types de sécurité proposés par le serveur non pris en charge : [{string.Join(", ", secTypes)}].");
        }

        WriteRaw(new[] { chosen });

        // 3. Authenticate
        switch (chosen)
        {
            case 30:
                AuthMethod = "Apple ARD (DH-AES)";
                if (string.IsNullOrWhiteSpace(username))
                    throw new InvalidOperationException("Ce Mac exige un nom d'utilisateur macOS (Auth Apple Type 30). Renseignez votre nom d'utilisateur Mac.");
                PerformArdAuth(reader, username, password);
                break;

            case 2:
                AuthMethod = "VNC Auth (DES)";
                PerformVncAuth(reader, password);
                break;

            case 1:
                AuthMethod = "Aucune";
                break;
        }

        // 4. SecurityResult (RFB 3.8)
        uint secResult = reader.ReadUInt32BE();
        if (secResult != 0)
        {
            string detail = "";
            try
            {
                if (_stream is { DataAvailable: true })
                    detail = ReadStringBE(reader);
            }
            catch { }

            throw new UnauthorizedAccessException(
                string.IsNullOrWhiteSpace(detail)
                    ? "Authentification refusée par le Mac. Vérifiez le nom d'utilisateur et le mot de passe macOS."
                    : $"Authentification refusée : {detail}");
        }

        // 5. ClientInit (shared = 1 so we don't kick active macOS sessions)
        WriteRaw(new byte[] { 1 });

        // 6. ServerInit
        int width = reader.ReadUInt16BE();
        int height = reader.ReadUInt16BE();
        reader.Skip(16); // server default pixel format (we set our optimal BGRA32 format next)
        DesktopName = ReadStringBE(reader);

        _framebuffer = new RfbFramebuffer(width, height);

        // 7. SetPixelFormat -> 32-bit BGRA little-endian (zero conversion to WPF Bgr32!)
        SendSetPixelFormatBgra32();

        // 8. SetEncodings
        SendSetEncodings(_preset);

        // 9. Request initial full framebuffer
        SendFramebufferUpdateRequest(incremental: false, 0, 0, width, height);
    }

    private void PerformArdAuth(RfbReader reader, string username, string password)
    {
        ushort generator = reader.ReadUInt16BE();
        ushort keyLength = reader.ReadUInt16BE();
        if (keyLength is < 16 or > 2048)
            throw new InvalidDataException($"Longueur de clé DH ARD inattendue : {keyLength}");

        byte[] prime = new byte[keyLength];
        byte[] serverPub = new byte[keyLength];
        reader.ReadExactly(prime, 0, keyLength);
        reader.ReadExactly(serverPub, 0, keyLength);

        var (encryptedCreds, clientPub) = RfbCrypto.ComputeArdAuth(
            generator, keyLength, prime, serverPub, username, password);

        byte[] payload = new byte[128 + keyLength];
        Buffer.BlockCopy(encryptedCreds, 0, payload, 0, 128);
        Buffer.BlockCopy(clientPub, 0, payload, 128, keyLength);
        WriteRaw(payload);
    }

    private void PerformVncAuth(RfbReader reader, string password)
    {
        byte[] challenge = new byte[16];
        reader.ReadExactly(challenge, 0, 16);
        byte[] response = RfbCrypto.EncryptVncChallenge(challenge, password);
        WriteRaw(response);
    }

    private static string ReadStringBE(RfbReader reader)
    {
        uint len = reader.ReadUInt32BE();
        if (len == 0) return "";
        if (len > 1024 * 1024) throw new InvalidDataException("Longueur de chaîne RFB excessive.");
        byte[] data = new byte[len];
        reader.ReadExactly(data, 0, (int)len);
        return Encoding.UTF8.GetString(data);
    }

    private void ReceiveLoop(RfbReader reader)
    {
        using var zrleInflater = new ZlibChunkInflater();
        using var zlibInflater = new ZlibChunkInflater();

        byte[] scratch = new byte[512 * 1024];
        var swFrame = new Stopwatch();
        var swStats = Stopwatch.StartNew();
        int framesInWindow = 0;
        long bytesAtWindowStart = reader.TotalBytesRead;
        double lastDecodeMs = 0;
        string lastEncName = "ZRLE";

        try
        {
            while (_running)
            {
                byte msgType = reader.ReadByte();
                switch (msgType)
                {
                    case 0: // FramebufferUpdate
                    {
                        swFrame.Restart();
                        reader.ReadByte(); // padding
                        ushort numRects = reader.ReadUInt16BE();
                        bool resized = false;
                        bool anyVisualUpdate = false;

                        for (int i = 0; i < numRects; i++)
                        {
                            int rx = reader.ReadUInt16BE();
                            int ry = reader.ReadUInt16BE();
                            int rw = reader.ReadUInt16BE();
                            int rh = reader.ReadUInt16BE();
                            int encoding = reader.ReadInt32BE();

                            if (encoding == PseudoLastRect)
                                break;

                            switch (encoding)
                            {
                                case EncRaw:
                                {
                                    lastEncName = "Raw";
                                    int bytes = rw * rh * 4;
                                    EnsureSize(ref scratch, bytes);
                                    reader.ReadExactly(scratch, 0, bytes);
                                    lock (_framebuffer!.SyncRoot)
                                        RfbDecoders.DecodeRaw(_framebuffer, rx, ry, rw, rh, scratch.AsSpan(0, bytes));
                                    anyVisualUpdate = true;
                                    break;
                                }

                                case EncCopyRect:
                                {
                                    int srcX = reader.ReadUInt16BE();
                                    int srcY = reader.ReadUInt16BE();
                                    lock (_framebuffer!.SyncRoot)
                                        RfbDecoders.DecodeCopyRect(_framebuffer, rx, ry, rw, rh, srcX, srcY);
                                    anyVisualUpdate = true;
                                    break;
                                }

                                case EncHextile:
                                {
                                    lastEncName = "Hextile";
                                    lock (_framebuffer!.SyncRoot)
                                        RfbDecoders.DecodeHextile(_framebuffer, rx, ry, rw, rh, reader);
                                    anyVisualUpdate = true;
                                    break;
                                }

                                case EncZlib:
                                {
                                    lastEncName = "Zlib";
                                    int compLen = (int)reader.ReadUInt32BE();
                                    EnsureSize(ref scratch, compLen);
                                    reader.ReadExactly(scratch, 0, compLen);
                                    var raw = zlibInflater.InflateChunk(scratch, 0, compLen);
                                    lock (_framebuffer!.SyncRoot)
                                        RfbDecoders.DecodeRaw(_framebuffer, rx, ry, rw, rh, raw);
                                    anyVisualUpdate = true;
                                    break;
                                }

                                case EncZrle:
                                {
                                    lastEncName = "ZRLE";
                                    int compLen = (int)reader.ReadUInt32BE();
                                    EnsureSize(ref scratch, compLen);
                                    reader.ReadExactly(scratch, 0, compLen);
                                    var decoded = zrleInflater.InflateChunk(scratch, 0, compLen);
                                    lock (_framebuffer!.SyncRoot)
                                        RfbDecoders.DecodeZrle(_framebuffer, rx, ry, rw, rh, decoded);
                                    anyVisualUpdate = true;
                                    break;
                                }

                                case PseudoCursor:
                                {
                                    int pixBytes = rw * rh * 4;
                                    int maskBytes = ((rw + 7) / 8) * rh;
                                    byte[] pix = pixBytes > 0 ? new byte[pixBytes] : Array.Empty<byte>();
                                    byte[] mask = maskBytes > 0 ? new byte[maskBytes] : Array.Empty<byte>();
                                    if (pixBytes > 0) reader.ReadExactly(pix, 0, pixBytes);
                                    if (maskBytes > 0) reader.ReadExactly(mask, 0, maskBytes);
                                    var cursor = RfbDecoders.DecodeCursor(rx, ry, rw, rh, pix, mask);
                                    CursorChanged?.Invoke(cursor);
                                    break;
                                }

                                case PseudoDesktopSize:
                                {
                                    _framebuffer!.Resize(rw, rh);
                                    resized = true;
                                    ResolutionChanged?.Invoke(rw, rh);
                                    break;
                                }

                                case PseudoExtendedDesktopSize:
                                {
                                    // Read screen layout header: 1 byte count + 3 bytes pad + count * 16 bytes
                                    byte numScreens = reader.ReadByte();
                                    reader.Skip(3 + numScreens * 16);
                                    if (rw > 0 && rh > 0)
                                    {
                                        _framebuffer!.Resize(rw, rh);
                                        resized = true;
                                        ResolutionChanged?.Invoke(rw, rh);
                                    }
                                    break;
                                }

                                default:
                                    throw new NotSupportedException($"Encodage RFB inconnu reçu : {encoding}");
                            }
                        }

                        swFrame.Stop();
                        lastDecodeMs = swFrame.Elapsed.TotalMilliseconds;
                        framesInWindow++;

                        if (anyVisualUpdate)
                            FrameUpdated?.Invoke();

                        // Apply pending encoding preset change cleanly between frames
                        if (_encodingsDirty)
                        {
                            _encodingsDirty = false;
                            SendSetEncodings(_preset);
                        }

                        // Immediately request next frame for lowest latency
                        bool needFull = resized || _fullRefreshRequested;
                        _fullRefreshRequested = false;
                        SendFramebufferUpdateRequest(!needFull, 0, 0, _framebuffer!.Width, _framebuffer.Height);

                        if (swStats.ElapsedMilliseconds >= 500)
                        {
                            double secs = swStats.Elapsed.TotalSeconds;
                            long bytesNow = reader.TotalBytesRead;
                            double mbps = ((bytesNow - bytesAtWindowStart) * 8.0) / (secs * 1_000_000.0);
                            double fps = framesInWindow / secs;

                            StatsUpdated?.Invoke(new RfbStats
                            {
                                Fps = fps,
                                Mbps = mbps,
                                DecodeMs = lastDecodeMs,
                                Width = _framebuffer.Width,
                                Height = _framebuffer.Height,
                                DesktopName = DesktopName,
                                AuthMethod = AuthMethod,
                                LastEncoding = lastEncName
                            });

                            framesInWindow = 0;
                            bytesAtWindowStart = bytesNow;
                            swStats.Restart();
                        }
                        break;
                    }

                    case 1: // SetColourMapEntries (skip)
                    {
                        reader.ReadByte(); // pad
                        reader.ReadUInt16BE(); // firstColor
                        ushort count = reader.ReadUInt16BE();
                        reader.Skip(count * 6);
                        break;
                    }

                    case 2: // Bell
                        break;

                    case 3: // ServerCutText
                    {
                        reader.Skip(3);
                        uint len = reader.ReadUInt32BE();
                        if (len > 0 && len <= 4 * 1024 * 1024)
                        {
                            byte[] txt = new byte[len];
                            reader.ReadExactly(txt, 0, (int)len);
                            // macOS Screen Sharing often sends UTF-8 or Latin-1
                            string text = DecodeClipboardText(txt);
                            ServerClipboardReceived?.Invoke(text);
                        }
                        else if (len > 0)
                        {
                            reader.Skip((int)len);
                        }
                        break;
                    }

                    case 150: // EndOfContinuousUpdates
                        break;

                    case 248: // Fence
                    {
                        reader.Skip(3);
                        uint flags = reader.ReadUInt32BE();
                        byte len = reader.ReadByte();
                        byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                        if (len > 0) reader.ReadExactly(payload, 0, len);
                        if ((flags & 0x80000000u) != 0)
                        {
                            // Reply to fence request (clear request bit)
                            SendFence(flags & ~0x80000000u, payload);
                        }
                        break;
                    }

                    default:
                        throw new InvalidDataException($"Message serveur RFB inconnu : {msgType}");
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

    private static string DecodeClipboardText(byte[] bytes)
    {
        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes);
        }
        catch
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static void EnsureSize(ref byte[] buf, int needed)
    {
        if (buf.Length < needed)
            buf = new byte[Math.Max(needed, buf.Length * 2)];
    }

    private void SendSetPixelFormatBgra32()
    {
        byte[] msg = new byte[20];
        msg[0] = 0; // SetPixelFormat
        // padding [1..3]
        msg[4] = 32; // bits-per-pixel
        msg[5] = 24; // depth
        msg[6] = 0;  // big-endian-flag = 0 (little-endian)
        msg[7] = 1;  // true-colour-flag = 1
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), 255);  // red-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(12, 2), 255); // blue-max
        msg[14] = 16; // red-shift   -> BGRA in LE memory
        msg[15] = 8;  // green-shift
        msg[16] = 0;  // blue-shift
        WriteRaw(msg);
    }

    private void SendSetEncodings(EncodingPreset preset)
    {
        int[] encs = preset switch
        {
            EncodingPreset.LanRaw => new[]
            {
                EncCopyRect, EncRaw, EncHextile, EncZrle, EncZlib,
                PseudoCursor, PseudoDesktopSize, PseudoExtendedDesktopSize, PseudoLastRect, PseudoFence
            },
            EncodingPreset.LanUltraFast => new[]
            {
                EncCopyRect, EncHextile, EncZrle, EncRaw, EncZlib,
                PseudoCursor, PseudoDesktopSize, PseudoExtendedDesktopSize, PseudoLastRect, PseudoFence
            },
            _ => new[]
            {
                EncCopyRect, EncZrle, EncHextile, EncZlib, EncRaw,
                PseudoCursor, PseudoDesktopSize, PseudoExtendedDesktopSize, PseudoLastRect, PseudoFence
            }
        };

        byte[] msg = new byte[4 + encs.Length * 4];
        msg[0] = 2; // SetEncodings
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)encs.Length);
        for (int i = 0; i < encs.Length; i++)
            BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4 + i * 4, 4), encs[i]);
        WriteRaw(msg);
    }

    public void SetEncodingPreset(EncodingPreset preset)
    {
        _preset = preset;
        _encodingsDirty = true;
    }

    public void RequestFullRefresh()
    {
        _fullRefreshRequested = true;
        if (IsConnected && _framebuffer != null)
        {
            try
            {
                SendFramebufferUpdateRequest(false, 0, 0, _framebuffer.Width, _framebuffer.Height);
            }
            catch { }
        }
    }

    private void SendFramebufferUpdateRequest(bool incremental, int x, int y, int w, int h)
    {
        Span<byte> msg = stackalloc byte[10];
        msg[0] = 3; // FramebufferUpdateRequest
        msg[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(2, 2), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(4, 2), (ushort)Math.Clamp(y, 0, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(6, 2), (ushort)Math.Clamp(w, 0, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(8, 2), (ushort)Math.Clamp(h, 0, 65535));
        WriteRaw(msg);
    }

    public void SendKeyEvent(uint keySym, bool down)
    {
        if (!_running) return;
        Span<byte> msg = stackalloc byte[8];
        msg[0] = 4; // KeyEvent
        msg[1] = down ? (byte)1 : (byte)0;
        msg[2] = 0;
        msg[3] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(msg.Slice(4, 4), keySym);
        TryWrite(msg);
    }

    public void SendPointerEvent(byte buttonMask, int x, int y)
    {
        if (!_running) return;
        Span<byte> msg = stackalloc byte[6];
        msg[0] = 5; // PointerEvent
        msg[1] = buttonMask;
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(2, 2), (ushort)Math.Clamp(x, 0, 65535));
        BinaryPrimitives.WriteUInt16BigEndian(msg.Slice(4, 2), (ushort)Math.Clamp(y, 0, 65535));
        TryWrite(msg);
    }

    public void SendClientCutText(string text)
    {
        if (!_running || string.IsNullOrEmpty(text)) return;
        // Standard RFB uses Latin-1; macOS Screen Sharing also handles UTF-8 or Latin-1.
        // Normalize CRLF -> LF for macOS!
        string normalized = text.Replace("\r\n", "\n");
        byte[] bytes = Encoding.Latin1.GetBytes(normalized);
        byte[] msg = new byte[8 + bytes.Length];
        msg[0] = 6; // ClientCutText
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), (uint)bytes.Length);
        Buffer.BlockCopy(bytes, 0, msg, 8, bytes.Length);
        TryWrite(msg);
    }

    private void SendFence(uint flags, byte[] payload)
    {
        byte[] msg = new byte[9 + payload.Length];
        msg[0] = 248;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), flags);
        msg[8] = (byte)payload.Length;
        if (payload.Length > 0)
            Buffer.BlockCopy(payload, 0, msg, 9, payload.Length);
        TryWrite(msg);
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
        catch
        {
            // Receive loop will report disconnection cleanly
        }
    }

    public void Disconnect(bool silent = false)
    {
        bool wasRunning = _running;
        _running = false;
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
