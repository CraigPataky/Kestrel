using Kestrel.Config;
using Kestrel.Telemetry;
using Microsoft.Extensions.AI;

namespace Kestrel.Agent;

public readonly record struct WakeTokenSnapshot(
    int Episode,
    int Turns,
    int SubCalls,
    long LastContextInputTokens,
    long PeakContextInputTokens,
    long WakeInputTokens,
    long WakeOutputTokens,
    long WakeTotalTokens,
    bool HasProviderUsage);

public readonly record struct TokenBudgetStatus(
    int MaxContextTokens,
    int MaxWakeTokens,
    bool IsDrowsy,
    bool IsLockdown,
    string State,
    string TriggerDetail);

/// <summary>
/// Tracks live LLM token usage and prompt context growth across a single awake episode,
/// evaluates drowsy/nap-time thresholds from [llm] config, emits telemetry on every LLM call,
/// and resets cleanly to zero when the agent sleeps.
/// </summary>
public sealed class WakeTokenTracker
{
    public const double DrowsyThresholdRatio = 0.80;

    private readonly LoadedConfig _config;
    private readonly ITelemetryBus _bus;
    private readonly object _gate = new();

    private int _episode;
    private int _turns;
    private int _subCalls;
    private long _lastContextInputTokens;
    private long _peakContextInputTokens;
    private long _wakeInputTokens;
    private long _wakeOutputTokens;
    private long _wakeTotalTokens;
    private bool _hasProviderUsage;
    private bool _napLockLatched;
    private string _napLockDetail = string.Empty;

    public WakeTokenTracker(LoadedConfig config, ITelemetryBus bus)
    {
        _config = config;
        _bus = bus;
    }

    public void ResetForWake(int episode, string phase = "WAKE")
    {
        lock (_gate)
        {
            _episode = episode;
            _turns = 0;
            _subCalls = 0;
            _lastContextInputTokens = 0;
            _peakContextInputTokens = 0;
            _wakeInputTokens = 0;
            _wakeOutputTokens = 0;
            _wakeTotalTokens = 0;
            _hasProviderUsage = false;
            _napLockLatched = false;
            _napLockDetail = string.Empty;
        }

        EmitReset(episode, phase);
    }

    public void ResetForSleep(string phase = "SLEEP")
    {
        int episode;
        lock (_gate)
        {
            episode = _episode;
            _turns = 0;
            _subCalls = 0;
            _lastContextInputTokens = 0;
            _peakContextInputTokens = 0;
            _wakeInputTokens = 0;
            _wakeOutputTokens = 0;
            _wakeTotalTokens = 0;
            _hasProviderUsage = false;
            _napLockLatched = false;
            _napLockDetail = string.Empty;
        }

        EmitReset(episode, phase);
    }

    public WakeTokenSnapshot Record(
        string source,
        UsageDetails? usage,
        bool isMainContext,
        int? step = null)
    {
        long turnIn = Math.Max(0, usage?.InputTokenCount ?? 0);
        long turnOut = Math.Max(0, usage?.OutputTokenCount ?? 0);
        long turnTotal = usage?.TotalTokenCount is long declaredTotal && declaredTotal > 0
            ? declaredTotal
            : turnIn + turnOut;
        bool hasUsage = usage is not null &&
                        (usage.InputTokenCount.HasValue || usage.OutputTokenCount.HasValue || usage.TotalTokenCount.HasValue);

        WakeTokenSnapshot snapshot;
        lock (_gate)
        {
            if (hasUsage)
                _hasProviderUsage = true;

            _wakeInputTokens += turnIn;
            _wakeOutputTokens += turnOut;
            _wakeTotalTokens += turnTotal;

            if (isMainContext)
            {
                _turns++;
                if (hasUsage)
                {
                    _lastContextInputTokens = turnIn;
                    if (turnIn > _peakContextInputTokens)
                        _peakContextInputTokens = turnIn;
                }
            }
            else
            {
                _subCalls++;
            }

            snapshot = CreateSnapshotLocked();
        }

        var budget = EvaluateBudget(snapshot);

        _bus.Emit("AGENT_TOKEN_USAGE", new
        {
            reset = false,
            phase = "AWAKE",
            budgetState = budget.State,
            maxContextTokens = budget.MaxContextTokens,
            maxWakeTokens = budget.MaxWakeTokens,
            episode = snapshot.Episode,
            step,
            source,
            isMainContext,
            hasUsage,
            turnInputTokens = turnIn,
            turnOutputTokens = turnOut,
            turnTotalTokens = turnTotal,
            contextInputTokens = snapshot.LastContextInputTokens,
            peakContextInputTokens = snapshot.PeakContextInputTokens,
            wakeInputTokens = snapshot.WakeInputTokens,
            wakeOutputTokens = snapshot.WakeOutputTokens,
            wakeTotalTokens = snapshot.WakeTotalTokens,
            turns = snapshot.Turns,
            subCalls = snapshot.SubCalls,
            utc = DateTimeOffset.UtcNow
        });

        return snapshot;
    }

