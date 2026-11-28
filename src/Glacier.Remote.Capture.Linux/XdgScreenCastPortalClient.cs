using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Glacier.Remote.Capture.Linux;

[SupportedOSPlatform("linux")]
internal readonly record struct PortalStreamInfo(
    uint NodeId,
    int X,
    int Y,
    int NativeWidth,
    int NativeHeight);

[SupportedOSPlatform("linux")]
internal sealed class PortalScreenCastSession : IDisposable
{
    private Connection? _connection;
    private bool _disposed;

    public IReadOnlyList<PortalStreamInfo> Streams { get; }
    public SafeFileHandle PipeWireFd { get; }

    public PortalScreenCastSession(
        Connection connection,
        IReadOnlyList<PortalStreamInfo> streams,
        SafeFileHandle pipeWireFd)
    {
        _connection = connection;
        Streams = streams;
        PipeWireFd = pipeWireFd;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            PipeWireFd.Dispose();
        }
        finally
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}

/// <summary>
/// Pure C# XDG Desktop Portal ScreenCast D-Bus client backed by <c>Tmds.DBus.Protocol</c>
/// with Unix FD passing for PipeWire (in-process; no external script subprocesses).
/// </summary>
[SupportedOSPlatform("linux")]
internal static class XdgScreenCastPortalClient
{
    private const string PortalBusName = "org.freedesktop.portal.Desktop";
    private const string PortalObjectPath = "/org/freedesktop/portal/desktop";
    private const string ScreenCastInterface = "org.freedesktop.portal.ScreenCast";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    public static async Task<PortalScreenCastSession> OpenSessionAsync(
        bool multipleMonitors,
        Action? onWaitingApproval = null,
        CancellationToken cancellationToken = default)
    {
        string dbusAddress = Address.Session
            ?? $"unix:path=/run/user/{NativeGStreamer.GetUid()}/bus";

        var connection = new Connection(dbusAddress);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);

            string uniqueName = connection.UniqueName
                ?? throw new InvalidOperationException("D-Bus session connection has no unique name.");
            string sender = uniqueName.TrimStart(':').Replace('.', '_');

