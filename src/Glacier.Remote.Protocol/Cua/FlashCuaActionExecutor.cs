namespace Glacier.Remote.Protocol.Cua;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;

/// <summary>
/// Options controlling coordinate normalization and timing for <see cref="FlashCuaActionExecutor"/>.
/// </summary>
public sealed class FlashCuaExecutorOptions
{
    /// <summary>Coordinate space width for incoming FlashCUA actions (1000 for normalized 0..1000, or screen width in pixels).</summary>
    public int CoordinateWidth { get; init; } = 1000;

    /// <summary>Coordinate space height for incoming FlashCUA actions (1000 for normalized 0..1000, or screen height in pixels).</summary>
    public int CoordinateHeight { get; init; } = 1000;

    /// <summary>Mouse wheel notch delta per scroll unit (standard Win32 WHEEL_DELTA = 120).</summary>
    public short WheelDeltaPerUnit { get; init; } = 120;

    /// <summary>Maximum allowed wait duration in milliseconds per <c>«wait!N»</c> action.</summary>
    public int MaxWaitMs { get; init; } = 10_000;

    /// <summary>Optional custom delay callback for tests or deterministic simulation.</summary>
    public Func<int, CancellationToken, Task>? DelayAsync { get; init; }
}

/// <summary>
/// Executes parsed <see cref="FlashCuaRilAction"/> commands against any <see cref="IInputInjector"/>
/// (Win32 SendInput, Linux /dev/uinput, or test doubles).
/// </summary>
public sealed class FlashCuaActionExecutor
{
    private readonly IInputInjector _injector;
    private readonly FlashCuaExecutorOptions _options;

    public FlashCuaActionExecutor(IInputInjector injector, FlashCuaExecutorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(injector);
        _injector = injector;
        _options = options ?? new FlashCuaExecutorOptions();
    }

