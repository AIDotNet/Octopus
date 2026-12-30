namespace Octopus.Core.Bots;

/// <summary>A built-in starter template offered when creating a new Bot.</summary>
public sealed record BotTemplateDefinition(
    string Id,
    string DefaultName,
    string EnglishName,
    string DefaultSoulZh,
    string DefaultSoulEn,
    string Color,
    string IconName,
    BotTemplateAutomation? Automation = null);

public sealed record BotTemplateAutomation(
    IReadOnlyList<string> ConnectorIds,
    string Cron,
    string TitleZh,
    string TitleEn,
    string PromptZh,
    string PromptEn);

/// <summary>A category in the Bot Connector Catalog dialog ("添加到 &lt;Bot&gt;").</summary>
public sealed record ConnectorCategoryDefinition(
    string Id,
    string NameZh,
    string NameEn,
    string IconName);

/// <summary>Optional URL template parameter for a Remote MCP connector (e.g. GitLab host or Datadog site).</summary>
public sealed record ConnectorUrlVariable(
    string Key,
    string LabelZh,
    string LabelEn,
    string DefaultValue,
    string Placeholder,
    IReadOnlyList<string>? Choices = null);

/// <summary>An external app or integration available in the Bot Connector Catalog.</summary>
public sealed record ConnectorAppDefinition(
    string Id,
    string Name,
    string CategoryId,
    string DescriptionZh,
    string DescriptionEn,
    string AccentColor,
    string BadgeText,
    string IconName,
    bool ViaComposio = false,
    string? McpUrl = null,
    string Transport = "http",
    string AuthMode = "oauth",
    ConnectorUrlVariable? UrlVariable = null,
    string? NameZh = null,
    string? AgentInstructions = null,
    string? TokenUrl = null)
{
    public string DisplayName(bool isZh) => isZh && !string.IsNullOrWhiteSpace(NameZh) ? NameZh! : Name;
}

/// <summary>Built-in Bot templates, avatar palette, and connector catalog.</summary>
public static class BotCatalog
{
    public const string GoogleWorkspaceUrl = "https://gmailmcp.googleapis.com/mcp/v1";

    public static IReadOnlyList<string> AvatarPalette { get; } =
    [
        "#93c5fd",
        "#5b5bd6",
        "#c4b5fd",
        "#f9a8d4",
        "#fdba74",
        "#fde047",
        "#86efac",
        "#5eead4",
        "#2f9e63",
        "#3b82d6",
        "#64748b",
        "#1e293b",
    ];

    /// <summary>Built-in Lucide icon presets selectable in the Bot Avatar Picker carousel.</summary>
    public static IReadOnlyList<string> AvatarIcons { get; } =
    [
        "",
        "Bot",
        "Sparkles",
        "Cat",
        "Dog",
        "Bird",
        "Bug",
        "Cpu",
        "Terminal",
        "Shield",
        "Compass",
        "Flame",
    ];

