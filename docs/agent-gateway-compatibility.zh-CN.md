# 统一网关的智能体兼容性

本次复核此前没有接管能力的 32 个内置条目。新增 16 个会话适配，其中 Muse Code 和 Stakpak 的接管限于终端，Letta Code 本身仅提供终端入口，Devin 需要 Air-Gapped 版。64 个内置条目中，45 个声明了会话适配，另有 3 个仅支持原生配置接管，剩余 16 个暂未接入。会话适配数包括有版本和模式限制的客户端。

## 如何选择

在「设置 → 模型提供商 → Octopus 统一网关」选择智能体、协议和有序提供商，开启会话接管。使用远端设备时还需在网关所在设备授权共享。目标设备可以设置整机默认来源，也可保持自动，在没有自己的配置时继承派发设备的路由。详见[双机配置步骤](../README.zh-CN.md#模型提供商与智能体接管)。

- Chat 指 OpenAI Chat Completions，Responses 指 OpenAI Responses，两者使用不同的请求格式。若 A 只提供 Codex 订阅，优先查看下表中包含 Responses 的 9 个条目。模型本身、工具调用和客户端版本也要兼容。
- 新适配只作用于 Octopus 启动的会话。不会把 A 上的订阅或上游密钥复制到 B，也不会给外部终端改写原生配置。独立目录可能不显示原生客户端的历史、插件和已有登录。
- 参考了 Astra-Gate 的 MiMo、Muse、Droid、Qoder 和 Qoder CN 适配器。按 Octopus 的实际可执行文件和启动方式复核。仅发现登录密钥、模型选择器或同名客户端时，不能据此判断网关可用。

## 新增会话适配

| 智能体及核对依据 | 可选协议 | 启动方式和限制 |
| --- | --- | --- |
| [MiMo Code](https://github.com/XiaomiMiMo/MiMo-Code/blob/main/packages/cli/src/config/config.ts) | Chat、Responses、Anthropic、Gemini | 通过 `MIMOCODE_CONFIG_CONTENT` 注入单独的 Octopus 提供商，主模型和轻量模型均走网关。 |
| [Droid](https://docs.factory.com/droid-exec/overview) | Chat、Responses、Anthropic | 为每份配置生成独立的 `--settings` 文件，使用环境变量引用凭证，按 `custom:` 模型 ID 选择。ACP 需要支持 `exec --output-format acp` 的版本。 |
| [Muse Code](https://muse.meta.com) 1.5.5 | Responses | **仅终端**。ACP 拒绝 `--base-url`。启动前会向域名根路径请求 `/muse-code/models`，隧道按本地会话授权查询同一网关的模型列表。 |
| [Kilo CLI](https://github.com/Kilo-Org/kilocode/blob/main/packages/opencode/src/config/config.ts) 7.11.3 | Chat、Responses、Anthropic、Gemini | 使用 `KILO_CONFIG_CONTENT` 和 Octopus 模型前缀，限定会话启用的提供商。 |
| [Junie](https://junie.jetbrains.com/docs/custom-llm-models.html) 1468.30.0 | Chat、Responses、Anthropic | 隔离 `JUNIE_HOME`，为 `custom:octopus` 写入模型 ID、完整请求地址及环境变量引用。 |
| [Kimchi](https://github.com/getkimchi/kimchi/blob/master/src/agent-dir.ts) | Chat、Responses、Anthropic、Gemini | 隔离 `KIMCHI_CODING_AGENT_DIR`，使用 Pi 模型目录和默认模型，终端同步设置启动模型。 |
| [Letta Code](https://www.npmjs.com/package/@letta-ai/letta-code/v/0.34.130) 0.34.130 | Chat | **仅终端**。依赖实验性本地后端。隔离 `LETTA_CONFIG_DIR`，选择 `openai-compatible/` 模型，不切换云端 Letta Agent 的推理配置。 |
| [siGit Code](https://github.com/getsigit/sigit/blob/main/crates/cli/src/provider.rs#L202) 1.7.13 | Chat | 通过进程环境指定 OpenAI 兼容地址、临时凭证和 `SIGIT_MODEL`。 |
| [Stakpak](https://github.com/stakpak/agent/blob/main/cli/src/commands/acp/server.rs#L137) 0.3.88 | Chat、Anthropic、Gemini | **仅终端**。用 `--config` 指定独立配置。ACP 会按模型名推断提供商，无法可靠传递任意模型 ID。 |
| [fast-agent](https://pypi.org/project/fast-agent-mcp/0.11.9/) 0.11.9 | Chat、Responses、Anthropic | 以 `FAST_AGENT_HOME` 和独立的 `fast-agent.yaml` 固定默认模型与请求地址，防止项目配置覆盖。建议使用 fast-agent-mcp 包提供的 fast-agent-acp 命令。 |
| [Harn](https://github.com/burin-labs/harn/blob/main/crates/harn-vm/src/llm_config/loading.rs#L107) 0.10.206 | Chat、Anthropic | 使用 `HARN_PROVIDERS_CONFIG` 覆盖对应协议的提供商地址，并设置提供商与模型。 |
| [Crow](https://github.com/crow-cli/crow-cli/blob/main/src/crow_cli/cli/main.py) 0.1.56 | Chat | 用 `--config-dir` 指定独立目录，终端与 ACP 分别使用 `run --interactive` 和 `acp`，工具数据库也隔离。 |
| [Minion Code](https://pypi.org/project/minion-code/0.1.45/) 0.1.45 | Chat | 为进程指定独立的 `MINION_ROOT` 和主目录，防止 ACP 优先使用已有的 OpenRouter 凭据。 |
| [DimCode](https://www.npmjs.com/package/dimcode/v/0.5.50) 0.5.50 | Chat、Responses、Anthropic、Gemini | 正式版首次启动会把配置导入 SQLite。使用独立 `DIMCODE_HOME`，只接受本机网关临时授权或远端网关的本机别名。地址、授权、模型或协议变化时更换缓存目录。旧式隧道和上游密钥不能直接写入。 |
| [Poolside](https://github.com/poolsideai/pool#openai-compatible-api) | Chat | 使用 `pool` 的 standalone 模式，保留隧道前缀，由客户端追加 `/v1`。模型应能在该网关的模型目录中找到。 |
| [Devin CLI](https://docs.devin.ai/federal/air-gapped/models-file) | Chat、Responses | **仅 Air-Gapped 版**。执行设备使用检测到的可执行文件或配置的绝对路径，先运行 `models validate` 离线检查独立的 `DEVIN_MODELS_FILE`，成功后才以同一可执行文件启动。缺少上下文窗口信息时按 32768 处理。普通版 3000.18.13 无此命令，无法接管。 |

## 暂未接入的 16 个条目

以下结论针对 Octopus 当前目录指定的客户端。表中“未找到”表示公开接口与已核对版本中没有确认可用的会话入口。厂商推出新接口后可重新评估。

| 智能体及核对依据 | 限制和后续接入条件 |
| --- | --- |
| [Qoder](https://docs.qoder.com/cli/custom-models) | 自定义模型需要通过 `/model` 向导设置。官方不建议手写提供商配置，服务账号还可能改回官方模型。需稳定的非交互式配置接口。 |
| [Qoder CN](https://docs.qoder.cn/cli/custom-models) | 国内版也要求使用向导。独立配置目录和模型变量无法同时指定推理地址与临时授权。 |
| [Cursor CLI](https://forum.cursor.com/t/can-i-use-provider-api-keys-with-cursor-cli-agent/149158) | `CURSOR_API_KEY` 用于 Cursor 身份认证。未确认 CLI 支持逐会话替换推理端点，桌面编辑器的设置不能直接套用。 |
| [Amp](https://ampcode.com/docs/customize/model-routing) | 自定义推理由 Amp 服务器发起，无法访问执行设备的回环地址。需要客户端本地发起推理。 |
| [Auggie](https://docs.augmentcode.com/models/byok) | 自带密钥由组织管理员统一配置，未找到可按本次 CLI 会话传入的本地端点。 |
| [Kiro CLI](https://kiro.dev/docs/cli/models/) | 可在账号可用模型中选择，未确认能一起覆盖兼容地址与凭证。 |
| [Jules Tools](https://jules.google/docs/cli/reference) | CLI 在 Google 服务上创建和操作远端任务，本机不承载模型调用。 |
| [Warp Oz](https://docs.warp.dev/agents/inference/custom-inference-endpoint/) | Warp 服务器需要访问自定义推理端点，执行设备的 localhost 地址不可用。 |
| [IBM Bob](https://www.npmjs.com/package/@ibm/bob/v/2.2.0) 2.2.0 | 公开发行版未开放开发构建的提供商和模型参数，ACP 也未提供同等选择能力。 |
| [Comate](https://www.npmjs.com/package/@comate/comatecli/v/2.0.0) 2.0.0 | 官方 npm 客户端使用 Comate 服务与模型。PyPI 上同名项目并非目录指定的客户端。 |
| [Doubao CLI](https://www.npmjs.com/package/@bytedance/doubao-cli/v/2.42.1) 2.42.1 | 模型列表绑定登录账号，ACP 也要求登录。没有确认独立的模型推理地址。 |
| [Cortex Code](https://docs.snowflake.com/en/user-guide/cortex-code/cortex-code-cli) | 依赖 Snowflake 身份和授权模型，未找到独立 OpenAI 或 Anthropic 兼容端点设置。 |
| [Corust](https://github.com/rustingai/corust-agent-release/releases/tag/v0.6.0) 0.6.0 | 可以设置提供商密钥，缺少可核实的自定义模型推理地址。 |
| [Agoragentic](https://github.com/Agoragentic/agoragentic-integrations/blob/main/mcp/README.md) | 目录中的 `agoragentic-mcp` 是工具服务，本身不发起模型推理。应在调用它的智能体上配置网关。 |
| [Codebuff](https://registry.npmjs.org/codebuff/1.0.689) 1.0.689 | 原命令已停服，只提供迁移说明。后继客户端 Freebuff 需独立核对安装、检测和启动方式，不能自动替换现有命令。 |
| [Nova](https://www.npmjs.com/package/@compass-ai/nova/v/1.1.72) 1.1.72 | 模型注册会写用户配置，密钥由独立凭据库读取。未确认可在不修改用户凭据的情况下传入临时授权。 |

## 验证边界

目录测试覆盖声明的协议、网关选择、模型与配置生成。启动计划测试检查终端和 ACP 参数。跨设备测试在两个隔离实例之间使用模拟上游，检查模型目录、流式请求、授权撤销和派发继承。Muse Code 还用本地 CLI 连接模拟服务核对过请求路径。多数客户端依据官方文档、发行包或源码适配，未逐个连接真实付费账号。
