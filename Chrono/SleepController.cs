using System.Text.Json;
using Kestrel.Comms;
using Kestrel.Config;
using Kestrel.Memory;
using Kestrel.Telemetry;

namespace Kestrel.Chrono;

/// <summary>
/// Synchronous, race-free timed sleep controller.
/// Sleep duration is decided by the agent and bounded by [chrono] min/max settings.
/// Operator ForceWake, incoming POP3 mailbox detection during sleep, or loop cancellation interrupts sleep cleanly.
/// </summary>
public sealed class SleepController
{
    private readonly ChronoOptions _cfg;
    private readonly AgentMemoryModule _memory;
    private readonly KestrelMailTools _mail;
    private readonly ITelemetryBus _bus;
    private readonly object _gate = new();

    private CancellationTokenSource? _wakeCts;
    private CancellationTokenSource? _pollNowCts;
    private string? _interruptReason;

    public bool IsSleeping
    {
        get
        {
            lock (_gate)
            {
                return _wakeCts is { IsCancellationRequested: false };
            }
        }
    }

    public double MinSleepMinutes => _cfg.MinSleepMinutes;
    public double MaxSleepMinutes => _cfg.MaxSleepMinutes;

    public SleepController(
        LoadedConfig config,
        AgentMemoryModule memory,
        KestrelMailTools mail,
        ITelemetryBus bus)
    {
        _cfg = config.Options.Chrono;
        _memory = memory;
        _mail = mail;
        _bus = bus;
    }

