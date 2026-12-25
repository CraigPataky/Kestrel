# Project Kestrel — TOML Configuration Reference

Every Kestrel agent folder (default: `C:\kestrel\agents\default`) stores its host configuration under `system/`. All four TOML files below are **read/write-protected** from the agent's filesystem, search, and archive tools, and Kestrel **never overwrites** an existing config file once created.

| File | Purpose | Reload Behavior | Key/Section Casing |
| --- | --- | --- | --- |
| `system/kestrel.toml` | Core harness, chrono, hardware, REST, and IPC gates | Read on startup | Strict lowercase `snake_case` |
| `system/llmcredentials.toml` | LLM provider, model, API key, and token-budget overrides | Read on startup | Case- & underscore-insensitive (`[llm]` or `[Llm]`, or root-level) |
| `system/mail_credentials.toml` | Per-agent POP3/SMTP credentials, sleep polling, and address allowlists | **Hot-reloaded** on every poll, fetch, or send | Case- & underscore-insensitive (root-level or `[mail]`) |
| `system/helpers.toml` | Local helper daemons/processes launched when Kestrel boots | Read on startup | Case- & underscore-insensitive (`[[helpers]]` or `[[helper]]`) |

---

## 1. `system/kestrel.toml`

Main harness configuration file. Uses strict `snake_case` section and key names. If an existing `system/kestrel.toml` omits newer keys, Kestrel silently applies the built-in defaults below.

### `[system]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `callsign` | string | `"KESTREL-01"` | Agent callsign displayed in the window title bar, HUD banner, and `GetEnvironmentInfo`. |
| `sandbox_root` | string | `"C:\\kestrel\\agents\\default"` | Seeded with the agent directory on first run, but always dynamically bound at startup to the active agent folder so cloned folders remain portable. |
| `enable_audio_synth` | bool | `true` | Reserved toggle for HUD synthesized audio feedback. |
| `enable_comment_tts` | bool | `false` | Speaks `Comment(...)` messages synchronously via Windows SAPI (`System.Speech`) until finished (also toggleable live via the HUD `COMMENT TTS` checkbox). |

### `[llm]`
Fallback LLM configuration. Any key present in `system/llmcredentials.toml` overrides the corresponding `[llm]` key here.

| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `provider` | string | `"ollama"` *(starter `llmcredentials.toml`: `"azure-foundry"`)* | LLM backend provider. Supported values: `"azure-foundry"`, `"openai"`, `"gemini"` (also accepts `"google"`, `"google-gemini"`). |
| `endpoint` | string | `"http://localhost:11434"` *(starter `llmcredentials.toml`: `"https://your-foundry-resource.services.ai.azure.com/models"`)* | Base endpoint URL for OpenAI / Azure Foundry clients. Ignored for native Google Gemini (`https://generativelanguage.googleapis.com`). |
| `model` | string | `"qwen2.5:14b"` *(starter `llmcredentials.toml`: `"gpt-6-sol"`)* | Model or deployment name (e.g. `gemini-3.8-flash`, `gpt-5.4`). |
| `api_key` | string | `""` *(starter `llmcredentials.toml`: `"REPLACE_WITH_YOUR_API_KEY"`)* | Direct API key. Prefer keeping secrets in `system/llmcredentials.toml` or using `api_key_env`. |
| `api_key_env` | string | `"KESTREL_LLM_KEY"` | Environment variable checked when `api_key` is empty or still set to `"REPLACE_WITH_YOUR_API_KEY"`. |
| `temperature` | float | `0.2` | Sampling temperature. Negative values fall back to `0.2`. |
| `max_context_messages` | int | `40` | Maximum message count kept in the active wake conversation before oldest tool turns are trimmed. Values `<= 0` reset to `40` (runtime minimum floor is `8`). |
| `max_context_tokens` | int | `45000` | Per-turn prompt context bloat cap (`CTX`). At **80%** Kestrel sends a `[DROWSY]` soft nudge; at **100%** Kestrel locks read/explore tools (`[NAP LOCK]`) so only output/commit and sleep tools remain. Set to `0` to disable. |
| `max_wake_tokens` | int | `300000` | Cumulative token spend cap across a single wake episode (planner turns + thinking tokens + `InspectImage` / `InspectPdfPage` / `MailSecurityFilter` sub-calls). Follows the same 80% drowsy / 100% lockdown policy and resets to `0` on sleep. Set to `0` to disable. |
| `wrap_up_steps` | int | `5` | Number of grace turns granted after `[NAP LOCK]` engages to commit files/state/journal/email and call `EnterSleep` before Kestrel forces `TOKEN_LIMIT_SLEEP`. Clamped to `1..20` (`<= 0` resets to `5`). |

