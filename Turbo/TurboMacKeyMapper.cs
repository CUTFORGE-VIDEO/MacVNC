using System;
using System.Collections.Generic;
using System.Text;
using MacVNC.Platform;

namespace MacVNC.Turbo;

/// <summary>
/// Translates Windows 11 keys (fr-CH / fr-FR / en-US, dead keys, AltGr, Win->Cmd remapping)
/// into native macOS Carbon CGKeyCode + CGEventFlags + Unicode scalars for MacVNCServer.
/// </summary>
public sealed class TurboMacKeyMapper
{
    public const byte ModShift = 0x01;
    public const byte ModControl = 0x02;
    public const byte ModOption = 0x04;
    public const byte ModCommand = 0x08;

    private readonly Dictionary<int, (ushort KeyCode, uint Unicode)> _pressedByVk = new();
    private byte _activeModMask;
    private bool _altGrActive;

    public MacModifierMode ModifierMode { get; set; } = MacModifierMode.WinAsCommand;

    public void HandleKey(TurboClient client, int vk, uint scanCode, bool isExtended, bool isDown)
    {
        if (!client.IsConnected) return;

        vk = NormalizeLeftRight(vk, scanCode, isExtended);

        bool rAltDown = (Win32Native.GetKeyState(MacKeyMapper.VK_RMENU) & 0x8000) != 0 || (vk == MacKeyMapper.VK_RMENU && isDown);
        bool lCtrlDown = (Win32Native.GetKeyState(MacKeyMapper.VK_LCONTROL) & 0x8000) != 0;

        if (vk == MacKeyMapper.VK_RMENU)
        {
            _altGrActive = isDown && lCtrlDown;
            if (isDown && lCtrlDown)
            {
                // Clear synthetic LControl/Cmd bit triggered by AltGr
                byte lCtrlBit = ModifierBitForVk(MacKeyMapper.VK_LCONTROL);
                if ((_activeModMask & lCtrlBit) != 0)
                {
                    _activeModMask &= (byte)~lCtrlBit;
                    client.SendKeyEvent(false, _activeModMask, ModifierKeyCodeForVk(MacKeyMapper.VK_LCONTROL), 0);
                }
                return;
            }
            if (!isDown && _altGrActive)
            {
                _altGrActive = false;
                return;
            }
        }

        if (vk == MacKeyMapper.VK_LCONTROL && !isDown && _altGrActive)
        {
            _altGrActive = false;
            return;
        }

        // Pure modifier keys
        byte modBit = ModifierBitForVk(vk);
        if (modBit != 0)
        {
            if (vk == MacKeyMapper.VK_RMENU && _altGrActive) return;

            ushort macModCode = ModifierKeyCodeForVk(vk);
            if (isDown)
            {
                if ((_activeModMask & modBit) == 0)
                {
                    _activeModMask |= modBit;
                    client.SendKeyEvent(true, _activeModMask, macModCode, 0);
                }
            }
            else
            {
                if ((_activeModMask & modBit) != 0)
                {
                    _activeModMask &= (byte)~modBit;
                    client.SendKeyEvent(false, _activeModMask, macModCode, 0);
                }
            }
            return;
        }

        if (!isDown)
        {
            if (_pressedByVk.Remove(vk, out var prev))
            {
                client.SendKeyEvent(false, _activeModMask, prev.KeyCode, prev.Unicode);
            }
            return;
        }

        // Non-modifier KeyDown:
        // 1. Special navigation/function keys -> exact CGKeyCode
        ushort special = MapSpecialMacKeyCode(vk, isExtended);
        if (special != 0xFFFF)
        {
            _pressedByVk[vk] = (special, 0);
            client.SendKeyEvent(true, _activeModMask, special, 0);
            return;
        }

        // 2. Command / Control / Option shortcut (not AltGr) -> exact ANSI CGKeyCode matching letter on layout!
        bool isAltGrCombo = rAltDown && lCtrlDown;
        bool isShortcut = !isAltGrCombo && ((_activeModMask & (ModCommand | ModControl | ModOption)) != 0);
        if (isShortcut)
        {
            ushort macCode = ResolveShortcutMacKeyCode(vk, scanCode);
            if (macCode != 0xFFFF)
            {
                _pressedByVk[vk] = (macCode, 0);
                client.SendKeyEvent(true, _activeModMask, macCode, 0);
                return;
            }
        }

        // 3. Printable character (fr-CH / fr-FR / dead keys / AltGr) -> inject exact Unicode scalar!
        byte[] keyState = new byte[256];
        Win32Native.GetKeyboardState(keyState);
        if (isAltGrCombo)
        {
            keyState[MacKeyMapper.VK_CONTROL] = 0x80;
            keyState[MacKeyMapper.VK_LCONTROL] = 0x80;
            keyState[MacKeyMapper.VK_MENU] = 0x80;
            keyState[MacKeyMapper.VK_RMENU] = 0x80;
        }

        var sb = new StringBuilder(8);
        IntPtr hkl = Win32Native.GetKeyboardLayout(0);
        int res = Win32Native.ToUnicodeEx((uint)vk, scanCode, keyState, sb, sb.Capacity, 0, hkl);
        if (res < 0) return; // dead key pending

        if (res > 0)
        {
            byte cleanMods = isAltGrCombo ? (byte)0 : _activeModMask;
            for (int i = 0; i < res; i++)
            {
                uint scalar = sb[i];
                if (scalar < 0x20) continue;
                if (res == 1)
                {
                    _pressedByVk[vk] = (0xFFFF, scalar);
                    client.SendKeyEvent(true, cleanMods, 0xFFFF, scalar);
                }
                else
                {
                    client.SendKeyEvent(true, cleanMods, 0xFFFF, scalar);
                    client.SendKeyEvent(false, cleanMods, 0xFFFF, scalar);
                }
            }
        }
    }

