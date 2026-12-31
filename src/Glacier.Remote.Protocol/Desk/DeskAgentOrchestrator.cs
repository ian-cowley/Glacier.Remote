namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Cua;

public enum DeskCheckpointMode : byte
{
    None = 0,
    DirtyTileChange = 1,
    WaitAndVerify = 2,
    AlwaysVerify = 3,
}

public sealed record DeskPlanStep(
    string RawAction,
    DeskCheckpointMode Checkpoint = DeskCheckpointMode.None,
    bool ExpectScreenChange = false,
    string? Note = null);

public sealed record DeskActionPlan(
    IReadOnlyList<DeskPlanStep> Steps,
    int EstimatedTokens = 0,
    string? PlanId = null);

public sealed record DeskValidatedStep(
    int Index,
    string RawAction,
    bool IsValidRil,
    string? ParseError,
    DeskPolicyDecision Policy,
    DeskCheckpointMode Checkpoint);

public sealed record DeskPlanValidationResult(
    bool IsFullyValid,
    bool AllStepsAllowed,
    bool RequiresAnyApproval,
    bool HasBlockedSteps,
    IReadOnlyList<DeskValidatedStep> Steps);

public sealed record DeskStepExecutionRecord(
    int Index,
    string RawAction,
    bool Executed,
    bool Skipped,
    bool IsDone,
    bool ScreenChanged,
    int DirtyTiles,
    double StepLatencyMs,
    DeskPolicyDecision Policy,
    string? Error = null);

public sealed record DeskLoopTelemetry(
    long FramesCaptured,
    long FramesSkipped,
    long DirtyTilesTotal,
    long TotalTilesTotal,
    double TileSkipRatio,
    double FrameSkipRatio,
    int LookaheadBatchesExecuted,
    int ActionsExecuted,
    int ActionsBlocked,
    int BudgetExceededCount,
    double LastDiffLatencyMs,
    double AverageStepLatencyMs,
    double TotalDurationMs);

public sealed record DeskPlanExecutionResult(
    bool Completed,
    bool StoppedAtCheckpoint,
    bool CompletedWithDone,
    bool AbortedByTakeover,
    bool AbortedByPolicy,
    string TerminationReason,
    int? CheckpointIndex,
    DeskScreenDiffResult? LastDiff,
    IReadOnlyList<DeskStepExecutionRecord> Steps,
    DeskLoopTelemetry Telemetry);

public sealed class DeskOrchestratorOptions
{
    public int TileSize { get; init; } = 64;
    public byte ChannelTolerance { get; init; } = 0;
    public int CaptureTimeoutMs { get; init; } = 250;
    public int TargetLoopBudgetMs { get; init; } = 200;
    public int MaxBatchSize { get; init; } = 8;
    public bool RequireVoiceArmedForExecution { get; init; } = false;
    public FlashCuaExecutorOptions ExecutorOptions { get; init; } = new();
}

/// <summary>
/// Production multi-step lookahead computer-use orchestrator uniting
/// dirty-tile SIMD frame diffing, strict <see cref="FlashCuaRilParser"/> validation,
/// <see cref="MouseTakeoverGuard"/>, <see cref="DeskActionPolicyGate"/>,
/// <see cref="DeskActionUndoJournal"/>, and <see cref="DeskVoiceTriggerGuard"/>.
/// </summary>
public sealed class DeskAgentOrchestrator
{
    private readonly IScreenCapture _capture;
    private readonly FlashCuaActionExecutor _executor;
    private readonly DeskOrchestratorOptions _options;
    private readonly Lock _bufferGate = new();
    private readonly List<DeskDirtyRect> _dirtyRectBuffer = new(64);
    private byte[] _prevFrame;
    private byte[] _currFrame;
    private bool _hasBaselineFrame;
    private int _frameWidth;
    private int _frameHeight;
    private int _lookaheadBatches;
    private int _actionsExecuted;
    private int _actionsBlocked;
    private int _budgetExceeded;
    private double _totalStepLatencyMs;
    private int _timedStepCount;

