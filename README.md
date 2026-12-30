<div align="center">

<img src="src/Octopus.App/Assets/Icon/logo.png" alt="Octopus Logo" width="116" />

# Octopus

**Source-Available Agentic Development Environment (ADE) & Native AI Coding Workbench**

Organize terminals, 64 AI coding agents (Claude Code, Codex CLI, Gemini CLI, OpenCode & more), Bots, IM channels, files, Git worktrees, multi-backend sandboxes, SSH tunnels, cloud desktops, and remote devices — built natively with .NET 11, **AwAUI**, and NativeAOT, protected with end-to-end encryption.

**English** · [简体中文](README.zh-CN.md)

[![GitHub Release](https://img.shields.io/github/v/release/AIDotNet/Octopus?include_prereleases&style=flat-square)](https://github.com/AIDotNet/Octopus/releases)
[![CI](https://img.shields.io/github/actions/workflow/status/AIDotNet/Octopus/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/AIDotNet/Octopus/actions/workflows/ci.yml)
[![GitHub Stars](https://img.shields.io/github/stars/AIDotNet/Octopus?style=flat-square)](https://github.com/AIDotNet/Octopus/stargazers)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1-red?style=flat-square)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![AwAUI](https://img.shields.io/badge/AwAUI-0.3-0EA5E9?style=flat-square)](https://awaui.com/)
[![AwAUI.Arc](https://img.shields.io/badge/AwAUI.Arc-0.3-38BDF8?style=flat-square)](https://awaui.com/)

[Website](https://octoterm.si/en) · [What is an ADE?](https://octoterm.si/en/docs/concepts/ade) · [Docs](https://octoterm.si/en/docs) · [64 Agents](https://octoterm.si/en/agents) · [Downloads](https://octoterm.si/en/download) · [X (@octoterm)](https://x.com/octoterm) · [Changelog](CHANGELOG.md) · [Issues](https://github.com/AIDotNet/Octopus/issues) · [WeChat Group](#community)

</div>

---

## Why an ADE (Agentic Development Environment)?

Traditional IDEs were designed for one developer editing one file at a time. **Octopus** is a source-available, cross-platform **ADE (Agentic Development Environment)** built for orchestrating multiple AI coding agents in parallel — with **64 built-in agents**, seamless **ACP Visual GUI ⇄ PTY Terminal** switching (51 ACP-capable agents), **multi-agent collaboration & Fleet Workbench**, **persistent Bots & 9 IM channels**, **Git Worktree & 6-backend sandbox isolation**, **standalone CLI/daemon**, and **end-to-end encrypted mobile & cloud desktop control**. Read the full [ADE vs IDE architectural guide](https://octoterm.si/en/docs/concepts/ade) or explore [all 64 supported agents](https://octoterm.si/en/agents).

## At a Glance

| Pillar | What Octopus Gives You |
| --- | --- |
| **Native AwAUI + NativeAOT** | Built on **.NET 11**, **AwAUI**, **AwAUI.Arc**, and **NativeAOT** across macOS, Windows, Linux, Android, iOS, and HarmonyOS NEXT — GPU-accelerated native rendering, fast startup, low memory, zero Electron or browser runtime overhead. |
| **64 Agents · Dual Mode** | Auto-detects 64 coding agent CLIs; **51 agents** run in the rich **ACP Visual GUI** (default on fresh installs) with instant switch to real PTY terminals and isolated multi-account support. |
| **Collab, Fleet & Sandboxes** | Parallelize work with Git Worktrees, 6 sandbox backends (Docker, Podman, Apple Container, Remote Docker, OpenSandbox, Cloud), cross-device `@` delegation, and a visual **Fleet Workbench**. |
| **Bots, IM Channels & Schedules** | Run persistent Bots with memory, schedules, and cross-host delegation — bridged natively to Feishu/Lark, DingTalk, WeCom, WeChat ClawBot, QQ Bot, Telegram, Discord, Slack, and Local Bridge. |
| **Zero-Knowledge Remote & CLI** | Control desktops, cloud hosts, and hardware-accelerated **Cloud Desktops** from another computer, phone, or the headless `octopus` CLI/daemon over LAN, official encrypted relay, or self-hosted server. |

---

## Features

### Project-Centric Workbench
- **Projects & Groups**: Organize terminals, coding agents, and open files per project; switching projects keeps background sessions alive. Customize project tiles with Lucide icons, pixel icons, or custom images, and drag-and-drop to reorder projects and sessions.
- **Shared Group Directories**: Enable *Merge Working Directories* on a project group to automatically pass sibling local project folders to agents that support additional directories.
- **Flexible Dock, Split Panes & Detached Windows**: Split tabs horizontally or vertically with per-project saved layouts, scrollable tab overflow with an **All Tabs** quick filter, inline tab rename, and pop-out **detached floating session windows** that stay synced with the sidebar.
- **Git Worktree Branch Workspaces**: Spin up isolated branch workspaces so multiple agents edit separate branches concurrently without file conflicts, complete with workspace health inspection and cleanup prompts.
- **Native Desktop Polish**: Built with `AwAUI` and `AwAUI.Arc` supporting **Compact** and **Comfortable** density, light/dark themes, OS-native window glass (macOS Vibrancy, Windows Acrylic/Mica), English / Simplified Chinese UI, system tray / menu bar residency with live activity status, startup session/tab restore, one-click import from **Orca** or **T3 Code**, and crash resilience under `~/.octopus/logs/`.

### 64 Built-in AI Coding Agents & ACP Visual GUI
- **Dual-Mode Workflow (ACP GUI ⇄ Terminal)**:
  - Supported agents open directly in the **ACP (Agent Client Protocol)** visual interface by default (**51 of 64** built-in agents via native ACP or official adapters, plus custom agent definitions and optional ACP Registry integration), with one-click **Continue in Terminal** handoff at any point.
  - Includes a unified work timeline and docked activity tray, **Prompt TOC** overlay for jumping across user turns, streaming text entrance animations, interactive permission approval cards (scoped per agent) and form prompts, collapsible tool calls with inline code diffs and zoomable image results, **Prompt Enhancer** with one-click undo, quote cards & side quests, queued prompts with **Immediate Send**, bundled model/provider icons, third-party API model discovery, `octopus://provider/import` (OPIP v1) deep-link import, and **desktop voice input** (OS native, OpenAI Whisper, Deepgram, Azure Speech).
- **Custom Agents, Skills & Multi-Account Isolation**:
  - Configure project-level and user-level custom Agent / Skill directories (compatible with `.claude/agents`, `.github/agents`, `~/.copilot/agents`, etc.).
  - Manage multiple subscription accounts per agent via isolated config directories (concurrent across projects/tabs) or keychain snapshots, bind default accounts per project, and check/upgrade agent CLIs from settings.
- **Session Lifecycle, Telemetry & Idle Reclamation**:
  - Browse, resume by ID, fork from any turn, regenerate replies, copy across accounts, hand off histories between agents, or export full conversations (Markdown / JSON / HTML with automatic secret and home-directory redaction).
  - Tracks background workflows and async subagents across turn pauses via agent hooks and the bundled tiny `octopus-signal` local IPC forwarder, automatically reaps idle ACP child processes on configurable schedules, and injects system proxy settings (`HTTP_PROXY` / `HTTPS_PROXY`) without overriding explicit user variables.

<details>
<summary><strong>View all 64 built-in coding agents (32 Native ACP · 19 ACP Adapter · 13 Terminal CLI)</strong></summary>

#### Native ACP + Terminal (32)

| | | | |
| --- | --- | --- | --- |
| Antigravity CLI (`agy`) | Augment Code (Auggie) | Autohand Code | Cline |
| CodeBuddy Code | Cursor Agent | DeepSeek Harness (`dsh`) | Devin CLI |
| Doubao CLI | Factory Droid | Gemini CLI | GitHub Copilot CLI |
| Goose | Grok CLI | Hermes Agent | IBM Bob |
| Junie | Kilo Code | Kimi Code CLI | Kiro |
| MiMo Code | MiniMax Code | Muse Code | omp |
| OpenCode | OpenHands CLI | Qoder CLI | Qoder CLI CN |
| Qwen Code | rpi | Stakpak | VT Code |

#### ACP Adapter + Terminal (19)

| | | | |
| --- | --- | --- | --- |
| Amp | Claude Code | Codex CLI | Cortex Code |
| Corust Agent | crow-cli | DeepAgents | DimCode |
| Dirac | fast-agent | GLM Agent | Harn |
| Kimchi | Minion Code | Mistral Vibe | Nova |
| Pi | Poolside | siGit Code | |

#### Terminal CLI (13)

| | | | |
| --- | --- | --- | --- |
| Agoragentic | Aider | Codebuff | Comate CLI |
| Continue CLI | Crush | ForgeCode | Jules Tools |
| Letta Code | Nanocoder | OpenClaw | Trae Agent |
| Warp Oz CLI | | | |

> You can also define custom agents or override launch commands, arguments, and environment variables in **Settings → Agents**.

</details>

### Model providers and agent takeover

Add a subscription or API provider and enable models in **Settings → Model providers**. Open **Octopus Unified Gateway** to order providers for each agent. Failover is limited to providers that support the requested model and protocol. Enforced team policies take priority. Explicit session, bot, project and account choices override the device default.

See the [agent compatibility review (Chinese)](docs/agent-gateway-compatibility.zh-CN.md) for protocols, edition requirements and limitations across 32 additional clients.

**Use a subscription on A to run Codex on B**

1. On A, select Codex and OpenAI Responses. Put the subscription first, add any backup providers, and enable gateway routing for Octopus sessions.
2. Allow encrypted tunnel access for each provider you want to share. Share the agent route with paired devices and select B. B can see available gateways in its agent settings. A handles model requests and keeps the upstream credentials. Code and tools run on B.
3. Leave B on **Automatic** with no source selected to inherit A’s gateway for new tasks dispatched by A. To use A when B starts tasks independently, select **Set as default** for B on A’s gateway page. You can also apply this to all eligible online devices. Clearing a default preserves sharing permissions.

Both devices need gateway support. If only A connects to B, keep that connection open. If B has also paired with A, B can connect independently while A is online. If a fixed gateway is unavailable, reconnect, check sharing permissions or select another source. After the gateway process restarts, you may need to restart an existing client.

For **external terminals**, select **Write native settings** separately. Regular sessions use process overrides or isolated configuration. Reapply native settings after changing the provider order. Restoring native settings leaves independently edited fields alone.

When the protocol stays the same, existing HTTP streams finish on the original provider and new requests go to the new one. Persistent sockets must reconnect. Restart the client to load new defaults if the protocol changes or the new provider does not support the current model.

Some clients have additional constraints:

- **Claude Code** reloads native settings while running. Managed sessions always use an isolated configuration directory, even with the general isolation option off, so a later takeover cannot replace session credentials.
- **Gemini CLI** managed sessions select API key authentication independently of the native login. The external CLI loads the user’s `.gemini/.env` only in trusted workspaces. Octopus never grants trust on your behalf. Takeover temporarily enables Gemini’s `advanced.ignoreLocalEnv` so a generic project `.env` cannot hide the managed configuration. Restoring the agent restores that setting, too. Explicit shell variables and project-specific `.gemini/.env` files can still take precedence.
- **Cline** runs in the terminal during takeover. Cline 3.0.77 requires a separate login for ACP and does not use its terminal provider there. Restore the native account to use ACP again.
- **OpenCode** also sends title and other auxiliary requests through the gateway, preferring an enabled fast model. **OpenClaw** temporarily suspends the original default model’s fallback list so a failed request cannot retry on a previous provider. Restoring the agent restores the list.
- **DeepSeek Harness** uses the shared `cordis.patch.yml` in its home directory, plus a separate ACP selection. **CodeBuddy** looks up providers by model ID. Takeover temporarily replaces any entry with the same ID and restores it when you disconnect.

Ordinary managed requests pass through a loopback gateway without protocol conversion or request logs. Clients receive local credentials only; keep their configuration files private. The local gateway is not exposed to containers. Run agents that use it outside the sandbox.

The gateway stays available in the tray. If you quit, managed clients need Octopus to start again. Restore native settings before downgrading or uninstalling. If the UI cannot open, stop Octopus and run the desktop executable with `--restore-providers` for offline recovery. If the agent’s API address was changed to another endpoint, revert that change before restoring credentials so the original key cannot be sent to another service.

### Multi-Agent Collaboration & Fleet Workbench
- **Cross-Project & Cross-Device Collab (`octopus-collab`)**:
  - Mention active sessions, agents, or authorized remote devices with `@` across projects and machines.
  - Headless MCP collaboration tools (`delegate_task`, `await_events`, `workspace_status`, `fetch_workspace`, `remove_workspace`, `list_peers`, `reply_thread`) support **shared**, **isolated Git worktree** (built from verified source snapshots), and **read-only (plan)** isolation modes.
  - Delegated child sessions nest beneath their parent in the sidebar (and mobile), display live cross-device progress, and fetch completed remote commits back to local `octopus/device/…` branches without auto-merging.
  - Independent judges require known, distinct model vendors (configure the actual vendor for a single-vendor route under **Settings → Providers → Advanced**). Verified artifact reads with `read_delegated_artifact` are available on macOS arm64/x64 and Linux x64; Windows and other Linux architectures return `artifact_unavailable`.
- **Fleet Workbench**:
  - Interactive zoomable canvas showing your connected computers and cloud hosts, live tasks, and running sessions in one place.
  - Dispatch tasks across machines, manage any connected device from its right-click menu, and customize device appearances (validated with `octopus assets check`).

### Bots, IM Channels & Scheduled Automation
- **Persistent Bots & Bot Groups**: Create long-lived Bots with `SOUL.md` / `MEMORY.md`, per-bot agent, provider & default model overrides, authorized project roots, multi-bot group coordination, cross-host delegation with audit logs, and an embedded **Cloud Desktop** tab for cloud bots (including browser login handoff).
  - Type `@Name` or `@everyone` to preview who will reply. Choose **Details** beside a reply to inspect the request, response, file changes and available tool calls, or browse the same member session. Each topic keeps its own draft.
  - Bots can delegate with `/handoff @Name task description` on its own line or directly ask a member to start a numbered task, such as `@Coder JOB-2 please start testing`. By default, ordinary mentions don't start work in new or existing groups. Enable **Automatically invite mentioned bots** to invite members who haven't yet participated in the request.
  - In **Coordinator-led** mode, start with one recipient. After each batch of delegated tasks succeeds, the coordinator reviews the results and can assign the next task to the same member or summarize the work. Broadcasts skip this review. **Parallel as needed** allows delegation without a review. **Independent review** limits replies to the bots you address or the default recipients.
- **9 Built-in IM Channel Bridges**: Connect Bots directly to **Feishu / Lark** (CardKit 2.0 streaming), **DingTalk** (Stream Mode AI Card), **WeCom Intelligent Bot**, **WeChat ClawBot**, **QQ Bot**, **Telegram**, **Discord**, **Slack** (Socket Mode & Block Kit approvals), or a **Local Bridge** (`ws://127.0.0.1`) for custom Node/Python/Go adapters.
- **Project Scheduled Tasks**: Schedule recurring agent jobs per project (`ProjectScheduler` / `octopus schedule`) with run history, pause/resume controls, and usage budget circuit breakers.

### Multi-Backend Sandboxes
- Isolate agent terminals and ACP runs across **6 sandbox backends**: **Docker**, **Podman**, **Apple Container** (macOS), **Remote Docker**, **OpenSandbox**, and **Octopus Cloud**.
- Supports **1:1 per-worktree container binding**, **DevContainer** configuration import, egress proxy & security guardrails, and an official multi-arch base image (`ghcr.io/aidotnet/octopus-sandbox` for `linux/amd64` and `linux/arm64`).

### High-Performance Native Terminal
- Built on `MiniPty` and `AwAUI.Arc.Terminal` (`Octopus.Terminal.AwAUI`) with synchronized rendering, live theme switching (including DEC 2031 notifications), **command blocks**, and **inline images**.
- Supports scrollback up to 100,000 lines, clickable **OSC 8 hyperlinks**, `Ctrl` / `Cmd` + click on local file paths (including `:line:col`) to open in the workspace editor, clipboard image paste (auto-saved to a temporary PNG path), Kitty extended keyboard protocol, full IME / CJK input, and platform-native shortcuts.

### Files, Code Editor, Viewers & Git Integration
- **Lazy-Loaded Explorer**: Zero background overhead when closed; loads on demand with colored VS Code-style file icons, full file-tree CRUD (move to Trash where supported), drag-and-drop into agent prompts, and fast workspace-wide filename search.
- **Code Editor & Built-In Viewers**: Syntax-highlighted editor with **LSP** navigation (`AwAUI.Arc.Editor.Controls.Lsp`), inline AI edit & diff review, built-in **`octopus.git-gutter`** live gutter bars, side-by-side **Markdown editor & live preview with native Mermaid diagrams and RaTeX math**, native **Web / HTML Preview** (`AwAUI.WebView`), image/SVG/animated viewer, and Diff viewer.
- **Multi-Repo Git & Branch Graph**: Auto-detects multiple Git repositories in one workspace; inspect changes, stage/unstage files or individual hunks, commit/amend with raw Git output, browse commit diffs on a **real-lane Git Branch Graph**, and manage Git Worktrees.

### SSH Hosts & Port Forwarding Tunnels
- **SSH Config Manager**: Add, edit, delete, and test connections directly against `~/.ssh/config` (supports **SSH**, **Mosh**, and **Telnet**, key or password auth, and Unicode host aliases).
- **Remote Workspace & Tunnels**: SSH projects include an interactive remote terminal, remote directory browser & file tree with active refresh and change-driven auto-refresh, cross-machine file copy, and visual **Local (`-L`) / Remote (`-R`)** port forwarding tunnels with live logs.

### Remote Access, Cloud Desktop & Mobile Companions
No account is required for local desktop use or LAN direct pairing. Sign in to connect across networks via the official encrypted relay or your own self-hosted server.

| Mode | Account Needed | How It Works |
| --- | --- | --- |
| **LAN Direct** | No | Pair on the same network via 6-digit code, QR code, or pairing link; all traffic is encrypted end to end. |
| **Official Relay (`octoterm.si`)** | Yes | Sign in to see online/offline hosts and cloud machines under your account and connect across networks through a zero-knowledge ciphertext relay. |
| **Self-Hosted Server** | Custom | Deploy your own Octopus Server and point clients to its URL at sign-in — identical end-to-end encryption guarantees. |

Enable **Prefer direct LAN connections** per paired desktop under **Settings → Remote hosts**: Octopus verifies the host on the same private IPv4 subnet over Wi-Fi or Ethernet and falls back smoothly to the relay route whenever needed.

- **Zero-Knowledge End-to-End Encryption**: Every device generates a local **ECDSA P-256** identity key (private keys never leave the device). Sessions negotiate ephemeral **ECDH P-256** keys with **HKDF-SHA256** and encrypt all frames with **AES-256-GCM**. Device access passwords are authorized once via end-to-end **PBKDF2-SHA256 + HMAC-SHA256** proof and never touch the relay.
- **Native Cloud Desktop (`Octopus.RemoteDesktop.AwAUI`)**: View and interact with cloud host desktops directly inside desktop and mobile apps over Octopus's **ODP (Octopus Desktop Protocol)** or RFB/VNC — accelerated with platform-native **H.264 hardware decoding** (VideoToolbox on macOS, Media Foundation on Windows, MediaCodec on Android, AVCodec on HarmonyOS, plus FFmpeg fallback).
- **Mobile Companions (`Android`, `iOS`, `HarmonyOS NEXT`)**: Built with **AwAUI** and **`AwAUI.Arc.Mobile`** featuring remote **ACP GUI conversations** (full composer, `@` mentions, attachments, approvals, fork/regenerate, subagents), remote terminals, remote file browser & editor, Git Diff viewer, Bots, Teams, Cloud Desktop, voice input, offline QR pairing, Android in-app updates, and iOS Metal GPU rendering with Dynamic Island Live Activity.

### Headless CLI, Daemon & Cloud Host
- **`octopus` CLI (`Octopus.Cli`)**: Standalone NativeAOT binary for running a headless remote host (`octopus daemon`, `octopus service install`), attaching local TTYs or executing commands on remote/cloud hosts (`octopus attach`, `octopus exec`), managing cloud machines and teams (`octopus cloud`, `octopus team`), scheduling tasks (`octopus schedule`), importing workspaces (`octopus import`), running diagnostics (`octopus doctor`), and applying signed CLI updates (`octopus update`).
  - Run `octopus team validate [workspace] --json` in CI to check `.octopus/team.json` offline. Missing files, errors and warnings return exit code 1. Validation never executes workspace commands or grants trust.
- **`octopus-host` (`Octopus.Host`)**: Headless cloud container runtime (`ghcr.io/aidotnet/octopus-cloud-host`) powering cloud workspaces, cloud bots, cloud browser handoff, and ODP/VNC Cloud Desktops.

### Plugin Ecosystem, Usage Billing & Signed Updates
- **Sandboxed JS Plugins (`Jaunt`)**: Directory-packaged plugins run inside the standalone **`Jaunt`** JavaScript engine (plugin API v2.8+) with declarative manifests, explicit permission grants, rich AwAUI UI components (panels, tabs, tables, charts, Markdown, trees, dialogs), Composer/Timeline/Sidebar/LSP hooks, opt-in resumable SQLite lifecycle events, and a bundled `octopus-plugin` authoring skill.
- **12 Built-In Plugins**:
  - **`octopus.agent-usage`**: Aggregates multi-account subscription windows (Claude Code, Codex, Antigravity CLI, Copilot, Grok, Cursor, OpenCode) and API balances, retains **92 days** of local token/cost history, triggers budget alerts, and exports printable **HTML receipts** or **CSV** breakdowns.
  - **`octopus.session-telemetry`**: Shows live tokens/sec (TPS), prompt cache hit rate, token breakdown bar, and context window occupancy in the status bar.
  - **`octopus.git-gutter`**: Live Git diff bars in the code editor gutter with inline hunk preview, revert, single-hunk staging, and keyboard navigation.
  - **9 Bot IM Channel Plugins**: Feishu, DingTalk, WeCom, WeChat ClawBot, QQ Bot, Telegram, Discord, Slack, and Local Bridge.
- **ECDSA-Signed Auto-Updates**: Update manifests (`update.json`) are verified against pinned **ECDSA P-256** public keys alongside package sizes and **SHA-256** checksums, with Stable / Preview channel switching.

---

## Download & Installation

Download installers and binaries from [GitHub Releases](https://github.com/AIDotNet/Octopus/releases) or [octoterm.si](https://octoterm.si/en). All desktop, CLI, and HarmonyOS releases are NativeAOT compiled.

| Platform | Artifacts | Requirements & Notes |
| --- | --- | --- |
| **macOS** | `Octopus-<ver>-osx-arm64.dmg`<br>`Octopus-<ver>-osx-x64.dmg` | **macOS 13+** (Apple Silicon & Intel), signed & notarized. Drag into Applications. Matching `.zip` packages power auto-updates. Optionally run `/Applications/Octopus.app/Contents/MacOS/Octopus --cleanup-hooks` before uninstalling. |
| **Windows** | `Octopus-<ver>-win-x64-setup.exe`<br>`Octopus-<ver>-win-x64.zip` | **Windows 10/11 (64-bit)**, Authenticode signed. Inno Setup installer supports custom directories, per-user/all-users install, and automatic hook cleanup on uninstall. Portable `.zip` also provided. |
| **Linux** | `Octopus-<ver>-linux-x64.run`<br>`Octopus-<ver>-linux-arm64.run`<br>`Octopus-<ver>-linux-x64.tar.gz` / `linux-arm64.tar.gz` | **Linux x64 / ARM64 (glibc 2.28+)**. `.run` supports interactive install or `--prefix DIR` (defaults to `/opt/octopus` for root, `~/.local/share/octopus` for user) and ships `uninstall.sh` with automatic hook cleanup. Portable `.tar.gz` also provided. See the [NixOS packaging instructions](packaging/nix/README.md) for x64 and ARM64. |
| **Android** | `Octopus-<ver>-android.apk` | **Android 7.0+ (API 24+)**, release-signed, included in `update.json` for in-place and in-app updates. *(Unsigned dry-run builds produce `*-android-debug.apk`.)* |
| **HarmonyOS NEXT** | `Octopus-<ver>-ohos-arm64.hap` | **HarmonyOS NEXT (arm64-v8a)**, built natively on `AwAUI.HarmonyOS` (`libAwAUIApp.so`). |
| **Octopus CLI** | `Octopus-Cli-<ver>-osx-{arm64,x64}.tar.gz`<br>`Octopus-Cli-<ver>-linux-{x64,arm64}.tar.gz`<br>`Octopus-Cli-<ver>-win-{x64,arm64}.zip` | Standalone headless CLI & daemon (`octopus`) with signed self-updates (`octopus update`). |

> **iOS**: Source code for iPhone (`iOS 15+`, NativeAOT + Metal GPU + Dynamic Island Live Activity) is in [`Octopus.Mobile.slnx`](Octopus.Mobile.slnx); App Store release is not yet published.
> **Container Images**: Official multi-arch images are published to GHCR at `ghcr.io/aidotnet/octopus-sandbox` and `ghcr.io/aidotnet/octopus-cloud-host`.

### Data, Cache & Crash Logs

Desktop and CLI data are stored uniformly under `.octopus` in your home directory (legacy OS config paths migrate automatically once on first launch):

| Platform | App Data & Crash Logs | Disposable Cache |
| --- | --- | --- |
| **macOS** | `~/.octopus/` *(logs in `~/.octopus/logs/`)* | `~/Library/Caches/Octopus/` |
| **Linux** | `~/.octopus/` *(logs in `~/.octopus/logs/`)* | `~/.cache/octopus/` *(or `$XDG_CACHE_HOME/octopus`)* |
| **Windows** | `%UserProfile%\.octopus\` *(logs in `logs\`)* | `%LocalAppData%\Octopus\Cache\` |

---

## Terminal Tips & Platform Notes

<details>
<summary><strong>Shortcuts, Scrollback, File Links &amp; Platform Details</strong></summary>

### Terminal Shortcuts & Interactions
- **Scrollback Navigation**: A scrollbar appears automatically when scrollback history exists. Use mouse wheel, `Shift+PageUp` / `Shift+PageDown`, or `Shift+Home` / `Shift+End`. When an app/agent enables mouse reporting, hold `Shift` while scrolling to inspect terminal history. Alternate-screen apps (`vim`, `less`) manage their own scrolling.
- **Hyperlinks & File Jumps**: Click OSC 8 links directly (hover previews the target URL). Hold `Ctrl` (`Cmd` on macOS) and click existing file paths (including `:line:col`) to open files in a workspace tab or reveal folders in the file manager *(local terminals only)*.
- **Editing, Copy/Paste & Images**:
  - `Shift+Enter` and `Ctrl+J` insert newlines without submitting in CLI agents.
  - Pasting a clipboard image saves a temporary PNG and pastes its path (auto-cleaned after 24h).
  - **macOS**: Native line editing (`Cmd+←/→`, `Cmd+Backspace`, `Option+←/→`) in normal mode without interfering with fullscreen or Kitty-protocol apps.
  - **Windows / Linux**: `Ctrl+C` copies when text is selected and sends `SIGINT` when unselected; right-click copies selection or pastes when unselected; `Shift+Insert` pastes everywhere, and plain `Ctrl+V` pastes on Windows.

### Windows Platform Notes
- Uses native **Windows ConPTY** (bundled modern `Microsoft.Windows.Console.ConPTY`) — no Bash or WSL required. Defaults to **PowerShell 7 → Windows PowerShell → cmd** (or select Git Bash and other installed shells in **Settings → Terminal**).
- Merges the latest user and system registry `PATH` on terminal launch so newly installed CLIs work immediately without restarting Octopus.
- Resolves npm/package-manager `.cmd` / `.bat` agent shims safely with output capture and timeout protection.
- Follows ConPTY console session lifetime for Microsoft Store PowerShell compatibility without killing detached GUI apps when a terminal closes.

### Linux & Mobile Platform Notes
- **Linux**: Built on `AwAUI.Desktop.Linux` and compiled against **glibc 2.28** (AlmaLinux 8) for wide distro compatibility across x64 and ARM64. Frameless windows include native edge-resize hit testing on compositors without server-side borders. Startup and crash diagnostics are written to `~/.octopus/logs/`.
- **Android**: Automatically probes `GL_RENDERER` at launch — real GPUs (Adreno, Mali, Immortalis, etc.) use OpenGL ES 3 hardware acceleration, while software emulators (SwiftShader / llvmpipe) automatically switch to partial-raster software rendering to stay responsive. Override manually with `AWAUI_RENDERER` if needed.
- **iOS & HarmonyOS NEXT**: iOS uses `AwAUI.Rhi.Metal` hardware rendering (with automatic software fallback); HarmonyOS NEXT compiles directly via `AwAUI.HarmonyOS` to NativeAOT `libAwAUIApp.so`.

</details>

---

## Development & Architecture

### Prerequisites
- **.NET 11 SDK** (pinned in [`global.json`](global.json)); macOS 13+, Windows 10/11, or Linux (glibc 2.28+).
- Optional: `android` / `ios` .NET workloads (or OpenHarmony Command Line Tools / DevEco Studio) for building mobile heads in [`Octopus.Mobile.slnx`](Octopus.Mobile.slnx).

### Quick Start

```bash
# Run the desktop application (AwAUI)
dotnet run --project src/Octopus.App

# Run the mobile companion desktop preview shell
dotnet run --project src/Octopus.Mobile.Desktop

# Run the headless CLI
dotnet run --project src/Octopus.Cli -- --help

# Build and verify formatting
dotnet build Octopus.slnx
dotnet format whitespace Octopus.slnx --verify-no-changes

# Run tests (use the chunked runner for Octopus.App.Tests)
dotnet test tests/Octopus.Agents.Tests
tools/run-app-tests.sh -c Release
```

> **Tip**: Run `Octopus.App.Tests` via `tools/run-app-tests.sh` rather than a bare `dotnet test` — it chunks headless AwAUI UI test classes across parallel processes for fast, isolated execution.

### Project Structure

```text
src/
├── Octopus.Core                              Domain models, settings & service endpoints
├── Octopus.Storage                           JSON & SQLite persistence, config backup
├── Octopus.Platform(.MacOS/.Linux/.Windows)  Shell discovery, env, paths, OS keychain & migration
├── Octopus.Localization.Generator            Compile-time Roslyn source generator for .xlf resources
├── Octopus.Terminal(.MiniPty/.AwAUI)         PTY abstractions, MiniPty backend & AwAUI terminal control
├── Octopus.Agents                            64 built-in agent definitions, scanner, accounts, sessions & signals
├── Octopus.Acp                               ACP JSON-RPC runtime, 23 agent dialects & adapter installer
├── Octopus.SignalForwarder                   Tiny local IPC signal forwarder (octopus-signal)
├── Octopus.FileSystem                        File tree, watcher, search & directory browser
├── Octopus.Git                               Git status, diff, hunk staging, commits, branch graph & worktrees
├── Octopus.Ssh                               SSH / Mosh / Telnet config, remote tree & port tunnels
├── Octopus.Sandbox                           Multi-backend container sandboxes, DevContainer import & egress proxy
├── Octopus.Plugins(.Jaunt)                   Plugin manifest, permission model & Jaunt JS runtime
├── Octopus.Updates                           ECDSA-signed update manifest verification & updater state machine
├── Octopus.Remote(.Host/.Client)             P-256 identity, E2E secure channel, LAN & relay transport
├── Octopus.RemoteDesktop.AwAUI               ODP & RFB/VNC remote desktop control with hardware H.264 decoding
├── Octopus.Runtime                           UI-free core shared by desktop, CLI & cloud host
├── Octopus.Cli                               Standalone NativeAOT CLI & background daemon (octopus)
├── Octopus.Host                              Headless cloud container host (octopus-host)
├── Octopus.App                               Cross-platform AwAUI desktop app & 12 built-in plugins
└── Octopus.Mobile(.Desktop/.Android/.iOS/.Ohos)
                                              Mobile companion UI & platform heads (in Octopus.Mobile.slnx)
tests/                                        Module unit tests & headless AwAUI UI tests
deploy/                                       Cloud host & sandbox Dockerfiles and container scripts
packaging/                                    macOS, Windows (Inno Setup), Linux & HarmonyOS packaging assets
tools/                                        Packaging, icon generation, signing policy & test scripts
```

### CI, Packaging & Releases

| Workflow | Trigger | Purpose |
| --- | --- | --- |
| [`.github/workflows/ci.yml`](.github/workflows/ci.yml) | Push to `main` & PRs | Format check, public-key verification, Release build, and full test suite on Linux, macOS, and Windows. |
| [`.github/workflows/mobile.yml`](.github/workflows/mobile.yml) | Mobile/shared path changes | Builds Android Release APK and iOS simulator + unsigned NativeAOT device binaries. |
| [`.github/workflows/release.yml`](.github/workflows/release.yml) | Tags `vX.Y.Z` / `vX.Y.Z-preview.N` | Fail-closed signed release for macOS (arm64/x64), Windows (x64), Linux (x64/arm64), Android APK, HarmonyOS HAP, and Octopus CLI (6 targets), plus signed `update.json` *(manual dispatch runs a dry run)*. |
| [`.github/workflows/cloud-host.yml`](.github/workflows/cloud-host.yml) | Cloud host / core changes & tags | Builds and publishes `ghcr.io/aidotnet/octopus-cloud-host` images and hot-update bundles. |
| [`.github/workflows/sandbox-image.yml`](.github/workflows/sandbox-image.yml) | `deploy/sandbox/**` changes & tags | Builds and pushes multi-arch `ghcr.io/aidotnet/octopus-sandbox` (`amd64`/`arm64`). |

```bash
# Local packaging scripts
tools/package-macos.sh osx-arm64 1.0.0 dist
tools/package-linux.sh 1.0.0 <linux-x64-publish-dir> dist linux-x64
packaging/awaui/pack-ohos.sh --release --no-install --out-dir dist
```

<details>
<summary><strong>Release Signing Secrets &amp; Maintainer Checklist</strong></summary>

- **Fail-Closed Tag Policy**: Both stable (`vX.Y.Z`) and preview (`vX.Y.Z-preview.N`) tags publish to users, so the `signing-policy` job requires every platform/update signing credential before any platform job runs. Missing credentials fail by secret name only. Manual `workflow_dispatch` dry runs and local packaging may still emit unsigned test artifacts.
- **Update Manifest Signing**: `tools/make-update-manifest.py` signs `update.json` with `UPDATE_SIGNING_KEY` (ECDSA P-256 PEM private key from `tools/make-update-key.sh`; pinned public keys live in [`src/Octopus.Updates/UpdateEndpoints.cs`](src/Octopus.Updates/UpdateEndpoints.cs)). Optional `OCTOPUS_RELEASE_TOKEN` mirrors releases to Octopus Server (`https://octoterm.si`).
- **macOS Signing & Notarization**: Configured via `APPLE_CERTIFICATE` (base64 `.p12`), `APPLE_CERTIFICATE_PASSWORD`, `APPLE_ID`, `APPLE_TEAM_ID`, and `APPLE_APP_SPECIFIC_PASSWORD`.
- **Windows Authenticode**: Configured via `WINDOWS_CERTIFICATE` (base64 `.pfx`) and `WINDOWS_CERTIFICATE_PASSWORD`; binaries and Inno installers are signed and verified with `tools/sign-windows.ps1`.
- **Android Release Signing**: Configured via `ANDROID_KEYSTORE` (from `tools/make-android-keystore.sh`), `ANDROID_KEYSTORE_PASSWORD`, and `ANDROID_KEY_ALIAS`.
- **HarmonyOS HAP Signing**: Configured via `OHOS_KEYSTORE`, `OHOS_KEYSTORE_PASSWORD`, `OHOS_CERTIFICATE`, and `OHOS_PROFILE`.
- **Local Policy Checks**: Run `python3 -I tools/check-release-signing-policy.py workflow` and `python3 -I tools/test-release-signing-policy.py -v`.
- **Full Release Procedure**: See [`.agents/skills/publish-release/SKILL.md`](.agents/skills/publish-release/SKILL.md).

</details>

---

## Community

Scan the QR code below to join the Octopus WeChat group:

<img src="images/wechat.png" alt="Octopus WeChat Group" width="260" />

---

## License

Octopus is source-available software licensed under the [MIT + No Capture License (MITNC-1.1)](LICENSE) (`LicenseRef-MITNC-1.1`).

---

## Star History

<a href="https://www.star-history.com/#AIDotNet/Octopus&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date" />
  </picture>
</a>
