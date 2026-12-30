using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace Desk;

// A global screenshot hotkey such as F8 or Ctrl+Shift+Q.
public readonly record struct HotkeyBinding(ModifierKeys Modifiers, Key Key)
{
    public static HotkeyBinding Default => new(ModifierKeys.None, Key.F8);

    public bool IsAllowed
    {
        get
        {
            if (Key == Key.None) return false;
            int value = (int)Key;
            bool supported = (value >= (int)Key.A && value <= (int)Key.Z)
                || (value >= (int)Key.D0 && value <= (int)Key.D9)
                || (value >= (int)Key.NumPad0 && value <= (int)Key.NumPad9)
                || (value >= (int)Key.F1 && value <= (int)Key.F24)
                || Key == Key.Space;
            if (!supported) return false;
            // A bare letter would intercept normal typing across the desktop.
            if (Modifiers == ModifierKeys.None)
                return value >= (int)Key.F1 && value <= (int)Key.F24;
            return true;
        }
    }

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);

    public uint Win32Modifiers
    {
        get
        {
            uint value = 0;
            if ((Modifiers & ModifierKeys.Alt) != 0) value |= 1;
            if ((Modifiers & ModifierKeys.Control) != 0) value |= 2;
            if ((Modifiers & ModifierKeys.Shift) != 0) value |= 4;
            if ((Modifiers & ModifierKeys.Windows) != 0) value |= 8;
            return value;
        }
    }

    public static string KeyName(Key key)
    {
        int value = (int)key;
        if (value >= (int)Key.D0 && value <= (int)Key.D9)
            return ((char)('0' + (value - (int)Key.D0))).ToString();
        return key.ToString();
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if ((Modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((Modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((Modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((Modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    public static bool TryParse(string? text, out HotkeyBinding binding)
    {
        binding = Default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var tokens = text.Split(
            '+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;
        var modifiers = ModifierKeys.None;
        for (int i = 0; i < tokens.Length - 1; i++)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "alt":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "shift":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "win":
                case "windows":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    return false;
            }
        }
        string keyText = tokens[^1];
        if (keyText.Length == 1)
        {
            char c = char.ToUpperInvariant(keyText[0]);
            if (c >= 'A' && c <= 'Z') keyText = c.ToString();
            else if (c >= '0' && c <= '9') keyText = "D" + c;
            else if (keyText[0] == ' ') keyText = "Space";
            else return false;
        }
        if (!Enum.TryParse<Key>(keyText, true, out var key) ||
            !Enum.IsDefined(typeof(Key), key))
            return false;
        var candidate = new HotkeyBinding(modifiers, key);
        if (!candidate.IsAllowed) return false;
        binding = candidate;
        return true;
    }
}
