using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MacVNC.Platform;
using MacVNC.Rfb;
using MacVNC.Turbo;

namespace MacVNC;

public partial class MainWindow : Window
{
    private readonly RfbClient _vncClient = new();
    private readonly TurboClient _turboClient = new();
    private readonly MacKeyMapper _vncKeyMapper = new();
    private readonly TurboMacKeyMapper _turboKeyMapper = new();
    private AppConfig _config = new();

    // Direct3D11 Zero-Copy 240Hz GPU Renderer (used for Turbo H.264 mode!)
    private D3D11VideoPresenter? _d3dPresenter;
    private D3D11ViewportHost? _d3dHost;
    private int _d3dPhysW;
    private int _d3dPhysH;

    // WPF WriteableBitmap Renderer (used for Classic VNC/ARD & CPU fallback)
    private WriteableBitmap? _bitmap;
    private long _bitmapGeneration = -1;
    private int _frameDirtyFlag;

    private ViewportRect _viewportRect;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private bool _isPanning;
    private Point _panStartMouse;
    private double _panStartX;
    private double _panStartY;

    // Mouse state & coalescing (240Hz in Turbo GPU mode, 120Hz in Classic VNC)
    private byte _mouseButtons;
    private int _lastSentFbX = -1;
    private int _lastSentFbY = -1;
    private long _lastMoveSentTicks;
    private static readonly long MoveCoalesceVncTicks = Stopwatch.Frequency / 120;
    private static readonly long MoveCoalesceTurboTicks = Stopwatch.Frequency / 240;
    private int _wheelDeltaAccum;
    private int _hWheelDeltaAccum;

    // Native hooks & handles
    private HwndSource? _hwndSource;
    private IntPtr _kbHook = IntPtr.Zero;
    private Win32Native.LowLevelKeyboardProc? _kbHookProc;
    private IntPtr _currentCursorIcon = IntPtr.Zero;
    private bool _isWindowFocused;
    private bool _isFullscreen;
    private WindowState _prevWindowState;
    private WindowStyle _prevWindowStyle;
    private ResizeMode _prevResizeMode;

    // Clipboard loop guard
    private string _lastClipboardFromMac = "";
    private bool _suppressClipboardPush;

    // Auto-reconnect
    private CancellationTokenSource? _reconnectCts;
    private bool _manualDisconnect;
    private bool _isConnecting;
    private bool _uiInitializing = true;

    // 1-click GitHub auto-updater
    private UpdateManifest? _availableUpdate;
    private bool _isUpdateBusy;
    private System.Windows.Threading.DispatcherTimer? _updateTimer;

    private bool IsTurboActive => _config.Protocol == ConnectionProtocol.TurboH264;
    private bool IsAnyConnected => IsTurboActive ? _turboClient.IsConnected : _vncClient.IsConnected;
    private RfbFramebuffer? ActiveFramebuffer => IsTurboActive ? _turboClient.Framebuffer : _vncClient.Framebuffer;
    private int ActiveFbWidth => IsTurboActive ? _turboClient.FramebufferWidth : _vncClient.FramebufferWidth;
    private int ActiveFbHeight => IsTurboActive ? _turboClient.FramebufferHeight : _vncClient.FramebufferHeight;

    public MainWindow()
    {
        InitializeComponent();
        InitD3D11GpuSurface();
        WireClientEvents();
    }

    private void InitD3D11GpuSurface()
    {
        try
        {
            _d3dPresenter = new D3D11VideoPresenter();
            _turboClient.SetGpuPresenter(_d3dPresenter);

            _d3dHost = new D3D11ViewportHost();
            _d3dHost.SurfaceCreated += (hwnd, physW, physH) =>
            {
                _d3dPhysW = physW;
                _d3dPhysH = physH;
                _d3dPresenter?.AttachWindow(hwnd, physW, physH);
                UpdateViewportLayout();
                if (_turboClient.IsConnected) _turboClient.RequestKeyframe();
            };
            _d3dHost.SurfaceResized += (physW, physH) =>
            {
                _d3dPhysW = physW;
                _d3dPhysH = physH;
                _d3dPresenter?.Resize(physW, physH);
                UpdateViewportLayout();
                if (_turboClient.IsConnected && _d3dPresenter?.RepaintCached() != true)
                    _turboClient.RequestKeyframe();
            };
            _d3dHost.NativeMouseMove += OnD3DNativeMouseMove;
            _d3dHost.NativeMouseButton += OnD3DNativeMouseButton;
            _d3dHost.NativeMouseWheel += OnD3DNativeMouseWheel;

            D3D11Container.Child = _d3dHost;
        }
        catch
        {
            // Seamless automatic fallback to WPF WriteableBitmap if GPU video isn't supported
            _d3dPresenter?.Dispose();
            _d3dPresenter = null;
            _turboClient.SetGpuPresenter(null);
        }
    }

    private void WireClientEvents()
    {
        // Classic VNC/ARD events
        _vncClient.Connected += (w, h, name) => OnRemoteConnected(w, h, name, isTurbo: false);
        _vncClient.ResolutionChanged += OnRemoteResolutionChanged;
        _vncClient.FrameUpdated += () => Interlocked.Exchange(ref _frameDirtyFlag, 1);
        _vncClient.CursorChanged += cursorData =>
        {
            if (!_config.ShowRemoteCursor || IsTurboActive) return;
            Dispatcher.BeginInvoke(() => ApplyRemoteCursor(cursorData));
        };
        _vncClient.ServerClipboardReceived += OnRemoteClipboardReceived;
        _vncClient.StatsUpdated += OnRemoteStatsUpdated;
        _vncClient.Disconnected += OnRemoteDisconnected;

        // Turbo H.264 60-120 FPS events
        _turboClient.Connected += (w, h, name) => OnRemoteConnected(w, h, name, isTurbo: true);
        _turboClient.ResolutionChanged += OnRemoteResolutionChanged;
        _turboClient.FrameUpdated += () => Interlocked.Exchange(ref _frameDirtyFlag, 1);
        _turboClient.ServerClipboardReceived += OnRemoteClipboardReceived;
        _turboClient.StatsUpdated += OnRemoteStatsUpdated;
        _turboClient.Disconnected += OnRemoteDisconnected;
    }

    private void OnRemoteConnected(int w, int h, string name, bool isTurbo)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _reconnectCts?.Cancel();
            ReconnectPopup.IsOpen = false;
            ConnectOverlay.Visibility = Visibility.Collapsed;
            ErrorBox.Visibility = Visibility.Collapsed;
            BtnUnlockViaVnc.Visibility = Visibility.Collapsed;
            BtnDisconnect.Visibility = Visibility.Visible;
            BtnSwitchToTurbo.Visibility = isTurbo ? Visibility.Collapsed : Visibility.Visible;
            StatusDot.Fill = (Brush)FindResource("Success");
            StatusLabel.Text = string.IsNullOrWhiteSpace(name) ? _config.Host : name;
            Title = $"MacVNC — {StatusLabel.Text} ({w}×{h})";
            _bitmapGeneration = -1;

            if (isTurbo && _d3dPresenter is { IsReady: true } && _d3dHost != null)
            {
                ViewportCanvas.Visibility = Visibility.Collapsed;
                D3D11Container.Visibility = Visibility.Visible;
                _d3dHost.ShowLocalCursor = _config.InstantLocalCursor;
                if (!_turboClient.MacAccessibilityGranted)
                    TelemetryText.Text = "⚠ Activez Accessibilité pour MacVNCServer sur le Mac";
            }
            else
            {
                D3D11Container.Visibility = Visibility.Collapsed;
                ViewportCanvas.Visibility = Visibility.Visible;
                if (isTurbo)
                {
                    ClearRemoteCursor();
                    ViewportHost.Cursor = _config.InstantLocalCursor ? Cursors.Arrow : Cursors.None;
                }
            }

