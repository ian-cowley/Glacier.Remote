namespace Glacier.Remote.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Cua;
using Glacier.Remote.Protocol.Wire;
using Xunit;

public sealed class FlashCuaTests
{
    [Theory]
    [InlineData("«click!511,413»", FlashCuaActionKind.Click, 511, 413)]
    [InlineData("«double_click!10,20»", FlashCuaActionKind.DoubleClick, 10, 20)]
    [InlineData("«right_click!999,500»", FlashCuaActionKind.RightClick, 999, 500)]
    [InlineData("«move!0,1000»", FlashCuaActionKind.Move, 0, 1000)]
    public void Parser_RoundTripsPointerActions(string raw, FlashCuaActionKind expectedKind, int x, int y)
    {
        Assert.True(FlashCuaRilParser.TryParse(raw, out var action, out var error), error);
        Assert.NotNull(action);
        Assert.Equal(expectedKind, action.Kind);
        Assert.Equal(x, action.X);
        Assert.Equal(y, action.Y);
        Assert.Equal(raw, FlashCuaRilParser.Format(action));
    }

    [Fact]
    public void Parser_RoundTripsAllRemainingVerbsAndRejectsMalformed()
    {
        var cases = new[]
        {
            "«drag!10,20,300,400»",
            "«type!hello world 123»",
            "«key!Enter»",
            "«hotkey!Ctrl,Shift,S»",
            "«scroll!down,3»",
            "«wait!250»",
            "«done»"
        };

        foreach (string raw in cases)
        {
            Assert.True(FlashCuaRilParser.TryParse(raw, out var action, out var err), $"{raw}: {err}");
            Assert.Equal(raw, FlashCuaRilParser.Format(action!));
        }

        Assert.False(FlashCuaRilParser.TryParse("click!10,20", out _, out _));
        Assert.False(FlashCuaRilParser.TryParse("«click!10,20,30»", out _, out _));
        Assert.False(FlashCuaRilParser.TryParse("«unknown!1,2»", out _, out _));
        Assert.False(FlashCuaRilParser.TryParse("«type!bad«char»", out _, out _));
        Assert.False(FlashCuaRilParser.TryParse("«scroll!diagonal,2»", out _, out _));
        Assert.False(FlashCuaRilParser.TryParse("«wait!123456»", out _, out _));
    }

    [Fact]
    public async Task LoopController_ExecutesSequenceAndStopsOnDone()
    {
        var capture = new FakeCapture(32, 24);
        var injector = new RecordingInjector();
        int waitedMs = 0;

        var controller = new FlashCuaLoopController(
            capture,
            injector,
            new FlashCuaLoopOptions
            {
                MaxSteps = 10,
                SkipUnchangedFrames = true,
                ExecutorOptions = new FlashCuaExecutorOptions
                {
                    CoordinateWidth = 1000,
                    CoordinateHeight = 1000,
                    DelayAsync = (ms, _) =>
                    {
                        waitedMs += ms;
                        return Task.CompletedTask;
                    }
                }
            });

        string[] script =
        [
            "«click!500,500»",
            "«type!Hi»",
            "«hotkey!Ctrl,S»",
            "«scroll!down,2»",
            "«wait!150»",
            "«done»"
        ];
        int idx = 0;

        FlashCuaRunSummary summary = await controller.RunAsync((_, w, h, _, _) =>
        {
            Assert.Equal(32, w);
            Assert.Equal(24, h);
            return ValueTask.FromResult(script[idx++]);
        });

        Assert.True(summary.CompletedWithDone);
        Assert.Equal(6, summary.StepsExecuted);
        Assert.Equal(0, summary.ParseFailures);
        Assert.Equal(150, waitedMs);
        Assert.Contains(injector.Events, e => e.StartsWith("move:", StringComparison.Ordinal));
        Assert.Contains(injector.Events, e => e == "btn:Left:1");
        Assert.Contains(injector.Events, e => e == "btn:Left:0");
        Assert.Contains(injector.Events, e => e == "wheel:0:-240");
        // Ctrl down, S down, S up, Ctrl up
        Assert.Contains(injector.Events, e => e == "key:29:1");
        Assert.Contains(injector.Events, e => e == "key:31:1");
    }

    private sealed class FakeCapture(int width, int height) : IScreenCapture
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int RefreshRateHz => 60;

        public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
        {
            bgraDestination.Clear();
            metadata = new CaptureMetadata(Width, Height, 1, 0, 0, true, false, 0);
            return CaptureStatus.FrameCaptured;
        }

        public void Dispose() { }
    }

    private sealed class RecordingInjector : IInputInjector
    {
        public List<string> Events { get; } = [];

        public void InjectMouseMove(in MouseMovePayload payload) =>
            Events.Add($"move:{payload.NormalizedX},{payload.NormalizedY}");

        public void InjectMouseButton(in MouseButtonPayload payload) =>
            Events.Add($"btn:{payload.Button}:{payload.IsDown}");

        public void InjectMouseWheel(in MouseWheelPayload payload) =>
            Events.Add($"wheel:{payload.DeltaX}:{payload.DeltaY}");

        public void InjectKey(in KeyEventPayload payload) =>
            Events.Add($"key:{payload.ScanCode}:{payload.IsDown}");

        public void Dispose() { }
    }
}
