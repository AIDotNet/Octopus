using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class SessionHistoryTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNowValue { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNowValue;
    }

    private sealed class EmptyAccountDiscovery : IAgentAccountDiscovery
    {
        public Task<IReadOnlyList<AgentAccount>> DiscoverAsync(string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentAccount>>([]);
    }

    [Theory]
    [InlineData(null, "01a23b7e-a676-7090-bf07-024c8ad7f855", true)]
    [InlineData("", "01a23b7e-a676-7090-bf07-024c8ad7f855", true)]
    [InlineData("01a23b7e-a676-7090-bf07-024c8ad7f855", "01a23b7e-a676-7090-bf07-024c8ad7f855", true)]
    [InlineData("2026-12-03T18-58-00-000Z_01a23b7e-a676-7090-bf07-024c8ad7f855", "s1", true)]
    [InlineData("sess_01a23b7ea676", "s1", true)]
    [InlineData("01a23b7ea6767090bf07024c8ad7f855", "s1", true)]
    [InlineData("same-as-id", "same-as-id", true)]
    [InlineData("Fix cit.api timeout", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("排查接口超时问题", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("CIT-123", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    public void LooksLikeOpaqueSessionId_distinguishes_uuids_and_ids_from_human_titles(string? title, string sessionId, bool expected)
    {
        Assert.Equal(expected, SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(title, sessionId));
    }

    [Fact]
    public void Entry_degrades_gracefully_for_bare_uuid_and_applies_enrichment_without_clobbering_human_title()
    {
        var now = new DateTimeOffset(2026, 12, 3, 19, 14, 0, TimeSpan.Zero);
        var uuid = "01a23b7e-a676-7090-bf07-024c8ad7f855";
        var copied = new List<string>();

        var entry = new AcpSessionListEntryViewModel(
            new AcpSessionInfo
            {
                SessionId = uuid,
                Title = uuid,
                UpdatedAt = now.AddMinutes(-16),
            },
            isCurrent: false,
            canDelete: true,
            onLoad: _ => Task.CompletedTask,
            onDelete: _ => Task.CompletedTask,
            agentId: "omp",
            agentName: "omp",
            now: now,
            onCopyText: copied.Add);

        // Before enrichment: falls back to localized untitled instead of raw 36-char UUID, shows short ID tag.
        Assert.True(entry.HasFallbackTitle);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryUntitled), entry.Title);
        Assert.Equal("01a23b7e", entry.ShortSessionId);
        Assert.Equal("#01a23b7e", entry.ShortSessionIdTag);
        Assert.True(entry.ShowShortSessionId);
        Assert.True(entry.NeedsMetadataEnrichment);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.ExplorerAgoMinutes, 16), entry.UpdatedAtText);

        // Apply enrichment from local Pi/OMP transcript.
        var enriched = entry.ApplyEnrichment(
            title: "Optimize database pooling in cit.api",
            summary: "Increased MaxPoolSize and verified tests pass.",
            summaryRole: "assistant",
            messageCount: 36,
            model: "copilot/claude-sonnet-4",
            cwd: "/Users/dev/cit.api",
            gitBranch: "fix/pool",
            updatedAt: now.AddMinutes(-10),
            now: now);

        Assert.True(enriched);
        Assert.False(entry.HasFallbackTitle);
        Assert.Equal("Optimize database pooling in cit.api", entry.Title);
        Assert.Equal(
            AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryAssistantPrefix, "Increased MaxPoolSize and verified tests pass."),
            entry.SummaryText);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.AgentGuiSessionHistoryMessageCount, 36), entry.MessageCountText);
        Assert.Equal("copilot/claude-sonnet-4", entry.ModelDisplay);
        Assert.Equal("cit.api", entry.WorkspaceName);
        Assert.Equal("fix/pool", entry.GitBranch);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.ExplorerAgoMinutes, 10), entry.UpdatedAtText);
        Assert.False(entry.NeedsMetadataEnrichment);

        // Second enrichment does not clobber existing human title.
        entry.ApplyEnrichment(title: "Different title", now: now);
        Assert.Equal("Optimize database pooling in cit.api", entry.Title);

        // Copy commands emit expected payloads.
        entry.CopySessionIdCommand.Execute(null);
        entry.CopyWorkspacePathCommand.Execute(null);
        Assert.Equal([uuid, "/Users/dev/cit.api"], copied);
    }

    [Fact]
    public void Search_sort_grouping_and_relative_time_helpers_behave_deterministically()
    {
        var now = new DateTimeOffset(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);
        var e1 = MakeEntry("s-1", "Alpha API timeout", "Fixed pool", "copilot/claude-sonnet-4", 12, "/repo/cit.api", now.AddMinutes(-5), now);
        var e2 = MakeEntry("s-2", "Beta UI cleanup", "Updated popover", "openai/gpt-5", 48, "/repo/cit.api", now.AddHours(-2), now);
        var e3 = MakeEntry("s-3", "Gamma billing", "Added invoice export", "copilot/claude-opus-4", 24, "/repo/cit.web", now.AddMinutes(-1), now);
        var e4 = MakeEntry("01a23b7e-a676-7090-bf07-024c8ad7f855", null, null, null, null, "/repo/cit.api", now.AddDays(-1), now);

        // Multi-token search across title, model, workspace, and session ID.
        Assert.True(SessionHistoryMetadataHelper.MatchesSearch(e1, "cit.api copilot"));
        Assert.False(SessionHistoryMetadataHelper.MatchesSearch(e2, "cit.api copilot"));
        Assert.True(SessionHistoryMetadataHelper.MatchesSearch(e3, "invoice web"));
        Assert.True(SessionHistoryMetadataHelper.MatchesSearch(e4, "01a23b7e"));

        // Sorting modes.
        Assert.Equal(["s-3", "s-1", "s-2", e4.SessionId],
            SessionHistoryMetadataHelper.SortEntries([e1, e2, e3, e4], SessionHistorySortMode.UpdatedDesc).Select(x => x.SessionId).ToArray());
        Assert.Equal(["s-1", "s-2", "s-3", e4.SessionId],
            SessionHistoryMetadataHelper.SortEntries([e4, e3, e2, e1], SessionHistorySortMode.TitleAsc).Select(x => x.SessionId).ToArray());
        Assert.Equal(["s-2", "s-3", "s-1", e4.SessionId],
            SessionHistoryMetadataHelper.SortEntries([e1, e2, e3, e4], SessionHistorySortMode.MessagesDesc).Select(x => x.SessionId).ToArray());

        // Grouping puts current workspace first even if another workspace has a newer session, and preserves collapsed state.
        var expanded = new Dictionary<string, bool>(StringComparer.Ordinal) { ["/repo/cit.web"] = false };
        var groups = SessionHistoryMetadataHelper.GroupByWorkspace(
            SessionHistoryMetadataHelper.SortEntries([e1, e2, e3], SessionHistorySortMode.UpdatedDesc),
            currentWorkingDirectory: "/repo/cit.api",
            expandedStates: expanded);

        Assert.Equal(2, groups.Count);
        Assert.Equal("cit.api", groups[0].WorkspaceName);
        Assert.True(groups[0].IsCurrentWorkspace);
        Assert.Equal(2, groups[0].Count);
        Assert.True(groups[0].IsExpanded);

        Assert.Equal("cit.web", groups[1].WorkspaceName);
        Assert.False(groups[1].IsCurrentWorkspace);
        Assert.Equal(1, groups[1].Count);
        Assert.False(groups[1].IsExpanded);

        // Relative time clamps future clock skew cleanly to "just now".
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.ExplorerAgoNow, 0),
            SessionHistoryMetadataHelper.FormatRelativeTime(now.AddMinutes(5), now));
    }

    [AvaloniaFact]
    public async Task Omp_bare_uuid_history_enriches_from_local_sessions_and_supports_scopes_search_sort_and_fallback()
    {
        var root = Directory.CreateTempSubdirectory("octopus-hist-213-").FullName;
        var dirApi = Path.Combine(root, "cit.api");
        var dirWorktree = Path.Combine(root, "cit.api-wt");
        var dirOther = Path.Combine(root, "other-repo");
        var ompHome = Path.Combine(root, "home");
        var ompSessionsDir = Path.Combine(ompHome, ".omp", "agent", "sessions", "--cit-api--");
        Directory.CreateDirectory(dirApi);
        Directory.CreateDirectory(dirWorktree);
        Directory.CreateDirectory(dirOther);
        Directory.CreateDirectory(ompSessionsDir);

        var uuid1 = "01a23b7e-a676-7090-bf07-024c8ad7f855";
        var uuid2 = "02b34c8f-b787-8101-c018-135d9be80966";
        var uuid3 = "03c45d90-c898-9212-d129-246e0cf91077";
        var now = new DateTimeOffset(2026, 12, 3, 19, 30, 0, TimeSpan.Zero);

        // Write a real local OMP JSONL transcript for uuid1 (migrated from Orca / CLI).
        File.WriteAllLines(Path.Combine(ompSessionsDir, $"2026-12-03T18-40-00-000Z_{uuid1}.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session", version = 3, id = uuid1, timestamp = "2026-12-03T18:40:00Z", cwd = dirApi }),
            JsonSerializer.Serialize(new { type = "model_change", id = "m1", provider = "copilot", modelId = "claude-sonnet-4" }),
            JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = "2026-12-03T18:45:00Z", message = new { role = "user", content = "排查 cit.api 接口 504 超时" } }),
            JsonSerializer.Serialize(new { type = "message", id = "a1", timestamp = "2026-12-03T19:14:00Z", message = new { role = "assistant", content = "已修复上游重试与连接池大小。" } }),
        ]);

        var projects = AppHost.Get<IProjectService>();
        var opener = AppHost.Get<IItemOpener>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var scanner = AppHost.Get<IAgentScanner>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var launchResolver = AppHost.Get<AcpLaunchResolver>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var proj = projects.AddProject(dirApi, "cit.api");
        proj.Workspaces.Add(new ProjectWorkspace { Id = "wt-1", Branch = "feat/retry", Path = dirWorktree });

        var failNullCwd = false;
        fakeFactory.ConfigureNext = session =>
        {
            session.Initialized = new AcpInitializeResult
            {
                ProtocolVersion = 2,
                AgentCapabilities = new()
                {
                    LoadSession = true,
                    SessionCapabilities = new() { SupportsList = true, SupportsDelete = true },
                },
            };
            session.ListSessionsHandler = (_, cwd, _, _) =>
            {
                if (cwd is null)
                {
                    if (failNullCwd) throw new InvalidOperationException("cwd is required");
                    return Task.FromResult(new AcpSessionListResult
                    {
                        Sessions =
                        [
                            new AcpSessionInfo { SessionId = uuid1, Title = uuid1, Cwd = dirApi, UpdatedAt = now.AddMinutes(-16) },
                            new AcpSessionInfo { SessionId = uuid2, Title = "Worktree retry tuning", Cwd = dirWorktree, UpdatedAt = now.AddMinutes(-5), MessageCount = 8, Model = "copilot/gpt-5" },
                            new AcpSessionInfo { SessionId = uuid3, Title = "Other repo refactor", Cwd = dirOther, UpdatedAt = now.AddMinutes(-2), MessageCount = 20, Model = "anthropic/claude-opus-4" },
                        ],
                    });
                }
                return Task.FromResult(new AcpSessionListResult
                {
                    Sessions =
                    [
                        new AcpSessionInfo { SessionId = uuid1, Title = uuid1, Cwd = dirApi, UpdatedAt = now.AddMinutes(-16) },
                    ],
                });
            };
        };

        var ompDef = catalog.Find("omp")!;
        var localSessionService = new AgentSessionService(
            new EmptyAccountDiscovery(),
            [new PiSessionSource(PiSessionSource.OmpId)],
            [],
            home: ompHome);

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "omp",
            Title = "omp",
            Surface = AgentSurface.Gui,
        };
        proj.Items.Add(item);

        using var vm = new AgentGuiTabViewModel(
            proj,
            item,
            ompDef,
            settings,
            scanner,
            compiler,
            launchResolver,
            fakeFactory,
            dialects,
            projects,
            opener,
            agentSessions: localSessionService);
        vm.SessionHistoryClock = new FixedTimeProvider(now);

        var view = new AgentGuiTabView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            Assert.True(vm.CanListSessions);

            // 1. Default Workspace scope fetches uuid1 and enriches its bare UUID title asynchronously from ~/.omp/agent/sessions.
            await vm.RefreshSessionHistoryAsync();
            if (vm.LastSessionHistoryEnrichmentTask is { } enrichTask) await enrichTask;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var row1 = Assert.Single(vm.RemoteSessions);
            Assert.Equal(uuid1, row1.SessionId);
            Assert.Equal("排查 cit.api 接口 504 超时", row1.Title);
            Assert.False(row1.HasFallbackTitle);
            Assert.Contains("已修复上游重试与连接池大小。", row1.SummaryText);
            Assert.Equal(2, row1.MessageCount);
            Assert.Equal("copilot/claude-sonnet-4", row1.ModelDisplay);
            Assert.Single(vm.FilteredSessionGroups);
            Assert.Equal("cit.api", vm.FilteredSessionGroups[0].WorkspaceName);
            Assert.Equal(1, vm.FilteredSessionGroups[0].Count);

            // 2. Project scope includes project root + git worktree, excluding unrelated other-repo.
            vm.SessionHistoryScope = SessionHistoryScope.Project;
            await WaitUntilAsync(() => !vm.IsLoadingSessionHistory && vm.RemoteSessions.Count == 2);
            if (vm.LastSessionHistoryEnrichmentTask is { } projEnrich) await projEnrich;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.RemoteSessions.Count);
            Assert.DoesNotContain(vm.RemoteSessions, s => s.SessionId == uuid3);
            Assert.Equal(2, vm.FilteredSessionGroups.Count);
            Assert.Equal("cit.api", vm.FilteredSessionGroups[0].WorkspaceName);
            Assert.Equal("cit.api-wt", vm.FilteredSessionGroups[1].WorkspaceName);

            // 3. All scope includes all 3 workspaces, supports instant search and sort switching.
            vm.SessionHistoryScope = SessionHistoryScope.All;
            await WaitUntilAsync(() => !vm.IsLoadingSessionHistory && vm.RemoteSessions.Count == 3);
            Assert.Equal(3, vm.FilteredSessionGroups.Count);

            vm.SessionHistorySearchQuery = "gpt-5";
            Assert.Equal(1, vm.FilteredSessionCount);
            Assert.Single(vm.FilteredSessionGroups);
            Assert.Equal(uuid2, vm.FilteredSessionGroups[0].Sessions[0].SessionId);

            vm.SessionHistorySearchQuery = "nonexistent-keyword-xyz";
            Assert.True(vm.ShowEmptySessionHistorySearch);
            vm.ClearSessionHistorySearchCommand.Execute(null);
            Assert.False(vm.ShowEmptySessionHistorySearch);
            Assert.Equal(3, vm.FilteredSessionCount);

            // 4. Graceful degradation when an agent rejects cwd=null in All scope.
            failNullCwd = true;
            await vm.RefreshSessionHistoryAsync();
            Assert.True(vm.HasSessionHistoryScopeNotice);
            Assert.NotEmpty(vm.RemoteSessions);
        }
        finally
        {
            await vm.CloseAsync();
            window.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task Local_session_fallback_works_when_agent_supports_load_without_acp_list()
    {
        var root = Directory.CreateTempSubdirectory("octopus-hist-local-").FullName;
        var dirApi = Path.Combine(root, "cit.api");
        var ompHome = Path.Combine(root, "home");
        var ompSessionsDir = Path.Combine(ompHome, ".omp", "agent", "sessions", "--cit-api--");
        Directory.CreateDirectory(dirApi);
        Directory.CreateDirectory(ompSessionsDir);

        var uuid = "09f8e7d6-c5b4-4321-8765-fedcba987654";
        File.WriteAllLines(Path.Combine(ompSessionsDir, $"2026-12-03T18-00-00-000Z_{uuid}.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session", version = 3, id = uuid, timestamp = "2026-12-03T18:00:00Z", cwd = dirApi }),
            JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = "2026-12-03T18:05:00Z", message = new { role = "user", content = "Migrated Orca session" } }),
        ]);

        var projects = AppHost.Get<IProjectService>();
        var opener = AppHost.Get<IItemOpener>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var scanner = AppHost.Get<IAgentScanner>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var launchResolver = AppHost.Get<AcpLaunchResolver>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();

        var proj = projects.AddProject(dirApi, "cit.api");
        fakeFactory.ConfigureNext = session =>
        {
            session.Initialized = new AcpInitializeResult
            {
                ProtocolVersion = 1,
                AgentCapabilities = new()
                {
                    LoadSession = true,
                    SessionCapabilities = new() { SupportsList = false },
                },
            };
        };

        var localService = new AgentSessionService(
            new EmptyAccountDiscovery(),
            [new PiSessionSource(PiSessionSource.OmpId)],
            [],
            home: ompHome);

        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "omp", Title = "omp", Surface = AgentSurface.Gui };
        proj.Items.Add(item);

        using var vm = new AgentGuiTabViewModel(
            proj,
            item,
            catalog.Find("omp")!,
            settings,
            scanner,
            compiler,
            launchResolver,
            fakeFactory,
            dialects,
            projects,
            opener,
            agentSessions: localService);

        var view = new AgentGuiTabView { DataContext = vm };
        var window = new Window { Width = 900, Height = 650, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            Assert.True(vm.CanListSessions);

            await vm.RefreshSessionHistoryAsync();
            var migrated = Assert.Single(vm.RemoteSessions);
            Assert.Equal(uuid, migrated.SessionId);
            Assert.Equal("Migrated Orca session", migrated.Title);
        }
        finally
        {
            await vm.CloseAsync();
            window.Close();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static AcpSessionListEntryViewModel MakeEntry(
        string id,
        string? title,
        string? summary,
        string? model,
        int? messages,
        string? cwd,
        DateTimeOffset updatedAt,
        DateTimeOffset now) =>
        new(
            new AcpSessionInfo
            {
                SessionId = id,
                Title = title,
                Summary = summary,
                SummaryRole = summary is not null ? "assistant" : null,
                Model = model,
                MessageCount = messages,
                Cwd = cwd,
                UpdatedAt = updatedAt,
            },
            isCurrent: false,
            canDelete: true,
            onLoad: _ => Task.CompletedTask,
            onDelete: _ => Task.CompletedTask,
            agentId: "omp",
            agentName: "omp",
            now: now);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied within timeout.");
            }
            await Task.Delay(20);
        }
    }
}
