using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Mobile.Workspace;
using Octopus.Terminal;

namespace Octopus.Mobile.Demo;

/// <summary>In-memory account session for desktop mobile preview and headless tests.</summary>
public sealed class DemoAccount : IAccountSession
{
    public DemoAccount(bool signedIn = true, bool localOnly = false)
    {
        IsSignedIn = signedIn;
        IsLocalOnly = localOnly;
        DisplayName = signedIn ? "Octopus Developer" : "Guest";
        Email = signedIn ? "dev@octoterm.si" : null;
        Server = "https://octoterm.si";
    }

    public bool IsSignedIn { get; private set; }
    public bool IsLocalOnly { get; private set; }
    public string DisplayName { get; private set; }
    public string? Email { get; private set; }
    public string? Server { get; private set; }
    public string WalletBalanceText { get; set; } = "$24.80";

    public event Action? Changed;

    public Task SignInAsync(string? server = null, CancellationToken cancellationToken = default)
    {
        IsSignedIn = true;
        IsLocalOnly = false;
        DisplayName = "Octopus Developer";
        Email = "dev@octoterm.si";
        if (!string.IsNullOrWhiteSpace(server))
        {
            Server = server.Trim();
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public void UseLocalOnly()
    {
        IsSignedIn = false;
        IsLocalOnly = true;
        DisplayName = "Local Mode";
        Email = null;
        Changed?.Invoke();
    }

    public Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        IsSignedIn = false;
        IsLocalOnly = false;
        DisplayName = "Guest";
        Email = null;
        Changed?.Invoke();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Rich deterministic demo workspace mirroring <c>Octopus.Mobile.Demo.DemoWorkspace</c>:
/// paired LAN/Relay/Offline hosts, unpaired password host, projects, worktrees, terminal &amp; GUI agent sessions,
/// Markdown + Mermaid conversation history, pending approvals, Bots, Schedules, Channels, and multi-format files.
/// </summary>
public sealed class DemoWorkspace : IRemoteWorkspace
{
    public const string DemoAccessPassword = "DEMO-2345";

    private static readonly AgentOption Claude = new(
        "claude", "Claude", "C", "#D97757",
        ["Claude Opus 4.6", "Claude Sonnet 4.6"],
        ["Low", "Medium", "High", "Max"],
        SupportsAcp: true, DefaultGui: true);

    private static readonly AgentOption Codex = new(
        "codex", "Codex", "X", "#10A37F",
        ["GPT-5.4", "GPT-5.4 mini"],
        ["Low", "Medium", "High"],
        SupportsAcp: true, DefaultGui: true);

    private readonly Dictionary<string, List<ConversationEntry>> _conversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteFileEntry>> _projectFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteFileContent> _fileContents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RemoteChange>> _projectChanges = new(StringComparer.Ordinal);
    private int _nextId = 100;

    public DemoWorkspace(bool localOnly = false)
    {
        var now = DateTimeOffset.UtcNow;

        var mac = new RemoteHost("mac", "MacBook Pro", HostLink.Lan, isPaired: true)
        {
            Platform = "macOS",
            Agents = [Claude, Codex],
        };
        var octopus = AddProject(mac, "Octopus", "~/code/Octopus", "#5B5BD6");
        var server = AddProject(mac, "OctopusServer", "~/code/OctopusServer", "#1F9D74");
        var arc = AddProject(mac, "AwAUI.Arc", "~/code/AwAUI.Arc", "#D97757");

        octopus.Workspaces.Add(new RemoteBranchWorkspace("wt-main", "main", "main", "~/code/Octopus", false, 0));
        octopus.Workspaces.Add(new RemoteBranchWorkspace("wt-mobile", "mobile-awaui", "feat/mobile-awaui", "~/code/Octopus-wt/mobile", true, 4));

        var handshake = AddSession(
            octopus, "远程协议握手实现", SessionKind.Agent, "claude", "Claude Opus 4.6 · High",
            SessionActivity.Waiting, "等待确认运行 dotnet test Octopus.Remote.Tests", isGui: true,
            now.AddMinutes(-20), now.AddMinutes(-1));

        var resize = AddSession(
            octopus, "修复终端尺寸同步", SessionKind.Agent, "claude", "Claude Sonnet 4.6 · High",
            SessionActivity.Working, "正在更新 TerminalControl.cs", isGui: true,
            now.AddMinutes(-35), now.AddMinutes(-3));

        var watch = AddSession(
            octopus, "dotnet watch", SessionKind.Terminal, null, "zsh",
            SessionActivity.Idle, "Listening on http://localhost:5237", isGui: false,
            now.AddHours(-2), now.AddMinutes(-10));

        _ = AddSession(
            server, "中转隧道对接", SessionKind.Agent, "codex", "GPT-5.4 · High",
            SessionActivity.Working, "运行 dotnet build OctopusServer.slnx", isGui: true,
            now.AddMinutes(-45), now.AddMinutes(-2));

        var ghostty = AddSession(
            arc, "移动端渲染构建", SessionKind.Agent, "claude", "Claude Sonnet 4.6 · High",
            SessionActivity.Error, "构建失败：缺少目标 SDK", isGui: true,
            now.AddMinutes(-50), now.AddMinutes(-8));
        ghostty.LastOutcome = SessionOutcome.Error;

        var station = new RemoteHost("station", "工作站", HostLink.Relay, isPaired: true)
        {
            Platform = "Linux",
            Agents = [Codex],
        };
        var console = AddProject(station, "web-console", "~/srv/web-console", "#3B82D6");
        var migrate = AddSession(
            console, "升级数据库迁移", SessionKind.Agent, "codex", "GPT-5.4 · Medium",
            SessionActivity.Idle, "迁移已完成并通过全部测试", isGui: true,
            now.AddMinutes(-40), now.AddMinutes(-6));
        migrate.LastOutcome = SessionOutcome.Completed;
        migrate.OriginDevice = "MacBook Pro";
        migrate.OriginSession = "Claude · 登录重构";

        var mini = new RemoteHost("mini", "Mac mini", HostLink.Offline, isPaired: true)
        {
            Platform = "macOS",
            LastSeen = now.AddHours(-11),
        };
        var desk = new RemoteHost("desk", "Windows 台式机", HostLink.Relay, isPaired: false)
        {
            AcceptsPassword = true,
            Platform = "Windows",
        };
        var linux = new RemoteHost("linux", "Linux 服务器", HostLink.Relay, isPaired: false)
        {
            Platform = "Linux",
        };

        Hosts = localOnly ? [mac, mini] : [mac, station, mini, desk, linux];
        OtherDevices = localOnly
            ? []
            : [
                new AccountDevice("phone", "Demo iPhone", IsCurrent: true, IsOnline: true, now, "iOS"),
                new AccountDevice("pixel", "Pixel 9", IsCurrent: false, IsOnline: false, now.AddDays(-2), "Android"),
            ];

        var approval = new PendingApproval(
            "appr-1",
            mac,
            octopus,
            handshake,
            "执行单元测试命令",
            "dotnet test tests/Octopus.Remote.Tests -c Release",
            "Medium");
        PendingApprovals.Add(approval);

        SeedConversations(handshake, resize, watch, approval);
        SeedBots(mac, station, now);
        SeedFiles(octopus);
    }

    public ObservableCollection<RemoteHost> Hosts { get; }
    public ObservableCollection<AccountDevice> OtherDevices { get; }
    public ObservableCollection<PendingApproval> PendingApprovals { get; } = [];
    public bool MirrorsTerminals => false;

    public event Action? Changed;

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public void OnAppBackgrounded()
    {
    }

    public void OnAppForegrounded()
    {
    }

    public void OnNetworkChanged()
    {
    }

    public Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default)
    {
        var normalized = (password ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length < 4)
        {
            return Task.FromResult(AccessOutcome.NotAPassword);
        }
        if (!host.IsOnline)
        {
            return Task.FromResult(AccessOutcome.HostOffline);
        }
        if (string.Equals(normalized, "DEMO2345", StringComparison.Ordinal))
        {
            host.IsPaired = true;
            Changed?.Invoke();
            return Task.FromResult(AccessOutcome.Succeeded);
        }
        return Task.FromResult(AccessOutcome.WrongPassword);
    }

    public PairingAttempt BeginPairing(RemoteHost host)
    {
        var uri = $"octopus://pair?host={Uri.EscapeDataString(host.Id)}&code=482910";
        return new PairingAttempt(host.Name, "482 910", uri, Task.FromResult(true));
    }

    public PairingAttempt BeginPairingByTarget(string target)
    {
        var trimmed = string.IsNullOrWhiteSpace(target) ? "192.168.1.20:7420" : target.Trim();
        var uri = trimmed.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"octopus://pair?addr={Uri.EscapeDataString(trimmed)}";
        return new PairingAttempt(trimmed, "619 304", uri, Task.FromResult(true));
    }

    public Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default)
    {
        var id = $"sess-{++_nextId}";
        var title = string.IsNullOrWhiteSpace(request.Prompt)
            ? (request.Kind == SessionKind.Terminal ? "Terminal" : $"{request.AgentId ?? "Claude"} Session")
            : request.Prompt.Trim();
        var session = new RemoteSession(
            project,
            id,
            title,
            request.Kind,
            request.AgentId,
            request.Model ?? (request.Kind == SessionKind.Terminal ? "zsh" : "Default"),
            SessionActivity.Idle,
            isGuiConversation: request.Kind == SessionKind.Agent && request.UseGui);
        project.Sessions.Insert(0, session);
        _conversations[session.Id] = [];
        if (!string.IsNullOrWhiteSpace(request.Prompt))
        {
            _conversations[session.Id].Add(new ConversationEntry(
                $"msg-{++_nextId}",
                IsUser: true,
                request.Prompt.Trim(),
                DateTimeOffset.UtcNow));
        }
        Changed?.Invoke();
        return Task.FromResult(session);
    }

    public Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            session.Title = title.Trim();
            Changed?.Invoke();
        }
        return Task.CompletedTask;
    }

    public Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Activity = SessionActivity.Idle;
        session.LastActivityAt = DateTimeOffset.UtcNow;
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        session.Project.Sessions.Remove(session);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public ITerminalConnectionFactory OpenTerminal(RemoteSession session) =>
        new DemoTerminalConnectionFactory(session);

    public void CloseTerminal(RemoteSession session)
    {
    }

    public Task ClaimSizeAsync(RemoteSession session, int columns, int rows) => Task.CompletedTask;

    public Task ReleaseSizeAsync(RemoteSession session) => Task.CompletedTask;

    public IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session) =>
        _conversations.TryGetValue(session.Id, out var list) ? list : [];

    public Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, string text, CancellationToken cancellationToken = default)
    {
        if (!_conversations.TryGetValue(session.Id, out var list))
        {
            list = [];
            _conversations[session.Id] = list;
        }
        var userEntry = new ConversationEntry($"msg-{++_nextId}", IsUser: true, text, DateTimeOffset.UtcNow);
        list.Add(userEntry);

        var reply = new ConversationEntry(
            $"msg-{++_nextId}",
            IsUser: false,
            $"已收到指令：`{text}`\n\n正在工作区 `{session.Project.Name}` 中同步上下文并执行检查。",
            DateTimeOffset.UtcNow,
            Steps: [new ConversationStep("Inspect", session.Project.Path)]);
        list.Add(reply);
        session.LastActivityAt = DateTimeOffset.UtcNow;
        session.Summary = text;
        Changed?.Invoke();
        return Task.FromResult(reply);
    }

    public Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default)
    {
        PendingApprovals.Remove(approval);
        approval.Session.Activity = allow ? SessionActivity.Working : SessionActivity.Idle;
        approval.Session.Summary = allow ? "已批准执行命令" : "已拒绝命令";
        if (_conversations.TryGetValue(approval.Session.Id, out var list))
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Approval?.Id == approval.Id)
                {
                    list[i] = list[i] with
                    {
                        Approval = approval with
                        {
                            IsResolved = true,
                            Resolution = allow ? "Approved" : "Rejected",
                        },
                    };
                }
            }
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(RemoteProject project, string? folder = null, CancellationToken cancellationToken = default)
    {
        if (_projectFiles.TryGetValue(project.Id, out var files))
        {
            return Task.FromResult<IReadOnlyList<RemoteFileEntry>>(files);
        }

        IReadOnlyList<RemoteFileEntry> fallback =
        [
            new("README.md", "README.md", false, 2048, RemoteFileKind.Markdown),
            new("src", "src", true),
            new("Program.cs", "src/Program.cs", false, 1420, RemoteFileKind.Text),
        ];
        return Task.FromResult(fallback);
    }

    public Task<RemoteFileContent> ReadFileAsync(RemoteProject project, string path, CancellationToken cancellationToken = default)
    {
        if (_fileContents.TryGetValue(path, out var content))
        {
            return Task.FromResult(content);
        }

        var name = Path.GetFileName(path);
        var kind = DetectFileKind(path);
        return Task.FromResult(new RemoteFileContent(
            path,
            name,
            kind,
            Text: kind is RemoteFileKind.Text or RemoteFileKind.Markdown
                ? $"// {project.Name} / {path}\npublic static class Sample {{ }}\n"
                : null));
    }

    public Task SaveFileAsync(RemoteProject project, string path, string text, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(path);
        _fileContents[path] = new RemoteFileContent(path, name, DetectFileKind(path), Text: text);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteChange>> GetChangesAsync(RemoteProject project, CancellationToken cancellationToken = default)
    {
        if (_projectChanges.TryGetValue(project.Id, out var changes))
        {
            return Task.FromResult<IReadOnlyList<RemoteChange>>(changes);
        }

        return Task.FromResult<IReadOnlyList<RemoteChange>>([]);
    }

    public Task<RemoteBot> CreateBotAsync(RemoteHost host, string name, string agentId, string soul, CancellationToken cancellationToken = default)
    {
        var bot = new RemoteBot(host, $"bot-{++_nextId}", name, agentId, "Custom Assistant", "#5B5BD6")
        {
            SoulMarkdown = soul,
        };
        host.Bots.Insert(0, bot);
        Changed?.Invoke();
        return Task.FromResult(bot);
    }

    public Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default)
    {
        foreach (var host in Hosts)
        {
            foreach (var bot in host.Bots)
            {
                for (var i = 0; i < bot.Schedules.Count; i++)
                {
                    if (bot.Schedules[i].Id == schedule.Id)
                    {
                        bot.Schedules[i] = bot.Schedules[i] with { IsEnabled = enabled };
                        Changed?.Invoke();
                        return Task.CompletedTask;
                    }
                }
            }
        }
        return Task.CompletedTask;
    }

    public static RemoteFileKind DetectFileKind(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" => RemoteFileKind.Markdown,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" => RemoteFileKind.Image,
            ".mp4" or ".mov" or ".webm" or ".mkv" or ".m4v" => RemoteFileKind.Video,
            ".zip" or ".bin" or ".exe" or ".dll" => RemoteFileKind.Binary,
            _ => RemoteFileKind.Text,
        };
    }

    private RemoteProject AddProject(RemoteHost host, string name, string path, string color)
    {
        var project = new RemoteProject(host, $"proj-{++_nextId}", name, path, color);
        host.Projects.Add(project);
        return project;
    }

    private RemoteSession AddSession(
        RemoteProject project,
        string title,
        SessionKind kind,
        string? agentId,
        string? subtitle,
        SessionActivity activity,
        string? summary,
        bool isGui,
        DateTimeOffset createdAt,
        DateTimeOffset lastActivityAt)
    {
        var session = new RemoteSession(project, $"sess-{++_nextId}", title, kind, agentId, subtitle, activity, isGui)
        {
            Summary = summary,
            CreatedAt = createdAt,
            LastActivityAt = lastActivityAt,
        };
        project.Sessions.Add(session);
        return session;
    }

    private void SeedConversations(RemoteSession handshake, RemoteSession resize, RemoteSession watch, PendingApproval approval)
    {
        var now = DateTimeOffset.UtcNow;
        _conversations[handshake.Id] =
        [
            new ConversationEntry(
                "c-1",
                IsUser: true,
                "请检查 E2E 握手流程并画出状态流转图，然后运行测试向量。",
                now.AddMinutes(-12)),
            new ConversationEntry(
                "c-2",
                IsUser: false,
                """
                已完成 **ECDH P-256 + HKDF-SHA256** 握手校验，状态流转如下：

                ```mermaid
                graph LR
                  A[ClientHello] --> B[KeyVerify]
                  B --> C[AesGcmSession]
                ```

                下一步准备执行 `dotnet test tests/Octopus.Remote.Tests -c Release` 验证测试向量。
                """,
                now.AddMinutes(-10),
                Steps:
                [
                    new ConversationStep("Read", "src/Octopus.Remote/Security/Handshake.cs"),
                    new ConversationStep("Edit", "src/Octopus.Remote/Security/RecordCipher.cs"),
                ],
                Approval: approval),
        ];

        _conversations[resize.Id] =
        [
            new ConversationEntry("c-3", IsUser: true, "请确认移动端与桌面终端尺寸同步逻辑。", now.AddMinutes(-6)),
            new ConversationEntry(
                "c-4",
                IsUser: false,
                "正在核对 `TerminalControl` 的视口测量和 `ClaimSizeAsync` 时序。",
                now.AddMinutes(-4),
                Steps: [new ConversationStep("Search", "ClaimSizeAsync")]),
        ];

        _conversations[watch.Id] = [];
    }

    private void SeedBots(RemoteHost mac, RemoteHost station, DateTimeOffset now)
    {
        var opsBot = new RemoteBot(mac, "bot-ops", "Release Guardian", "claude", "自动化发布与 CI 巡检", "#D97757")
        {
            SoulMarkdown = "# Release Guardian\n\n负责每日巡检 CI 构建、监控线上错误并汇总发布说明。",
        };
        opsBot.Channels.Add(new BotChannelBinding("ch-1", "github", "GitHub Actions", "Connected", true));
        opsBot.Channels.Add(new BotChannelBinding("ch-2", "slack", "#releases", "Connected", true));
        opsBot.Schedules.Add(new BotCalendarEntry("sch-1", opsBot.Id, opsBot.Name, "每日 CI 健康摘要", "每天 09:00", now.AddHours(6), true));
        opsBot.Schedules.Add(new BotCalendarEntry("sch-2", opsBot.Id, opsBot.Name, "依赖安全审计", "每周一 10:00", now.AddDays(2), false));
        mac.Bots.Add(opsBot);

        var codeBot = new RemoteBot(station, "bot-review", "PR Reviewer", "codex", "代码审查与测试覆盖检查", "#10A37F")
        {
            SoulMarkdown = "# PR Reviewer\n\n关注边界条件、NativeAOT 兼容性与回归测试。",
        };
        codeBot.Channels.Add(new BotChannelBinding("ch-3", "discord", "#dev-reviews", "Connected", true));
        station.Bots.Add(codeBot);

        mac.BotGroups.Add(new RemoteBotGroup(mac, "grp-1", "发布协作群", ["Release Guardian", "PR Reviewer"])
        {
            LastMessagePreview = "所有 Wave 2 迁移模块均已通过自动化检查。",
        });
    }

    private void SeedFiles(RemoteProject octopus)
    {
        _projectFiles[octopus.Id] =
        [
            new("src", "src", true),
            new("tests", "tests", true),
            new("README.md", "README.md", false, 4096, RemoteFileKind.Markdown),
            new("MobileAwApplication.cs", "src/Octopus.Mobile.AwAUI/MobileAwApplication.cs", false, 3210, RemoteFileKind.Text),
            new("logo.png", "Assets/logo.png", false, 8192, RemoteFileKind.Image),
            new("demo-preview.mp4", "Assets/demo-preview.mp4", false, 1_450_000, RemoteFileKind.Video),
        ];

        _fileContents["README.md"] = new RemoteFileContent(
            "README.md",
            "README.md",
            RemoteFileKind.Markdown,
            Text: """
                # Octopus Mobile (AwAUI)

                - Four-tab Arc touch navigation (`Activity`, `Bots`, `Devices`, `Me`)
                - Real-time remote terminal via `Octopus.Terminal.AwAUI`
                - Native Markdown + Mermaid rendering

                ```mermaid
                graph TD
                  Phone[Octopus Mobile] --> Relay[E2E Encrypted Relay]
                  Relay --> Host[Desktop Host]
                ```
                """);

        _fileContents["src/Octopus.Mobile.AwAUI/MobileAwApplication.cs"] = new RemoteFileContent(
            "src/Octopus.Mobile.AwAUI/MobileAwApplication.cs",
            "MobileAwApplication.cs",
            RemoteFileKind.Text,
            Text: """
                public sealed class MobileAwApplication : Application
                {
                    public override void Initialize()
                    {
                        ArcMobileControls.Register();
                        ArcBundleControls.Register();
                    }
                }
                """);

        // Minimal valid 1x1 PNG header bytes so ImageProbe parses width/height cleanly.
        byte[] samplePng =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x80,
            0x08, 0x06, 0x00, 0x00, 0x00, 0xC3, 0x3E, 0x61,
            0xCB, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
            0x44, 0xAE, 0x42, 0x60, 0x82,
        ];
        _fileContents["Assets/logo.png"] = new RemoteFileContent(
            "Assets/logo.png",
            "logo.png",
            RemoteFileKind.Image,
            Bytes: samplePng,
            MimeType: "image/png");

        _fileContents["Assets/demo-preview.mp4"] = new RemoteFileContent(
            "Assets/demo-preview.mp4",
            "demo-preview.mp4",
            RemoteFileKind.Video,
            MediaUri: new Uri("https://octoterm.si/media/demo-preview.mp4"),
            MimeType: "video/mp4");

        _projectChanges[octopus.Id] =
        [
            new RemoteChange("src/Octopus.Mobile.AwAUI/MobileAwApplication.cs", "Added", 112, 0, "+ public sealed class MobileAwApplication : Application"),
            new RemoteChange("src/Octopus.Mobile.AwAUI/Shell/MainTabsPage.cs", "Added", 240, 0, "+ // Four-tab mobile shell"),
        ];
    }

    private sealed class DemoTerminalConnectionFactory(RemoteSession session) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            new DemoTerminalConnection(session);
    }

    private sealed class DemoTerminalConnection : ITerminalConnection
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DemoTerminalConnection(RemoteSession session)
        {
            var banner = $"\u001b[36m[octopus:{session.Project.Host.Name}]\u001b[0m {session.Project.Name} — {session.Title}\r\n$ ";
            _output.Writer.TryWrite(Encoding.UTF8.GetBytes(banner));
        }

        public int ProcessId => 1001;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            var text = Encoding.UTF8.GetString(input.Span);
            var response = text.Contains('\r') || text.Contains('\n')
                ? $"{text}\r\n\u001b[32mok\u001b[0m\r\n$ "
                : text;
            _output.Writer.TryWrite(Encoding.UTF8.GetBytes(response));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>("zsh");

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}
