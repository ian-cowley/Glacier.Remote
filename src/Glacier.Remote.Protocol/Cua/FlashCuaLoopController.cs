namespace Glacier.Remote.Protocol.Cua;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Desk;

public sealed class FlashCuaLoopOptions
{
    public int MaxSteps { get; init; } = 32;
    public int CaptureTimeoutMs { get; init; } = 250;
    public int MaxConsecutiveParseFailures { get; init; } = 3;
    public bool SkipUnchangedFrames { get; init; } = false;
    public bool UseDirtyTileDiff { get; init; } = false;
    public int DirtyTileSize { get; init; } = 64;
    public byte DirtyTileTolerance { get; init; } = 0;
    public MouseTakeoverGuard? TakeoverGuard { get; init; }
    public DeskActionPolicyGate? PolicyGate { get; init; }
    public DeskActionUndoJournal? UndoJournal { get; init; }
    public FlashCuaExecutorOptions ExecutorOptions { get; init; } = new();
}

/// <summary>
/// Bounded perceive -> grammar-constrained action -> execute loop controller for AI-driven UI automation.
/// Reuses a single BGRA32 framebuffer (plus optional dirty-tile comparison buffer) with zero per-step frame allocations.
/// </summary>
public sealed class FlashCuaLoopController
{
    private readonly IScreenCapture _capture;
    private readonly FlashCuaActionExecutor _executor;
    private readonly FlashCuaLoopOptions _options;

    public FlashCuaLoopController(
        IScreenCapture capture,
        IInputInjector injector,
        FlashCuaLoopOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(injector);
        _capture = capture;
        _options = options ?? new FlashCuaLoopOptions();
        _executor = new FlashCuaActionExecutor(injector, _options.ExecutorOptions);
    }

    public async Task<FlashCuaRunSummary> RunAsync(
        Func<ReadOnlyMemory<byte>, int, int, int, CancellationToken, ValueTask<string>> decideActionAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decideActionAsync);

        int width = Math.Max(1, _capture.Width);
        int height = Math.Max(1, _capture.Height);
        int bufLen = checked(width * height * 4);
        byte[] frameBuffer = new byte[bufLen];
        byte[]? prevFrameBuffer = _options.UseDirtyTileDiff ? new byte[bufLen] : null;
        var dirtyRects = _options.UseDirtyTileDiff ? new List<DeskDirtyRect>(64) : null;

        var steps = new List<FlashCuaStepResult>(Math.Min(32, Math.Max(1, _options.MaxSteps)));
        int consecutiveParseFailures = 0;
        int totalParseFailures = 0;
        int framesSkipped = 0;
        int dirtyTilesTotal = 0;
        int totalTilesTotal = 0;
        int diffCount = 0;
        double diffMsTotal = 0.0;
        int policyBlocks = 0;
        bool hasCapturedOnce = false;

        for (int step = 0; step < _options.MaxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_options.TakeoverGuard is not null && _options.TakeoverGuard.IsTripped)
            {
                return new FlashCuaRunSummary(
                    CompletedWithDone: false,
                    StepsExecuted: steps.Count,
                    ParseFailures: totalParseFailures,
                    FramesSkipped: framesSkipped,
                    TerminationReason: _options.TakeoverGuard.TripReason ?? "Mouse takeover kill-switch tripped.",
                    Steps: steps,
                    DirtyTilesTotal: dirtyTilesTotal,
                    TotalTilesTotal: totalTilesTotal,
                    AverageDiffMs: diffCount > 0 ? diffMsTotal / diffCount : 0.0,
                    AbortedByTakeover: true,
                    PolicyBlocks: policyBlocks);
            }

            CaptureStatus status = _capture.TryAcquireFrame(frameBuffer, _options.CaptureTimeoutMs, out CaptureMetadata meta);
            bool changed = status is CaptureStatus.FrameCaptured or CaptureStatus.AccessLostReinitialized;
            if (changed)
            {
                if (meta.Width > 0 && meta.Height > 0 && meta.Width * meta.Height * 4 <= frameBuffer.Length)
                {
                    width = meta.Width;
                    height = meta.Height;
                }

                if (_options.UseDirtyTileDiff && prevFrameBuffer is not null && dirtyRects is not null)
                {
                    int activeBytes = width * height * 4;
                    if (hasCapturedOnce)
                    {
                        DeskScreenDiffResult diff = DeskScreenDiffDetector.CompareBgra32(
                            prevFrameBuffer.AsSpan(0, activeBytes),
                            frameBuffer.AsSpan(0, activeBytes),
                            width,
                            height,
                            dirtyRects,
                            _options.DirtyTileSize,
                            mergeHorizontalRuns: true,
                            channelTolerance: _options.DirtyTileTolerance);
                        dirtyTilesTotal += diff.DirtyTiles;
                        totalTilesTotal += diff.TotalTiles;
                        diffMsTotal += diff.ElapsedMs;
                        diffCount++;
                        changed = diff.HasChanged;
                    }
                    Buffer.BlockCopy(frameBuffer, 0, prevFrameBuffer, 0, activeBytes);
                }

                hasCapturedOnce = true;
            }

