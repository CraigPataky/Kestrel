# Project Kestrel — Agent Tools Reference

Project Kestrel exposes **44 built-in tools** across 11 categories, plus optional **dynamic `stdio` MCP tools** loaded from `system/mcp.json`. For configuration keys that gate or tune these tools, see [`toml-configuration.md`](toml-configuration.md).

---

## Core Execution & Safety Rules

- **Single Tool Per Turn:** Kestrel runs deterministically with `ChatToolMode.RequireAny` and `AllowMultipleToolCalls = false`—the agent invokes exactly one tool per turn and inspects its result before choosing the next action.
- **Sandbox-Relative Paths:** All file and directory parameters are relative to the active agent sandbox folder. Do **not** include a leading `sandbox/` prefix.
- **Protected `system/` Directory:** Mutating operations (`WriteFile`, `AppendFile`, `EditFile`, `DeleteFile`, `MoveFile`, `CreateDirectory`, `MoveDirectory`, `DeleteDirectory`, `UnzipFile`, and destination paths for `CopyFile`, `ZipFiles`, `HttpGet`, `HttpPost`/`HttpPut` `savePath`, and `PipeTransact` `savePath`) cannot write into or alter `system/`.
- **Restricted Secret & Host Config Files:** The following files are blocked from reading, inspecting, searching, copying, uploading, attaching, and zipping:
  - `system/kestrel.toml`
  - `system/llmcredentials.toml`
  - `system/mail_credentials.toml`
  - `system/mcp.json`
  - `system/helpers.toml`
- **Inline Output Caps:** Text-returning tools cap inline payloads at **`16,000` characters** per call to prevent wake-context bloat. Larger content should be saved to the sandbox or read in line/page windows.
- **`[NAP LOCK]` Wrap-Up Mode:** When context (`max_context_tokens`) or wake spend (`max_wake_tokens`) reaches 100%, Kestrel restricts the agent to **10 wrap-up tools** for `wrap_up_steps` grace turns before forcing `TOKEN_LIMIT_SLEEP`:
  > `Comment`, `SetState`, `WriteJournalEntry`, `WriteFile`, `AppendFile`, `EditFile`, `ZipFiles`, `RenderDocument`, `SendEmail`, `EnterSleep`.

---

## Quick Reference Index (44 Built-In Tools)

| Category | Tool | Wrap-Up (`[NAP LOCK]`) | Gate / Requirement |
| --- | --- | :---: | --- |
| **Memory & Telemetry** (5) | `Comment` | Yes | Always available |
| | `SetState` | Yes | Always available |
| | `GetAllState` | — | Always available |
| | `WriteJournalEntry` | Yes | Always available |
| | `ReadJournalEntries` | — | Always available |
| **Environment** (1) | `GetEnvironmentInfo` | — | Always available |
| **Filesystem & Archives** (15) | `ReadFile` | — | Sandbox; `16,000`-char cap |
| | `WriteFile` | Yes | Blocks `system/` |
| | `AppendFile` | Yes | Blocks `system/` |
| | `EditFile` | Yes | Blocks `system/` |
| | `DeleteFile` | — | Blocks `system/` |
| | `ListFiles` | — | Omits `system/` |
| | `InspectFile` | — | Blocks restricted secrets |
| | `CopyFile` | — | Blocks secret src & `system/` dest |
| | `MoveFile` | — | Blocks `system/` src & dest |
| | `CreateDirectory` | — | Blocks `system/` |
| | `MoveDirectory` | — | Blocks `system/` src & dest |
| | `DeleteDirectory` | — | Empty dirs only; blocks `system/` |
| | `SearchFiles` | — | Skips binary/PDF & secrets |
| | `ZipFiles` | Yes | Blocks `system/` dest & secrets |
| | `UnzipFile` | — | Blocks `system/` dest |
| **Optics & Imaging** (3) | `CaptureSnapshot` | — | `[hardware.optics].enabled` |
| | `InspectImage` | — | Vision sub-call; blocks secrets |
| | `EditImage` | — | Sandbox images |
| **PDFs** (4) | `GetPdfInfo` | — | Sandbox PDFs |
| | `ReadPdfPages` | — | Max 5 pages / `16,000` chars |
| | `SearchPdf` | — | Literal substring search |
| | `InspectPdfPage` | — | Vision sub-call |
| **Document Rendering** (1) | `RenderDocument` | Yes | Off-screen WebView2 |
| **REST / HTTP** (3) | `HttpGet` | — | `[hardware.rest].enabled` |
| | `HttpPost` | — | `[hardware.rest].allow_mutations` |
| | `HttpPut` | — | `[hardware.rest].allow_mutations` |
| **Email** (2) | `FetchInbox` | — | `mail_credentials.toml` `enabled` |
| | `SendEmail` | Yes | `enabled` + destination allowlist |
| **Named Pipe IPC** (1) | `PipeTransact` | — | `[hardware.ipc].enabled` + `allowed_pipes` |
| **Serial Hardware** (8) | `SerialListPorts` | — | `[hardware.serial]` + `allowed_ports` |
| | `SerialOpen` | — | Non-Bluetooth + `allowed_ports` |
| | `SerialClose` | — | Always safe |
| | `SerialWrite` | — | Global `TxArmed` |
| | `SerialDelay` | — | Interruptible sleep |
| | `SerialRead` | — | Open port |
| | `SerialFlush` | — | Open port |
| | `SerialReset` | — | Global `TxArmed` |
| **Chrono / Sleep** (1) | `EnterSleep` | Yes | Clamped to `[chrono]` bounds |
| **External MCP** (dynamic) | `mcp_<server>_<tool>` | — | `system/mcp.json` |

