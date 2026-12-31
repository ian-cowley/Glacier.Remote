namespace Glacier.Remote.Protocol.Desk;

using System;

public enum VoiceTriggerDecision : byte
{
    AcceptedSpeech = 0,
    RejectedDisarmed = 1,
    RejectedAutoMutedIdle = 2,
    RejectedSilence = 3,
    RejectedZcrOutOfBand = 4,
    RejectedLoopbackBleed = 5,
    RejectedContinuousMusic = 6,
    RejectedCircuitBreaker = 7,
}

public readonly record struct VoiceFrameAnalysis(
    VoiceTriggerDecision Decision,
    bool IsAccepted,
    float RmsEnergy,
    float EnergyDbfs,
    float ZeroCrossingRate,
    float LoopbackRms,
    int SustainedActiveFrames,
    string Reason);

public readonly record struct DeskVoiceGuardStatus(
    bool IsArmed,
    bool RequirePushToTalk,
    bool SuppressWhenSystemAudioPlaying,
    bool CircuitBreakerTripped,
    string? LastRejectReason,
    int ActionsConsumed,
    int MaxActionsPerSession,
    int TokensConsumed,
    int MaxTokensPerSession,
    int SustainedActiveFrames,
    double IdleTimeoutSeconds,
    double SecondsUntilAutoMute);

