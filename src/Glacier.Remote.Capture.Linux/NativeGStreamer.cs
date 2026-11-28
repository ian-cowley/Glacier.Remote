using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Source-generated [LibraryImport] P/Invokes for GStreamer 1.0, GstApp, GstVideo, GLib, and libc getuid.
/// All capture and encoding run in-process without external interpreter or CLI helper subprocesses.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class NativeGStreamer
{
    internal const int GstStateNull = 1;
    internal const int GstStatePlaying = 4;
    internal const int GstMapRead = 1;
    internal const uint GstBufferFlagDeltaUnit = 1u << 13; // 0x2000
    internal const ulong GstClockTimeNone = ulong.MaxValue;

    private static readonly object InitLock = new();
    private static bool s_initialized;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GError
    {
        public uint Domain;
        public int Code;
        public byte* Message;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GstMapInfo
    {
        public nint Memory;
        public int Flags;
        public byte* Data;
        public nuint Size;
        public nuint MaxSize;
        public fixed long UserData[4];
        public fixed long GstReserved[4];
    }

    [LibraryImport("libc", EntryPoint = "getuid")]
    internal static partial uint GetUid();

    [LibraryImport("libgstreamer-1.0.so.0")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_init_check(nint argc, nint argv, out nint error);

    [LibraryImport("libgstreamer-1.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint gst_parse_launch(string pipelineDescription, out nint error);

    [LibraryImport("libgstreamer-1.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint gst_bin_get_by_name(nint bin, string name);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial int gst_element_set_state(nint element, int state);

    [LibraryImport("libgstreamer-1.0.so.0")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool gst_element_send_event(nint element, nint gstEvent);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial nint gst_object_ref(nint gstObject);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial void gst_object_unref(nint gstObject);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial nint gst_sample_get_buffer(nint sample);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial void gst_mini_object_unref(nint miniObject);

    [LibraryImport("libgstreamer-1.0.so.0")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool gst_buffer_map(nint buffer, GstMapInfo* info, int flags);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial void gst_buffer_unmap(nint buffer, GstMapInfo* info);

    [LibraryImport("libgstreamer-1.0.so.0")]
    internal static partial uint gst_buffer_get_flags(nint buffer);

    [LibraryImport("libgstapp-1.0.so.0")]
    internal static partial nint gst_app_sink_try_pull_sample(nint appsink, ulong timeoutNs);

    [LibraryImport("libgstvideo-1.0.so.0")]
    internal static partial nint gst_video_event_new_upstream_force_key_unit(
        ulong timestamp,
        [MarshalAs(UnmanagedType.Bool)] bool allHeaders,
        uint count);

    [LibraryImport("libglib-2.0.so.0")]
    internal static partial void g_error_free(nint error);

    internal static void EnsureInitialized()
    {
        lock (InitLock)
        {
            if (s_initialized) return;

            if (!gst_init_check(0, 0, out nint err))
            {
                string msg = ConsumeGError(err);
                throw new InvalidOperationException($"GStreamer initialization failed: {msg}");
            }

            if (err != 0)
            {
                g_error_free(err);
            }

            s_initialized = true;
        }
    }

    internal static string ConsumeGError(nint errorPtr)
    {
        if (errorPtr == 0) return "unknown GStreamer error";
        try
        {
            var err = (GError*)errorPtr;
            if (err->Message == null) return $"GError code={err->Code}";
            int len = 0;
            while (len < 4096 && err->Message[len] != 0) len++;
            return Encoding.UTF8.GetString(err->Message, len);
        }
        finally
        {
            g_error_free(errorPtr);
        }
    }

    internal static bool IsH264KeyFrame(ReadOnlySpan<byte> annexB, uint gstBufferFlags)
    {
        if ((gstBufferFlags & GstBufferFlagDeltaUnit) == 0)
        {
            return true;
        }

        // Fallback Annex-B NAL scan for IDR (5) or SPS (7)
        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalIdx = -1;
                if (annexB[i + 2] == 1)
                {
                    nalIdx = i + 3;
                }
                else if (annexB[i + 2] == 0 && annexB[i + 3] == 1 && i + 4 < annexB.Length)
                {
                    nalIdx = i + 4;
                }

                if (nalIdx >= 0 && nalIdx < annexB.Length)
                {
                    int nalType = annexB[nalIdx] & 0x1F;
                    if (nalType is 5 or 7)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