            if (!changed && _options.SkipUnchangedFrames && hasCapturedOnce && status is CaptureStatus.NoChange or CaptureStatus.FrameCaptured)
            {
                framesSkipped++;
                continue;
            }

            string raw = await decideActionAsync(
                frameBuffer.AsMemory(0, width * height * 4),
                width,
                height,
                step,
                cancellationToken).ConfigureAwait(false);

            if (!FlashCuaRilParser.TryParse(raw, out FlashCuaRilAction? action, out string? parseError) || action is null)
            {
                totalParseFailures++;
                consecutiveParseFailures++;
                steps.Add(new FlashCuaStepResult(step, raw, null, changed, Executed: false, IsDone: false, Error: parseError));
                if (consecutiveParseFailures >= _options.MaxConsecutiveParseFailures)
                {
                    return new FlashCuaRunSummary(
                        CompletedWithDone: false,
                        StepsExecuted: steps.Count,
                        ParseFailures: totalParseFailures,
                        FramesSkipped: framesSkipped,
                        TerminationReason: $"Exceeded max consecutive parse failures ({_options.MaxConsecutiveParseFailures}).",
                        Steps: steps,
                        DirtyTilesTotal: dirtyTilesTotal,
                        TotalTilesTotal: totalTilesTotal,
                        AverageDiffMs: diffCount > 0 ? diffMsTotal / diffCount : 0.0,
                        PolicyBlocks: policyBlocks);
                }
                continue;
            }

            consecutiveParseFailures = 0;

            if (_options.PolicyGate is not null)
            {
                DeskPolicyDecision policy = _options.PolicyGate.Evaluate(action);
                if (!policy.IsAllowed)
                {
                    policyBlocks++;
                    steps.Add(new FlashCuaStepResult(step, raw, action, changed, Executed: false, IsDone: false, Error: $"Policy {policy.Risk} ({policy.RuleId}): {policy.Reason}"));
                    return new FlashCuaRunSummary(
                        CompletedWithDone: false,
                        StepsExecuted: steps.Count,
                        ParseFailures: totalParseFailures,
                        FramesSkipped: framesSkipped,
                        TerminationReason: $"Blocked by policy gate ({policy.RuleId}).",
                        Steps: steps,
                        DirtyTilesTotal: dirtyTilesTotal,
                        TotalTilesTotal: totalTilesTotal,
                        AverageDiffMs: diffCount > 0 ? diffMsTotal / diffCount : 0.0,
                        PolicyBlocks: policyBlocks);
                }
            }

            if (action.Kind == FlashCuaActionKind.Done)
            {
                steps.Add(new FlashCuaStepResult(step, raw, action, changed, Executed: true, IsDone: true));
                return new FlashCuaRunSummary(
                    CompletedWithDone: true,
                    StepsExecuted: steps.Count,
                    ParseFailures: totalParseFailures,
                    FramesSkipped: framesSkipped,
                    TerminationReason: "Completed with «done».",
                    Steps: steps,
                    DirtyTilesTotal: dirtyTilesTotal,
                    TotalTilesTotal: totalTilesTotal,
                    AverageDiffMs: diffCount > 0 ? diffMsTotal / diffCount : 0.0,
                    PolicyBlocks: policyBlocks);
            }

            await _executor.ExecuteAsync(action, cancellationToken).ConfigureAwait(false);
            _options.UndoJournal?.Record(action.Kind.ToString().ToLowerInvariant(), raw);
            steps.Add(new FlashCuaStepResult(step, raw, action, changed, Executed: true, IsDone: false));
        }

        return new FlashCuaRunSummary(
            CompletedWithDone: false,
            StepsExecuted: steps.Count,
            ParseFailures: totalParseFailures,
            FramesSkipped: framesSkipped,
            TerminationReason: $"Reached max steps ({_options.MaxSteps}).",
            Steps: steps,
            DirtyTilesTotal: dirtyTilesTotal,
            TotalTilesTotal: totalTilesTotal,
            AverageDiffMs: diffCount > 0 ? diffMsTotal / diffCount : 0.0,
            PolicyBlocks: policyBlocks);
    }
}
