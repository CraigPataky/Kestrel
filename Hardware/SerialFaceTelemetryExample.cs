using Kestrel.Telemetry;

namespace Kestrel.Hardware;

/// <summary>
/// Reference guide for emitting data to the Serial / Hardware panel of the Kestrel WebUI face.
/// Safe to invoke from any future Arduino, CNC, or lab-instrument module via ITelemetryBus.
/// </summary>
public static class SerialFaceTelemetryExample
{
    public static void EmitSampleSerialTelemetry(ITelemetryBus bus, string portName = "COM3", int baud = 115200)
    {
        // 1. Announce a port connection state change (populates port status badge)
        bus.Emit("PORT_STATUS", new
        {
            port = portName,
            open = true,
            baud
        });

        // 2. Announce whether outbound TX is armed or safety-locked
        bus.Emit("TX_ARM_STATE", new
        {
            armed = false
        });

        // 3. Print an incoming line from the microcontroller / lab instrument
        bus.Emit("SERIAL_RX", new
        {
            port = portName,
            line = "OK TEMP:24.3C HUM:41.2% STEPPER:IDLE"
        });

        // 4. Print an outgoing command sent to the device
        bus.Emit("SERIAL_TX", new
        {
            port = portName,
            line = "STATUS?"
        });

        // 5. Announce an emergency stop broadcast if triggered
        // bus.Emit("ESTOP_TRIGGERED", new { utc = DateTimeOffset.UtcNow });
    }
}