> **Wrap-Up Allowed Tools During `[NAP LOCK]`:** `WriteFile`, `AppendFile`, `EditFile`, `SetState`, `WriteJournalEntry`, `Comment`, `RenderDocument`, `ZipFiles`, `SendEmail`, and `EnterSleep`.

### `[chrono]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `min_sleep_minutes` | float | `1.0` | Minimum allowed sleep duration (minutes) for `EnterSleep` and forced safety sleeps. Values `<= 0` reset to `1.0`. |
| `max_sleep_minutes` | float | `1440.0` | Maximum allowed sleep duration (minutes, default 24 hours). Clamped to `>= min_sleep_minutes`. |
| `auto_resume_on_boot` | bool | `true` | If `true`, starts the autonomous agent loop automatically on boot using persisted `wake_objective` (or the default onboarding objective). |

### `[hardware.serial]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | Master enable flag for serial port hardware support. |
| `allow_tx` | bool | `false` | Initial serial transmit gate. Keep `false` so actuators start read-only until armed by the operator. |
| `default_baud` | int | `9600` | Default baud rate used when `SerialOpen` is called with `baudRate = 0`. |
| `estop_command` | string | `"M112"` | Command broadcast (with CRLF) to all open serial ports when `[ESC]` or the HUD Hardware E-STOP button is triggered. |
| `allowed_ports` | string[] | `[]` | Case-insensitive allowlist of COM ports (e.g. `["COM3", "COM4"]`) exposed to `SerialListPorts` and permitted by `SerialOpen`. Empty list allows any non-Bluetooth COM port. |
| `auto_connect_ports` | string[] | `[]` | Legacy/reserved COM port list retained for compatibility with existing `kestrel.toml` files. |

### `[hardware.optics]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | Enables the local OpenCV camera preview and `CaptureSnapshot`. |
| `device_index` | int | `0` | Zero-based OpenCV camera device index. |
| `preview_fps` | int | `10` | Live HUD optical viewport refresh rate (frames per second). |
| `capture_width` | int | `1280` | Requested camera frame width in pixels. |
| `capture_height` | int | `720` | Requested camera frame height in pixels. |

### `[hardware.rest]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | Master gate for `HttpGet`, `HttpPost`, and `HttpPut`. |
| `allow_mutations` | bool | `false` | Must be `true` to allow `HttpPost` and `HttpPut`. When `false`, only `HttpGet` is permitted. |
| `timeout_seconds` | int | `15` | Per-request HTTP timeout in seconds. Clamped to `1..120` at runtime. |

