using System.Runtime.InteropServices;

namespace Glacier.Remote.Protocol.Wire;

public static class ProtocolConstants
{
    public const byte Magic = 0x47; // 'G'
    public const ushort Version = 1;
    public const int DefaultDiscoveryPort = 47890;
    public const int DefaultControlPort = 47891;
    public const int DefaultVideoPort = 47892;

    /// <summary>
    /// Maximum UDP datagram payload safely below standard 1500-byte Ethernet MTU
    /// (1500 - 20 IPv4 - 8 UDP = 1472; leave headroom for VLAN/PPPoE/Wi-Fi).
    /// </summary>
    public const int MaxUdpDatagramBytes = 1400;

    /// <summary>
    /// Header size: PacketHeader (16) + VideoSliceHeader (20) = 36 bytes.
    /// </summary>
    public static readonly int PacketHeaderSize = Marshal.SizeOf<PacketHeader>();
    public static readonly int VideoSliceHeaderSize = Marshal.SizeOf<VideoSliceHeader>();
    public static readonly int MaxVideoSlicePayloadBytes = MaxUdpDatagramBytes - PacketHeaderSize - VideoSliceHeaderSize;

    public const uint DiscoveryMagic = 0x474C524D; // "GLRM"
}

public enum PacketType : byte
{
    None = 0,
    HandshakeRequest = 1,
    HandshakeResponse = 2,
    AuthChallenge = 3,
    AuthProof = 4,
    AuthResult = 5,

    VideoSlice = 10,
    RequestIdr = 11,
    CursorShape = 12,
    CursorPosition = 13,
    SwitchMonitor = 14,
    MonitorSwitched = 15,
    ClipboardText = 16,
    EncryptedVideoSlice = 17,

    MouseMove = 20,
    MouseButton = 21,
    MouseWheel = 22,
    KeyEvent = 23,

    Ping = 30,
    Pong = 31,
}

public enum VideoCodecId : byte
{
    SimdXorLz4 = 1,
    H264 = 2,
    Hevc = 3,
}

public enum HostPlatform : byte
{
    Unknown = 0,
    Windows = 1,
    Linux = 2,
    /// <summary>Reserved protocol value; macOS host/client is not implemented.</summary>
    MacOS = 3,
}

[Flags]
public enum VideoFrameFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    XorDelta = 1 << 1,
    Lz4Compressed = 1 << 2,
    Downscaled2x = 1 << 3,
}

public enum MouseButtonId : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

/// <summary>
/// 16-byte compact binary wire header read/written via MemoryMarshal with zero allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PacketHeader
{
    public byte Magic;
    public PacketType Type;
    public ushort PayloadLength;
    public uint SequenceNumber;
    public long TimestampTicks;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct AuthChallengePayload
{
    public ushort Version;
    public ushort Flags;
    public fixed byte ServerNonce[32];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct AuthProofPayload
{
    public fixed byte ClientNonce[32];
    public fixed byte ClientHmac[32];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct AuthResultPayload
{
    public byte Accepted;
    public fixed byte ServerHmac[32];
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HandshakeRequestPayload
{
    public ushort Version;
    public ushort ClientUdpPort;
    public VideoCodecId PreferredCodec;
    public byte Flags;
    public ushort MaxDatagramBytes;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HandshakeResponsePayload
{
    public ushort Version;
    public ushort HostUdpPort;
    public int Width;
    public int Height;
    public int RefreshRateHz;
    public VideoCodecId Codec;
    public byte DownscaleFactor;
    public byte MonitorCount;
    public byte ActiveMonitorIndex;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SwitchMonitorPayload
{
    public byte MonitorIndex;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MonitorSwitchedPayload
{
    public byte ActiveMonitorIndex;
    public byte MonitorCount;
    public ushort Reserved;
    public int Width;
    public int Height;
}

/// <summary>
/// 20-byte header preceding each UDP video slice payload.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct VideoSliceHeader
{
    public uint FrameId;
    public ushort PacketIndex;
    public ushort TotalPackets;
    public uint TotalPayloadBytes;
    public ushort Width;
    public ushort Height;
    public VideoFrameFlags Flags;
    public VideoCodecId Codec;
    public ushort Reserved;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct RequestIdrPayload
{
    public uint LastCompleteFrameId;
    public uint DroppedFrameId;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MouseMovePayload
{
    /// <summary>Normalized 0..65535 absolute virtual desktop X.</summary>
    public ushort NormalizedX;
    /// <summary>Normalized 0..65535 absolute virtual desktop Y.</summary>
    public ushort NormalizedY;
    public byte Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MouseButtonPayload
{
    public MouseButtonId Button;
    public byte IsDown;
    public ushort NormalizedX;
    public ushort NormalizedY;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MouseWheelPayload
{
    public short DeltaX;
    public short DeltaY;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct KeyEventPayload
{
    /// <summary>Hardware keyboard scan code (PS/2 Set 1 on Windows, translated on Linux).</summary>
    public ushort ScanCode;
    public byte IsDown;
    public byte IsExtended;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CursorPositionPayload
{
    public int X;
    public int Y;
    public byte Visible;
}

public enum CursorShapeType : byte
{
    Monochrome = 1,
    Color = 2,
    MaskedColor = 4,
}

/// <summary>
/// 12-byte header preceding variable-length DXGI pointer shape pixels over TCP control channel.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CursorShapeHeader
{
    public CursorShapeType ShapeType;
    public byte Reserved;
    public ushort Width;
    public ushort Height;
    public ushort Pitch;
    public short HotSpotX;
    public short HotSpotY;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PingPayload
{
    public long ClientTimestampTicks;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct DiscoveryBeaconHeader
{
    public uint Magic;
    public ushort ControlPort;
    public ushort VideoPort;
    public ushort Width;
    public ushort Height;
    public HostPlatform Platform;
    public byte HostNameLength;
}