    public SleepOutcome Sleep(double durationMinutes, string wakeObjective, CancellationToken stopToken)
    {
        const string tool = "SleepController.EnterSleep";
        var sw = ToolTrace.Call(_bus, tool, new { durationMinutes, wakeObjective });

        var clamped = Math.Clamp(durationMinutes, _cfg.MinSleepMinutes, _cfg.MaxSleepMinutes);
        var cleanObjective = string.IsNullOrWhiteSpace(wakeObjective)
            ? "Resume autonomous observation and maintenance."
            : wakeObjective.Trim();

        var wakeUtc = DateTimeOffset.UtcNow.AddMinutes(clamped);

        _memory.SetState("wake_objective", JsonSerializer.Serialize(cleanObjective));
        _memory.SetState("scheduled_wake_utc", JsonSerializer.Serialize(wakeUtc.ToString("O")));
        _memory.WriteAuditEntry("CHRONO", $"Entering sleep for {clamped:F2}m. Next wake objective: {cleanObjective}");

        var initialPollEnabled = _mail.IsSleepPollingEnabled();
        DateTimeOffset? nextPollUtc = initialPollEnabled
            ? DateTimeOffset.UtcNow + MinTimeSpan(TimeSpan.FromMinutes(clamped), _mail.GetPollInterval())
            : null;

        _bus.Emit("CHRONO_STATE", new
        {
            mode = "STANDBY",
            durationMinutes = clamped,
            wakeUtc,
            objective = cleanObjective,
            mailPollEnabled = initialPollEnabled,
            nextMailPollUtc = nextPollUtc
        });

        CancellationTokenSource wakeCts;
        CancellationTokenSource pollNowCts;
        lock (_gate)
        {
            _interruptReason = null;
            wakeCts = new CancellationTokenSource();
            pollNowCts = new CancellationTokenSource();
            _wakeCts = wakeCts;
            _pollNowCts = pollNowCts;
        }

        string reason = "TIMER_EXPIRED";
        bool stopRequested = false;
        WaitHandle[] handles = [stopToken.WaitHandle, wakeCts.Token.WaitHandle, pollNowCts.Token.WaitHandle];

        try
        {
            while (true)
            {
                var now = DateTimeOffset.UtcNow;
                var remaining = wakeUtc - now;
                if (remaining <= TimeSpan.Zero)
                {
                    reason = "TIMER_EXPIRED";
                    break;
                }

                var pollEnabled = _mail.IsSleepPollingEnabled();
                TimeSpan waitSlice;
                if (pollEnabled)
                {
                    if (nextPollUtc is null)
                    {
                        nextPollUtc = now + MinTimeSpan(remaining, _mail.GetPollInterval());
                    }

                    var untilPoll = nextPollUtc.Value - now;
                    waitSlice = untilPoll <= TimeSpan.Zero
                        ? TimeSpan.Zero
                        : MinTimeSpan(remaining, untilPoll);
                }
                else
                {
                    nextPollUtc = null;
                    waitSlice = remaining;
                }

                var index = WaitHandle.WaitAny(handles, waitSlice);

                if (index == 0)
                {
                    reason = "STOP_REQUESTED";
                    stopRequested = true;
                    break;
                }

                if (index == 1)
                {
                    lock (_gate)
                    {
                        reason = _interruptReason ?? "OPERATOR_OVERRIDE";
                    }
                    break;
                }

                if (index == 2)
                {
                    lock (_gate)
                    {
                        var oldPollCts = pollNowCts;
                        pollNowCts = new CancellationTokenSource();
                        _pollNowCts = pollNowCts;
                        handles[2] = pollNowCts.Token.WaitHandle;
                        oldPollCts.Dispose();
                    }

                    if (!_mail.IsSleepPollingEnabled())
                        continue;

                    var targetUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                    if (targetUtc > wakeUtc)
                        targetUtc = wakeUtc;

                    nextPollUtc = targetUtc;
                    _bus.Emit("CHRONO_STATE", new
                    {
                        mode = "STANDBY",
                        durationMinutes = clamped,
                        wakeUtc,
                        objective = cleanObjective,
                        mailPollEnabled = true,
                        nextMailPollUtc = nextPollUtc
                    });
                    continue;
                }

                if (DateTimeOffset.UtcNow >= wakeUtc)
                {
                    reason = "TIMER_EXPIRED";
                    break;
                }

                if (pollEnabled)
                {
                    var peek = _mail.PeekInboxCount();
                    if (peek.Checked && peek.MessageCount > 0)
                    {
                        reason = $"MAIL_AVAILABLE ({peek.MessageCount} message(s) waiting)";
                        break;
                    }

                    var afterPoll = DateTimeOffset.UtcNow;
                    var left = wakeUtc - afterPoll;
                    nextPollUtc = left > TimeSpan.Zero
                        ? afterPoll + MinTimeSpan(left, _mail.GetPollInterval())
                        : null;
                }
            }
        }
        finally
        {
            CancellationTokenSource? pollToDispose;
            lock (_gate)
            {
                _wakeCts = null;
                pollToDispose = _pollNowCts;
                _pollNowCts = null;
                _interruptReason = null;
            }
            pollToDispose?.Dispose();
            wakeCts.Dispose();
        }

        _bus.Emit("CHRONO_STATE", new { mode = "ACTIVE", wakeReason = reason });
        _memory.WriteAuditEntry("CHRONO", $"Wake triggered ({reason}). Objective: {cleanObjective}");

        var summary = $"WOKE_UP | Reason: {reason} | Utc: {DateTimeOffset.UtcNow:O} | Objective: {cleanObjective}";
        ToolTrace.Result(_bus, tool, sw, summary);

        return new SleepOutcome(clamped, cleanObjective, reason, stopRequested, summary);
    }

    private static TimeSpan MinTimeSpan(TimeSpan a, TimeSpan b) => a <= b ? a : b;

    public bool AdvanceMailPoll()
    {
        if (!_mail.IsSleepPollingEnabled())
            return false;

        lock (_gate)
        {
            if (_wakeCts is not { IsCancellationRequested: false })
                return false;

            if (_pollNowCts is { IsCancellationRequested: false })
            {
                _pollNowCts.Cancel();
            }

            return true;
        }
    }

    public void TriggerEarlyWake(string reason = "OPERATOR_OVERRIDE")
    {
        lock (_gate)
        {
            if (_wakeCts is { IsCancellationRequested: false })
            {
                _interruptReason = reason;
                _wakeCts.Cancel();
            }
        }
    }
}

public sealed record SleepOutcome(
    double SleptMinutes,
    string NextObjective,
    string WakeReason,
    bool StopRequested,
    string Summary);
