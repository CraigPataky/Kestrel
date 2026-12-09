# Project Kestrel

**A deterministic, synchronous `.NET 10` runtime harness for embodied, tool-only autonomous LLM agents on Windows.**

Project Kestrel provides the runtime body, hardened sandbox, long-term memory, vision, document readers, and live operator telemetry console ("face" HUD) needed for a frontier language model to operate as a grounded, persistent worker rather than a stateless chatbot.

---

## Philosophy

Most LLM setups either trap capable models inside a brittle chat UI or wire them into chaotic, parallel async pipelines where failures and side effects are hard to reason about. Kestrel takes a different approach:

1. **Maximum Cognitive Autonomy Inside Hard Deterministic Rails**
   The agent decides what to inspect, what to remember, what skills to write, and how long to sleep—while host safety is enforced unconditionally in code (`SandboxFileSystem`, write-protected `system/` files, serial TX arming gates, hardware E-STOP, step caps, and clamped sleep bounds).
2. **Strictly Tool-Using, Never a Chatbot**
   Kestrel enforces tool-only execution at both the prompt level and the API level (`ChatToolMode.RequireAny`, `AllowMultipleToolCalls = false`). Un-tooled plain-text replies are rejected as protocol errors. Any human-facing communication must pass through an explicit, auditable tool (such as `Comment`, or future mail tools).
3. **Synchronous Single-Threaded Gear Train**
   Every awake episode advances one deterministic step at a time on a dedicated worker thread:
   `Wake → Think → Execute 1 Synchronous Tool → Observe → Repeat → EnterSleep`
   Sequential execution eliminates tool race conditions, keeps token history predictable, and gives the operator an unambiguous live trace.
4. **Honest Grounding Over Roleplay**
   On every wake, Kestrel reloads three operator-owned, read-only markdown files from `system/`:
   - `system/framework.md` — an honest technical self-report of the harness, tools, sandbox walls, and sleep/wake amnesia.
   - `system/persona.md` — temperament and epistemic discipline (e.g., `KSTL`: mild-mannered, truthful, never fabricates observations).
   - `system/job_description.md` — the agent's current role, onboarding tasks, and workspace expectations.

---

## Cognitive Scaffolding & Supporting Research

Kestrel's architecture is designed to maximize an LLM's practical reasoning and long-horizon continuity by pairing bounded context windows with external scaffolding supported by agent research:

