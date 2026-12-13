# ⚡ MacVNC

> 🇫🇷 **Français** | 🇬🇧 **[English version (README.md)](./README.md)**

**Client et serveur de bureau à distance natif Windows 11 → macOS ultra-rapide (60–120 FPS en 4K, latence de décodage 0 frame, zéro dépendance).**

Développé de zéro sans **aucun package NuGet, sans FFmpeg et sans Electron** :
- **Client Windows 11** : C# / .NET 8 WPF + Direct3D 11 (`ID3D11VideoProcessorBlt`) + décodage matériel H.264 Media Foundation NVDEC + présentation DXGI Flip-Model 240 Hz (`ALLOW_TEARING`) + moteur VNC / Apple ARD complet.
- **Serveur macOS (`mac-agent/`)** : Swift natif + `ScreenCaptureKit` + encodage matériel `VideoToolbox` H.264 + injection clavier/souris `CGEvent` + synchronisation presse-papiers `NSPasteboard` + daemon `WakeHelper` (réveil écran et détection verrouillage).

---

## ✨ Fonctionnalités principales

### 1. ⚡ Mode Turbo — Pipeline GPU 60–120 FPS (port TCP `5950`)
- **Capture & encodage macOS** : `ScreenCaptureKit` capture les écrans Retina/5K jusqu'à **120 FPS** et encode en matériel via **Apple VideoToolbox H.264** sans B-frames (< 2 ms).
- **Latence clavier 0 frame (`H264SpsPatcher`)** : le SPS High Profile d'Apple VideoToolbox omet le champ VUI `max_num_reorder_frames=0`, ce qui oblige normalement NVIDIA NVDEC à mettre 8 à 16 frames en tampon. `H264SpsPatcher.cs` patche le SPS à la volée pour un affichage immédiat (**0 frame de retard**).
- **Rendu GPU zéro copie** : décodage NVDEC direct en VRAM (`MfH264Decoder.cs`) → conversion BT.709 & mise à l'échelle GPU (`ID3D11VideoProcessorBlt`) → présentation DXGI Flip-Model 240 Hz (`D3D11VideoPresenter.cs`) sans plafond WPF 60 Hz (**~0,3 ms/frame** sur RTX 4090).
- **Redessin VRAM instantané** : le redimensionnement de fenêtre, le zoom et le déplacement (pan) en mode 1:1 redessinent immédiatement la texture VRAM à 240 Hz sans attente réseau.
- **Watchdog auto-cicatrisant** : relance automatiquement le flux si macOS interrompt `SCStream` lors d'une mise en veille écran.
- **Réveil auto & détection écran verrouillé (`WakeHelper`, port TCP `5951`)** : réveille automatiquement l'écran du Mac (`caffeinate -u -d`), le maintient éveillé pendant la session, et propose un bouton **1 clic « 🔓 Déverrouiller via VNC / ARD »** si macOS est verrouillé.

