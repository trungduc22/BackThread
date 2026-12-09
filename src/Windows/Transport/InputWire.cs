using System.Buffers.Binary;
using System.Text;

namespace BackThread.Transport;

public enum InputEventKind : byte
{
    MouseRel = 1,
    MouseAbs = 2,
    MouseButton = 3,
    MouseWheel = 4,
    Key = 5,
    UnicodeText = 6,
    EdgeEnter = 7,
    EdgeExit = 8,
    Heartbeat = 9,
    ReleaseAll = 10
}

public enum ScreenEdge : ushort
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

[Flags]
public enum InputEventFlags : ushort
{
    None = 0,
    Pressed = 0x0001,
    Repeat = 0x0002,
    HighRes = 0x0004,
    SwapCtrlCmd = 0x0008
}

[Flags]
public enum InputModifiers : ushort
{
    None = 0,
    LeftCtrl = 0x0001,
    LeftShift = 0x0002,
    LeftAlt = 0x0004,
    LeftMeta = 0x0008,
    RightCtrl = 0x0010,
    RightShift = 0x0020,
    RightAlt = 0x0040,
    RightMeta = 0x0080,
    CapsLock = 0x0100,
    NumLock = 0x0200
}

public static class MouseButtonId
{
    public const ushort Left = 1;
    public const ushort Right = 2;
    public const ushort Middle = 3;
    public const ushort X1 = 4;
    public const ushort X2 = 5;
}

/// <summary>
/// Compact 24-byte little-endian binary KVM input frame matching <c>src/Shared/Protocol/bt_input_wire.h</c>
/// for <see cref="LogicalChannel.Input"/> (channel 8).
/// </summary>
public readonly record struct InputEvent(
    InputEventKind Kind,
    ushort Flags = 0,
    ushort HidUsage = 0,
    InputModifiers Modifiers = InputModifiers.None,
    int Dx = 0,
    int Dy = 0,
    ulong EventTimeUs = 0,
    byte Version = InputWire.Version);

public static class InputWire
{
    public const int HeaderSize = 24;
    public const byte Version = 1;
    public const int MaxTextBytes = 1024;
    public const int MaxFrameSize = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(in InputEvent ev, string? unicodeText = null)
    {
        if (ev.Kind is < InputEventKind.MouseRel or > InputEventKind.ReleaseAll)
            throw new InvalidDataException($"Unsupported input event kind: {(byte)ev.Kind}");

        byte version = ev.Version == 0 ? Version : ev.Version;
        if (version != Version)
            throw new InvalidDataException($"Unsupported input wire version: {version}");

        byte[]? utf8 = null;
        ushort hidOrLen = ev.HidUsage;

        if (ev.Kind == InputEventKind.UnicodeText)
        {
            if (string.IsNullOrEmpty(unicodeText))
                throw new InvalidDataException("UnicodeText event requires non-empty UTF-8 text.");
            utf8 = StrictUtf8.GetBytes(unicodeText);
            if (utf8.Length is 0 or > MaxTextBytes)
                throw new InvalidDataException($"UnicodeText UTF-8 payload must be 1..{MaxTextBytes} bytes.");
            hidOrLen = (ushort)utf8.Length;
        }
        else
        {
            if (!string.IsNullOrEmpty(unicodeText))
                throw new InvalidDataException("Non-text input event must not include UTF-8 text.");
            if (ev.Kind is InputEventKind.EdgeEnter or InputEventKind.EdgeExit && ev.Flags > (ushort)ScreenEdge.Bottom)
                throw new InvalidDataException($"Invalid screen edge: {ev.Flags}");
        }

        int total = HeaderSize + (utf8?.Length ?? 0);
        if (total > MaxFrameSize)
            throw new InvalidDataException("Input wire frame exceeds maximum length.");

        byte[] buffer = new byte[total];
        buffer[0] = version;
        buffer[1] = (byte)ev.Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), ev.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), hidOrLen);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), (ushort)ev.Modifiers);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), ev.Dx);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(12, 4), ev.Dy);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(16, 8), ev.EventTimeUs);

        if (utf8 is not null)
            utf8.CopyTo(buffer.AsSpan(HeaderSize));

        return buffer;
    }

    public static (InputEvent Event, string? UnicodeText) Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < HeaderSize or > MaxFrameSize)
            throw new InvalidDataException("Invalid input wire payload length.");

        byte version = payload[0];
        if (version != Version)
            throw new InvalidDataException($"Unsupported input wire version: {version}");

        byte rawKind = payload[1];
        if (rawKind is < (byte)InputEventKind.MouseRel or > (byte)InputEventKind.ReleaseAll)
            throw new InvalidDataException($"Unsupported input event kind: {rawKind}");

        var kind = (InputEventKind)rawKind;
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2));
        ushort hidUsage = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
        var modifiers = (InputModifiers)BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6, 2));
        int dx = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        int dy = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(12, 4));
        ulong ts = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(16, 8));

        string? text = null;
        if (kind == InputEventKind.UnicodeText)
        {
            if (hidUsage is 0 or > MaxTextBytes)
                throw new InvalidDataException("Invalid UnicodeText payload length.");
            if (payload.Length != HeaderSize + hidUsage)
                throw new InvalidDataException("Input wire length mismatch for UnicodeText.");
            try
            {
                text = StrictUtf8.GetString(payload.Slice(HeaderSize, hidUsage));
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid UTF-8 in UnicodeText input frame.", ex);
            }
        }
        else
        {
            if (payload.Length != HeaderSize)
                throw new InvalidDataException("Unexpected trailing bytes on fixed 24-byte input frame.");
            if (kind is InputEventKind.EdgeEnter or InputEventKind.EdgeExit && flags > (ushort)ScreenEdge.Bottom)
                throw new InvalidDataException($"Invalid screen edge: {flags}");
        }

        return (new InputEvent(kind, flags, hidUsage, modifiers, dx, dy, ts, version), text);
    }
}