/// <summary>
/// Voice and audio-loopback safety guard (FUTURE_RESEARCH item 4.5).
/// Enforces push-to-talk default, local energy/ZCR VAD, OS loopback/music suppression,
/// idle auto-mute timeout, and hard per-session action/token circuit breaker.
/// </summary>
public sealed class DeskVoiceTriggerGuard
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly float[] _energyHistory;
    private int _historyIndex;
    private int _historyCount;

    private bool _isArmed;
    private DateTimeOffset _lastActivityUtc;
    private int _sustainedActiveFrames;
    private int _actionsConsumed;
    private int _tokensConsumed;
    private bool _circuitBreakerTripped;
    private string? _lastRejectReason;

    public bool RequirePushToTalk { get; }
    public bool SuppressWhenSystemAudioPlaying { get; }
    public float SpeechEnergyThresholdDbfs { get; }
    public float MinSpeechZcr { get; }
    public float MaxSpeechZcr { get; }
    public float LoopbackBleedRatio { get; }
    public int MusicMinSustainedFrames { get; }
    public float MusicMaxEnergyCv { get; }
    public TimeSpan IdleAutoMuteTimeout { get; }
    public int MaxActionsPerSession { get; }
    public int MaxTokensPerSession { get; }

    public DeskVoiceTriggerGuard(
        bool requirePushToTalk = true,
        bool suppressWhenSystemAudioPlaying = true,
        float speechEnergyThresholdDbfs = -38.0f,
        float minSpeechZcr = 0.02f,
        float maxSpeechZcr = 0.35f,
        float loopbackBleedRatio = 0.45f,
        int musicMinSustainedFrames = 18,
        float musicMaxEnergyCv = 0.25f,
        TimeSpan? idleAutoMuteTimeout = null,
        int maxActionsPerSession = 100,
        int maxTokensPerSession = 50_000,
        int historyWindowFrames = 32,
        TimeProvider? timeProvider = null)
    {
        if (maxActionsPerSession <= 0) throw new ArgumentOutOfRangeException(nameof(maxActionsPerSession));
        if (maxTokensPerSession <= 0) throw new ArgumentOutOfRangeException(nameof(maxTokensPerSession));
        if (historyWindowFrames < 4) throw new ArgumentOutOfRangeException(nameof(historyWindowFrames));

        RequirePushToTalk = requirePushToTalk;
        SuppressWhenSystemAudioPlaying = suppressWhenSystemAudioPlaying;
        SpeechEnergyThresholdDbfs = speechEnergyThresholdDbfs;
        MinSpeechZcr = minSpeechZcr;
        MaxSpeechZcr = maxSpeechZcr;
        LoopbackBleedRatio = loopbackBleedRatio;
        MusicMinSustainedFrames = musicMinSustainedFrames;
        MusicMaxEnergyCv = musicMaxEnergyCv;
        IdleAutoMuteTimeout = idleAutoMuteTimeout ?? TimeSpan.FromSeconds(15);
        MaxActionsPerSession = maxActionsPerSession;
        MaxTokensPerSession = maxTokensPerSession;
        _energyHistory = new float[historyWindowFrames];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryArm(bool pushToTalkPressed, bool isSystemAudioPlaying, out string? rejectReason)
    {
        lock (_gate)
        {
            if (_circuitBreakerTripped)
            {
                rejectReason = "Session circuit breaker is tripped; reset session before re-arming.";
                _lastRejectReason = rejectReason;
                return false;
            }

            if (RequirePushToTalk && !pushToTalkPressed)
            {
                rejectReason = "Push-to-talk must be pressed to arm voice trigger.";
                _lastRejectReason = rejectReason;
                return false;
            }

            if (SuppressWhenSystemAudioPlaying && isSystemAudioPlaying)
            {
                rejectReason = "System audio/media playback detected; refusing to arm open mic against loopback/lyrics.";
                _lastRejectReason = rejectReason;
                return false;
            }

            _isArmed = true;
            _lastActivityUtc = _timeProvider.GetUtcNow();
            _sustainedActiveFrames = 0;
            _historyCount = 0;
            _historyIndex = 0;
            rejectReason = null;
            return true;
        }
    }

    public void Disarm(string? reason = null)
    {
        lock (_gate)
        {
            _isArmed = false;
            _sustainedActiveFrames = 0;
            if (!string.IsNullOrWhiteSpace(reason))
                _lastRejectReason = reason;
        }
    }

    public void ResetSessionBudget()
    {
        lock (_gate)
        {
            _actionsConsumed = 0;
            _tokensConsumed = 0;
            _circuitBreakerTripped = false;
            _lastRejectReason = null;
        }
    }

    public bool TryConsumeBudget(int actions, int estimatedTokens, out string? rejectReason)
    {
        if (actions < 0) throw new ArgumentOutOfRangeException(nameof(actions));
        if (estimatedTokens < 0) throw new ArgumentOutOfRangeException(nameof(estimatedTokens));

        lock (_gate)
        {
            if (_circuitBreakerTripped)
            {
                rejectReason = "Session action/token circuit breaker is already tripped.";
                _lastRejectReason = rejectReason;
                return false;
            }

            if ((long)_actionsConsumed + actions > MaxActionsPerSession)
            {
                _circuitBreakerTripped = true;
                _isArmed = false;
                rejectReason = $"Exceeded max actions per session ({MaxActionsPerSession}).";
                _lastRejectReason = rejectReason;
                return false;
            }

            if ((long)_tokensConsumed + estimatedTokens > MaxTokensPerSession)
            {
                _circuitBreakerTripped = true;
                _isArmed = false;
                rejectReason = $"Exceeded max tokens per session ({MaxTokensPerSession}).";
                _lastRejectReason = rejectReason;
                return false;
            }

            _actionsConsumed += actions;
            _tokensConsumed += estimatedTokens;
            rejectReason = null;
            return true;
        }
    }

    public VoiceFrameAnalysis AnalyzePcmFrame(
        ReadOnlySpan<float> samples,
        float loopbackRms = 0f,
        bool isSystemAudioPlaying = false)
    {
        double sumSq = 0.0;
        int zeroCrossings = 0;
        float prev = 0f;

        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            sumSq += s * s;
            if (i > 0 && ((prev >= 0f && s < 0f) || (prev < 0f && s >= 0f)))
                zeroCrossings++;
            prev = s;
        }

        float rms = samples.Length > 0 ? MathF.Sqrt((float)(sumSq / samples.Length)) : 0f;
        float dbfs = rms > 1e-7f ? 20f * MathF.Log10(rms) : -140f;
        float zcr = samples.Length > 1 ? zeroCrossings / (float)(samples.Length - 1) : 0f;

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_circuitBreakerTripped)
                return Reject(VoiceTriggerDecision.RejectedCircuitBreaker, rms, dbfs, zcr, loopbackRms, "Session circuit breaker tripped.");

            if (!_isArmed)
                return Reject(VoiceTriggerDecision.RejectedDisarmed, rms, dbfs, zcr, loopbackRms, "Voice trigger is disarmed (push-to-talk default).");

            if (now - _lastActivityUtc >= IdleAutoMuteTimeout)
            {
                _isArmed = false;
                _sustainedActiveFrames = 0;
                return Reject(VoiceTriggerDecision.RejectedAutoMutedIdle, rms, dbfs, zcr, loopbackRms, "Idle auto-mute timeout elapsed.");
            }

            if (dbfs < SpeechEnergyThresholdDbfs)
            {
                _sustainedActiveFrames = Math.Max(0, _sustainedActiveFrames - 1);
                PushEnergy(rms);
                return Reject(VoiceTriggerDecision.RejectedSilence, rms, dbfs, zcr, loopbackRms, "Frame energy below speech threshold.");
            }

            _sustainedActiveFrames++;
            PushEnergy(rms);

            if (SuppressWhenSystemAudioPlaying && isSystemAudioPlaying)
            {
                bool loopbackDominant = loopbackRms >= rms * LoopbackBleedRatio || loopbackRms > 0.01f;
                if (loopbackDominant)
                    return Reject(VoiceTriggerDecision.RejectedLoopbackBleed, rms, dbfs, zcr, loopbackRms, "OS audio loopback/media bleed suppressed.");
            }

            if (_sustainedActiveFrames >= MusicMinSustainedFrames && ComputeEnergyCv() <= MusicMaxEnergyCv)
                return Reject(VoiceTriggerDecision.RejectedContinuousMusic, rms, dbfs, zcr, loopbackRms, "Continuous low-variance music/media bed suppressed.");

            if (zcr < MinSpeechZcr || zcr > MaxSpeechZcr)
                return Reject(VoiceTriggerDecision.RejectedZcrOutOfBand, rms, dbfs, zcr, loopbackRms, $"ZCR {zcr:F3} outside speech band [{MinSpeechZcr:F2}, {MaxSpeechZcr:F2}].");

            _lastActivityUtc = now;
            return new VoiceFrameAnalysis(
                VoiceTriggerDecision.AcceptedSpeech,
                true,
                rms,
                dbfs,
                zcr,
                loopbackRms,
                _sustainedActiveFrames,
                "Valid human speech frame accepted.");
        }
    }

    public DeskVoiceGuardStatus GetStatus()
    {
        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_isArmed && now - _lastActivityUtc >= IdleAutoMuteTimeout)
            {
                _isArmed = false;
                _sustainedActiveFrames = 0;
                _lastRejectReason = "Idle auto-mute timeout elapsed.";
            }

            double remaining = _isArmed
                ? Math.Max(0.0, (IdleAutoMuteTimeout - (now - _lastActivityUtc)).TotalSeconds)
                : 0.0;

            return new DeskVoiceGuardStatus(
                _isArmed,
                RequirePushToTalk,
                SuppressWhenSystemAudioPlaying,
                _circuitBreakerTripped,
                _lastRejectReason,
                _actionsConsumed,
                MaxActionsPerSession,
                _tokensConsumed,
                MaxTokensPerSession,
                _sustainedActiveFrames,
                IdleAutoMuteTimeout.TotalSeconds,
                remaining);
        }
    }

    private void PushEnergy(float rms)
    {
        _energyHistory[_historyIndex] = rms;
        _historyIndex = (_historyIndex + 1) % _energyHistory.Length;
        if (_historyCount < _energyHistory.Length)
            _historyCount++;
    }

    private float ComputeEnergyCv()
    {
        if (_historyCount < 4) return 1.0f;
        double sum = 0.0;
        for (int i = 0; i < _historyCount; i++)
            sum += _energyHistory[i];
        double mean = sum / _historyCount;
        if (mean <= 1e-6) return 1.0f;

        double varSum = 0.0;
        for (int i = 0; i < _historyCount; i++)
        {
            double diff = _energyHistory[i] - mean;
            varSum += diff * diff;
        }
        return (float)(Math.Sqrt(varSum / _historyCount) / mean);
    }

    private VoiceFrameAnalysis Reject(
        VoiceTriggerDecision decision,
        float rms,
        float dbfs,
        float zcr,
        float loopbackRms,
        string reason)
    {
        _lastRejectReason = reason;
        return new VoiceFrameAnalysis(decision, false, rms, dbfs, zcr, loopbackRms, _sustainedActiveFrames, reason);
    }
}
