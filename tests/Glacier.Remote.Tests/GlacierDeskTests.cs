namespace Glacier.Remote.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Cua;
using Glacier.Remote.Protocol.Desk;
using Glacier.Remote.Protocol.Wire;
using Xunit;

public sealed class GlacierDeskTests
{
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class MutableCapture(int width, int height) : IScreenCapture
    {
        public byte[] Frame { get; } = new byte[width * height * 4];
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int RefreshRateHz => 60;
        public CaptureStatus NextStatus { get; set; } = CaptureStatus.FrameCaptured;

        public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
        {
            Frame.AsSpan().CopyTo(bgraDestination);
            metadata = new CaptureMetadata(Width, Height, 1, 0, 0, true, false, 0);
            return NextStatus;
        }

        public void MutatePixel(int x, int y, byte value) => Frame[(y * Width + x) * 4] = value;

        public void Dispose() { }
    }

    private sealed class RecordingInjector : IInputInjector
    {
        public List<string> Events { get; } = [];
        public Action? OnAnyInject { get; set; }

        public void InjectMouseMove(in MouseMovePayload payload)
        {
            Events.Add($"move:{payload.NormalizedX},{payload.NormalizedY}");
            OnAnyInject?.Invoke();
        }

        public void InjectMouseButton(in MouseButtonPayload payload)
        {
            Events.Add($"btn:{payload.Button}:{payload.IsDown}");
            OnAnyInject?.Invoke();
        }

        public void InjectMouseWheel(in MouseWheelPayload payload)
        {
            Events.Add($"wheel:{payload.DeltaX}:{payload.DeltaY}");
            OnAnyInject?.Invoke();
        }

        public void InjectKey(in KeyEventPayload payload)
        {
            Events.Add($"key:{payload.ScanCode}:{payload.IsDown}");
            OnAnyInject?.Invoke();
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task Orchestrator_BatchesSafeLookaheadStepsAndStopsAtDirtyTileCheckpoint()
    {
        var capture = new MutableCapture(256, 128);
        var injector = new RecordingInjector();
        var orchestrator = new DeskAgentOrchestrator(capture, injector);

        // Prime baseline frame.
        DeskScreenDiffResult initial = orchestrator.CaptureAndDiff(out _);
        Assert.True(initial.HasChanged);

        // Mutate a single tile before step 1 checkpoint fires.
        var plan = new DeskActionPlan(
        [
            new DeskPlanStep("«click!500,500»", DeskCheckpointMode.None),
            new DeskPlanStep("«type!hello»", DeskCheckpointMode.DirtyTileChange),
            new DeskPlanStep("«key!Enter»", DeskCheckpointMode.None),
        ], EstimatedTokens: 120);

        // Trigger a screen mutation when the key for 'h' is injected.
        bool mutated = false;
        injector.OnAnyInject = () =>
        {
            if (!mutated && injector.Events.Count >= 4)
            {
                mutated = true;
                capture.MutatePixel(10, 10, 255);
            }
        };

        DeskPlanExecutionResult result = await orchestrator.ExecutePlanAsync(plan);
        Assert.True(result.Completed);
        Assert.True(result.StoppedAtCheckpoint);
        Assert.Equal(1, result.CheckpointIndex);
        Assert.Equal(2, result.Steps.Count); // step 2 deferred after dirty-tile checkpoint!
        Assert.NotNull(result.LastDiff);
        Assert.Equal(1, result.LastDiff!.DirtyTiles);
        Assert.Equal(2, orchestrator.UndoJournal.Count);
        Assert.True(result.Telemetry.TileSkipRatio > 0.0);
    }

    [Fact]
    public async Task Orchestrator_AbortsMidBatchOnMouseTakeoverAndRejectsDestructivePlan()
    {
        var capture = new MutableCapture(128, 128);
        var injector = new RecordingInjector();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 31, 6, 0, 0, TimeSpan.Zero));
        var takeover = new MouseTakeoverGuard(takeoverDeltaThresholdPx: 8f, injectionGraceWindow: TimeSpan.FromMilliseconds(50), timeProvider: clock);
        var orchestrator = new DeskAgentOrchestrator(capture, injector, takeoverGuard: takeover);

