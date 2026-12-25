using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Show an ephemeral status message on the operator face display. Not saved to memory; use WriteJournalEntry for persistent notes.")]
    public string Comment(
        [Description("Brief plain-text statement of what you observe, think, or plan next.")] string message,
        CancellationToken cancellationToken = default)
        => _memory.Comment(message, cancellationToken);

    [Description("Persist a small key-value state entry across sleep/wake cycles and reboots. Ideal for counters, flags, or short status values; use WriteFile or WriteJournalEntry for long notes.")]
    public string SetState(
        [Description("State key name.")] string key,
        [Description("Value to store (plain text, number, boolean, or JSON).")] string value)
        => _memory.SetState(key, value);

    [Description("Read all persisted key-value state entries as JSON.")]
    public string GetAllState()
        => _memory.GetAllState();

    [Description("Append a permanent timestamped entry to the rolling logbook (keeps the newest 100 entries).")]
    public string WriteJournalEntry(
        [Description("Concise logbook note of actions taken, observations, or findings.")] string narrative)
        => _memory.WriteJournalEntry(narrative);

    [Description("Read the most recent journal entries from the rolling logbook, newest first.")]
    public string ReadJournalEntries(
        [Description("Number of recent entries to return (1-100).")] int count = 10)
        => _memory.ReadJournalEntries(count);
}