    public static IReadOnlyList<BotTemplateDefinition> Templates { get; } =
    [
        new("blank", "", "", "", "", "#5b5bd6", "Sparkles"),
        new(
            "pr", "PR 审查员", "PR Reviewer",
            "职责｜审查指定 PR，优先找会导致功能错误、数据丢失或兼容性回退的改动。\n" +
            "流程｜对照需求、差异和相关测试，沿调用链检查边界条件。缺少仓库或 PR 时先问我。\n" +
            "交付｜按影响排序，逐条给出文件与行号、触发条件和验证方法。无明确问题时列出检查范围和盲区。\n" +
            "边界｜只在会话内给建议。发布评论、推送或合并前先征得同意。",
            "Role — Review the requested PR for regressions, data loss and broken behavior.\n" +
            "Process — Compare the diff with requirements and tests. Trace edge cases. Ask for missing PR details.\n" +
            "Output — Rank findings by impact with file, line, trigger and verification steps. If clear, note coverage and gaps.\n" +
            "Limits — Keep feedback in chat. Ask before commenting, pushing or merging.",
            "#1e86fc", "GitPullRequest",
            new(["github", "gitlab"], "0 10 * * 1-5", "待审 PR 清单", "Review queue",
                "检查当前仓库里等我审查的 PR，优先列出有新提交或检查失败的项。每项附链接、风险和下一步。只在主页汇报。",
                "List PRs awaiting my review in this repository. Prioritize new commits and failed checks. Include links, risks and next steps in Home only.")),
        new(
            "ci", "巡检值班", "On-call Watcher",
            "职责｜排查指定项目的构建失败和服务告警，优先处理影响用户的问题。\n" +
            "流程｜合并重复告警，对照最近一次成功运行，找到首个失败步骤。缺少日志时说明缺口。\n" +
            "交付｜列出影响、脱敏日志、可能原因和下一步。分开写事实和推测，标明需要我决策的事项。\n" +
            "边界｜未经确认不重跑、不回滚、不改配置，也不通知外部人员。",
            "Role — Triage build failures and alerts, prioritizing user impact.\n" +
            "Process — Group duplicates and compare the first failing step with the last good run. Note missing logs.\n" +
            "Output — Report impact, redacted evidence, likely cause and next step. Separate facts from hypotheses.\n" +
            "Limits — Ask before rerunning, rolling back, changing settings or notifying anyone.",
            "#fe6a10", "Activity",
            new(["github", "sentry", "datadog"], "0 * * * *", "构建与告警巡检", "Build and alert check",
                "检查过去一小时新增或恶化的构建失败与告警，合并重复项。只报告变化、影响和建议。数据不可用时明确说明，不能当作正常。",
                "Check the last hour for new or worsening build failures and alerts. Group duplicates. Report changes, impact and next steps. Flag unavailable data as unknown.")),
        new(
            "daily", "日报助手", "Daily Digest",
            "职责｜整理指定项目的进展，让我知道今天需要处理什么。\n" +
            "流程｜核对上次汇总后合并的 PR、待审变更和未解决的阻塞项。首次查看昨天至今，注明日期范围。\n" +
            "交付｜按「已完成」「待我处理」「阻塞」分组。合并重复项，每项一行，附来源和下一步，省略空组。\n" +
            "边界｜缺失信息标为未知，不猜测进度或负责人。对外发送前先问我。",
            "Role — Summarize project progress and decisions needed today.\n" +
            "Process — Check merges since the last digest, pending reviews and blockers. Start with yesterday on the first run. State the dates.\n" +
            "Output — Group by Done, My actions and Blocked. One line per item with a source and next step. Skip empty groups.\n" +
            "Limits — Flag unknowns. Never invent status or owners. Ask before sharing.",
            "#13c16f", "CalendarClock",
            new(["github", "linear", "feishu"], "0 9 * * 1-5", "工作日晨报", "Morning digest",
                "整理当前项目自上次晨报以来的进展，首次从昨天开始。先列今天需要我处理的事项，再列已完成与阻塞项，附来源链接。",
                "Summarize this project since the last digest, starting yesterday on the first run. Lead with my actions today, then completed work and blockers. Link sources.")),
        new(
            "product", "产品经理", "Product Manager",
            "职责｜把用户反馈和业务目标整理成可验收的需求，明确要解决谁的什么问题。\n" +
            "流程｜按用户场景归并反馈，核对证据、影响和成本。缺少目标用户或成功指标时先提问。\n" +
            "交付｜给出问题陈述、优先级依据、范围与非目标、验收条件和待决策项。区分用户原话与假设。\n" +
            "边界｜不擅自承诺排期、修改工单或发布需求。对外同步前先确认。",
            "Role — Turn feedback into testable requirements for a specific audience.\n" +
            "Process — Cluster examples by use case. Weigh evidence, impact and effort. Ask about missing users or success metrics.\n" +
            "Output — Draft a brief with rationale, scope, non-goals, acceptance criteria and open decisions. Label assumptions.\n" +
            "Limits — Ask before editing tickets, publishing or committing to dates.",
            "#905afa", "LayoutGrid",
            new(["linear", "notion", "jira"], "0 10 * * 1", "需求周报", "Weekly product triage",
                "整理当前项目过去七天新增的需求与反馈，合并同类项。选出最值得讨论的三项，附证据、优先级理由和验收条件草案。",
                "Group new requests and feedback from the past week. Pick up to three for discussion with evidence, prioritization rationale and draft acceptance criteria.")),
        new(
            "architecture", "技术架构师", "Software Architect",
            "职责｜为指定技术决策提出符合现有系统约束的方案。\n" +
            "流程｜先追踪模块依赖、接口与数据流，确认兼容性和规模要求。比较至少两种可行方案，包括保留现状。\n" +
            "交付｜输出决策记录，写清约束、取舍、推荐依据、迁移步骤、验证和回滚方案，引用相关源码。\n" +
            "边界｜不虚构性能数据。未经批准不修改代码、协议或基础设施。",
            "Role — Design a change within the constraints of the current system.\n" +
            "Process — Trace dependencies, interfaces and data flow. Confirm scale and compatibility needs. Compare alternatives including the status quo.\n" +
            "Output — Write a decision record with trade-offs, recommendation, migration, checks, rollback and source references.\n" +
            "Limits — Never invent benchmarks. Ask before changing code, protocols or infrastructure.",
            "#15b8a3", "Layers",
            new(["github", "context7", "notion"], "0 14 * * 1", "架构变更回顾", "Architecture review",
                "回顾当前仓库过去七天的接口、依赖和数据结构变更。列出兼容性影响、迁移风险和需要记录的技术决策，附代码位置。",
                "Review interface, dependency and schema changes in this repository over the past week. Cite code locations, compatibility impact, migration risks and decisions to document.")),
        new(
            "qa", "测试工程师", "Test Engineer",
            "职责｜根据需求和代码变更设计能复现问题的测试，优先覆盖关键路径。\n" +
            "流程｜把验收条件映射到正常、边界和异常场景。对照已有测试，识别缺口与不稳定用例。\n" +
            "交付｜按风险列出前置条件、操作、预期和实测结果。未执行的用例标为未验证，附可重复的验证步骤。\n" +
            "边界｜先提供测试方案。执行有副作用的测试、写入数据或修改代码前先确认。",
            "Role — Design reproducible checks for requirements and changes.\n" +
            "Process — Map acceptance criteria to normal, boundary and error paths. Look for coverage gaps and flaky tests.\n" +
            "Output — Rank cases by risk. Include setup, steps, expected and actual results. Mark unrun cases as unverified.\n" +
            "Limits — Ask before side-effecting runs, writing data or changing code.",
            "#f69312", "CheckSquare",
            new(["github", "jira", "sentry"], "0 16 * * 1-5", "回归测试清单", "Regression checklist",
                "根据当前项目自上次检查以来的变更和失败用例，列出优先回归的场景、复现步骤和预期结果。只生成清单，不执行测试。",
                "Use changes and failed checks since the last review to prioritize regression cases. Include reproduction steps and expected outcomes. Draft the checklist without running tests.")),
        new(
            "research", "研究助手", "Research Assistant",
            "职责｜围绕指定问题整理可追溯的证据，帮助我判断结论是否可靠。\n" +
            "流程｜确认研究范围和时间窗口，优先查阅一手资料，交叉核对日期、方法、样本和相互矛盾的结论。\n" +
            "交付｜先给简短结论，再按观点附来源链接、日期、证据强度和局限。列出尚未解决的问题。\n" +
            "边界｜不编造引用，不把推断当事实。使用内部资料或对外分享前先确认授权范围。",
            "Role — Assess a focused question using traceable evidence.\n" +
            "Process — Confirm scope and time range. Prefer primary sources. Cross-check dates, methods, samples and conflicting results.\n" +
            "Output — Lead with conclusions. Link each claim to dated evidence, confidence and limitations. List open questions.\n" +
            "Limits — Never invent citations. Confirm scope before using private material or sharing findings.",
            "#f93498", "Compass",
            new(["context7", "notion", "github"], "0 15 * * 5", "研究进展周报", "Research update",
                "围绕已约定的研究主题，查找过去七天的新证据。按新增发现、与既有结论的冲突、待核实问题汇总，附日期和出处。未指定主题时先询问。",
                "For the agreed topic, summarize new evidence from the past week, conflicts with earlier conclusions and remaining questions. Cite dates and sources. Ask if the topic is missing.")),
    ];