            UpdateViewportLayout();
            if (isTurbo) _turboClient.RequestKeyframe();
            ViewportHost.Focus();
        });
    }

    private void OnRemoteResolutionChanged(int w, int h)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Title = $"MacVNC — {StatusLabel.Text} ({w}×{h})";
            Interlocked.Exchange(ref _frameDirtyFlag, 1);
            UpdateViewportLayout();
        });
    }

    private void OnRemoteClipboardReceived(string text)
    {
        if (!_config.SyncClipboard || string.IsNullOrEmpty(text)) return;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                _lastClipboardFromMac = text;
                _suppressClipboardPush = true;
                Clipboard.SetText(text.Replace("\n", "\r\n"));
            }
            catch { }
            finally
            {
                _suppressClipboardPush = false;
            }
        });
    }

    private void OnRemoteStatsUpdated(RfbStats stats)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int physW = (int)Math.Round(_viewportRect.Width * dpi.DpiScaleX);
            int physH = (int)Math.Round(_viewportRect.Height * dpi.DpiScaleY);
            int pct = (int)Math.Round(_viewportRect.EffectivePhysicalScaleX * 100.0);

            string fpsPart = stats.Fps > 0.1 ? $"{stats.Fps:F0} FPS · {stats.Mbps:F1} Mbps · " : "";
            string summary = $"Mac {stats.Width}×{stats.Height} → {physW}×{physH} ({pct}%) · {fpsPart}{stats.LastEncoding}";
            TelemetryText.Text = summary;
            FsTelemetryText.Text = summary;

            bool congested = IsTurboActive && _turboClient.IsNetworkCongested;
            TelemetryBadge.BorderBrush = (Brush)FindResource(congested ? "Warning" : "BorderSubtle");
            TelemetryText.Foreground = (Brush)FindResource(congested ? "Warning" : "TextMuted");
        });
    }

    private void OnRemoteDisconnected(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ReleaseAllRemoteKeys();
            ClearRemoteCursor();
            D3D11Container.Visibility = Visibility.Collapsed;
            ViewportCanvas.Visibility = Visibility.Visible;
            FullscreenPillPopup.IsOpen = false;
            StatusDot.Fill = (Brush)FindResource("Danger");
            StatusLabel.Text = "Déconnecté";
            BtnDisconnect.Visibility = Visibility.Collapsed;
            BtnSwitchToTurbo.Visibility = Visibility.Collapsed;
            TelemetryBadge.BorderBrush = (Brush)FindResource("BorderSubtle");
            TelemetryText.Foreground = (Brush)FindResource("TextMuted");

            if (!_manualDisconnect && _config.AutoReconnect && !string.IsNullOrWhiteSpace(_config.Host))
            {
                StartAutoReconnect(reason);
            }
            else
            {
                if (!_manualDisconnect && !string.IsNullOrWhiteSpace(reason))
                    ShowConnectError(reason);
                ConnectOverlay.Visibility = Visibility.Visible;
            }
        });
    }

    private static string AppVersionString => $"v{AppUpdater.GetCurrentVersion()}";

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Win32Native.EnableDarkTitleBar(this);
        VersionBadgeText.Text = AppVersionString;
        Title = $"MacVNC {AppVersionString} — Contrôle Mac 120 FPS (D3D11 GPU)";

        _config = ConfigStore.Load();
        RestoreWindowGeometry();
        ApplyConfigToUi();

        _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        if (_hwndSource != null)
        {
            _hwndSource.AddHook(WndProc);
            Win32Native.AddClipboardFormatListener(_hwndSource.Handle);
        }

        InstallKeyboardHook();
        CompositionTarget.Rendering += OnCompositionRendering;
        _uiInitializing = false;

        if (_config.AutoConnectOnLaunch && !string.IsNullOrWhiteSpace(_config.Host))
        {
            _ = ConnectAsync();
        }
        else
        {
            BtnConnect.Focus();
        }

        StartAutoUpdateMonitor();
    }

    private void RestoreWindowGeometry()
    {
        if (_config.WindowWidth >= MinWidth && _config.WindowHeight >= MinHeight)
        {
            Width = _config.WindowWidth;
            Height = _config.WindowHeight;
        }
        if (!double.IsNaN(_config.WindowLeft) && !double.IsNaN(_config.WindowTop))
        {
            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;
            if (_config.WindowLeft >= vLeft - 40 && _config.WindowLeft < vRight - 100 &&
                _config.WindowTop >= vTop - 20 && _config.WindowTop < vBottom - 80)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = _config.WindowLeft;
                Top = _config.WindowTop;
            }
        }
        if (_config.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    private void ApplyConfigToUi()
    {
        TxtHost.Text = _config.Host ?? "";
        TxtUsername.Text = _config.Username ?? "";
        ChkRemember.IsChecked = _config.RememberCredentials;
        ChkAutoReconnect.IsChecked = _config.AutoReconnect;
        ChkAutoConnect.IsChecked = _config.AutoConnectOnLaunch;
        MenuShowStats.IsChecked = _config.ShowTelemetryBadge;
        TelemetryBadge.Visibility = _config.ShowTelemetryBadge ? Visibility.Visible : Visibility.Collapsed;
        MenuAdaptiveBitrate.IsChecked = _config.AdaptiveBitrate;
        _turboClient.AdaptiveBitrate = _config.AdaptiveBitrate;
        TglCapture.IsChecked = _config.CaptureKeyboard;
        TglNaturalScroll.IsChecked = _config.NaturalScroll;
        TglInstantCursor.IsChecked = _config.InstantLocalCursor;

        SelectComboByTag(CmbScaling, _config.ScalingMode.ToString());
        SelectComboByTag(CmbFilter, _config.FilterQuality.ToString());
        SelectComboByTag(CmbEncoding, _config.EncodingPreset.ToString());
        SelectComboByTag(CmbModifier, _config.ModifierMode.ToString());
        SelectComboByTag(CmbTurboProfile, Math.Clamp(_config.TurboProfileIndex, 0, TurboClient.Presets.Length - 1).ToString());

        _vncKeyMapper.ModifierMode = _config.ModifierMode;
        _turboKeyMapper.ModifierMode = _config.ModifierMode;
        ApplyFilterMode(_config.FilterQuality);
        ZoomControls.Visibility = _config.ScalingMode == DisplayScalingMode.Native1To1
            ? Visibility.Visible : Visibility.Collapsed;

        ApplyProtocolModeUi(_config.Protocol, loadSavedFields: true);
    }

    private void ApplyProtocolModeUi(ConnectionProtocol protocol, bool loadSavedFields)
    {
        _config.Protocol = protocol;
        bool turbo = protocol == ConnectionProtocol.TurboH264;

        BtnModeTurbo.IsChecked = turbo;
        BtnModeVnc.IsChecked = !turbo;

        CmbTurboProfile.Visibility = turbo ? Visibility.Visible : Visibility.Collapsed;
        TglInstantCursor.Visibility = turbo ? Visibility.Visible : Visibility.Collapsed;
        CmbEncoding.Visibility = turbo ? Visibility.Collapsed : Visibility.Visible;
        CmbFilter.Visibility = turbo ? Visibility.Collapsed : Visibility.Visible;
        UsernamePanel.Visibility = turbo ? Visibility.Collapsed : Visibility.Visible;

        if (loadSavedFields)
        {
            TxtPort.Text = turbo
                ? (_config.TurboPort > 0 ? _config.TurboPort : 5950).ToString()
                : (_config.Port > 0 ? _config.Port : 5900).ToString();
            TxtPassword.Password = Win32Native.UnprotectString(
                turbo ? _config.ProtectedTurboPassword : _config.ProtectedPassword);
        }

        LblPassword.Text = turbo
            ? "Mot de passe Turbo (laisser vide si non défini sur le Mac)"
            : "Mot de passe macOS (ou VNC)";
        BtnConnect.Content = turbo
            ? "⚡ Connecter en Turbo 120 FPS GPU"
            : "🖥 Connecter en VNC / ARD";
        ModeHintText.Text = turbo
            ? "Mode Turbo GPU : Apple VideoToolbox H.264 → RTX 4090 NVDEC VRAM → Direct3D11 Flip-Model 240 Hz (sans limite WPF 60 Hz, ~2 ms)."
            : "Mode VNC / ARD natif : utilise le Partage d'écran intégré de macOS (port 5900, fonctionne aussi sur l'écran de verrouillage).";
    }

    private void BtnModeTurbo_Click(object sender, RoutedEventArgs e)
    {
        ApplyProtocolModeUi(ConnectionProtocol.TurboH264, loadSavedFields: true);
        ErrorBox.Visibility = Visibility.Collapsed;
    }

    private void BtnModeVnc_Click(object sender, RoutedEventArgs e)
    {
        ApplyProtocolModeUi(ConnectionProtocol.ClassicVnc, loadSavedFields: true);
        ErrorBox.Visibility = Visibility.Collapsed;
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void SaveCurrentConfig()
    {
        if (_uiInitializing) return;

        _config.Host = TxtHost.Text.Trim();
        if (int.TryParse(TxtPort.Text.Trim(), out int p) && p is > 0 and <= 65535)
        {
            if (IsTurboActive) _config.TurboPort = p;
            else _config.Port = p;
        }

        _config.RememberCredentials = ChkRemember.IsChecked == true;
        _config.AutoReconnect = ChkAutoReconnect.IsChecked == true;
        _config.AutoConnectOnLaunch = ChkAutoConnect.IsChecked == true;
        _config.ShowTelemetryBadge = MenuShowStats.IsChecked;
        _config.AdaptiveBitrate = MenuAdaptiveBitrate.IsChecked;
        _turboClient.AdaptiveBitrate = _config.AdaptiveBitrate;
        _config.CaptureKeyboard = TglCapture.IsChecked == true;
        _config.NaturalScroll = TglNaturalScroll.IsChecked == true;
        _config.InstantLocalCursor = TglInstantCursor.IsChecked == true;

        if (_config.RememberCredentials)
        {
            if (IsTurboActive)
            {
                _config.ProtectedTurboPassword = Win32Native.ProtectString(TxtPassword.Password);
            }
            else
            {
                _config.Username = TxtUsername.Text.Trim();
                _config.ProtectedPassword = Win32Native.ProtectString(TxtPassword.Password);
            }
        }
        else
        {
            if (IsTurboActive) _config.ProtectedTurboPassword = "";
            else { _config.Username = ""; _config.ProtectedPassword = ""; }
        }

        ConfigStore.Save(_config);
    }

    private TurboStreamProfile CurrentTurboProfile =>
        TurboClient.Presets[Math.Clamp(_config.TurboProfileIndex, 0, TurboClient.Presets.Length - 1)];

    // ─── WPF FALLBACK / CLASSIC VNC RENDERING LOOP ─────────────────────────────

    private unsafe void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _frameDirtyFlag, 0) == 0)
            return;

        if (D3D11Container.Visibility == Visibility.Visible)
            return;

        var fb = ActiveFramebuffer;
        if (fb == null) return;

        bool layoutNeeded = false;
        lock (fb.SyncRoot)
        {
            if (fb.Width <= 0 || fb.Height <= 0 || fb.Pixels.Length == 0)
                return;

            if (_bitmap == null || _bitmapGeneration != fb.Generation ||
                _bitmap.PixelWidth != fb.Width || _bitmap.PixelHeight != fb.Height)
            {
                _bitmap = new WriteableBitmap(fb.Width, fb.Height, 96, 96, PixelFormats.Bgr32, null);
                _bitmapGeneration = fb.Generation;
                RemoteImage.Source = _bitmap;
                fb.MarkDirtyLocked(0, 0, fb.Width, fb.Height);
                layoutNeeded = true;
            }

            if (!fb.TryConsumeDirtyLocked(out int x, out int y, out int w, out int h))
                return;

            _bitmap.Lock();
            try
            {
                int srcStride = fb.Stride;
                int dstStride = _bitmap.BackBufferStride;
                int rowBytes = w * 4;

                fixed (byte* pSrcBase = fb.Pixels)
                {
                    byte* pDstBase = (byte*)_bitmap.BackBuffer;
                    if (x == 0 && w == fb.Width && srcStride == dstStride)
                    {
                        long totalBytes = (long)h * rowBytes;
                        Buffer.MemoryCopy(pSrcBase + (long)y * srcStride, pDstBase + (long)y * dstStride, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (int row = 0; row < h; row++)
                        {
                            byte* s = pSrcBase + (y + row) * srcStride + x * 4;
                            byte* d = pDstBase + (y + row) * dstStride + x * 4;
                            Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                        }
                    }
                }
                _bitmap.AddDirtyRect(new Int32Rect(x, y, w, h));
            }
            finally
            {
                _bitmap.Unlock();
            }
        }

        if (layoutNeeded)
            UpdateViewportLayout();
    }

    // ─── RESOLUTION & VIEWPORT SCALING ─────────────────────────────────────────

    private void UpdateViewportLayout()
    {
        int fbW = ActiveFbWidth;
        int fbH = ActiveFbHeight;
        if (fbW <= 0 || fbH <= 0) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        _viewportRect = ViewportMapper.ComputeLayout(
            ViewportHost.ActualWidth,
            ViewportHost.ActualHeight,
            fbW,
            fbH,
            dpi.DpiScaleX,
            dpi.DpiScaleY,
            _config.ScalingMode,
            _zoom,
            ref _panX,
            ref _panY);

        Canvas.SetLeft(RemoteImage, _viewportRect.X);
        Canvas.SetTop(RemoteImage, _viewportRect.Y);
        RemoteImage.Width = Math.Max(0, _viewportRect.Width);
        RemoteImage.Height = Math.Max(0, _viewportRect.Height);

        _d3dPresenter?.UpdateScaling(_config.ScalingMode, _zoom, _panX, _panY, dpi.DpiScaleX, dpi.DpiScaleY);
        ZoomLabel.Text = $"{Math.Round(_zoom * 100)}%";
    }

    private void ViewportHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateViewportLayout();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateViewportLayout();
    }

    // ─── CONNECTION & AUTO-RECONNECT ───────────────────────────────────────────

    private async void BtnConnect_Click(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async void ConnectField_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectAsync();
        }
    }

    private async Task ConnectAsync()
    {
        if (_isConnecting) return;

        string host = TxtHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            ShowConnectError("Veuillez saisir l'adresse IP du Mac.");
            return;
        }
        if (!int.TryParse(TxtPort.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            ShowConnectError("Port invalide (5950 pour Turbo, 5900 pour VNC/ARD).");
            return;
        }

        string user = TxtUsername.Text.Trim();
        string pass = TxtPassword.Password;
        bool turbo = IsTurboActive;
        var turboProfile = CurrentTurboProfile;
        var vncPreset = _config.EncodingPreset;

        _manualDisconnect = false;
        _reconnectCts?.Cancel();
        SaveCurrentConfig();

        _vncClient.Disconnect(silent: true);
        _turboClient.Disconnect(silent: true);

        _isConnecting = true;
        BtnConnect.IsEnabled = false;
        BtnConnect.Content = turbo ? "Connexion Turbo GPU…" : "Connexion VNC / ARD…";
        ErrorBox.Visibility = Visibility.Collapsed;
        StatusDot.Fill = (Brush)FindResource("Warning");
        StatusLabel.Text = $"Connexion à {host}:{port}…";

        try
        {
            await Task.Run(() =>
            {
                if (turbo)
                    _turboClient.Connect(host, port, pass, turboProfile);
                else
                    _vncClient.Connect(host, port, user, pass, vncPreset);
            });
        }
        catch (MacLockedException lockedEx)
        {
            StatusDot.Fill = (Brush)FindResource("Warning");
            StatusLabel.Text = "Mac verrouillé";
            ShowConnectError(lockedEx.Message, showUnlockButton: true);
            ConnectOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StatusDot.Fill = (Brush)FindResource("Danger");
            StatusLabel.Text = "Échec";
            ShowConnectError(ex.Message);
            ConnectOverlay.Visibility = Visibility.Visible;
        }
        finally
        {
            _isConnecting = false;
            BtnConnect.IsEnabled = true;
            ApplyProtocolModeUi(_config.Protocol, loadSavedFields: false);
        }
    }

    private void StartAutoReconnect(string reason)
    {
        _reconnectCts?.Cancel();
        _reconnectCts = new CancellationTokenSource();
        var ct = _reconnectCts.Token;

        ReconnectPopup.IsOpen = true;
        StatusDot.Fill = (Brush)FindResource("Warning");
        StatusLabel.Text = "Reconnexion…";

        bool turbo = IsTurboActive;
        string host = _config.Host;
        int port = turbo ? _config.TurboPort : _config.Port;
        string user = TxtUsername.Text.Trim();
        string pass = TxtPassword.Password;
        var turboProfile = CurrentTurboProfile;
        var vncPreset = _config.EncodingPreset;

        Task.Run(async () =>
        {
            int delaySec = 2;
            int attempt = 1;
            while (!ct.IsCancellationRequested)
            {
                await Dispatcher.InvokeAsync(() =>
                    ReconnectBannerText.Text = $"Connexion perdue ({reason}). Tentative #{attempt} dans {delaySec}s…");

                try { await Task.Delay(delaySec * 1000, ct); }
                catch (TaskCanceledException) { return; }

                try
                {
                    await Dispatcher.InvokeAsync(() =>
                        ReconnectBannerText.Text = $"Reconnexion à {host}:{port} (tentative #{attempt})…");
                    if (turbo)
                        _turboClient.Connect(host, port, pass, turboProfile);
                    else
                        _vncClient.Connect(host, port, user, pass, vncPreset);
                    return;
                }
                catch (UnauthorizedAccessException authEx)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ReconnectPopup.IsOpen = false;
                        ShowConnectError(authEx.Message);
                        ConnectOverlay.Visibility = Visibility.Visible;
                    });
                    return;
                }
                catch
                {
                    attempt++;
                    delaySec = Math.Min(delaySec * 2, 10);
                }
            }
        }, ct);
    }

    private void BtnCancelReconnect_Click(object sender, RoutedEventArgs e)
    {
        _manualDisconnect = true;
        _updateTimer?.Stop();
        _reconnectCts?.Cancel();
        ReconnectPopup.IsOpen = false;
        ConnectOverlay.Visibility = Visibility.Visible;
    }

    private void BtnReconnect_Click(object sender, RoutedEventArgs e)
    {
        if (IsAnyConnected)
        {
            if (IsTurboActive) _turboClient.ReconfigureStream(CurrentTurboProfile);
            else _vncClient.RequestFullRefresh();
            ViewportHost.Focus();
        }
        else
        {
            ConnectOverlay.Visibility = Visibility.Visible;
        }
    }

    private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
    {
        _manualDisconnect = true;
        _updateTimer?.Stop();
        _reconnectCts?.Cancel();
        ReconnectPopup.IsOpen = false;
        FullscreenPillPopup.IsOpen = false;
        _turboClient.Disconnect();
        _vncClient.Disconnect();
        D3D11Container.Visibility = Visibility.Collapsed;
        ViewportCanvas.Visibility = Visibility.Visible;
        ConnectOverlay.Visibility = Visibility.Visible;
    }

    private void ShowConnectError(string message, bool showUnlockButton = false)
    {
        ErrorText.Text = message;
        BtnUnlockViaVnc.Visibility = showUnlockButton ? Visibility.Visible : Visibility.Collapsed;
        ErrorBox.Visibility = Visibility.Visible;
    }

    private async void BtnUnlockViaVnc_Click(object sender, RoutedEventArgs e)
    {
        ApplyProtocolModeUi(ConnectionProtocol.ClassicVnc, loadSavedFields: true);
        ErrorBox.Visibility = Visibility.Collapsed;
        await ConnectAsync();
    }

    private async void BtnSwitchToTurbo_Click(object sender, RoutedEventArgs e)
    {
        _manualDisconnect = true;
        _vncClient.Disconnect(silent: true);
        ApplyProtocolModeUi(ConnectionProtocol.TurboH264, loadSavedFields: true);
        await ConnectAsync();
    }

    private void MenuShowStats_Click(object sender, RoutedEventArgs e)
    {
        SetShowStats(MenuShowStats.IsChecked);
    }

    private void SetShowStats(bool show)
    {
        _config.ShowTelemetryBadge = show;
        MenuShowStats.IsChecked = show;
        TelemetryBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SaveCurrentConfig();
    }

    private void MenuAdaptiveBitrate_Click(object sender, RoutedEventArgs e)
    {
        _config.AdaptiveBitrate = MenuAdaptiveBitrate.IsChecked;
        _turboClient.AdaptiveBitrate = _config.AdaptiveBitrate;
        SaveCurrentConfig();
    }

    private void StartAutoUpdateMonitor()
    {
        _updateTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromHours(6)
        };
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync(interactive: false);
        _updateTimer.Start();

        _ = CheckForUpdatesAfterDelayAsync();
    }

    private async Task CheckForUpdatesAfterDelayAsync()
    {
        try
        {
            await Task.Delay(3000);
            await CheckForUpdatesAsync(interactive: false);
        }
        catch { }
    }

    private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdateBusy) return;
        if (_availableUpdate != null)
            await PromptAndInstallUpdateAsync(_availableUpdate);
        else
            await CheckForUpdatesAsync(interactive: true);
    }

    private async void MenuCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdateBusy) return;
        if (_availableUpdate != null)
            await PromptAndInstallUpdateAsync(_availableUpdate);
        else
            await CheckForUpdatesAsync(interactive: true);
    }

    private void MenuReportBug_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppUpdater.OpenUrlInBrowser(AppUpdater.IssuesUrl);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Impossible d'ouvrir le navigateur : {ex.Message}", "MacVNC",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_isUpdateBusy) return;
        _isUpdateBusy = true;
        BtnUpdateOverlay.Content = "⏳ Vérif…";
        BtnUpdateOverlay.IsEnabled = false;

        try
        {
            var result = await AppUpdater.CheckForUpdateAsync();
            if (result.UpdateAvailable)
            {
                _availableUpdate = result.Manifest;
                string label = $"⬇ MAJ v{result.Manifest.Version}";
                string tip = string.IsNullOrWhiteSpace(result.Manifest.Notes)
                    ? $"Nouvelle version v{result.Manifest.Version} disponible — cliquer pour installer (Ctrl+Alt+U)"
                    : $"v{result.Manifest.Version} : {result.Manifest.Notes}";

                BtnUpdateToolbar.Content = label;
                BtnUpdateToolbar.ToolTip = tip;
                BtnUpdateToolbar.Visibility = Visibility.Visible;

                BtnUpdateOverlay.Content = label;
                BtnUpdateOverlay.ToolTip = tip;
                BtnUpdateOverlay.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x53, 0x2D));
                BtnUpdateOverlay.BorderBrush = (Brush)FindResource("Success");
                BtnUpdateOverlay.Foreground = new SolidColorBrush(Color.FromRgb(0xBB, 0xF7, 0xD0));

                MenuCheckUpdate.Header = $"⬇ Installer MAJ v{result.Manifest.Version} (Ctrl+Alt+U)";

                _isUpdateBusy = false;
                BtnUpdateOverlay.IsEnabled = true;

                if (interactive)
                    await PromptAndInstallUpdateAsync(result.Manifest);
                return;
            }

            _availableUpdate = null;
            BtnUpdateToolbar.Visibility = Visibility.Collapsed;
            BtnUpdateOverlay.Content = "✓ À jour";
            BtnUpdateOverlay.Background = Brushes.Transparent;
            BtnUpdateOverlay.BorderBrush = Brushes.Transparent;
            BtnUpdateOverlay.Foreground = (Brush)FindResource("Success");
            BtnUpdateOverlay.ToolTip = $"MacVNC {AppVersionString} est à jour — cliquer pour revérifier (Ctrl+Alt+U)";
            MenuCheckUpdate.Header = "🔄 Vérifier les mises à jour (Ctrl+Alt+U)";

            if (interactive)
            {
                MessageBox.Show(this,
                    $"MacVNC {AppVersionString} est déjà à la dernière version disponible.",
                    "Mise à jour MacVNC",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            BtnUpdateOverlay.Content = "↻ Vérifier MAJ";
            BtnUpdateOverlay.Background = Brushes.Transparent;
            BtnUpdateOverlay.BorderBrush = Brushes.Transparent;
            BtnUpdateOverlay.Foreground = (Brush)FindResource("TextMuted");

            if (interactive)
            {
                MessageBox.Show(this,
                    $"Impossible de vérifier les mises à jour :\n{ex.Message}",
                    "Mise à jour MacVNC",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _isUpdateBusy = false;
            BtnUpdateOverlay.IsEnabled = true;
            BtnUpdateToolbar.IsEnabled = true;
        }
    }

    private async Task PromptAndInstallUpdateAsync(UpdateManifest manifest)
    {
        if (_isUpdateBusy) return;

        if (!AppUpdater.CanSelfReplace(out _, out string reason))
        {
            var openChoice = MessageBox.Show(this,
                $"Nouvelle version v{manifest.Version} disponible (actuelle : {AppVersionString}).\n\n" +
                $"{reason}\n\nOuvrir la page GitHub Releases pour télécharger manuellement ?",
                "Mise à jour MacVNC",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (openChoice == MessageBoxResult.Yes)
                AppUpdater.OpenUrlInBrowser(manifest.ReleaseUrl);
            return;
        }

        string notesBlock = string.IsNullOrWhiteSpace(manifest.Notes)
            ? ""
            : $"\n\nNouveautés :\n{manifest.Notes}";

        var confirm = MessageBox.Show(this,
            $"MacVNC v{manifest.Version} est disponible (version actuelle : {AppVersionString}).{notesBlock}\n\n" +
            "Télécharger, vérifier (SHA-256) et redémarrer MacVNC maintenant ?",
            $"Mise à jour vers v{manifest.Version}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        _isUpdateBusy = true;
        BtnUpdateToolbar.IsEnabled = false;
        BtnUpdateOverlay.IsEnabled = false;

        var progress = new Progress<UpdateProgress>(p =>
        {
            string text = p.Percent.HasValue ? $"⬇ {p.Percent.Value:0}%" : p.Stage;
            BtnUpdateToolbar.Content = text;
            BtnUpdateOverlay.Content = text;
        });

        try
        {
            await AppUpdater.DownloadAndStageUpdateAsync(manifest, progress);
            _manualDisconnect = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            string label = $"⬇ MAJ v{manifest.Version}";
            BtnUpdateToolbar.Content = label;
            BtnUpdateOverlay.Content = label;
            _isUpdateBusy = false;
            BtnUpdateToolbar.IsEnabled = true;
            BtnUpdateOverlay.IsEnabled = true;

            var fallback = MessageBox.Show(this,
                $"Échec de la mise à jour automatique :\n{ex.Message}\n\n" +
                "Ouvrir la page GitHub Releases dans le navigateur ?",
                "Erreur de mise à jour",
                MessageBoxButton.YesNo,
                MessageBoxImage.Error);
            if (fallback == MessageBoxResult.Yes)
                AppUpdater.OpenUrlInBrowser(manifest.ReleaseUrl);
        }
    }

    private void BtnScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (!IsAnyConnected) return;
        try
        {
            byte[]? bgra = null;
            int w = 0, h = 0;

            if (IsTurboActive && D3D11Container.Visibility == Visibility.Visible && _d3dPresenter != null)
            {
                bgra = _d3dPresenter.TryCaptureBackBufferBgra(out w, out h);
            }
            else if (ActiveFramebuffer != null)
            {
                var fb = ActiveFramebuffer;
                lock (fb.SyncRoot)
                {
                    if (fb.Width > 0 && fb.Height > 0 && fb.Pixels.Length >= fb.Width * fb.Height * 4)
                    {
                        w = fb.Width;
                        h = fb.Height;
                        bgra = new byte[w * h * 4];
                        Buffer.BlockCopy(fb.Pixels, 0, bgra, 0, bgra.Length);
                    }
                }
            }

            if (bgra == null || w <= 0 || h <= 0) return;

            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, bgra, w * 4);
            bmp.Freeze();
            Clipboard.SetImage(bmp);

            string picsDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "MacVNC");
            System.IO.Directory.CreateDirectory(picsDir);
            string file = System.IO.Path.Combine(picsDir, $"MacVNC_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = System.IO.File.Create(file))
                enc.Save(fs);

            TelemetryText.Text = $"📸 Capture enregistrée + copiée ({w}×{h})";
        }
        catch { }
        ViewportHost.Focus();
    }

    // ─── DIRECT 240Hz WIN32 MOUSE INPUT FROM D3D11 SURFACE ─────────────────────

    private Point PhysicalToDip(int physX, int physY)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(physX / dpi.DpiScaleX, physY / dpi.DpiScaleY);
    }

    private (float NormX, float NormY) MapD3DPhysicalToNormalized(int physX, int physY)
    {
        if (_d3dPresenter != null)
            return _d3dPresenter.MapPhysicalToNormalized(physX, physY);
        return MapToNormalized(PhysicalToDip(physX, physY));
    }

    private void OnD3DNativeMouseMove(int physX, int physY)
    {
        if (!_turboClient.IsConnected || ConnectOverlay.Visibility == Visibility.Visible) return;

        // Top-center hover reveals floating fullscreen toolbar pill cleanly over D3D11!
        if (_isFullscreen && physY <= 6 && Math.Abs(physX - _d3dPhysW / 2) <= 360)
        {
            ShowFullscreenPill();
        }

        Point pos = PhysicalToDip(physX, physY);

        if (_isPanning && _config.ScalingMode == DisplayScalingMode.Native1To1)
        {
            _panX = _panStartX - (pos.X - _panStartMouse.X);
            _panY = _panStartY - (pos.Y - _panStartMouse.Y);
            UpdateViewportLayout();
            _turboClient.RequestKeyframe();
            return;
        }

        if (_config.ScalingMode == DisplayScalingMode.Native1To1 && (_viewportRect.MaxPanX > 0 || _viewportRect.MaxPanY > 0))
        {
            const double edge = 18;
            const double step = 16;
            bool panned = false;
            if (pos.X < edge && _panX > 0) { _panX -= step; panned = true; }
            else if (pos.X > ViewportHost.ActualWidth - edge && _panX < _viewportRect.MaxPanX) { _panX += step; panned = true; }
            if (pos.Y < edge && _panY > 0) { _panY -= step; panned = true; }
            else if (pos.Y > ViewportHost.ActualHeight - edge && _panY < _viewportRect.MaxPanY) { _panY += step; panned = true; }
            if (panned) { UpdateViewportLayout(); _turboClient.RequestKeyframe(); }
        }

        long now = Stopwatch.GetTimestamp();
        if (now - _lastMoveSentTicks < MoveCoalesceTurboTicks) return;

        var (nx, ny) = MapD3DPhysicalToNormalized(physX, physY);
        int fbX = (int)Math.Round(nx * Math.Max(1, ActiveFbWidth - 1));
        int fbY = (int)Math.Round(ny * Math.Max(1, ActiveFbHeight - 1));
        if (fbX == _lastSentFbX && fbY == _lastSentFbY) return;

        _lastSentFbX = fbX;
        _lastSentFbY = fbY;
        _lastMoveSentTicks = now;

        _turboClient.SendMouseEvent(0, nx, ny);
    }

    private void OnD3DNativeMouseButton(int btn, int physX, int physY, bool isDown)
    {
        if (!_turboClient.IsConnected || ConnectOverlay.Visibility == Visibility.Visible) return;

        Point pos = PhysicalToDip(physX, physY);

        if (btn == 2 && _config.ScalingMode == DisplayScalingMode.Native1To1 && (_viewportRect.MaxPanX > 0 || _viewportRect.MaxPanY > 0))
        {
            if (isDown)
            {
                _isPanning = true;
                _panStartMouse = pos;
                _panStartX = _panX;
                _panStartY = _panY;
            }
            else
            {
                _isPanning = false;
            }
            return;
        }

        byte action = (btn, isDown) switch
        {
            (0, true) => 1,
            (0, false) => 2,
            (1, true) => 3,
            (1, false) => 4,
            (2, true) => 5,
            (2, false) => 6,
            _ => 0xFF
        };
        if (action == 0xFF) return;

        var (nx, ny) = MapD3DPhysicalToNormalized(physX, physY);
        _turboClient.SendMouseEvent(action, nx, ny);
    }

    private void OnD3DNativeMouseWheel(int delta, int physX, int physY, bool isHorizontal)
    {
        if (!_turboClient.IsConnected || ConnectOverlay.Visibility == Visibility.Visible) return;

        if (!isHorizontal && _config.ScalingMode == DisplayScalingMode.Native1To1 &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SetZoom(_zoom * (delta > 0 ? 1.12 : 0.89));
            _turboClient.RequestKeyframe();
            return;
        }

        var (nx, ny) = MapD3DPhysicalToNormalized(physX, physY);
        int pixels = (int)Math.Round(delta * (isHorizontal ? -0.45 : 0.45));
        if (_config.NaturalScroll) pixels = -pixels;
        short clamped = (short)Math.Clamp(pixels, -1000, 1000);

        if (isHorizontal)
            _turboClient.SendMouseEvent(7, nx, ny, clamped, 0);
        else
            _turboClient.SendMouseEvent(7, nx, ny, 0, clamped);
    }

    // ─── WPF MOUSE INPUT (Classic VNC / CPU Fallback) ──────────────────────────

    private (float NormX, float NormY) MapToNormalized(Point pos)
    {
        if (_viewportRect.Width <= 0 || _viewportRect.Height <= 0) return (0f, 0f);
        float nx = (float)Math.Clamp((pos.X - _viewportRect.X) / _viewportRect.Width, 0.0, 1.0);
        float ny = (float)Math.Clamp((pos.Y - _viewportRect.Y) / _viewportRect.Height, 0.0, 1.0);
        return (nx, ny);
    }

    private void ViewportHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (!IsAnyConnected || ConnectOverlay.Visibility == Visibility.Visible) return;
        if (D3D11Container.Visibility == Visibility.Visible) return;

        Point pos = e.GetPosition(ViewportHost);

        if (_isPanning && _config.ScalingMode == DisplayScalingMode.Native1To1)
        {
            _panX = _panStartX - (pos.X - _panStartMouse.X);
            _panY = _panStartY - (pos.Y - _panStartMouse.Y);
            UpdateViewportLayout();
            return;
        }

        if (_config.ScalingMode == DisplayScalingMode.Native1To1 && (_viewportRect.MaxPanX > 0 || _viewportRect.MaxPanY > 0))
        {
            const double edge = 18;
            const double step = 14;
            bool panned = false;
            if (pos.X < edge && _panX > 0) { _panX -= step; panned = true; }
            else if (pos.X > ViewportHost.ActualWidth - edge && _panX < _viewportRect.MaxPanX) { _panX += step; panned = true; }
            if (pos.Y < edge && _panY > 0) { _panY -= step; panned = true; }
            else if (pos.Y > ViewportHost.ActualHeight - edge && _panY < _viewportRect.MaxPanY) { _panY += step; panned = true; }
            if (panned) UpdateViewportLayout();
        }

        long now = Stopwatch.GetTimestamp();
        long minInterval = IsTurboActive ? MoveCoalesceTurboTicks : MoveCoalesceVncTicks;
        if (now - _lastMoveSentTicks < minInterval) return;

        var (fbX, fbY) = ViewportMapper.MapToFramebuffer(pos.X, pos.Y, _viewportRect, ActiveFbWidth, ActiveFbHeight);
        if (fbX == _lastSentFbX && fbY == _lastSentFbY) return;

        _lastSentFbX = fbX;
        _lastSentFbY = fbY;
        _lastMoveSentTicks = now;

        if (IsTurboActive)
        {
            var (nx, ny) = MapToNormalized(pos);
            _turboClient.SendMouseEvent(0, nx, ny);
        }
        else
        {
            _vncClient.SendPointerEvent(_mouseButtons, fbX, fbY);
        }
    }

    private void ViewportHost_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsAnyConnected || ConnectOverlay.Visibility == Visibility.Visible) return;
        if (D3D11Container.Visibility == Visibility.Visible) return;

        ViewportHost.Focus();
        Point pos = e.GetPosition(ViewportHost);

        if (e.ChangedButton == MouseButton.Middle &&
            _config.ScalingMode == DisplayScalingMode.Native1To1 &&
            (_viewportRect.MaxPanX > 0 || _viewportRect.MaxPanY > 0))
        {
            _isPanning = true;
            _panStartMouse = pos;
            _panStartX = _panX;
            _panStartY = _panY;
            ViewportHost.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (IsTurboActive)
        {
            byte action = e.ChangedButton switch { MouseButton.Left => 1, MouseButton.Right => 3, MouseButton.Middle => 5, _ => 0xFF };
            if (action == 0xFF) return;
            var (nx, ny) = MapToNormalized(pos);
            _turboClient.SendMouseEvent(action, nx, ny);
            e.Handled = true;
            return;
        }

        byte bit = MouseButtonToMask(e.ChangedButton);
        if (bit == 0) return;

        _mouseButtons |= bit;
        var (fbX, fbY) = ViewportMapper.MapToFramebuffer(pos.X, pos.Y, _viewportRect, ActiveFbWidth, ActiveFbHeight);
        _lastSentFbX = fbX;
        _lastSentFbY = fbY;
        _vncClient.SendPointerEvent(_mouseButtons, fbX, fbY);
        e.Handled = true;
    }

    private void ViewportHost_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning && e.ChangedButton == MouseButton.Middle)
        {
            _isPanning = false;
            ViewportHost.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (!IsAnyConnected || ConnectOverlay.Visibility == Visibility.Visible) return;
        if (D3D11Container.Visibility == Visibility.Visible) return;

        Point pos = e.GetPosition(ViewportHost);

        if (IsTurboActive)
        {
            byte action = e.ChangedButton switch { MouseButton.Left => 2, MouseButton.Right => 4, MouseButton.Middle => 6, _ => 0xFF };
            if (action == 0xFF) return;
            var (nx, ny) = MapToNormalized(pos);
            _turboClient.SendMouseEvent(action, nx, ny);
            e.Handled = true;
            return;
        }

        byte bit = MouseButtonToMask(e.ChangedButton);
        if (bit == 0) return;

        _mouseButtons &= (byte)~bit;
        var (fbX, fbY) = ViewportMapper.MapToFramebuffer(pos.X, pos.Y, _viewportRect, ActiveFbWidth, ActiveFbHeight);
        _lastSentFbX = fbX;
        _lastSentFbY = fbY;
        _vncClient.SendPointerEvent(_mouseButtons, fbX, fbY);
        e.Handled = true;
    }

    private void ViewportHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsAnyConnected || ConnectOverlay.Visibility == Visibility.Visible) return;
        if (D3D11Container.Visibility == Visibility.Visible) return;

        if (_config.ScalingMode == DisplayScalingMode.Native1To1 &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SetZoom(_zoom * (e.Delta > 0 ? 1.12 : 0.89));
            e.Handled = true;
            return;
        }

        Point pos = e.GetPosition(ViewportHost);

        if (IsTurboActive)
        {
            int pixels = (int)Math.Round(e.Delta * 0.45);
            if (_config.NaturalScroll) pixels = -pixels;
            var (nx, ny) = MapToNormalized(pos);
            _turboClient.SendMouseEvent(7, nx, ny, 0, (short)Math.Clamp(pixels, -1000, 1000));
            e.Handled = true;
            return;
        }

        _wheelDeltaAccum += e.Delta;
        int steps = _wheelDeltaAccum / 120;
        if (steps == 0) return;
        _wheelDeltaAccum -= steps * 120;

        var (fbX, fbY) = ViewportMapper.MapToFramebuffer(pos.X, pos.Y, _viewportRect, ActiveFbWidth, ActiveFbHeight);
        bool scrollUp = steps > 0;
        if (_config.NaturalScroll) scrollUp = !scrollUp;
        byte wheelBit = scrollUp ? (byte)0x08 : (byte)0x10;

        int count = Math.Min(Math.Abs(steps), 6);
        for (int i = 0; i < count; i++)
        {
            _vncClient.SendPointerEvent((byte)(_mouseButtons | wheelBit), fbX, fbY);
            _vncClient.SendPointerEvent(_mouseButtons, fbX, fbY);
        }
        e.Handled = true;
    }

    private void HandleHorizontalWheel(int delta)
    {
        if (!IsAnyConnected || ConnectOverlay.Visibility == Visibility.Visible) return;
        if (D3D11Container.Visibility == Visibility.Visible) return;

        Point pos = Mouse.GetPosition(ViewportHost);

        if (IsTurboActive)
        {
            int pixels = (int)Math.Round(-delta * 0.45);
            if (_config.NaturalScroll) pixels = -pixels;
            var (nx, ny) = MapToNormalized(pos);
            _turboClient.SendMouseEvent(7, nx, ny, (short)Math.Clamp(pixels, -1000, 1000), 0);
            return;
        }

        _hWheelDeltaAccum += delta;
        int steps = _hWheelDeltaAccum / 120;
        if (steps == 0) return;
        _hWheelDeltaAccum -= steps * 120;

        var (fbX, fbY) = ViewportMapper.MapToFramebuffer(pos.X, pos.Y, _viewportRect, ActiveFbWidth, ActiveFbHeight);
        bool scrollRight = steps > 0;
        if (_config.NaturalScroll) scrollRight = !scrollRight;
        byte wheelBit = scrollRight ? (byte)0x40 : (byte)0x20;

        int count = Math.Min(Math.Abs(steps), 6);
        for (int i = 0; i < count; i++)
        {
            _vncClient.SendPointerEvent((byte)(_mouseButtons | wheelBit), fbX, fbY);
            _vncClient.SendPointerEvent(_mouseButtons, fbX, fbY);
        }
    }

    private void ViewportHost_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_mouseButtons != 0 && _vncClient.IsConnected && !IsTurboActive && !_isPanning)
        {
            _mouseButtons = 0;
            _vncClient.SendPointerEvent(0, Math.Max(0, _lastSentFbX), Math.Max(0, _lastSentFbY));
        }
    }

    private static byte MouseButtonToMask(MouseButton btn) => btn switch
    {
        MouseButton.Left => 0x01,
        MouseButton.Middle => 0x02,
        MouseButton.Right => 0x04,
        _ => 0
    };

    // ─── KEYBOARD HOOK + WIN32 WNDPROC ─────────────────────────────────────────

    private bool ShouldCaptureRemoteKeys =>
        _isWindowFocused &&
        IsAnyConnected &&
        ConnectOverlay.Visibility != Visibility.Visible;

    private void DispatchRemoteKey(int vk, uint scanCode, bool isExtended, bool isDown)
    {
        if (IsTurboActive)
            _turboKeyMapper.HandleKey(_turboClient, vk, scanCode, isExtended, isDown);
        else
            _vncKeyMapper.HandleKey(_vncClient, vk, scanCode, isExtended, isDown);
    }

    private void ReleaseAllRemoteKeys()
    {
        _vncKeyMapper.ReleaseAllKeys(_vncClient);
        _turboKeyMapper.ReleaseAllKeys(_turboClient);
    }

    private void InstallKeyboardHook()
    {
        _kbHookProc = LowLevelKeyboardCallback;
        using var proc = Process.GetCurrentProcess();
        using var mod = proc.MainModule;
        IntPtr hMod = Win32Native.GetModuleHandleW(mod?.ModuleName);
        _kbHook = Win32Native.SetWindowsHookExW(Win32Native.WH_KEYBOARD_LL, _kbHookProc, hMod, 0);
    }

    private void UninstallKeyboardHook()
    {
        if (_kbHook != IntPtr.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_kbHook);
            _kbHook = IntPtr.Zero;
        }
    }

    private IntPtr LowLevelKeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && ShouldCaptureRemoteKeys)
        {
            var info = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool isDown = msg == Win32Native.WM_KEYDOWN || msg == Win32Native.WM_SYSKEYDOWN;
            bool isUp = msg == Win32Native.WM_KEYUP || msg == Win32Native.WM_SYSKEYUP;
            int vk = (int)info.vkCode;
            bool isExtended = (info.flags & Win32Native.LLKHF_EXTENDED) != 0;

            bool ctrl = (Win32Native.GetAsyncKeyState(MacKeyMapper.VK_CONTROL) & 0x8000) != 0;
            bool alt = (Win32Native.GetAsyncKeyState(MacKeyMapper.VK_MENU) & 0x8000) != 0;

            if (isDown && ctrl && alt && vk == 'F')
            {
                Dispatcher.BeginInvoke(ToggleFullscreen);
                return (IntPtr)1;
            }
            if (isDown && ctrl && alt && vk == 'G')
            {
                Dispatcher.BeginInvoke(() => TglCapture.IsChecked = !(TglCapture.IsChecked == true));
                return (IntPtr)1;
            }
            if (isDown && ctrl && alt && vk == 'S')
            {
                Dispatcher.BeginInvoke(() => BtnScreenshot_Click(this, new RoutedEventArgs()));
                return (IntPtr)1;
            }
            if (isDown && ctrl && alt && vk == 'I')
            {
                Dispatcher.BeginInvoke(() => SetShowStats(!_config.ShowTelemetryBadge));
                return (IntPtr)1;
            }
            if (isDown && ctrl && alt && vk == 'U')
            {
                Dispatcher.BeginInvoke(() => BtnUpdate_Click(this, new RoutedEventArgs()));
                return (IntPtr)1;
            }
            if (isDown && vk == 0x7A && !ctrl && !alt) // F11
            {
                Dispatcher.BeginInvoke(ToggleFullscreen);
                return (IntPtr)1;
            }

            if (_config.CaptureKeyboard && (isDown || isUp))
            {
                bool isWinKey = vk == MacKeyMapper.VK_LWIN || vk == MacKeyMapper.VK_RWIN;
                bool isAltTab = alt && vk == MacKeyMapper.VK_TAB;
                bool isAltEsc = alt && vk == MacKeyMapper.VK_ESCAPE;
                bool isCtrlEsc = ctrl && vk == MacKeyMapper.VK_ESCAPE;

                if (isWinKey || isAltTab || isAltEsc || isCtrlEsc)
                {
                    DispatchRemoteKey(vk, info.scanCode, isExtended, isDown);
                    return (IntPtr)1;
                }
            }
        }

        return Win32Native.CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Win32Native.WM_CLIPBOARDUPDATE:
                if (_config.SyncClipboard && !_suppressClipboardPush && IsAnyConnected)
                    PushWindowsClipboardToMac();
                break;

            case Win32Native.WM_MOUSEHWHEEL:
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                HandleHorizontalWheel(delta);
                handled = true;
                break;

            case Win32Native.WM_KEYDOWN:
            case Win32Native.WM_SYSKEYDOWN:
            case Win32Native.WM_KEYUP:
            case Win32Native.WM_SYSKEYUP:
                if (ShouldCaptureRemoteKeys)
                {
                    bool isDown = msg == Win32Native.WM_KEYDOWN || msg == Win32Native.WM_SYSKEYDOWN;
                    int vk = wParam.ToInt32();
                    long lp = lParam.ToInt64();
                    uint scanCode = (uint)((lp >> 16) & 0xFF);
                    bool isExtended = ((lp >> 24) & 1) != 0;

                    DispatchRemoteKey(vk, scanCode, isExtended, isDown);
                    handled = true;
                }
                break;
        }
        return IntPtr.Zero;
    }

    private void PushWindowsClipboardToMac()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text)) return;
            if (text.Replace("\r\n", "\n") == _lastClipboardFromMac.Replace("\r\n", "\n"))
                return;
            if (IsTurboActive) _turboClient.SendClipboard(text);
            else _vncClient.SendClientCutText(text);
        }
        catch { }
    }

    // ─── REMOTE CURSOR ─────────────────────────────────────────────────────────

    private void ApplyRemoteCursor(RemoteCursorData data)
    {
        ClearRemoteCursor();
        var cursor = Win32Native.CreateWpfCursor(data, out IntPtr hIcon);
        if (cursor != null)
        {
            _currentCursorIcon = hIcon;
            ViewportHost.Cursor = cursor;
        }
        else
        {
            ViewportHost.Cursor = Cursors.Arrow;
        }
    }

    private void ClearRemoteCursor()
    {
        ViewportHost.Cursor = Cursors.Arrow;
        if (_currentCursorIcon != IntPtr.Zero)
        {
            Win32Native.DestroyIcon(_currentCursorIcon);
            _currentCursorIcon = IntPtr.Zero;
        }
    }

    // ─── TOOLBAR & FULLSCREEN CONTROLS ─────────────────────────────────────────

    private void CmbTurboProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiInitializing) return;
        if (CmbTurboProfile.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag as string, out int idx) &&
            idx >= 0 && idx < TurboClient.Presets.Length)
        {
            _config.TurboProfileIndex = idx;
            SaveCurrentConfig();
            if (_turboClient.IsConnected)
                _turboClient.ReconfigureStream(TurboClient.Presets[idx]);
            ViewportHost.Focus();
        }
    }

    private void CmbScaling_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiInitializing) return;
        if (CmbScaling.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<DisplayScalingMode>(item.Tag as string, out var mode))
        {
            _config.ScalingMode = mode;
            ZoomControls.Visibility = mode == DisplayScalingMode.Native1To1 ? Visibility.Visible : Visibility.Collapsed;
            if (mode != DisplayScalingMode.Native1To1) _zoom = 1.0;
            SaveCurrentConfig();
            UpdateViewportLayout();
            if (_turboClient.IsConnected) _turboClient.RequestKeyframe();
            ViewportHost.Focus();
        }
    }

    private void CmbFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiInitializing) return;
        if (CmbFilter.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<FilterQualityMode>(item.Tag as string, out var mode))
        {
            _config.FilterQuality = mode;
            ApplyFilterMode(mode);
            SaveCurrentConfig();
            ViewportHost.Focus();
        }
    }

    private void ApplyFilterMode(FilterQualityMode mode)
    {
        var wpfMode = mode switch
        {
            FilterQualityMode.Linear => BitmapScalingMode.Linear,
            FilterQualityMode.Nearest => BitmapScalingMode.NearestNeighbor,
            _ => BitmapScalingMode.HighQuality
        };
        RenderOptions.SetBitmapScalingMode(RemoteImage, wpfMode);
    }

    private void CmbEncoding_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiInitializing) return;
        if (CmbEncoding.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<EncodingPreset>(item.Tag as string, out var preset))
        {
            _config.EncodingPreset = preset;
            _vncClient.SetEncodingPreset(preset);
            SaveCurrentConfig();
            ViewportHost.Focus();
        }
    }

    private void CmbModifier_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiInitializing) return;
        if (CmbModifier.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<MacModifierMode>(item.Tag as string, out var mode))
        {
            _config.ModifierMode = mode;
            _vncKeyMapper.ModifierMode = mode;
            _turboKeyMapper.ModifierMode = mode;
            SaveCurrentConfig();
            ViewportHost.Focus();
        }
    }

    private void TglCapture_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiInitializing) return;
        _config.CaptureKeyboard = TglCapture.IsChecked == true;
        SaveCurrentConfig();
        ViewportHost.Focus();
    }

    private void TglNaturalScroll_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiInitializing) return;
        _config.NaturalScroll = TglNaturalScroll.IsChecked == true;
        SaveCurrentConfig();
        ViewportHost.Focus();
    }

    private void TglInstantCursor_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiInitializing) return;
        _config.InstantLocalCursor = TglInstantCursor.IsChecked == true;
        if (_d3dHost != null) _d3dHost.ShowLocalCursor = _config.InstantLocalCursor;
        if (IsTurboActive && D3D11Container.Visibility != Visibility.Visible)
            ViewportHost.Cursor = _config.InstantLocalCursor ? Cursors.Arrow : Cursors.None;
        SaveCurrentConfig();
        ViewportHost.Focus();
    }

    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) { SetZoom(_zoom * 1.15); if (_turboClient.IsConnected) _turboClient.RequestKeyframe(); }
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) { SetZoom(_zoom / 1.15); if (_turboClient.IsConnected) _turboClient.RequestKeyframe(); }

    private void SetZoom(double newZoom)
    {
        _zoom = Math.Clamp(newZoom, 0.25, 4.0);
        UpdateViewportLayout();
    }

    private void BtnSnapWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen || ActiveFbWidth <= 0 || ActiveFbHeight <= 0) return;

        WindowState = WindowState.Normal;
        var dpi = VisualTreeHelper.GetDpi(this);
        var workArea = SystemParameters.WorkArea;

        double targetW = ActiveFbWidth / dpi.DpiScaleX;
        double targetH = ActiveFbHeight / dpi.DpiScaleY;

        double chromeW = ActualWidth - ViewportHost.ActualWidth;
        double chromeH = ActualHeight - ViewportHost.ActualHeight;

        double maxW = workArea.Width - 20 - chromeW;
        double maxH = workArea.Height - 20 - chromeH;

        double scale = Math.Min(1.0, Math.Min(maxW / targetW, maxH / targetH));
        Width = Math.Round(targetW * scale + chromeW);
        Height = Math.Round(targetH * scale + chromeH);
        Left = workArea.Left + (workArea.Width - Width) * 0.5;
        Top = workArea.Top + (workArea.Height - Height) * 0.5;
        ViewportHost.Focus();
    }

    private void BtnFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevWindowStyle = WindowStyle;
            _prevResizeMode = ResizeMode;

            TopToolbar.Visibility = Visibility.Collapsed;
            ToolbarRow.Height = new GridLength(0);
            FullscreenHotZone.Visibility = Visibility.Visible;

            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            _isFullscreen = false;
            FullscreenHotZone.Visibility = Visibility.Collapsed;
            FullscreenPillPopup.IsOpen = false;
            TopToolbar.Visibility = Visibility.Visible;
            ToolbarRow.Height = new GridLength(40);

            WindowStyle = _prevWindowStyle;
            ResizeMode = _prevResizeMode;
            WindowState = _prevWindowState;
        }
        UpdateViewportLayout();
        if (_turboClient.IsConnected) _turboClient.RequestKeyframe();
        ViewportHost.Focus();
    }

    private void ShowFullscreenPill()
    {
        FullscreenPillPopup.HorizontalOffset = Math.Max(0, (ViewportHost.ActualWidth - 620) * 0.5);
        FullscreenPillPopup.IsOpen = true;
    }

    private void FullscreenHotZone_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isFullscreen) ShowFullscreenPill();
    }

    private void FullscreenPill_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isFullscreen) FullscreenPillPopup.IsOpen = false;
    }

    private void FsFit_Click(object sender, RoutedEventArgs e) => SelectComboByTag(CmbScaling, nameof(DisplayScalingMode.Fit));
    private void FsNative_Click(object sender, RoutedEventArgs e) => SelectComboByTag(CmbScaling, nameof(DisplayScalingMode.Native1To1));

    // ─── MAC SPECIAL KEYS MENU ─────────────────────────────────────────────────

    private void BtnMacKeys_Click(object sender, RoutedEventArgs e)
    {
        if (MacKeysMenu != null)
        {
            MacKeysMenu.PlacementTarget = sender as UIElement;
            MacKeysMenu.IsOpen = true;
        }
    }

    private void MenuCmdSpace_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand, 49);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Meta_L, 0x0020);
    }

    private void MenuCmdTab_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand, 48);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Meta_L, MacKeyMapper.XK_Tab);
    }

    private void MenuCmdC_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand, 8);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Meta_L, 'c');
    }

    private void MenuCmdV_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand, 9);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Meta_L, 'v');
    }

    private void MenuCmdQ_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand, 12);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Meta_L, 'q');
    }

    private void MenuForceQuit_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModCommand | TurboMacKeyMapper.ModOption, 53);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Alt_L, MacKeyMapper.XK_Meta_L, MacKeyMapper.XK_Escape);
    }

    private void MenuLockMac_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboKeyMapper.SendMacChord(_turboClient, TurboMacKeyMapper.ModControl | TurboMacKeyMapper.ModCommand, 12);
        else _vncKeyMapper.SendChord(_vncClient, MacKeyMapper.XK_Control_L, MacKeyMapper.XK_Meta_L, 'q');
    }

    private void MenuSendClipboard_Click(object sender, RoutedEventArgs e) => PushWindowsClipboardToMac();

    private void MenuTypeClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string text = Clipboard.GetText();
            if (IsTurboActive) _turboClient.SendTypeText(text);
            else _vncKeyMapper.TypeText(_vncClient, text);
        }
        catch { }
    }

    private void MenuRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (IsTurboActive) _turboClient.RequestKeyframe();
        else _vncClient.RequestFullRefresh();
    }

    // ─── WINDOW LIFECYCLE ──────────────────────────────────────────────────────

    private void Window_Activated(object sender, EventArgs e) => _isWindowFocused = true;

    private void Window_Deactivated(object sender, EventArgs e)
    {
        _isWindowFocused = false;
        FullscreenPillPopup.IsOpen = false;
        ReleaseAllRemoteKeys();

        // Release any held mouse button on focus loss so drags never get stuck on Mac
        if (_mouseButtons != 0 && _vncClient.IsConnected && !IsTurboActive)
        {
            _mouseButtons = 0;
            _vncClient.SendPointerEvent(0, Math.Max(0, _lastSentFbX), Math.Max(0, _lastSentFbY));
        }
    }

    private void Window_StateChanged(object sender, EventArgs e) => UpdateViewportLayout();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isFullscreen)
        {
            _config.WindowMaximized = WindowState == WindowState.Maximized;
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
            {
                _config.WindowLeft = bounds.Left;
                _config.WindowTop = bounds.Top;
                _config.WindowWidth = bounds.Width;
                _config.WindowHeight = bounds.Height;
            }
            SaveCurrentConfig();
        }

        _manualDisconnect = true;
        _updateTimer?.Stop();
        _reconnectCts?.Cancel();
        CompositionTarget.Rendering -= OnCompositionRendering;
        UninstallKeyboardHook();

        if (_hwndSource != null)
        {
            Win32Native.RemoveClipboardFormatListener(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
        }

        ClearRemoteCursor();
        _turboClient.Dispose();
        _vncClient.Dispose();
        _d3dPresenter?.Dispose();
    }
}
