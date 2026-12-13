using System;
using System.Collections.Generic;
using System.Text;
using MacVNC.Rfb;

namespace MacVNC.Platform;

public enum MacModifierMode
{
    WinAsCommand,   // Win -> Cmd (⌘), Alt -> Option (⌥), Ctrl -> Ctrl (⌃)
    CtrlAsCommand,  // Ctrl -> Cmd (⌘), Alt -> Option (⌥), Win -> Ctrl (⌃)
    AltAsCommand    // Left Alt -> Cmd (⌘), Win -> Option (⌥), Ctrl -> Ctrl (⌃)
}

/// <summary>
/// Translates Windows 11 keyboard events (including Swiss French fr-CH / French fr-FR AZERTY,
/// AltGr, dead keys, and Windows->macOS modifier remapping) into accurate X11 KeySyms
/// for macOS Screen Sharing (screensharingd).
/// </summary>
public sealed class MacKeyMapper
{
    // X11 KeySyms recognized by macOS Screen Sharing
    public const uint XK_BackSpace = 0xFF08;
    public const uint XK_Tab = 0xFF09;
    public const uint XK_Return = 0xFF0D;
    public const uint XK_Escape = 0xFF1B;
    public const uint XK_Home = 0xFF50;
    public const uint XK_Left = 0xFF51;
    public const uint XK_Up = 0xFF52;
    public const uint XK_Right = 0xFF53;
    public const uint XK_Down = 0xFF54;
    public const uint XK_Page_Up = 0xFF55;
    public const uint XK_Page_Down = 0xFF56;
    public const uint XK_End = 0xFF57;
    public const uint XK_Insert = 0xFF63;
    public const uint XK_Menu = 0xFF67;
    public const uint XK_Delete = 0xFFFF;

    public const uint XK_Shift_L = 0xFFE1;
    public const uint XK_Shift_R = 0xFFE2;
    public const uint XK_Control_L = 0xFFE3;
    public const uint XK_Control_R = 0xFFE4;
    public const uint XK_Caps_Lock = 0xFFE5;
    public const uint XK_Meta_L = 0xFFE7;     // macOS Command (⌘) Left
    public const uint XK_Meta_R = 0xFFE8;     // macOS Command (⌘) Right
    public const uint XK_Alt_L = 0xFFE9;      // macOS Option (⌥) Left
    public const uint XK_Alt_R = 0xFFEA;      // macOS Option (⌥) Right
    public const uint XK_Super_L = 0xFFEB;
    public const uint XK_Super_R = 0xFFEC;

    public const uint XK_KP_Enter = 0xFF8D;
    public const uint XK_KP_Multiply = 0xFFAA;
    public const uint XK_KP_Add = 0xFFAB;
    public const uint XK_KP_Subtract = 0xFFAD;
    public const uint XK_KP_Decimal = 0xFFAE;
    public const uint XK_KP_Divide = 0xFFAF;
    public const uint XK_KP_0 = 0xFFB0;

    public const uint XK_F1 = 0xFFBE;

    // Windows Virtual Keys
    public const int VK_BACK = 0x08;
    public const int VK_TAB = 0x09;
    public const int VK_RETURN = 0x0D;
    public const int VK_SHIFT = 0x10;
    public const int VK_CONTROL = 0x11;
    public const int VK_MENU = 0x12;
    public const int VK_PAUSE = 0x13;
    public const int VK_CAPITAL = 0x14;
    public const int VK_ESCAPE = 0x1B;
    public const int VK_SPACE = 0x20;
    public const int VK_PRIOR = 0x21;
    public const int VK_NEXT = 0x22;
    public const int VK_END = 0x23;
    public const int VK_HOME = 0x24;
    public const int VK_LEFT = 0x25;
    public const int VK_UP = 0x26;
    public const int VK_RIGHT = 0x27;
    public const int VK_DOWN = 0x28;
    public const int VK_INSERT = 0x2D;
    public const int VK_DELETE = 0x2E;
    public const int VK_LWIN = 0x5B;
    public const int VK_RWIN = 0x5C;
    public const int VK_APPS = 0x5D;
    public const int VK_NUMPAD0 = 0x60;
    public const int VK_NUMPAD9 = 0x69;
    public const int VK_MULTIPLY = 0x6A;
    public const int VK_ADD = 0x6B;
    public const int VK_SUBTRACT = 0x6D;
    public const int VK_DECIMAL = 0x6E;
    public const int VK_DIVIDE = 0x6F;
    public const int VK_F1 = 0x70;
    public const int VK_F20 = 0x83;
    public const int VK_LSHIFT = 0xA0;
    public const int VK_RSHIFT = 0xA1;
    public const int VK_LCONTROL = 0xA2;
    public const int VK_RCONTROL = 0xA3;
    public const int VK_LMENU = 0xA4;
    public const int VK_RMENU = 0xA5;