- **Interleaved Synchronous Reasoning & Acting (`Think → 1 Tool → Observe`):** Separating reasoning traces from single grounded environment actions reduces hallucination and cascading errors compared to open-ended generation.
  *Yao et al., ["ReAct: Synergizing Reasoning and Acting in Language Models"](https://arxiv.org/abs/2210.03629) (ICLR 2023).*
- **OS-Style Hierarchical Memory Management (`GetAllState` / `SetState` + Sandbox Files):** Because live conversation history is intentionally bounded (`MaxContextMessages`) and cleared across sleep cycles, the agent explicitly pages facts, plans, and documents in and out of persistent storage via tool calls rather than suffering context bloat or total amnesia.
  *Packer et al., ["MemGPT: Towards LLMs as Operating Systems"](https://arxiv.org/abs/2310.08560) (2023).*
- **Episodic Reflection Across Sleep/Wake Cycles (`system/journal.txt` + `system/state.json`):** Maintaining a timestamped rolling journal and structured episode state lets each newly awakened episode inherit verified outcomes and lessons from prior episodes without retraining weights.
  *Shinn et al., ["Reflexion: Language Agents with Verbal Reinforcement Learning"](https://arxiv.org/abs/2303.11366) (NeurIPS 2023); Park et al., ["Generative Agents: Interactive Simulacra of Human Behavior"](https://arxiv.org/abs/2304.03442) (UIST 2023).*
- **Persistent Self-Authored Skill Libraries (`skills/` + PDF Manual Ingestion):** Giving the agent tools to read manuals (both extracted text and rendered diagrams/schematics) and distill reusable markdown procedures into its own `skills/` directory enables durable, transferable capability growth across tasks.
  *Wang et al., ["Voyager: An Open-Ended Embodied Agent with Large Language Models"](https://arxiv.org/abs/2305.16291) (2023).*

---

## Current Capabilities

- **WPF + WebView2 Operator Console (`MainWindow` / `WebUI/index.html`):** Live dark-chassis HUD displaying tool call/result traces, context-budget telemetry, live camera preview, journal entries, sleep/wake chrono state, serial TX arming toggle, and `[ESC]` Hardware E-STOP.
- **Hardened Sandbox Filesystem (`SandboxFileSystem`):** Path-traversal, symlink/junction, ADS, reserved device name, and `system/` write/edit/delete protections, exposing `ReadFile`, `WriteFile`, `EditFile`, `DeleteFile`, `ListFiles`, and `SearchFiles`.
- **Continuity & Identity (`AgentMemoryModule` / `AgentIdentityModule`):** JSON key-value state (`system/state.json`), rolling 25-entry logbook (`system/journal.txt`), `Comment` operator telemetry, and auto-seeded protected identity documents (`framework.md`, `persona.md`, `job_description.md`).
- **Optics & Visual Inspection (`OpticsService` / `AgentTools.Optics`):** OpenCV camera stream preview, `CaptureSnapshot`, and synchronous multimodal `InspectImage`.
- **PDF Manual & Schematic Inspection (`AgentTools.Pdf`):** `GetPdfInfo` (metadata & bookmarks/TOC), `SearchPdf`, `ReadPdfPages` (reading-order extraction via PdfPig), and `InspectPdfPage` (in-memory page rendering via PDFtoImage sent to the vision model to read schematics, pinouts, charts, and scanned pages).
- **Agent-Controlled Chrono (`SleepController`):** Synchronous timed sleep via `EnterSleep(durationMinutes, wakeObjective)` plus operator early-wake override.

---

## Configuration & Running (Windows x64)

1. Open `Kestrel.slnx` in Visual Studio (`net10.0-windows`, **`x64`** platform).
2. Configuration and credentials live outside the repository under `C:\kestrel\`:
   - `C:\kestrel\kestrel.toml` — runtime, sandbox root (`C:\kestrel\agents\default`), and sleep bounds (auto-created with defaults on first boot if missing).
   - `C:\kestrel\llmcredentials.toml` — model provider, endpoint, model name, and API key (never committed to git).
3. Build and run `Harness.csproj` (`x64`). On first run, Kestrel seeds `system/framework.md`, `system/persona.md`, and `system/job_description.md` inside the sandbox if they do not yet exist.

---

## Planned Evolution

Kestrel is being built incrementally toward embodied hardware and lab automation:

- **PDF-to-Skill Distillation & Wake Discovery:** Automatically surfacing `skills/` on wake so an agent can study an Arduino or instrument datasheet PDF (text + wiring diagrams), write a permanent skill runbook, and retire the raw PDF.
- **Live Operator Directives & Inbox Queue:** Injecting new objectives or interrupting a sleeping/running loop directly from the HUD or a watched sandbox inbox without halting the loop.
- **Controlled Hardware & Robotics I/O (`AgentTools.Serial`):** Exposing serial/Arduino read-write tools to the agent behind the operator-controlled TX arming gate and physical E-STOP.
- **Controlled Comms & Wake Interrupts (`KestrelMailTools`):** Wiring SMTP/POP3 tools for asynchronous agent-to-operator messaging and urgent mail/serial wake triggers (`WakeOnUrgentMail`, `WakeOnSerial`).
- **Expanded Provider Support:** Native Google Gemini integration (`Google.GenAI`) alongside Azure Foundry and OpenAI.

---

## License

MIT License — see `LICENSE` for details.