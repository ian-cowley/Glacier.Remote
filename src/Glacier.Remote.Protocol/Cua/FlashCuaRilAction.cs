namespace Glacier.Remote.Protocol.Cua;

public enum FlashCuaActionKind : byte
{
    Click = 0,
    DoubleClick = 1,
    RightClick = 2,
    Move = 3,
    Drag = 4,
    Type = 5,
    Key = 6,
    Hotkey = 7,
    Scroll = 8,
    Wait = 9,
    Done = 10,
}

public enum FlashCuaScrollDirection : byte
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
}

/// <summary>
/// Parsed FlashCUA RIL GUI action matching <c>GrammarPresets.FlashCuaRilCfg</c>.
/// Coordinates are integer values in [0..9999] (typically 0..1000 normalized or pixel space).
/// </summary>
public sealed record FlashCuaRilAction(
    FlashCuaActionKind Kind,
    int X = 0,
    int Y = 0,
    int X2 = 0,
    int Y2 = 0,
    string? Text = null,
    string[]? Keys = null,
    FlashCuaScrollDirection ScrollDirection = FlashCuaScrollDirection.Down,
    int Amount = 0);

public sealed record FlashCuaStepResult(
    int StepIndex,
    string RawAction,
    FlashCuaRilAction? Action,
    bool CaptureChanged,
    bool Executed,
    bool IsDone,
    string? Error = null);

public sealed record FlashCuaRunSummary(
    bool CompletedWithDone,
    int StepsExecuted,
    int ParseFailures,
    int FramesSkipped,
    string? TerminationReason,
    IReadOnlyList<FlashCuaStepResult> Steps,
    int DirtyTilesTotal = 0,
    int TotalTilesTotal = 0,
    double AverageDiffMs = 0.0,
    bool AbortedByTakeover = false,
    int PolicyBlocks = 0);