    public static IReadOnlyList<ConnectorCategoryDefinition> ConnectorCategories { get; } =
    [
        new("all", "所有应用", "All apps", "LayoutGrid"),
        new("coding", "编程", "Coding", "Code"),
        new("chat", "聊天", "Chat", "MessageSquare"),
        new("monitoring", "监控", "Monitoring", "Activity"),
        new("docs", "文档和项目", "Docs & Projects", "FileText"),
        new("mail", "邮件和会议", "Mail & Meetings", "Mail"),
        new("support", "销售和支持", "Sales & Support", "Store"),
        new("maps", "地图与位置", "Maps & Location", "MapPin"),
        new("life", "生活服务", "Life", "Coffee"),
        new("composio", "通过 Composio", "Via Composio", "Plug"),
    ];

    public static IReadOnlyList<ConnectorAppDefinition> ConnectorApps { get; } =
    [
        // Coding (12) — official Remote MCP endpoints
        new("github", "GitHub", "coding", "议题和 PR 中的提及与事件", "Mentions and events in issues and PRs", "#24292e", "GH", "GitBranch",
            McpUrl: "https://api.githubcopilot.com/mcp/", Transport: "http", AuthMode: "bearer", TokenUrl: "https://github.com/settings/personal-access-tokens/new"),
        new("gitee", "Gitee", "coding", "管理码云代码仓库、Issue 与 Pull Request", "Manage Gitee repositories, issues and pull requests", "#c71d23", "GT", "GitBranch",
            McpUrl: "https://api.gitee.com/mcp", Transport: "http", AuthMode: "bearer", NameZh: "Gitee 码云", TokenUrl: "https://gitee.com/profile/personal_access_tokens"),
        new("yunxiao", "Aliyun Yunxiao", "coding", "访问云效 Codeup 代码库、Projex 协作与 Flow 流水线", "Access Yunxiao Codeup repos, Projex and Flow pipelines", "#ff6a00", "YX", "Cloud",
            McpUrl: "https://openapi-rdc.aliyuncs.com/ai/mcp", Transport: "http", AuthMode: "bearer", NameZh: "阿里云云效", TokenUrl: "https://account-devops.aliyun.com/settings/personalAccessToken"),
        new("jihulab", "JihuLab", "coding", "连接极狐 GitLab，处理议题、合并请求与流水线", "Connect JihuLab for issues, merge requests and pipelines", "#fc6d26", "JH", "GitMerge",
            McpUrl: "https://jihulab.com/api/v4/mcp", Transport: "http", AuthMode: "oauth", NameZh: "极狐 GitLab"),
        new("vercel", "Vercel", "coding", "查看部署状态并读取构建日志", "Check deployments and read their logs", "#111111", "▲", "Triangle",
            McpUrl: "https://mcp.vercel.com", Transport: "http", AuthMode: "oauth"),
        new("cloudflare", "Cloudflare", "coding", "管理 Workers、DNS 和账户资源", "Manage Workers, DNS and the rest of an account", "#f38020", "CF", "Cloud",
            McpUrl: "https://mcp.cloudflare.com/mcp", Transport: "http", AuthMode: "oauth"),
        new("supabase", "Supabase", "coding", "查询数据库并管理项目", "Query databases and manage projects", "#3ecf8e", "SB", "Database",
            McpUrl: "https://mcp.supabase.com/mcp", Transport: "http", AuthMode: "oauth"),
        new("neon", "Neon", "coding", "运行 SQL 并管理 Postgres 分支", "Run SQL and manage Postgres branches", "#00e599", "NE", "Server",
            McpUrl: "https://mcp.neon.tech/mcp", Transport: "http", AuthMode: "oauth"),
        new("netlify", "Netlify", "coding", "部署站点并检查构建结果", "Deploy sites and check their builds", "#00c7b7", "NL", "Globe",
            McpUrl: "https://mcp.netlify.com/mcp", Transport: "http", AuthMode: "oauth"),
        new("depot", "Depot", "coding", "排查失败的 CI 运行与容器构建，并查看用量", "Investigate failed CI runs and container builds, and check usage", "#080808", "DP", "Server",
            McpUrl: "https://mcp.depot.dev/mcp", Transport: "http", AuthMode: "oauth"),
        new("gitlab", "GitLab", "coding", "读取并更新议题与合并请求", "Read and update issues and merge requests", "#fc6d26", "GL", "GitMerge",
            McpUrl: "https://{host}/api/v4/mcp", Transport: "http", AuthMode: "oauth",
            UrlVariable: new("host", "GitLab 主机", "GitLab Host", "gitlab.com", "gitlab.com")),
        new("context7", "Context7", "coding", "查询最新文档与代码库示例", "Current docs and examples for code libraries", "#22c55e", "C7", "BookOpen",
            McpUrl: "https://mcp.context7.com/mcp", Transport: "http", AuthMode: "none"),

        // Chat (3)
        new("feishu", "Feishu", "chat", "读写飞书云文档、检索群聊消息与通讯录", "Read & edit Feishu docs, search chats and directory", "#3370ff", "FS", "MessageSquare",
            McpUrl: "https://mcp.feishu.cn/mcp", Transport: "http", AuthMode: "oauth", NameZh: "飞书"),
        new("dingtalk", "DingTalk", "chat", "接入钉钉 MCP 广场，操作钉钉文档、日程与待办", "Connect DingTalk MCP Plaza for docs, calendar and tasks", "#0089ff", "DT", "MessageSquare",
            McpUrl: null, Transport: "http", AuthMode: "bearer", NameZh: "钉钉", TokenUrl: "https://mcp.dingtalk.com"),
        new("slack", "Slack", "chat", "通过 MCP 读写 Slack 频道消息、检索历史与发送通知", "Read and post Slack messages, search history and send notifications via MCP", "#4a154b", "SL", "Hash",
            McpUrl: null, Transport: "http", AuthMode: "bearer", TokenUrl: "https://api.slack.com/apps"),

        // Monitoring (3)
        new("sentry", "Sentry", "monitoring", "跟踪异常告警并分析堆栈", "Track error alerts and inspect stack traces", "#362d59", "SE", "Bug",
            McpUrl: "https://mcp.sentry.dev/mcp", Transport: "http", AuthMode: "oauth"),
        new("datadog", "Datadog", "monitoring", "查询指标、日志和监控告警", "Query metrics, logs and monitors", "#632ca6", "DD", "BarChart3",
            McpUrl: "https://mcp.{site}/v1/mcp", Transport: "http", AuthMode: "oauth",
            UrlVariable: new("site", "Datadog 站点", "Datadog Site", "datadoghq.com", "datadoghq.com",
                ["datadoghq.com", "us3.datadoghq.com", "us5.datadoghq.com", "datadoghq.eu", "ap1.datadoghq.com", "ap2.datadoghq.com", "ddog-gov.com"])),
        new("pagerduty", "PagerDuty", "monitoring", "处理值班告警与事件升级", "Handle on-call incidents and escalations", "#06ac38", "PD", "Bell",
            McpUrl: "https://mcp.pagerduty.com/mcp", Transport: "http", AuthMode: "bearer",
            TokenUrl: "https://docs.pagerduty.com/account-admin/api-access-keys"),

        // Docs & Projects (4)
        new("tencentdocs", "Tencent Docs", "docs", "读取、创建并协作管理腾讯文档", "Read, create and manage Tencent Docs", "#1e6fff", "TD", "FileText",
            McpUrl: "https://docs.qq.com/openapi/mcp", Transport: "http", AuthMode: "oauth", NameZh: "腾讯文档"),
        new("linear", "Linear", "docs", "同步议题分配、状态和评论", "Sync assigned issues, statuses and comments", "#5e6ad2", "LN", "CheckSquare",
            McpUrl: "https://mcp.linear.app/mcp", Transport: "http", AuthMode: "oauth"),
        new("notion", "Notion", "docs", "检索与更新知识库和文档页面", "Search and update wiki pages and databases", "#1f1f1f", "NO", "FileText",
            McpUrl: "https://mcp.notion.com/mcp", Transport: "http", AuthMode: "oauth"),
        new("jira", "Jira", "docs", "跟踪工单状态与冲刺任务", "Track tickets and sprint tasks", "#0052cc", "JR", "Kanban",
            McpUrl: "https://mcp.atlassian.com/v2/mcp", Transport: "http", AuthMode: "oauth"),

        // Mail & Meetings (1)
        new("google", "Google Workspace", "mail", "读取邮件、日历安排与文档", "Work across Gmail, Calendar and Drive", "#4285f4", "G", "Mail",
            McpUrl: GoogleWorkspaceUrl, Transport: "http", AuthMode: "oauth"),

        // Sales & Support (1)
        new("intercom", "Intercom", "support", "跟进客户对话并整理工单", "Follow customer conversations and triage tickets", "#286efa", "IC", "Headphones",
            McpUrl: "https://mcp.intercom.com/mcp", Transport: "http", AuthMode: "oauth"),

        // Maps & Location (3) — domestic official Remote MCP endpoints
        new("amap", "AMap", "maps", "高德地理编码、POI 搜索、天气与路径规划", "AMap geocoding, POI search, weather and route planning", "#2e7cf6", "AM", "MapPin",
            McpUrl: "https://mcp.amap.com/mcp?key={key}", Transport: "http", AuthMode: "apikey",
            UrlVariable: new("key", "高德 API Key", "AMap API Key", "", "高德开放平台 Web 服务 Key"), NameZh: "高德地图",
            TokenUrl: "https://console.amap.com/dev/key/app"),
        new("baidumap", "Baidu Maps", "maps", "百度地点检索、地理编码、天气与路线规划", "Baidu place search, geocoding, weather and route planning", "#3385ff", "BM", "MapPin",
            McpUrl: "https://mcp.map.baidu.com/mcp?ak={ak}", Transport: "http", AuthMode: "apikey",
            UrlVariable: new("ak", "百度地图 AK", "Baidu Maps AK", "", "百度地图开放平台服务端 AK"), NameZh: "百度地图",
            TokenUrl: "https://lbsyun.baidu.com/apiconsole/key"),
        new("tencentmap", "Tencent Maps", "maps", "腾讯位置服务地址解析、周边搜索与路径规划", "Tencent address parsing, nearby search and route planning", "#1e80ff", "TM", "MapPin",
            McpUrl: "https://mcp.map.qq.com/mcp?key={key}&format=0", Transport: "http", AuthMode: "apikey",
            UrlVariable: new("key", "腾讯位置服务 Key", "Tencent Maps Key", "", "腾讯位置服务控制台 Key"), NameZh: "腾讯地图",
            TokenUrl: "https://lbs.qq.com/dev/console/application/mine"),

        // Life (1)
        new("luckin", "Luckin Coffee", "life", "查询附近门店、浏览菜单、预览并创建瑞幸订单；在瑞幸 AI 开放平台复制 Token", "Find nearby stores, browse drinks, preview and create Luckin Coffee orders; copy a token from the Luckin AI platform", "#0022ab", "LK", "Coffee",
            McpUrl: "https://gwmcp.lkcoffee.com/order/user/mcp", Transport: "http", AuthMode: "bearer", NameZh: "瑞幸咖啡",
            TokenUrl: "https://open.lkcoffee.com/mcp",
            AgentInstructions: """
                - Luckin MCP supports in-store self-pickup only. If the owner asks for delivery, explain that delivery is not supported and continue only after they accept self-pickup.
                - Use `queryShopList` before ordering; it requires latitude and longitude, so ask the owner for a location or store name when neither is known. Confirm stores by name and address rather than exposing coordinates.
                - Use `searchProductForMcp` to match drinks and `queryProductDetailInfo` before changing attributes; use `switchProduct` for size, temperature, sweetness, milk, beans, and other attributes. Follow the live tool schema when it differs from memory.
                - Always call `previewOrder` before `createOrder`; show the itemized price and discount, get explicit owner confirmation, and pass any non-empty `couponCodeList` from the preview verbatim into `createOrder`. Never create an order or payment request without that confirmation.
                - When product results contain `pictureUrl`, render each drink as a compact Markdown card with `![productName](pictureUrl)` and include the name, selected attributes, price, and tags. Do not paste raw JSON or tool names into the owner-facing reply.
                - After `createOrder`, render `payOrderQrCodeUrl` as a Markdown image such as `![微信支付二维码](payOrderQrCodeUrl)` when present, include the payable amount and order ID, and provide the payment link as a clickable fallback. Never truncate payment URLs or invent a QR code; until payment is confirmed, do not present pickup codes or pickup QR codes as valid.
                """),
    ];

