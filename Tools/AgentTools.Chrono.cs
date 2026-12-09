using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private SleepRequest? _pendingSleepRequest;

    public void ResetSleepRequest() => _pendingSleepRequest = null;

    public SleepRequest? ConsumePendingSleepRequest()
    {
        var req = _pendingSleepRequest;
        _pendingSleepRequest = null;
        return req;
    }

    [Description("End this wake cycle and enter timed standby for your chosen duration in minutes. Call only when your work for this wake cycle is finished.")]
    public string EnterSleep(
        [Description("Minutes to sleep before waking again.")] double durationMinutes,
        [Description("Concrete objective to execute immediately upon waking.")] string wakeObjective)
    {
        var clamped = Math.Clamp(durationMinutes, _chrono.MinSleepMinutes, _chrono.MaxSleepMinutes);
        var cleanNext = string.IsNullOrWhiteSpace(wakeObjective)
            ? "Resume autonomous observation and maintenance."
            : wakeObjective.Trim();

        _pendingSleepRequest = new SleepRequest(clamped, cleanNext);
        return $"SLEEP_SCHEDULED: {clamped:F2}m | Next objective: {cleanNext}";
    }

    public sealed record SleepRequest(double DurationMinutes, string WakeObjective);
}
