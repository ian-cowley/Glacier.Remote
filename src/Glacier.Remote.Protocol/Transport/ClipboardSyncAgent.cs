using System.Diagnostics;
using System.Text;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Transport;

/// <summary>
/// Echo-loop-proof bidirectional clipboard synchronizer over <see cref="TcpControlChannel"/>.
/// </summary>
public sealed class ClipboardSyncAgent
{
    private const int MaxClipboardUtf8Bytes = 60_000;
    private readonly IClipboardProvider _provider;
    private readonly object _syncLock = new();
    private string? _lastSyncedText;

    public ClipboardSyncAgent(IClipboardProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public void ApplyRemoteUtf8(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty || utf8Payload.Length > MaxClipboardUtf8Bytes) return;

        string text = Encoding.UTF8.GetString(utf8Payload);
        lock (_syncLock)
        {
            if (string.Equals(text, _lastSyncedText, StringComparison.Ordinal)) return;
            _lastSyncedText = text;
        }

        try
        {
            _provider.WriteText(text);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ClipboardSyncAgent] Failed to write remote clipboard text: {ex.Message}");
        }
    }

    public async Task RunWatchLoopAsync(TcpControlChannel control, CancellationToken ct)
    {
        try
        {
            string? initial = _provider.TryReadTextIfChanged();
            if (initial is not null)
            {
                lock (_syncLock) { _lastSyncedText = initial; }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ClipboardSyncAgent] Initial clipboard read skipped: {ex.Message}");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            string? current;
            try
            {
                current = _provider.TryReadTextIfChanged();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[ClipboardSyncAgent] Clipboard poll error: {ex.Message}");
                continue;
            }

            if (string.IsNullOrEmpty(current)) continue;

            lock (_syncLock)
            {
                if (string.Equals(current, _lastSyncedText, StringComparison.Ordinal)) continue;
                _lastSyncedText = current;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(current);
            if (utf8.Length > MaxClipboardUtf8Bytes) continue;

            try
            {
                await control.SendRawAsync(PacketType.ClipboardText, utf8, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[ClipboardSyncAgent] Clipboard send loop ended: {ex.Message}");
                break;
            }
        }
    }
}
