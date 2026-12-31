namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Cua;

public sealed record DeskUndoEntry(
    long SequenceId,
    DateTimeOffset TimestampUtc,
    string Verb,
    string RawAction,
    string? InverseRil,
    string? Target,
    string? PreviousState,
    bool IsCheckpoint,
    bool HasRollbackHook);

public sealed record DeskUndoResult(
    int RequestedCount,
    int UndoneCount,
    int HooksExecuted,
    int HooksFailed,
    IReadOnlyList<DeskUndoEntry> RolledBackEntries,
    IReadOnlyList<string> InverseRilHints);

/// <summary>
/// Bounded structured undo/rollback journal for Glacier.Desk autonomous actions.
/// </summary>
public sealed class DeskActionUndoJournal
{
    private sealed record JournalSlot(DeskUndoEntry Entry, Func<CancellationToken, ValueTask<bool>>? RollbackHook);

    private readonly Lock _gate = new();
    private readonly LinkedList<JournalSlot> _entries = new();
    private readonly TimeProvider _timeProvider;
    private long _nextSequenceId;

    public int MaxEntries { get; }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public DeskActionUndoJournal(int maxEntries = 256, TimeProvider? timeProvider = null)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "MaxEntries must be positive.");
        MaxEntries = maxEntries;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long Record(
        string verb,
        string rawAction,
        string? inverseRil = null,
        string? target = null,
        string? previousState = null,
        Func<CancellationToken, ValueTask<bool>>? rollbackHook = null)
    {
        if (string.IsNullOrWhiteSpace(verb))
            throw new ArgumentException("Verb must not be empty.", nameof(verb));

        string? derivedInverse = inverseRil ?? ComputeInverseRil(rawAction);
        lock (_gate)
        {
            long id = ++_nextSequenceId;
            var entry = new DeskUndoEntry(
                id,
                _timeProvider.GetUtcNow(),
                verb,
                rawAction ?? string.Empty,
                derivedInverse,
                target,
                previousState,
                IsCheckpoint: false,
                HasRollbackHook: rollbackHook is not null);
            AddLocked(new JournalSlot(entry, rollbackHook));
            return id;
        }
    }

    public long CreateCheckpoint(string label)
    {
        lock (_gate)
        {
            long id = ++_nextSequenceId;
            var entry = new DeskUndoEntry(
                id,
                _timeProvider.GetUtcNow(),
                "checkpoint",
                string.Empty,
                null,
                label,
                null,
                IsCheckpoint: true,
                HasRollbackHook: false);
            AddLocked(new JournalSlot(entry, null));
            return id;
        }
    }

    public async Task<DeskUndoResult> UndoLastAsync(int count = 1, CancellationToken cancellationToken = default)
    {
        if (count <= 0)
            return new DeskUndoResult(count, 0, 0, 0, [], []);

        var popped = new List<JournalSlot>(Math.Min(count, MaxEntries));
        lock (_gate)
        {
            while (popped.Count < count && _entries.Last is not null)
            {
                popped.Add(_entries.Last.Value);
                _entries.RemoveLast();
            }
        }

        return await ExecuteRollbackAsync(count, popped, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeskUndoResult> UndoToCheckpointAsync(long checkpointId, CancellationToken cancellationToken = default)
    {
        var popped = new List<JournalSlot>();
        lock (_gate)
        {
            LinkedListNode<JournalSlot>? probe = _entries.Last;
            bool found = false;
            while (probe is not null)
            {
                if (probe.Value.Entry.IsCheckpoint && probe.Value.Entry.SequenceId == checkpointId)
                {
                    found = true;
                    break;
                }
                probe = probe.Previous;
            }

            if (!found)
                return new DeskUndoResult(0, 0, 0, 0, [], []);

            while (_entries.Last is not null && _entries.Last.Value.Entry.SequenceId != checkpointId)
            {
                popped.Add(_entries.Last.Value);
                _entries.RemoveLast();
            }
        }

        return await ExecuteRollbackAsync(popped.Count, popped, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<DeskUndoEntry> GetHistory(int maxEntries = 50)
    {
        if (maxEntries <= 0) return [];
        lock (_gate)
        {
            int take = Math.Min(maxEntries, _entries.Count);
            var list = new List<DeskUndoEntry>(take);
            LinkedListNode<JournalSlot>? node = _entries.Last;
            while (node is not null && list.Count < take)
            {
                list.Add(node.Value.Entry);
                node = node.Previous;
            }
            return list;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public static string? ComputeInverseRil(string? rawAction)
    {
        if (!FlashCuaRilParser.TryParse(rawAction, out FlashCuaRilAction? action, out _) || action is null)
            return null;

        return action.Kind switch
        {
            FlashCuaActionKind.Type => "«hotkey!Ctrl,Z»",
            FlashCuaActionKind.Scroll => $"«scroll!{InvertScroll(action.ScrollDirection)},{action.Amount}»",
            FlashCuaActionKind.Drag => $"«drag!{action.X2},{action.Y2},{action.X},{action.Y}»",
            FlashCuaActionKind.Hotkey => ComputeHotkeyInverse(action.Keys ?? []),
            _ => null
        };
    }

    private static string InvertScroll(FlashCuaScrollDirection dir) => dir switch
    {
        FlashCuaScrollDirection.Up => "down",
        FlashCuaScrollDirection.Down => "up",
        FlashCuaScrollDirection.Left => "right",
        FlashCuaScrollDirection.Right => "left",
        _ => "up"
    };

    private static string? ComputeHotkeyInverse(string[] keys)
    {
        string joined = string.Join(',', keys).ToLowerInvariant();
        if (joined is "ctrl,v" or "ctrl,x" or "ctrl,y")
            return "«hotkey!Ctrl,Z»";
        if (joined == "ctrl,z")
            return "«hotkey!Ctrl,Y»";
        return null;
    }

    private void AddLocked(JournalSlot slot)
    {
        while (_entries.Count >= MaxEntries)
            _entries.RemoveFirst();
        _entries.AddLast(slot);
    }

    private static async Task<DeskUndoResult> ExecuteRollbackAsync(
        int requestedCount,
        List<JournalSlot> popped,
        CancellationToken ct)
    {
        var entries = new List<DeskUndoEntry>(popped.Count);
        var hints = new List<string>(popped.Count);
        int hooksExecuted = 0;
        int hooksFailed = 0;

        for (int i = 0; i < popped.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            JournalSlot slot = popped[i];
            entries.Add(slot.Entry);
            if (!string.IsNullOrEmpty(slot.Entry.InverseRil))
                hints.Add(slot.Entry.InverseRil);

            if (slot.RollbackHook is not null)
            {
                hooksExecuted++;
                try
                {
                    if (!await slot.RollbackHook(ct).ConfigureAwait(false))
                        hooksFailed++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    hooksFailed++;
                }
            }
        }

        return new DeskUndoResult(requestedCount, entries.Count, hooksExecuted, hooksFailed, entries, hints);
    }
}
