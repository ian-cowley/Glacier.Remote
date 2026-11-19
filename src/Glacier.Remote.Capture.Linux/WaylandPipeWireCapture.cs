using System.Diagnostics;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Universal Linux Wayland screen capture via XDG Desktop Portal (org.freedesktop.portal.ScreenCast)
/// + PipeWire (gst-launch-1.0 pipewiresrc). Works on GNOME (Fedora), KDE Plasma, Hyprland, and Sway.
/// Saves the portal restore_token (~/.config/glacier_remote_portal_token) so you only approve once.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class WaylandPipeWireCapture : IScreenCapture
{
    private const string PortalHelperScript = """
        import sys, os, subprocess, random
        import gi
        from gi.repository import Gio, GLib

        downscale = int(sys.argv[1]) if len(sys.argv) > 1 else 1
        token_path = os.path.expanduser('~/.config/glacier_remote_portal_token')
        os.makedirs(os.path.dirname(token_path), exist_ok=True)
        restore_token = None
        if os.path.exists(token_path):
            try:
                t = open(token_path, 'r').read().strip()
                if t:
                    restore_token = t
            except Exception:
                pass

        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        sender = bus.get_unique_name()[1:].replace('.', '_')
        loop = GLib.MainLoop()

        def call_portal(method, args_sig, args_val):
            tok = f'glacier_{random.randint(100000, 999999)}'
            req_path = f'/org/freedesktop/portal/desktop/request/{sender}/{tok}'
            res_box = {}

            def on_resp(conn, s, p, iface, sig, params):
                code, results = params.unpack()
                res_box['code'] = code
                res_box['results'] = results
                loop.quit()

            sub = bus.signal_subscribe(
                'org.freedesktop.portal.Desktop',
                'org.freedesktop.portal.Request',
                'Response',
                req_path,
                None,
                Gio.DBusSignalFlags.NONE,
                on_resp
            )

            # Inject handle_token into options dict (last element of tuple)
            args_list = list(args_val)
            opts = dict(args_list[-1])
            opts['handle_token'] = GLib.Variant('s', tok)
            args_list[-1] = opts

            bus.call_sync(
                'org.freedesktop.portal.Desktop',
                '/org/freedesktop/portal/desktop',
                'org.freedesktop.portal.ScreenCast',
                method,
                GLib.Variant(args_sig, tuple(args_list)),
                None, Gio.DBusCallFlags.NONE, 10000, None
            )
            loop.run()
            bus.signal_unsubscribe(sub)
            if res_box.get('code', 1) != 0:
                raise RuntimeError(f'Portal {method} cancelled or failed (code={res_box.get("code")})')
            return res_box['results']

        # 1. CreateSession
        sess_tok = f'glacier_sess_{random.randint(100000, 999999)}'
        r1 = call_portal('CreateSession', '(a{sv})', ({'session_handle_token': GLib.Variant('s', sess_tok)},))
        session_handle = r1['session_handle']

        # 2. SelectSources (types=1 Monitor, cursor_mode=2 Embedded, persist_mode=2 Persistent)
        sel_opts = {
            'types': GLib.Variant('u', 1),
            'multiple': GLib.Variant('b', False),
            'cursor_mode': GLib.Variant('u', 2),
            'persist_mode': GLib.Variant('u', 2),
        }
        if restore_token:
            sel_opts['restore_token'] = GLib.Variant('s', restore_token)
        call_portal('SelectSources', '(oa{sv})', (session_handle, sel_opts))

        # 3. Start (may show one-time Wayland "Share Screen" dialog if no restore_token)
        sys.stderr.write('WAITING_PORTAL_APPROVAL\n')
        sys.stderr.flush()
        r3 = call_portal('Start', '(osa{sv})', (session_handle, '', {}))

        new_tok = r3.get('restore_token')
        if new_tok:
            try:
                open(token_path, 'w').write(str(new_tok))
            except Exception:
                pass

        streams = r3.get('streams', [])
        if not streams:
            raise RuntimeError('Portal returned no PipeWire streams')

        node_id, props = streams[0]
        size = props.get('size', (1920, 1080))
        native_w, native_h = int(size[0]), int(size[1])
        out_w, out_h = native_w // downscale, native_h // downscale

        # 4. OpenPipeWireRemote -> inherit FD directly into gst-launch-1.0
        res_var, fd_list = bus.call_with_unix_fd_list_sync(
            'org.freedesktop.portal.Desktop',
            '/org/freedesktop/portal/desktop',
            'org.freedesktop.portal.ScreenCast',
            'OpenPipeWireRemote',
            GLib.Variant('(oa{sv})', (session_handle, {})),
            None, Gio.DBusCallFlags.NONE, 5000, None, None
        )
        pw_fd = fd_list.steal_fds()[res_var.unpack()[0]]

        sys.stderr.write(f'READY {node_id} {out_w} {out_h} 60\n')
        sys.stderr.flush()

        gst_cmd = [
            'gst-launch-1.0', '-q',
            'pipewiresrc', f'fd={pw_fd}', f'path={node_id}', 'do-timestamp=true', 'keepalive-time=100',
            '!', 'videoconvert',
        ]
        if downscale > 1:
            gst_cmd += ['!', 'videoscale']
        gst_cmd += [
            '!', f'video/x-raw,format=BGRA,width={out_w},height={out_h}',
            '!', 'fdsink', 'fd=1'
        ]

        proc = subprocess.Popen(gst_cmd, pass_fds=(pw_fd,), stdout=sys.stdout.buffer, stderr=subprocess.DEVNULL)
        proc.wait()
        """;

    private readonly int _downscaleFactor;
    private readonly object _frameLock = new();
    private Process? _helperProcess;
    private Thread? _readerThread;
    private byte[] _latestFrame = Array.Empty<byte>();
    private long _latestFrameSeq;
    private long _lastDeliveredSeq;
    private long _latestCaptureTicks;
    private volatile bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int RefreshRateHz { get; private set; } = 60;
    public uint PipeWireNodeId { get; private set; }

    public WaylandPipeWireCapture(int downscaleFactor = 1)
    {
        if (downscaleFactor is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(downscaleFactor), "Supported downscale factors are 1 or 2.");
        }

        _downscaleFactor = downscaleFactor;
        Initialize();
    }

    private void Initialize()
    {
        string uid = GetCurrentUid();
        string runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{uid}";
        string dbusAddr = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") ?? $"unix:path={runtimeDir}/bus";

        var psi = new ProcessStartInfo("python3")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(PortalHelperScript);
        psi.ArgumentList.Add(_downscaleFactor.ToString());
        psi.Environment["XDG_RUNTIME_DIR"] = runtimeDir;
        psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = dbusAddr;

        _helperProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start python3 Wayland Portal ScreenCast helper.");

        // Read status lines on stderr until READY (allow up to 60s if user needs to click "Share" on the one-time Wayland portal dialog)
        string? readyLine = null;
        var stderrLog = new List<string>();
        using var portalTimeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            while (!portalTimeoutCts.IsCancellationRequested)
            {
                string? line = _helperProcess.StandardError.ReadLineAsync(portalTimeoutCts.Token).AsTask().GetAwaiter().GetResult();
                if (line is null) break;

                if (line == "WAITING_PORTAL_APPROVAL")
                {
                    Console.WriteLine("[Wayland] Waiting for screen-share approval on the Linux desktop (one-time; saved via restore_token)...");
                    continue;
                }

                if (line.StartsWith("READY ", StringComparison.Ordinal))
                {
                    readyLine = line;
                    break;
                }

                stderrLog.Add(line);
            }
        }
        catch (OperationCanceledException)
        {
        }

        if (readyLine is null)
        {
            if (_helperProcess.HasExited)
            {
                string tail = _helperProcess.StandardError.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(tail)) stderrLog.Add(tail);
            }
            string err = stderrLog.Count > 0 ? string.Join(Environment.NewLine, stderrLog) : "timed out waiting for Portal approval";
            Dispose();
            throw new InvalidOperationException($"Wayland Portal ScreenCast failed: {err}");
        }

        // READY <node_id> <width> <height> <fps>
        string[] parts = readyLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PipeWireNodeId = uint.Parse(parts[1]);
        Width = int.Parse(parts[2]);
        Height = int.Parse(parts[3]);
        RefreshRateHz = int.Parse(parts[4]);

        _latestFrame = new byte[Width * Height * 4];

        _readerThread = new Thread(ReadPipeLoop)
        {
            IsBackground = true,
            Name = "Glacier.PipeWireReader",
            Priority = ThreadPriority.AboveNormal
        };
        _readerThread.Start();
    }

    private void ReadPipeLoop()
    {
        if (_helperProcess is null) return;

        int frameBytes = Width * Height * 4;
        byte[] staging = new byte[frameBytes];
        Stream stdout = _helperProcess.StandardOutput.BaseStream;

        try
        {
            while (!_disposed)
            {
                int offset = 0;
                while (offset < frameBytes && !_disposed)
                {
                    int n = stdout.Read(staging, offset, frameBytes - offset);
                    if (n <= 0) return;
                    offset += n;
                }

                if (offset == frameBytes)
                {
                    long ts = Stopwatch.GetTimestamp();
                    lock (_frameLock)
                    {
                        Buffer.BlockCopy(staging, 0, _latestFrame, 0, frameBytes);
                        _latestCaptureTicks = ts;
                        _latestFrameSeq++;
                        Monitor.PulseAll(_frameLock);
                    }
                }
            }
        }
        catch
        {
            // Pipe closed on shutdown.
        }
    }

    public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int frameBytes = Width * Height * 4;
        if (bgraDestination.Length < frameBytes)
        {
            throw new ArgumentException($"Destination buffer too small: need {frameBytes}, got {bgraDestination.Length}.", nameof(bgraDestination));
        }

        lock (_frameLock)
        {
            if (_latestFrameSeq == _lastDeliveredSeq)
            {
                Monitor.Wait(_frameLock, timeoutMs);
            }

            if (_latestFrameSeq == _lastDeliveredSeq)
            {
                metadata = default;
                return CaptureStatus.NoChange;
            }

            _latestFrame.AsSpan(0, frameBytes).CopyTo(bgraDestination);
            _lastDeliveredSeq = _latestFrameSeq;

            metadata = new CaptureMetadata(
                Width,
                Height,
                AccumulatedFrames: 1,
                PointerX: 0,
                PointerY: 0,
                PointerVisible: true,
                PointerUpdated: false,
                _latestCaptureTicks);

            return CaptureStatus.FrameCaptured;
        }
    }

    private static string GetCurrentUid()
    {
        try
        {
            var psi = new ProcessStartInfo("id", "-u") { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            string? s = p?.StandardOutput.ReadToEnd().Trim();
            if (!string.IsNullOrEmpty(s)) return s;
        }
        catch { }
        return "1000";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_frameLock) { Monitor.PulseAll(_frameLock); }

        try { if (_helperProcess is { HasExited: false }) _helperProcess.Kill(entireProcessTree: true); } catch { }
        try { _helperProcess?.Dispose(); } catch { }
        _helperProcess = null;
    }
}
