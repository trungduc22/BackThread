using BackThread.Transport;

namespace BackThread.Host.Mesh;

/// <summary>
/// Bidirectional USB HID Usage Page 0x07 &lt;-&gt; Windows Virtual-Key mapping,
/// optional Windows Ctrl &lt;-&gt; macOS Cmd swap, fail-safe release hotkey detector,
/// and 500ms disconnect watchdog for stuck keys / mouse buttons.
/// </summary>
public static class HidKeyMap
{
    // Key USB HID Usage IDs (Usage Page 0x07)
    public const ushort HidScrollLock = 0x47;
    public const ushort HidHome = 0x4A;
    public const ushort HidLeftCtrl = 0xE0;
    public const ushort HidLeftShift = 0xE1;
    public const ushort HidLeftAlt = 0xE2;
    public const ushort HidLeftGui = 0xE3;
    public const ushort HidRightCtrl = 0xE4;
    public const ushort HidRightShift = 0xE5;
    public const ushort HidRightAlt = 0xE6;
    public const ushort HidRightGui = 0xE7;

    private static readonly Dictionary<ushort, ushort> VkToHidTable = new()
    {
        // Letters A-Z (VK 0x41..0x5A -> HID 0x04..0x1D)
        [0x41] = 0x04, [0x42] = 0x05, [0x43] = 0x06, [0x44] = 0x07, [0x45] = 0x08, [0x46] = 0x09,
        [0x47] = 0x0A, [0x48] = 0x0B, [0x49] = 0x0C, [0x4A] = 0x0D, [0x4B] = 0x0E, [0x4C] = 0x0F,
        [0x4D] = 0x10, [0x4E] = 0x11, [0x4F] = 0x12, [0x50] = 0x13, [0x51] = 0x14, [0x52] = 0x15,
        [0x53] = 0x16, [0x54] = 0x17, [0x55] = 0x18, [0x56] = 0x19, [0x57] = 0x1A, [0x58] = 0x1B,
        [0x59] = 0x1C, [0x5A] = 0x1D,
        // Digits 1-9, 0 (VK 0x31..0x39 -> HID 0x1E..0x26; VK 0x30 -> HID 0x27)
        [0x31] = 0x1E, [0x32] = 0x1F, [0x33] = 0x20, [0x34] = 0x21, [0x35] = 0x22,
        [0x36] = 0x23, [0x37] = 0x24, [0x38] = 0x25, [0x39] = 0x26, [0x30] = 0x27,
        // Control & whitespace
        [0x0D] = 0x28, // Return
        [0x1B] = 0x29, // Escape
        [0x08] = 0x2A, // Backspace
        [0x09] = 0x2B, // Tab
        [0x20] = 0x2C, // Space
        // OEM punctuation (US ANSI layout)
        [0xBD] = 0x2D, // -
        [0xBB] = 0x2E, // =
        [0xDB] = 0x2F, // [
        [0xDD] = 0x30, // ]
        [0xDC] = 0x31, // \
        [0xBA] = 0x33, // ;
        [0xDE] = 0x34, // '
        [0xC0] = 0x35, // `
        [0xBC] = 0x36, // ,
        [0xBE] = 0x37, // .
        [0xBF] = 0x38, // /
        [0x14] = 0x39, // CapsLock
        // F1-F12
        [0x70] = 0x3A, [0x71] = 0x3B, [0x72] = 0x3C, [0x73] = 0x3D, [0x74] = 0x3E, [0x75] = 0x3F,
        [0x76] = 0x40, [0x77] = 0x41, [0x78] = 0x42, [0x79] = 0x43, [0x7A] = 0x44, [0x7B] = 0x45,
        // Navigation & system
        [0x2C] = 0x46, // PrintScreen
        [0x91] = 0x47, // ScrollLock
        [0x13] = 0x48, // Pause
        [0x2D] = 0x49, // Insert
        [0x24] = 0x4A, // Home
        [0x21] = 0x4B, // PageUp
        [0x2E] = 0x4C, // Delete
        [0x23] = 0x4D, // End
        [0x22] = 0x4E, // PageDown
        [0x27] = 0x4F, // RightArrow
        [0x25] = 0x50, // LeftArrow
        [0x28] = 0x51, // DownArrow
        [0x26] = 0x52, // UpArrow
        [0x90] = 0x53, // NumLock
        // Numpad
        [0x6F] = 0x54, [0x6A] = 0x55, [0x6D] = 0x56, [0x6B] = 0x57,
        [0x61] = 0x59, [0x62] = 0x5A, [0x63] = 0x5B, [0x64] = 0x5C, [0x65] = 0x5D,
        [0x66] = 0x5E, [0x67] = 0x5F, [0x68] = 0x60, [0x69] = 0x61, [0x60] = 0x62, [0x6E] = 0x63,
        [0x5D] = 0x65, // Application / Menu
        // Modifiers
        [0xA2] = HidLeftCtrl,
        [0xA0] = HidLeftShift,
        [0xA4] = HidLeftAlt,
        [0x5B] = HidLeftGui,
        [0xA3] = HidRightCtrl,
        [0xA1] = HidRightShift,
        [0xA5] = HidRightAlt,
        [0x5C] = HidRightGui,
        // Generic modifier fallbacks
        [0x11] = HidLeftCtrl,
        [0x10] = HidLeftShift,
        [0x12] = HidLeftAlt,
    };