    public void SendMacChord(TurboClient client, byte modMask, ushort macKeyCode)
    {
        if (!client.IsConnected) return;
        client.SendKeyEvent(true, modMask, macKeyCode, 0);
        client.SendKeyEvent(false, 0, macKeyCode, 0);
    }

    public void ReleaseAllKeys(TurboClient client)
    {
        if (client.IsConnected)
        {
            foreach (var entry in _pressedByVk.Values)
                client.SendKeyEvent(false, 0, entry.KeyCode, entry.Unicode);
            if (_activeModMask != 0)
                client.SendKeyEvent(false, 0, 55, 0); // clear flags
        }
        _pressedByVk.Clear();
        _activeModMask = 0;
        _altGrActive = false;
    }

    private byte ModifierBitForVk(int vk) => vk switch
    {
        MacKeyMapper.VK_LSHIFT or MacKeyMapper.VK_RSHIFT => ModShift,
        MacKeyMapper.VK_LWIN or MacKeyMapper.VK_RWIN => ModifierMode switch
        {
            MacModifierMode.WinAsCommand => ModCommand,
            MacModifierMode.CtrlAsCommand => ModControl,
            MacModifierMode.AltAsCommand => ModOption,
            _ => ModCommand
        },
        MacKeyMapper.VK_LCONTROL or MacKeyMapper.VK_RCONTROL => ModifierMode switch
        {
            MacModifierMode.CtrlAsCommand => ModCommand,
            _ => ModControl
        },
        MacKeyMapper.VK_LMENU => ModifierMode switch
        {
            MacModifierMode.AltAsCommand => ModCommand,
            _ => ModOption
        },
        MacKeyMapper.VK_RMENU => ModOption,
        _ => 0
    };

    private ushort ModifierKeyCodeForVk(int vk) => vk switch
    {
        MacKeyMapper.VK_LSHIFT => 56,
        MacKeyMapper.VK_RSHIFT => 60,
        MacKeyMapper.VK_LWIN or MacKeyMapper.VK_RWIN => ModifierMode switch
        {
            MacModifierMode.WinAsCommand => 55,  // Command
            MacModifierMode.CtrlAsCommand => 59, // Control
            MacModifierMode.AltAsCommand => 58,  // Option
            _ => 55
        },
        MacKeyMapper.VK_LCONTROL or MacKeyMapper.VK_RCONTROL => ModifierMode switch
        {
            MacModifierMode.CtrlAsCommand => 55,
            _ => 59
        },
        MacKeyMapper.VK_LMENU => ModifierMode switch
        {
            MacModifierMode.AltAsCommand => 55,
            _ => 58
        },
        MacKeyMapper.VK_RMENU => 61,
        _ => 0xFFFF
    };

