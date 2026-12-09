using System.Text.Json;

namespace Kestrel.Telemetry;

/// <summary>
/// Thread-safe telemetry bus that buffers startup/state events until the WebView2
/// face finishes loading, preventing early boot diagnostics from being lost.
/// </summary>
public sealed class WebViewTelemetryBus : ITelemetryBus
{
    private const int MaxBufferedEvents = 250;

    private static readonly HashSet<string> EphemeralStreamEvents = new(StringComparer.Ordinal)
    {
        "OPTICS_PREVIEW_FRAME"
    };

    private static readonly HashSet<string> LatestStateEvents = new(StringComparer.Ordinal)
    {
        "CONFIG_LOADED",
        "CHRONO_STATE",
        "OPTICS_STATUS",
        "TX_ARM_STATE"
    };

    private readonly object _gate = new();
    private readonly Queue<string> _bufferedJson = new();
    private readonly Dictionary<string, string> _latestSnapshots = new(StringComparer.Ordinal);
    private Action<string>? _sink;
    private bool _sinkReady;

    public void AttachSink(Action<string> postJsonToUi)
    {
        List<string> replay;

        lock (_gate)
        {
            _sink = postJsonToUi;
            _sinkReady = true;

            replay = new List<string>(_latestSnapshots.Count + _bufferedJson.Count);
            replay.AddRange(_latestSnapshots.Values);
            while (_bufferedJson.Count > 0)
                replay.Add(_bufferedJson.Dequeue());
        }

        foreach (var json in replay)
            postJsonToUi(json);
    }

    public void DetachSink()
    {
        lock (_gate)
        {
            _sinkReady = false;
            _sink = null;
        }
    }

    public void Emit(string eventType, object payload)
    {
        var json = JsonSerializer.Serialize(new { type = eventType, payload });
        Action<string>? activeSink;

        lock (_gate)
        {
            if (LatestStateEvents.Contains(eventType))
                _latestSnapshots[eventType] = json;

            if (_sinkReady && _sink is not null)
            {
                activeSink = _sink;
            }
            else
            {
                if (!EphemeralStreamEvents.Contains(eventType) && !LatestStateEvents.Contains(eventType))
                {
                    if (_bufferedJson.Count >= MaxBufferedEvents)
                        _bufferedJson.Dequeue();
                    _bufferedJson.Enqueue(json);
                }
                return;
            }
        }

        activeSink(json);
    }
}