        // Destructive plan rejected pre-flight with zero injections.
        var badPlan = new DeskActionPlan(
        [
            new DeskPlanStep("«click!100,100»"),
            new DeskPlanStep("«type!rm -rf /important»"),
        ]);
        DeskPlanExecutionResult badRes = await orchestrator.ExecutePlanAsync(badPlan);
        Assert.False(badRes.Completed);
        Assert.True(badRes.AbortedByPolicy);
        Assert.Empty(injector.Events);

        // Mid-batch physical takeover aborts immediately.
        var goodPlan = new DeskActionPlan(
        [
            new DeskPlanStep("«click!100,100»"),
            new DeskPlanStep("«click!200,200»"),
        ]);
        bool tripped = false;
        injector.OnAnyInject = () =>
        {
            if (!tripped && injector.Events.Count >= 3)
            {
                tripped = true;
                clock.Advance(TimeSpan.FromMilliseconds(200));
                Assert.False(takeover.ObservePointerPosition(400f, 400f, isInjected: false));
            }
        };

        DeskPlanExecutionResult aborted = await orchestrator.ExecutePlanAsync(goodPlan);
        Assert.False(aborted.Completed);
        Assert.True(aborted.AbortedByTakeover);
        Assert.Single(aborted.Steps);
    }

    [Fact]
    public async Task LoopController_WithDirtyTileDiff_SkipsIdenticalFramesAndEnforcesPolicy()
    {
        var capture = new MutableCapture(256, 128);
        var injector = new RecordingInjector();
        var gate = new DeskActionPolicyGate();
        var journal = new DeskActionUndoJournal();

        var controller = new FlashCuaLoopController(
            capture,
            injector,
            new FlashCuaLoopOptions
            {
                MaxSteps = 6,
                SkipUnchangedFrames = true,
                UseDirtyTileDiff = true,
                DirtyTileSize = 64,
                PolicyGate = gate,
                UndoJournal = journal,
            });

        int decided = 0;
        FlashCuaRunSummary summary = await controller.RunAsync((_, _, _, step, _) =>
        {
            decided++;
            if (decided == 1)
                return ValueTask.FromResult("«click!200,200»");
            if (decided == 2)
                return ValueTask.FromResult("«done»");
            return ValueTask.FromResult("«done»");
        });

        // Step 0 captures baseline; steps 1..5 have identical pixels so they are skipped via dirty-tile diff.
        Assert.Equal(1, decided);
        Assert.Equal(5, summary.FramesSkipped);
        Assert.True(summary.TotalTilesTotal > 0);
        Assert.Equal(0, summary.DirtyTilesTotal);
        Assert.Equal(1, journal.Count);
    }

    [Fact]
    public async Task DeskMcpServer_EndToEndStdioJsonRpc_HandlesAllSevenToolsAndSafetyRails()
    {
        var capture = new MutableCapture(256, 128);
        var injector = new RecordingInjector();
        var orchestrator = new DeskAgentOrchestrator(capture, injector);
        var server = new DeskMcpServer(orchestrator);

        // 1. initialize + tools/list
        string? initResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        Assert.NotNull(initResp);
        Assert.Contains("glacier-desk-mcp", initResp, StringComparison.Ordinal);

        string? listResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.NotNull(listResp);
        foreach (string tool in new[]
        {
            "desk_capture_diff",
            "desk_plan_step",
            "desk_execute_ril",
            "desk_undo",
            "desk_status",
            "desk_arm_voice",
            "desk_disarm"
        })
        {
            Assert.Contains(tool, listResp, StringComparison.Ordinal);
        }

        // 2. desk_capture_diff
        string? diffResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desk_capture_diff","arguments":{}}}""");
        Assert.Contains("\"isError\":false", diffResp, StringComparison.Ordinal);