    public async Task ExecuteAsync(FlashCuaRilAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        switch (action.Kind)
        {
            case FlashCuaActionKind.Move:
            {
                var (nx, ny) = Normalize(action.X, action.Y);
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = nx, NormalizedY = ny });
                break;
            }
            case FlashCuaActionKind.Click:
            {
                var (nx, ny) = Normalize(action.X, action.Y);
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = nx, NormalizedY = ny });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 1, NormalizedX = nx, NormalizedY = ny });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 0, NormalizedX = nx, NormalizedY = ny });
                break;
            }
            case FlashCuaActionKind.DoubleClick:
            {
                var (nx, ny) = Normalize(action.X, action.Y);
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = nx, NormalizedY = ny });
                for (int i = 0; i < 2; i++)
                {
                    _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 1, NormalizedX = nx, NormalizedY = ny });
                    _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 0, NormalizedX = nx, NormalizedY = ny });
                }
                break;
            }
            case FlashCuaActionKind.RightClick:
            {
                var (nx, ny) = Normalize(action.X, action.Y);
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = nx, NormalizedY = ny });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Right, IsDown = 1, NormalizedX = nx, NormalizedY = ny });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Right, IsDown = 0, NormalizedX = nx, NormalizedY = ny });
                break;
            }
            case FlashCuaActionKind.Drag:
            {
                var (x1, y1) = Normalize(action.X, action.Y);
                var (x2, y2) = Normalize(action.X2, action.Y2);
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = x1, NormalizedY = y1 });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 1, NormalizedX = x1, NormalizedY = y1 });
                _injector.InjectMouseMove(new MouseMovePayload { NormalizedX = x2, NormalizedY = y2 });
                _injector.InjectMouseButton(new MouseButtonPayload { Button = MouseButtonId.Left, IsDown = 0, NormalizedX = x2, NormalizedY = y2 });
                break;
            }
            case FlashCuaActionKind.Scroll:
            {
                short mag = (short)Math.Clamp(action.Amount * _options.WheelDeltaPerUnit, short.MinValue, short.MaxValue);
                MouseWheelPayload wheel = action.ScrollDirection switch
                {
                    FlashCuaScrollDirection.Up => new MouseWheelPayload { DeltaY = mag },
                    FlashCuaScrollDirection.Down => new MouseWheelPayload { DeltaY = (short)-mag },
                    FlashCuaScrollDirection.Right => new MouseWheelPayload { DeltaX = mag },
                    FlashCuaScrollDirection.Left => new MouseWheelPayload { DeltaX = (short)-mag },
                    _ => default
                };
                _injector.InjectMouseWheel(wheel);
                break;
            }
            case FlashCuaActionKind.Key:
            {
                TapKey(action.Text ?? string.Empty);
                break;
            }
            case FlashCuaActionKind.Hotkey:
            {
                IReadOnlyList<string> keys = action.Keys ?? [];
                var resolved = new List<(ushort ScanCode, bool IsExtended, bool Shift)>(keys.Count);
                foreach (string k in keys)
                {
                    if (!TryMapKeyToScanCode(k, out ushort sc, out bool ext, out bool needShift))
                        throw new NotSupportedException($"Unsupported FlashCUA hotkey token '{k}'.");
                    resolved.Add((sc, ext, needShift));
                }

                for (int i = 0; i < resolved.Count; i++)
                    _injector.InjectKey(new KeyEventPayload { ScanCode = resolved[i].ScanCode, IsDown = 1, IsExtended = resolved[i].IsExtended ? (byte)1 : (byte)0 });
                for (int i = resolved.Count - 1; i >= 0; i--)
                    _injector.InjectKey(new KeyEventPayload { ScanCode = resolved[i].ScanCode, IsDown = 0, IsExtended = resolved[i].IsExtended ? (byte)1 : (byte)0 });
                break;
            }
            case FlashCuaActionKind.Type:
            {
                string text = action.Text ?? string.Empty;
                foreach (char ch in text)
                {
                    if (!TryMapCharToScanCode(ch, out ushort sc, out bool shift))
                        continue;
                    if (shift)
                        _injector.InjectKey(new KeyEventPayload { ScanCode = 0x2A, IsDown = 1 });
                    _injector.InjectKey(new KeyEventPayload { ScanCode = sc, IsDown = 1 });
                    _injector.InjectKey(new KeyEventPayload { ScanCode = sc, IsDown = 0 });
                    if (shift)
                        _injector.InjectKey(new KeyEventPayload { ScanCode = 0x2A, IsDown = 0 });
                }
                break;
            }
            case FlashCuaActionKind.Wait:
            {
                int ms = Math.Clamp(action.Amount, 0, _options.MaxWaitMs);
                if (ms > 0)
                {
                    if (_options.DelayAsync is not null)
                        await _options.DelayAsync(ms, cancellationToken).ConfigureAwait(false);
                    else
                        await Task.Delay(ms, cancellationToken).ConfigureAwait(false);
                }
                break;
            }
            case FlashCuaActionKind.Done:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action.Kind, "Unsupported FlashCUA action kind.");
        }
    }

    public (ushort NormalizedX, ushort NormalizedY) Normalize(int x, int y)
    {
        double w = Math.Max(1, _options.CoordinateWidth);
        double h = Math.Max(1, _options.CoordinateHeight);
        double nx = Math.Clamp(x / w, 0.0, 1.0) * ushort.MaxValue;
        double ny = Math.Clamp(y / h, 0.0, 1.0) * ushort.MaxValue;
        return ((ushort)Math.Round(nx), (ushort)Math.Round(ny));
    }

    private void TapKey(string keyName)
    {
        if (!TryMapKeyToScanCode(keyName, out ushort sc, out bool ext, out bool needShift))
            throw new NotSupportedException($"Unsupported FlashCUA key token '{keyName}'.");

        byte extByte = ext ? (byte)1 : (byte)0;
        if (needShift)
            _injector.InjectKey(new KeyEventPayload { ScanCode = 0x2A, IsDown = 1 });
        _injector.InjectKey(new KeyEventPayload { ScanCode = sc, IsDown = 1, IsExtended = extByte });
        _injector.InjectKey(new KeyEventPayload { ScanCode = sc, IsDown = 0, IsExtended = extByte });
        if (needShift)
            _injector.InjectKey(new KeyEventPayload { ScanCode = 0x2A, IsDown = 0 });
    }

    public static bool TryMapKeyToScanCode(string keyName, out ushort scanCode, out bool isExtended, out bool needsShift)
    {
        scanCode = 0;
        isExtended = false;
        needsShift = false;

        if (string.IsNullOrEmpty(keyName))
            return false;

        if (keyName.Length == 1)
            return TryMapCharToScanCode(keyName[0], out scanCode, out needsShift);

        switch (keyName.ToLowerInvariant())
        {
            case "esc":
            case "escape": scanCode = 0x01; return true;
            case "backspace":
            case "bs": scanCode = 0x0E; return true;
            case "tab": scanCode = 0x0F; return true;
            case "enter":
            case "return": scanCode = 0x1C; return true;
            case "ctrl":
            case "control":
            case "lctrl": scanCode = 0x1D; return true;
            case "rctrl": scanCode = 0x1D; isExtended = true; return true;
            case "shift":
            case "lshift": scanCode = 0x2A; return true;
            case "rshift": scanCode = 0x36; return true;
            case "alt":
            case "lalt": scanCode = 0x38; return true;
            case "ralt": scanCode = 0x38; isExtended = true; return true;
            case "space": scanCode = 0x39; return true;
            case "win":
            case "super":
            case "meta": scanCode = 0x5B; isExtended = true; return true;
            case "up": scanCode = 0x48; isExtended = true; return true;
            case "down": scanCode = 0x50; isExtended = true; return true;
            case "left": scanCode = 0x4B; isExtended = true; return true;
            case "right": scanCode = 0x4D; isExtended = true; return true;
            case "home": scanCode = 0x47; isExtended = true; return true;
            case "end": scanCode = 0x4F; isExtended = true; return true;
            case "pageup":
            case "pgup": scanCode = 0x49; isExtended = true; return true;
            case "pagedown":
            case "pgdn": scanCode = 0x51; isExtended = true; return true;
            case "insert": scanCode = 0x52; isExtended = true; return true;
            case "delete":
            case "del": scanCode = 0x53; isExtended = true; return true;
            case "f1": scanCode = 0x3B; return true;
            case "f2": scanCode = 0x3C; return true;
            case "f3": scanCode = 0x3D; return true;
            case "f4": scanCode = 0x3E; return true;
            case "f5": scanCode = 0x3F; return true;
            case "f6": scanCode = 0x40; return true;
            case "f7": scanCode = 0x41; return true;
            case "f8": scanCode = 0x42; return true;
            case "f9": scanCode = 0x43; return true;
            case "f10": scanCode = 0x44; return true;
            case "f11": scanCode = 0x57; return true;
            case "f12": scanCode = 0x58; return true;
            default: return false;
        }
    }

    public static bool TryMapCharToScanCode(char ch, out ushort scanCode, out bool needsShift)
    {
        needsShift = false;
        if (ch is >= 'A' and <= 'Z')
        {
            needsShift = true;
            ch = (char)(ch + 32);
        }

        scanCode = ch switch
        {
            'a' => 0x1E, 'b' => 0x30, 'c' => 0x2E, 'd' => 0x20, 'e' => 0x12,
            'f' => 0x21, 'g' => 0x22, 'h' => 0x23, 'i' => 0x17, 'j' => 0x24,
            'k' => 0x25, 'l' => 0x26, 'm' => 0x32, 'n' => 0x31, 'o' => 0x18,
            'p' => 0x19, 'q' => 0x10, 'r' => 0x13, 's' => 0x1F, 't' => 0x14,
            'u' => 0x16, 'v' => 0x2F, 'w' => 0x11, 'x' => 0x2D, 'y' => 0x15,
            'z' => 0x2C,
            '1' => 0x02, '2' => 0x03, '3' => 0x04, '4' => 0x05, '5' => 0x06,
            '6' => 0x07, '7' => 0x08, '8' => 0x09, '9' => 0x0A, '0' => 0x0B,
            '-' => 0x0C, '=' => 0x0D, '[' => 0x1A, ']' => 0x1B, ';' => 0x27,
            '\'' => 0x28, '`' => 0x29, '\\' => 0x2B, ',' => 0x33, '.' => 0x34,
            '/' => 0x35, ' ' => 0x39,
            _ => 0
        };
        if (scanCode != 0)
            return true;

        needsShift = true;
        scanCode = ch switch
        {
            '!' => 0x02, '@' => 0x03, '#' => 0x04, '$' => 0x05, '%' => 0x06,
            '^' => 0x07, '&' => 0x08, '*' => 0x09, '(' => 0x0A, ')' => 0x0B,
            '_' => 0x0C, '+' => 0x0D, '{' => 0x1A, '}' => 0x1B, ':' => 0x27,
            '"' => 0x28, '~' => 0x29, '|' => 0x2B, '<' => 0x33, '>' => 0x34,
            '?' => 0x35,
            _ => 0
        };
        return scanCode != 0;
    }
}
