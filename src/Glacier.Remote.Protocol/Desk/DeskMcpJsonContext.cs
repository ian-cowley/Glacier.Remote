namespace Glacier.Remote.Protocol.Desk;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

public sealed record McpJsonRpcRequest(
    [property: JsonPropertyName("jsonrpc")] string? JsonRpc,
    [property: JsonPropertyName("id")] JsonElement? Id,
    [property: JsonPropertyName("method")] string? Method,
    [property: JsonPropertyName("params")] JsonElement? Params);

public sealed record McpJsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message);

public sealed record McpJsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonElement? Id,
    [property: JsonPropertyName("result")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Result = null,
    [property: JsonPropertyName("error")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    McpJsonRpcError? Error = null);

public sealed record McpInitializeResult(
    [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: JsonPropertyName("capabilities")] McpServerCapabilities Capabilities,
    [property: JsonPropertyName("serverInfo")] McpServerInfo ServerInfo);

public sealed record McpServerCapabilities(
    [property: JsonPropertyName("tools")] McpToolsCapability Tools);

public sealed record McpToolsCapability(
    [property: JsonPropertyName("listChanged")] bool ListChanged);

public sealed record McpServerInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

public sealed record McpToolDescriptor(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] McpToolSchema InputSchema);

public sealed record McpToolSchema(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] Dictionary<string, McpSchemaProperty> Properties,
    [property: JsonPropertyName("required")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string[]? Required = null);

public sealed record McpSchemaProperty(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("description")] string Description);

public sealed record McpToolsListResult(
    [property: JsonPropertyName("tools")] IReadOnlyList<McpToolDescriptor> Tools);

public sealed record McpToolContentItem(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

public sealed record McpToolCallResult(
    [property: JsonPropertyName("content")] IReadOnlyList<McpToolContentItem> Content,
    [property: JsonPropertyName("isError")] bool IsError);

public sealed record DeskCaptureDiffDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("hasChanged")] bool HasChanged,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("tileSize")] int TileSize,
    [property: JsonPropertyName("totalTiles")] int TotalTiles,
    [property: JsonPropertyName("dirtyTiles")] int DirtyTiles,
    [property: JsonPropertyName("skipRatio")] double SkipRatio,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("dirtyRects")] IReadOnlyList<DeskDirtyRectDto> DirtyRects);

public sealed record DeskDirtyRectDto(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height);

public sealed record DeskPlanStepValidationDto(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("rawAction")] string RawAction,
    [property: JsonPropertyName("isValidRil")] bool IsValidRil,
    [property: JsonPropertyName("risk")] string Risk,
    [property: JsonPropertyName("ruleId")] string RuleId,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("isAllowed")] bool IsAllowed,
    [property: JsonPropertyName("requiresApproval")] bool RequiresApproval,
    [property: JsonPropertyName("checkpoint")] string Checkpoint);

public sealed record DeskPlanValidationDto(
    [property: JsonPropertyName("isFullyValid")] bool IsFullyValid,
    [property: JsonPropertyName("allStepsAllowed")] bool AllStepsAllowed,
    [property: JsonPropertyName("requiresAnyApproval")] bool RequiresAnyApproval,
    [property: JsonPropertyName("hasBlockedSteps")] bool HasBlockedSteps,
    [property: JsonPropertyName("steps")] IReadOnlyList<DeskPlanStepValidationDto> Steps);

public sealed record DeskExecuteRilDto(
    [property: JsonPropertyName("completed")] bool Completed,
    [property: JsonPropertyName("completedWithDone")] bool CompletedWithDone,
    [property: JsonPropertyName("stoppedAtCheckpoint")] bool StoppedAtCheckpoint,
    [property: JsonPropertyName("abortedByTakeover")] bool AbortedByTakeover,
    [property: JsonPropertyName("abortedByPolicy")] bool AbortedByPolicy,
    [property: JsonPropertyName("terminationReason")] string TerminationReason,
    [property: JsonPropertyName("actionsExecuted")] int ActionsExecuted,
    [property: JsonPropertyName("actionsBlocked")] int ActionsBlocked,
    [property: JsonPropertyName("dirtyTiles")] int DirtyTiles,
    [property: JsonPropertyName("totalDurationMs")] double TotalDurationMs);