        // 3. desk_plan_step classifies blocked action properly
        string? planResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desk_plan_step","arguments":{"steps":["«click!100,100»","«type!rm -rf /»"]}}}""");
        Assert.Contains("\"isError\":true", planResp, StringComparison.Ordinal);
        Assert.Contains("Blocked", planResp, StringComparison.Ordinal);

        // 4. desk_execute_ril executes safe action & rejects blocked
        string? execOk = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"desk_execute_ril","arguments":{"ril":"«scroll!down,3»"}}}""");
        Assert.Contains("\"isError\":false", execOk, StringComparison.Ordinal);

        string? execBad = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"desk_execute_ril","arguments":{"ril":"«hotkey!Ctrl,Alt,Del»"}}}""");
        Assert.Contains("\"isError\":true", execBad, StringComparison.Ordinal);

        // 5. desk_undo rolls back scroll and returns inverse hint
        string? undoResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"desk_undo","arguments":{"count":1}}}""");
        Assert.Contains("\"isError\":false", undoResp, StringComparison.Ordinal);
        Assert.Contains("scroll!up,3", undoResp, StringComparison.Ordinal);

        // 6. desk_arm_voice rejects media playback and accepts clean PTT
        string? armMusic = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"desk_arm_voice","arguments":{"pushToTalkPressed":true,"isSystemAudioPlaying":true}}}""");
        Assert.Contains("\"isError\":true", armMusic, StringComparison.Ordinal);

        string? armOk = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"desk_arm_voice","arguments":{"pushToTalkPressed":true,"isSystemAudioPlaying":false}}}""");
        Assert.Contains("\"isError\":false", armOk, StringComparison.Ordinal);

        // 7. desk_disarm with tripKillSwitch halts subsequent execution
        string? disarmResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"desk_disarm","arguments":{"reason":"emergency stop","tripKillSwitch":true}}}""");
        Assert.Contains("\"isError\":false", disarmResp, StringComparison.Ordinal);

        string? execAfterKill = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"desk_execute_ril","arguments":{"ril":"«click!500,500»"}}}""");
        Assert.Contains("\"isError\":true", execAfterKill, StringComparison.Ordinal);
        Assert.Contains("abortedByTakeover", execAfterKill, StringComparison.Ordinal);

        // 8. desk_status reports tripped state and telemetry
        string? statusResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"desk_status","arguments":{}}}""");
        using var doc = JsonDocument.Parse(statusResp!);
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Contains("takeoverTripped", statusResp, StringComparison.Ordinal);

        // 9. RunStdioAsync stream round-trip
        using var input = new StringReader("""{"jsonrpc":"2.0","id":99,"method":"ping"}""" + "\n");
        using var output = new StringWriter();
        await server.RunStdioAsync(input, output);
        Assert.Contains("\"id\":99", output.ToString(), StringComparison.Ordinal);
    }

    private sealed class StubLiveInputDriver : IDeskLiveInputDriver
    {
        public string BackendName => "StubLiveInput";
        public bool DryRun => true;
        public bool AllowLiveOsInjection => false;
        public (float X, float Y) Cursor { get; set; } = (50f, 50f);
        public (float X, float Y) GetCursorPosition() => Cursor;
        public void Dispose() { }
    }

    [Fact]
    public async Task DeskMcpServer_LiveCaptureToolAndLiveCursorTakeoverHook_WorkEndToEnd()
    {
        var capture = new MutableCapture(256, 128);
        capture.MutatePixel(10, 10, 123);
        var injector = new RecordingInjector();
        var clock = new ManualTimeProvider(new DateTimeOffset(2027, 1, 1, 7, 30, 0, TimeSpan.Zero));
        var takeover = new MouseTakeoverGuard(takeoverDeltaThresholdPx: 10f, injectionGraceWindow: TimeSpan.FromMilliseconds(50), timeProvider: clock);
        var orchestrator = new DeskAgentOrchestrator(capture, injector, takeoverGuard: takeover);
        var liveCap = new ScreenCaptureLiveAdapter(capture, "TestDxgi");
        var liveInput = new StubLiveInputDriver();
        var server = new DeskMcpServer(orchestrator, liveCap, liveInput);

        // tools/list includes desk_live_capture (8 tools total)
        string? listResp = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""");
        Assert.Contains("desk_live_capture", listResp, StringComparison.Ordinal);

        // First live capture establishes baseline
        string? cap1 = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"desk_live_capture","arguments":{}}}""");
        Assert.Contains("\"isError\":false", cap1, StringComparison.Ordinal);
        Assert.Contains("TestDxgi", cap1, StringComparison.Ordinal);
        Assert.Contains("regionHashHex", cap1, StringComparison.Ordinal);
        Assert.Contains("liveInputDryRun", cap1, StringComparison.Ordinal);

        // Second live capture with 1 mutated pixel reports exact dirty tile + non-zero skip ratio
        capture.MutatePixel(140, 80, 250);
        string? cap2 = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"desk_live_capture","arguments":{}}}""");
        using (var rpcDoc = JsonDocument.Parse(cap2!))
        {
            string innerText = rpcDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using var innerDoc = JsonDocument.Parse(innerText);
            Assert.Equal(1, innerDoc.RootElement.GetProperty("dirtyTiles").GetInt32());
            Assert.True(innerDoc.RootElement.GetProperty("changed").GetBoolean());
            Assert.True(innerDoc.RootElement.GetProperty("skipRatio").GetDouble() > 0.0);
            Assert.True(innerDoc.RootElement.GetProperty("liveInputDryRun").GetBoolean());
            Assert.Equal(16, innerDoc.RootElement.GetProperty("regionHashHex").GetString()!.Length);
        }

        // Live cursor position feeds MouseTakeoverGuard before desk_execute_ril
        string? okExec = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"desk_execute_ril","arguments":{"ril":"«wait!1»"}}}""");
        Assert.Contains("\"isError\":false", okExec, StringComparison.Ordinal);

        // External user mouse jump trips kill-switch before next execution
        clock.Advance(TimeSpan.FromMilliseconds(200));
        liveInput.Cursor = (500f, 500f);
        string? blockedExec = await server.HandleMessageAsync("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"desk_execute_ril","arguments":{"ril":"«click!100,100»"}}}""");
        Assert.Contains("\"isError\":true", blockedExec, StringComparison.Ordinal);
        Assert.Contains("abortedByTakeover", blockedExec, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirtyTileAndLookaheadLoop_1080p_CompletesUnder10MsHeadless()
    {
        var capture = new MutableCapture(1920, 1080);
        var injector = new RecordingInjector();
        var orchestrator = new DeskAgentOrchestrator(capture, injector);

        // Baseline + JIT warmup.
        _ = orchestrator.CaptureAndDiff(out _);
        capture.MutatePixel(960, 540, 255);
        _ = orchestrator.CaptureAndDiff(out _);

        var sw = Stopwatch.StartNew();
        const int iterations = 10;
        for (int i = 0; i < iterations; i++)
        {
            capture.MutatePixel(960, 540, (byte)(i + 1));
            var res = await orchestrator.ExecutePlanAsync(new DeskActionPlan(
            [
                new DeskPlanStep("«click!500,500»"),
                new DeskPlanStep("«key!Enter»", DeskCheckpointMode.DirtyTileChange),
            ]));
            Assert.True(res.Completed);
            Assert.Equal(1, res.LastDiff!.DirtyTiles);
        }
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / iterations;
        Assert.True(avgMs < 10.0, $"Expected 1080p dirty-tile + lookahead loop < 10 ms, actual: {avgMs:F3} ms");
    }
}