    private static readonly Dictionary<ushort, (ushort Vk, bool Extended)> HidToVkTable = BuildReverse();

    private static Dictionary<ushort, (ushort Vk, bool Extended)> BuildReverse()
    {
        var rev = new Dictionary<ushort, (ushort Vk, bool Extended)>();
        foreach (var (vk, hid) in VkToHidTable)
        {
            // Prefer left/right specific modifier VKs over generic 0x10/0x11/0x12.
            if (vk is 0x10 or 0x11 or 0x12) continue;
            bool ext = vk is 0x2D or 0x24 or 0x21 or 0x2E or 0x23 or 0x22 or 0x25 or 0x26 or 0x27 or 0x28
                or 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D or 0x6F or 0x2C;
            rev[hid] = (vk, ext);
        }
        rev[0x58] = (0x0D, true); // Keypad Enter
        return rev;
    }

    public static ushort WindowsVkToHid(ushort vk, bool isExtended = false)
    {
        if (vk == 0x0D && isExtended) return 0x58; // Keypad Enter
        return VkToHidTable.TryGetValue(vk, out ushort hid) ? hid : (ushort)0;
    }

    public static bool TryHidToWindowsVk(ushort hidUsage, out ushort vk, out bool isExtended)
    {
        if (HidToVkTable.TryGetValue(hidUsage, out var entry))
        {
            vk = entry.Vk;
            isExtended = entry.Extended;
            return true;
        }
        vk = 0;
        isExtended = false;
        return false;
    }

    public static (ushort HidUsage, InputModifiers Modifiers) ApplySwapCtrlCmd(
        ushort hidUsage,
        InputModifiers modifiers,
        bool swap)
    {
        if (!swap) return (hidUsage, modifiers);

        ushort mappedUsage = hidUsage switch
        {
            HidLeftCtrl => HidLeftGui,
            HidLeftGui => HidLeftCtrl,
            HidRightCtrl => HidRightGui,
            HidRightGui => HidRightCtrl,
            _ => hidUsage
        };

        InputModifiers mappedMods = modifiers & ~(InputModifiers.LeftCtrl | InputModifiers.LeftMeta | InputModifiers.RightCtrl | InputModifiers.RightMeta);
        if ((modifiers & InputModifiers.LeftCtrl) != 0) mappedMods |= InputModifiers.LeftMeta;
        if ((modifiers & InputModifiers.LeftMeta) != 0) mappedMods |= InputModifiers.LeftCtrl;
        if ((modifiers & InputModifiers.RightCtrl) != 0) mappedMods |= InputModifiers.RightMeta;
        if ((modifiers & InputModifiers.RightMeta) != 0) mappedMods |= InputModifiers.RightCtrl;

        return (mappedUsage, mappedMods);
    }
}

