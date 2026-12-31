namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Threading;
using Glacier.Remote.Protocol.Wire;

public readonly record struct MouseTakeoverEvent(
    string Reason,
    float UserDeltaPx,
    float CursorX,
    float CursorY,
    DateTimeOffset TimestampUtc);

public readonly record struct MouseTakeoverSnapshot(
    bool IsTripped,
    string? TripReason,
    float LastUserDeltaPx,
    float LastCursorX,
    float LastCursorY,
    bool HasExpectedPosition,
    int InjectedMoveDepth,
    long TripCount);

/// <summary>
/// Physical mouse-takeover kill-switch for autonomous FlashCUA execution.
/// Immediately trips if external user cursor movement exceeds <see cref="TakeoverDeltaThresholdPx"/>
/// outside an active injected move window.
/// </summary>
public sealed class MouseTakeoverGuard
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _graceWindow;

    private bool _isTripped;
    private string? _tripReason;
    private long _tripCount;
    private float _lastUserDeltaPx;
    private float _lastCursorX;
    private float _lastCursorY;
    private bool _hasLastCursor;
    private float _expectedX;
    private float _expectedY;
    private bool _hasExpected;
    private int _injectedDepth;
    private DateTimeOffset _graceUntilUtc = DateTimeOffset.MinValue;

    public float TakeoverDeltaThresholdPx { get; }
    public TimeSpan GraceWindow => _graceWindow;

    public bool IsTripped
    {
        get { lock (_gate) return _isTripped; }
    }

    public string? TripReason
    {
        get { lock (_gate) return _tripReason; }
    }

    public event Action<MouseTakeoverEvent>? TakeoverTripped;

    public MouseTakeoverGuard(
        float takeoverDeltaThresholdPx = 12.0f,
        TimeSpan? injectionGraceWindow = null,
        TimeProvider? timeProvider = null)
    {
        if (takeoverDeltaThresholdPx <= 0f || !float.IsFinite(takeoverDeltaThresholdPx))
            throw new ArgumentOutOfRangeException(nameof(takeoverDeltaThresholdPx), "Threshold must be finite and positive.");

        TakeoverDeltaThresholdPx = takeoverDeltaThresholdPx;
        _graceWindow = injectionGraceWindow ?? TimeSpan.FromMilliseconds(250);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public InjectedMoveScope BeginInjectedMove(float targetX, float targetY)
    {
        lock (_gate)
        {
            _injectedDepth++;
            _expectedX = targetX;
            _expectedY = targetY;
            _hasExpected = true;
            _lastCursorX = targetX;
            _lastCursorY = targetY;
            _hasLastCursor = true;
            _graceUntilUtc = _timeProvider.GetUtcNow() + _graceWindow;
        }
        return new InjectedMoveScope(this);
    }

    public InjectedMoveScope BeginInjectedMove(in MouseMovePayload payload, int screenWidth, int screenHeight)
    {
        float px = (payload.NormalizedX / (float)ushort.MaxValue) * Math.Max(1, screenWidth);
        float py = (payload.NormalizedY / (float)ushort.MaxValue) * Math.Max(1, screenHeight);
        return BeginInjectedMove(px, py);
    }

    internal void EndInjectedMove()
    {
        lock (_gate)
        {
            if (_injectedDepth > 0)
                _injectedDepth--;
            _graceUntilUtc = _timeProvider.GetUtcNow() + _graceWindow;
        }
    }

    public bool ObservePointerPosition(float x, float y, bool isInjected = false)
    {
        MouseTakeoverEvent? raised = null;
        bool safe = true;

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (isInjected)
            {
                _expectedX = x;
                _expectedY = y;
                _hasExpected = true;
                _lastCursorX = x;
                _lastCursorY = y;
                _hasLastCursor = true;
                _graceUntilUtc = now + _graceWindow;
                return !_isTripped;
            }

            if (_isTripped)
            {
                _lastCursorX = x;
                _lastCursorY = y;
                _hasLastCursor = true;
                return false;
            }

            float delta = 0f;
            bool inInjectedWindow = _injectedDepth > 0 || now <= _graceUntilUtc;

            if (inInjectedWindow && _hasExpected)
            {
                float dx = x - _expectedX;
                float dy = y - _expectedY;
                delta = MathF.Sqrt(dx * dx + dy * dy);
            }
            else if (_hasLastCursor)
            {
                float dx = x - _lastCursorX;
                float dy = y - _lastCursorY;
                delta = MathF.Sqrt(dx * dx + dy * dy);
            }

            _lastCursorX = x;
            _lastCursorY = y;
            _hasLastCursor = true;

            if (delta > TakeoverDeltaThresholdPx)
            {
                _isTripped = true;
                _tripCount++;
                _lastUserDeltaPx = delta;
                _tripReason = $"Physical cursor takeover detected (delta {delta:F1}px > {TakeoverDeltaThresholdPx:F1}px).";
                raised = new MouseTakeoverEvent(_tripReason, delta, x, y, now);
                safe = false;
            }
        }

        if (raised.HasValue)
            TakeoverTripped?.Invoke(raised.Value);

        return safe;
    }

    public bool ObservePointerDelta(float dx, float dy, bool isInjected = false)
    {
        MouseTakeoverEvent? raised = null;
        bool safe = true;

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (isInjected)
            {
                _lastCursorX += dx;
                _lastCursorY += dy;
                _expectedX = _lastCursorX;
                _expectedY = _lastCursorY;
                _hasExpected = true;
                _hasLastCursor = true;
                _graceUntilUtc = now + _graceWindow;
                return !_isTripped;
            }

            if (_isTripped)
                return false;

            bool inInjectedWindow = _injectedDepth > 0 || now <= _graceUntilUtc;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            _lastCursorX += dx;
            _lastCursorY += dy;
            _hasLastCursor = true;

            if (!inInjectedWindow && dist > TakeoverDeltaThresholdPx)
            {
                _isTripped = true;
                _tripCount++;
                _lastUserDeltaPx = dist;
                _tripReason = $"Physical pointer delta detected ({dist:F1}px > {TakeoverDeltaThresholdPx:F1}px).";
                raised = new MouseTakeoverEvent(_tripReason, dist, _lastCursorX, _lastCursorY, now);
                safe = false;
            }
        }

        if (raised.HasValue)
            TakeoverTripped?.Invoke(raised.Value);

        return safe;
    }

    public void Trip(string reason, float userDeltaPx = 0f)
    {
        if (string.IsNullOrWhiteSpace(reason))
            reason = "Manual kill-switch engaged.";

        MouseTakeoverEvent evt;
        lock (_gate)
        {
            _isTripped = true;
            _tripCount++;
            _lastUserDeltaPx = userDeltaPx;
            _tripReason = reason;
            evt = new MouseTakeoverEvent(reason, userDeltaPx, _lastCursorX, _lastCursorY, _timeProvider.GetUtcNow());
        }

        TakeoverTripped?.Invoke(evt);
    }

    public void Reset(string operatorApproval)
    {
        if (string.IsNullOrWhiteSpace(operatorApproval))
            throw new ArgumentException("Reset requires a non-empty operator approval reason.", nameof(operatorApproval));

        lock (_gate)
        {
            _isTripped = false;
            _tripReason = null;
            _lastUserDeltaPx = 0f;
            _hasExpected = false;
            _hasLastCursor = false;
            _injectedDepth = 0;
            _graceUntilUtc = DateTimeOffset.MinValue;
        }
    }

    public MouseTakeoverSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new MouseTakeoverSnapshot(
                _isTripped,
                _tripReason,
                _lastUserDeltaPx,
                _lastCursorX,
                _lastCursorY,
                _hasExpected,
                _injectedDepth,
                _tripCount);
        }
    }

    public readonly struct InjectedMoveScope : IDisposable
    {
        private readonly MouseTakeoverGuard? _guard;
        internal InjectedMoveScope(MouseTakeoverGuard guard) => _guard = guard;
        public void Dispose() => _guard?.EndInjectedMove();
    }
}
