using System;
using System.IO;
using System.Text.Json;
using MacVNC.Rfb;

namespace MacVNC.Platform;

public enum ConnectionProtocol
{
    TurboH264,   // Native MacVNCServer (ScreenCaptureKit + VideoToolbox 60-120 FPS, port 5950)
    ClassicVnc   // Built-in macOS Screen Sharing ARD (RFB 3.8, port 5900)
}

public enum DisplayScalingMode
{
    Fit,        // Preserve aspect ratio inside window (default, crisp letterbox/pillarbox)
    Native1To1, // 1 Mac pixel = 1 physical Win11 pixel (pan & zoom)
    Fill        // Fill viewport completely
}

public enum FilterQualityMode
{
    HighQuality, // Fant (super crisp text downscaling from Retina Mac)
    Linear,      // Smooth bilinear
    Nearest      // Pixel-sharp nearest neighbor
}

public sealed class AppConfig
{
    public ConnectionProtocol Protocol { get; set; } = ConnectionProtocol.TurboH264;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 5900;
    public int TurboPort { get; set; } = 5950;
    public int TurboProfileIndex { get; set; } = 0; // 2.5K · 120 FPS default
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public string ProtectedTurboPassword { get; set; } = "";
    public bool RememberCredentials { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool AutoConnectOnLaunch { get; set; } = false;
    public bool AdaptiveBitrate { get; set; } = false;
    public bool NaturalScroll { get; set; } = false;
    public bool CaptureKeyboard { get; set; } = true;
    public bool SyncClipboard { get; set; } = true;
    public bool ShowRemoteCursor { get; set; } = true;
    public bool InstantLocalCursor { get; set; } = false;
    public bool ShowTelemetryBadge { get; set; } = false;
    public DisplayScalingMode ScalingMode { get; set; } = DisplayScalingMode.Fit;
    public FilterQualityMode FilterQuality { get; set; } = FilterQualityMode.HighQuality;
    public EncodingPreset EncodingPreset { get; set; } = EncodingPreset.AutoZrle;
    public MacModifierMode ModifierMode { get; set; } = MacModifierMode.WinAsCommand;
    public double WindowWidth { get; set; } = 1420;
    public double WindowHeight { get; set; } = 860;
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public bool WindowMaximized { get; set; } = false;
}

public static class ConfigStore
{
    private static readonly string ConfigDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacVNC");

    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null) return cfg;
            }
        }
        catch { }

        return new AppConfig();
    }

    public static void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch { }
    }
}