    public DeskDiffTelemetry DiffTelemetry { get; } = new();
    public MouseTakeoverGuard TakeoverGuard { get; }
    public DeskActionPolicyGate PolicyGate { get; }
    public DeskActionUndoJournal UndoJournal { get; }
    public DeskVoiceTriggerGuard VoiceGuard { get; }
    public DeskOrchestratorOptions Options => _options;

    public DeskAgentOrchestrator(
        IScreenCapture capture,
        IInputInjector injector,
        DeskOrchestratorOptions? options = null,
        MouseTakeoverGuard? takeoverGuard = null,
        DeskActionPolicyGate? policyGate = null,
        DeskActionUndoJournal? undoJournal = null,
        DeskVoiceTriggerGuard? voiceGuard = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(injector);
        _capture = capture;
        _options = options ?? new DeskOrchestratorOptions();
        _executor = new FlashCuaActionExecutor(injector, _options.ExecutorOptions);
        TakeoverGuard = takeoverGuard ?? new MouseTakeoverGuard();
        PolicyGate = policyGate ?? new DeskActionPolicyGate();
        UndoJournal = undoJournal ?? new DeskActionUndoJournal();
        VoiceGuard = voiceGuard ?? new DeskVoiceTriggerGuard();

        _frameWidth = Math.Max(1, _capture.Width);
        _frameHeight = Math.Max(1, _capture.Height);
        int byteCount = checked(_frameWidth * _frameHeight * 4);
        _prevFrame = new byte[byteCount];
        _currFrame = new byte[byteCount];
    }

    /// <summary>
    /// Validates every step of a lookahead plan (syntax + fail-closed policy classification)
    /// without executing any action or touching the screen.
    /// </summary>
    public DeskPlanValidationResult ValidatePlan(DeskActionPlan plan, IReadOnlyDictionary<int, string>? approvalTokens = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var validated = new List<DeskValidatedStep>(plan.Steps.Count);
        bool allValid = true;
        bool allAllowed = true;
        bool anyApproval = false;
        bool anyBlocked = false;

        for (int i = 0; i < plan.Steps.Count; i++)
        {
            DeskPlanStep step = plan.Steps[i];
            bool ok = FlashCuaRilParser.TryParse(step.RawAction, out _, out string? err);
            if (!ok) allValid = false;

            string? token = approvalTokens is not null && approvalTokens.TryGetValue(i, out string? t) ? t : null;
            DeskPolicyDecision decision = PolicyGate.Evaluate(step.RawAction, token, consumeToken: false);
            if (!decision.IsAllowed) allAllowed = false;
            if (decision.RequiresApproval) anyApproval = true;
            if (decision.Risk == DeskActionRisk.Blocked) anyBlocked = true;

            validated.Add(new DeskValidatedStep(i, step.RawAction, ok, err, decision, step.Checkpoint));
        }

        return new DeskPlanValidationResult(allValid, allAllowed, anyApproval, anyBlocked, validated);
    }

