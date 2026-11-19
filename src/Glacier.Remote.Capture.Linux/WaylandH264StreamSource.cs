using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;

namespace Glacier.Remote.Capture.Linux;

public readonly record struct MonitorRect(int X, int Y, int Width, int Height);

/// <summary>
/// Native Linux Wayland multi-monitor PipeWire -> GStreamer H.264 (openh264enc) stream source.
/// Requests multiple=True from XDG Desktop Portal ScreenCast so all selected monitors can be
/// switched dynamically at will without re-prompting.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class WaylandH264StreamSource : IDisposable
{
    private const string H264PortalHelperScript = """
        import sys, os, random, struct, threading
        import gi
        gi.require_version('Gst', '1.0')
        from gi.repository import Gio, GLib, Gst

        Gst.init(None)

        downscale = int(sys.argv[1]) if len(sys.argv) > 1 else 1
        bitrate_bps = int(sys.argv[2]) if len(sys.argv) > 2 else 6000000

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

        sess_tok = f'glacier_sess_{random.randint(100000, 999999)}'
        r1 = call_portal('CreateSession', '(a{sv})', ({'session_handle_token': GLib.Variant('s', sess_tok)},))
        session_handle = r1['session_handle']

        # multiple=True allows selecting ALL monitors once and switching live on the client toolbar!
        sel_opts = {
            'types': GLib.Variant('u', 1),
            'multiple': GLib.Variant('b', True),
            'cursor_mode': GLib.Variant('u', 2),
            'persist_mode': GLib.Variant('u', 2),
        }
        if restore_token:
            sel_opts['restore_token'] = GLib.Variant('s', restore_token)
        call_portal('SelectSources', '(oa{sv})', (session_handle, sel_opts))

        sys.stderr.write('WAITING_PORTAL_APPROVAL\n')
        sys.stderr.flush()
        r3 = call_portal('Start', '(osa{sv})', (session_handle, '', {}))

        new_tok = r3.get('restore_token')
        if new_tok:
            try:
                open(token_path, 'w').write(str(new_tok))
            except Exception:
                pass

        raw_streams = r3.get('streams', [])
        if not raw_streams:
            raise RuntimeError('Portal returned no PipeWire streams')

        monitors = []
        for idx, (nid, props) in enumerate(raw_streams):
            sz = props.get('size', (1920, 1080))
            pos = props.get('position', (idx * int(sz[0]), 0))
            nw, nh = int(sz[0]), int(sz[1])
            ow = (nw // downscale) & ~1
            oh = (nh // downscale) & ~1
            monitors.append({
                'node_id': int(nid),
                'x': int(pos[0]),
                'y': int(pos[1]),
                'native_w': nw,
                'native_h': nh,
                'out_w': ow,
                'out_h': oh,
            })

        res_var, fd_list = bus.call_with_unix_fd_list_sync(
            'org.freedesktop.portal.Desktop',
            '/org/freedesktop/portal/desktop',
            'org.freedesktop.portal.ScreenCast',
            'OpenPipeWireRemote',
            GLib.Variant('(oa{sv})', (session_handle, {})),
            None, Gio.DBusCallFlags.NONE, 5000, None, None
        )
        pw_fd = fd_list.steal_fds()[res_var.unpack()[0]]

        # Report all monitor rects so host can map absolute /dev/uinput coordinates per monitor
        mon_desc = ';'.join(f"{m['x']},{m['y']},{m['native_w']},{m['native_h']},{m['out_w']},{m['out_h']},{m['node_id']}" for m in monitors)
        sys.stderr.write(f'READY {len(monitors)} {mon_desc}\n')
        sys.stderr.flush()

        state_lock = threading.Lock()
        active_idx = [0]
        switch_req = [None]
        pipeline_ref = [None]
        sink_ref = [None]
        enc_ref = [None]

        def build_pipeline(idx):
            m = monitors[idx]
            scale_stage = ' ! videoscale' if downscale > 1 else ''
            pipe_desc = (
                f"pipewiresrc fd={pw_fd} path={m['node_id']} do-timestamp=true keepalive-time=100 "
                f"! videoconvert{scale_stage} "
                f"! video/x-raw,format=I420,width={m['out_w']},height={m['out_h']} "
                f"! openh264enc name=enc bitrate={bitrate_bps} max-bitrate={bitrate_bps} "
                f"  complexity=low usage-type=screen rate-control=bitrate gop-size=60 enable-frame-skip=false "
                f"! h264parse config-interval=-1 "
                f"! video/x-h264,stream-format=byte-stream,alignment=au "
                f"! appsink name=sink sync=false max-buffers=2 drop=true"
            )
            p = Gst.parse_launch(pipe_desc)
            return p, p.get_by_name('sink'), p.get_by_name('enc')

        def stdin_watcher():
            try:
                while True:
                    ch = sys.stdin.buffer.read(1)
                    if not ch:
                        break
                    if ch == b'I':
                        with state_lock:
                            s_el = sink_ref[0]
                            if s_el is not None:
                                st = Gst.Structure.new_empty('GstForceKeyUnit')
                                st.set_value('all-headers', True)
                                s_el.send_event(Gst.Event.new_custom(Gst.EventType.CUSTOM_UPSTREAM, st))
                    elif ch == b'M':
                        idx_b = sys.stdin.buffer.read(1)
                        if not idx_b:
                            break
                        new_idx = idx_b[0]
                        if 0 <= new_idx < len(monitors):
                            with state_lock:
                                switch_req[0] = new_idx
                                if pipeline_ref[0] is not None:
                                    pipeline_ref[0].set_state(Gst.State.NULL)
            except Exception:
                pass

        threading.Thread(target=stdin_watcher, daemon=True).start()

        out = sys.stdout.buffer
        while True:
            with state_lock:
                cur = active_idx[0]
                p, s_el, e_el = build_pipeline(cur)
                pipeline_ref[0] = p
                sink_ref[0] = s_el
                enc_ref[0] = e_el
                switch_req[0] = None

            p.set_state(Gst.State.PLAYING)
            while True:
                sample = s_el.emit('pull-sample')
                if sample is None:
                    break
                buf = sample.get_buffer()
                if buf is None:
                    continue
                ok, map_info = buf.map(Gst.MapFlags.READ)
                if not ok:
                    continue
                try:
                    data = bytes(map_info.data)
                    is_kf = 0 if (buf.get_flags() & Gst.BufferFlags.DELTA_UNIT) else 1
                    out.write(struct.pack('<IBB', len(data), is_kf, cur))
                    out.write(data)
                    out.flush()
                finally:
                    buf.unmap(map_info)

            p.set_state(Gst.State.NULL)
            with state_lock:
                if switch_req[0] is not None:
                    active_idx[0] = switch_req[0]
                    continue
                break
        """;

    private readonly int _downscaleFactor;
    private readonly int _bitrateBps;
    private readonly List<(MonitorRect NativeRect, int OutW, int OutH, uint NodeId)> _monitors = [];
    private Process? _helperProcess;
    private int _activeMonitorIndex;
    private volatile bool _disposed;

    public int MonitorCount => _monitors.Count;
    public int ActiveMonitorIndex => Volatile.Read(ref _activeMonitorIndex);
    public int Width => _monitors.Count > 0 ? _monitors[ActiveMonitorIndex].OutW : 1920;
    public int Height => _monitors.Count > 0 ? _monitors[ActiveMonitorIndex].OutH : 1080;
    public int RefreshRateHz => 60;
    public uint PipeWireNodeId => _monitors.Count > 0 ? _monitors[ActiveMonitorIndex].NodeId : 0;

    public MonitorRect ActiveMonitorNativeRect =>
        _monitors.Count > 0 ? _monitors[ActiveMonitorIndex].NativeRect : new MonitorRect(0, 0, 1920, 1080);

    public MonitorRect CombinedVirtualBounds { get; private set; }

    public WaylandH264StreamSource(int downscaleFactor = 1, int bitrateBps = 6_000_000)
    {
        _downscaleFactor = downscaleFactor;
        _bitrateBps = Math.Clamp(bitrateBps, 1_000_000, 50_000_000);
        Initialize();
    }

    private void Initialize()
    {
        string uid = GetCurrentUid();
        string runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{uid}";
        string dbusAddr = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") ?? $"unix:path={runtimeDir}/bus";

        var psi = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(H264PortalHelperScript);
        psi.ArgumentList.Add(_downscaleFactor.ToString());
        psi.ArgumentList.Add(_bitrateBps.ToString());
        psi.Environment["XDG_RUNTIME_DIR"] = runtimeDir;
        psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = dbusAddr;

        _helperProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start python3 Wayland H.264 helper.");

        string? readyLine = null;
        var stderrLog = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            while (!cts.IsCancellationRequested)
            {
                string? line = _helperProcess.StandardError.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
                if (line is null) break;

                if (line == "WAITING_PORTAL_APPROVAL")
                {
                    Console.WriteLine("[Wayland H264] Waiting for screen-share approval (select ALL monitors you want to switch between)...");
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
            string err = stderrLog.Count > 0 ? string.Join(Environment.NewLine, stderrLog) : "timed out waiting for Portal";
            Dispose();
            throw new InvalidOperationException($"Wayland H.264 ScreenCast failed: {err}");
        }

        // READY <count> x,y,nw,nh,ow,oh,node_id;...
        string[] parts = readyLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        string[] monTokens = parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries);

        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (string tok in monTokens)
        {
            string[] f = tok.Split(',');
            int x = int.Parse(f[0]);
            int y = int.Parse(f[1]);
            int nw = int.Parse(f[2]);
            int nh = int.Parse(f[3]);
            int ow = int.Parse(f[4]);
            int oh = int.Parse(f[5]);
            uint nid = uint.Parse(f[6]);

            _monitors.Add((new MonitorRect(x, y, nw, nh), ow, oh, nid));
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x + nw);
            maxY = Math.Max(maxY, y + nh);
        }

        CombinedVirtualBounds = new MonitorRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
    }

    public bool SwitchMonitor(int monitorIndex)
    {
        if (monitorIndex < 0 || monitorIndex >= _monitors.Count) return false;
        Volatile.Write(ref _activeMonitorIndex, monitorIndex);
        try
        {
            if (_helperProcess is { HasExited: false })
            {
                Span<byte> cmd = [(byte)'M', (byte)monitorIndex];
                _helperProcess.StandardInput.BaseStream.Write(cmd);
                _helperProcess.StandardInput.BaseStream.Flush();
                return true;
            }
        }
        catch { }
        return false;
    }

    public void RequestKeyFrame()
    {
        try
        {
            if (_helperProcess is { HasExited: false })
            {
                _helperProcess.StandardInput.BaseStream.WriteByte((byte)'I');
                _helperProcess.StandardInput.BaseStream.Flush();
            }
        }
        catch { }
    }

    public int ReadNextAccessUnit(byte[] destination, out bool isKeyFrame, out byte monitorIndex, CancellationToken ct = default)
    {
        isKeyFrame = false;
        monitorIndex = (byte)ActiveMonitorIndex;
        if (_disposed || _helperProcess is null) return 0;

        Stream stdout = _helperProcess.StandardOutput.BaseStream;
        byte[] hdr = new byte[6];
        if (!ReadExact(stdout, hdr, 6, ct)) return 0;

        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(hdr);
        isKeyFrame = hdr[4] != 0;
        monitorIndex = hdr[5];

        if (len <= 0 || len > destination.Length) return 0;
        if (!ReadExact(stdout, destination, len, ct)) return 0;
        return len;
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        try
        {
            while (offset < count)
            {
                int n = stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).AsTask().GetAwaiter().GetResult();
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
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
        try { if (_helperProcess is { HasExited: false }) _helperProcess.Kill(entireProcessTree: true); } catch { }
        try { _helperProcess?.Dispose(); } catch { }
        _helperProcess = null;
    }
}