---

## 1. Memory & Operator Telemetry (`AgentTools.Memory.cs`)

| Tool | Signature & Defaults | Behavior |
| --- | --- | --- |
| `Comment` *(Wrap-Up)* | `Comment(message)` | Displays an ephemeral operator status message on the HUD. Not persisted to disk or journal. |
| `SetState` *(Wrap-Up)* | `SetState(key, value)` | Persists a small key-value string or JSON value to `system/state.json`. |
| `GetAllState` | `GetAllState()` | Returns all persisted key-value pairs from `system/state.json` as JSON. |
| `WriteJournalEntry` *(Wrap-Up)* | `WriteJournalEntry(narrative)` | Appends a timestamped entry to `system/journal.txt`. Maintains a rolling buffer of the **100 newest entries**. |
| `ReadJournalEntries` | `ReadJournalEntries(count = 10)` | Reads the newest `1–100` entries from `system/journal.txt`, ordered newest first. *(Note: Wake prompts automatically pre-load the newest 8 entries.)* |

---

## 2. Environment & Awareness (`AgentTools.Environment.cs`)

| Tool | Signature & Defaults | Behavior |
| --- | --- | --- |
| `GetEnvironmentInfo` | `GetEnvironmentInfo()` | Returns a JSON snapshot containing callsign, LLM provider/model, token caps, local/UTC time and timezone, uptime, OS/CPU/RAM/disk/network info, and live hardware/subsystem gates (`chrono`, `serial` including non-Bluetooth `availablePorts`, `openPorts`, and `allowedPorts`, plus `optics`, `rest`, `mail`, and `ipc`). |

---

## 3. Sandbox Filesystem & Archives (`AgentTools.FileSystem.cs`)

The filesystem serves as the agent's long-term memory and working surface. Prefer **metadata → search → windowed read → append or surgical edit** to keep token spend low.

### Reading, Writing & Editing

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `ReadFile` | `ReadFile(relativePath, startLine = 0, maxLines = 0, tailLines = 0)` | Reads UTF-8 text capped at **`16,000` characters** per call. Small files (`≤ 16,000` chars) return verbatim when no window is specified. Setting `tailLines > 0` overrides `startLine` and `maxLines` to read from the end of the file. |
| `WriteFile` *(Wrap-Up)* | `WriteFile(relativePath, content)` | Creates or overwrites a UTF-8 text file. Auto-creates missing parent directories. Blocks `system/`. |
| `AppendFile` *(Wrap-Up)* | `AppendFile(relativePath, content, ensureLeadingNewline = true)` | Appends text to the end of a file **without reading it into context**. Creates the file and missing parent directories if needed. Blocks `system/`. |
| `EditFile` *(Wrap-Up)* | `EditFile(relativePath, oldText, newText, replaceAll = false)` | Exact-literal block replacement that preserves the rest of the file and existing CRLF/LF line endings. Requires a unique match unless `replaceAll = true`. Pass empty `newText` to delete the matched block. Blocks `system/`. |
| `DeleteFile` | `DeleteFile(relativePath)` | Deletes a file from the sandbox. Blocks `system/`. |