### 2. 🖥 Mode VNC / ARD natif (port TCP `5900`)
- Compatible directement avec le Partage d'écran intégré de macOS (`RFB 003.889`) — idéal pour déverrouiller le Mac après un redémarrage ou une veille prolongée.
- Authentification **Apple ARD Security Type 30** (Diffie-Hellman jusqu'à 4096 bits + MD5 + AES-128-ECB), VNC Auth Type 2 (DES) et Type 1.
- Décodeurs complets : **ZRLE**, **CopyRect**, **Hextile**, **Zlib**, **Raw**, **Cursor (`-239`)**, **DesktopSize (`-223`)**, **ExtendedDesktopSize (`-308`)**, **Fence (`-312`)**.
- Bouton **⚡ Passer en Turbo 120 FPS** en 1 clic dès que le Mac est déverrouillé.

### 3. Résolutions, Clavier `fr-CH` / `fr-FR` & Productivité
- **PerMonitorV2 DPI Aware** : netteté native entre écrans hétérogènes (ex. Windows 11 4K @ 150 % DPI ↔ macOS 5K / 2560×1440 @ 240 Hz).
- **Modes d'affichage** : `Ajuster (Ratio)`, `1:1 Natif (Pan + Ctrl+Molette)`, `Remplir écran`, `⊞ Adapter fenêtre`, **Plein écran natif (`F11`)**.
- **Clavier `fr-CH` / `fr-FR` complet** : accents, touches mortes (`^`, `¨`, `` ` ``), symboles `AltGr` (`@ # { } [ ] \ | €`), 3 profils modificateurs (`Win → ⌘`, `Ctrl → ⌘`, `Alt → ⌘`) et hook bas niveau `WH_KEYBOARD_LL` (`Win`, `⌘+Espace`, `Alt+Tab`).
- **Outils intégrés** : connexion automatique, mémorisation de la fenêtre, identifiants chiffrés via **Windows DPAPI**, presse-papiers bidirectionnel, frappe directe pour champs mot de passe, **capture d'écran PNG + presse-papiers (`Ctrl+Alt+S`)**, bandeau télémétrie masquable (`Ctrl+Alt+I`) et **mise à jour 1-clic intégrée (`Ctrl+Alt+U`)** avec vérification SHA-256.

---

## ⌨️ Raccourcis clavier (Windows 11)

| Raccourci | Action |
| --- | --- |
| `F11` ou `Ctrl+Alt+F` | Basculer plein écran natif |
| `Ctrl+Alt+G` | Activer / désactiver la capture clavier (`Win`, `Alt+Tab`) |
| `Ctrl+Alt+I` | Afficher / masquer le bandeau FPS & latence |
| `Ctrl+Alt+S` | Capture d'écran du Mac → Presse-papiers + `Images\MacVNC\*.png` |
| `Ctrl+Alt+U` | Vérifier / installer une mise à jour en 1 clic depuis GitHub |
| `Ctrl + Molette` *(mode 1:1)* | Zoom 25 % → 400 % |
| `Clic molette glissé` *(mode 1:1)* | Déplacer la vue (pan) |

---

## 📁 Structure du projet

```text
MacVNC/
├── MacVNC.sln                          # Solution .NET 8 (Client + Tests)
├── MacVNC.csproj                       # Application WPF + Direct3D 11 (zéro NuGet)
├── MainWindow.xaml / .cs               # Interface Win11 dark & gestion dual-mode
├── ViewportMapper.cs                   # Calculs DPI / ratios / coordonnées souris
├── Assets/MacVNC.ico                   # Icône multi-résolution (16..256 px)
├── Rfb/                                # Moteur RFB 3.8 + Apple ARD Type 30 + décodeurs
├── Turbo/                              # Moteur 60–120 FPS (NVDEC + D3D11 + SPS patcher)
├── Platform/                           # Hooks Win32, clavier fr-CH, DPAPI, config JSON
├── mac-agent/
│   ├── MacVNCServer.swift              # Serveur Swift natif ScreenCaptureKit + VideoToolbox
│   ├── WakeHelper.swift                # Daemon réveil écran & verrouillage (port 5951)
│   ├── build.sh                        # Compilation du bundle MacVNCServer.app
│   ├── install-launchagents.sh         # Compilation + installation des LaunchAgents
│   ├── uninstall-launchagents.sh       # Arrêt + suppression des LaunchAgents
│   └── README.md                       # Guide serveur macOS
├── tests/MacVNC.Tests/                 # Suite de tests automatisés (8/8 tests)
└── scripts/
    ├── publish.ps1                     # Tests + publication EXE unique
    └── package-release.ps1             # Packaging release complet (Win11 + macOS + SHA256SUMS)
```

---

## 🚀 Installation & Utilisation

### Prérequis
- **Windows 11** (x64) avec **.NET 8 Desktop Runtime** (ou compilation avec `-SelfContained`) et un GPU gérant le décodage matériel H.264 (NVIDIA / AMD / Intel).
- **macOS 13+** (Apple Silicon recommandé) avec Xcode Command Line Tools (`xcode-select --install`) pour compiler depuis les sources.
- Les deux machines sur le même réseau local (ports TCP `5950`, `5951`, et `5900` pour le Partage d'écran macOS).

### 1. Installation côté macOS

```bash
cd mac-agent
chmod +x build.sh install-launchagents.sh uninstall-launchagents.sh
./install-launchagents.sh
```

Puis autoriser `~/MacVNCServer/MacVNCServer.app` dans **Réglages Système → Confidentialité et sécurité** :
1. **Enregistrement de l'écran et audio système**
2. **Accessibilité**

> **Astuce** : redémarrer le serveur sans recompiler conserve les permissions TCC :
> ```bash
> launchctl kickstart -k "gui/$(id -u)/local.macvnc.server"
> ```

### 2. Build & Packaging côté Windows 11

```powershell
# Lancer les 8 tests automatisés
dotnet run --project tests\MacVNC.Tests\MacVNC.Tests.csproj -c Release

# Builder, tester et publier dist\MacVNC.exe (+ copie Bureau)
.\scripts\publish.ps1

# Générer toutes les archives de release (Win11 .zip + macOS .zip/.tar.gz + SHA256SUMS.txt)
.\scripts\package-release.ps1
```

---

## 🔧 Dépannage

| Symptôme | Cause & solution |
| --- | --- |
| `Erreur démarrage capture (code 2)` | Autorisation *Enregistrement de l'écran* manquante pour `~/MacVNCServer/MacVNCServer.app`. L'activer dans **Confidentialité et sécurité** puis relancer le LaunchAgent. |
| `Erreur démarrage capture (code 3)` | Session `ScreenCaptureKit` figée après une mise en veille écran. Relancer : `launchctl kickstart -k "gui/$(id -u)/local.macvnc.server"`. |
| Mac sur l'écran de verrouillage | macOS bloque `ScreenCaptureKit` sur l'écran verrouillé. Cliquer sur **Déverrouiller via VNC / ARD**, déverrouiller le Mac, puis cliquer sur **Passer en Turbo 120 FPS**. |
| Clavier / souris inactifs | Autoriser `~/MacVNCServer/MacVNCServer.app` dans **Accessibilité**. |

---

## 🐛 Signaler un bug / Suggestions

Un bug rencontré ou une idée d'amélioration ? Ouvre une issue sur GitHub :
- **[Signaler un bug ou proposer une fonctionnalité](https://github.com/CUTFORGE-VIDEO/MacVNC/issues/new/choose)**
- Pour un bug, pense à indiquer la **version de MacVNC**, ta configuration (**Windows / GPU et macOS**) et, si utile, les dernières lignes de `/tmp/macvnc-server.log` sur le Mac.

---

## 📜 Historique des versions

Voir [CHANGELOG.md](./CHANGELOG.md).
