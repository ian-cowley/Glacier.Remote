using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Discovery;

public readonly record struct DiscoveredHost(
    IPAddress Address,
    ushort ControlPort,
    ushort VideoPort,
    ushort Width,
    ushort Height,
    HostPlatform Platform,
    string HostName);

public static class DiscoveryCodec
{
    public static int WriteBeacon(
        Span<byte> destination,
        ushort controlPort,
        ushort videoPort,
        ushort width,
        ushort height,
        HostPlatform platform,
        string hostName)
    {
        int headerSize = Unsafe.SizeOf<DiscoveryBeaconHeader>();
        int maxNameBytes = Math.Clamp(destination.Length - headerSize, 0, 64);
        int nameBytes = 0;
        if (maxNameBytes > 0 && !string.IsNullOrEmpty(hostName))
        {
            Encoding.UTF8.GetEncoder().Convert(
                hostName.AsSpan(),
                destination.Slice(headerSize, maxNameBytes),
                flush: true,
                out _,
                out nameBytes,
                out _);
        }

        var header = new DiscoveryBeaconHeader
        {
            Magic = ProtocolConstants.DiscoveryMagic,
            ControlPort = controlPort,
            VideoPort = videoPort,
            Width = width,
            Height = height,
            Platform = platform,
            HostNameLength = (byte)nameBytes
        };

        MemoryMarshal.Write(destination, in header);
        return headerSize + nameBytes;
    }

    public static bool TryReadBeacon(ReadOnlySpan<byte> data, IPAddress senderAddress, out DiscoveredHost host)
    {
        host = default;
        int headerSize = Unsafe.SizeOf<DiscoveryBeaconHeader>();
        if (data.Length < headerSize) return false;

        var header = MemoryMarshal.Read<DiscoveryBeaconHeader>(data);
        if (header.Magic != ProtocolConstants.DiscoveryMagic) return false;
        if (data.Length < headerSize + header.HostNameLength) return false;

        string name = Encoding.UTF8.GetString(data.Slice(headerSize, header.HostNameLength));
        host = new DiscoveredHost(
            senderAddress,
            header.ControlPort,
            header.VideoPort,
            header.Width,
            header.Height,
            header.Platform,
            name);
        return true;
    }
}

/// <summary>
/// Periodically broadcasts a lightweight UDP LAN discovery beacon so clients can find hosts with zero configuration.
/// </summary>
public sealed class LanDiscoveryBroadcaster : IDisposable
{
    private readonly Socket _socket;
    private readonly IPEndPoint _broadcastEndPoint;
    private readonly byte[] _beaconBytes;
    private readonly int _beaconLength;
    private bool _disposed;

    public LanDiscoveryBroadcaster(
        ushort controlPort,
        ushort videoPort,
        ushort width,
        ushort height,
        HostPlatform platform,
        string? hostName = null,
        int discoveryPort = ProtocolConstants.DefaultDiscoveryPort)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.EnableBroadcast = true;
        _broadcastEndPoint = new IPEndPoint(IPAddress.Broadcast, discoveryPort);

        _beaconBytes = new byte[128];
        _beaconLength = DiscoveryCodec.WriteBeacon(
            _beaconBytes,
            controlPort,
            videoPort,
            width,
            height,
            platform,
            hostName ?? Environment.MachineName);
    }

    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _socket.SendTo(_beaconBytes, 0, _beaconLength, SocketFlags.None, _broadcastEndPoint);
            }
            catch (SocketException)
            {
                // Network interface temporarily unavailable; retry on next tick.
            }

            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
    }
}

/// <summary>
/// Listens for LAN UDP discovery beacons from Glacier.Remote hosts.
/// </summary>
public sealed class LanDiscoveryListener : IDisposable
{
    private readonly Socket _socket;
    private bool _disposed;

    public LanDiscoveryListener(int discoveryPort = ProtocolConstants.DefaultDiscoveryPort)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
    }

    public async Task<DiscoveredHost?> DiscoverFirstAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        byte[] buffer = new byte[256];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, cts.Token).ConfigureAwait(false);
                if (result.RemoteEndPoint is IPEndPoint ipEp &&
                    DiscoveryCodec.TryReadBeacon(buffer.AsSpan(0, result.ReceivedBytes), ipEp.Address, out var host))
                {
                    return host;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
    }
}
