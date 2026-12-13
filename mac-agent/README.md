# MacVNCServer (macOS)

Serveur natif **Swift + ScreenCaptureKit + VideoToolbox H.264** pour le streaming 60–120 FPS vers le client Windows 11 **MacVNC**.

## Installation rapide (1 commande)

```bash
chmod +x build.sh install-launchagents.sh uninstall-launchagents.sh
./install-launchagents.sh
```

Ce script :
1. Copie les sources dans `~/MacVNCServer`
2. Compile `MacVNCServer.app` (ScreenCaptureKit + VideoToolbox) et `macvnc-wake`
3. Installe et démarre les deux LaunchAgents :
   - `local.macvnc.server` (port TCP `5950`, 120 FPS)
   - `local.macvnc.wake` (port TCP `5951`, réveil écran + détection verrouillage)

## Autorisations macOS requises (TCC)

Après une première installation (ou une recompilation de `MacVNCServer.app`), autoriser `~/MacVNCServer/MacVNCServer.app` dans :
**Réglages Système → Confidentialité et sécurité** :
1. **Enregistrement de l'écran et audio système**
2. **Accessibilité**

## Vérification & Logs

```bash
launchctl list | grep macvnc
tail -f /tmp/macvnc-server.log
```

## Redémarrer le serveur sans casser les permissions TCC

```bash
launchctl kickstart -k "gui/$(id -u)/local.macvnc.server"
```

## Désinstallation

```bash
./uninstall-launchagents.sh
```