    /// <summary>
    /// Acquires a frame into the reused BGRA32 buffer and computes its SIMD dirty-tile diff against the previous frame.
    /// </summary>
    public DeskScreenDiffResult CaptureAndDiff(out CaptureStatus status)
    {
        lock (_bufferGate)
        {
            EnsureFrameCapacity(_capture.Width, _capture.Height);
            long startTicks = Stopwatch.GetTimestamp();
            status = _capture.TryAcquireFrame(_currFrame, _options.CaptureTimeoutMs, out CaptureMetadata meta);

            if (status == CaptureStatus.NoChange && _hasBaselineFrame)
            {
                _dirtyRectBuffer.Clear();
                int tilesX = (_frameWidth + _options.TileSize - 1) / _options.TileSize;
                int tilesY = (_frameHeight + _options.TileSize - 1) / _options.TileSize;
                var noChange = new DeskScreenDiffResult(_frameWidth, _frameHeight, _options.TileSize, tilesX * tilesY, 0, [], 0.0);
                DiffTelemetry.Record(noChange, Stopwatch.GetTimestamp() - startTicks);
                return noChange;
            }

            if (meta.Width > 0 && meta.Height > 0 && checked(meta.Width * meta.Height * 4) <= _currFrame.Length)
            {
                _frameWidth = meta.Width;
                _frameHeight = meta.Height;
            }

            int byteLen = _frameWidth * _frameHeight * 4;
            DeskScreenDiffResult diff;
            if (!_hasBaselineFrame)
            {
                _hasBaselineFrame = true;
                int tilesX = (_frameWidth + _options.TileSize - 1) / _options.TileSize;
                int tilesY = (_frameHeight + _options.TileSize - 1) / _options.TileSize;
                var fullRect = new List<DeskDirtyRect>(1) { new(0, 0, _frameWidth, _frameHeight) };
                diff = new DeskScreenDiffResult(_frameWidth, _frameHeight, _options.TileSize, tilesX * tilesY, tilesX * tilesY, fullRect, 0.0);
            }
            else
            {
                diff = DeskScreenDiffDetector.CompareBgra32(
                    _prevFrame.AsSpan(0, byteLen),
                    _currFrame.AsSpan(0, byteLen),
                    _frameWidth,
                    _frameHeight,
                    _dirtyRectBuffer,
                    _options.TileSize,
                    mergeHorizontalRuns: true,
                    channelTolerance: _options.ChannelTolerance);
                // Snapshot rects so callers hold an immutable copy independent of buffer reuse.
                diff = diff with { DirtyRects = _dirtyRectBuffer.Count == 0 ? [] : _dirtyRectBuffer.ToArray() };
            }

            long elapsedTicks = Stopwatch.GetTimestamp() - startTicks;
            diff = diff with { ElapsedMs = elapsedTicks * 1000.0 / Stopwatch.Frequency };
            DiffTelemetry.Record(diff, elapsedTicks);

            // Swap double buffers with zero heap allocation.
            (_prevFrame, _currFrame) = (_currFrame, _prevFrame);
            return diff;
        }
    }

