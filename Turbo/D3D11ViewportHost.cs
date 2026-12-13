using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace MacVNC.Turbo;

/// <summary>
/// Native Win32 child HWND host for Direct3D11 Flip-Model 120-240Hz presentation
/// using a dedicated Win32 window class (NOT Static!) so 100% of mouse moves, clicks,
/// drags, wheel events, and WM_SETCURSOR hit our WndProc cleanly at full 240Hz.
/// </summary>
public sealed class D3D11ViewportHost : HwndHost
{
    private const string WindowClassName = "MacVNC_D3D11Viewport_Class";

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const uint CS_OWNDC = 0x0020;

    private const int WM_SIZE = 0x0005;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_RBUTTONDBLCLK = 0x0206;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private static bool _classRegistered;
    private static readonly object _classLock = new();
    private static readonly WndProcDelegate _defWndProcDelegate = DefWindowProcWrapper;

    private IntPtr _hwnd = IntPtr.Zero;
    private bool _showLocalCursor;
    private int _capturedButtons;

    public IntPtr ChildHwnd => _hwnd;

    public bool ShowLocalCursor
    {
        get => _showLocalCursor;
        set
        {
            _showLocalCursor = value;
            if (_hwnd != IntPtr.Zero)
                SetCursor(value ? LoadCursorW(IntPtr.Zero, new IntPtr(32512)) : IntPtr.Zero);
        }
    }

    public event Action<IntPtr, int, int>? SurfaceCreated;
    public event Action<int, int>? SurfaceResized;
    public event Action<int, int>? NativeMouseMove;              // physical x, y relative to surface
    public event Action<int, int, int, bool>? NativeMouseButton; // btn (0=L,1=R,2=M), physX, physY, isDown
    public event Action<int, int, int, bool>? NativeMouseWheel;  // delta, physX, physY, isHorizontal

    private static void EnsureClassRegistered()
    {
        lock (_classLock)
        {
            if (_classRegistered) return;
            IntPtr hInst = GetModuleHandleW(null);
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_OWNDC, // No CS_DBLCLKS so double-clicks deliver clean down/up pairs to macOS
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_defWndProcDelegate),
                hInstance = hInst,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszClassName = WindowClassName
            };
            RegisterClassExW(ref wc);
            _classRegistered = true;
        }
    }

    private static IntPtr DefWindowProcWrapper(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hWnd, msg, wParam, lParam);

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();

        int w = Math.Max(64, (int)Math.Round(ActualWidth));
        int h = Math.Max(64, (int)Math.Round(ActualHeight));
        IntPtr hInst = GetModuleHandleW(null);

        _hwnd = CreateWindowExW(
            0,
            WindowClassName,
            "",
            WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
            0, 0, w, h,
            hwndParent.Handle,
            IntPtr.Zero,
            hInst,
            IntPtr.Zero);

        GetClientRect(_hwnd, out RECT rc);
        SurfaceCreated?.Invoke(_hwnd, Math.Max(64, rc.right - rc.left), Math.Max(64, rc.bottom - rc.top));
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return (IntPtr)1;

            case WM_NCHITTEST:
                handled = true;
                return (IntPtr)1; // HTCLIENT — always receive all mouse & cursor messages!

            case WM_SETCURSOR:
                if ((lParam.ToInt64() & 0xFFFF) == 1 /*HTCLIENT*/)
                {
                    SetCursor(_showLocalCursor ? LoadCursorW(IntPtr.Zero, new IntPtr(32512)) : IntPtr.Zero);
                    handled = true;
                    return (IntPtr)1;
                }
                break;

            case WM_SIZE:
            {
                int w = lParam.ToInt32() & 0xFFFF;
                int h = (lParam.ToInt32() >> 16) & 0xFFFF;
                if (w > 0 && h > 0)
                    SurfaceResized?.Invoke(w, h);
                break;
            }

            case WM_MOUSEMOVE:
            {
                ExtractXY(lParam, out int x, out int y);
                NativeMouseMove?.Invoke(x, y);
                handled = true;
                return IntPtr.Zero;
            }

            case WM_LBUTTONDOWN:
            case WM_LBUTTONDBLCLK:
                HandleButtonDown(hwnd, 0, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_LBUTTONUP:
                HandleButtonUp(0, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_RBUTTONDOWN:
            case WM_RBUTTONDBLCLK:
                HandleButtonDown(hwnd, 1, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_RBUTTONUP:
                HandleButtonUp(1, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_MBUTTONDOWN:
                HandleButtonDown(hwnd, 2, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_MBUTTONUP:
                HandleButtonUp(2, lParam);
                handled = true;
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            {
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                POINT pt = new()
                {
                    x = (short)(lParam.ToInt64() & 0xFFFF),
                    y = (short)((lParam.ToInt64() >> 16) & 0xFFFF)
                };
                ScreenToClient(hwnd, ref pt);
                NativeMouseWheel?.Invoke(delta, pt.x, pt.y, msg == WM_MOUSEHWHEEL);
                handled = true;
                return IntPtr.Zero;
            }
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    private void HandleButtonDown(IntPtr hwnd, int btn, IntPtr lParam)
    {
        SetFocusToParent(hwnd);
        if (_capturedButtons == 0) SetCapture(hwnd);
        _capturedButtons |= (1 << btn);
        ExtractXY(lParam, out int x, out int y);
        NativeMouseButton?.Invoke(btn, x, y, true);
    }

    private void HandleButtonUp(int btn, IntPtr lParam)
    {
        _capturedButtons &= ~(1 << btn);
        if (_capturedButtons == 0) ReleaseCapture();
        ExtractXY(lParam, out int x, out int y);
        NativeMouseButton?.Invoke(btn, x, y, false);
    }

    private static void SetFocusToParent(IntPtr childHwnd)
    {
        IntPtr parent = GetAncestor(childHwnd, 2 /*GA_ROOT*/);
        if (parent != IntPtr.Zero) SetFocus(parent);
    }

    private static void ExtractXY(IntPtr lParam, out int x, out int y)
    {
        long lp = lParam.ToInt64();
        x = (short)(lp & 0xFFFF);
        y = (short)((lp >> 16) & 0xFFFF);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr hCursor);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
}
