using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.INPUT;
using static TerraFX.Interop.Windows.KEYBDINPUT;
using static TerraFX.Interop.Windows.MOUSEEVENTF;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Capture.Windows;

/// <summary>
/// Zero-allocation Win32 SendInput injector for normalized virtual-desktop mouse coordinates
/// and layout-independent hardware keyboard scan codes.
/// </summary>
[SupportedOSPlatform("windows6.1")]
public sealed unsafe class Win32InputInjector : IInputInjector
{
    private double _offsetX;
    private double _offsetY;
    private double _scaleX = 1.0;
    private double _scaleY = 1.0;

    /// <summary>
    /// Maps normalized 0..65535 coordinates of the active monitor into the exact sub-rectangle
    /// of Windows' combined multi-monitor virtual desktop (SM_XVIRTUALSCREEN..SM_CXVIRTUALSCREEN).
    /// </summary>
    public void SetActiveMonitorBounds(
        int monLeft, int monTop, int monWidth, int monHeight,
        int virtLeft, int virtTop, int virtWidth, int virtHeight)
    {
        if (virtWidth <= 0 || virtHeight <= 0 || monWidth <= 0 || monHeight <= 0) return;
        _offsetX = (double)(monLeft - virtLeft) / virtWidth;
        _offsetY = (double)(monTop - virtTop) / virtHeight;
        _scaleX = (double)monWidth / virtWidth;
        _scaleY = (double)monHeight / virtHeight;
    }

    private (int Dx, int Dy) MapToVirtualDesktop(ushort normalizedX, ushort normalizedY)
    {
        double vx = (_offsetX + (normalizedX / 65535.0) * _scaleX) * 65535.0;
        double vy = (_offsetY + (normalizedY / 65535.0) * _scaleY) * 65535.0;
        return ((int)Math.Clamp(Math.Round(vx), 0, 65535), (int)Math.Clamp(Math.Round(vy), 0, 65535));
    }

    public void InjectMouseMove(in MouseMovePayload payload)
    {
        var (dx, dy) = MapToVirtualDesktop(payload.NormalizedX, payload.NormalizedY);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            Anonymous = new _Anonymous_e__Union
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    mouseData = 0,
                    time = 0,
                    dwExtraInfo = 0
                }
            }
        };

        SendInput(1, &input, Unsafe.SizeOf<INPUT>());
    }

    public void InjectMouseButton(in MouseButtonPayload payload)
    {
        bool isDown = payload.IsDown != 0;
        uint mouseData = 0;
        uint buttonFlag = payload.Button switch
        {
            MouseButtonId.Left => (uint)(isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP),
            MouseButtonId.Right => (uint)(isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP),
            MouseButtonId.Middle => (uint)(isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP),
            MouseButtonId.X1 => SetXButton(isDown, 1, out mouseData),
            MouseButtonId.X2 => SetXButton(isDown, 2, out mouseData),
            _ => 0u
        };

        if (buttonFlag == 0) return;

        var (dx, dy) = MapToVirtualDesktop(payload.NormalizedX, payload.NormalizedY);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            Anonymous = new _Anonymous_e__Union
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | buttonFlag,
                    mouseData = mouseData,
                    time = 0,
                    dwExtraInfo = 0
                }
            }
        };

        SendInput(1, &input, Unsafe.SizeOf<INPUT>());
    }

    public void InjectMouseWheel(in MouseWheelPayload payload)
    {
        if (payload.DeltaY != 0)
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                Anonymous = new _Anonymous_e__Union
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_WHEEL,
                        mouseData = unchecked((uint)(int)payload.DeltaY),
                        time = 0,
                        dwExtraInfo = 0
                    }
                }
            };
            SendInput(1, &input, Unsafe.SizeOf<INPUT>());
        }

        if (payload.DeltaX != 0)
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                Anonymous = new _Anonymous_e__Union
                {
                    mi = new MOUSEINPUT
                    {
                        dwFlags = MOUSEEVENTF_HWHEEL,
                        mouseData = unchecked((uint)(int)payload.DeltaX),
                        time = 0,
                        dwExtraInfo = 0
                    }
                }
            };
            SendInput(1, &input, Unsafe.SizeOf<INPUT>());
        }
    }

    public void InjectKey(in KeyEventPayload payload)
    {
        uint flags = KEYEVENTF_SCANCODE;
        if (payload.IsDown == 0) flags |= KEYEVENTF_KEYUP;
        if (payload.IsExtended != 0) flags |= KEYEVENTF_EXTENDEDKEY;

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            Anonymous = new _Anonymous_e__Union
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = payload.ScanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = 0
                }
            }
        };

        SendInput(1, &input, Unsafe.SizeOf<INPUT>());
    }

    private static uint SetXButton(bool isDown, uint xButton, out uint mouseData)
    {
        mouseData = xButton;
        return (uint)(isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP);
    }

    public void Dispose()
    {
        // Stateless Win32 API wrapper.
    }
}
