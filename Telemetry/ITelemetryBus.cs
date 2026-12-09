namespace Kestrel.Telemetry;

public interface ITelemetryBus
{
    void Emit(string eventType, object payload);
}
