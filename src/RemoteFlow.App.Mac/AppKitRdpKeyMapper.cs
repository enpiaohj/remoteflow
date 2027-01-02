using AppKit;

namespace RemoteFlow.App.Mac;

/// <summary>
/// AppKit <see cref="NSEvent"/> → RDP scancode（PC set 1）。
/// 标准物理键（含字母/数字/符号/功能/导航/修饰键）映射至 PC Set 1 扫描码，确保 Ctrl+C / Ctrl+V / Win+R 等
/// 组合快捷键和 Shift 先抬起场景在 Windows 远端准确生效；非 ASCII / 输入法文本回退 Unicode 通道。
/// </summary>
internal static class AppKitRdpKeyMapper
{
    // macOS 虚拟键码 → (scancode, extended)
    private static readonly Dictionary<ushort, (int Code, bool Ext)> Map = new()
    {
        [0x24] = (0x1C, false), // Return
        [0x4C] = (0x1C, true),  // Keypad Enter
        [0x30] = (0x0F, false), // Tab
        [0x31] = (0x39, false), // Space
        [0x33] = (0x0E, false), // Backspace
        [0x35] = (0x01, false), // Escape
        [0x75] = (0x53, true),  // Forward Delete
        [0x72] = (0x52, true),  // Insert/Help
        [0x73] = (0x47, true),  // Home
        [0x77] = (0x4F, true),  // End
        [0x74] = (0x49, true),  // Page Up
        [0x79] = (0x51, true),  // Page Down
        [0x7B] = (0x4B, true),  // Left
        [0x7C] = (0x4D, true),  // Right
        [0x7D] = (0x50, true),  // Down
        [0x7E] = (0x48, true),  // Up
        [0x39] = (0x3A, false), // Caps Lock
        [0x7A] = (0x3B, false), // F1
        [0x78] = (0x3C, false), // F2
        [0x63] = (0x3D, false), // F3
        [0x76] = (0x3E, false), // F4
        [0x60] = (0x3F, false), // F5
        [0x61] = (0x40, false), // F6
        [0x62] = (0x41, false), // F7
        [0x64] = (0x42, false), // F8
        [0x65] = (0x43, false), // F9
        [0x6D] = (0x44, false), // F10
        [0x67] = (0x57, false), // F11
        [0x6F] = (0x58, false), // F12
    };

    // US-ANSI 物理键码 → PC Set 1 扫描码（组合快捷键 Ctrl/Alt/Win + 字母/数字/符号与常规英文输入必须走扫描码）
    private static readonly Dictionary<ushort, (int Code, bool Ext)> AnsiKeys = new()
    {
        [0x00] = (0x1E, false), // A
        [0x0B] = (0x30, false), // B
        [0x08] = (0x2E, false), // C
        [0x02] = (0x20, false), // D
        [0x0E] = (0x12, false), // E
        [0x03] = (0x21, false), // F
        [0x05] = (0x22, false), // G
        [0x04] = (0x23, false), // H
        [0x22] = (0x17, false), // I
        [0x26] = (0x24, false), // J
        [0x28] = (0x25, false), // K
        [0x25] = (0x26, false), // L
        [0x2E] = (0x32, false), // M
        [0x2D] = (0x31, false), // N
        [0x1F] = (0x18, false), // O
        [0x23] = (0x19, false), // P
        [0x0C] = (0x10, false), // Q
        [0x0F] = (0x13, false), // R
        [0x01] = (0x1F, false), // S
        [0x11] = (0x14, false), // T
        [0x20] = (0x16, false), // U
        [0x09] = (0x2F, false), // V
        [0x0D] = (0x11, false), // W
        [0x07] = (0x2D, false), // X
        [0x10] = (0x15, false), // Y
        [0x06] = (0x2C, false), // Z
        [0x12] = (0x02, false), // 1
        [0x13] = (0x03, false), // 2
        [0x14] = (0x04, false), // 3
        [0x15] = (0x05, false), // 4
        [0x17] = (0x06, false), // 5
        [0x16] = (0x07, false), // 6
        [0x1A] = (0x08, false), // 7
        [0x1C] = (0x09, false), // 8
        [0x19] = (0x0A, false), // 9
        [0x1D] = (0x0B, false), // 0
        [0x1B] = (0x0C, false), // -
        [0x18] = (0x0D, false), // =
        [0x21] = (0x1A, false), // [
        [0x1E] = (0x1B, false), // ]
        [0x2A] = (0x2B, false), // \
        [0x29] = (0x27, false), // ;
        [0x27] = (0x28, false), // '
        [0x32] = (0x29, false), // `
        [0x2B] = (0x33, false), // ,
        [0x2F] = (0x34, false), // .
        [0x2C] = (0x35, false), // /
        [0x52] = (0x52, false), // Keypad 0
        [0x53] = (0x4F, false), // Keypad 1
        [0x54] = (0x50, false), // Keypad 2
        [0x55] = (0x51, false), // Keypad 3
        [0x56] = (0x4B, false), // Keypad 4
        [0x57] = (0x4C, false), // Keypad 5
        [0x58] = (0x4D, false), // Keypad 6
        [0x59] = (0x47, false), // Keypad 7
        [0x5B] = (0x48, false), // Keypad 8
        [0x5C] = (0x49, false), // Keypad 9
        [0x41] = (0x53, false), // Keypad .
        [0x43] = (0x37, false), // Keypad *
        [0x45] = (0x4E, false), // Keypad +
        [0x4E] = (0x4A, false), // Keypad -
        [0x4B] = (0x35, true),  // Keypad /
    };

    private static readonly Dictionary<ushort, (int Code, bool Ext)> Modifiers = new()
    {
        [0x38] = (0x2A, false), // Left Shift
        [0x3C] = (0x36, false), // Right Shift
        [0x3B] = (0x1D, false), // Left Control
        [0x3E] = (0x1D, true),  // Right Control
        [0x3A] = (0x38, false), // Left Option → Alt
        [0x3D] = (0x38, true),  // Right Option → AltGr
        [0x37] = (0x5B, true),  // Left Command → LWin
        [0x36] = (0x5C, true),  // Right Command → RWin
        [0x39] = (0x3A, false), // Caps Lock（AppKit 通过 FlagsChanged 上报）
    };

    public static bool IsModifier(ushort keyCode) => Modifiers.ContainsKey(keyCode);

    public static (int Code, bool Ext)? MapModifier(ushort keyCode)
        => Modifiers.TryGetValue(keyCode, out var v) ? v : null;

    public static (int Code, bool Ext)? MapSpecial(ushort keyCode)
        => Map.TryGetValue(keyCode, out var v) ? v : null;

    public static (int Code, bool Ext)? MapAnsiKey(ushort keyCode)
        => AnsiKeys.TryGetValue(keyCode, out var v) ? v : null;

    public static NSEventModifierMask MaskFor(ushort keyCode) => keyCode switch
    {
        0x38 or 0x3C => NSEventModifierMask.ShiftKeyMask,
        0x3B or 0x3E => NSEventModifierMask.ControlKeyMask,
        0x3A or 0x3D => NSEventModifierMask.AlternateKeyMask,
        0x37 or 0x36 => NSEventModifierMask.CommandKeyMask,
        0x39 => NSEventModifierMask.AlphaShiftKeyMask,
        _ => 0,
    };
}