    /// <summary>
    /// Executes a multi-step lookahead plan batching safe consecutive actions until a dirty-tile
    /// checkpoint, verification step, policy gate block, takeover kill-switch trip, or <c>«done»</c>.
    /// </summary>
    public async Task<DeskPlanExecutionResult> ExecutePlanAsync(
        DeskActionPlan plan,
        IReadOnlyDictionary<int, string>? approvalTokens = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var swTotal = Stopwatch.StartNew();
        var records = new List<DeskStepExecutionRecord>(plan.Steps.Count);
        DeskScreenDiffResult? lastDiff = null;

        if (plan.Steps.Count == 0)
            return BuildResult(true, false, false, false, false, "Empty plan.", null, null, records, swTotal.Elapsed.TotalMilliseconds);

        if (_options.RequireVoiceArmedForExecution && !VoiceGuard.GetStatus().IsArmed)
        {
            Interlocked.Increment(ref _actionsBlocked);
            return BuildResult(false, false, false, false, true, "Voice trigger is disarmed (push-to-talk default).", null, null, records, swTotal.Elapsed.TotalMilliseconds);
        }

        if (TakeoverGuard.IsTripped)
        {
            return BuildResult(false, false, false, true, false, TakeoverGuard.TripReason ?? "Mouse takeover kill-switch tripped.", null, null, records, swTotal.Elapsed.TotalMilliseconds);
        }

        if (plan.Steps.Count > _options.MaxBatchSize)
        {
            Interlocked.Increment(ref _actionsBlocked);
            return BuildResult(
                false,
                false,
                false,
                false,
                true,
                $"Plan step count ({plan.Steps.Count}) exceeds MaxBatchSize ({_options.MaxBatchSize}).",
                null,
                null,
                records,
                swTotal.Elapsed.TotalMilliseconds);
        }

        // Strict pre-flight validation of every step before injecting any input.
        DeskPlanValidationResult preflight = ValidatePlan(plan, approvalTokens);
        if (!preflight.IsFullyValid || preflight.HasBlockedSteps)
        {
            Interlocked.Increment(ref _actionsBlocked);
            for (int i = 0; i < preflight.Steps.Count; i++)
            {
                DeskValidatedStep vs = preflight.Steps[i];
                records.Add(new DeskStepExecutionRecord(
                    vs.Index,
                    vs.RawAction,
                    Executed: false,
                    Skipped: true,
                    IsDone: false,
                    ScreenChanged: false,
                    DirtyTiles: 0,
                    StepLatencyMs: 0.0,
                    Policy: vs.Policy,
                    Error: vs.ParseError ?? (vs.Policy.IsAllowed ? null : vs.Policy.Reason)));
            }
            string why = !preflight.IsFullyValid ? "Plan contains invalid FlashCUA RIL syntax." : "Plan contains blocked destructive actions.";
            return BuildResult(false, false, false, false, true, why, null, null, records, swTotal.Elapsed.TotalMilliseconds);
        }

        if (!VoiceGuard.TryConsumeBudget(actions: plan.Steps.Count, estimatedTokens: plan.EstimatedTokens, out string? budgetError))
        {
            Interlocked.Increment(ref _actionsBlocked);
            return BuildResult(false, false, false, false, true, budgetError ?? "Session budget circuit breaker tripped.", null, null, records, swTotal.Elapsed.TotalMilliseconds);
        }

        Interlocked.Increment(ref _lookaheadBatches);

        for (int i = 0; i < plan.Steps.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeskPlanStep step = plan.Steps[i];
            var stepSw = Stopwatch.StartNew();

            if (TakeoverGuard.IsTripped)
            {
                return BuildResult(
                    false,
                    false,
                    false,
                    true,
                    false,
                    TakeoverGuard.TripReason ?? "Mouse takeover kill-switch tripped mid-batch.",
                    i,
                    lastDiff,
                    records,
                    swTotal.Elapsed.TotalMilliseconds);
            }

            string? token = approvalTokens is not null && approvalTokens.TryGetValue(i, out string? t) ? t : null;
            DeskPolicyDecision decision = PolicyGate.Evaluate(step.RawAction, token, consumeToken: true);
            if (!decision.IsAllowed)
            {
                Interlocked.Increment(ref _actionsBlocked);
                records.Add(new DeskStepExecutionRecord(
                    i, step.RawAction, false, true, false, false, 0, stepSw.Elapsed.TotalMilliseconds, decision, decision.Reason));
                return BuildResult(
                    false,
                    false,
                    false,
                    false,
                    true,
                    $"Policy {decision.Risk} ({decision.RuleId}): {decision.Reason}",
                    i,
                    lastDiff,
                    records,
                    swTotal.Elapsed.TotalMilliseconds);
            }

            FlashCuaRilAction action = FlashCuaRilParser.Parse(step.RawAction);
            if (action.Kind == FlashCuaActionKind.Done)
            {
                stepSw.Stop();
                records.Add(new DeskStepExecutionRecord(
                    i, step.RawAction, true, false, true, false, 0, stepSw.Elapsed.TotalMilliseconds, decision));
                return BuildResult(true, false, true, false, false, "Completed with «done».", null, lastDiff, records, swTotal.Elapsed.TotalMilliseconds);
            }

            using (BeginInjectedScope(action))
            {
                await _executor.ExecuteAsync(action, cancellationToken).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _actionsExecuted);
            UndoJournal.Record(action.Kind.ToString().ToLowerInvariant(), step.RawAction, target: step.Note);

            bool shouldCheckScreen = step.Checkpoint != DeskCheckpointMode.None || step.ExpectScreenChange;
            bool screenChanged = false;
            int dirtyTiles = 0;

            if (shouldCheckScreen)
            {
                lastDiff = CaptureAndDiff(out _);
                screenChanged = lastDiff.HasChanged;
                dirtyTiles = lastDiff.DirtyTiles;
            }

            stepSw.Stop();
            double stepMs = stepSw.Elapsed.TotalMilliseconds;
            lock (_bufferGate)
            {
                _totalStepLatencyMs += stepMs;
                _timedStepCount++;
            }
            if (stepMs > _options.TargetLoopBudgetMs)
                Interlocked.Increment(ref _budgetExceeded);

            records.Add(new DeskStepExecutionRecord(
                i, step.RawAction, true, false, false, screenChanged, dirtyTiles, stepMs, decision));

            bool stopForCheckpoint = step.Checkpoint switch
            {
                DeskCheckpointMode.DirtyTileChange => screenChanged,
                DeskCheckpointMode.WaitAndVerify => true,
                DeskCheckpointMode.AlwaysVerify => true,
                _ => false
            };

            if (stopForCheckpoint && i < plan.Steps.Count - 1)
            {
                return BuildResult(
                    true,
                    true,
                    false,
                    false,
                    false,
                    $"Stopped at {step.Checkpoint} checkpoint (step {i}, dirtyTiles={dirtyTiles}).",
                    i,
                    lastDiff,
                    records,
                    swTotal.Elapsed.TotalMilliseconds);
            }
        }

        return BuildResult(true, false, false, false, false, "Batch completed.", null, lastDiff, records, swTotal.Elapsed.TotalMilliseconds);
    }

