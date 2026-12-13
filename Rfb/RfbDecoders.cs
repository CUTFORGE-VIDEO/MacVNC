using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace MacVNC.Rfb;

/// <summary>
/// Thread-safe 32-bit BGRA framebuffer with dirty bounding box coalescing.
/// Pixel memory layout matches WPF PixelFormats.Bgr32 (B, G, R, 0xFF) directly.
/// </summary>
public sealed class RfbFramebuffer
{
    public readonly object SyncRoot = new();
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * 4;
    public byte[] Pixels { get; private set; } = Array.Empty<byte>();
    public long Generation { get; private set; }

    private bool _hasDirty;
    private int _dirtyLeft;
    private int _dirtyTop;
    private int _dirtyRight;
    private int _dirtyBottom;

    public RfbFramebuffer(int width, int height)
    {
        Resize(width, height);
    }

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        lock (SyncRoot)
        {
            if (Width == width && Height == height && Pixels.Length == width * height * 4)
                return;

            Width = width;
            Height = height;
            Pixels = new byte[width * height * 4];
            Generation++;
            MarkDirtyLocked(0, 0, width, height);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkDirtyLocked(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        int x1 = Math.Clamp(x, 0, Width);
        int y1 = Math.Clamp(y, 0, Height);
        int x2 = Math.Clamp(x + w, 0, Width);
        int y2 = Math.Clamp(y + h, 0, Height);
        if (x2 <= x1 || y2 <= y1) return;

        if (!_hasDirty)
        {
            _hasDirty = true;
            _dirtyLeft = x1;
            _dirtyTop = y1;
            _dirtyRight = x2;
            _dirtyBottom = y2;
        }
        else
        {
            if (x1 < _dirtyLeft) _dirtyLeft = x1;
            if (y1 < _dirtyTop) _dirtyTop = y1;
            if (x2 > _dirtyRight) _dirtyRight = x2;
            if (y2 > _dirtyBottom) _dirtyBottom = y2;
        }
    }

    public bool TryConsumeDirtyLocked(out int x, out int y, out int w, out int h)
    {
        if (!_hasDirty)
        {
            x = y = w = h = 0;
            return false;
        }
        x = _dirtyLeft;
        y = _dirtyTop;
        w = _dirtyRight - _dirtyLeft;
        h = _dirtyBottom - _dirtyTop;
        _hasDirty = false;
        return w > 0 && h > 0;
    }

    public void MarkFullDirty()
    {
        lock (SyncRoot)
        {
            MarkDirtyLocked(0, 0, Width, Height);
        }
    }
}

public sealed class RemoteCursorData
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int HotspotX { get; init; }
    public int HotspotY { get; init; }
    public byte[] BgraPixels { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Persistent zlib stream inflater for RFB Zlib (6) and ZRLE (16) encodings.
/// Maintains a single continuous LZ77 sliding window across Z_SYNC_FLUSH rectangles.
/// </summary>
public sealed class ZlibChunkInflater : IDisposable
{
    private readonly ChunkedFeedStream _feed = new();
    private readonly ZLibStream _zlib;
    private byte[] _outBuf = new byte[256 * 1024];

    public ZlibChunkInflater()
    {
        _zlib = new ZLibStream(_feed, CompressionMode.Decompress, leaveOpen: true);
    }

    /// <summary>
    /// Decompresses a single Z_SYNC_FLUSH chunk and returns a span into the internal reusable buffer.
    /// </summary>
    public ReadOnlySpan<byte> InflateChunk(byte[] compressed, int offset, int length)
    {
        _feed.Feed(compressed, offset, length);
        int total = 0;
        while (true)
        {
            if (total == _outBuf.Length)
            {
                Array.Resize(ref _outBuf, _outBuf.Length * 2);
            }
            int read = _zlib.Read(_outBuf, total, _outBuf.Length - total);
            if (read == 0)
                break;
            total += read;
        }
        return _outBuf.AsSpan(0, total);
    }

    public void Dispose()
    {
        _zlib.Dispose();
        _feed.Dispose();
    }

    private sealed class ChunkedFeedStream : Stream
    {
        private byte[] _data = Array.Empty<byte>();
        private int _offset;
        private int _remaining;

        public void Feed(byte[] data, int offset, int length)
        {
            _data = data;
            _offset = offset;
            _remaining = length;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            int n = Math.Min(_remaining, count);
            Buffer.BlockCopy(_data, _offset, buffer, offset, n);
            _offset += n;
            _remaining -= n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _remaining;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// High-performance RFB rectangle decoders targeting BGRA32 (32bpp, depth 24, LE, R<<16|G<<8|B).
/// </summary>
public static unsafe class RfbDecoders
{
    public static void DecodeRaw(
        RfbFramebuffer fb,
        int rx, int ry, int rw, int rh,
        ReadOnlySpan<byte> srcBgra)
    {
        int fbW = fb.Width;
        int fbH = fb.Height;
        int copyW = Math.Min(rw, fbW - rx);
        int copyH = Math.Min(rh, fbH - ry);
        if (copyW <= 0 || copyH <= 0 || rx < 0 || ry < 0) return;

        int srcStride = rw * 4;
        int dstStride = fbW * 4;
        int rowBytes = copyW * 4;

        fixed (byte* pSrcBase = srcBgra)
        fixed (byte* pDstBase = fb.Pixels)
        {
            for (int row = 0; row < copyH; row++)
            {
                byte* srcRow = pSrcBase + row * srcStride;
                byte* dstRow = pDstBase + (ry + row) * dstStride + rx * 4;
                Buffer.MemoryCopy(srcRow, dstRow, rowBytes, rowBytes);
                // Force opaque alpha so WPF never treats X byte as transparency
                uint* p32 = (uint*)dstRow;
                for (int i = 0; i < copyW; i++)
                    p32[i] |= 0xFF000000u;
            }
        }
        fb.MarkDirtyLocked(rx, ry, copyW, copyH);
    }

    public static void DecodeCopyRect(
        RfbFramebuffer fb,
        int dstX, int dstY, int rw, int rh,
        int srcX, int srcY)
    {
        int fbW = fb.Width;
        int fbH = fb.Height;
        if (dstX < 0 || dstY < 0 || srcX < 0 || srcY < 0) return;
        int copyW = Math.Min(rw, Math.Min(fbW - dstX, fbW - srcX));
        int copyH = Math.Min(rh, Math.Min(fbH - dstY, fbH - srcY));
        if (copyW <= 0 || copyH <= 0) return;

        int stride = fbW * 4;
        int rowBytes = copyW * 4;

        fixed (byte* pBase = fb.Pixels)
        {
            if (dstY > srcY)
            {
                // Copy bottom-to-top to avoid overwriting source rows
                for (int row = copyH - 1; row >= 0; row--)
                {
                    byte* s = pBase + (srcY + row) * stride + srcX * 4;
                    byte* d = pBase + (dstY + row) * stride + dstX * 4;
                    Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                }
            }
            else if (dstY < srcY)
            {
                for (int row = 0; row < copyH; row++)
                {
                    byte* s = pBase + (srcY + row) * stride + srcX * 4;
                    byte* d = pBase + (dstY + row) * stride + dstX * 4;
                    Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                }
            }
            else
            {
                // Same Y: Buffer.MemoryCopy handles overlapping ranges safely in .NET
                for (int row = 0; row < copyH; row++)
                {
                    byte* s = pBase + (srcY + row) * stride + srcX * 4;
                    byte* d = pBase + (dstY + row) * stride + dstX * 4;
                    Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                }
            }
        }

        fb.MarkDirtyLocked(dstX, dstY, copyW, copyH);
    }

    /// <summary>
    /// Decodes a ZRLE (encoding 16) decompressed payload using 3-byte CPIXEL (B, G, R).
    /// Supports all RFC 6143 Section 7.7.6 subencodings.
    /// </summary>
    public static void DecodeZrle(
        RfbFramebuffer fb,
        int rx, int ry, int rw, int rh,
        ReadOnlySpan<byte> data)
    {
        int fbW = fb.Width;
        int fbH = fb.Height;
        int pos = 0;
        int len = data.Length;

        uint* palette = stackalloc uint[128];

        fixed (byte* pData = data)
        fixed (byte* pFbBytes = fb.Pixels)
        {
            uint* pFb = (uint*)pFbBytes;

            for (int ty = ry; ty < ry + rh; ty += 64)
            {
                int th = Math.Min(64, ry + rh - ty);
                for (int tx = rx; tx < rx + rw; tx += 64)
                {
                    int tw = Math.Min(64, rx + rw - tx);
                    if (pos >= len) return;

                    byte sub = pData[pos++];
                    bool rle = (sub & 0x80) != 0;
                    int palSize = sub & 0x7F;

                    for (int i = 0; i < palSize; i++)
                    {
                        palette[i] = ReadCPixel(pData, ref pos, len);
                    }

                    if (!rle)
                    {
                        if (palSize == 0)
                        {
                            // Raw CPIXEL tile
                            for (int row = 0; row < th; row++)
                            {
                                int py = ty + row;
                                bool rowIn = (uint)py < (uint)fbH;
                                uint* dst = rowIn ? pFb + py * fbW + tx : null;
                                for (int col = 0; col < tw; col++)
                                {
                                    uint px = ReadCPixel(pData, ref pos, len);
                                    if (rowIn && (uint)(tx + col) < (uint)fbW)
                                        dst[col] = px;
                                }
                            }
                        }
                        else if (palSize == 1)
                        {
                            // Solid tile
                            FillRect32(pFb, fbW, fbH, tx, ty, tw, th, palette[0]);
                        }
                        else
                        {
                            // Packed palette (2 -> 1bpp, 3..4 -> 2bpp, 5..16 -> 4bpp)
                            int bpp = palSize <= 2 ? 1 : palSize <= 4 ? 2 : 4;
                            int mask = (1 << bpp) - 1;
                            for (int row = 0; row < th; row++)
                            {
                                int py = ty + row;
                                bool rowIn = (uint)py < (uint)fbH;
                                uint* dst = rowIn ? pFb + py * fbW + tx : null;
                                int bitsLeft = 0;
                                byte cur = 0;
                                for (int col = 0; col < tw; col++)
                                {
                                    if (bitsLeft == 0)
                                    {
                                        cur = pos < len ? pData[pos++] : (byte)0;
                                        bitsLeft = 8;
                                    }
                                    bitsLeft -= bpp;
                                    int idx = (cur >> bitsLeft) & mask;
                                    if (rowIn && (uint)(tx + col) < (uint)fbW)
                                        dst[col] = palette[idx];
                                }
                            }
                        }
                    }
                    else
                    {
                        int totalPixels = tw * th;
                        int written = 0;

                        if (palSize == 0)
                        {
                            // Plain RLE
                            while (written < totalPixels && pos < len)
                            {
                                uint color = ReadCPixel(pData, ref pos, len);
                                int runLen = 1;
                                byte b;
                                do
                                {
                                    b = pos < len ? pData[pos++] : (byte)0;
                                    runLen += b;
                                } while (b == 255 && pos < len);

                                WriteRun(pFb, fbW, fbH, tx, ty, tw, ref written, totalPixels, color, runLen);
                            }
                        }
                        else
                        {
                            // Palette RLE
                            while (written < totalPixels && pos < len)
                            {
                                byte idxByte = pData[pos++];
                                int idx = idxByte & 0x7F;
                                uint color = idx < palSize ? palette[idx] : 0xFF000000u;
                                int runLen = 1;
                                if ((idxByte & 0x80) != 0)
                                {
                                    byte b;
                                    do
                                    {
                                        b = pos < len ? pData[pos++] : (byte)0;
                                        runLen += b;
                                    } while (b == 255 && pos < len);
                                }
                                WriteRun(pFb, fbW, fbH, tx, ty, tw, ref written, totalPixels, color, runLen);
                            }
                        }
                    }
                }
            }
        }

        fb.MarkDirtyLocked(rx, ry, rw, rh);
    }

    /// <summary>
    /// Decodes a Hextile (encoding 5) rectangle directly from the RFB buffered reader.
    /// </summary>
    public static void DecodeHextile(
        RfbFramebuffer fb,
        int rx, int ry, int rw, int rh,
        RfbReader reader)
    {
        const byte FlagRaw = 1;
        const byte FlagBg = 2;
        const byte FlagFg = 4;
        const byte FlagAnySubrects = 8;
        const byte FlagSubrectsColoured = 16;

        int fbW = fb.Width;
        int fbH = fb.Height;
        uint bg = 0xFF000000u;
        uint fg = 0xFFFFFFFFu;
        byte[] tileBuf = new byte[16 * 16 * 4];

        fixed (byte* pFbBytes = fb.Pixels)
        {
            uint* pFb = (uint*)pFbBytes;

            for (int ty = ry; ty < ry + rh; ty += 16)
            {
                int th = Math.Min(16, ry + rh - ty);
                for (int tx = rx; tx < rx + rw; tx += 16)
                {
                    int tw = Math.Min(16, rx + rw - tx);
                    byte flags = reader.ReadByte();

                    if ((flags & FlagRaw) != 0)
                    {
                        int nBytes = tw * th * 4;
                        reader.ReadExactly(tileBuf, 0, nBytes);
                        fixed (byte* pTile = tileBuf)
                        {
                            uint* src = (uint*)pTile;
                            for (int row = 0; row < th; row++)
                            {
                                int py = ty + row;
                                if ((uint)py >= (uint)fbH) continue;
                                uint* dst = pFb + py * fbW + tx;
                                for (int col = 0; col < tw; col++)
                                {
                                    if ((uint)(tx + col) < (uint)fbW)
                                        dst[col] = src[row * tw + col] | 0xFF000000u;
                                }
                            }
                        }
                        continue;
                    }

                    if ((flags & FlagBg) != 0)
                        bg = reader.ReadUInt32LE() | 0xFF000000u;
                    if ((flags & FlagFg) != 0)
                        fg = reader.ReadUInt32LE() | 0xFF000000u;

                    FillRect32(pFb, fbW, fbH, tx, ty, tw, th, bg);

                    if ((flags & FlagAnySubrects) != 0)
                    {
                        int count = reader.ReadByte();
                        bool coloured = (flags & FlagSubrectsColoured) != 0;
                        for (int i = 0; i < count; i++)
                        {
                            uint color = coloured ? (reader.ReadUInt32LE() | 0xFF000000u) : fg;
                            byte xy = reader.ReadByte();
                            byte wh = reader.ReadByte();
                            int sx = (xy >> 4) & 0x0F;
                            int sy = xy & 0x0F;
                            int sw = ((wh >> 4) & 0x0F) + 1;
                            int sh = (wh & 0x0F) + 1;
                            FillRect32(pFb, fbW, fbH, tx + sx, ty + sy, sw, sh, color);
                        }
                    }
                }
            }
        }

        fb.MarkDirtyLocked(rx, ry, rw, rh);
    }

    public static RemoteCursorData DecodeCursor(
        int hotX, int hotY, int width, int height,
        ReadOnlySpan<byte> pixelData, ReadOnlySpan<byte> maskData)
    {
        byte[] bgra = new byte[width * height * 4];
        int maskRowBytes = (width + 7) / 8;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int bitIndex = x & 7;
                byte maskByte = maskData[y * maskRowBytes + (x >> 3)];
                bool opaque = (maskByte & (0x80 >> bitIndex)) != 0;

                int idx = (y * width + x) * 4;
                if (opaque)
                {
                    bgra[idx + 0] = pixelData[idx + 0];
                    bgra[idx + 1] = pixelData[idx + 1];
                    bgra[idx + 2] = pixelData[idx + 2];
                    bgra[idx + 3] = 255;
                }
                else
                {
                    bgra[idx + 0] = 0;
                    bgra[idx + 1] = 0;
                    bgra[idx + 2] = 0;
                    bgra[idx + 3] = 0;
                }
            }
        }

        return new RemoteCursorData
        {
            Width = width,
            Height = height,
            HotspotX = hotX,
            HotspotY = hotY,
            BgraPixels = bgra
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadCPixel(byte* pData, ref int pos, int len)
    {
        if (pos + 3 > len)
        {
            pos = len;
            return 0xFF000000u;
        }
        uint b = pData[pos];
        uint g = pData[pos + 1];
        uint r = pData[pos + 2];
        pos += 3;
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRect32(uint* pFb, int fbW, int fbH, int x, int y, int w, int h, uint color)
    {
        int x1 = Math.Max(0, x);
        int y1 = Math.Max(0, y);
        int x2 = Math.Min(fbW, x + w);
        int y2 = Math.Min(fbH, y + h);
        if (x2 <= x1 || y2 <= y1) return;

        int spanLen = x2 - x1;
        for (int py = y1; py < y2; py++)
        {
            new Span<uint>(pFb + py * fbW + x1, spanLen).Fill(color);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteRun(
        uint* pFb, int fbW, int fbH,
        int tx, int ty, int tw,
        ref int written, int totalPixels,
        uint color, int runLen)
    {
        int remain = Math.Min(runLen, totalPixels - written);
        while (remain > 0)
        {
            int row = written / tw;
            int col = written % tw;
            int count = Math.Min(remain, tw - col);
            int py = ty + row;
            if ((uint)py < (uint)fbH)
            {
                int px1 = tx + col;
                int px2 = Math.Min(fbW, px1 + count);
                if (px1 < fbW && px2 > 0)
                {
                    int cStart = Math.Max(0, px1);
                    new Span<uint>(pFb + py * fbW + cStart, px2 - cStart).Fill(color);
                }
            }
            written += count;
            remain -= count;
        }
    }
}

/// <summary>
/// Fast buffered big-endian/little-endian reader over NetworkStream with byte counter.
/// </summary>
public sealed class RfbReader
{
    private readonly Stream _stream;
    private readonly byte[] _buf = new byte[128 * 1024];
    private int _pos;
    private int _end;
    private long _totalBytesRead;

    public long TotalBytesRead => _totalBytesRead;

    public RfbReader(Stream stream)
    {
        _stream = stream;
    }

    private void Fill(int minBytes)
    {
        while (_end - _pos < minBytes)
        {
            if (_pos > 0)
            {
                int avail = _end - _pos;
                if (avail > 0)
                    Buffer.BlockCopy(_buf, _pos, _buf, 0, avail);
                _pos = 0;
                _end = avail;
            }
            int read = _stream.Read(_buf, _end, _buf.Length - _end);
            if (read <= 0)
                throw new EndOfStreamException("Connexion fermée par le serveur VNC.");
            _end += read;
            _totalBytesRead += read;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte()
    {
        if (_pos >= _end) Fill(1);
        return _buf[_pos++];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUInt16BE()
    {
        if (_end - _pos < 2) Fill(2);
        ushort v = BinaryPrimitives.ReadUInt16BigEndian(_buf.AsSpan(_pos, 2));
        _pos += 2;
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32BE()
    {
        if (_end - _pos < 4) Fill(4);
        uint v = BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(_pos, 4));
        _pos += 4;
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32BE() => unchecked((int)ReadUInt32BE());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32LE()
    {
        if (_end - _pos < 4) Fill(4);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(_pos, 4));
        _pos += 4;
        return v;
    }

    public void ReadExactly(byte[] dest, int offset, int count)
    {
        while (count > 0)
        {
            int avail = _end - _pos;
            if (avail > 0)
            {
                int n = Math.Min(avail, count);
                Buffer.BlockCopy(_buf, _pos, dest, offset, n);
                _pos += n;
                offset += n;
                count -= n;
            }
            else if (count >= _buf.Length / 2)
            {
                // Large read: bypass internal buffer directly
                int read = _stream.Read(dest, offset, count);
                if (read <= 0)
                    throw new EndOfStreamException("Connexion fermée par le serveur VNC.");
                _totalBytesRead += read;
                offset += read;
                count -= read;
            }
            else
            {
                Fill(1);
            }
        }
    }

    public void Skip(int count)
    {
        while (count > 0)
        {
            int avail = _end - _pos;
            if (avail > 0)
            {
                int n = Math.Min(avail, count);
                _pos += n;
                count -= n;
            }
            else
            {
                Fill(1);
            }
        }
    }
}