### Discovery, Inspection & Organization

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `ListFiles` | `ListFiles(relativeDir = "", pattern = "*", maxResults = 200)` | Recursively lists files while omitting `system/`. `pattern` is a filename wildcard only (no `/` or `\`). `maxResults` is clamped to `1–500`. Returns JSON `{ matchingCount, truncated, files }`. |
| `InspectFile` | `InspectFile(relativePath)` | Inspects a file or directory without loading file contents. **Files:** returns `sizeBytes`, `sizeFormatted`, `extension`, `contentKind` (`text`/`binary`/`empty`), `category`, `lineCount` (text/empty files `≤ 10 MB`), `sha256` (files `≤ 50 MB`), UTC timestamps, `isReadOnly`, `isProtectedSystemPath`, and `suggestedTools`. **Directories:** returns direct counts, `isEmpty`, up to 50 `directEntries`, `truncatedEntries`, and timestamps. Blocks restricted secrets under `system/`. |
| `CopyFile` | `CopyFile(sourcePath, destinationPath, overwrite = false)` | Copies a text or binary file and auto-creates destination parent directories. Blocks restricted credential sources and `system/` destinations. |
| `MoveFile` | `MoveFile(sourcePath, destinationPath, overwrite = false)` | Moves or renames a file (`destinationPath` must include the target filename) and auto-creates destination parent directories. Blocks `system/` on both ends. |
| `CreateDirectory` | `CreateDirectory(relativePath)` | Creates a directory and any missing parent directories. Blocks `system/`. |
| `MoveDirectory` | `MoveDirectory(sourceDir, destinationDir)` | Moves or renames an entire directory in one step (supports case-only renames). Blocks `system/`, self-nesting, and existing destinations. |
| `DeleteDirectory` | `DeleteDirectory(relativePath)` | Deletes an **empty** directory only (returns `ERR_DIR_NOT_EMPTY` if non-empty). Blocks `system/`. |

### Searching & Archives

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `SearchFiles` | `SearchFiles(query, relativePath = "", caseSensitive = false, maxMatches = 25, isRegex = false)` | Searches UTF-8 text files in a file or directory by literal string (`isRegex = false`) or .NET regular expression (`isRegex = true`, 250 ms per-line timeout). `maxMatches` is clamped to `1–100`. Skips binary/PDF files and restricted secrets. Errors include `ERR_INVALID_REGEX` and `ERR_REGEX_TIMEOUT`. Returns JSON `{ query, isRegex, matchCount, truncated, matches }`. |
| `ZipFiles` *(Wrap-Up)* | `ZipFiles(sourcePath, zipRelativePath, overwrite = false)` | Compresses a file, directory, or sandbox root (`""`) into a `.zip` archive. Limits: **500 entries** and **100 MB raw**. Excludes restricted secrets and `.kestrel_tmp`. Blocks `system/` destinations. |
| `UnzipFile` | `UnzipFile(zipRelativePath, destinationDir = "", overwrite = false)` | Safely extracts a `.zip` archive with zip-slip and zip-bomb protection. Limits: **500 entries**, **50 MB per file**, **100 MB total**. Blocks `system/` destinations. Reports up to 50 extracted file paths (`truncatedList`). |

**Recommended Large-File Workflow:**
1. Call `InspectFile("notes/log.md")` to check size, `lineCount`, and `contentKind`.
2. Call `SearchFiles("ERROR", "notes/log.md")` (or `isRegex = true`) to find relevant line numbers.
3. Call `ReadFile("notes/log.md", startLine, maxLines)` or `ReadFile("notes/log.md", tailLines = 80)` to read only what you need.
4. Use `AppendFile` for new log/note entries and `EditFile` for surgical changes.

---

## 4. Optics & Image Editing (`AgentTools.Optics.cs`)

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `CaptureSnapshot` | `CaptureSnapshot()` | Captures a JPG frame from the active OpenCV camera into `captures/`. Gated by `[hardware.optics].enabled`. |
| `InspectImage` | `InspectImage(relativePath, question = "Describe everything you see...")` | Runs a multimodal vision sub-call (token spend tracked as non-main-context in `WakeTokenTracker`). Returns an image dimensions header plus the vision description. Blocks restricted secrets. |
| `EditImage` | `EditImage(sourcePath, outputPath, cropBoxJson = "", redactBoxesJson = "", coordinateUnit = "normalized", redactColor = "white", overwrite = true)` | Applies **redactions before cropping** in a single pass. Supports `.jpg`, `.jpeg`, `.png`, `.webp`, and `.bmp`. `coordinateUnit` is `"normalized"` (`0–1`) or `"pixels"`. `redactColor` accepts `"white"`, `"black"`, `#RGB`, or `#RRGGBB`. Saves atomically via `.kestrel_tmp`. |

**Tip:** When redacting sensitive areas before sharing or cropping, pass both `redactBoxesJson` and `cropBoxJson` in one `EditImage` call using coordinates from a single `InspectImage` pass.

---

## 5. PDF Manuals & Schematics (`AgentTools.Pdf.cs`)

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `GetPdfInfo` | `GetPdfInfo(relativePath)` | Returns PDF metadata, `pageCount`, and up to 100 bookmarks/TOC entries. |
| `ReadPdfPages` | `ReadPdfPages(relativePath, startPage = 1, endPage = 0)` | Extracts text in reading order using PdfPig. Max **5 pages** and **`16,000` characters** per call. `endPage = 0` reads only `startPage`. |
| `SearchPdf` | `SearchPdf(relativePath, query, startPage = 1, endPage = 0, caseSensitive = false, maxMatches = 25)` | Literal substring search across PDF pages (`maxMatches` clamped to `1–100`). Returns `{ page, line, text }` matches. |
| `InspectPdfPage` | `InspectPdfPage(relativePath, pageNumber, question = "...", dpi = 150)` | Renders a single page to PNG in memory (`dpi` clamped to `72–300`) and sends it to the vision model (spend recorded in `WakeTokenTracker`). |

**Recommended PDF-to-Notes Workflow:**
1. Call `GetPdfInfo` to inspect page count and TOC.
2. Use `SearchPdf` to jump to the relevant pages.
3. Read small ranges (`1–5` pages) with `ReadPdfPages`, or use `InspectPdfPage` for diagrams, pinouts, and schematics.
4. Persist key facts into sandbox Markdown files with `AppendFile` so you never have to re-read the PDF.

---

## 6. Document & Report Rendering (`AgentTools.Documents.cs`)

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `RenderDocument` *(Wrap-Up)* | `RenderDocument(sourcePath, outputPath, title = "", theme = "light", landscape = false, overwrite = true)` | Converts `.md`, `.markdown`, `.html`, or `.htm` into `.pdf`, `.html`, or `.htm` via Markdig and an isolated off-screen WebView2 renderer. Automatically embeds relative sandbox images. `theme` accepts `"light"` or `"dark"`. |

---

## 7. Controlled REST / HTTP I/O (`AgentTools.Rest.cs`)

All HTTP tools require `[hardware.rest].enabled = true` and obey `[hardware.rest].timeout_seconds` (clamped `1–120`). Only `http://` and `https://` URLs are permitted.

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `HttpGet` | `HttpGet(url, savePath = "", headersJson = "", stripHtml = true)` | Inline responses are capped at **`16,000` characters** / 512 KB (strips HTML tags when `stripHtml = true`). When `savePath` is provided, downloads up to **25 MB** atomically via `.kestrel_tmp` (blocks `system/`). |
| `HttpPost` | `HttpPost(url, body = "", bodyFilePath = "", contentType = "application/json", savePath = "", headersJson = "")` | Requires `[hardware.rest].allow_mutations = true`. Supply **either** `body` **or** `bodyFilePath` (not both). Blocks restricted secrets on upload and `system/` on `savePath`. |
| `HttpPut` | `HttpPut(url, body = "", bodyFilePath = "", contentType = "application/json", savePath = "", headersJson = "")` | Same mutation gate and upload/save rules as `HttpPost`. |

---

## 8. POP3 / SMTP Email (`AgentTools.Mail.cs`)

Controlled by `system/mail_credentials.toml` (hot-reloaded on every poll, fetch, or send).

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `FetchInbox` | `FetchInbox(maxMessages = 10)` | `maxMessages` is clamped to `1–50`. Screens **all senders** (including trusted addresses) through **Layer 1** deterministic checks (SPF/DKIM/DMARC, spam headers, bulk/unsubscribe filters, hidden HTML/zero-width stripping, dangerous attachment extension blocking) and **Layer 2** isolated zero-tool LLM bouncer. Untrusted, spam, and malicious emails are hard-deleted from POP3 immediately. If Layer 2 fails and `fail_closed = true`, affected emails are held on POP3 for retry. Blocked attachments are reported as `[SKIPPED_BLOCKED_EXT:...]`; safe attachments are saved to `inbox_attachments/`. Returns `fetchedCount`, `blockedUntrustedCount`, `blockedSecurityCount`, `heldForRetryCount`, `totalOnServerBeforeFetch`, `remainingOnServer`, `truncatedOutput`, and `messages`. |
| `SendEmail` *(Wrap-Up)* | `SendEmail(to, subject, body = "", htmlBody = "", htmlBodyFile = "", attachmentPath = "", inReplyTo = "", urgent = false)` | Sends via SMTP, gated by `allowed_destination_addresses`. Supply **either** `htmlBody` **or** `htmlBodyFile` (not both; auto-generates a plain-text fallback when `body` is empty). Blocks restricted secrets on `htmlBodyFile` and `attachmentPath`. |

---

## 9. Local Win32 Named Pipe IPC (`AgentTools.Ipc.cs`)

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `PipeTransact` | `PipeTransact(pipeName, request, readTimeoutMs = 0, savePath = "", decodeBase64 = false)` | Sends a request to a local Win32 Message-mode named pipe and reads the response. `pipeName` must be a short name only (letters, digits, `_`, `-` — no `\\.\pipe\` prefix). Gated by `[hardware.ipc].enabled` and `allowed_pipes`. `readTimeoutMs = 0` uses `default_read_timeout_ms` (`10000`, clamped `100–120000`). Inline responses are capped at **`16,000` characters**. With `savePath`, writes raw or Base64-decoded bytes (up to **16 MiB**, strips `data:...;base64,`) atomically via `.kestrel_tmp`. Blocks `system/` `savePath`. |

---

## 10. Synchronous Serial Port Control (`AgentTools.Serial.cs`)

Designed for predictable, Arduino-friendly 8N1 ASCII communication. Serial ports remain open across sleep/wake cycles.

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `SerialListPorts` | `SerialListPorts()` | Lists non-Bluetooth COM ports discovered via WMI, filtered by `[hardware.serial].allowed_ports`. Returns JSON array `[{ Port, Description, Open }]`. |
| `SerialOpen` | `SerialOpen(portName, baudRate = 9600)` | Opens a port in **8N1 ASCII** mode with `DtrEnable = false` and `RtsEnable = false` (`baudRate = 0` uses `default_baud`). Blocks Bluetooth and disallowed ports. Reopens cleanly if the same port is already open. |
| `SerialClose` | `SerialClose(portName)` | Closes the specified serial port. Safe to call if already closed. |
| `SerialWrite` | `SerialWrite(portName, text, charDelayMs = 0)` | Requires global **`TxArmed`**. Flushes stale RX data, validates printable ASCII (`0x20–0x7E` or tab), and appends CRLF. `charDelayMs` (`0–500`) throttles per-character pacing for slow microcontrollers. |
| `SerialDelay` | `SerialDelay(milliseconds)` | Synchronous, interruptible delay (`1–30,000` ms) that respects cancellation/E-STOP. |
| `SerialRead` | `SerialRead(portName, maxLines = 50, idleTimeoutMs = 200)` | Raw-byte ASCII read stripping bytes `>= 0x80` and handling CRLF without spurious blank lines. Caps output at **`16,000` characters**. `maxLines` clamped `1–500`; `idleTimeoutMs` clamped `20–10,000`. Returns a JSON array of strings. |
| `SerialFlush` | `SerialFlush(portName, quietMs = 100)` | Discards incoming RX data until the line stays quiet for `quietMs` (`20–5,000` ms, with a 5-second safety cap). |
| `SerialReset` | `SerialReset(portName, pulseMs = 100)` | Requires global **`TxArmed`**. Pulses DTR for `50–1,000` ms to hardware-reset attached microcontrollers. |

**Recommended Arduino Reset Sequence:**
1. `SerialReset("COM3", 100)`
2. `SerialDelay(2000)` *(wait for bootloader; typically `1500–2500` ms)*
3. `SerialFlush("COM3", 100)` *(clear boot noise before issuing commands)*

---

## 11. Chrono / Sleep Control (`AgentTools.Chrono.cs`)

| Tool | Signature & Defaults | Behavior & Limits |
| --- | --- | --- |
| `EnterSleep` *(Wrap-Up)* | `EnterSleep(durationMinutes, wakeObjective)` | Persists `wakeObjective` for the next wake cycle and ends the current wake episode. `durationMinutes` is clamped to `[chrono].min_sleep_minutes` .. `max_sleep_minutes` (defaults `1.0–1440.0`). |

---

## 12. External `stdio` MCP Tools (`McpToolManager.cs`)

Kestrel can dynamically register external tools from Model Context Protocol servers configured in `system/mcp.json` (under `mcpServers`).

- **Naming:** Exposed to the agent as `mcp_<server>_<tool>` (truncated to a maximum of 64 characters).
- **Filtering:** Supports per-server `includeTools` and `excludeTools` lists in `system/mcp.json`.
- **Timeouts & Limits:** **20-second** server startup timeout, **60-second** per-call timeout, and **`16,000`-character** output cap.
- **Security Note:** `system/mcp.json` is treated as a restricted host config file and cannot be read, searched, copied, or zipped by the agent. MCP tools are **not** available during `[NAP LOCK]` wrap-up mode.