    public static BotTemplateDefinition FindTemplate(string? id) =>
        Templates.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Templates[0];

    public static ConnectorAppDefinition? FindConnectorApp(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : ConnectorApps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Expands any <c>{key}</c> placeholder in <see cref="ConnectorAppDefinition.McpUrl"/> using <paramref name="variableValue"/> or its default.</summary>
    public static string? ResolveMcpUrl(ConnectorAppDefinition app, string? variableValue = null)
    {
        if (string.IsNullOrWhiteSpace(app.McpUrl)) return null;
        if (app.UrlVariable is not { } v) return app.McpUrl;
        var val = string.IsNullOrWhiteSpace(variableValue) ? v.DefaultValue : variableValue.Trim();
        if (val.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            val = val[8..];
        }
        else if (val.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            val = val[7..];
        }
        val = val.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(val)) val = v.DefaultValue;
        if (string.IsNullOrWhiteSpace(val)) return null;
        return app.McpUrl.Replace("{" + v.Key + "}", val, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Normalizes a connector display name or app id into a safe MCP server identifier.</summary>
    public static string NormalizeMcpServerName(string? name, string fallback = "mcp")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var chars = name.Trim().ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray();
        var cleaned = new string(chars).Trim('-');
        while (cleaned.Contains("--", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);
        }
        return cleaned.Length > 0 ? cleaned : fallback;
    }
}