            string tokenPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".config",
                "glacier_remote_portal_token");
            string? restoreToken = TryReadRestoreToken(tokenPath);

            // 1. CreateSession
            string sessionToken = $"glacier_sess_{Random.Shared.Next(100000, 999999)}";
            var createResults = await CallPortalMethodAsync(
                connection,
                sender,
                "CreateSession",
                "a{sv}",
                (writer, handleToken) =>
                {
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(handleToken),
                        ["session_handle_token"] = VariantValue.String(sessionToken)
                    });
                },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);

            if (!createResults.TryGetValue("session_handle", out VariantValue sessionHandleVal))
            {
                throw new InvalidOperationException("Portal CreateSession did not return session_handle.");
            }

            string sessionHandle = sessionHandleVal.GetString();

            // 2. SelectSources
            var selectOpts = new Dictionary<string, VariantValue>
            {
                ["types"] = VariantValue.UInt32(1),        // MONITOR
                ["multiple"] = VariantValue.Bool(multipleMonitors),
                ["cursor_mode"] = VariantValue.UInt32(2),  // EMBEDDED
                ["persist_mode"] = VariantValue.UInt32(2)  // PERSISTENT
            };
            if (!string.IsNullOrEmpty(restoreToken))
            {
                selectOpts["restore_token"] = VariantValue.String(restoreToken);
            }

            await CallPortalMethodAsync(
                connection,
                sender,
                "SelectSources",
                "oa{sv}",
                (writer, handleToken) =>
                {
                    selectOpts["handle_token"] = VariantValue.String(handleToken);
                    writer.WriteObjectPath(sessionHandle);
                    writer.WriteDictionary(selectOpts);
                },
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);

            // 3. Start (may prompt user up to 5 minutes)
            onWaitingApproval?.Invoke();
            var startResults = await CallPortalMethodAsync(
                connection,
                sender,
                "Start",
                "osa{sv}",
                (writer, handleToken) =>
                {
                    writer.WriteObjectPath(sessionHandle);
                    writer.WriteString(string.Empty);
                    writer.WriteDictionary(new Dictionary<string, VariantValue>
                    {
                        ["handle_token"] = VariantValue.String(handleToken)
                    });
                },
                TimeSpan.FromMinutes(5),
                cancellationToken).ConfigureAwait(false);

            if (startResults.TryGetValue("restore_token", out VariantValue newTokenVal))
            {
                string newToken = newTokenVal.GetString();
                if (!string.IsNullOrWhiteSpace(newToken))
                {
                    TryWriteRestoreToken(tokenPath, newToken);
                }
            }

            var streams = ParsePortalStreams(startResults);
            if (streams.Count == 0)
            {
                throw new InvalidOperationException("XDG Desktop Portal returned no PipeWire streams.");
            }

            // 4. OpenPipeWireRemote -> Unix FD
            MessageBuffer openMsg = BuildOpenPipeWireRemoteMessage(connection, sessionHandle);
            SafeFileHandle? pwFd = await connection.CallMethodAsync(
                openMsg,
                static (Message reply, object? _) => reply.GetBodyReader().ReadHandle<SafeFileHandle>(),
                null).ConfigureAwait(false);

            if (pwFd is null || pwFd.IsInvalid)
            {
                pwFd?.Dispose();
                throw new InvalidOperationException("OpenPipeWireRemote returned an invalid PipeWire file descriptor.");
            }

            return new PortalScreenCastSession(connection, streams, pwFd);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static MessageBuffer BuildOpenPipeWireRemoteMessage(Connection connection, string sessionHandle)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            PortalBusName,
            PortalObjectPath,
            ScreenCastInterface,
            "OpenPipeWireRemote",
            "oa{sv}",
            MessageFlags.None);
        writer.WriteObjectPath(sessionHandle);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        return writer.CreateMessage();
    }

    private static async Task<Dictionary<string, VariantValue>> CallPortalMethodAsync(
        Connection connection,
        string sender,
        string method,
        string signature,
        Action<MessageWriter, string> writeBody,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string handleToken = $"glacier_{Random.Shared.Next(100000, 999999)}";
        string requestPath = $"/org/freedesktop/portal/desktop/request/{sender}/{handleToken}";

        var tcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = PortalBusName,
            Interface = RequestInterface,
            Member = "Response",
            Path = requestPath
        };

        using IDisposable subscription = await connection.AddMatchAsync(
            rule,
            static (Message msg, object? _) =>
            {
                Reader reader = msg.GetBodyReader();
                uint code = reader.ReadUInt32();
                Dictionary<string, VariantValue> results = reader.ReadDictionaryOfStringToVariantValue();
                return (code, results);
            },
            static (Exception? ex, (uint Code, Dictionary<string, VariantValue> Results) value, object? _, object? state) =>
            {
                var box = (TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>)state!;
                if (ex is not null) box.TrySetException(ex);
                else box.TrySetResult(value);
            },
            ObserverFlags.None,
            readerState: null,
            handlerState: tcs,
            emitOnCapturedContext: false).ConfigureAwait(false);

        MessageBuffer msg = BuildMethodCall(connection, method, signature, handleToken, writeBody);
        await connection.CallMethodAsync(msg).ConfigureAwait(false);

        var (code, results) = await tcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException($"Portal ScreenCast.{method} failed or was cancelled (code={code}).");
        }

        return results;
    }

    private static MessageBuffer BuildMethodCall(
        Connection connection,
        string method,
        string signature,
        string handleToken,
        Action<MessageWriter, string> writeBody)
    {
        using MessageWriter writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            PortalBusName,
            PortalObjectPath,
            ScreenCastInterface,
            method,
            signature,
            MessageFlags.None);
        writeBody(writer, handleToken);
        return writer.CreateMessage();
    }

    private static List<PortalStreamInfo> ParsePortalStreams(Dictionary<string, VariantValue> startResults)
    {
        var list = new List<PortalStreamInfo>();
        if (!startResults.TryGetValue("streams", out VariantValue streamsVal) || streamsVal.Count == 0)
        {
            return list;
        }

        for (int i = 0; i < streamsVal.Count; i++)
        {
            VariantValue entry = streamsVal.GetItem(i);
            uint nodeId = entry.GetItem(0).GetUInt32();
            Dictionary<string, VariantValue> props = entry.GetItem(1).GetDictionary<string, VariantValue>();

            int w = 1920;
            int h = 1080;
            if (props.TryGetValue("size", out VariantValue sizeVal) && sizeVal.Count >= 2)
            {
                w = sizeVal.GetItem(0).GetInt32();
                h = sizeVal.GetItem(1).GetInt32();
            }

            int x = i * w;
            int y = 0;
            if (props.TryGetValue("position", out VariantValue posVal) && posVal.Count >= 2)
            {
                x = posVal.GetItem(0).GetInt32();
                y = posVal.GetItem(1).GetInt32();
            }

            list.Add(new PortalStreamInfo(nodeId, x, y, w, h));
        }

        return list;
    }

    private static string? TryReadRestoreToken(string tokenPath)
    {
        try
        {
            if (!File.Exists(tokenPath)) return null;
            string token = File.ReadAllText(tokenPath).Trim();
            return string.IsNullOrEmpty(token) ? null : token;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[XdgScreenCastPortalClient] Unable to read restore_token: {ex.Message}");
            return null;
        }
    }

    private static void TryWriteRestoreToken(string tokenPath, string token)
    {
        try
        {
            string? dir = Path.GetDirectoryName(tokenPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(tokenPath, token);
            }
            else
            {
                using (var fs = File.Open(tokenPath, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(token);
                }
                File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[XdgScreenCastPortalClient] Unable to persist restore_token: {ex.Message}");
        }
    }
}
