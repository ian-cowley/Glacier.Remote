using System.Diagnostics;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Universal Linux Wayland screen capture via <see cref="XdgScreenCastPortalClient"/> (<c>Tmds.DBus.Protocol</c>)
/// + in-process GStreamer <c>pipewiresrc</c> (<c>[LibraryImport]</c> to <c>libgstreamer-1.0.so.0</c>).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe class WaylandPipeWireCapture : IScreenCapture
{
    private readonly int _downscaleFactor;
    private readonly object _frameLock = new();
    private readonly object _pipelineLock = new();
    private PortalScreenCastSession? _portalSession;
    private nint _pipeline;
    private nint _appsink;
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
        NativeGStreamer.EnsureInitialized();

        PortalScreenCastSession session = XdgScreenCastPortalClient.OpenSessionAsync(
            multipleMonitors: false,
            onWaitingApproval: static () =>
                Console.WriteLine("[Wayland] Waiting for screen-share approval on the Linux desktop (one-time; saved via restore_token)..."))
            .GetAwaiter()
            .GetResult();

        _portalSession = session;
        SafeFileHandle pwFd = session.PipeWireFd;
        PortalStreamInfo stream = session.Streams[0];
        PipeWireNodeId = stream.NodeId;
        Width = Math.Max(1, stream.NativeWidth / _downscaleFactor);
        Height = Math.Max(1, stream.NativeHeight / _downscaleFactor);
        RefreshRateHz = 60;

        int fd = pwFd.DangerousGetHandle().ToInt32();
        string scaleStage = _downscaleFactor > 1 ? " ! videoscale" : "";
        string pipeDesc =
            $"pipewiresrc fd={fd} path={PipeWireNodeId} do-timestamp=true keepalive-time=100 " +
            $"! videoconvert{scaleStage} " +
            $"! video/x-raw,format=BGRA,width={Width},height={Height} " +
            $"! appsink name=sink sync=false max-buffers=2 drop=true";

        _pipeline = NativeGStreamer.gst_parse_launch(pipeDesc, out nint err);
        if (_pipeline == 0 || err != 0)
        {
            string msg = err != 0 ? NativeGStreamer.ConsumeGError(err) : "gst_parse_launch returned null";
            Dispose();
            throw new InvalidOperationException($"Failed to create Wayland PipeWire GStreamer pipeline: {msg}");
        }

        _appsink = NativeGStreamer.gst_bin_get_by_name(_pipeline, "sink");
        if (_appsink == 0)
        {
            Dispose();
            throw new InvalidOperationException("Wayland PipeWire pipeline missing 'sink' appsink element.");
        }

        _latestFrame = new byte[Width * Height * 4];
        NativeGStreamer.gst_element_set_state(_pipeline, NativeGStreamer.GstStatePlaying);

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
        int frameBytes = Width * Height * 4;

        try
        {
            while (!_disposed)
            {
                nint sink = 0;
                lock (_pipelineLock)
                {
                    if (!_disposed && _appsink != 0)
                    {
                        sink = NativeGStreamer.gst_object_ref(_appsink);
                    }
                }

                if (sink == 0) break;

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
                        if (mapInfo.Size >= (nuint)frameBytes)
                        {
                            long ts = Stopwatch.GetTimestamp();
                            var src = new ReadOnlySpan<byte>(mapInfo.Data, frameBytes);
                            lock (_frameLock)
                            {
                                src.CopyTo(_latestFrame);
                                _latestCaptureTicks = ts;
                                _latestFrameSeq++;
                                Monitor.PulseAll(_frameLock);
                            }
                        }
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
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                Trace.WriteLine($"[WaylandPipeWireCapture] Reader loop terminated unexpectedly: {ex}");
            }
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_frameLock) { Monitor.PulseAll(_frameLock); }

        lock (_pipelineLock)
        {
            if (_pipeline != 0)
            {
                try { NativeGStreamer.gst_element_set_state(_pipeline, NativeGStreamer.GstStateNull); }
                catch (Exception ex) { Trace.WriteLine($"[WaylandPipeWireCapture] GST_STATE_NULL ignored: {ex.Message}"); }
            }
        }

        if (_readerThread is { } t && t != Thread.CurrentThread)
        {
            if (!t.Join(TimeSpan.FromSeconds(2)))
            {
                Trace.WriteLine("[WaylandPipeWireCapture] Reader thread did not exit within 2s during Dispose.");
            }
        }
        _readerThread = null;

        lock (_pipelineLock)
        {
            if (_appsink != 0)
            {
                try { NativeGStreamer.gst_object_unref(_appsink); }
                catch (Exception ex) { Trace.WriteLine($"[WaylandPipeWireCapture] appsink unref ignored: {ex.Message}"); }
                _appsink = 0;
            }

            if (_pipeline != 0)
            {
                try { NativeGStreamer.gst_object_unref(_pipeline); }
                catch (Exception ex) { Trace.WriteLine($"[WaylandPipeWireCapture] pipeline unref ignored: {ex.Message}"); }
                _pipeline = 0;
            }
        }

        try { _portalSession?.Dispose(); }
        catch (Exception ex) { Trace.WriteLine($"[WaylandPipeWireCapture] Portal session dispose ignored: {ex.Message}"); }
        _portalSession = null;
    }
}
