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

/// <summary>
/// Tracks live LLM token usage and prompt context growth across a single awake episode,
/// emitting telemetry on every LLM call and resetting cleanly to zero when the agent sleeps.
/// </summary>
public sealed class WakeTokenTracker
{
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

    public WakeTokenTracker(ITelemetryBus bus)
    {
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

        _bus.Emit("AGENT_TOKEN_USAGE", new
        {
            reset = false,
            phase = "AWAKE",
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
        _bus.Emit("AGENT_TOKEN_USAGE", new
        {
            reset = true,
            phase,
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