/// <summary>
/// Detects the mandatory local KVM fail-safe release hotkeys:
/// <c>Ctrl + Alt + Home</c> OR double-tap <c>Scroll Lock</c> within 400ms.
/// </summary>
public sealed class FailsafeHotkeyDetector
{
    public const long DoubleTapWindowMs = 400;
    private long lastScrollLockDownMs = -10_000;

    public bool CheckKeyDown(ushort hidUsage, InputModifiers modifiers, long nowMs)
    {
        bool hasCtrl = (modifiers & (InputModifiers.LeftCtrl | InputModifiers.RightCtrl)) != 0;
        bool hasAlt = (modifiers & (InputModifiers.LeftAlt | InputModifiers.RightAlt)) != 0;
        if (hidUsage == HidKeyMap.HidHome && hasCtrl && hasAlt)
            return true;

        if (hidUsage == HidKeyMap.HidScrollLock)
        {
            bool triggered = (nowMs - lastScrollLockDownMs) <= DoubleTapWindowMs;
            lastScrollLockDownMs = triggered ? -10_000 : nowMs;
            return triggered;
        }

        return false;
    }

    public void Reset() => lastScrollLockDownMs = -10_000;
}

/// <summary>
/// Tracks held remote keys &amp; mouse buttons on the KVM target and enforces the 500ms disconnect/inactivity
/// watchdog so no key or mouse button can ever get stuck if the controller disconnects.
/// </summary>
public sealed class KvmInputWatchdog
{
    public const long DefaultTimeoutMs = 500;

    private readonly Lock gate = new();
    private readonly HashSet<ushort> heldKeys = [];
    private readonly HashSet<ushort> heldMouseButtons = [];
    private long lastActivityMs;
    private bool activeSession;

    public bool IsActive
    {
        get { lock (gate) return activeSession; }
    }

    public int HeldKeyCount
    {
        get { lock (gate) return heldKeys.Count; }
    }

    public int HeldMouseButtonCount
    {
        get { lock (gate) return heldMouseButtons.Count; }
    }

    public void RecordActivity(long nowMs)
    {
        lock (gate)
        {
            lastActivityMs = nowMs;
            activeSession = true;
        }
    }

    public void RecordKey(ushort hidUsage, bool pressed, long nowMs)
    {
        lock (gate)
        {
            lastActivityMs = nowMs;
            activeSession = true;
            if (pressed) heldKeys.Add(hidUsage);
            else heldKeys.Remove(hidUsage);
        }
    }

    public void RecordMouseButton(ushort buttonId, bool pressed, long nowMs)
    {
        lock (gate)
        {
            lastActivityMs = nowMs;
            activeSession = true;
            if (pressed) heldMouseButtons.Add(buttonId);
            else heldMouseButtons.Remove(buttonId);
        }
    }

    public (bool TimedOut, ushort[] KeysToRelease, ushort[] ButtonsToRelease) CheckTimeout(
        long nowMs,
        long timeoutMs = DefaultTimeoutMs)
    {
        lock (gate)
        {
            if (!activeSession || (nowMs - lastActivityMs) < timeoutMs)
                return (false, [], []);

            var keys = heldKeys.ToArray();
            var buttons = heldMouseButtons.ToArray();
            heldKeys.Clear();
            heldMouseButtons.Clear();
            activeSession = false;
            return (true, keys, buttons);
        }
    }

    public (ushort[] KeysToRelease, ushort[] ButtonsToRelease) ReleaseAll()
    {
        lock (gate)
        {
            var keys = heldKeys.ToArray();
            var buttons = heldMouseButtons.ToArray();
            heldKeys.Clear();
            heldMouseButtons.Clear();
            activeSession = false;
            return (keys, buttons);
        }
    }
}
