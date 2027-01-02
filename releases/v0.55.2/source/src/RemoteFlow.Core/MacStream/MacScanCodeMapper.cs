namespace RemoteFlow.Core.MacStream;

/// <summary>
/// 将 Windows 硬件键盘扫描码（PS/2 Set-1 + E0 扩展位）映射为 Mac 轻代理 <c>MacKeyMap.codeMap</c>
/// 对应的标准 Web <c>KeyboardEvent.code</c> 键名。
/// 配合主控端 <c>WH_KEYBOARD_LL</c> 钩子直接透传物理按键，100% 绕过本机 Windows 输入法（TSF/IMM）干扰，
/// 让远端 macOS 百度/搜狗/原生输入法收到纯净、严格有序的物理键序列。
/// </summary>
public static class MacScanCodeMapper
{
    public const int ModShift = 1;
    public const int ModControl = 2;
    public const int ModAlt = 4;
    public const int ModMeta = 8;

    /// <summary>将 Windows Set-1 扫描码转为 Mac 轻代理支持的键名；未知扫描码返回 false。</summary>
    public static bool TryMap(ushort scanCode, bool isExtended, bool ctrlToCmd, out string code)
    {
        var raw = isExtended ? MapExtended(scanCode) : MapBase(scanCode);
        if (raw is null)
        {
            code = string.Empty;
            return false;
        }

        if (ctrlToCmd)
        {
            raw = raw switch
            {
                "ControlLeft" => "MetaLeft",
                "ControlRight" => "MetaRight",
                "MetaLeft" => "ControlLeft",
                "MetaRight" => "ControlRight",
                _ => raw,
            };
        }

        code = raw;
        return true;
    }

    /// <summary>判断映射后的键名是否为 macOS 修饰键（Shift / Control / Option / Command）。</summary>
    public static bool IsModifierCode(string code) => code is
        "ShiftLeft" or "ShiftRight" or
        "ControlLeft" or "ControlRight" or
        "AltLeft" or "AltRight" or
        "MetaLeft" or "MetaRight";

    /// <summary>按当前按住的修饰键集合计算协议修饰键位掩码（Shift=1, Ctrl=2, Alt=4, Meta=8）。</summary>
    public static int ComputeModifierMask(IEnumerable<string> activeModifierCodes)
    {
        var mask = 0;
        foreach (var c in activeModifierCodes)
        {
            switch (c)
            {
                case "ShiftLeft":
                case "ShiftRight":
                    mask |= ModShift;
                    break;
                case "ControlLeft":
                case "ControlRight":
                    mask |= ModControl;
                    break;
                case "AltLeft":
                case "AltRight":
                    mask |= ModAlt;
                    break;
                case "MetaLeft":
                case "MetaRight":
                    mask |= ModMeta;
                    break;
            }
        }
        return mask;
    }

    private static string? MapBase(ushort sc) => sc switch
    {
        0x01 => "Escape",
        0x02 => "Digit1",
        0x03 => "Digit2",
        0x04 => "Digit3",
        0x05 => "Digit4",
        0x06 => "Digit5",
        0x07 => "Digit6",
        0x08 => "Digit7",
        0x09 => "Digit8",
        0x0A => "Digit9",
        0x0B => "Digit0",
        0x0C => "Minus",
        0x0D => "Equal",
        0x0E => "Backspace",
        0x0F => "Tab",
        0x10 => "KeyQ",
        0x11 => "KeyW",
        0x12 => "KeyE",
        0x13 => "KeyR",
        0x14 => "KeyT",
        0x15 => "KeyY",
        0x16 => "KeyU",
        0x17 => "KeyI",
        0x18 => "KeyO",
        0x19 => "KeyP",
        0x1A => "BracketLeft",
        0x1B => "BracketRight",
        0x1C => "Enter",
        0x1D => "ControlLeft",
        0x1E => "KeyA",
        0x1F => "KeyS",
        0x20 => "KeyD",
        0x21 => "KeyF",
        0x22 => "KeyG",
        0x23 => "KeyH",
        0x24 => "KeyJ",
        0x25 => "KeyK",
        0x26 => "KeyL",
        0x27 => "Semicolon",
        0x28 => "Quote",
        0x29 => "Backquote",
        0x2A => "ShiftLeft",
        0x2B => "Backslash",
        0x2C => "KeyZ",
        0x2D => "KeyX",
        0x2E => "KeyC",
        0x2F => "KeyV",
        0x30 => "KeyB",
        0x31 => "KeyN",
        0x32 => "KeyM",
        0x33 => "Comma",
        0x34 => "Period",
        0x35 => "Slash",
        0x36 => "ShiftRight",
        0x37 => "NumpadMultiply",
        0x38 => "AltLeft",
        0x39 => "Space",
        0x3A => "CapsLock",
        0x3B => "F1",
        0x3C => "F2",
        0x3D => "F3",
        0x3E => "F4",
        0x3F => "F5",
        0x40 => "F6",
        0x41 => "F7",
        0x42 => "F8",
        0x43 => "F9",
        0x44 => "F10",
        0x47 => "Numpad7",
        0x48 => "Numpad8",
        0x49 => "Numpad9",
        0x4A => "NumpadSubtract",
        0x4B => "Numpad4",
        0x4C => "Numpad5",
        0x4D => "Numpad6",
        0x4E => "NumpadAdd",
        0x4F => "Numpad1",
        0x50 => "Numpad2",
        0x51 => "Numpad3",
        0x52 => "Numpad0",
        0x53 => "NumpadDecimal",
        0x56 => "IntlBackslash",
        0x57 => "F11",
        0x58 => "F12",
        0x59 => "NumpadEqual",
        _ => null,
    };

    private static string? MapExtended(ushort sc) => sc switch
    {
        0x1C => "NumpadEnter",
        0x1D => "ControlRight",
        0x35 => "NumpadDivide",
        0x38 => "AltRight",
        0x47 => "Home",
        0x48 => "ArrowUp",
        0x49 => "PageUp",
        0x4B => "ArrowLeft",
        0x4D => "ArrowRight",
        0x4F => "End",
        0x50 => "ArrowDown",
        0x51 => "PageDown",
        0x53 => "Delete",
        0x5B => "MetaLeft",
        0x5C => "MetaRight",
        _ => null,
    };
}
