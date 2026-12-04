# Octopus 可选 Rust 无头受控端（octopus-host-rs）

这是一个**可选组件**，不是官方 `Octopus.Host` 的替代或升级版。它用 Rust 重写了 Octopus 协议 v1 的一个子集，提供一个**无 GUI 的远程受控端**：单文件约 1.7 MiB 的 Windows x64 可执行文件，静态链接 CRT、无外部运行时依赖，支持 LAN 直连与跨网 relay。

本组件**独立于 C# 解决方案**：不挂载到 `Octopus.slnx`，不修改任何上游 C# 源码、props 或构建配置。可以单独进入本目录构建，对现有用户零影响。

## 与 C# 版本的关系

- **协议**：仅实现协议 v1 的一个子集，不等价于官方 C# Host，也不承诺覆盖后续协议演进。
- **设备身份**：设备私钥以 32 字节标量十六进制保存在 `<DATA_DIR>\device.key`，是**本组件自有的格式**，与 C# 的 PKCS#8 私钥**不互操作**。丢失该文件会改变 device id / 指纹，客户端需重新配对。
- **功能**：无 ACP GUI（`agent/catalog` 返回空列表）；relay 端到端未做真实账号验证；文件操作没有 C# 宿主的目录沙箱。
- **定位**：适合资源受限、需要小体积无头受控端或 Windows 服务化部署的场景；需要完整功能时请使用官方 C# `Octopus.Host`。

## 构建

需要 Rust 1.99+，target `x86_64-pc-windows-msvc`。

```powershell
cd src/Octopus.Host.Rs
$env:RUSTFLAGS = "-C target-feature=+crt-static"   # 静态 CRT，产物不依赖 VC++ 运行库
cargo build --release
# 产物: target\release\octopus-host-rs.exe
```

## 运行

前台运行（无参数，默认行为）：

```powershell
$env:OCTOPUS_ACCESS_PASSWORD = "ABCD-EFGH"   # 8 位示例访问密码，请自行替换
$env:OCTOPUS_DATA_DIR = "C:\Temp\octopus-host-rs"
.\target\release\octopus-host-rs.exe
```

不设置 `OCTOPUS_ACCESS_PASSWORD` 时，启动会随机生成 8 位密码并打印。

注册为 Windows 服务（需管理员）与由 SCM 启动：

```powershell
octopus-host-rs.exe install      # 注册 OctopusHost 服务（AutoStart + 失败自动重启）
octopus-host-rs.exe uninstall    # 删除服务
octopus-host-rs.exe --service    # 由 SCM 调用（通常不需要手动执行）
```

服务读取 exe 同目录的 `octopus-host.cfg`（`KEY=VALUE`，`#` / `;` 为注释），示例见 [`deploy/octopus-host.cfg`](deploy/octopus-host.cfg)。服务无控制台，输出写入 `<OCTOPUS_DATA_DIR>\host.log`。

### 环境变量

| 变量 | 默认值 | 说明 |
|---|---|---|
| `OCTOPUS_ACCESS_PASSWORD` | 随机生成并打印 | 8 位访问密码，规范化时去除空格/`-` 并转大写 |
| `OCTOPUS_PORT` | `47600` | 监听端口 |
| `OCTOPUS_DATA_DIR` | `%TEMP%\octopus-host-rs` | 设备私钥与 `devices.json` 目录 |
| `OCTOPUS_DEVICE_NAME` | `%COMPUTERNAME%` | 握手时报告给客户端的主机名 |
| `OCTOPUS_SHELL` | `cmd.exe` | PTY 中启动的 shell（可带参数，按空白切分） |
| `OCTOPUS_CWD` | 当前目录 | 终端工作目录 / `project/list` 默认项目路径 |
| `OCTOPUS_ALLOW_ALL` | `0` | `1` = 放行任何持 P-256 密钥的设备（仅调试用） |
| `OCTOPUS_RELAY_URL` | 未设置 | 设置即启用 relay，例如 `https://relay.example.com` |
| `OCTOPUS_ENROLL_TOKEN` | 未设置 | 首次登记用的一次性令牌；有有效 refresh token 时不需要 |
| `OCTOPUS_LAN_ENABLED` | 见下 | `1` 开 LAN、`0` 关 LAN；未设置时：无 relay URL → 开，有 relay URL → 关 |
| `OCTOPUS_CLOUD_TRUST_ACCOUNT` | `true` | 拉取同账号设备并写入信任列表 |
| `OCTOPUS_CLOUD_PRINT_PASSWORD` | `false` | 启动时打印访问密码（调试用） |

### Relay

```powershell
$env:OCTOPUS_RELAY_URL = "https://relay.example.com"
$env:OCTOPUS_ENROLL_TOKEN = "<一次性登记令牌>"
$env:OCTOPUS_ACCESS_PASSWORD = "ABCD-EFGH"
$env:OCTOPUS_DATA_DIR = "C:\Temp\octopus-host-rs"
$env:OCTOPUS_DEVICE_NAME = "my-cloud-host"
.\target\release\octopus-host-rs.exe
```

首次启动用 `POST /v1/auth/cloud-enroll` 换取 access/refresh token 并写入 `<DATA_DIR>\remote\tokens.json`；后续启动用 refresh token 续期。常驻 `WS /v1/host` 完成 challenge-register，`connect` 事件后拨入 `WS /v1/tunnel/<id>?role=host`。LAN 与 relay 可共存。

## 协议自检

工程附带模拟客户端 `selftest`，覆盖握手、hello、RPC 与终端回显：

```powershell
$env:OCTOPUS_ACCESS_PASSWORD = "SAMPLEPW"
cargo run --release --bin octopus-host-rs
cargo run --release --bin selftest -- 47600        # 另一个终端
```

自检通过时输出 `ALL SELFTESTS PASSED`。`relaymock` 提供 relay 协议级 mock 验证；`octexec` 可在无 GUI 环境下经同一协议通道脚本化执行远程命令。

## 已知限制

- 终端快照是 ring buffer 全量输出回放，不是真正的 VT 屏幕快照；长会话重连可能不完整。
- `agent/catalog` 为空列表；没有 ACP GUI 会话。
- 文件操作没有 C# 宿主的项目目录沙箱，`fs/read` / `fs/write` 可访问本机路径。
- relay 已实现 enroll/refresh/register/tunnel/账号信任，但未做真实账号端到端验证；不含 QUIC/P2P、v2 压缩/流、bots、工作区/git。
- 运行 `install` / `uninstall` 或放宽 ACL 前，请自行评估安全边界。

进度记录见 `PROGRESS.md`。

## 致谢

协议设计与上游项目来自 [AIDotNet/Octopus](https://github.com/AIDotNet/Octopus)（MIT）。本组件是其协议 v1 子集的一个独立 Rust 实现，感谢上游维护者与社区的贡献。
