using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Remote.Capture.Linux;

public readonly record struct MonitorRect(int X, int Y, int Width, int Height);

/// <summary>
/// Native Linux Wayland multi-monitor PipeWire -> GStreamer H.264 (openh264enc) stream source
/// using <see cref="XdgScreenCastPortalClient"/> (<c>Tmds.DBus.Protocol</c>) and <c>[LibraryImport]</c>
/// bindings to <c>libgstreamer-1.0.so.0</c> (in-process; no external script subprocesses).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe class WaylandH264StreamSource : IDisposable
{
    private readonly int _downscaleFactor;
    private readonly int _bitrateBps;
    private readonly List<(MonitorRect NativeRect, int OutW, int OutH, uint NodeId)> _monitors = [];
    private readonly object _pipelineLock = new();
    private PortalScreenCastSession? _portalSession;
    private nint _pipeline;
    private nint _appsink;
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
        if (downscaleFactor is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(downscaleFactor), "Supported downscale factors are 1 or 2.");
        }

        _downscaleFactor = downscaleFactor;
        _bitrateBps = Math.Clamp(bitrateBps, 1_000_000, 50_000_000);
        Initialize();
    }

    private void Initialize()
    {
        NativeGStreamer.EnsureInitialized();

        PortalScreenCastSession session = XdgScreenCastPortalClient.OpenSessionAsync(
            multipleMonitors: true,
            onWaitingApproval: static () =>
                Console.WriteLine("[Wayland H264] Waiting for screen-share approval (select ALL monitors you want to switch between)..."))
            .GetAwaiter()
            .GetResult();

        _portalSession = session;

        try
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            foreach (PortalStreamInfo s in session.Streams)
            {
                int ow = (s.NativeWidth / _downscaleFactor) & ~1;
                int oh = (s.NativeHeight / _downscaleFactor) & ~1;
                _monitors.Add((new MonitorRect(s.X, s.Y, s.NativeWidth, s.NativeHeight), Math.Max(2, ow), Math.Max(2, oh), s.NodeId));

                minX = Math.Min(minX, s.X);
                minY = Math.Min(minY, s.Y);
                maxX = Math.Max(maxX, s.X + s.NativeWidth);
                maxY = Math.Max(maxY, s.Y + s.NativeHeight);
            }

            CombinedVirtualBounds = new MonitorRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));

            StartPipelineForMonitor(0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private bool StartPipelineForMonitor(int monitorIndex)
    {
        lock (_pipelineLock)
        {
            TearDownPipelineLocked();
            if (_disposed || _portalSession is null || _portalSession.PipeWireFd.IsInvalid) return false;

            var m = _monitors[monitorIndex];
            int fd = _portalSession.PipeWireFd.DangerousGetHandle().ToInt32();
            string scaleStage = _downscaleFactor > 1 ? " ! videoscale" : "";
            string pipeDesc =
                $"pipewiresrc fd={fd} path={m.NodeId} do-timestamp=true keepalive-time=100 " +
                $"! videoconvert{scaleStage} " +
                $"! video/x-raw,format=I420,width={m.OutW},height={m.OutH} " +
                $"! openh264enc name=enc bitrate={_bitrateBps} max-bitrate={_bitrateBps} " +
                $"  complexity=low usage-type=screen rate-control=bitrate gop-size=60 enable-frame-skip=false " +
                $"! h264parse config-interval=-1 " +
                $"! video/x-h264,stream-format=byte-stream,alignment=au " +
                $"! appsink name=sink sync=false max-buffers=2 drop=true";

            nint pipeline = NativeGStreamer.gst_parse_launch(pipeDesc, out nint err);
            if (pipeline == 0 || err != 0)
            {
                if (pipeline != 0) NativeGStreamer.gst_object_unref(pipeline);
                string msg = err != 0 ? NativeGStreamer.ConsumeGError(err) : "gst_parse_launch returned null";
                throw new InvalidOperationException($"Failed to create Wayland H.264 GStreamer pipeline: {msg}");
            }

            nint sink = NativeGStreamer.gst_bin_get_by_name(pipeline, "sink");
            if (sink == 0)
            {
                NativeGStreamer.gst_object_unref(pipeline);
                throw new InvalidOperationException("GStreamer H.264 pipeline missing 'sink' appsink element.");
            }

            _pipeline = pipeline;
            _appsink = sink;
            NativeGStreamer.gst_element_set_state(_pipeline, NativeGStreamer.GstStatePlaying);
            Volatile.Write(ref _activeMonitorIndex, monitorIndex);
            return true;
        }
    }

    private void TearDownPipelineLocked()
    {
        if (_pipeline != 0)
        {
            NativeGStreamer.gst_element_set_state(_pipeline, NativeGStreamer.GstStateNull);
        }

        if (_appsink != 0)
        {
            NativeGStreamer.gst_object_unref(_appsink);
            _appsink = 0;
        }

        if (_pipeline != 0)
        {
            NativeGStreamer.gst_object_unref(_pipeline);
            _pipeline = 0;
        }
    }

    public bool SwitchMonitor(int monitorIndex)
    {
        if (_disposed || monitorIndex < 0 || monitorIndex >= _monitors.Count) return false;
        try
        {
            return StartPipelineForMonitor(monitorIndex);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[WaylandH264StreamSource] SwitchMonitor({monitorIndex}) failed: {ex.Message}");
            return false;
        }
    }

    public void RequestKeyFrame()
    {
        if (_disposed) return;
        lock (_pipelineLock)
        {
            if (_appsink == 0) return;
            try
            {
                nint ev = NativeGStreamer.gst_video_event_new_upstream_force_key_unit(
                    NativeGStreamer.GstClockTimeNone,
                    allHeaders: true,
                    count: 0);
                if (ev != 0 && !NativeGStreamer.gst_element_send_event(_appsink, ev))
                {
                    Trace.WriteLine("[WaylandH264StreamSource] ForceKeyUnit upstream event was not handled.");
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[WaylandH264StreamSource] RequestKeyFrame error: {ex.Message}");
            }
        }
    }

    public int ReadNextAccessUnit(byte[] destination, out bool isKeyFrame, out byte monitorIndex, CancellationToken ct = default)
    {
        isKeyFrame = false;
        monitorIndex = (byte)ActiveMonitorIndex;

        while (!_disposed && !ct.IsCancellationRequested)
        {
            nint sink = 0;
            lock (_pipelineLock)
            {
                if (!_disposed && _appsink != 0)
                {
                    sink = NativeGStreamer.gst_object_ref(_appsink);
                    monitorIndex = (byte)ActiveMonitorIndex;
                }
            }

            if (sink == 0)
            {
                if (_disposed) break;
                Thread.Sleep(10);
                continue;
            }

            nint sample;
            try
            {
                sample = NativeGStreamer.gst_app_sink_try_pull_sample(sink, 100_000_000UL);
            }
            finally
            {
                NativeGStreamer.gst_object_unref(sink);
            }

            if (sample == 0)
            {
                continue;
            }

            try
            {
                nint buf = NativeGStreamer.gst_sample_get_buffer(sample);
                if (buf == 0) continue;

                NativeGStreamer.GstMapInfo mapInfo;
                if (!NativeGStreamer.gst_buffer_map(buf, &mapInfo, NativeGStreamer.GstMapRead))
                {
                    continue;
                }

                try
                {
                    if (mapInfo.Size == 0 || mapInfo.Size > (nuint)destination.Length)
                    {
                        continue;
                    }

                    int len = (int)mapInfo.Size;
                    var srcSpan = new ReadOnlySpan<byte>(mapInfo.Data, len);
                    srcSpan.CopyTo(destination);

                    uint flags = NativeGStreamer.gst_buffer_get_flags(buf);
                    isKeyFrame = NativeGStreamer.IsH264KeyFrame(srcSpan, flags);
                    return len;
                }
                finally
                {
                    NativeGStreamer.gst_buffer_unmap(buf, &mapInfo);
                }
            }
            finally
            {
                NativeGStreamer.gst_mini_object_unref(sample);
            }
        }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_pipelineLock)
        {
            try
            {
                TearDownPipelineLocked();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[WaylandH264StreamSource] Pipeline teardown ignored during Dispose: {ex.Message}");
            }
        }

        try { _portalSession?.Dispose(); }
        catch (Exception ex) { Trace.WriteLine($"[WaylandH264StreamSource] Portal session dispose ignored: {ex.Message}"); }
        _portalSession = null;
    }
}