    private readonly Dictionary<int, uint> _pressedByVk = new();
    private readonly HashSet<uint> _heldModifiers = new();
    private bool _altGrActive;
    private int _deadCharPending;

    public MacModifierMode ModifierMode { get; set; } = MacModifierMode.WinAsCommand;

    public void HandleKey(RfbClient client, int vk, uint scanCode, bool isExtended, bool isDown)
    {
        if (!client.IsConnected) return;

        // Normalize generic VK_SHIFT / VK_CONTROL / VK_MENU into left/right variants
        vk = NormalizeLeftRight(vk, scanCode, isExtended);

        // Detect AltGr (Right Alt on European keyboards sends fake LControl + RMenu)
        bool rAltDown = (Win32Native.GetKeyState(VK_RMENU) & 0x8000) != 0 || (vk == VK_RMENU && isDown);
        bool lCtrlDown = (Win32Native.GetKeyState(VK_LCONTROL) & 0x8000) != 0;

        if (vk == VK_RMENU)
        {
            _altGrActive = isDown && lCtrlDown;
            if (isDown && lCtrlDown)
            {
                // Release synthetic Control/Command modifier triggered by AltGr's fake LControl
                ReleaseModifierIfHeld(client, MapModifierKey(VK_LCONTROL));
                return;
            }
            if (!isDown && _altGrActive)
            {
                _altGrActive = false;
                return;
            }
        }

        // If AltGr is active and LControl releases, swallow synthetic LControl release
        if (vk == VK_LCONTROL && !isDown && _altGrActive)
        {
            _altGrActive = false;
            return;
        }

        // Handle pure modifier keys
        uint modSym = MapModifierKey(vk);
        if (modSym != 0)
        {
            // When RAlt is currently acting as AltGr, don't emit Option_R
            if (vk == VK_RMENU && _altGrActive) return;

            if (isDown)
            {
                if (_heldModifiers.Add(modSym))
                {
                    _pressedByVk[vk] = modSym;
                    client.SendKeyEvent(modSym, true);
                }
            }
            else
            {
                _pressedByVk.Remove(vk);
                if (_heldModifiers.Remove(modSym))
                    client.SendKeyEvent(modSym, false);
            }
            return;
        }

        if (!isDown)
        {
            if (_pressedByVk.Remove(vk, out uint prevSym))
            {
                client.SendKeyEvent(prevSym, false);
            }
            return;
        }

        // Non-modifier KeyDown:
        // 1. Check special non-printable keys first
        uint special = MapSpecialKey(vk, isExtended);
        if (special != 0)
        {
            _deadCharPending = 0;
            _pressedByVk[vk] = special;
            client.SendKeyEvent(special, true);
            return;
        }

        // 2. Check if a command/control shortcut is active (not AltGr!)
        bool isAltGrCombo = rAltDown && lCtrlDown;
        bool ctrlHeld = !isAltGrCombo && ((Win32Native.GetKeyState(VK_LCONTROL) & 0x8000) != 0 ||
                                          (Win32Native.GetKeyState(VK_RCONTROL) & 0x8000) != 0);
        bool winHeld = (Win32Native.GetKeyState(VK_LWIN) & 0x8000) != 0 ||
                       (Win32Native.GetKeyState(VK_RWIN) & 0x8000) != 0 ||
                       _heldModifiers.Contains(XK_Meta_L) ||
                       _heldModifiers.Contains(XK_Meta_R);
        bool lAltHeld = !isAltGrCombo && (Win32Native.GetKeyState(VK_LMENU) & 0x8000) != 0;

        bool isShortcut = ctrlHeld || winHeld || lAltHeld;

        if (isShortcut)
        {
            // Resolve base character ignoring Ctrl/Win/Alt so Cmd+C / Cmd+Z / Cmd+A work on fr-CH/AZERTY/QWERTY
            uint baseSym = ResolveBaseKeySym(vk, scanCode);
            if (baseSym != 0)
            {
                _pressedByVk[vk] = baseSym;
                client.SendKeyEvent(baseSym, true);
            }
            return;
        }

        // 3. Printable character translation using active Windows keyboard layout (handles fr-CH, fr-FR, dead keys, AltGr)
        byte[] keyState = new byte[256];
        Win32Native.GetKeyboardState(keyState);
        if (isAltGrCombo)
        {
            keyState[VK_CONTROL] = 0x80;
            keyState[VK_LCONTROL] = 0x80;
            keyState[VK_MENU] = 0x80;
            keyState[VK_RMENU] = 0x80;
        }

        var sb = new StringBuilder(8);
        IntPtr hkl = Win32Native.GetKeyboardLayout(0);
        int res = Win32Native.ToUnicodeEx((uint)vk, scanCode, keyState, sb, sb.Capacity, 0, hkl);

        if (res < 0)
        {
            // Dead key (e.g. ^ or ¨ on fr-CH) — wait for next character to compose ê / ü
            _deadCharPending = vk;
            return;
        }

        _deadCharPending = 0;

        if (res > 0)
        {
            // Temporarily ensure Mac isn't holding Ctrl/Option if AltGr produced this character
            if (isAltGrCombo)
            {
                ReleaseModifierIfHeld(client, XK_Control_L);
                ReleaseModifierIfHeld(client, XK_Meta_L);
                ReleaseModifierIfHeld(client, XK_Alt_R);
            }

            for (int i = 0; i < res; i++)
            {
                char ch = sb[i];
                uint sym = CharToKeySym(ch);
                if (sym != 0)
                {
                    if (res == 1)
                    {
                        _pressedByVk[vk] = sym;
                        client.SendKeyEvent(sym, true);
                    }
                    else
                    {
                        // Dead key + incompatible char produced 2 chars (e.g. ^ + x)
                        client.SendKeyEvent(sym, true);
                        client.SendKeyEvent(sym, false);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Releases every currently pressed key & modifier on the Mac (prevents stuck keys on Alt+Tab/blur).
    /// </summary>
    public void ReleaseAllKeys(RfbClient client)
    {
        if (!client.IsConnected)
        {
            _pressedByVk.Clear();
            _heldModifiers.Clear();
            _altGrActive = false;
            return;
        }

        foreach (var sym in _pressedByVk.Values)
            client.SendKeyEvent(sym, false);
        foreach (var mod in _heldModifiers)
            client.SendKeyEvent(mod, false);

        _pressedByVk.Clear();
        _heldModifiers.Clear();
        _altGrActive = false;
        _deadCharPending = 0;
    }

    public void SendChord(RfbClient client, params uint[] keySyms)
    {
        if (!client.IsConnected || keySyms.Length == 0) return;
        for (int i = 0; i < keySyms.Length; i++)
            client.SendKeyEvent(keySyms[i], true);
        for (int i = keySyms.Length - 1; i >= 0; i--)
            client.SendKeyEvent(keySyms[i], false);
    }

    /// <summary>
    /// Types a string directly via KeyEvents (handy fallback for macOS password fields where paste is blocked).
    /// </summary>
    public void TypeText(RfbClient client, string text)
    {
        if (!client.IsConnected || string.IsNullOrEmpty(text)) return;
        ReleaseAllKeys(client);

        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            uint sym = ch == '\n' ? XK_Return : ch == '\t' ? XK_Tab : CharToKeySym(ch);
            if (sym == 0) continue;
            client.SendKeyEvent(sym, true);
            client.SendKeyEvent(sym, false);
        }
    }

    private void ReleaseModifierIfHeld(RfbClient client, uint modSym)
    {
        if (modSym != 0 && _heldModifiers.Remove(modSym))
        {
            client.SendKeyEvent(modSym, false);
        }
    }

    private uint MapModifierKey(int vk)
    {
        return vk switch
        {
            VK_LSHIFT => XK_Shift_L,
            VK_RSHIFT => XK_Shift_R,
            VK_CAPITAL => XK_Caps_Lock,

            VK_LWIN => ModifierMode switch
            {
                MacModifierMode.WinAsCommand => XK_Meta_L,
                MacModifierMode.CtrlAsCommand => XK_Control_L,
                MacModifierMode.AltAsCommand => XK_Alt_L,
                _ => XK_Meta_L
            },
            VK_RWIN => ModifierMode switch
            {
                MacModifierMode.WinAsCommand => XK_Meta_R,
                MacModifierMode.CtrlAsCommand => XK_Control_R,
                MacModifierMode.AltAsCommand => XK_Alt_R,
                _ => XK_Meta_R
            },
            VK_LCONTROL => ModifierMode switch
            {
                MacModifierMode.CtrlAsCommand => XK_Meta_L,
                _ => XK_Control_L
            },
            VK_RCONTROL => ModifierMode switch
            {
                MacModifierMode.CtrlAsCommand => XK_Meta_R,
                _ => XK_Control_R
            },
            VK_LMENU => ModifierMode switch
            {
                MacModifierMode.AltAsCommand => XK_Meta_L,
                _ => XK_Alt_L
            },
            VK_RMENU => XK_Alt_R,

            _ => 0
        };
    }

    private static int NormalizeLeftRight(int vk, uint scanCode, bool isExtended)
    {
        return vk switch
        {
            VK_SHIFT => scanCode == 0x36 ? VK_RSHIFT : VK_LSHIFT,
            VK_CONTROL => isExtended ? VK_RCONTROL : VK_LCONTROL,
            VK_MENU => isExtended ? VK_RMENU : VK_LMENU,
            _ => vk
        };
    }

    private static uint MapSpecialKey(int vk, bool isExtended)
    {
        if (vk >= VK_F1 && vk <= VK_F20)
            return XK_F1 + (uint)(vk - VK_F1);

        if (vk >= VK_NUMPAD0 && vk <= VK_NUMPAD9)
            return XK_KP_0 + (uint)(vk - VK_NUMPAD0);

        return vk switch
        {
            VK_BACK => XK_BackSpace,
            VK_TAB => XK_Tab,
            VK_RETURN => isExtended ? XK_KP_Enter : XK_Return,
            VK_ESCAPE => XK_Escape,
            VK_SPACE => 0x0020,
            VK_HOME => XK_Home,
            VK_LEFT => XK_Left,
            VK_UP => XK_Up,
            VK_RIGHT => XK_Right,
            VK_DOWN => XK_Down,
            VK_PRIOR => XK_Page_Up,
            VK_NEXT => XK_Page_Down,
            VK_END => XK_End,
            VK_INSERT => XK_Insert,
            VK_DELETE => XK_Delete,
            VK_APPS => XK_Menu,
            VK_MULTIPLY => XK_KP_Multiply,
            VK_ADD => XK_KP_Add,
            VK_SUBTRACT => XK_KP_Subtract,
            VK_DECIMAL => XK_KP_Decimal,
            VK_DIVIDE => XK_KP_Divide,
            _ => 0
        };
    }

    private static uint ResolveBaseKeySym(int vk, uint scanCode)
    {
        // Build clean keyState with only Shift preserved (so Cmd+Shift+Z sends 'Z' or 'z' accurately)
        byte[] cleanState = new byte[256];
        if ((Win32Native.GetKeyState(VK_SHIFT) & 0x8000) != 0)
            cleanState[VK_SHIFT] = 0x80;

        var sb = new StringBuilder(4);
        IntPtr hkl = Win32Native.GetKeyboardLayout(0);
        // Flag 0x04 = do not disturb dead-key state
        int res = Win32Native.ToUnicodeEx((uint)vk, scanCode, cleanState, sb, sb.Capacity, 0x04, hkl);
        if (res > 0)
            return CharToKeySym(sb[0]);

        // Fallback to A-Z / 0-9 ASCII
        if (vk >= 'A' && vk <= 'Z')
            return (uint)((cleanState[VK_SHIFT] != 0) ? vk : (vk + 32));
        if (vk >= '0' && vk <= '9')
            return (uint)vk;

        return 0;
    }

    public static uint CharToKeySym(char ch)
    {
        if (ch < 0x20) return 0;
        if (ch <= 0x7E) return ch;                  // ASCII
        if (ch >= 0xA0 && ch <= 0xFF) return ch;    // Latin-1 (é è ê à ç ö ä ü § ° £)
        if (ch == '€') return 0x20AC;               // EuroSign
        return 0x01000000u | ch;                    // Standard X11 Unicode KeySym
    }
}
