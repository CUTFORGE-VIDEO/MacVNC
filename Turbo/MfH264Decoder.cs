using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MacVNC.Rfb;

namespace MacVNC.Turbo;

/// <summary>
/// Zero-dependency Windows 11 Media Foundation H.264 low-latency decoder.
/// - Hardware GPU path (RTX 4090 NVDEC): attaches D3D11VideoPresenter's IMFDXGIDeviceManager
///   so NVDEC decodes directly into VRAM ID3D11Texture2D and presents via D3D11 VideoProcessorBlt
///   at 120-239 Hz (~1.8 ms/frame, ~0% CPU, zero WPF 60 Hz cap!).
/// - Automatic CPU fallback path: parallel BT.709 NV12 -> BGRA32 into RfbFramebuffer if D3D11 isn't attached.
/// </summary>
public sealed unsafe class MfH264Decoder : IDisposable
{
    private static readonly Guid CLSID_CMSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid CODECAPI_AVLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private static readonly Guid IID_IMFDXGIBuffer = new("E7174CFA-1C9E-48B1-8866-626226BFC258");
    private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const uint MF_VERSION = 0x00020070;
    private const uint MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    private const uint MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    private static bool _mfStarted;
    private static readonly object _mfInitLock = new();

    private readonly D3D11VideoPresenter? _gpuPresenter;
    private IMFTransform? _mft;
    private int _width;
    private int _height;
    private int _stride;
    private int _surfaceHeight;
    private bool _providesSamples;
    private uint _outputBufSize;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public bool IsHardwareNvdecActive { get; private set; }

    public MfH264Decoder(int initialWidth, int initialHeight, D3D11VideoPresenter? gpuPresenter = null)
    {
        _gpuPresenter = gpuPresenter;
        EnsureMfStarted();
        Initialize(initialWidth, initialHeight);
    }

    private static void EnsureMfStarted()
    {
        lock (_mfInitLock)
        {
            if (!_mfStarted)
            {
                CheckHr(MFStartup(MF_VERSION, 0), "MFStartup");
                _mfStarted = true;
            }
        }
    }

    public void Reinitialize(int width, int height)
    {
        ReleaseMft();
        Initialize(width, height);
    }

    private void Initialize(int width, int height)
    {
        _width = Math.Max(16, width);
        _height = Math.Max(16, height);
        _stride = _width;
        _surfaceHeight = (_height + 15) & ~15;
        IsHardwareNvdecActive = false;

        var mftType = Type.GetTypeFromCLSID(CLSID_CMSH264DecoderMFT)
            ?? throw new InvalidOperationException("Décodeur H.264 Media Foundation introuvable.");
        _mft = (IMFTransform)Activator.CreateInstance(mftType)!;

        // Enable zero-buffering low-latency mode
        _mft.GetAttributes(out var attrs);
        if (attrs != null)
        {
            var gLow = CODECAPI_AVLowLatencyMode;
            attrs.SetUINT32(ref gLow, 1);
            Marshal.ReleaseComObject(attrs);
        }

        // Attach RTX 4090 / D3D11 DXGI Device Manager for true hardware NVDEC VRAM decoding!
        if (_gpuPresenter is { IsReady: true })
        {
            int hrD3d = _mft.ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, _gpuPresenter.DxgiDeviceManagerPtr);
            IsHardwareNvdecActive = hrD3d >= 0;
        }

        CheckHr(MFCreateMediaType(out var inType), "MFCreateMediaType");
        try
        {
            var gMaj = MF_MT_MAJOR_TYPE; var vVid = MFMediaType_Video;
            var gSub = MF_MT_SUBTYPE; var vH264 = MFVideoFormat_H264;
            var gFs = MF_MT_FRAME_SIZE; var gInt = MF_MT_INTERLACE_MODE;
            inType.SetGUID(ref gMaj, ref vVid);
            inType.SetGUID(ref gSub, ref vH264);
            inType.SetUINT64(ref gFs, ((ulong)(uint)_width << 32) | (uint)_height);
            inType.SetUINT32(ref gInt, 2); // MFVideoInterlace_Progressive
            CheckHr(_mft.SetInputType(0, inType, 0), "SetInputType(H264)");
        }
        finally
        {
            Marshal.ReleaseComObject(inType);
        }