public sealed record DeskUndoDto(
    [property: JsonPropertyName("requestedCount")] int RequestedCount,
    [property: JsonPropertyName("undoneCount")] int UndoneCount,
    [property: JsonPropertyName("hooksExecuted")] int HooksExecuted,
    [property: JsonPropertyName("hooksFailed")] int HooksFailed,
    [property: JsonPropertyName("inverseRilHints")] IReadOnlyList<string> InverseRilHints,
    [property: JsonPropertyName("remainingCount")] int RemainingCount);

public sealed record DeskStatusDto(
    [property: JsonPropertyName("takeoverTripped")] bool TakeoverTripped,
    [property: JsonPropertyName("takeoverReason")] string? TakeoverReason,
    [property: JsonPropertyName("undoDepth")] int UndoDepth,
    [property: JsonPropertyName("voiceArmed")] bool VoiceArmed,
    [property: JsonPropertyName("requirePushToTalk")] bool RequirePushToTalk,
    [property: JsonPropertyName("circuitBreakerTripped")] bool CircuitBreakerTripped,
    [property: JsonPropertyName("actionsConsumed")] int ActionsConsumed,
    [property: JsonPropertyName("maxActionsPerSession")] int MaxActionsPerSession,
    [property: JsonPropertyName("tokensConsumed")] int TokensConsumed,
    [property: JsonPropertyName("maxTokensPerSession")] int MaxTokensPerSession,
    [property: JsonPropertyName("framesCompared")] long FramesCompared,
    [property: JsonPropertyName("framesSkipped")] long FramesSkipped,
    [property: JsonPropertyName("tileSkipRatio")] double TileSkipRatio,
    [property: JsonPropertyName("lastDiffElapsedMs")] double LastDiffElapsedMs,
    [property: JsonPropertyName("lookaheadBatchesExecuted")] int LookaheadBatchesExecuted,
    [property: JsonPropertyName("actionsExecuted")] int ActionsExecuted,
    [property: JsonPropertyName("actionsBlocked")] int ActionsBlocked);

public sealed record DeskLiveCaptureDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("changed")] bool Changed,
    [property: JsonPropertyName("dirtyTiles")] int DirtyTiles,
    [property: JsonPropertyName("totalTiles")] int TotalTiles,
    [property: JsonPropertyName("skipRatio")] double SkipRatio,
    [property: JsonPropertyName("captureMs")] double CaptureMs,
    [property: JsonPropertyName("diffMs")] double DiffMs,
    [property: JsonPropertyName("regionHashHex")] string RegionHashHex,
    [property: JsonPropertyName("unionBounds")] DeskDirtyRectDto? UnionBounds,
    [property: JsonPropertyName("liveInputDryRun")] bool LiveInputDryRun,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record DeskVoiceActionDto(
    [property: JsonPropertyName("armed")] bool Armed,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("secondsUntilAutoMute")] double SecondsUntilAutoMute);

public sealed record DeskPingResult();

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(McpJsonRpcRequest))]
[JsonSerializable(typeof(McpJsonRpcResponse))]
[JsonSerializable(typeof(McpInitializeResult))]
[JsonSerializable(typeof(McpToolsListResult))]
[JsonSerializable(typeof(McpToolCallResult))]
[JsonSerializable(typeof(DeskPingResult))]
[JsonSerializable(typeof(DeskCaptureDiffDto))]
[JsonSerializable(typeof(DeskLiveCaptureDto))]
[JsonSerializable(typeof(DeskPlanValidationDto))]
[JsonSerializable(typeof(DeskExecuteRilDto))]
[JsonSerializable(typeof(DeskUndoDto))]
[JsonSerializable(typeof(DeskStatusDto))]
[JsonSerializable(typeof(DeskVoiceActionDto))]
public sealed partial class DeskMcpJsonContext : JsonSerializerContext;
