using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Glacier.Remote.App.Models;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.App.Views;

/// <summary>
/// Cross-platform Avalonia remote desktop viewer (used on Linux clients; Windows clients launch the D3D11VA/Tearing native viewer).
/// </summary>
public sealed partial class CrossPlatformViewerWindow : Window
{
    private readonly MachineEntry _machine;
    private readonly CancellationTokenSource _cts = new();
    private TcpControlChannel? _control;
    private WriteableBitmap? _bitmap;
    private int _videoWidth;
    private int _videoHeight;
    private double _latestRttMs;

    public CrossPlatformViewerWindow() : this(new MachineEntry())
    {
    }

    public CrossPlatformViewerWindow(MachineEntry machine)
    {
        InitializeComponent();
        _machine = machine;
        Title = $"Glacier.Remote — {machine.Name} ({machine.EndpointText})";

        Opened += (_, _) => _ = Task.Run(() => RunSessionAsync(_cts.Token));
        Closed += (_, _) => _cts.Cancel();
        KeyDown += OnViewerKeyDown;
        KeyUp += OnViewerKeyUp;
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        try
        {
            IPAddress targetIp;
            if (!IPAddress.TryParse(_machine.Host, out targetIp!))
            {
                var addrs = await Dns.GetHostAddressesAsync(_machine.Host, ct);
                targetIp = addrs.First(a => a.AddressFamily == AddressFamily.InterNetwork);
            }

            using var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udpSocket.ReceiveBufferSize = 8 * 1024 * 1024;
            udpSocket.Bind(new IPEndPoint(IPAddress.Any, 0));
            ushort localUdpPort = (ushort)((IPEndPoint)udpSocket.LocalEndPoint!).Port;

            var tcpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await tcpSocket.ConnectAsync(new IPEndPoint(targetIp, _machine.Port), ct);
            await using var control = new TcpControlChannel(tcpSocket);
            _control = control;

            await control.SendAsync(PacketType.HandshakeRequest, new HandshakeRequestPayload
            {
                Version = ProtocolConstants.Version,
                ClientUdpPort = localUdpPort,
                PreferredCodec = VideoCodecId.SimdXorLz4,
                Flags = 0,
                MaxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes
            }, cancellationToken: ct);

            var (_, hs) = await control.ReceiveExactAsync<HandshakeResponsePayload>(PacketType.HandshakeResponse, ct);
            _videoWidth = hs.Width;
            _videoHeight = hs.Height;

            // Outbound UDP punch for stateful firewalls
            byte[] punch = new byte[ProtocolConstants.PacketHeaderSize];
            PacketCodec.WriteRawPacket(punch, PacketType.Ping, 0, Stopwatch.GetTimestamp(), ReadOnlySpan<byte>.Empty);
            udpSocket.SendTo(punch, SocketFlags.None, new IPEndPoint(targetIp, hs.HostUdpPort));

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _bitmap = new WriteableBitmap(
                    new PixelSize(hs.Width, hs.Height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Opaque);
                FrameImage.Source = _bitmap;
                StatusOverlay.IsVisible = false;
            });

            var ctrlRead = Task.Run(async () =>
            {
                try
                {
                    await control.ReadLoopAsync((hdr, payload) =>
                    {
                        if (hdr.Type == PacketType.Pong && PacketCodec.TryReadPayload<PingPayload>(payload, out var pong))
                        {
                            double rtt = (Stopwatch.GetTimestamp() - pong.ClientTimestampTicks) * 1000.0 / Stopwatch.Frequency;
                            Volatile.Write(ref _latestRttMs, rtt);
                        }
                    }, ct);
                }
                catch { }
            }, ct);

            var pingLoop = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await control.SendAsync(PacketType.Ping, new PingPayload { ClientTimestampTicks = Stopwatch.GetTimestamp() }, cancellationToken: ct);
                        await Task.Delay(1000, ct);
                    }
                    catch { break; }
                }
            }, ct);

            using var reassembler = new UdpFrameReassembler(slotCount: 4);
            using var decoder = new SimdXorLz4Decoder();
            byte[] dgBuf = new byte[2048];
            byte[] frameBuf = new byte[hs.Width * hs.Height * 4];
            EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
            udpSocket.ReceiveTimeout = 500;

            long statsStart = Stopwatch.GetTimestamp();
            long framesInWin = 0;
            long bytesInWin = 0;
            long lastIdrTicks = 0;
            uint lastFrameId = 0;

            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = udpSocket.ReceiveFrom(dgBuf, ref remoteEp); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { continue; }
                catch { break; }

                bytesInWin += n;
                var st = reassembler.ProcessDatagram(dgBuf.AsSpan(0, n), out var frame);
                if (st == ReassembleStatus.FrameComplete)
                {
                    lastFrameId = frame.FrameId;
                    if (decoder.Decode(frame.Payload, frame.Flags, frame.Width, frame.Height, frameBuf))
                    {
                        framesInWin++;
                        BlitToBitmap(frameBuf);
                    }
                }

                if (reassembler.NeedsIdrRequest)
                {
                    reassembler.ClearIdrRequest();
                    long now = Stopwatch.GetTimestamp();
                    if (now - lastIdrTicks >= Stopwatch.Frequency * 4 / 10)
                    {
                        lastIdrTicks = now;
                        _ = control.SendAsync(PacketType.RequestIdr, new RequestIdrPayload
                        {
                            LastCompleteFrameId = lastFrameId,
                            DroppedFrameId = reassembler.LastDroppedFrameId
                        }, cancellationToken: ct);
                    }
                }

                long elapsed = Stopwatch.GetTimestamp() - statsStart;
                if (elapsed >= Stopwatch.Frequency / 2)
                {
                    double sec = (double)elapsed / Stopwatch.Frequency;
                    double fps = framesInWin / sec;
                    double mbps = (bytesInWin * 8.0) / (sec * 1_000_000.0);
                    double rtt = Volatile.Read(ref _latestRttMs);
                    string title = $"Glacier.Remote [Linux | LZ4+XOR] — {_machine.Name} ({hs.Width}x{hs.Height}) | {fps:F1} FPS | {rtt:F2} ms RTT | {mbps:F2} Mbps | Drops: {reassembler.TotalFramesDropped}";
                    Dispatcher.UIThread.Post(() => Title = title);
                    statsStart = Stopwatch.GetTimestamp();
                    framesInWin = 0;
                    bytesInWin = 0;
                }
            }

            await Task.WhenAll(ctrlRead, pingLoop);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                StatusOverlay.Text = $"Disconnected: {ex.Message}";
                StatusOverlay.IsVisible = true;
            });
        }
        finally
        {
            _control = null;
        }
    }

    private void BlitToBitmap(byte[] bgra)
    {
        var bmp = _bitmap;
        if (bmp is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            using var fb = bmp.Lock();
            int len = Math.Min(bgra.Length, fb.RowBytes * fb.Size.Height);
            Marshal.Copy(bgra, 0, fb.Address, len);
            FrameImage.InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private (ushort X, ushort Y) NormalizePointer(PointerEventArgs e)
    {
        var pos = e.GetPosition(FrameImage);
        double w = Math.Max(1, FrameImage.Bounds.Width);
        double h = Math.Max(1, FrameImage.Bounds.Height);
        ushort nx = (ushort)Math.Clamp((pos.X / w) * 65535.0, 0, 65535);
        ushort ny = (ushort)Math.Clamp((pos.Y / h) * 65535.0, 0, 65535);
        return (nx, ny);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_machine.ViewOnly || _control is null) return;
        var (nx, ny) = NormalizePointer(e);
        _ = _control.SendAsync(PacketType.MouseMove, new MouseMovePayload { NormalizedX = nx, NormalizedY = ny });
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_machine.ViewOnly || _control is null) return;
        var (nx, ny) = NormalizePointer(e);
        var props = e.GetCurrentPoint(FrameImage).Properties;
        MouseButtonId? btn = props.IsLeftButtonPressed ? MouseButtonId.Left
            : props.IsRightButtonPressed ? MouseButtonId.Right
            : props.IsMiddleButtonPressed ? MouseButtonId.Middle
            : null;
        if (btn is not null)
        {
            _ = _control.SendAsync(PacketType.MouseButton, new MouseButtonPayload
            {
                Button = btn.Value,
                IsDown = 1,
                NormalizedX = nx,
                NormalizedY = ny
            });
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_machine.ViewOnly || _control is null) return;
        var (nx, ny) = NormalizePointer(e);
        MouseButtonId? btn = e.InitialPressMouseButton switch
        {
            MouseButton.Left => MouseButtonId.Left,
            MouseButton.Right => MouseButtonId.Right,
            MouseButton.Middle => MouseButtonId.Middle,
            _ => null
        };
        if (btn is not null)
        {
            _ = _control.SendAsync(PacketType.MouseButton, new MouseButtonPayload
            {
                Button = btn.Value,
                IsDown = 0,
                NormalizedX = nx,
                NormalizedY = ny
            });
        }
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_machine.ViewOnly || _control is null) return;
        _ = _control.SendAsync(PacketType.MouseWheel, new MouseWheelPayload
        {
            DeltaX = (short)(e.Delta.X * 120),
            DeltaY = (short)(e.Delta.Y * 120)
        });
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs e) => SendKey(e.Key, isDown: true);
    private void OnViewerKeyUp(object? sender, KeyEventArgs e) => SendKey(e.Key, isDown: false);

    private void SendKey(Key key, bool isDown)
    {
        if (_machine.ViewOnly || _control is null) return;
        var (scan, ext) = MapAvaloniaKeyToScanCode(key);
        if (scan == 0) return;
        _ = _control.SendAsync(PacketType.KeyEvent, new KeyEventPayload
        {
            ScanCode = scan,
            IsDown = isDown ? (byte)1 : (byte)0,
            IsExtended = ext ? (byte)1 : (byte)0
        });
    }

    private static (ushort ScanCode, bool Extended) MapAvaloniaKeyToScanCode(Key key) => key switch
    {
        Key.Escape => (0x01, false),
        Key.D1 => (0x02, false), Key.D2 => (0x03, false), Key.D3 => (0x04, false), Key.D4 => (0x05, false),
        Key.D5 => (0x06, false), Key.D6 => (0x07, false), Key.D7 => (0x08, false), Key.D8 => (0x09, false),
        Key.D9 => (0x0A, false), Key.D0 => (0x0B, false), Key.OemMinus => (0x0C, false), Key.OemPlus => (0x0D, false),
        Key.Back => (0x0E, false), Key.Tab => (0x0F, false),
        Key.Q => (0x10, false), Key.W => (0x11, false), Key.E => (0x12, false), Key.R => (0x13, false),
        Key.T => (0x14, false), Key.Y => (0x15, false), Key.U => (0x16, false), Key.I => (0x17, false),
        Key.O => (0x18, false), Key.P => (0x19, false), Key.OemOpenBrackets => (0x1A, false), Key.OemCloseBrackets => (0x1B, false),
        Key.Enter => (0x1C, false), Key.LeftCtrl => (0x1D, false),
        Key.A => (0x1E, false), Key.S => (0x1F, false), Key.D => (0x20, false), Key.F => (0x21, false),
        Key.G => (0x22, false), Key.H => (0x23, false), Key.J => (0x24, false), Key.K => (0x25, false),
        Key.L => (0x26, false), Key.OemSemicolon => (0x27, false), Key.OemQuotes => (0x28, false), Key.OemTilde => (0x29, false),
        Key.LeftShift => (0x2A, false), Key.OemBackslash => (0x2B, false),
        Key.Z => (0x2C, false), Key.X => (0x2D, false), Key.C => (0x2E, false), Key.V => (0x2F, false),
        Key.B => (0x30, false), Key.N => (0x31, false), Key.M => (0x32, false),
        Key.OemComma => (0x33, false), Key.OemPeriod => (0x34, false), Key.OemQuestion => (0x35, false),
        Key.RightShift => (0x36, false), Key.LeftAlt => (0x38, false), Key.Space => (0x39, false),
        Key.CapsLock => (0x3A, false),
        Key.Up => (0x48, true), Key.Down => (0x50, true), Key.Left => (0x4B, true), Key.Right => (0x4D, true),
        Key.Delete => (0x53, true), Key.Home => (0x47, true), Key.End => (0x4F, true),
        Key.PageUp => (0x49, true), Key.PageDown => (0x51, true), Key.Insert => (0x52, true),
        Key.RightCtrl => (0x1D, true), Key.RightAlt => (0x38, true), Key.LWin => (0x5B, true),
        _ => (0, false)
    };
}
