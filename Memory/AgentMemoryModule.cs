using System.IO;
using System.Speech.Synthesis;
using System.Text.Json;
using Kestrel.Config;
using Kestrel.Telemetry;

namespace Kestrel.Memory;

public sealed class AgentMemoryModule
{
    private const string StatePath = "system/state.json";
    private const string JournalPath = "system/journal.txt";
    private const int JournalMaxEntries = 100;
    private const string AuditPath = "system/audit.txt";
    private const int AuditMaxEntries = 2000;
    private const int MaxSpokenCommentChars = 400;
    private static readonly TimeSpan CommentTtsTimeout = TimeSpan.FromSeconds(45);

    private readonly SandboxFileSystem _fs;
    private readonly ITelemetryBus _bus;
    private readonly object _gate = new();
    private readonly object _ttsRunGate = new();
    private readonly object _ttsSynthGate = new();
    private readonly Dictionary<string, JsonElement> _state;
    private volatile bool _commentTtsEnabled;
    private SpeechSynthesizer? _activeSynth;

    public bool CommentTtsEnabled => _commentTtsEnabled;

    public AgentMemoryModule(LoadedConfig config, SandboxFileSystem fs, ITelemetryBus bus)
    {
        _fs = fs;
        _bus = bus;
        _commentTtsEnabled = config.Options.System.EnableCommentTts;

        var path = _fs.ResolveSafePath(StatePath);
        _state = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path)) ?? new()
            : new();
    }

    public void SetCommentTtsEnabled(bool enabled)
    {
        _commentTtsEnabled = enabled;
        if (!enabled)
        {
            lock (_ttsSynthGate)
            {
                try
                {
                    _activeSynth?.SpeakAsyncCancelAll();
                }
                catch
                {
                }
            }
        }

        _bus.Emit("COMMENT_TTS_STATE", new { enabled });
    }

    public string Comment(string message, CancellationToken cancellationToken = default)
    {
        var ts = DateTimeOffset.UtcNow.ToString("O");
        var shouldSpeak = _commentTtsEnabled && !string.IsNullOrWhiteSpace(message) && !cancellationToken.IsCancellationRequested;

        _bus.Emit("AGENT_COMMENT", new
        {
            ts,
            note = message,
            speaking = shouldSpeak
        });

        if (!shouldSpeak)
            return "COMMENT_NOTED";

        var spokenText = PrepareTextForSpeech(message);
        if (string.IsNullOrWhiteSpace(spokenText))
        {
            _bus.Emit("AGENT_COMMENT_DONE", new { ts });
            return "COMMENT_NOTED";
        }

        try
        {
            SpeakBlocking(spokenText, cancellationToken);
            return "COMMENT_NOTED";
        }
        catch (Exception ex)
        {
            return $"COMMENT_NOTED (TTS_ERROR: {ex.Message})";
        }
        finally
        {
            _bus.Emit("AGENT_COMMENT_DONE", new { ts });
        }
    }

    private void SpeakBlocking(string text, CancellationToken cancellationToken)
    {
        lock (_ttsRunGate)
        {
            if (!_commentTtsEnabled || cancellationToken.IsCancellationRequested)
                return;

            using var synth = new SpeechSynthesizer();
            synth.SetOutputToDefaultAudioDevice();
            using var done = new ManualResetEventSlim(false);
            synth.SpeakCompleted += (_, _) => done.Set();

            lock (_ttsSynthGate)
            {
                if (!_commentTtsEnabled || cancellationToken.IsCancellationRequested)
                    return;

                _activeSynth = synth;
                synth.SpeakAsync(text);
            }

            try
            {
                var signaled = WaitHandle.WaitAny(
                    [done.WaitHandle, cancellationToken.WaitHandle],
                    CommentTtsTimeout);

                if (signaled != 0)
                {
                    synth.SpeakAsyncCancelAll();
                    done.Wait(1000);
                }
            }
            finally
            {
                lock (_ttsSynthGate)
                {
                    if (ReferenceEquals(_activeSynth, synth))
                        _activeSynth = null;
                }
            }
        }
    }

    private static string PrepareTextForSpeech(string raw)
    {
        var collapsed = string.Join(
            ' ',
            raw.Replace("\r", " ")
               .Replace("\n", " ")
               .Split(' ', StringSplitOptions.RemoveEmptyEntries));

        if (collapsed.Length > MaxSpokenCommentChars)
            collapsed = collapsed[..MaxSpokenCommentChars].TrimEnd();

        return collapsed;
    }

    public string SetState(string key, string jsonValue)
    {
        JsonElement parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<JsonElement>(jsonValue);
        }
        catch (JsonException)
        {
            parsed = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(jsonValue));
        }

        lock (_gate)
        {
            _state[key] = parsed;
            _fs.WriteFile(StatePath, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
        }

        return $"STATE_SAVED: {key}";
    }

    public string GetAllState()
    {
        lock (_gate)
        {
            return JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    public string? TryGetStateString(string key)
    {
        lock (_gate)
        {
            if (!_state.TryGetValue(key, out var element)) return null;
            return element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString();
        }
    }

    public string WriteJournalEntry(string narrative)
    {
        var cleanNarrative = string.IsNullOrWhiteSpace(narrative)
            ? "No narrative provided."
            : narrative.Trim().Replace("\r", " ").Replace("\n", " ");

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var entry = $"{stamp} {cleanNarrative}";

        lock (_gate)
        {
            var entries = LoadJournalEntriesUnsafe();
            entries.Insert(0, entry);
            if (entries.Count > JournalMaxEntries)
                entries = entries.Take(JournalMaxEntries).ToList();

            _fs.WriteFile(JournalPath, string.Join("\n\n", entries));
        }

        _bus.Emit("JOURNAL_ENTRY", new { note = entry });
        return "JOURNAL_LOGGED";
    }

    public string ReadJournalEntries(int count = 10)
    {
        var safeCount = Math.Clamp(count, 1, JournalMaxEntries);
        lock (_gate)
        {
            var entries = LoadJournalEntriesUnsafe();
            return string.Join("\n\n", entries.Take(safeCount));
        }
    }

    public void WriteAuditEntry(string category, string note)
    {
        var cleanCategory = string.IsNullOrWhiteSpace(category)
            ? "SYSTEM"
            : category.Trim().ToUpperInvariant().Replace("\r", "").Replace("\n", "");

        var cleanNote = string.IsNullOrWhiteSpace(note)
            ? "No details provided."
            : note.Trim().Replace("\r", " ").Replace("\n", " ");

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var line = $"{stamp} [{cleanCategory}] {cleanNote}";

        lock (_gate)
        {
            var path = _fs.ResolveSafePath(AuditPath);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var lines = File.Exists(path)
                ? File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : new List<string>();

            lines.Add(line);
            if (lines.Count > AuditMaxEntries)
                lines = lines.Skip(lines.Count - AuditMaxEntries).ToList();

            File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }
    }

    private List<string> LoadJournalEntriesUnsafe()
    {
        var path = _fs.ResolveSafePath(JournalPath);
        if (!File.Exists(path)) return new List<string>();

        var text = File.ReadAllText(path);
        return text
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.Trim())
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .ToList();
    }
}