### `[hardware.ipc]`
| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | Master gate for `PipeTransact` (local Win32 Message-mode named pipe IPC). |
| `default_read_timeout_ms` | int | `10000` | Default response timeout in milliseconds when `PipeTransact` is called with `readTimeoutMs = 0`. Clamped to `100..120000`. |
| `allowed_pipes` | string[] | `[]` | Case-insensitive allowlist of short pipe names (e.g. `["STL_RENDERER"]`, without `\\.\pipe\`). An empty list permits any valid local pipe name. |

### `[comms.mail]` *(Legacy Fallback Defaults)*
Live mail operations read `system/mail_credentials.toml`. These `[comms.mail]` values are only used as seed fallbacks when creating a brand-new `system/mail_credentials.toml`.

| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `smtp_host` | string | `"127.0.0.1"` | Fallback SMTP host for initial seed (replaced by `"smtp.example.com"` if left as `"127.0.0.1"`). |
| `smtp_port` | int | `587` | Fallback SMTP port (`<= 0` becomes `587`). |
| `smtp_use_ssl` | bool | `false` | Legacy field (`mail_credentials.toml` seeds `smtp_use_ssl = true`). |
| `pop3_host` | string | `"127.0.0.1"` | Fallback POP3 host for initial seed (replaced by `"pop.example.com"` if left as `"127.0.0.1"`). |
| `pop3_port` | int | `110` | Fallback POP3 port (`110` or `<= 0` seeds `995`). |
| `pop3_use_ssl` | bool | `false` | Legacy field (`mail_credentials.toml` seeds `pop3_use_ssl = true`). |
| `max_attachment_mb` | int | `25` | Fallback max attachment size in MB. |
| `poll_interval_seconds` | int | `30` | Legacy field (superseded by `poll_interval_minutes` in `mail_credentials.toml`). |
| `delete_from_server_on_fetch` | bool | `true` | Fallback delete-on-fetch behavior for initial seed. |
| `operator_address` | string | `"operator@kestrel.local"` | Legacy operator address metadata. |

### `[[agents]]` *(Profile Metadata)*
Optional array of agent profile records. The first entry provides fallback `callsign`, `email`, and `password_env` values for `system/mail_credentials.toml`.

| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `callsign` | string | `"KESTREL-CORE"` | Fallback mail display callsign when seeding `mail_credentials.toml`. |
| `email` | string | `"core@kestrel.local"` | Fallback email address when seeding `mail_credentials.toml`. |
| `password_env` | string | `"KESTREL_CORE_PASS"` | Environment variable checked if `password` in `mail_credentials.toml` is empty or `"REPLACE_WITH_MAIL_PASSWORD"`. |
| `wake_on_serial` | bool | `true` | Profile metadata for serial wake triggers. |
| `wake_on_urgent_mail` | bool | `true` | Profile metadata for mail wake triggers. |

---

## 2. `system/llmcredentials.toml`

Dedicated LLM credentials and model settings file (kept separate from `kestrel.toml` so secrets stay out of version control). Parsed **case-insensitively and underscore-insensitively**—keys may live under `[llm]`, `[Llm]`, or at the root level. Any key defined here takes precedence over `[llm]` in `system/kestrel.toml`.

| Key | Accepted Aliases | Starter Default | Description |
| --- | --- | --- | --- |
| `provider` | — | `"azure-foundry"` | `"azure-foundry"`, `"openai"`, or `"gemini"` (`"google"`, `"google-gemini"`). |
| `endpoint` | — | `"https://your-foundry-resource.services.ai.azure.com/models"` | Endpoint URL for OpenAI / Azure Foundry. |
| `model` | — | `"gpt-6-sol"` | Active model or deployment ID. |
| `api_key` | `apikey` | `"REPLACE_WITH_YOUR_API_KEY"` | Provider API key. |
| `api_key_env` | `apikey_env` | `"KESTREL_LLM_KEY"` | Environment variable fallback when `api_key` is blank or placeholder. |
| `temperature` | — | `0.2` | Sampling temperature (`< 0` resets to `0.2`). |
| `max_context_messages` | — | `40` | History message trimming cap (`<= 0` resets to `40`). |
| `max_context_tokens` | — | `45000` | Per-turn prompt context bloat cap (`0` = disabled). |
| `max_wake_tokens` | — | `300000` | Cumulative per-wake token cap (`0` = disabled). |
| `wrap_up_steps` | — | `5` | Grace turns allowed during `[NAP LOCK]` (`1..20`). |

### Example `system/llmcredentials.toml`
```toml
[Llm]
provider = "gemini"
model = "gemini-3.8-flash"
api_key_env = "GEMINI_API_KEY"
temperature = 0.2
max_context_messages = 40
max_context_tokens = 45000
max_wake_tokens = 300000
wrap_up_steps = 5
```

---

## 3. `system/mail_credentials.toml`

Per-sandbox POP3/SMTP credentials, sleep-polling cadence, and inbound/outbound security allowlists. **Hot-reloaded automatically** on every sleep poll, `FetchInbox`, and `SendEmail` (no restart required). Parsed case- and underscore-insensitively at root level or under `[mail]`.

| Key | Type | Default | Description |
| --- | --- | --- | --- |
| `enabled` | bool | `false` | Master enable switch for POP3 sleep polling, `FetchInbox`, and `SendEmail`. |
| `callsign` | string | First `[[agents]].callsign` or `[system].callsign` (`"KESTREL-01"`) | Friendly sender display name used on outgoing email. |
| `email` | string | First `[[agents]].email` or `"kestrel@example.com"` | Agent's email address (used as `From` and default login username). |
| `username` | string | `""` | Explicit POP3/SMTP login username. When empty, defaults to `email`. |
| `password` | string | `"REPLACE_WITH_MAIL_PASSWORD"` | Mailbox password / app password. Falls back to `[[agents]].password_env` if blank or placeholder. Optional for loopback hosts (`localhost`, `127.0.0.1`, `::1`). |
| `pop3_host` | string | `"pop.example.com"` | POP3 server hostname or IP. |
| `pop3_port` | int | `995` | POP3 port (`1..65535`). |
| `pop3_use_ssl` | bool | `true` | `true` uses implicit SSL (`SslOnConnect`) on port `995` and `StartTls` on other ports; `false` disables TLS. |
| `smtp_host` | string | `"smtp.example.com"` | SMTP server hostname or IP. |
| `smtp_port` | int | `587` | SMTP port (`1..65535`). |
| `smtp_use_ssl` | bool | `true` | `true` uses implicit SSL (`SslOnConnect`) on port `465` and `StartTls` on other ports; `false` disables TLS. |
| `poll_interval_minutes` | float | `5.0` | How often Kestrel checks POP3 for waiting mail while sleeping (non-destructive; wakes agent with `MAIL_AVAILABLE` when `wake_on_mail = true`). Clamped to `0.25..1440.0`. |
| `wake_on_mail` | bool | `true` | When `true`, Kestrel polls POP3 during sleep and wakes early if mail arrives. Set to `false` for public-facing or high-volume agents that should only check mail on their scheduled wake cadence. |
| `delete_from_server_on_fetch` | bool | `true` | When `true`, `FetchInbox` deletes allowed messages from the POP3 server after fetching. |
| `max_attachment_mb` | int | `25` | Maximum attachment size in megabytes for inbound/outbound email. Clamped to `1..100`. |
| `spam_filter_enabled` | bool | `true` | Enables **Layer 1** deterministic inbound screening: hard-deletes emails with explicit SPF/DKIM/DMARC failures (`Authentication-Results`, `ARC-Authentication-Results`, `Received-SPF`) or upstream provider spam verdicts (`X-Spam-Flag`, `X-Spam-Status`, `X-Spam-Bar`, Microsoft antispam), strips hidden HTML/zero-width obfuscation, and skips dangerous executable attachment extensions. |
| `reject_bulk_mail` | bool | `true` | Part of Layer 1 (`spam_filter_enabled`). Hard-deletes bulk/newsletter/automated messages carrying `Precedence: bulk|list|junk`, `List-Unsubscribe`, or `Auto-Submitted` (other than `no`). |
| `llm_filter_enabled` | bool | `true` | Enables **Layer 2** isolated, zero-tool 1-shot LLM bouncer screening for **all** inbound mail (including trusted senders) before messages enter agent context or attachments are saved. Messages classified as `SPAM` or `MALICIOUS` (prompt injection, phishing, spoofing, credential harvesting) are hard-deleted from POP3 immediately. |
| `fail_closed` | bool | `true` | Controls Layer 2 behavior when the LLM bouncer errors, times out (20s), or returns unparseable JSON. When `true`, delivery to the agent is blocked **and the message is left on POP3 for retry** rather than hard-deleted. When `false`, falls back to allowing the message through. |
| `blocked_attachment_extensions` | string[] | `[".exe", ".dll", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr", ".hta", ".lnk", ".pif", ".com", ".reg", ".jar", ".iso", ".img"]` | Attachment file extensions skipped (not written to `inbox_attachments/`) even on allowed emails when `spam_filter_enabled = true`. |
| `trusted_source_addresses` | string[] | `["ANY_ADDRESS"]` | Allowed sender email addresses. Include `"ANY_ADDRESS"` to accept all senders, or list explicit addresses. **Untrusted incoming emails are hard-deleted immediately from the POP3 server on fetch.** Trusted senders are still screened by Layer 1 + Layer 2. |
| `allowed_destination_addresses` | string[] | `["ANY_ADDRESS"]` | Allowed outbound recipient addresses for `SendEmail`. Include `"ANY_ADDRESS"` to allow all recipients, or list explicit addresses. |

---

## 4. `system/helpers.toml`

Operator-configured local helper programs (such as Win32 Named Pipe daemons, renderers, or spoolers) launched fire-and-forget when Kestrel starts. Kestrel does not terminate helpers on exit; each helper manages its own single-instance mutex or named-pipe bind.

Each helper is defined as a `[[helpers]]` (or `[[helper]]`) table entry. Keys are parsed **case-insensitively and underscore-insensitively**. Use single-quoted TOML strings (`'...'`) for Windows paths so backslashes do not need escaping.

| Key | Accepted Aliases | Type | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | — | string | Executable filename without extension (or `"helper"`) | Friendly helper name reported in `HELPER_LAUNCHED` / `HELPER_ERROR` telemetry. |
| `enabled` | — | bool | `true` | Set to `false` to disable launching this entry without removing it. |
| `hidden` | — | bool | `true` | `true` launches with no console window (`CreateNoWindow = true`, `UseShellExecute = false`); `false` opens a normal visible window for debugging. |
| `path` | `filepath`, `file_path`, `exe` | string | *(required)* | Executable path or command on `PATH`. Supports `{AGENT_DIR}` and Windows `%ENV_VAR%` expansion. Relative paths with slashes resolve against the active agent folder. |
| `args` | `arguments`, `command_line_args` | string | `""` | Command-line arguments passed to the helper. Supports `{AGENT_DIR}` expansion. |
| `working_dir` | `working_directory`, `cwd` | string | Executable's parent directory (if explicit path) or agent folder | Working directory for the helper process. Supports `{AGENT_DIR}` and `%ENV_VAR%` expansion. |

### Example `system/helpers.toml`
```toml
[[helpers]]
name = "STL_Renderer"
enabled = true
hidden = false
path = 'python.exe'
args = '"C:\kestrel\Helpers\stlrenderer\stl_renderer.py" --sandbox "{AGENT_DIR}" --pipe STL_RENDERER'
```
