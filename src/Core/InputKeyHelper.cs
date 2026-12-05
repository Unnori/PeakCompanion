using System;
using System.Collections.Generic;
using UnityEngine;

namespace PeakCompanion.Core
{
    public struct HotkeyBinding
    {
        public bool Alt;
        public bool Ctrl;
        public bool Shift;
        public KeyCode Key;

        public bool HasModifiers => Alt || Ctrl || Shift;
    }

    /// <summary>
    /// 统一解析用户友好的按键名与组合键（支持 C、Alt+C、Ctrl+Mouse4、F6、Mouse4/XButton1 -> KeyCode.Mouse3 等）。
    /// </summary>
    public static class InputKeyHelper
    {
        public static KeyCode ParseKey(string raw, KeyCode fallback = KeyCode.C)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            string s = raw.Trim();

            if (s.Equals("Mouse4", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("XButton1", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("MouseBack", StringComparison.OrdinalIgnoreCase))
            {
                return KeyCode.Mouse3;
            }

            if (s.Equals("Mouse5", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("XButton2", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("MouseForward", StringComparison.OrdinalIgnoreCase))
            {
                return KeyCode.Mouse4;
            }

            if (s.Equals("MiddleMouse", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Mouse3", StringComparison.OrdinalIgnoreCase))
            {
                return KeyCode.Mouse2;
            }

            if (Enum.TryParse(s, true, out KeyCode parsed) && parsed != KeyCode.None)
            {
                return parsed;
            }

            return fallback;
        }

        public static string FormatKeyName(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.Mouse3: return "Mouse4";
                case KeyCode.Mouse4: return "Mouse5";
                case KeyCode.Mouse2: return "MiddleMouse";
                default: return key.ToString();
            }
        }

        public static HotkeyBinding ParseHotkey(string raw, HotkeyBinding fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;

            string[] tokens = raw.Split(new[] { '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) return fallback;

            var b = new HotkeyBinding();
            KeyCode mainKey = KeyCode.None;

            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i].Trim();
                if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("LeftAlt", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("RightAlt", StringComparison.OrdinalIgnoreCase))
                {
                    b.Alt = true;
                }
                else if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                         t.Equals("Control", StringComparison.OrdinalIgnoreCase) ||
                         t.Equals("LeftControl", StringComparison.OrdinalIgnoreCase) ||
                         t.Equals("RightControl", StringComparison.OrdinalIgnoreCase))
                {
                    b.Ctrl = true;
                }
                else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase) ||
                         t.Equals("LeftShift", StringComparison.OrdinalIgnoreCase) ||
                         t.Equals("RightShift", StringComparison.OrdinalIgnoreCase))
                {
                    b.Shift = true;
                }
                else
                {
                    KeyCode k = ParseKey(t, KeyCode.None);
                    if (k != KeyCode.None) mainKey = k;
                }
            }

            if (mainKey == KeyCode.None) return fallback;
            b.Key = mainKey;
            return b;
        }

        public static string FormatHotkey(HotkeyBinding binding)
        {
            var parts = new List<string>(4);
            if (binding.Ctrl) parts.Add("Ctrl");
            if (binding.Alt) parts.Add("Alt");
            if (binding.Shift) parts.Add("Shift");
            parts.Add(FormatKeyName(binding.Key));
            return string.Join("+", parts);
        }

        public static bool IsAltHeld() => GetKey(KeyCode.LeftAlt) || GetKey(KeyCode.RightAlt);
        public static bool IsCtrlHeld() => GetKey(KeyCode.LeftControl) || GetKey(KeyCode.RightControl);
        public static bool IsShiftHeld() => GetKey(KeyCode.LeftShift) || GetKey(KeyCode.RightShift);

        public static bool IsHotkeyDown(HotkeyBinding binding)
        {
            if (binding.Key == KeyCode.None) return false;
            if (!GetKeyDown(binding.Key)) return false;

            if (binding.Alt != IsAltHeld()) return false;
            if (binding.Ctrl != IsCtrlHeld()) return false;
            if (binding.Shift != IsShiftHeld()) return false;
            return true;
        }

        public static bool IsHotkeyModifierSuppressingPlainKey(KeyCode plainKey, HotkeyBinding panelHotkey)
        {
            if (plainKey == KeyCode.None || panelHotkey.Key != plainKey || !panelHotkey.HasModifiers)
                return false;

            bool altMatch = !panelHotkey.Alt || IsAltHeld();
            bool ctrlMatch = !panelHotkey.Ctrl || IsCtrlHeld();
            bool shiftMatch = !panelHotkey.Shift || IsShiftHeld();
            return altMatch && ctrlMatch && shiftMatch;
        }

        public static bool GetKeyDown(KeyCode key)
        {
            if (key == KeyCode.None) return false;
            try { return Input.GetKeyDown(key); } catch { return false; }
        }

        public static bool GetKey(KeyCode key)
        {
            if (key == KeyCode.None) return false;
            try { return Input.GetKey(key); } catch { return false; }
        }

        public static bool GetKeyUp(KeyCode key)
        {
            if (key == KeyCode.None) return false;
            try { return Input.GetKeyUp(key); } catch { return false; }
        }
    }
}
