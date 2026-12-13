# ⚡ MacVNC

> 🇬🇧 **English** | 🇫🇷 **[Version française (README.fr.md)](./README.fr.md)**

**Ultra-low-latency native Windows 11 → macOS remote desktop client & server (60–120 FPS @ 4K, 0-frame decode lag, zero dependencies).**

Built from scratch with **zero NuGet packages, zero FFmpeg, zero Electron**:
- **Windows 11 Client**: Native C# / .NET 8 WPF + Direct3D 11 (`ID3D11VideoProcessorBlt`) + Media Foundation NVDEC hardware H.264 decoding + DXGI Flip-Model 240 Hz (`ALLOW_TEARING`) + full RFB 3.8 / Apple ARD VNC fallback.
- **macOS Server (`mac-agent/`)**: Native Swift + `ScreenCaptureKit` + hardware `VideoToolbox` H.264 + `CGEvent` input injection + `NSPasteboard` clipboard sync + `WakeHelper` auto-wake/lock detection.

---

## ✨ Key Features

### 1. ⚡ Turbo Mode — 60–120 FPS GPU Pipeline (TCP `5950`)
- **macOS Capture & Encode**: `ScreenCaptureKit` captures Retina/5K displays up to **120 FPS** and encodes in hardware via **Apple VideoToolbox H.264** (`AllowFrameReordering = false`, < 2 ms).
- **0-Frame Typing Latency (`H264SpsPatcher`)**: Apple VideoToolbox's High Profile SPS omits VUI `max_num_reorder_frames=0`, which normally causes NVIDIA NVDEC to buffer 8–16 frames. `H264SpsPatcher.cs` patches the H.264 SPS bitstream in-flight so NVDEC outputs every frame with **0-frame delay**.
- **Zero-Copy GPU Rendering**: Direct NVDEC decode in VRAM (`MfH264Decoder.cs`) → GPU BT.709 color conversion & scaling (`ID3D11VideoProcessorBlt`) → DXGI Flip-Model 240 Hz (`D3D11VideoPresenter.cs`) bypassing WPF's 60 Hz cap (**~0.3 ms/frame** on RTX 4090).
- **Instant VRAM Repaint**: Window resize, zoom, and 1:1 pan repaint the cached VRAM surface immediately at 240 Hz with zero network wait.
- **Self-Healing Stream Watchdog**: Automatically recovers if macOS stops `SCStream` during brief display power transitions.
- **Auto-Wake & Lock Screen Detection (`WakeHelper`, TCP `5951`)**: Wakes a sleeping Mac display (`caffeinate -u -d`) on connect, keeps it awake during the session, and offers a **1-click Unlock via VNC/ARD** button if macOS is on the Lock Screen.

### 2. 🖥 Native VNC / Apple ARD Fallback (TCP `5900`)
- Connects directly to macOS built-in Screen Sharing (`RFB 003.889`) — ideal for unlocking macOS after a reboot or sleep.
- Implements **Apple ARD Security Type 30** (Diffie-Hellman up to 4096-bit + MD5 + AES-128-ECB), VNC Auth Type 2 (DES), and Type 1.
- Full decoders: **ZRLE**, **CopyRect**, **Hextile**, **Zlib**, **Raw**, **Cursor (`-239`)**, **DesktopSize (`-223`)**, **ExtendedDesktopSize (`-308`)**, **Fence (`-312`)**.
- **1-Click Switch to Turbo 120 FPS** right in the toolbar once unlocked.