    public DeskLoopTelemetry GetTelemetry(double lastTotalDurationMs = 0.0)
    {
        double avgStepMs;
        lock (_bufferGate)
            avgStepMs = _timedStepCount > 0 ? _totalStepLatencyMs / _timedStepCount : 0.0;

        return new DeskLoopTelemetry(
            DiffTelemetry.FramesCompared,
            DiffTelemetry.UnchangedFramesSkipped,
            DiffTelemetry.DirtyTilesDetected,
            DiffTelemetry.TotalTilesEvaluated,
            DiffTelemetry.TileSkipRatio,
            DiffTelemetry.FrameSkipRatio,
            Volatile.Read(ref _lookaheadBatches),
            Volatile.Read(ref _actionsExecuted),
            Volatile.Read(ref _actionsBlocked),
            Volatile.Read(ref _budgetExceeded),
            DiffTelemetry.LastDiffElapsedMs,
            avgStepMs,
            lastTotalDurationMs);
    }

    private MouseTakeoverGuard.InjectedMoveScope BeginInjectedScope(FlashCuaRilAction action)
    {
        int w = Math.Max(1, _options.ExecutorOptions.CoordinateWidth);
        int h = Math.Max(1, _options.ExecutorOptions.CoordinateHeight);
        return action.Kind switch
        {
            FlashCuaActionKind.Move or
            FlashCuaActionKind.Click or
            FlashCuaActionKind.DoubleClick or
            FlashCuaActionKind.RightClick =>
                TakeoverGuard.BeginInjectedMove(
                    Math.Clamp(action.X / (float)w, 0f, 1f) * _frameWidth,
                    Math.Clamp(action.Y / (float)h, 0f, 1f) * _frameHeight),
            FlashCuaActionKind.Drag =>
                TakeoverGuard.BeginInjectedMove(
                    Math.Clamp(action.X2 / (float)w, 0f, 1f) * _frameWidth,
                    Math.Clamp(action.Y2 / (float)h, 0f, 1f) * _frameHeight),
            _ => default
        };
    }

    private void EnsureFrameCapacity(int width, int height)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        int needed = checked(w * h * 4);
        if (_currFrame.Length < needed)
        {
            _prevFrame = new byte[needed];
            _currFrame = new byte[needed];
            _hasBaselineFrame = false;
        }
        _frameWidth = w;
        _frameHeight = h;
    }

    private DeskPlanExecutionResult BuildResult(
        bool completed,
        bool stoppedAtCheckpoint,
        bool completedWithDone,
        bool abortedByTakeover,
        bool abortedByPolicy,
        string reason,
        int? checkpointIndex,
        DeskScreenDiffResult? lastDiff,
        List<DeskStepExecutionRecord> records,
        double totalDurationMs) =>
        new(
            completed,
            stoppedAtCheckpoint,
            completedWithDone,
            abortedByTakeover,
            abortedByPolicy,
            reason,
            checkpointIndex,
            lastDiff,
            records,
            GetTelemetry(totalDurationMs));
}