    public WakeTokenSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return CreateSnapshotLocked();
        }
    }

    public TokenBudgetStatus EvaluateBudget(WakeTokenSnapshot snapshot)
    {
        var maxCtx = Math.Max(0, _config.Options.Llm.MaxContextTokens);
        var maxWake = Math.Max(0, _config.Options.Llm.MaxWakeTokens);

        bool ctxLock = maxCtx > 0 && snapshot.LastContextInputTokens >= maxCtx;
        bool wakeLock = maxWake > 0 && snapshot.WakeTotalTokens >= maxWake;

        if (ctxLock || wakeLock)
        {
            var detail = BuildTriggerDetail(snapshot, maxCtx, maxWake, ctxHit: ctxLock, wakeHit: wakeLock);
            lock (_gate)
            {
                if (!_napLockLatched)
                {
                    _napLockLatched = true;
                    _napLockDetail = detail;
                }
            }
            return new TokenBudgetStatus(maxCtx, maxWake, IsDrowsy: false, IsLockdown: true, State: "NAP_LOCK", TriggerDetail: detail);
        }

        lock (_gate)
        {
            if (_napLockLatched)
            {
                return new TokenBudgetStatus(maxCtx, maxWake, IsDrowsy: false, IsLockdown: true, State: "NAP_LOCK", TriggerDetail: _napLockDetail);
            }
        }

        double ctxRatio = maxCtx > 0 ? (double)snapshot.LastContextInputTokens / maxCtx : 0.0;
        double wakeRatio = maxWake > 0 ? (double)snapshot.WakeTotalTokens / maxWake : 0.0;
        bool ctxDrowsy = maxCtx > 0 && ctxRatio >= DrowsyThresholdRatio;
        bool wakeDrowsy = maxWake > 0 && wakeRatio >= DrowsyThresholdRatio;

        if (ctxDrowsy || wakeDrowsy)
        {
            var detail = BuildTriggerDetail(snapshot, maxCtx, maxWake, ctxHit: ctxDrowsy, wakeHit: wakeDrowsy);
            return new TokenBudgetStatus(maxCtx, maxWake, IsDrowsy: true, IsLockdown: false, State: "DROWSY", TriggerDetail: detail);
        }

        return new TokenBudgetStatus(maxCtx, maxWake, IsDrowsy: false, IsLockdown: false, State: "OK", TriggerDetail: string.Empty);
    }

    private static string BuildTriggerDetail(
        WakeTokenSnapshot snap,
        int maxCtx,
        int maxWake,
        bool ctxHit,
        bool wakeHit)
    {
        var parts = new List<string>(2);
        if (ctxHit && maxCtx > 0)
        {
            var pct = (int)Math.Round(100.0 * snap.LastContextInputTokens / maxCtx);
            parts.Add($"CTX {snap.LastContextInputTokens:N0} / {maxCtx:N0} ({pct}%)");
        }
        if (wakeHit && maxWake > 0)
        {
            var pct = (int)Math.Round(100.0 * snap.WakeTotalTokens / maxWake);
            parts.Add($"WAKE {snap.WakeTotalTokens:N0} / {maxWake:N0} ({pct}%)");
        }
        return string.Join(" | ", parts);
    }

    private WakeTokenSnapshot CreateSnapshotLocked() => new(
        _episode,
        _turns,
        _subCalls,
        _lastContextInputTokens,
        _peakContextInputTokens,
        _wakeInputTokens,
        _wakeOutputTokens,
        _wakeTotalTokens,
        _hasProviderUsage);

    private void EmitReset(int episode, string phase)
    {
        var maxCtx = Math.Max(0, _config.Options.Llm.MaxContextTokens);
        var maxWake = Math.Max(0, _config.Options.Llm.MaxWakeTokens);

        _bus.Emit("AGENT_TOKEN_USAGE", new
        {
            reset = true,
            phase,
            budgetState = "OK",
            maxContextTokens = maxCtx,
            maxWakeTokens = maxWake,
            episode,
            step = (int?)null,
            source = "WakeTokenTracker",
            isMainContext = false,
            hasUsage = true,
            turnInputTokens = 0L,
            turnOutputTokens = 0L,
            turnTotalTokens = 0L,
            contextInputTokens = 0L,
            peakContextInputTokens = 0L,
            wakeInputTokens = 0L,
            wakeOutputTokens = 0L,
            wakeTotalTokens = 0L,
            turns = 0,
            subCalls = 0,
            utc = DateTimeOffset.UtcNow
        });
    }
}
