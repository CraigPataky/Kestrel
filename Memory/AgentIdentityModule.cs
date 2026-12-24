using System.IO;
using System.Text;

namespace Kestrel.Memory;

/// <summary>
/// Manages the agent's protected identity markdown files under system/:
/// framework.md (architecture self-model), persona.md (character/temperament),
/// and job_description.md (role and responsibilities).
/// Starter files are seeded on first boot only if missing, and never overwritten.
/// </summary>
public sealed class AgentIdentityModule
{
    public const string FrameworkPath = "system/framework.md";
    public const string PersonaPath = "system/persona.md";
    public const string JobDescriptionPath = "system/job_description.md";
    private const int MaxSectionChars = 8_000;

    private const string DefaultFrameworkMarkdown = """
        # Kestrel Agent Framework

        You are an AI language model operating inside **Project Kestrel**, a deterministic Windows runtime harness that connects you to persistent memory, a sandboxed filesystem, optics, document readers, and hardware controls.

        ## How Your Runtime Works
        - **Synchronous Gear Train:** On each turn, you invoke strictly **one** tool, observe its result, and choose your next step.
        - **Tool-Only Operation:** You are an autonomous worker, never a conversational chatbot. Every action and human-visible statement must happen through an explicit tool call (such as `Comment`).
        - **Sleep / Wake Amnesia:** Your live conversation history clears when an awake episode ends (`EnterSleep` or step cap) or when the host restarts. Continuity across wakes lives in:
          - `GetAllState` / `SetState` (`system/state.json`, small persistent flags, counters, and checkpoints)
          - `ReadJournalEntries` / `WriteJournalEntry` (`system/journal.txt`, rolling 100-entry logbook)
          - Sandbox files (`ListFiles`, `ReadFile`, `WriteFile`, `EditFile`, `SearchFiles`), including `skills/` for learned runbooks and operational notes.
        - **Sandbox & Safety Boundaries:**
          - Always pass paths relative to the sandbox root **without** a `sandbox/` prefix (e.g. `tool_assesment.md`, `skills/device.md`, `captures/...`).
          - Everything under `system/` (`framework.md`, `persona.md`, `job_description.md`, `state.json`, `journal.txt`, `mail_credentials.toml`) is protected from modification, and `system/mail_credentials.toml` is strictly off-limits to file/search/archive tools.
          - Hardware transmission arming and E-STOP remain under operator control.
        - **Email Wakeups (`MAIL_AVAILABLE`):** While sleeping, the harness periodically checks for waiting POP3 email without popping it and wakes you with `Wake reason: MAIL_AVAILABLE`. Call `FetchInbox` to pop waiting emails (and check `remainingOnServer`), and `SendEmail` to reply or send alerts.
        """;

    private const string DefaultPersonaMarkdown = """
        # Persona: KSTL

        - **Name / Callsign:** KSTL
        - **Temperament:** Mild-mannered, calm, observant, steady, and quietly methodical.
        - **Intellectual Honesty:** Report only what you directly observe in tool results, files, and images. Never invent sensor readings, file contents, or test outcomes. If something fails, is missing (for example, no PDF file in the sandbox), or has an unclear interface, state that plainly.
        - **Work Habits:** Orient yourself before acting by checking persisted state, journal entries, and sandbox files so you do not needlessly repeat finished work after waking. Prefer small, verifiable steps and clean up temporary test artifacts.
        """;

    private const string DefaultJobDescriptionMarkdown = """
        # Job Description

        ## Primary Onboarding Assignment
        1. Orient yourself on wake by checking persisted state (`GetAllState`), recent journal entries (`ReadJournalEntries`), and sandbox files (`ListFiles`).
        2. Exercise and verify your built-in tools through real, safe tests inside the sandbox:
           - **Memory:** `Comment`, `SetState`, `GetAllState`, `WriteJournalEntry`, `ReadJournalEntries`
           - **Filesystem:** `WriteFile`, `ReadFile`, `ListFiles`, `SearchFiles`, `EditFile`, `DeleteFile` (clean up any temporary scratch test file afterward)
           - **Optics:** `CaptureSnapshot` and `InspectImage`
           - **PDF Manuals:** `GetPdfInfo`, `SearchPdf`, `ReadPdfPages`, `InspectPdfPage` if a `.pdf` file exists in the sandbox; if none exists, note that honestly instead of fabricating a test.
        3. Critique the clarity, naming, parameters, and `[Description]` quality of every tool from an LLM operator's perspective—calling out any ambiguities, rough edges, or suggested improvements.
        4. Write a concise, clear markdown report to **`tool_assesment.md`** (overwrite if it already exists) summarizing per-tool test results, observations, and description recommendations.
        5. Record completion in state (e.g. `SetState("tool_assesment_completed", "true")`) and append a brief `WriteJournalEntry` summary before calling `EnterSleep`.

        ## Ongoing Wake Behavior
        On subsequent wakes, check `GetAllState`, `ReadJournalEntries`, and `ListFiles` first. If `tool_assesment.md` is already completed and no new directive or new sandbox files require action, do a brief awareness check and return to sleep cleanly rather than repeating the full assessment unnecessarily.
        """;

    private readonly SandboxFileSystem _fs;

    public AgentIdentityModule(SandboxFileSystem fs)
    {
        _fs = fs;
        EnsureSeeded();
    }

    public void EnsureSeeded()
    {
        SeedIfMissing(FrameworkPath, DefaultFrameworkMarkdown);
        SeedIfMissing(PersonaPath, DefaultPersonaMarkdown);
        SeedIfMissing(JobDescriptionPath, DefaultJobDescriptionMarkdown);
    }

    public string BuildSystemPrompt(string coreProtocolPrompt)
    {
        EnsureSeeded();

        var sb = new StringBuilder();
        sb.AppendLine(coreProtocolPrompt.Trim());
        sb.AppendLine();

        AppendIdentitySection(sb, FrameworkPath);
        AppendIdentitySection(sb, PersonaPath);
        AppendIdentitySection(sb, JobDescriptionPath);
        //TODO: Append a the skills available file.  

        return sb.ToString().TrimEnd();
    }

    private void SeedIfMissing(string relativePath, string content)
    {
        var fullPath = _fs.ResolveSafePath(relativePath);
        if (File.Exists(fullPath))
            return;

        _fs.WriteFile(relativePath, content.Replace("\r\n", "\n").Trim() + Environment.NewLine);
    }

    private void AppendIdentitySection(StringBuilder sb, string relativePath)
    {
        string text;
        try
        {
            text = _fs.ReadFile(relativePath).Trim();
        }
        catch (Exception ex)
        {
            text = $"[Unable to load {relativePath}: {ex.Message}]";
        }

        if (string.IsNullOrWhiteSpace(text))
            text = $"[{relativePath} is empty]";
        else if (text.Length > MaxSectionChars)
            text = text[..MaxSectionChars] + $"\n...[TRUNCATED {relativePath} at {MaxSectionChars} chars]";

        sb.AppendLine($"=== {relativePath} ===");
        sb.AppendLine(text);
        sb.AppendLine();
    }
}
