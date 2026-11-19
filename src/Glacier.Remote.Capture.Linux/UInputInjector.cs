using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Dependency-free Linux /dev/uinput raw input injector using source-generated [LibraryImport] P/Invokes.
/// Creates TWO separate virtual devices (Pointer + Keyboard) so libinput/Mutter on Wayland classifies
/// each cleanly as ID_INPUT_TABLET/MOUSE and ID_INPUT_KEYBOARD.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe partial class UInputInjector : IInputInjector
{
    private const int O_WRONLY = 0x0001;
    private const int O_NONBLOCK = 0x0800;

    private const ushort EV_SYN = 0x00;
    private const ushort EV_KEY = 0x01;
    private const ushort EV_REL = 0x02;
    private const ushort EV_ABS = 0x03;

    private const ushort SYN_REPORT = 0;
    private const ushort ABS_X = 0x00;
    private const ushort ABS_Y = 0x01;
    private const ushort REL_WHEEL = 0x08;
    private const ushort REL_HWHEEL = 0x06;

    private const ushort BTN_LEFT = 0x110;
    private const ushort BTN_RIGHT = 0x111;
    private const ushort BTN_MIDDLE = 0x112;
    private const ushort BTN_SIDE = 0x113;
    private const ushort BTN_EXTRA = 0x114;

    private const nuint UI_SET_EVBIT = 0x40045564;
    private const nuint UI_SET_KEYBIT = 0x40045565;
    private const nuint UI_SET_RELBIT = 0x40045566;
    private const nuint UI_SET_ABSBIT = 0x40045567;
    private const nuint UI_DEV_SETUP = 0x405C5503;
    private const nuint UI_ABS_SETUP = 0x401C5504;
    private const nuint UI_DEV_CREATE = 0x5501;
    private const nuint UI_DEV_DESTROY = 0x5502;

    private const ushort BUS_VIRTUAL = 0x06;

    [StructLayout(LayoutKind.Sequential)]
    private struct InputId
    {
        public ushort BusType;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UInputSetup
    {
        public InputId Id;
        public fixed byte Name[80];
        public uint FfEffectsMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputAbsInfo
    {
        public int Value;
        public int Minimum;
        public int Maximum;
        public int Fuzz;
        public int Flat;
        public int Resolution;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UInputAbsSetup
    {
        public ushort Code;
        public InputAbsInfo AbsInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent
    {
        public nint TvSec;
        public nint TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlInt(int fd, nuint request, int arg);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlPtr(int fd, nuint request, void* arg);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlNoArg(int fd, nuint request);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(int fd, void* buf, nuint count);

    private int _mouseFd = -1;
    private int _kbdFd = -1;
    private double _absOffsetX;
    private double _absOffsetY;
    private double _absScaleX = 1.0;
    private double _absScaleY = 1.0;
    private bool _disposed;

    /// <summary>
    /// Restricts normalized 0..65535 pointer coordinates to the active monitor's sub-rectangle
    /// inside a multi-monitor virtual desktop so mouse clicks hit pixel-accurate on Monitor 1, 2, etc.
    /// </summary>
    public void SetActiveMonitorBounds(MonitorRect activeMonitor, MonitorRect combinedDesktop)
    {
        if (combinedDesktop.Width <= 0 || combinedDesktop.Height <= 0) return;
        _absOffsetX = (double)(activeMonitor.X - combinedDesktop.X) / combinedDesktop.Width;
        _absOffsetY = (double)(activeMonitor.Y - combinedDesktop.Y) / combinedDesktop.Height;
        _absScaleX = (double)activeMonitor.Width / combinedDesktop.Width;
        _absScaleY = (double)activeMonitor.Height / combinedDesktop.Height;
    }

    private (int AbsX, int AbsY) MapToVirtualDesktop(ushort normalizedX, ushort normalizedY)
    {
        double vx = (_absOffsetX + (normalizedX / 65535.0) * _absScaleX) * 65535.0;
        double vy = (_absOffsetY + (normalizedY / 65535.0) * _absScaleY) * 65535.0;
        return ((int)Math.Clamp(Math.Round(vx), 0, 65535), (int)Math.Clamp(Math.Round(vy), 0, 65535));
    }

    public UInputInjector()
    {
        _mouseFd = CreatePointerDevice();
        try
        {
            _kbdFd = CreateKeyboardDevice();
        }
        catch
        {
            DestroyDevice(ref _mouseFd);
            throw;
        }
    }

    private static int CreatePointerDevice()
    {
        int fd = Open("/dev/uinput", O_WRONLY | O_NONBLOCK);
        if (fd < 0)
        {
            throw new IOException($"Failed to open /dev/uinput (errno={Marshal.GetLastPInvokeError()}). Ensure uinput module is loaded and permissions are granted.");
        }

        IoctlInt(fd, UI_SET_EVBIT, EV_KEY);
        IoctlInt(fd, UI_SET_EVBIT, EV_REL);
        IoctlInt(fd, UI_SET_EVBIT, EV_ABS);

        IoctlInt(fd, UI_SET_KEYBIT, BTN_LEFT);
        IoctlInt(fd, UI_SET_KEYBIT, BTN_RIGHT);
        IoctlInt(fd, UI_SET_KEYBIT, BTN_MIDDLE);
        IoctlInt(fd, UI_SET_KEYBIT, BTN_SIDE);
        IoctlInt(fd, UI_SET_KEYBIT, BTN_EXTRA);

        IoctlInt(fd, UI_SET_RELBIT, REL_WHEEL);
        IoctlInt(fd, UI_SET_RELBIT, REL_HWHEEL);

        IoctlInt(fd, UI_SET_ABSBIT, ABS_X);
        IoctlInt(fd, UI_SET_ABSBIT, ABS_Y);

        var absX = new UInputAbsSetup { Code = ABS_X, AbsInfo = new InputAbsInfo { Minimum = 0, Maximum = 65535 } };
        var absY = new UInputAbsSetup { Code = ABS_Y, AbsInfo = new InputAbsInfo { Minimum = 0, Maximum = 65535 } };
        IoctlPtr(fd, UI_ABS_SETUP, &absX);
        IoctlPtr(fd, UI_ABS_SETUP, &absY);

        var setup = new UInputSetup
        {
            Id = new InputId { BusType = BUS_VIRTUAL, Vendor = 0x474C, Product = 0x524D, Version = 1 }
        };
        WriteName(&setup, "Glacier.Remote Virtual Pointer\0"u8);

        IoctlPtr(fd, UI_DEV_SETUP, &setup);
        IoctlNoArg(fd, UI_DEV_CREATE);
        return fd;
    }

    private static int CreateKeyboardDevice()
    {
        int fd = Open("/dev/uinput", O_WRONLY | O_NONBLOCK);
        if (fd < 0)
        {
            throw new IOException($"Failed to open /dev/uinput for keyboard (errno={Marshal.GetLastPInvokeError()}).");
        }

        IoctlInt(fd, UI_SET_EVBIT, EV_KEY);
        for (int key = 1; key <= 248; key++)
        {
            IoctlInt(fd, UI_SET_KEYBIT, key);
        }

        var setup = new UInputSetup
        {
            Id = new InputId { BusType = BUS_VIRTUAL, Vendor = 0x474C, Product = 0x524E, Version = 1 }
        };
        WriteName(&setup, "Glacier.Remote Virtual Keyboard\0"u8);

        IoctlPtr(fd, UI_DEV_SETUP, &setup);
        IoctlNoArg(fd, UI_DEV_CREATE);
        return fd;
    }

    private static void WriteName(UInputSetup* setup, ReadOnlySpan<byte> utf8NullTerminated)
    {
        int len = Math.Min(utf8NullTerminated.Length, 80);
        for (int i = 0; i < len; i++)
        {
            setup->Name[i] = utf8NullTerminated[i];
        }
    }

    public void InjectMouseMove(in MouseMovePayload payload)
    {
        var (ax, ay) = MapToVirtualDesktop(payload.NormalizedX, payload.NormalizedY);
        Emit(_mouseFd, EV_ABS, ABS_X, ax);
        Emit(_mouseFd, EV_ABS, ABS_Y, ay);
        Emit(_mouseFd, EV_SYN, SYN_REPORT, 0);
    }

    public void InjectMouseButton(in MouseButtonPayload payload)
    {
        ushort btn = payload.Button switch
        {
            MouseButtonId.Left => BTN_LEFT,
            MouseButtonId.Right => BTN_RIGHT,
            MouseButtonId.Middle => BTN_MIDDLE,
            MouseButtonId.X1 => BTN_SIDE,
            MouseButtonId.X2 => BTN_EXTRA,
            _ => 0
        };
        if (btn == 0) return;

        var (ax, ay) = MapToVirtualDesktop(payload.NormalizedX, payload.NormalizedY);
        Emit(_mouseFd, EV_ABS, ABS_X, ax);
        Emit(_mouseFd, EV_ABS, ABS_Y, ay);
        Emit(_mouseFd, EV_KEY, btn, payload.IsDown != 0 ? 1 : 0);
        Emit(_mouseFd, EV_SYN, SYN_REPORT, 0);
    }

    public void InjectMouseWheel(in MouseWheelPayload payload)
    {
        if (payload.DeltaY != 0)
        {
            Emit(_mouseFd, EV_REL, REL_WHEEL, payload.DeltaY / 120);
        }
        if (payload.DeltaX != 0)
        {
            Emit(_mouseFd, EV_REL, REL_HWHEEL, payload.DeltaX / 120);
        }
        Emit(_mouseFd, EV_SYN, SYN_REPORT, 0);
    }

    public void InjectKey(in KeyEventPayload payload)
    {
        ushort linuxKeyCode = MapWindowsScanCodeToLinuxEvdev(payload.ScanCode, payload.IsExtended != 0);
        if (linuxKeyCode == 0) return;

        Emit(_kbdFd, EV_KEY, linuxKeyCode, payload.IsDown != 0 ? 1 : 0);
        Emit(_kbdFd, EV_SYN, SYN_REPORT, 0);
    }

    private static ushort MapWindowsScanCodeToLinuxEvdev(ushort scanCode, bool isExtended)
    {
        if (isExtended)
        {
            return scanCode switch
            {
                0x1C => 96,  // KEY_KPENTER
                0x1D => 97,  // KEY_RIGHTCTRL
                0x35 => 98,  // KEY_KPSLASH
                0x37 => 99,  // KEY_SYSRQ (PrintScreen)
                0x38 => 100, // KEY_RIGHTALT
                0x47 => 102, // KEY_HOME
                0x48 => 103, // KEY_UP
                0x49 => 104, // KEY_PAGEUP
                0x4B => 105, // KEY_LEFT
                0x4D => 106, // KEY_RIGHT
                0x4F => 107, // KEY_END
                0x50 => 108, // KEY_DOWN
                0x51 => 109, // KEY_PAGEDOWN
                0x52 => 110, // KEY_INSERT
                0x53 => 111, // KEY_DELETE
                0x5B => 125, // KEY_LEFTMETA (Super/Win)
                0x5C => 126, // KEY_RIGHTMETA
                0x5D => 127, // KEY_COMPOSE (Menu)
                _ => scanCode
            };
        }

        // Standard PS/2 Set 1 scan codes (0x01..0x58) map 1:1 to Linux evdev KEY_* codes
        return scanCode;
    }

    private static void Emit(int fd, ushort type, ushort code, int value)
    {
        if (fd < 0) return;
        var ev = new InputEvent { Type = type, Code = code, Value = value };
        Write(fd, &ev, (nuint)sizeof(InputEvent));
    }

    private static void DestroyDevice(ref int fd)
    {
        if (fd >= 0)
        {
            IoctlNoArg(fd, UI_DEV_DESTROY);
            Close(fd);
            fd = -1;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DestroyDevice(ref _kbdFd);
        DestroyDevice(ref _mouseFd);
    }
}