    private static int NormalizeLeftRight(int vk, uint scanCode, bool isExtended) => vk switch
    {
        MacKeyMapper.VK_SHIFT => scanCode == 0x36 ? MacKeyMapper.VK_RSHIFT : MacKeyMapper.VK_LSHIFT,
        MacKeyMapper.VK_CONTROL => isExtended ? MacKeyMapper.VK_RCONTROL : MacKeyMapper.VK_LCONTROL,
        MacKeyMapper.VK_MENU => isExtended ? MacKeyMapper.VK_RMENU : MacKeyMapper.VK_LMENU,
        _ => vk
    };

    private static ushort MapSpecialMacKeyCode(int vk, bool isExtended) => vk switch
    {
        MacKeyMapper.VK_RETURN => isExtended ? (ushort)76 : (ushort)36,
        MacKeyMapper.VK_TAB => 48,
        MacKeyMapper.VK_SPACE => 49,
        MacKeyMapper.VK_BACK => 51,   // macOS Backspace (Delete)
        MacKeyMapper.VK_ESCAPE => 53,
        MacKeyMapper.VK_DELETE => 117, // Forward Delete
        MacKeyMapper.VK_HOME => 115,
        MacKeyMapper.VK_END => 119,
        MacKeyMapper.VK_PRIOR => 116,  // Page Up
        MacKeyMapper.VK_NEXT => 121,   // Page Down
        MacKeyMapper.VK_LEFT => 123,
        MacKeyMapper.VK_RIGHT => 124,
        MacKeyMapper.VK_DOWN => 125,
        MacKeyMapper.VK_UP => 126,
        MacKeyMapper.VK_CAPITAL => 57,
        MacKeyMapper.VK_F1 => 122,
        MacKeyMapper.VK_F1 + 1 => 120,  // F2
        MacKeyMapper.VK_F1 + 2 => 99,   // F3
        MacKeyMapper.VK_F1 + 3 => 118,  // F4
        MacKeyMapper.VK_F1 + 4 => 96,   // F5
        MacKeyMapper.VK_F1 + 5 => 97,   // F6
        MacKeyMapper.VK_F1 + 6 => 98,   // F7
        MacKeyMapper.VK_F1 + 7 => 100,  // F8
        MacKeyMapper.VK_F1 + 8 => 101,  // F9
        MacKeyMapper.VK_F1 + 9 => 109,  // F10
        MacKeyMapper.VK_F1 + 10 => 103, // F11
        MacKeyMapper.VK_F1 + 11 => 111, // F12
        _ => 0xFFFF
    };

    private static ushort ResolveShortcutMacKeyCode(int vk, uint scanCode)
    {
        // Resolve the unshifted character on the user's keyboard (so Cmd+Z on QWERTZ/AZERTY maps to Mac 'Z'!)
        byte[] clean = new byte[256];
        var sb = new StringBuilder(4);
        IntPtr hkl = Win32Native.GetKeyboardLayout(0);
        int res = Win32Native.ToUnicodeEx((uint)vk, scanCode, clean, sb, sb.Capacity, 0x04, hkl);
        char c = res > 0 ? char.ToLowerInvariant(sb[0]) : (vk is >= 'A' and <= 'Z' or >= '0' and <= '9' ? char.ToLowerInvariant((char)vk) : '\0');

        return c switch
        {
            'a' => 0, 's' => 1, 'd' => 2, 'f' => 3, 'h' => 4, 'g' => 5, 'z' => 6, 'x' => 7,
            'c' => 8, 'v' => 9, 'b' => 11, 'q' => 12, 'w' => 13, 'e' => 14, 'r' => 15, 'y' => 16,
            't' => 17, '1' => 18, '2' => 19, '3' => 20, '4' => 21, '6' => 22, '5' => 23, '=' => 24,
            '9' => 25, '7' => 26, '-' => 27, '8' => 28, '0' => 29, ']' => 30, 'o' => 31, 'u' => 32,
            '[' => 33, 'i' => 34, 'p' => 35, 'l' => 37, 'j' => 38, '\'' => 39, 'k' => 40, ';' => 41,
            '\\' => 42, ',' => 43, '/' => 44, 'n' => 45, 'm' => 46, '.' => 47, '`' => 50,
            _ => 0xFFFF
        };
    }
}