        SelectNv12OutputType();
        CheckHr(_mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero), "BEGIN_STREAMING");
        CheckHr(_mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero), "START_OF_STREAM");
    }

    private void SelectNv12OutputType()
    {
        var gSub = MF_MT_SUBTYPE;
        var gFs = MF_MT_FRAME_SIZE;
        var gStride = MF_MT_DEFAULT_STRIDE;

        for (uint i = 0; ; i++)
        {
            int hr = _mft!.GetOutputAvailableType(0, i, out var outType);
            if (hr < 0) throw new InvalidOperationException("Sortie NV12 introuvable sur le décodeur H.264.");
            try
            {
                outType.GetGUID(ref gSub, out var sub);
                if (sub == MFVideoFormat_NV12)
                {
                    CheckHr(_mft.SetOutputType(0, outType, 0), "SetOutputType(NV12)");

                    if (outType.GetUINT64(ref gFs, out ulong fs) == 0)
                    {
                        int ow = (int)(fs >> 32);
                        int oh = (int)(fs & 0xFFFFFFFF);
                        if (ow > 0 && oh > 0)
                        {
                            _surfaceHeight = oh;
                            if (_width == 0) _width = ow;
                            if (_height == 0) _height = oh;
                        }
                    }

                    if (outType.GetUINT32(ref gStride, out uint st) == 0 && st > 0)
                        _stride = (int)st;
                    else
                        _stride = _width;

                    _mft.GetOutputStreamInfo(0, out var info);
                    _providesSamples = (info.dwFlags & 0x100) != 0 || (info.dwFlags & 0x200) != 0;
                    _outputBufSize = Math.Max(info.cbSize, (uint)(_stride * Math.Max(_height, _surfaceHeight) * 3 / 2));
                    return;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(outType);
            }
        }
    }

    /// <summary>
    /// Decodes one H.264 Annex-B frame.
    /// In GPU mode: presents directly in VRAM via D3D11VideoPresenter (returns presentedDirectGpu = true).
    /// In CPU fallback mode: writes BGRA32 into framebuffer.
    /// </summary>
    public bool DecodeFrame(
        byte[] annexB, int offset, int length,
        int frameW, int frameH, long ptsMicros,
        RfbFramebuffer framebuffer,
        out bool presentedDirectGpu)
    {
        presentedDirectGpu = false;
        if (_disposed || _mft == null || length <= 0) return false;

        if (frameW > 0 && frameH > 0 && (frameW != _width || frameH != _height))
        {
            Reinitialize(frameW, frameH);
        }

        // Patch Apple VideoToolbox SPS (if present in this AU) with max_num_reorder_frames=0 for instant 0-frame latency!
        byte[] auBytes = H264SpsPatcher.PatchAccessUnitZeroReorder(annexB, offset, length);
        int auOffset = ReferenceEquals(auBytes, annexB) ? offset : 0;
        int auLen = ReferenceEquals(auBytes, annexB) ? length : auBytes.Length;

        CheckHr(MFCreateMemoryBuffer((uint)auLen, out var inBuf), "MFCreateMemoryBuffer");
        CheckHr(MFCreateSample(out var inSample), "MFCreateSample");
        try
        {
            inBuf.Lock(out IntPtr pIn, out _, out _);
            Marshal.Copy(auBytes, auOffset, pIn, auLen);
            inBuf.Unlock();
            inBuf.SetCurrentLength((uint)auLen);

            inSample.AddBuffer(inBuf);
            inSample.SetSampleTime(ptsMicros * 10L);
            inSample.SetSampleDuration(83333);

            int hrIn = _mft.ProcessInput(0, inSample, 0);
            if (hrIn < 0)
            {
                _mft.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
                hrIn = _mft.ProcessInput(0, inSample, 0);
                if (hrIn < 0) return false;
            }
        }
        finally
        {
            Marshal.ReleaseComObject(inBuf);
            Marshal.ReleaseComObject(inSample);
        }

        bool producedFrame = false;

        while (true)
        {
            var outData = new MFT_OUTPUT_DATA_BUFFER();
            IMFSample? allocSample = null;
            if (!_providesSamples)
            {
                CheckHr(MFCreateSample(out allocSample), "allocSample");
                CheckHr(MFCreateMemoryBuffer(_outputBufSize, out var outBuf), "allocOutBuf");
                allocSample.AddBuffer(outBuf);
                Marshal.ReleaseComObject(outBuf);
                outData.pSample = Marshal.GetIUnknownForObject(allocSample);
            }

            int hrOut = _mft.ProcessOutput(0, 1, ref outData, out _);

            if (hrOut == MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                if (allocSample != null) { Marshal.Release(outData.pSample); Marshal.ReleaseComObject(allocSample); }
                break;
            }

            if (hrOut == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                if (allocSample != null) { Marshal.Release(outData.pSample); Marshal.ReleaseComObject(allocSample); }
                SelectNv12OutputType();
                continue;
            }

            if (hrOut < 0)
            {
                if (allocSample != null) { Marshal.Release(outData.pSample); Marshal.ReleaseComObject(allocSample); }
                break;
            }

            if (outData.pSample != IntPtr.Zero)
            {
                var sampleObj = (IMFSample)Marshal.GetObjectForIUnknown(outData.pSample);
                try
                {
                    int w = frameW > 0 ? frameW : _width;
                    int h = frameH > 0 ? frameH : _height;

                    // FAST PATH: Zero-copy VRAM GPU NV12 texture -> RTX 4090 VideoProcessorBlt -> 240Hz SwapChain!
                    if (IsHardwareNvdecActive && _gpuPresenter != null &&
                        sampleObj.GetBufferByIndex(0, out var firstBuf) == 0 && firstBuf != null)
                    {
                        bool gpuOk = false;
                        try
                        {
                            IntPtr pBufUnk = Marshal.GetIUnknownForObject(firstBuf);
                            try
                            {
                                var gDxgi = IID_IMFDXGIBuffer;
                                if (Marshal.QueryInterface(pBufUnk, ref gDxgi, out IntPtr pDxgiBuf) == 0 && pDxgiBuf != IntPtr.Zero)
                                {
                                    try
                                    {
                                        var dxgiBuf = (IMFDXGIBuffer)Marshal.GetObjectForIUnknown(pDxgiBuf);
                                        try
                                        {
                                            var gTex = IID_ID3D11Texture2D;
                                            if (dxgiBuf.GetResource(ref gTex, out IntPtr pTex) == 0 && pTex != IntPtr.Zero)
                                            {
                                                try
                                                {
                                                    dxgiBuf.GetSubresourceIndex(out uint subIdx);
                                                    gpuOk = _gpuPresenter.PresentNv12Texture(pTex, subIdx, w, h);
                                                }
                                                finally
                                                {
                                                    Marshal.Release(pTex);
                                                }
                                            }
                                        }
                                        finally
                                        {
                                            Marshal.ReleaseComObject(dxgiBuf);
                                        }
                                    }
                                    finally
                                    {
                                        Marshal.Release(pDxgiBuf);
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.Release(pBufUnk);
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(firstBuf);
                        }

                        if (gpuOk)
                        {
                            producedFrame = true;
                            presentedDirectGpu = true;
                            goto SampleDone;
                        }
                    }

                    // FALLBACK PATH: CPU NV12 -> BGRA32 into WPF framebuffer
                    CheckHr(sampleObj.ConvertToContiguousBuffer(out var mediaBuf), "ConvertToContiguousBuffer");
                    try
                    {
                        CheckHr(mediaBuf.Lock(out IntPtr pNv12, out _, out uint curLen), "Lock NV12");
                        try
                        {
                            int yStride = Math.Max(w, _stride);
                            int uvPlaneRowStart = DetectUvRowOffset(curLen, yStride, h, _surfaceHeight);

                            framebuffer.Resize(w, h);
                            lock (framebuffer.SyncRoot)
                            {
                                ConvertNv12ToBgra32Bt709((byte*)pNv12, yStride, uvPlaneRowStart, framebuffer.Pixels, w, h);
                                framebuffer.MarkDirtyLocked(0, 0, w, h);
                            }
                            producedFrame = true;
                        }
                        finally
                        {
                            mediaBuf.Unlock();
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(mediaBuf);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sampleObj);
                    Marshal.Release(outData.pSample);
                }
            }

        SampleDone:
            if (allocSample != null)
                Marshal.ReleaseComObject(allocSample);
        }

        return producedFrame;
    }

    private static int DetectUvRowOffset(uint bufferLen, int stride, int height, int surfaceHeight)
    {
        if (bufferLen >= (uint)(stride * surfaceHeight * 3 / 2) && surfaceHeight >= height)
            return surfaceHeight;
        int aligned16 = (height + 15) & ~15;
        if (bufferLen == (uint)(stride * aligned16 * 3 / 2))
            return aligned16;
        return height;
    }

    private static void ConvertNv12ToBgra32Bt709(
        byte* nv12, int stride, int uvStartRow, byte[] dstBgra, int width, int height)
    {
        byte* yPlane = nv12;
        byte* uvPlane = nv12 + (long)uvStartRow * stride;

        fixed (byte* pDst = dstBgra)
        {
            uint* dst32 = (uint*)pDst;
            int rowPairs = height >> 1;

            Parallel.For(0, rowPairs, pair =>
            {
                int y0 = pair << 1;
                int y1 = y0 + 1;
                byte* py0 = yPlane + (long)y0 * stride;
                byte* py1 = yPlane + (long)y1 * stride;
                byte* puv = uvPlane + (long)pair * stride;
                uint* d0 = dst32 + (long)y0 * width;
                uint* d1 = dst32 + (long)y1 * width;

                int xPairs = width >> 1;
                for (int xp = 0; xp < xPairs; xp++)
                {
                    int x = xp << 1;
                    int u = puv[x] - 128;
                    int v = puv[x + 1] - 128;
                    int rAdd = 459 * v;
                    int gAdd = -55 * u - 136 * v;
                    int bAdd = 541 * u;

                    d0[x]     = YuvToBgra(py0[x],     rAdd, gAdd, bAdd);
                    d0[x + 1] = YuvToBgra(py0[x + 1], rAdd, gAdd, bAdd);
                    d1[x]     = YuvToBgra(py1[x],     rAdd, gAdd, bAdd);
                    d1[x + 1] = YuvToBgra(py1[x + 1], rAdd, gAdd, bAdd);
                }
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint YuvToBgra(byte yByte, int rAdd, int gAdd, int bAdd)
    {
        int c = 298 * (yByte - 16) + 128;
        int r = (c + rAdd) >> 8;
        int g = (c + gAdd) >> 8;
        int b = (c + bAdd) >> 8;
        if ((uint)r > 255u) r = r < 0 ? 0 : 255;
        if ((uint)g > 255u) g = g < 0 ? 0 : 255;
        if ((uint)b > 255u) b = b < 0 ? 0 : 255;
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private void ReleaseMft()
    {
        if (_mft != null)
        {
            try { Marshal.ReleaseComObject(_mft); } catch { }
            _mft = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseMft();
    }

    private static void CheckHr(int hr, string label)
    {
        if (hr < 0) throw new COMException($"Media Foundation {label} failed (0x{hr:X8})", hr);
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFMediaType ppMFType);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IMFSample ppIMFSample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO { public uint dwFlags; public uint cbSize; public uint cbAlignment; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER { public uint dwStreamID; public IntPtr pSample; public uint dwStatus; public IntPtr pEvents; }

    [ComImport, Guid("E7174CFA-1C9E-48B1-8866-626226BFC258"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFDXGIBuffer
    {
        [PreserveSig] int GetResource([In] ref Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetSubresourceIndex(out uint puSubresource);
    }

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        [PreserveSig] int GetUINT32([In] ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64([In] ref Guid guidKey, out ulong punValue);
        void GetDouble();
        [PreserveSig] int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        [PreserveSig] int SetUINT32([In] ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64([In] ref Guid guidKey, ulong unValue);
        void SetDouble();
        [PreserveSig] int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        new void GetItem(); new void GetItemType(); new void CompareItem(); new void Compare();
        [PreserveSig] new int GetUINT32([In] ref Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64([In] ref Guid guidKey, out ulong punValue);
        new void GetDouble();
        [PreserveSig] new int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength(); new void GetString(); new void GetAllocatedString(); new void GetBlobSize(); new void GetBlob(); new void GetAllocatedBlob(); new void GetUnknown(); new void SetItem(); new void DeleteItem(); new void DeleteAllItems();
        [PreserveSig] new int SetUINT32([In] ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64([In] ref Guid guidKey, ulong unValue);
        new void SetDouble();
        [PreserveSig] new int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        new void GetItem(); new void GetItemType(); new void CompareItem(); new void Compare(); void _GetU32(); void _GetU64(); new void GetDouble(); void _GetG(); new void GetStringLength(); new void GetString(); new void GetAllocatedString(); new void GetBlobSize(); new void GetBlob(); new void GetAllocatedBlob(); new void GetUnknown(); new void SetItem(); new void DeleteItem(); new void DeleteAllItems(); void _SetU32(); void _SetU64(); new void SetDouble(); void _SetG();
        void SetString(); void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFTransform
    {
        void GetStreamLimits(); void GetStreamCount(); void GetStreamIDs(); void GetInputStreamInfo();
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        void GetInputStreamAttributes(); void GetOutputStreamAttributes(); void DeleteInputStream(); void AddInputStreams(); void GetInputAvailableType();
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType pType, uint dwFlags);
        void GetInputCurrentType(); void GetOutputCurrentType(); void GetInputStatus(); void GetOutputStatus(); void SetOutputBounds(); void ProcessEvent();
        [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out uint pdwStatus);
    }
}
