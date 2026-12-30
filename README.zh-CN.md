<div align="center">

<img src="src/Octopus.App/Assets/Icon/logo.png" alt="Octopus Logo" width="116" />

# Octopus

**源码可用跨平台 ADE（智能体开发环境）与原生 AI 编码工作台**

按项目组织终端、64 款 AI 编码智能体（Claude Code、Codex CLI、Gemini CLI、OpenCode 等）、Bot 与 IM 渠道、文件、Git 工作树、多后端沙盒、SSH 隧道、云桌面与远程设备 —— 基于 .NET 11、**AwAUI** 与 NativeAOT 原生编译，全程端到端加密。

[English](README.md) · **简体中文** · [新手教程 · 用 CoWork 做第一份清单](docs/cowork-start.zh-CN.md)

[![GitHub Release](https://img.shields.io/github/v/release/AIDotNet/Octopus?include_prereleases&style=flat-square)](https://github.com/AIDotNet/Octopus/releases)
[![CI](https://img.shields.io/github/actions/workflow/status/AIDotNet/Octopus/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/AIDotNet/Octopus/actions/workflows/ci.yml)
[![GitHub Stars](https://img.shields.io/github/stars/AIDotNet/Octopus?style=flat-square)](https://github.com/AIDotNet/Octopus/stargazers)
[![License: MITNC-1.1](https://img.shields.io/badge/License-MITNC--1.1-red?style=flat-square)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![AwAUI](https://img.shields.io/badge/AwAUI-0.3-0EA5E9?style=flat-square)](https://awaui.com/)
[![AwAUI.Arc](https://img.shields.io/badge/AwAUI.Arc-0.3-38BDF8?style=flat-square)](https://awaui.com/)

[官网](https://octoterm.si/) · [什么是 ADE？](https://octoterm.si/docs/concepts/ade) · [文档中心](https://octoterm.si/docs) · [64 款智能体](https://octoterm.si/agents) · [下载安装包](https://octoterm.si/download) · [X (@octoterm)](https://x.com/octoterm) · [更新日志](CHANGELOG.md) · [反馈问题](https://github.com/AIDotNet/Octopus/issues) · [交流群](#交流群)

</div>

---

## 什么是 ADE（智能体开发环境）？

传统 IDE 为单人逐行写代码而设计，而 **Octopus** 是面向多 AI 智能体并行协作时代打造的源码可用跨平台 **ADE（Agentic Development Environment，智能体开发环境）** —— 内置 **64 款编码智能体**、**51 款 ACP 图形审批 ⇄ 真终端双模式**、**多智能体协作与 Fleet 设备工作台**、**常驻 Bot 与 9 大 IM 渠道桥接**、**Git Worktree 与 6 种沙盒隔离后端**、**无头 CLI / 守护进程**，并支持通过 Android / iOS / 鸿蒙端到端加密随时远程接管与操控云桌面。查看完整 [ADE 与 IDE 架构对比](https://octoterm.si/docs/concepts/ade) 或浏览 [64 款支持智能体目录](https://octoterm.si/agents)。

## 核心一览

| 维度 | Octopus 提供的能力 |
| --- | --- |
| **原生 AwAUI + NativeAOT** | 基于 **.NET 11**、**AwAUI**、**AwAUI.Arc** 与 **NativeAOT** 原生构建，覆盖 macOS / Windows / Linux 及 Android / iOS / HarmonyOS NEXT —— GPU 硬件加速渲染、启动快、内存占用低，零 Electron / 浏览器内核开销。 |
| **64 款智能体 · 双模式** | 自动探测 64 款主流编码智能体 CLI；其中 **51 款支持 ACP 图形界面**（新安装默认开启），可与真终端随时互切，并支持多订阅账户隔离。 |
| **协作、Fleet 与多后端沙盒** | 通过 Git Worktree、6 种容器/云沙盒后端、跨设备 `@` 委派与可视化 **Fleet 设备工作台**，让多台电脑与多个智能体并行交付。 |
| **Bot、IM 渠道与定时任务** | 创建带持久记忆与定时调度的常驻 Bot，原生接入飞书、钉钉、企业微信、微信 ClawBot、QQ Bot、Telegram、Discord、Slack 及本地桥接。 |
| **零知识远程、云桌面与 CLI** | 通过局域网直连、官方密文中转或自托管服务，在另一台电脑、手机端或无头 `octopus` CLI 中远程接管项目、终端与硬件加速**云桌面**。 |

---

## 核心特性

### 项目化工作台
- **项目与分组管理**：按项目与项目组收纳终端、编码智能体与打开的文件，切换项目时后台会话持续运行；支持 Lucide 图标、像素图标、自定义图片，以及项目与会话列表拖拽排序。
- **项目组共享工作目录**：在项目组右键开启「合并工作目录」后，启动支持附加目录的智能体时会自动携带同组其他本地项目路径。
- **灵活 Dock、分屏与独立浮窗**：支持左右 / 上下自由分屏并按项目记忆布局，标签溢出时提供「全部标签」快速检索与内联重命名；会话可随时分离为**独立浮动窗口**并一键收回，侧栏状态实时同步。
- **Git Worktree 分支工作区**：一键派生隔离的分支工作区，让多个智能体在不同分支并行修改互不冲突，并提供工作区健康检查与自动清理复核。
- **原生桌面体验**：基于 `AwAUI` 与 `AwAUI.Arc` 打造，支持**紧凑 / 宽松**密度、明暗主题、系统原生毛玻璃材质（macOS Vibrancy、Windows Acrylic / Mica）、中英双语、带实时运行计数的系统托盘 / 菜单栏常驻、重启自动恢复标签与会话、一键从 **Orca / T3 Code** 导入工作区，并在 `~/.octopus/logs/` 记录崩溃与诊断日志。

### 64 款内置 AI 编码智能体与 ACP 图形界面
- **双模式工作流（ACP GUI ⇄ 真终端）**：
  - 支持的智能体在新安装时默认以 **ACP（Agent Client Protocol）图形界面**打开（内置 **51 款**支持，涵盖原生 ACP 与官方适配器，另支持自定义智能体定义与可选 ACP Registry），并可随时一键**在终端中继续**无缝接力。
  - 提供统一工作时间线与停靠式活动托盘、**提示词目录（Prompt TOC）**快速跳转、流式文字入场动效、按智能体动态适配的权限审批卡片与表单问答、可折叠工具调用（内联代码 Diff 与可放大图片结果）、**提示词增强**（支持一键还原）、消息引用卡片与 Side Quest、提示词队列与**立即发送**、内置模型/服务商品牌图标、第三方 API 模型自动发现、`octopus://provider/import`（OPIP v1）深链导入，以及**桌面端语音输入**（系统原生、OpenAI Whisper、Deepgram、Azure Speech）。
- **自定义智能体、技能与多账户隔离**：
  - 支持配置项目级与用户级自定义 Agent / Skill 目录（兼容 `.claude/agents`、`.github/agents`、`~/.copilot/agents` 等路径）。
  - 支持为同一智能体管理多个订阅账户（独立配置目录并发运行或钥匙串快照切换），按项目绑定默认账户，并可在设置中直接检查和升级各智能体 CLI。
- **会话生命周期、实时遥测与空闲回收**：
  - 支持浏览历史会话、按 ID 恢复、从任意轮次分叉会话、重新生成回复、跨账户复制、跨智能体交接，以及导出完整对话（Markdown / JSON / HTML，自动脱敏密钥与主目录路径）。
  - 通过钩子与随附的轻量信号转发器 `octopus-signal` 跨轮次追踪活跃后台工作流与异步子智能体；支持按分钟/小时自动回收空闲 ACP 子进程，并自动向 CLI / ACP 子进程注入系统代理（不覆盖用户显式代理设置）。

<details>
<summary><strong>查看全部 64 款内置编码智能体（32 款原生 ACP · 19 款 ACP 适配器 · 13 款终端 CLI）</strong></summary>

#### 原生 ACP + 终端模式（32）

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

#### ACP 适配器 + 终端模式（19）

| | | | |
| --- | --- | --- | --- |
| Amp | Claude Code | Codex CLI | Cortex Code |
| Corust Agent | crow-cli | DeepAgents | DimCode |
| Dirac | fast-agent | GLM Agent | Harn |
| Kimchi | Minion Code | Mistral Vibe | Nova |
| Pi | Poolside | siGit Code | |

#### 仅终端 CLI 模式（13）

| | | | |
| --- | --- | --- | --- |
| Agoragentic | Aider | Codebuff | Comate CLI |
| Continue CLI | Crush | ForgeCode | Jules Tools |
| Letta Code | Nanocoder | OpenClaw | Trae Agent |
| Warp Oz CLI | | | |

> 你也可以在「设置 → 智能体」中自由新增自定义智能体，或覆写启动命令、参数与环境变量。

</details>

### 模型提供商与智能体接管

在**设置 → 模型提供商**中添加订阅或 API，启用模型。打开 **Octopus 统一网关**，按智能体配置提供商顺序。网关只在协议和请求模型都匹配的提供商之间切换。团队强制策略始终优先，显式指定的会话、Bot、项目和账号可覆盖整机默认值。

[智能体兼容性清单](docs/agent-gateway-compatibility.zh-CN.md)列出了本次复核的 32 个客户端、可用协议、版本与启动模式限制，以及暂未接入的原因。

**让 B 上的 Codex 使用 A 的订阅**

1. 在 A 上选择 Codex 和 OpenAI Responses，将订阅排在首位，按需添加备用提供商，开启「接管 Octopus 会话」。
2. 在 A 上允许相应提供商通过加密隧道使用，开启「向已配对设备共享此路由」，勾选 B。B 在智能体设置中可以查看可用网关。模型请求经 A 转发，上游凭据留在 A，代码和工具仍在 B 上执行。
3. B 保持「自动」且没有指定来源时，A 派发给 B 的新任务会使用 A 的网关。若 B 自己启动的任务也要使用 A，在 A 的「已配对设备」中给 B 点「设为默认」，也可对符合条件的在线设备批量设置。取消默认不会撤销共享。

两端都需要支持统一网关。只有 A 主动连接 B 时，请保持这条连接在线。B 也配对了 A 时，可以自行连接在线的 A。固定网关不可用或授权已撤销时，请恢复连接、检查共享范围或重选来源。提供网关的进程重启后，已有客户端可能需要重启。

**外部终端**需要单独选择「写入原生配置」。普通会话接管使用进程环境或隔离配置，不改原生设置。调整顺序后，如需同步到外部终端，请重新写入。恢复原生设置时，Octopus 只恢复仍由它管理的字段。

同协议切换时，已开始的 HTTP 流仍由原提供商完成，新请求走新提供商；长连接需要重新建立。若切换协议或新提供商不支持当前模型，请重启客户端加载新配置。

部分客户端有额外限制：

- **Claude Code** 会在运行中重新读取原生配置。为避免后续接管覆盖会话凭证，托管会话始终使用隔离配置目录，即使关闭了提供商的通用隔离选项。
- **Gemini CLI** 的托管会话使用独立的 API Key 认证配置，不依赖原生登录方式。外部 CLI 只在受信任的工作区加载用户目录的 `.gemini/.env`，Octopus 不会代你授予信任。接管期间，Octopus 会临时启用 Gemini 的 `advanced.ignoreLocalEnv`，避免项目的普通 `.env` 遮住接管配置；解除时恢复原值。终端显式设置的环境变量或项目专用的 `.gemini/.env` 仍可能优先。
- **Cline** 接管使用终端模式。Cline 3.0.77 的 ACP 接口要求单独登录，不使用终端里的自定义提供商。解除接管后，原账户仍可使用 ACP。
- **OpenCode** 的标题等辅助请求也通过网关，优先使用已启用的快速模型。**OpenClaw** 接管期间暂停原默认模型的备用提供商列表，避免主请求失败后绕过网关；解除时恢复。
- **DeepSeek Harness** 使用用户目录下的共享 `cordis.patch.yml` 设置默认路由，并单独配置 ACP。**CodeBuddy** 按模型 ID 查找提供商；已有同 ID 的条目在接管期间会被临时替换，解除时还原。

普通托管请求通过本机回环网关按原生协议转发，不转换协议、不记录请求日志。客户端只拿到本地凭证，切勿分享接管后的配置文件。本机网关不向容器开放，使用该网关的智能体请在沙盒外启动。

关闭到托盘时网关继续运行；彻底退出后，已接管的智能体需等 Octopus 重启才能请求模型。降级或卸载前请先解除接管。若桌面界面无法打开，退出 Octopus 后可运行桌面可执行文件并传入 `--restore-providers`，无需联网即可恢复。如果原生配置中的 API 地址已被改为其他地址，请先撤销地址修改再恢复，以免将旧密钥发往其他服务。

### 多智能体协作与 Fleet 设备工作台
- **跨项目 / 跨设备协作（`octopus-collab`）**：
  - 通过 `@` 提及同一工作区、其他项目或已授权远程设备上的活跃会话与智能体。
  - 内置无头协作 MCP 工具（`delegate_task`、`await_events`、`workspace_status`、`fetch_workspace`、`remove_workspace`、`list_peers`、`reply_thread`），支持**共享**、**独立 Git 工作树**（基于已验证的源快照）与**只读（计划模式）**三种隔离方式。
  - 被委派的子会话在侧栏（及手机端）按父子层级嵌套展示，跨设备任务完成后默认将提交取回本机 `octopus/device/…` 分支（不自动合并）。
  - 独立裁判要求双方使用已知且不同的模型供应商（单一供应商路由可在「设置 → 服务商 → 高级」填写实际供应商）。`read_delegated_artifact` 的产物验证读取目前在 macOS arm64/x64 与 Linux x64 上可用，Windows 与其他 Linux 架构返回 `artifact_unavailable`。
- **Fleet 设备工作台**：
  - 可缩放的可视化画布，一屏总览所有已连接电脑与云主机、进行中的任务与活跃会话。
  - 支持跨设备派发任务、右键直接管理任意设备，以及自定义设备外观素材（可通过 `octopus assets check` 校验与预览）。

### Bot、IM 渠道与定时自动化
- **常驻 Bot 与 Bot 群组**：创建自带 `SOUL.md` / `MEMORY.md` 的常驻 Bot，按 Bot 独立配置智能体、接口平台与默认模型、授权工作目录、多 Bot 群组协作、带审计日志的跨主机委派；云主机 Bot 右侧栏还内嵌**云桌面**标签页，支持浏览器登录接管。
  - 在群里输入 `@成员` 或 `@everyone`，输入框上方会提示回复对象。点击回复旁的「详情」可查看本轮请求、回复、文件变更和可用的工具记录，并在同一成员会话内翻阅历史。各话题独立保留草稿。
  - Bot 可单独一行输出 `/handoff @成员 任务内容`，也可直接点名并明确要求执行带编号的任务，例如 `@Coder JOB-2 请开始测试`。新旧群组默认都不会因普通提及派发任务。开启「Bot 提及时自动接力」后，普通提及可邀请尚未参与本次请求的成员。
  - 使用「协调者复核」时，先将消息发给一位成员。每轮子任务全部成功后，协调者会复核结果，可以把下一项任务派给同一成员，也可以汇总结束。全员消息不触发复核。「按需并行」允许派发但不追加复核。「独立评审」只允许你指定的成员或默认回复者作答。
- **9 大内置 IM 渠道桥接**：原生对接**飞书 / Lark**（CardKit 2.0 流式卡片）、**钉钉**（Stream 模式 AI 卡片）、**企业微信智能机器人**、**微信 ClawBot**、**QQ 机器人**、**Telegram**、**Discord**、**Slack**（Socket Mode 与 Block Kit 审批），以及支持自定义 Node/Python/Go 适配器的**本地桥接（`ws://127.0.0.1`）**。
- **项目级定时任务**：通过 `ProjectScheduler` 或 `octopus schedule` 为项目配置周期性智能体任务，支持执行历史记录、暂停/恢复以及用量预算熔断保护。

### 多后端沙盒隔离
- 支持 **6 种沙盒后端**：**Docker**、**Podman**、**Apple Container**（macOS）、**Remote Docker**、**OpenSandbox** 与 **Octopus Cloud**。
- 支持**单工作树 1:1 容器绑定**、**DevContainer** 配置导入、出口代理（Egress Proxy）与安全护栏，并提供官方多架构基础镜像 `ghcr.io/aidotnet/octopus-sandbox`（`linux/amd64`、`linux/arm64`）。

### 高性能原生终端
- 基于 `MiniPty` 与 `AwAUI.Arc.Terminal`（`Octopus.Terminal.AwAUI`）构建，支持同步渲染、跟随主题实时切换配色（含 DEC 2031 通知）、**命令块（Command Blocks）**与**内联图片**显示。
- 支持最高 100,000 行历史回滚、可点击的 **OSC 8 超链接**、按住 `Ctrl` / `Cmd` 点击本地文件路径（含 `:行:列`）直达工作区编辑器、剪贴板图片自动转存临时 PNG 并输入路径、Kitty 扩展键盘协议、完整中文输入法及平台原生快捷键。

### 文件、代码编辑器、查看器与 Git 集成
- **按需加载的右侧工作区**：面板关闭时零开销；展开后提供彩色 VS Code 风格文件图标、完整文件树增删改（支持回收站）、拖拽文件/文件夹直接加入对话上下文，以及全工作区文件名快速搜索。
- **代码编辑器与内置查看器**：支持语法高亮与 **LSP** 代码导航（`AwAUI.Arc.Editor.Controls.Lsp`）、内联 AI 编辑与 Diff 审阅、内置 **`octopus.git-gutter`** 实时变更槽列、左右分栏 **Markdown 编辑器与实时预览（原生支持 Mermaid 图表与 RaTeX 数学公式）**、原生 **Web / HTML 预览**（`AwAUI.WebView`）、图片（含 SVG 与动图）及 Diff 查看器。
- **多仓库 Git 与分支图**：自动发现并同屏展示工作区内的多个 Git 仓库；支持改动列表、文件/单 Hunk 暂存、提交与 Amend 预填、真实泳道 **Git 分支图（Branch Graph）**与 Worktree 管理。

### SSH 主机与可视化端口隧道
- **SSH 配置管理**：直接读写 `~/.ssh/config` 主机并测试连通性，支持 **SSH / Mosh / Telnet**、密钥与密码认证，并自动兼容中文等非 ASCII 主机别名。
- **远程项目与端口转发**：SSH 项目内置交互式远程终端、支持主动刷新与变更自动刷新的远端文件树、跨机器文件复制，以及可视化**本地（`-L`）/ 远程（`-R`）端口转发隧道**与实时日志。

### 远程访问、云桌面与全平台手机端
本地桌面端与局域网直连无需注册账号；跨网络远程接管时，可登录官方密文中转或部署自托管服务。

| 连接方式 | 需要账号 | 说明 |
| --- | --- | --- |
| **局域网直连** | 否 | 同一网络内通过 6 位验证码、二维码或配对链接直接配对，全程端到端加密。 |
| **官方密文中转（`octoterm.si`）** | 是 | 登录同一账号即可查看账号下全部在线/离线主机与云主机，跨网络经零知识中转仅转发密文。 |
| **自托管服务** | 自定义 | 自行部署 Octopus Server 并在登录处填写服务器地址，体验与加密强度完全一致。 |

在**设置 → 远程主机**中可为每台已配对电脑开启**优先局域网直连**：当两端处于同一私有 IPv4 子网（Wi-Fi 或有线）时，Octopus 会校验主机身份并优先直连，不可达时平滑回退到中转线路。

- **零知识端到端加密**：每台设备本地生成 **ECDSA P-256** 身份密钥（私钥永不离开设备）；每次连接通过临时 **ECDH P-256 + HKDF-SHA256** 协商会话密钥，全部消息以 **AES-256-GCM** 加密传输。8 位设备访问密码通过端到端 **PBKDF2-SHA256 + HMAC-SHA256** 完成零知识授权，绝不经由或存储在中转服务器。
- **原生云桌面（`Octopus.RemoteDesktop.AwAUI`）**：在桌面端与手机端原生连接并操控云主机桌面，采用自研 **ODP（Octopus Desktop Protocol）**与 RFB/VNC 协议，并全面接入各平台 **H.264 硬件解码**（macOS VideoToolbox、Windows Media Foundation、Android MediaCodec、HarmonyOS AVCodec 及 FFmpeg 回退）。
- **手机配套端（Android / iOS / 鸿蒙 HarmonyOS NEXT）**：基于 **AwAUI** 与 **`AwAUI.Arc.Mobile`** 打造，支持远程 **ACP 图形对话**（完整输入栏、`@` 提及、附件、审批、分叉与重试、子智能体）、远程终端、远程文件浏览与编辑、Git Diff、Bot、团队管理、云桌面、语音输入、离线扫码配对、Android 应用内自动更新，以及 iOS Metal GPU 硬件渲染与灵动岛实时活动（Live Activity）。

### 无头 CLI、守护进程与云主机
- **`octopus` CLI（`Octopus.Cli`）**：独立 NativeAOT 命令行工具，支持运行无头远程宿主与后台服务（`octopus daemon`、`octopus service install`）、接入远程终端或执行命令（`octopus attach`、`octopus exec`）、管理云主机与团队（`octopus cloud`、`octopus team`）、管理定时任务（`octopus schedule`）、导入工作区（`octopus import`）、环境诊断（`octopus doctor`）及签名自更新（`octopus update`）。
  - 在 CI 中运行 `octopus team validate [workspace] --json` 可离线检查 `.octopus/team.json`。文件缺失、错误或警告均返回退出码 1。校验不会执行工作区命令或授予信任。
- **`octopus-host`（`Octopus.Host`）**：无头云容器运行时（`ghcr.io/aidotnet/octopus-cloud-host`），驱动云端工作区、云端 Bot、浏览器接管与 ODP/VNC 云桌面。

### 插件生态、用量账单与签名更新
- **沙盒化 JS 插件引擎（`Jaunt`）**：目录包插件运行在独立的 **`Jaunt`** JavaScript 运行时中（插件引擎 v2.8+），提供声明式清单、细粒度权限授权、丰富的 AwAUI UI 组件（面板、Tabs、表格、图表、Markdown、树形列表、弹窗）、输入框/时间线/侧边栏/LSP 扩展点、按项目可选开启的 SQLite 生命周期事件日志，并随附 `octopus-plugin` 开发技能包。
- **12 款内置插件**：
  - **`octopus.agent-usage`**：汇总多账户订阅配额窗口（Claude Code、Codex、Antigravity CLI、Copilot、Grok、Cursor、OpenCode）与 API 余额，保留 **92 天**本地 token 与费用历史，支持预算告警及导出可打印 **HTML 小票账单**与 **CSV** 明细。
  - **`octopus.session-telemetry`**：在状态栏实时展示吞吐速度（TPS）、提示词缓存命中率、Token 组成条与上下文窗口占用百分比。
  - **`octopus.git-gutter`**：在代码编辑器槽列实时显示 Git 增删改标记，支持内联 Hunk 预览、撤销、单块暂存与快捷键跳转。
  - **9 款 Bot IM 渠道插件**：飞书、钉钉、企业微信、微信 ClawBot、QQ 机器人、Telegram、Discord、Slack 与本地桥接。
- **ECDSA 签名自动更新**：更新清单（`update.json`）使用内置受信任 **ECDSA P-256** 公钥验签，并校验文件大小与 **SHA-256**，支持正式版 / 预览版通道切换。

---

## 下载与安装

前往 [GitHub Releases](https://github.com/AIDotNet/Octopus/releases) 或 [官网](https://octoterm.si/) 下载对应平台安装包与命令行工具（桌面端、CLI 与鸿蒙端均采用 NativeAOT 编译）：

| 平台 | 发行产物 | 系统要求与说明 |
| --- | --- | --- |
| **macOS** | `Octopus-<版本>-osx-arm64.dmg`<br>`Octopus-<版本>-osx-x64.dmg` | **macOS 13+**（Apple 芯片 / Intel），已完成签名与公证。拖入应用程序目录即可；匹配 `.zip` 供自动更新。卸载前可选运行 `/Applications/Octopus.app/Contents/MacOS/Octopus --cleanup-hooks` 清理外部智能体钩子。 |
| **Windows** | `Octopus-<版本>-win-x64-setup.exe`<br>`Octopus-<版本>-win-x64.zip` | **Windows 10/11（64 位）**，已完成 Authenticode 代码签名。Inno Setup 安装向导支持自定义目录与多用户安装，卸载时自动清理外部智能体钩子；另提供便携 `.zip`。 |
| **Linux** | `Octopus-<版本>-linux-x64.run`<br>`Octopus-<版本>-linux-arm64.run`<br>`Octopus-<版本>-linux-x64.tar.gz` / `linux-arm64.tar.gz` | **Linux x64 / ARM64（glibc 2.28+）**。`.run` 支持交互指定目录或 `--prefix DIR`（默认 root 装 `/opt/octopus`、普通用户装 `~/.local/share/octopus`），自带 `uninstall.sh` 并在卸载时清理钩子；另提供便携 `.tar.gz`。 x64 和 ARM64 用户可参考 [NixOS 打包说明](packaging/nix/README.md)。 |
| **Android** | `Octopus-<版本>-android.apk` | **Android 7.0+（API 24+）**，发布密钥签名并纳入 `update.json`，支持覆盖升级与应用内自动更新。*（未配置签名的 dry-run 构建产物为 `*-android-debug.apk`。）* |
| **HarmonyOS NEXT** | `Octopus-<版本>-ohos-arm64.hap` | **HarmonyOS NEXT（arm64-v8a）**，基于 `AwAUI.HarmonyOS` 原生编译为 `libAwAUIApp.so`。 |
| **Octopus CLI** | `Octopus-Cli-<版本>-osx-{arm64,x64}.tar.gz`<br>`Octopus-Cli-<版本>-linux-{x64,arm64}.tar.gz`<br>`Octopus-Cli-<版本>-win-{x64,arm64}.zip` | 独立无头 CLI 与守护进程（`octopus`），支持签名自更新（`octopus update`）。 |

> **iOS**：iPhone 客户端源码（iOS 15+，NativeAOT + Metal GPU + 灵动岛实时活动）已包含在 [`Octopus.Mobile.slnx`](Octopus.Mobile.slnx) 中，暂未上架 App Store。
> **容器镜像**：官方多架构镜像发布于 GHCR：`ghcr.io/aidotnet/octopus-sandbox` 与 `ghcr.io/aidotnet/octopus-cloud-host`。

### 数据、缓存与日志目录

桌面端与 CLI 数据统一存放在用户主目录下的 `.octopus`（旧版本路径会在首次启动时自动一次性迁移）：

| 平台 | 应用数据与崩溃日志 | 可清理缓存 |
| --- | --- | --- |
| **macOS** | `~/.octopus/` *（日志位于 `~/.octopus/logs/`）* | `~/Library/Caches/Octopus/` |
| **Linux** | `~/.octopus/` *（日志位于 `~/.octopus/logs/`）* | `~/.cache/octopus/` *（或 `$XDG_CACHE_HOME/octopus`）* |
| **Windows** | `%UserProfile%\.octopus\` *（日志位于 `logs\`）* | `%LocalAppData%\Octopus\Cache\` |

---

## 终端使用提示与平台说明

<details>
<summary><strong>快捷键、历史滚动、路径跳转与各平台说明</strong></summary>

### 常用交互与快捷键
- **历史滚动**：存在历史输出时，终端右侧自动显示滚动条；支持滚轮、`Shift+PageUp` / `Shift+PageDown` 翻页及 `Shift+Home` / `Shift+End` 跳至顶部 / 底部。当程序开启鼠标上报时，按住 `Shift` 滚轮可翻看终端历史。全屏备用屏（`vim`、`less` 等）由程序自行管理滚动。
- **链接与文件路径跳转**：终端中的 OSC 8 超链接可直接点击打开（悬停预览真实地址）；按住 `Ctrl`（macOS 为 `Cmd`）点击本地真实文件路径（含 `:行:列`）可在工作区新标签页打开，文件夹则在系统文件管理器中显示*（限本地终端）*。
- **编辑、复制粘贴与图片**：
  - `Shift+Enter` 与 `Ctrl+J` 可在智能体命令行中插入换行而不直接提交。
  - 剪贴板仅有图片时粘贴会自动存为临时 PNG 并输入路径（临时文件超过 24 小时自动清理）。
  - **macOS**：支持 `Cmd+←/→`、`Cmd+Backspace`、`Option+←/→` 等原生行编辑习惯，不影响全屏程序与 Kitty 协议程序。
  - **Windows / Linux**：选中文字后按 `Ctrl+C` 复制（无选区时发送 `SIGINT`）；右键有选区时复制、无选区时粘贴；全平台支持 `Shift+Insert` 粘贴，Windows 另支持直接 `Ctrl+V` 粘贴。

### Windows 平台说明
- 使用原生 **Windows ConPTY**（内置新版 `Microsoft.Windows.Console.ConPTY`），无需安装 Bash 或 WSL；默认按 **PowerShell 7 → Windows PowerShell → cmd** 顺序选择 Shell，也可在「设置 → 终端」切换 Git Bash 等其他已安装 Shell。
- 终端启动时自动合并注册表中最新的用户 / 系统 `PATH`，新安装的命令行工具无需重启 Octopus 即可生效。
- 自动兼容 npm 等包管理器安装的 `.cmd` / `.bat` 智能体包装脚本（具备输出捕获与超时保护）。
- 沿用 ConPTY 控制台会话生命周期以兼容商店版 PowerShell，关闭终端时不会强行终止已独立拉起的 GUI 程序。

### Linux 与移动端平台说明
- **Linux**：基于 `AwAUI.Desktop.Linux` 构建并在 AlmaLinux 8 环境下针对 **glibc 2.28** 编译，广泛兼容主流 x64 / ARM64 发行版；无边框窗口内置边缘拖拽缩放命中处理。启动与异常诊断日志位于 `~/.octopus/logs/`。
- **Android**：启动时自动探测 `GL_RENDERER` —— 真机 GPU（Adreno / Mali / Immortalis 等）默认启用 OpenGL ES 3 硬件加速；在 SwiftShader / llvmpipe 等软件模拟器环境下自动切换至局部光栅软件渲染路径以保持流畅（必要时可通过环境变量 `AWAUI_RENDERER` 手动覆盖）。
- **iOS 与 HarmonyOS NEXT**：iOS 使用 `AwAUI.Rhi.Metal` GPU 硬件渲染（失败自动回退软件渲染）；HarmonyOS NEXT 通过官方 `AwAUI.HarmonyOS` 直接编译为 NativeAOT 共享库 `libAwAUIApp.so`。

</details>

---

## 开发与架构

### 环境要求
- **.NET 11 SDK**（版本锁定在 [`global.json`](global.json)）；支持 macOS 13+、Windows 10/11 或 Linux（glibc 2.28+）。
- 可选：构建移动端原生包需安装 `android` / `ios` .NET 工作负载，或配置 OpenHarmony 命令行工具 / DevEco Studio（见 [`Octopus.Mobile.slnx`](Octopus.Mobile.slnx)）。

### 快速运行与测试

```bash
# 运行桌面端（AwAUI）
dotnet run --project src/Octopus.App

# 运行手机端桌面预览壳
dotnet run --project src/Octopus.Mobile.Desktop

# 运行无头 CLI
dotnet run --project src/Octopus.Cli -- --help

# 构建并校验代码格式
dotnet build Octopus.slnx
dotnet format whitespace Octopus.slnx --verify-no-changes

# 运行测试（Octopus.App.Tests 请使用分片测试脚本）
dotnet test tests/Octopus.Agents.Tests
tools/run-app-tests.sh -c Release
```

> **提示**：运行 `Octopus.App.Tests` 时请使用 `tools/run-app-tests.sh` 而非直接 `dotnet test` —— 该脚本会将无头 AwAUI UI 测试类分片到多个进程中隔离运行，速度更快且避免窗口跨用例残留。

### 项目结构

```text
src/
├── Octopus.Core                              领域模型、设置与服务端点定义
├── Octopus.Storage                           JSON / SQLite 持久化与配置备份
├── Octopus.Platform(.MacOS/.Linux/.Windows)  Shell 发现、环境、路径、系统钥匙串与数据迁移
├── Octopus.Localization.Generator            编译期 .xlf 本地化 Roslyn 源码生成器
├── Octopus.Terminal(.MiniPty/.AwAUI)         PTY 抽象、MiniPty 后端与 AwAUI 终端控件
├── Octopus.Agents                            64 款智能体定义、扫描、多账户、会话与状态信号
├── Octopus.Acp                               ACP JSON-RPC 引擎、23 种方言适配与适配器托管
├── Octopus.SignalForwarder                   轻量本地 IPC 信号转发器（octopus-signal）
├── Octopus.FileSystem                        文件树、监听、搜索与目录浏览
├── Octopus.Git                               Git 状态、Diff、单块暂存、提交、分支图与 Worktree 管理
├── Octopus.Ssh                               SSH / Mosh / Telnet 配置、远端文件树与端口隧道
├── Octopus.Sandbox                           多后端容器沙盒、DevContainer 导入与出口代理
├── Octopus.Plugins(.Jaunt)                   插件清单、权限策略与 Jaunt JS 运行时
├── Octopus.Updates                           ECDSA 签名更新清单校验与自动更新状态机
├── Octopus.Remote(.Host/.Client)             P-256 设备身份、端到端安全通道、局域网与中转传输
├── Octopus.RemoteDesktop.AwAUI               ODP 与 RFB/VNC 远程桌面控件与跨平台 H.264 硬件解码
├── Octopus.Runtime                           桌面端、CLI 与云主机共享的无 UI 核心层
├── Octopus.Cli                               独立 NativeAOT 命令行工具与守护进程（octopus）
├── Octopus.Host                              无头云容器宿主（octopus-host）
├── Octopus.App                               跨平台 AwAUI 桌面端主程序与 12 款内置插件
└── Octopus.Mobile(.Desktop/.Android/.iOS/.Ohos)
                                              手机端界面与各平台壳（位于 Octopus.Mobile.slnx）
tests/                                        各模块单元测试与无头 AwAUI UI 测试
deploy/                                       云主机与沙盒 Dockerfile 及容器启动脚本
packaging/                                    macOS、Windows（Inno Setup）、Linux 与鸿蒙打包资源
tools/                                        打包、图标生成、签名策略校验与测试辅助脚本
```

### CI、打包与发布

| 工作流 | 触发条件 | 用途 |
| --- | --- | --- |
| [`.github/workflows/ci.yml`](.github/workflows/ci.yml) | 推送 `main` 与 PR | 格式校验、公钥核验、Release 构建以及 Linux / macOS / Windows 全量测试。 |
| [`.github/workflows/mobile.yml`](.github/workflows/mobile.yml) | 移动端及共享模块变更 | 构建 Android Release APK 与 iOS 模拟器 / 未签名 NativeAOT 真机包。 |
| [`.github/workflows/release.yml`](.github/workflows/release.yml) | 标签 `vX.Y.Z` / `vX.Y.Z-preview.N` | 严格 fail-closed 签名发布：macOS (arm64/x64)、Windows (x64)、Linux (x64/arm64)、Android APK、HarmonyOS HAP 与 6 平台 Octopus CLI，并签名发布 `update.json`*（手动触发为 dry run）*。 |
| [`.github/workflows/cloud-host.yml`](.github/workflows/cloud-host.yml) | 云主机 / 核心变更与标签 | 构建并推送 `ghcr.io/aidotnet/octopus-cloud-host` 镜像与热更新包。 |
| [`.github/workflows/sandbox-image.yml`](.github/workflows/sandbox-image.yml) | `deploy/sandbox/**` 变更与标签 | 构建并推送多架构 `ghcr.io/aidotnet/octopus-sandbox`（`amd64`/`arm64`）。 |

```bash
# 本地打包脚本
tools/package-macos.sh osx-arm64 1.0.0 dist
tools/package-linux.sh 1.0.0 <linux-x64 发布目录> dist linux-x64
packaging/awaui/pack-ohos.sh --release --no-install --out-dir dist
```

<details>
<summary><strong>发布签名密钥配置与发版核对流程</strong></summary>

- **Fail-Closed 标签发布策略**：正式版（`vX.Y.Z`）与预览版（`vX.Y.Z-preview.N`）标签均会推送给全部用户，因此 `signing-policy` 任务会在任何平台构建前校验全部签名凭据是否齐备（缺失时仅打印 Secret 名称，绝不输出值）。手动 `workflow_dispatch` 演练与本地打包仍可产出未签名测试包。
- **自动更新清单签名**：`tools/make-update-manifest.py` 使用 `UPDATE_SIGNING_KEY`（由 `tools/make-update-key.sh` 生成的 ECDSA P-256 PEM 私钥，受信任公钥固定于 [`src/Octopus.Updates/UpdateEndpoints.cs`](src/Octopus.Updates/UpdateEndpoints.cs)）签名 `update.json`；配置可选 Secret `OCTOPUS_RELEASE_TOKEN` 后还会同步发布至 Octopus Server（默认 `https://octoterm.si`）。
- **macOS 签名与公证**：通过 `APPLE_CERTIFICATE`（`.p12` base64）、`APPLE_CERTIFICATE_PASSWORD`、`APPLE_ID`、`APPLE_TEAM_ID`、`APPLE_APP_SPECIFIC_PASSWORD` 启用。
- **Windows Authenticode 签名**：通过 `WINDOWS_CERTIFICATE`（`.pfx` base64）与 `WINDOWS_CERTIFICATE_PASSWORD` 启用，由 `tools/sign-windows.ps1` 对可执行文件与 Inno 安装包执行签名及校验。
- **Android 正式签名**：通过 `ANDROID_KEYSTORE`（由 `tools/make-android-keystore.sh` 生成）、`ANDROID_KEYSTORE_PASSWORD` 与 `ANDROID_KEY_ALIAS` 启用。
- **HarmonyOS HAP 签名**：通过 `OHOS_KEYSTORE`、`OHOS_KEYSTORE_PASSWORD`、`OHOS_CERTIFICATE` 与 `OHOS_PROFILE` 启用。
- **本地策略校验**：可运行 `python3 -I tools/check-release-signing-policy.py workflow` 与 `python3 -I tools/test-release-signing-policy.py -v`。
- **完整发版流程**：见 [`.agents/skills/publish-release/SKILL.md`](.agents/skills/publish-release/SKILL.md)。

</details>

---

## 交流群

欢迎扫码加入 Octopus 微信交流群：

<img src="images/wechat.png" alt="Octopus 微信交流群" width="260" />

---

## 许可协议

Octopus 基于 [MIT + No Capture License (MITNC-1.1)](LICENSE)（`LicenseRef-MITNC-1.1`，源码可用协议）发布。

---

## Star 进展

<a href="https://www.star-history.com/#AIDotNet/Octopus&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=AIDotNet/Octopus&type=Date" />
  </picture>
</a>
