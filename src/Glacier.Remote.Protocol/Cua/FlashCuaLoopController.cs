namespace Glacier.Remote.Protocol.Cua;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;

public sealed class FlashCuaLoopOptions
{
    public int MaxSteps { get; init; } = 32;
    public int CaptureTimeoutMs { get; init; } = 250;
    public int MaxConsecutiveParseFailures { get; init; } = 3;
    public bool SkipUnchangedFrames { get; init; } = false;
    public FlashCuaExecutorOptions ExecutorOptions { get; init; } = new();
}

/// <summary>
/// Bounded perceive -> grammar-constrained action -> execute loop controller for AI-driven UI automation.
/// Reuses a single BGRA32 framebuffer across steps with zero per-step frame allocations.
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
        byte[] frameBuffer = new byte[checked(width * height * 4)];

        var steps = new List<FlashCuaStepResult>(Math.Min(32, Math.Max(1, _options.MaxSteps)));
        int consecutiveParseFailures = 0;
        int totalParseFailures = 0;
        int framesSkipped = 0;
        bool hasCapturedOnce = false;

        for (int step = 0; step < _options.MaxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CaptureStatus status = _capture.TryAcquireFrame(frameBuffer, _options.CaptureTimeoutMs, out CaptureMetadata meta);
            bool changed = status is CaptureStatus.FrameCaptured or CaptureStatus.AccessLostReinitialized;
            if (changed)
            {
                hasCapturedOnce = true;
                if (meta.Width > 0 && meta.Height > 0 && meta.Width * meta.Height * 4 <= frameBuffer.Length)
                {
                    width = meta.Width;
                    height = meta.Height;
                }
            }
            else if (_options.SkipUnchangedFrames && hasCapturedOnce && status == CaptureStatus.NoChange)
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
                        Steps: steps);
                }
                continue;
            }

            consecutiveParseFailures = 0;
            if (action.Kind == FlashCuaActionKind.Done)
            {
                steps.Add(new FlashCuaStepResult(step, raw, action, changed, Executed: true, IsDone: true));
                return new FlashCuaRunSummary(
                    CompletedWithDone: true,
                    StepsExecuted: steps.Count,
                    ParseFailures: totalParseFailures,
                    FramesSkipped: framesSkipped,
                    TerminationReason: "Completed with «done».",
                    Steps: steps);
            }

            await _executor.ExecuteAsync(action, cancellationToken).ConfigureAwait(false);
            steps.Add(new FlashCuaStepResult(step, raw, action, changed, Executed: true, IsDone: false));
        }

        return new FlashCuaRunSummary(
            CompletedWithDone: false,
            StepsExecuted: steps.Count,
            ParseFailures: totalParseFailures,
            FramesSkipped: framesSkipped,
            TerminationReason: $"Reached max steps ({_options.MaxSteps}).",
            Steps: steps);
    }
}