### 3. Display Scaling, International Keyboards & Productivity
- **PerMonitorV2 DPI Aware**: Native crispness across mismatched displays (e.g., Windows 11 4K @ 150% DPI ↔ macOS 5K / 2560×1440 @ 240 Hz).
- **View Modes**: `Fit (Aspect Ratio)`, `1:1 Native (Pan + Ctrl+Wheel Zoom)`, `Fill Screen`, `Fit Window`, **Native Fullscreen (`F11`)**.
- **Full `fr-CH` / `fr-FR` & International Keyboard Support**: Accents, dead keys (`^`, `¨`, `` ` ``), `AltGr` symbols (`@ # { } [ ] \ | €`), 3 modifier profiles (`Win → ⌘`, `Ctrl → ⌘`, `Alt → ⌘`), and low-level `WH_KEYBOARD_LL` hook (`Win`, `⌘+Space`, `Alt+Tab`).
- **Productivity Tools**: Auto-connect, remembered window geometry, Windows **DPAPI-encrypted** credentials, bidirectional clipboard sync, direct typing helper for password prompts, **PNG screenshot to clipboard + file (`Ctrl+Alt+S`)**, toggleable telemetry badge (`Ctrl+Alt+I`), and **1-click in-app auto-updater (`Ctrl+Alt+U`)** with SHA-256 verification.

---

## ⌨️ Keyboard Shortcuts (Windows 11)

| Shortcut | Action |
| --- | --- |
| `F11` or `Ctrl+Alt+F` | Toggle native fullscreen |
| `Ctrl+Alt+G` | Toggle low-level keyboard capture (`Win`, `Alt+Tab`) |
| `Ctrl+Alt+I` | Show / hide FPS & latency telemetry badge |
| `Ctrl+Alt+S` | Capture Mac screen → Clipboard + `Pictures\MacVNC\*.png` |
| `Ctrl+Alt+U` | Check / install 1-click app update from GitHub |
| `Ctrl + Mouse Wheel` *(1:1 mode)* | Zoom 25% → 400% |
| `Middle-Click Drag` *(1:1 mode)* | Pan viewport |

---

## 📁 Project Structure

```text
MacVNC/
├── MacVNC.sln                          # .NET 8 solution (Client + Tests)
├── MacVNC.csproj                       # WPF + Direct3D 11 app (zero NuGet)
├── MainWindow.xaml / .cs               # Dark Win11 UI & dual-mode controller
├── ViewportMapper.cs                   # DPI / aspect ratio / mouse coordinate math
├── Assets/MacVNC.ico                   # Multi-resolution app icon (16..256 px)
├── Rfb/                                # RFB 3.8 + Apple ARD Type 30 + VNC decoders
├── Turbo/                              # 60–120 FPS GPU engine (NVDEC + D3D11 + SPS patcher)
├── Platform/                           # Win32 hooks, fr-CH key mapper, DPAPI, config store
├── mac-agent/
│   ├── MacVNCServer.swift              # Native macOS ScreenCaptureKit + VideoToolbox server
│   ├── WakeHelper.swift                # Auto-wake & lock-state daemon (port 5951)
│   ├── build.sh                        # Compiles MacVNCServer.app bundle
│   ├── install-launchagents.sh         # Builds & installs macOS LaunchAgents
│   ├── uninstall-launchagents.sh       # Stops & removes macOS LaunchAgents
│   └── README.md                       # macOS server guide
├── tests/MacVNC.Tests/                 # Automated test suite (8/8 tests)
└── scripts/
    ├── publish.ps1                     # Test + publish single-file MacVNC.exe
    └── package-release.ps1             # Full release packager (Win11 + macOS + SHA256SUMS)
```

---

## 🚀 Installation & Usage

### Requirements
- **Windows 11** (x64) with **.NET 8 Desktop Runtime** (or build with `-SelfContained`) and a hardware H.264 GPU (NVIDIA / AMD / Intel).
- **macOS 13+** (Apple Silicon recommended) with Xcode Command Line Tools (`xcode-select --install`) to compile from source.
- Both machines on the same LAN (TCP ports `5950`, `5951`, and optionally `5900` for macOS Screen Sharing).

### 1. macOS Server Setup

```bash
cd mac-agent
chmod +x build.sh install-launchagents.sh uninstall-launchagents.sh
./install-launchagents.sh
```

Then grant macOS permissions to `~/MacVNCServer/MacVNCServer.app` in **System Settings → Privacy & Security**:
1. **Screen & System Audio Recording**
2. **Accessibility**

> **Tip**: Restarting the server without rebuilding preserves TCC permissions:
> ```bash
> launchctl kickstart -k "gui/$(id -u)/local.macvnc.server"
> ```

### 2. Windows 11 Client Build & Release Packaging

```powershell
# Run all 8 automated tests
dotnet run --project tests\MacVNC.Tests\MacVNC.Tests.csproj -c Release

# Build, test, and publish single-file dist\MacVNC.exe
.\scripts\publish.ps1

# Package full release archives (Win11 .zip + macOS .zip/.tar.gz + SHA256SUMS.txt)
.\scripts\package-release.ps1
```

---

## 🔧 Troubleshooting

| Symptom | Cause & Fix |
| --- | --- |
| `Error starting capture (code 2)` | Screen Recording permission not granted for `~/MacVNCServer/MacVNCServer.app`. Enable it in **Privacy & Security** and restart the LaunchAgent. |
| `Error starting capture (code 3)` | macOS ScreenCaptureKit session stale after long display sleep. Restart with `launchctl kickstart -k "gui/$(id -u)/local.macvnc.server"`. |
| Mac is on Lock Screen | macOS blocks `ScreenCaptureKit` on the Lock Screen. Click **Unlock via VNC / ARD**, unlock your Mac, then click **Switch to Turbo 120 FPS**. |
| Mouse / keyboard not controlling Mac | Grant **Accessibility** permission to `~/MacVNCServer/MacVNCServer.app`. |

---

## 🐛 Report a Bug / Feedback

Found a bug or have a feature request? Open an issue on GitHub:
- **[Report a Bug / Request a Feature](https://github.com/CUTFORGE-VIDEO/MacVNC/issues/new/choose)**
- When reporting a bug, include your **MacVNC version**, **Windows GPU / macOS version**, and (if relevant) the last lines of `/tmp/macvnc-server.log` on your Mac.

---

## 📜 Changelog

See [CHANGELOG.md](./CHANGELOG.md) for full version history.
