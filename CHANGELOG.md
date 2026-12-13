# Changelog

## [v2.2.0] - 2026-12-13
### Mise à jour 1-clic intégrée & Open-Source
- **Bouton de mise à jour 1-clic (`Platform/AppUpdater.cs`)** : vérification automatique au lancement et toutes les 6 h sur [`latest.json`](latest.json), pastille interactive sur l'écran de connexion + bouton discret dans la barre du haut uniquement lorsqu'une mise à jour est disponible (`Ctrl+Alt+U` ou menu `⌘ Touches ▾`).
- **Sécurité stricte** : liste blanche d'hôtes HTTPS GitHub (`CUTFORGE-VIDEO/MacVNC`), vérification cryptographique **SHA-256** avant extraction, protection anti Zip-Slip, sauvegarde `.bak` avec rollback automatique et redémarrage transparent de `MacVNC.exe`.
- **Lien direct « 🐛 Signaler un bug (GitHub) »** dans le menu `⌘ Touches ▾` + formulaires GitHub Issue Templates (FR/EN) et licence **MIT**.
- **CI / Release GitHub Actions** : compilation & tests Windows automatisés + publication de release multi-plateforme (Windows 11 + macOS Apple Silicon) et mise à jour automatique de `latest.json`.

## [v2.1.0] - 2026-12-13
### Correction majeure de latence clavier (0-frame NVDEC!)
- **Suppression du décalage de frappe (1–3 s → ~15 ms)** : [H264SpsPatcher.cs](Turbo/H264SpsPatcher.cs) injecte à la volée `bitstream_restriction_flag=1` + **`max_num_reorder_frames=0`** dans les SPS H.264 High Profile d'Apple VideoToolbox (qui omettent ce champ par défaut, poussant Windows Media Foundation NVDEC à mettre en file d'attente 8 à 16 frames avant affichage).
- Chaque caractère tapé sur écran fixe est désormais décodé et affiché **dès la première frame (`0,3–1,8 ms`)** avec zéro frame en mémoire tampon, sans rien toucher au serveur macOS.

## [v2.0.3] - 2026-12-10
### Fiabilité & Auto-réparation
- **Watchdog anti-gel `SCStream`** ([TurboClient.cs](Turbo/TurboClient.cs)) : si macOS coupe `ScreenCaptureKit` en cours de session (ex. micro-veille écran), dès le premier mouvement souris/clavier sans frame depuis > 2,5 s, le client réveille automatiquement le Mac (`5951`), relance `SCStream` à chaud (et reconnecte proprement si besoin).
- **Bouton `↻`** en mode Turbo : relance directement `ReconfigureStream` (répare un flux figé en 1 clic).
- **Serveur macOS (`MacVNCServer.swift`)** : fermeture propre de session sur `SCStream.didStopWithError` pour reconnexion immédiate.

## [v2.0.2] - 2026-12-10
### Améliorations UI
- **Bandeau de stats (FPS/ping) masqué par défaut** pour garder la barre du haut parfaitement fixe et centrée (plus aucun décalage des boutons au milieu).
- Toujours activable/désactivable à la demande via **⌘ Touches ▾ → Afficher les stats FPS/ping** ou le raccourci **`Ctrl+Alt+I`**, désormais avec **largeur fixe** pour ne jamais faire bouger les icônes.

## [v2.0.1] - 2026-12-10
### Corrections
- **Correction des chutes à 2 FPS / bandeau orange en 4K 120 FPS** : le seuil RTT du débit adaptatif (`16 ms`) se déclenchait à tort sur le délai normal d'une keyframe 4K dans la file TCP et redémarrait `ScreenCaptureKit` en boucle (`70M → 35M → 17M → 70M`).
- Le débit adaptatif est désormais désactivé par défaut (flux 4K 120 FPS 100 % stable sans redémarrage), avec un vrai seuil de saturation réseau (`> 65 ms` soutenus pour l'alerte visuelle, `> 120 ms` + cooldown 20 s si l'option est activée).

## [v2.0.0] - 2026-12-10
### Ajouts
- Moteur **⚡ Turbo 60–120 FPS Zero-Copy GPU** : ScreenCaptureKit + VideoToolbox H.264 côté macOS (`MacVNCServer.swift`) → décodage matériel **NVDEC** en VRAM + `ID3D11VideoProcessorBlt` + SwapChain Flip-Model 240 Hz (`DXGI_PRESENT_ALLOW_TEARING`) côté Windows 11 (~0,3 ms/frame sur RTX 4090).
- **Cache VRAM 240 Hz** : redessin instantané lors du redimensionnement, zoom ou pan même sur écran Mac fixe.
- **Débit adaptatif anti-congestion** + alerte visuelle réseau en temps réel.
- **Réveil auto de l'écran Mac** (`WakeHelper.swift`, port `5951`), détection de l'écran verrouillé macOS et bouton **1 clic « 🔓 Déverrouiller via VNC / ARD »** + **« ⚡ Passer en Turbo 120 FPS »**.
- **Capture d'écran instantanée** (`📸` / `Ctrl+Alt+S`) vers presse-papiers + PNG.
- Option **Connexion auto au lancement**, mémorisation taille/position de fenêtre, bouton **`⌖ Curseur 0ms`** et profil **`⚡ 4K · 120 FPS`**.
- Icône dédiée multi-résolution (`16..256px`), solution `.sln`, suite de tests automatisés (`tests/MacVNC.Tests`) et script `scripts/publish.ps1`.

### Corrections
- Classe Win32 dédiée `MacVNC_D3D11Viewport_Class` (`HTCLIENT` + `SetCapture`) corrigeant la réception souris/curseur sur la surface Direct3D11.
- Alignement souris 0 px directement sur le rectangle GPU rendu (`MapPhysicalToNormalized`).
- Debounce anti-tempête de keyframes sur `MacVNCServer.swift` et nettoyage complet des warnings Swift 6.

## [v1.0.0] - 2026-12-05
- Client VNC / RFB 3.8 natif Windows 11 avec authentification **Apple ARD Security Type 30** (DH 4096 bits + MD5 + AES-128-ECB), décodeurs ZRLE/CopyRect/Hextile/Zlib/Raw, gestion DPI PerMonitorV2, clavier `fr-CH`/`fr-FR` (`AltGr`, touches mortes, hook `Win → ⌘`) et stockage DPAPI.
