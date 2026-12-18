# Project Kestrel

**A deterministic, synchronous `.NET 10` runtime harness for embodied, tool-only autonomous LLM agents on Windows.**

Project Kestrel provides the runtime body, hardened sandbox, long-term memory, vision, document readers, and live operator telemetry console ("face" HUD) needed for a frontier language model to operate as a grounded, persistent worker.

---

## Philosophy

Most LLM setups either trap capable models inside a chat UI or wire them into parallel async pipelines where failures and side effects are hard to reason about. Kestrel takes a different approach by being maximally synchronous. I'd rather be easily auditable and a little slower than operate at maximum speed. I've also been paying attention to frontier research and doing my best to incorporate features studied in private labs and public universities.

1. **Maximum Cognitive Autonomy Inside Hard Deterministic Rails**
   The agent decides what to inspect, what to remember, what skills to write, and how long to sleep—while host safety is enforced unconditionally in code (`SandboxFileSystem`, write-protected `system/` files, serial TX arming gates, hardware E-STOP, step caps, and clamped sleep bounds).
2. **Strictly Tool-Using, Never a Chatbot**
   Kestrel enforces tool-only execution at both the prompt level and the API level (`ChatToolMode.RequireAny`, `AllowMultipleToolCalls = false`). Un-tooled plain-text replies are rejected as protocol errors. Any human-facing communication must pass through an explicit, auditable tool (such as `Comment`, `FetchInbox`, or `SendEmail`).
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

Kestrel's architecture is designed to maximize an LLM's practical reasoning and long-horizon continuity by pairing bounded context windows with deterministic runtime rails and external scaffolding backed by both foundational (2023–2024) and recent (2025–2026) agent research:

- **External Runtime Governance for Embodied Agents (`SandboxFileSystem`, TX/REST Gates & Hardware E-STOP):** Moving from chat models to physical or system-acting agents requires decoupling hard policy enforcement and capability admission from the LLM's own cognitive loop, rather than trusting prompts alone to prevent unsafe side effects.
  *Qin et al., ["Harnessing Embodied Agents: Runtime Governance for Policy-Constrained Execution"](https://arxiv.org/abs/2604.07833) (2026).*
- **Interleaved Synchronous Reasoning & Non-Parametric Harness Design (`Think → 1 Tool → Observe`):** Separating reasoning traces from single grounded environment actions reduces hallucination, and recent train-free embodied agent frameworks confirm that iterating on the external harness and reusable tooling around a frozen frontier model yields substantial real-world reliability gains without touching model weights.
  *Yao et al., ["ReAct: Synergizing Reasoning and Acting in Language Models"](https://arxiv.org/abs/2210.03629) (ICLR 2023); Wang et al., ["SHAPER: Self-Evolving Embodied Agents via Skill-Harness Evolution"](https://arxiv.org/abs/2608.11350) (2026); Lee et al., ["EMHO: EMbodied Agent Harness Optimization via Experience Traces"](https://arxiv.org/abs/2610.08432) (2026).*
- **Tool-Driven Unified Memory & Cognitive Separation (`Working` / `Episodic` / `Procedural` / `Protected Identity`):** Because live turn history is intentionally bounded (`MaxContextMessages`) and cleared across sleep cycles, Kestrel separates working context, structured state/journal memory (`system/state.json`, `system/journal.txt`), procedural skills (`skills/`), and invariant identity files (`system/*.md`), requiring the agent to actively store, retrieve, and evolve memory through explicit tool actions rather than passive context bloat.
  *Packer et al., ["MemGPT: Towards LLMs as Operating Systems"](https://arxiv.org/abs/2310.08560) (2023); Sumers et al., ["Cognitive Architectures for Language Agents (CoALA)"](https://arxiv.org/abs/2309.02427) (TMLR 2024); Xu et al., ["A-MEM: Agentic Memory for LLM Agents"](https://arxiv.org/abs/2502.12110) (NeurIPS 2025); Hu et al., ["Memory in the Age of AI Agents: A Survey"](https://arxiv.org/abs/2512.13564) (2025); Yu et al., ["Agentic Memory: Learning Unified Long-Term and Short-Term Memory Management for Large Language Model Agents (AgeMem)"](https://arxiv.org/abs/2601.01885) (2026).*
- **Explicit Situational Awareness & Honest Self-Grounding (`system/framework.md` + `GetEnvironmentInfo`):** Research defines situational awareness as an agent recognizing *what* it is and the *exact runtime environment* it operates inside. Rather than forcing the model to guess its own constraints through trial and error, `system/framework.md` and `GetEnvironmentInfo` give it an accurate model of sleep/wake amnesia, synchronous one-tool turns, sandbox paths, local time, storage, active LLM identity, and hardware gates.
  *Berglund et al., ["Taken out of context: On measuring situational awareness in LLMs"](https://arxiv.org/abs/2309.00667) (2023); Laine et al., ["Me, Myself, and AI: The Situational Awareness Dataset (SAD) for LLMs"](https://arxiv.org/abs/2407.04694) (NeurIPS 2024).*
- **Epistemic Discipline Over Vanity Personas (`system/persona.md` + `system/job_description.md`):** LLMs act as conditional simulators whose behavior locks onto system framing, yet empirical benchmarks show generic *"helpful assistant"* or theatrical personas fail to improve accuracy—and certain prompt framings systematically degrade epistemic reliability and misinformation resistance. Kestrel uses `persona.md` and `job_description.md` strictly to anchor verification habits, epistemic stability, and concrete acceptance criteria.
  *Shanahan, McDonell, & Reynolds, ["Role Play with Large Language Models"](https://arxiv.org/abs/2305.16367) (Nature, 2023); Zheng et al., ["When 'A Helpful Assistant' Is Not Really Helpful: Personas in System Prompts Do Not Improve Performances of Large Language Models"](https://aclanthology.org/2024.findings-emnlp.969/) (EMNLP Findings, 2024); Krastev et al., ["Epistemic Fragility in Large Language Models: Prompt Framing Systematically Modulates Misinformation Correction"](https://arxiv.org/abs/2511.22746) (2025); Au & Noronha, ["Beyond Social Pressure: Benchmarking Epistemic Attack in Large Language Models"](https://arxiv.org/abs/2604.07749) (2026).*
- **Episodic Reflection Across Sleep/Wake Cycles (`system/journal.txt` + `system/state.json`):** Maintaining a timestamped rolling journal and structured episode state lets each newly awakened episode inherit verified outcomes and lessons from prior episodes without retraining weights.
  *Shinn et al., ["Reflexion: Language Agents with Verbal Reinforcement Learning"](https://arxiv.org/abs/2303.11366) (NeurIPS 2023); Park et al., ["Generative Agents: Interactive Simulacra of Human Behavior"](https://arxiv.org/abs/2304.03442) (UIST 2023).*
- **Updatable Procedural Memory & Self-Authored Skill Libraries (`skills/` + PDF Manual Ingestion):** Treating procedural "how-to" knowledge as an updatable, agent-maintained artifact—distilling trajectories and technical manuals into step-by-step skill files while pruning stale procedures—drives sustained reliability gains and even transfers effectively across model tiers.
  *Wang et al., ["Voyager: An Open-Ended Embodied Agent with Large Language Models"](https://arxiv.org/abs/2305.16291) (2023); Fang et al., ["Memp: Exploring Agent Procedural Memory"](https://arxiv.org/abs/2508.06433) (2025).*
- **The Agent Internet & Asynchronous Protocol Architecture:** Recent multi-agent interoperability literature explicitly cites SMTP/IMAP as a proven reference model for how independent agents can communicate asynchronously across organizational boundaries without a central broker.
- **MCP Tool Scaling & Context Bloat:** Recent MCP scaling studies document a consistent practical ceiling—shoving dozens of MCP JSON schemas into every prompt wastes context and hurts tool-selection accuracy, whereas dynamic retrieval or on-demand tool discovery outperforms static eager-loading as tool counts grow.
  *Gan & Sun, ["RAG-MCP: Mitigating Prompt Bloat in LLM Tool Selection via Retrieval-Augmented Generation"](https://arxiv.org/abs/2505.03275) (2025); Lumer et al., ["ScaleMCP: Dynamic and Auto-Synchronizing Model Context Protocol Tools for LLM Agents"](https://arxiv.org/abs/2505.06416) (2025); Fei et al., ["MCP-Zero: Active Tool Discovery for Autonomous LLM Agents"](https://arxiv.org/abs/2506.01056) (2025).*
- **Context-Isolated Multi-Agent Specialization & Structured Handoffs:** Industry reports show that the biggest practical gain from separate specialized agents is context-window isolation and compression—each agent keeps its own clean working trace and role framing so noisy intermediate tool outputs do not degrade another agent's reasoning, handing off only concise artifacts (files or structured emails rather than unstructured group chat)—and that distinct role/temperament framing avoids correlated single-prompt failure modes.
  *Anthropic Engineering, "How we built our multi-agent research system" (June 2025); Hong et al., ["MetaGPT: Meta Programming for a Multi-Agent Collaborative Framework"](https://arxiv.org/abs/2308.00352) (ICLR 2024).*

---

## Current Capabilities

- **Self-Contained Multi-Instance Agent Folders (`KestrelConfigLoader` / `App` / `MainWindow`):** Each agent folder (default `C:\kestrel\agents\default`, or any folder passed via CLI argument such as `Kestrel.exe C:\kestrel\agents\leon` or `--agent <path>`) is a standalone unit containing its own `system/` configs, credentials, identity files, memory, and sandbox workspace. Per-folder named mutexes prevent duplicate launches against the same folder, while isolated WebView2 user-data folders under `%LOCALAPPDATA%\Kestrel\WebView2\` allow multiple agents to run simultaneously on one PC.
- **WPF + WebView2 Operator Console (`MainWindow` / `WebUI/index.html`):** Live dark-chassis HUD displaying `<CALLSIGN> // <FULL_AGENT_PATH>` in the title and header, tool call/result traces, context-budget telemetry, live camera preview, journal entries, sleep/wake chrono state, slim read-only status strip (`MODEL`, `SANDBOX`, `MAIL POLL`, `LOCAL` clock), serial TX arming toggle, and `[ESC]` Hardware E-STOP.
- **Expanded LLM Provider Support (`PlannerClientFactory`):** Vendor-neutral `IChatClient` abstraction supporting native Google Gemini (`Google.GenAI`) alongside Azure AI Foundry and OpenAI (`ResponsesAPI`), with API keys configurable inline or via environment variable (`api_key_env`).
- **Hardened Sandbox Filesystem & Archives (`SandboxFileSystem`):** Path-traversal, symlink/junction, ADS, reserved device name, Zip Slip/Zip Bomb, `system/` write/edit/delete protections, `ListFiles` omission of `system/`, and read/search/archive exclusion for credential and host config files (`system/kestrel.toml`, `system/llmcredentials.toml`, `system/mail_credentials.toml`, `system/mcp.json`), exposing `ReadFile`, `WriteFile`, `EditFile`, `DeleteFile`, `ListFiles`, `SearchFiles`, `ZipFiles`, and `UnzipFile`.
- **Continuity & Identity (`AgentMemoryModule` / `AgentIdentityModule`):** JSON key-value state (`system/state.json`), rolling 25-entry logbook (`system/journal.txt`), `Comment` operator telemetry, and auto-seeded protected identity documents (`framework.md`, `persona.md`, `job_description.md`).
- **Environment & Time Awareness (`AgentTools.Environment`):** Local/UTC wake header timestamps plus `GetEnvironmentInfo` reporting non-secret active agent identity (`callsign`, `provider`, `model`, `maxContextMessages`), local time/timezone, OS/CPU/RAM, sandbox free disk space, available/open serial COM ports, network status, and hardware/REST/mail/IPC capability gates.
- **Optics, Visual Inspection & Image Editing (`OpticsService` / `AgentTools.Optics`):** OpenCV camera stream preview, `CaptureSnapshot`, synchronous multimodal `InspectImage` (with pixel dimensions), and `EditImage` for cropping and solid-color redaction (`white` default, `black`, or `#RRGGBB` hex, with normalized or pixel coordinates).
- **PDF Manual & Schematic Inspection (`AgentTools.Pdf`):** `GetPdfInfo` (metadata & bookmarks/TOC), `SearchPdf`, `ReadPdfPages` (reading-order extraction via PdfPig), and `InspectPdfPage` (in-memory page rendering via PDFtoImage sent to the vision model to read schematics, pinouts, charts, and scanned pages).
- **Document & Report Rendering (`DocumentRenderService` / `AgentTools.Documents`):** `RenderDocument` converts Markdown (`.md`) to styled HTML (`Markdig`, light/dark themes) and exports Markdown or HTML documents to publication-grade PDFs via an isolated, script-disabled off-screen `WebView2` instance with embedded sandbox images and vector SVGs.
- **Controlled Cloud / REST I/O (`AgentTools.Rest`):** `HttpGet`, `HttpPost`, and `HttpPut` with inline-or-sandbox-file payloads, `User-Agent` header, HTML boilerplate stripping, binary guards, and `[hardware.rest]` safety gating (`enabled`, `allow_mutations`, `timeout_seconds`).
- **POP3/SMTP Email & Sleep Wakeups (`KestrelMailTools` / `AgentTools.Mail` / `SleepController`):** Non-destructive POP3 mailbox polling during sleep (default 5 minutes, interrupting sleep with `MAIL_AVAILABLE` without popping), agent-controlled `FetchInbox` and `SendEmail` (supporting plain-text or `multipart/alternative` HTML reports via `htmlBody`/`htmlBodyFile`), per-sandbox credentials/policies in `system/mail_credentials.toml`, `trusted_source_addresses` filtering (untrusted spam deleted on fetch), and `allowed_destination_addresses` outbound gating. Allows an operator or other agents to send new objectives or early-wake interrupts via email to the agent's sandbox inbox.
- **Win32 Named Pipe IPC (`NamedPipeIpcClient` / `AgentTools.Ipc`):** Synchronous message-framed `PipeTransact` tool allowing the agent to communicate with local processes and services in a sandboxed manner (validated pipe names, configurable read timeouts, and `[hardware.ipc]` `allowed_pipes` gating) so the agent can leverage local daemons without adding bespoke tools for each one.
- **Agent-Controlled Chrono (`SleepController`):** Synchronous timed sleep via `EnterSleep(durationMinutes, wakeObjective)` plus incoming-mail and operator early-wake overrides.
- **PDF-to-Skill Distillation (`skills/`):** Combining PDF text/diagram inspection with sandbox file tools so an agent can study an Arduino or instrument datasheet PDF, author a reusable runbook under `skills/`, and retire the raw PDF.
- **Local `stdio` MCP Client (`McpToolManager` / `ModelContextProtocol.Core`):** Connects to external CLI MCP servers configured in `system/mcp.json` and exposes their tools to the agent; note that third-party MCP servers run outside Kestrel's security boundary and cannot be guaranteed by the harness.
- **Enforced Token Limit Per Wake:** When token usage during a given wake period exceeds a set limit, lock down all tools except for file writing, journaling, and state saving and inject a prompt so the LLM is compelled to record its state before ending the wake cycle.

---

## Configuration & Running (Windows x64)

1. Open `Kestrel.slnx` in Visual Studio (`net10.0-windows`, **`x64`** platform) and build `Harness.csproj`.
2. Launch `Kestrel.exe` with no arguments to use the default agent folder (`C:\kestrel\agents\default`), or pass a target folder path (`Kestrel.exe C:\kestrel\agents\leon` or `Kestrel.exe --agent C:\kestrel\agents\leon`) to run separate, self-contained agent instances side by side.
3. On first run for an agent folder, Kestrel automatically seeds its protected `system/` files if they do not yet exist:
   - `system/kestrel.toml` — callsign (`[system].callsign`), sleep bounds, optics, serial, REST, and IPC gates.
   - `system/llmcredentials.toml` — model provider, endpoint, model name, and API key or `api_key_env` (never committed to git).
   - `system/mail_credentials.toml` — POP3/SMTP credentials, poll interval, and allowlists.
   - `system/mcp.json` — optional local `stdio` MCP server definitions.
   - `system/framework.md`, `system/persona.md`, and `system/job_description.md` — read-only agent identity and instructions.

---

## Planned Evolution

Kestrel is being built incrementally toward embodied hardware and lab automation:

- **Controlled Hardware & Robotics I/O (`AgentTools.Serial`):** Exposing serial/Arduino read-write tools to the agent behind the operator-controlled TX arming gate, physical E-STOP, and `WakeOnSerial`.
- **Aggressive Spam Filtering:** Apply rules and 1-shot LLM to filter against spam or malicious email.
---

## License

MIT License — see `LICENSE` for details.
