using System.Diagnostics;
using System.Text.Json;

namespace Kestrel.Telemetry;

public static class ToolTrace
{
    private const int MaxTextLength = 1000;

    public static Stopwatch Call(ITelemetryBus? bus, string tool, object? input)
    {
        bus?.Emit("TOOL_CALL", new
        {
            tool,
            input = ToText(input),
            utc = DateTimeOffset.UtcNow
        });
        return Stopwatch.StartNew();
    }

    public static void Result(ITelemetryBus? bus, string tool, Stopwatch sw, object? output)
    {
        bus?.Emit("TOOL_RESULT", new
        {
            tool,
            durationMs = sw.ElapsedMilliseconds,
            output = ToText(output),
            utc = DateTimeOffset.UtcNow
        });
    }

    public static void Error(ITelemetryBus? bus, string tool, Stopwatch sw, Exception ex)
    {
        bus?.Emit("TOOL_ERROR", new
        {
            tool,
            durationMs = sw.ElapsedMilliseconds,
            error = ToText(ex.Message),
            utc = DateTimeOffset.UtcNow
        });
    }

    private static string ToText(object? value)
    {
        if (value is null) return "null";
        if (value is string s) return Clip(s);
        try
        {
            return Clip(JsonSerializer.Serialize(value));
        }
        catch
        {
            return Clip(value.ToString() ?? string.Empty);
        }
    }

    private static string Clip(string value)
        => value.Length <= MaxTextLength ? value : value[..MaxTextLength] + "...";
}
