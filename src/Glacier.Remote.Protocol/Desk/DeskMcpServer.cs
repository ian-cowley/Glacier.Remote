namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;

/// <summary>
/// Pure .NET 10 Native AOT zero-reflection stdio JSON-RPC 2.0 MCP server for Glacier.Desk.
/// Exposes: <c>desk_capture_diff</c>, <c>desk_plan_step</c>, <c>desk_execute_ril</c>,
/// <c>desk_undo</c>, <c>desk_status</c>, <c>desk_arm_voice</c>, and <c>desk_disarm</c>.
/// </summary>
public sealed class DeskMcpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "glacier-desk-mcp";
    public const string ServerVersion = "1.0.0";

    private readonly DeskAgentOrchestrator _orchestrator;
    private readonly IDeskLiveCapturer? _liveCapturer;
    private readonly IDeskLiveInputDriver? _liveInputDriver;
    private readonly Lock _liveGate = new();
    private readonly List<DeskDirtyRect> _liveDirtyRects = new(64);
    private byte[]? _livePrevFrame;
    private byte[]? _liveCurrFrame;
    private bool _liveHasBaseline;
    private readonly McpToolsListResult _toolsList;

    public DeskMcpServer(
        DeskAgentOrchestrator orchestrator,
        IDeskLiveCapturer? liveCapturer = null,
        IDeskLiveInputDriver? liveInputDriver = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        _orchestrator = orchestrator;
        _liveCapturer = liveCapturer;
        _liveInputDriver = liveInputDriver;
        _toolsList = BuildToolsList();
    }

    public async Task RunStdioAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = await HandleMessageAsync(line, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<string?> HandleMessageAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        McpJsonRpcRequest? req;
        try
        {
            req = JsonSerializer.Deserialize(jsonLine, DeskMcpJsonContext.Default.McpJsonRpcRequest);
        }
        catch (JsonException ex)
        {
            return SerializeError(null, -32700, $"Parse error: {ex.Message}");
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Method))
            return SerializeError(req?.Id, -32600, "Invalid JSON-RPC request.");

        // Notifications omit id and expect no response.
        if (req.Method == "notifications/initialized")
            return null;

        return req.Method switch
        {
            "initialize" => SerializeResult(
                req.Id,
                new McpInitializeResult(
                    ProtocolVersion,
                    new McpServerCapabilities(new McpToolsCapability(ListChanged: false)),
                    new McpServerInfo(ServerName, ServerVersion)),
                DeskMcpJsonContext.Default.McpInitializeResult),

            "ping" => SerializeResult(
                req.Id,
                new DeskPingResult(),
                DeskMcpJsonContext.Default.DeskPingResult),

            "tools/list" => SerializeResult(
                req.Id,
                _toolsList,
                DeskMcpJsonContext.Default.McpToolsListResult),

            "tools/call" => SerializeResult(
                req.Id,
                await HandleToolCallAsync(req.Params, cancellationToken).ConfigureAwait(false),
                DeskMcpJsonContext.Default.McpToolCallResult),

            _ => SerializeError(req.Id, -32601, $"Method not found: {req.Method}")
        };
    }

    private async Task<McpToolCallResult> HandleToolCallAsync(JsonElement? paramsElement, CancellationToken ct)
    {
        if (!paramsElement.HasValue || paramsElement.Value.ValueKind != JsonValueKind.Object)
            return ErrorResult("tools/call requires an object 'params' payload.");

        JsonElement root = paramsElement.Value;
        if (!root.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return ErrorResult("tools/call requires a string 'name'.");

        string toolName = nameEl.GetString() ?? string.Empty;
        JsonElement args = root.TryGetProperty("arguments", out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.Object
            ? argsEl
            : default;

        return toolName switch
        {
            "desk_capture_diff" => HandleCaptureDiff(),
            "desk_live_capture" => HandleLiveCapture(),
            "desk_plan_step" => HandlePlanStep(args),
            "desk_execute_ril" => await HandleExecuteRilAsync(args, ct).ConfigureAwait(false),
            "desk_undo" => await HandleUndoAsync(args, ct).ConfigureAwait(false),
            "desk_status" => HandleStatus(),
            "desk_arm_voice" => HandleArmVoice(args),
            "desk_disarm" => HandleDisarm(args),
            _ => ErrorResult($"Unknown MCP tool '{toolName}'.")
        };
    }

    private McpToolCallResult HandleLiveCapture()
    {
        bool dryRun = _liveInputDriver?.DryRun ?? true;
        if (_liveCapturer is null)
        {
            DeskScreenDiffResult fallbackDiff = _orchestrator.CaptureAndDiff(out CaptureStatus st);
            var fbUnion = fallbackDiff.UnionBounds;
            var fbDto = new DeskLiveCaptureDto(
                Ok: st is CaptureStatus.FrameCaptured or CaptureStatus.AccessLostReinitialized or CaptureStatus.NoChange,
                Backend: $"Orchestrator:{st}",
                Width: fallbackDiff.Width,
                Height: fallbackDiff.Height,
                Changed: fallbackDiff.HasChanged,
                DirtyTiles: fallbackDiff.DirtyTiles,
                TotalTiles: fallbackDiff.TotalTiles,
                SkipRatio: fallbackDiff.SkipRatio,
                CaptureMs: 0.0,
                DiffMs: fallbackDiff.ElapsedMs,
                RegionHashHex: "0000000000000000",
                UnionBounds: fbUnion.HasValue ? new DeskDirtyRectDto(fbUnion.Value.X, fbUnion.Value.Y, fbUnion.Value.Width, fbUnion.Value.Height) : null,
                LiveInputDryRun: dryRun);
            return JsonResult(fbDto, DeskMcpJsonContext.Default.DeskLiveCaptureDto, isError: !fbDto.Ok);
        }

        lock (_liveGate)
        {
            int initW = Math.Max(1, _liveCapturer.Width);
            int initH = Math.Max(1, _liveCapturer.Height);
            int needed = checked(initW * initH * 4);
            if (_liveCurrFrame is null || _liveCurrFrame.Length < needed)
            {
                _liveCurrFrame = new byte[needed];
                _livePrevFrame = new byte[needed];
                _liveHasBaseline = false;
            }

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool captured = _liveCapturer.CaptureBgra32(_liveCurrFrame, out int w, out int h);
            double captureMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (!captured || w <= 0 || h <= 0)
            {
                var errDto = new DeskLiveCaptureDto(
                    false, _liveCapturer.BackendName, w, h, false, 0, 0, 1.0, captureMs, 0.0,
                    "0000000000000000", null, dryRun, "Live capture failed or returned empty frame.");
                return JsonResult(errDto, DeskMcpJsonContext.Default.DeskLiveCaptureDto, isError: true);
            }

            int byteLen = checked(w * h * 4);
            if (_livePrevFrame is null || _livePrevFrame.Length < byteLen)
            {
                _livePrevFrame = new byte[byteLen];
                _liveHasBaseline = false;
            }

            DeskScreenDiffResult diff;
            if (!_liveHasBaseline)
            {
                int tilesX = (w + _orchestrator.Options.TileSize - 1) / _orchestrator.Options.TileSize;
                int tilesY = (h + _orchestrator.Options.TileSize - 1) / _orchestrator.Options.TileSize;
                _liveDirtyRects.Clear();
                _liveDirtyRects.Add(new DeskDirtyRect(0, 0, w, h));
                diff = new DeskScreenDiffResult(w, h, _orchestrator.Options.TileSize, tilesX * tilesY, tilesX * tilesY, _liveDirtyRects, 0.0);
                _liveHasBaseline = true;
            }
            else
            {
                diff = DeskScreenDiffDetector.CompareBgra32(
                    _livePrevFrame.AsSpan(0, byteLen),
                    _liveCurrFrame.AsSpan(0, byteLen),
                    w,
                    h,
                    _liveDirtyRects,
                    _orchestrator.Options.TileSize,
                    mergeHorizontalRuns: true,
                    channelTolerance: _orchestrator.Options.ChannelTolerance);
            }

            DeskDirtyRect hashRegion = diff.UnionBounds ?? new DeskDirtyRect(0, 0, w, h);
            ulong hash = DeskScreenDiffDetector.ComputeRegionHashBgra32(_liveCurrFrame.AsSpan(0, byteLen), w, h, hashRegion);
            (_livePrevFrame, _liveCurrFrame) = (_liveCurrFrame, _livePrevFrame);

            DeskDirtyRect? union = diff.UnionBounds;
            var dto = new DeskLiveCaptureDto(
                true,
                _liveCapturer.BackendName,
                w,
                h,
                diff.HasChanged,
                diff.DirtyTiles,
                diff.TotalTiles,
                diff.SkipRatio,
                captureMs,
                diff.ElapsedMs,
                hash.ToString("X16"),
                union.HasValue ? new DeskDirtyRectDto(union.Value.X, union.Value.Y, union.Value.Width, union.Value.Height) : null,
                dryRun);
            return JsonResult(dto, DeskMcpJsonContext.Default.DeskLiveCaptureDto, isError: false);
        }
    }

    private McpToolCallResult HandleCaptureDiff()
    {
        DeskScreenDiffResult diff = _orchestrator.CaptureAndDiff(out CaptureStatus status);
        var rectDtos = new DeskDirtyRectDto[diff.DirtyRects.Count];
        for (int i = 0; i < diff.DirtyRects.Count; i++)
        {
            DeskDirtyRect r = diff.DirtyRects[i];
            rectDtos[i] = new DeskDirtyRectDto(r.X, r.Y, r.Width, r.Height);
        }

        var dto = new DeskCaptureDiffDto(
            status.ToString(),
            diff.HasChanged,
            diff.Width,
            diff.Height,
            diff.TileSize,
            diff.TotalTiles,
            diff.DirtyTiles,
            diff.SkipRatio,
            diff.ElapsedMs,
            rectDtos);
        return JsonResult(dto, DeskMcpJsonContext.Default.DeskCaptureDiffDto, isError: false);
    }

    private McpToolCallResult HandlePlanStep(JsonElement args)
    {
        if (!TryExtractSteps(args, out List<DeskPlanStep> steps, out string? error))
            return ErrorResult(error ?? "Missing 'steps' or 'ril' argument.");

        DeskPlanValidationResult validation = _orchestrator.ValidatePlan(new DeskActionPlan(steps));
        var dtos = new DeskPlanStepValidationDto[validation.Steps.Count];
        for (int i = 0; i < validation.Steps.Count; i++)
        {
            DeskValidatedStep s = validation.Steps[i];
            dtos[i] = new DeskPlanStepValidationDto(
                s.Index,
                s.RawAction,
                s.IsValidRil,
                s.Policy.Risk.ToString(),
                s.Policy.RuleId,
                s.ParseError ?? s.Policy.Reason,
                s.Policy.IsAllowed,
                s.Policy.RequiresApproval,
                s.Checkpoint.ToString());
        }

        var result = new DeskPlanValidationDto(
            validation.IsFullyValid,
            validation.AllStepsAllowed,
            validation.RequiresAnyApproval,
            validation.HasBlockedSteps,
            dtos);
        return JsonResult(result, DeskMcpJsonContext.Default.DeskPlanValidationDto, isError: !validation.IsFullyValid || validation.HasBlockedSteps);
    }

    private async Task<McpToolCallResult> HandleExecuteRilAsync(JsonElement args, CancellationToken ct)
    {
        if (_liveInputDriver is not null)
        {
            var (cx, cy) = _liveInputDriver.GetCursorPosition();
            if (!_orchestrator.TakeoverGuard.ObservePointerPosition(cx, cy, isInjected: false))
            {
                var trippedDto = new DeskExecuteRilDto(
                    false, false, false, true, false,
                    _orchestrator.TakeoverGuard.TripReason ?? "Physical mouse takeover detected from live OS cursor.",
                    0, 0, 0, 0.0);
                return JsonResult(trippedDto, DeskMcpJsonContext.Default.DeskExecuteRilDto, isError: true);
            }
        }

        if (!TryExtractSteps(args, out List<DeskPlanStep> steps, out string? error))
            return ErrorResult(error ?? "Missing 'ril' or 'steps' argument.");

        Dictionary<int, string>? approvals = null;
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("approvalToken", out JsonElement tokEl) &&
            tokEl.ValueKind == JsonValueKind.String)
        {
            string? token = tokEl.GetString();
            if (!string.IsNullOrWhiteSpace(token))
            {
                approvals = new Dictionary<int, string>(1) { [0] = token };
            }
        }

        int estimatedTokens = GetOptionalInt(args, "estimatedTokens", 0);
        var plan = new DeskActionPlan(steps, EstimatedTokens: Math.Max(0, estimatedTokens));
        DeskPlanExecutionResult exec = await _orchestrator.ExecutePlanAsync(plan, approvals, ct).ConfigureAwait(false);

        int executed = 0;
        int blocked = 0;
        for (int i = 0; i < exec.Steps.Count; i++)
        {
            if (exec.Steps[i].Executed) executed++;
            if (!exec.Steps[i].Policy.IsAllowed) blocked++;
        }

        var dto = new DeskExecuteRilDto(
            exec.Completed,
            exec.CompletedWithDone,
            exec.StoppedAtCheckpoint,
            exec.AbortedByTakeover,
            exec.AbortedByPolicy,
            exec.TerminationReason,
            executed,
            blocked,
            exec.LastDiff?.DirtyTiles ?? 0,
            exec.Telemetry.TotalDurationMs);

        return JsonResult(dto, DeskMcpJsonContext.Default.DeskExecuteRilDto, isError: !exec.Completed);
    }

    private async Task<McpToolCallResult> HandleUndoAsync(JsonElement args, CancellationToken ct)
    {
        int count = Math.Clamp(GetOptionalInt(args, "count", 1), 1, 64);
        DeskUndoResult undo = await _orchestrator.UndoJournal.UndoLastAsync(count, ct).ConfigureAwait(false);
        var dto = new DeskUndoDto(
            undo.RequestedCount,
            undo.UndoneCount,
            undo.HooksExecuted,
            undo.HooksFailed,
            undo.InverseRilHints,
            _orchestrator.UndoJournal.Count);
        return JsonResult(dto, DeskMcpJsonContext.Default.DeskUndoDto, isError: undo.HooksFailed > 0);
    }

    private McpToolCallResult HandleStatus()
    {
        MouseTakeoverSnapshot takeover = _orchestrator.TakeoverGuard.GetSnapshot();
        DeskVoiceGuardStatus voice = _orchestrator.VoiceGuard.GetStatus();
        DeskLoopTelemetry tel = _orchestrator.GetTelemetry();

        var dto = new DeskStatusDto(
            takeover.IsTripped,
            takeover.TripReason,
            _orchestrator.UndoJournal.Count,
            voice.IsArmed,
            voice.RequirePushToTalk,
            voice.CircuitBreakerTripped,
            voice.ActionsConsumed,
            voice.MaxActionsPerSession,
            voice.TokensConsumed,
            voice.MaxTokensPerSession,
            tel.FramesCaptured,
            tel.FramesSkipped,
            tel.TileSkipRatio,
            tel.LastDiffLatencyMs,
            tel.LookaheadBatchesExecuted,
            tel.ActionsExecuted,
            tel.ActionsBlocked);
        return JsonResult(dto, DeskMcpJsonContext.Default.DeskStatusDto, isError: false);
    }

    private McpToolCallResult HandleArmVoice(JsonElement args)
    {
        bool ptt = GetOptionalBool(args, "pushToTalkPressed", false);
        bool mediaPlaying = GetOptionalBool(args, "isSystemAudioPlaying", false);
        bool ok = _orchestrator.VoiceGuard.TryArm(ptt, mediaPlaying, out string? rejectReason);
        DeskVoiceGuardStatus status = _orchestrator.VoiceGuard.GetStatus();
        var dto = new DeskVoiceActionDto(
            status.IsArmed,
            ok ? "Voice trigger armed." : (rejectReason ?? "Voice trigger rejected."),
            status.SecondsUntilAutoMute);
        return JsonResult(dto, DeskMcpJsonContext.Default.DeskVoiceActionDto, isError: !ok);
    }

    private McpToolCallResult HandleDisarm(JsonElement args)
    {
        string reason = GetOptionalString(args, "reason") ?? "Disarmed via MCP desk_disarm.";
        _orchestrator.VoiceGuard.Disarm(reason);
        if (GetOptionalBool(args, "tripKillSwitch", false))
            _orchestrator.TakeoverGuard.Trip(reason);

        var dto = new DeskVoiceActionDto(false, reason, 0.0);
        return JsonResult(dto, DeskMcpJsonContext.Default.DeskVoiceActionDto, isError: false);
    }

    private static bool TryExtractSteps(JsonElement args, out List<DeskPlanStep> steps, out string? error)
    {
        steps = [];
        error = null;
        if (args.ValueKind != JsonValueKind.Object)
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        if (args.TryGetProperty("ril", out JsonElement rilEl) && rilEl.ValueKind == JsonValueKind.String)
        {
            string? raw = rilEl.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                steps.Add(new DeskPlanStep(raw, ParseCheckpoint(GetOptionalString(args, "checkpoint"))));
                return true;
            }
        }

        if (args.TryGetProperty("steps", out JsonElement stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in stepsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? raw = item.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                        steps.Add(new DeskPlanStep(raw));
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         item.TryGetProperty("ril", out JsonElement innerRil) &&
                         innerRil.ValueKind == JsonValueKind.String)
                {
                    string? raw = innerRil.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        DeskCheckpointMode cp = ParseCheckpoint(GetOptionalString(item, "checkpoint"));
                        steps.Add(new DeskPlanStep(raw, cp, Note: GetOptionalString(item, "note")));
                    }
                }
            }
            if (steps.Count > 0)
                return true;
        }

        error = "Provide either 'ril' (string) or non-empty 'steps' (array).";
        return false;
    }

    private static DeskCheckpointMode ParseCheckpoint(string? raw) => raw?.ToLowerInvariant() switch
    {
        "dirtytilechange" or "dirty_tile" => DeskCheckpointMode.DirtyTileChange,
        "waitandverify" or "wait_verify" => DeskCheckpointMode.WaitAndVerify,
        "alwaysverify" or "always" => DeskCheckpointMode.AlwaysVerify,
        _ => DeskCheckpointMode.None
    };

    private static string? GetOptionalString(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out JsonElement el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int GetOptionalInt(JsonElement obj, string prop, int fallback) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out JsonElement el) &&
        el.TryGetInt32(out int val)
            ? val
            : fallback;

    private static bool GetOptionalBool(JsonElement obj, string prop, bool fallback) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(prop, out JsonElement el) &&
        (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean()
            : fallback;

    private static McpToolCallResult JsonResult<T>(T value, JsonTypeInfo<T> typeInfo, bool isError)
    {
        string text = JsonSerializer.Serialize(value, typeInfo);
        return new McpToolCallResult([new McpToolContentItem("text", text)], isError);
    }

    private static McpToolCallResult ErrorResult(string message) =>
        new([new McpToolContentItem("text", message)], IsError: true);

    private static string SerializeResult<T>(JsonElement? id, T payload, JsonTypeInfo<T> typeInfo)
    {
        JsonElement resultEl = JsonSerializer.SerializeToElement(payload, typeInfo);
        var resp = new McpJsonRpcResponse("2.0", id, Result: resultEl);
        return JsonSerializer.Serialize(resp, DeskMcpJsonContext.Default.McpJsonRpcResponse);
    }

    private static string SerializeError(JsonElement? id, int code, string message)
    {
        var resp = new McpJsonRpcResponse("2.0", id, Error: new McpJsonRpcError(code, message));
        return JsonSerializer.Serialize(resp, DeskMcpJsonContext.Default.McpJsonRpcResponse);
    }

    private static McpToolsListResult BuildToolsList() => new(
    [
        new McpToolDescriptor(
            "desk_capture_diff",
            "Capture the current screen frame and compute SIMD dirty-tile diffs against the previous frame.",
            new McpToolSchema("object", new Dictionary<string, McpSchemaProperty>())),

        new McpToolDescriptor(
            "desk_live_capture",
            "Read-only live OS screen capture + dirty-tile diff telemetry and FNV-1a region digest (zero raw pixels).",
            new McpToolSchema("object", new Dictionary<string, McpSchemaProperty>())),

        new McpToolDescriptor(
            "desk_plan_step",
            "Parse, validate, and policy-classify a single or multi-step FlashCUA RIL lookahead plan without executing.",
            new McpToolSchema(
                "object",
                new Dictionary<string, McpSchemaProperty>
                {
                    ["ril"] = new("string", "Single FlashCUA RIL command (e.g. «click!500,500»)."),
                    ["steps"] = new("array", "Optional array of RIL strings or {ril, checkpoint, note} objects."),
                })),

        new McpToolDescriptor(
            "desk_execute_ril",
            "Execute a validated FlashCUA RIL command or safe lookahead batch honoring DeskActionPolicyGate and MouseTakeoverGuard.",
            new McpToolSchema(
                "object",
                new Dictionary<string, McpSchemaProperty>
                {
                    ["ril"] = new("string", "Single FlashCUA RIL command."),
                    ["steps"] = new("array", "Optional batch of FlashCUA RIL commands."),
                    ["checkpoint"] = new("string", "Optional checkpoint mode: none, dirty_tile, wait_verify, always."),
                    ["approvalToken"] = new("string", "Single-use token for NeedsConfirmation actions (never bypasses Blocked)."),
                    ["estimatedTokens"] = new("integer", "Estimated token spend for session circuit breaker accounting."),
                })),

        new McpToolDescriptor(
            "desk_undo",
            "Roll back the most recent reversible actions recorded in DeskActionUndoJournal.",
            new McpToolSchema(
                "object",
                new Dictionary<string, McpSchemaProperty>
                {
                    ["count"] = new("integer", "Number of recent journal entries to undo (default 1, max 64)."),
                })),

        new McpToolDescriptor(
            "desk_status",
            "Return takeover kill-switch state, undo stack depth, voice trigger status, circuit breaker usage, and dirty-tile skip telemetry.",
            new McpToolSchema("object", new Dictionary<string, McpSchemaProperty>())),

        new McpToolDescriptor(
            "desk_arm_voice",
            "Arm the voice trigger (enforces push-to-talk default and rejects arming during system media playback).",
            new McpToolSchema(
                "object",
                new Dictionary<string, McpSchemaProperty>
                {
                    ["pushToTalkPressed"] = new("boolean", "Whether push-to-talk button is actively pressed."),
                    ["isSystemAudioPlaying"] = new("boolean", "Whether OS media/loopback audio is currently playing."),
                })),

        new McpToolDescriptor(
            "desk_disarm",
            "Immediately disarm the voice trigger and optionally engage the takeover kill-switch.",
            new McpToolSchema(
                "object",
                new Dictionary<string, McpSchemaProperty>
                {
                    ["reason"] = new("string", "Optional disarm reason."),
                    ["tripKillSwitch"] = new("boolean", "Also trip MouseTakeoverGuard to halt autonomous execution."),
                })),
    ]);
}
