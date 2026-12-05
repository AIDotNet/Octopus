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
    [InlineData("fix-issue-213-session-history", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("feat-oauth2-pkce-refresh", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("chat-issue-123", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("PR_1234_fix_memory_leak", "01a23b7e-a676-7090-bf07-024c8ad7f855", false)]
    [InlineData("01JFX9K2M4P6Q8R0S2T4V6W8YZ", "s1", true)]
    public void LooksLikeOpaqueSessionId_distinguishes_uuids_and_ids_from_human_titles(string? title, string sessionId, bool expected)
    {
        Assert.Equal(expected, SessionHistoryMetadataHelper.LooksLikeOpaqueSessionId(title, sessionId));
    }

    [Fact]
    public void CleanSingleLine_avoids_spurious_ellipsis_at_exact_limit_and_protects_surrogate_pairs()
    {
        Assert.Equal("abcde", SessionHistoryMetadataHelper.CleanSingleLine("abcde", maxLength: 5));
        Assert.Equal("abcde…", SessionHistoryMetadataHelper.CleanSingleLine("abcdef", maxLength: 5));
        // "ab🚀" is 4 UTF-16 chars ('a', 'b', high surrogate, low surrogate); capping at 3 must not emit lone high surrogate.
        var cutEmoji = SessionHistoryMetadataHelper.CleanSingleLine("ab🚀cd", maxLength: 3);
        Assert.Equal("ab…", cutEmoji);
    }

    [Fact]
    public void TryMatchLocalSession_rejects_short_ids_and_requires_boundary_match()
    {
        var now = DateTimeOffset.UtcNow;
        var lookup = new Dictionary<string, AgentSessionInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["s-1"] = new("omp", "/acc", "s-1", "Short", now, now, 1, null, null, "/f1"),
            ["2026-12-03T18-00-00Z_01a23b7e-a676-7090-bf07-024c8ad7f855"] = new(
                "omp", "/acc", "2026-12-03T18-00-00Z_01a23b7e-a676-7090-bf07-024c8ad7f855", "Real", now, now, 2, null, null, "/f2"),
        };

        Assert.False(AgentGuiTabViewModel.TryMatchLocalSession("1", lookup, out _));
        Assert.False(AgentGuiTabViewModel.TryMatchLocalSession("a23b7e-a676-7090-bf07-024c8ad7f855", lookup, out _));
        Assert.True(AgentGuiTabViewModel.TryMatchLocalSession("01a23b7e-a676-7090-bf07-024c8ad7f855", lookup, out var matched));
        Assert.Equal("Real", matched.Title);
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

        // Copy commands emit expected payloads and trigger transient copied feedback.
        Assert.False(entry.JustCopiedSessionId);
        entry.CopySessionIdCommand.Execute(null);
        Assert.True(entry.JustCopiedSessionId);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiSessionHistoryCopiedId), entry.CopySessionIdTooltip);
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
        var expanded = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [SessionHistoryMetadataHelper.NormalizePath("/repo/cit.web")] = false,
        };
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

    [AvaloniaFact]
    public async Task Refresh_updates_mutable_metadata_and_LoadMore_keeps_page1_enriched_and_project_scope_filters_enriched_external_cwd()
    {
        var root = Directory.CreateTempSubdirectory("octopus-hist-regress-").FullName;
        var dirApi = Path.Combine(root, "cit.api");
        var dirWt = Path.Combine(root, "cit.api-wt");
        var dirExternal = Path.Combine(root, "unrelated-repo");
        var ompHome = Path.Combine(root, "home");
        var ompSessionsDir = Path.Combine(ompHome, ".omp", "agent", "sessions", "--all--");
        Directory.CreateDirectory(dirApi);
        Directory.CreateDirectory(dirWt);
        Directory.CreateDirectory(dirExternal);
        Directory.CreateDirectory(ompSessionsDir);

        var uuidP1 = "11111111-1111-1111-1111-111111111111";
        var uuidP2 = "22222222-2222-2222-2222-222222222222";
        var uuidExt = "33333333-3333-3333-3333-333333333333";
        var now = new DateTimeOffset(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);

        var fileP1 = Path.Combine(ompSessionsDir, $"2026-12-03T18-00-00-000Z_{uuidP1}.jsonl");
        File.WriteAllLines(fileP1,
        [
            JsonSerializer.Serialize(new { type = "session", version = 3, id = uuidP1, timestamp = "2026-12-03T18:00:00Z", cwd = dirApi }),
            JsonSerializer.Serialize(new { type = "model_change", id = "m1", provider = "copilot", modelId = "claude-sonnet-4" }),
            JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = "2026-12-03T18:01:00Z", message = new { role = "user", content = "Page 1 task" } }),
            JsonSerializer.Serialize(new { type = "message", id = "a1", timestamp = "2026-12-03T18:02:00Z", message = new { role = "assistant", content = "Initial reply v1" } }),
        ]);
        File.WriteAllLines(Path.Combine(ompSessionsDir, $"2026-12-03T18-10-00-000Z_{uuidP2}.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session", version = 3, id = uuidP2, timestamp = "2026-12-03T18:10:00Z", cwd = dirWt }),
            JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = "2026-12-03T18:11:00Z", message = new { role = "user", content = "Page 2 worktree task" } }),
        ]);
        File.WriteAllLines(Path.Combine(ompSessionsDir, $"2026-12-03T18-20-00-000Z_{uuidExt}.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session", version = 3, id = uuidExt, timestamp = "2026-12-03T18:20:00Z", cwd = dirExternal }),
            JsonSerializer.Serialize(new { type = "message", id = "u1", timestamp = "2026-12-03T18:21:00Z", message = new { role = "user", content = "External repo session" } }),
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
        proj.Workspaces.Add(new ProjectWorkspace { Id = "wt-1", Branch = "feat/wt", Path = dirWt });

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
            session.ListSessionsHandler = (_, cwd, cursor, _) =>
            {
                if (cwd is not null)
                {
                    if (cursor is null)
                    {
                        return Task.FromResult(new AcpSessionListResult
                        {
                            Sessions = [new AcpSessionInfo { SessionId = uuidP1, Title = uuidP1, Cwd = dirApi, UpdatedAt = now.AddMinutes(-10) }],
                            NextCursor = "cur-p2",
                        });
                    }
                    return Task.FromResult(new AcpSessionListResult
                    {
                        Sessions = [new AcpSessionInfo { SessionId = uuidP2, Title = uuidP2, Cwd = dirWt, UpdatedAt = now.AddMinutes(-5) }],
                        NextCursor = null,
                    });
                }

                // Project/All scope: page 1 has only external repo (filtered out by Project scope), page 2 has project + null-cwd external session!
                if (cursor is null)
                {
                    return Task.FromResult(new AcpSessionListResult
                    {
                        Sessions = [new AcpSessionInfo { SessionId = "ext-known", Title = "Known External", Cwd = dirExternal, UpdatedAt = now.AddMinutes(-1) }],
                        NextCursor = "proj-p2",
                    });
                }
                return Task.FromResult(new AcpSessionListResult
                {
                    Sessions =
                    [
                        new AcpSessionInfo { SessionId = uuidP1, Title = uuidP1, Cwd = dirApi, UpdatedAt = now.AddMinutes(-10) },
                        // Initially Cwd=null, so passes initial filter; enrichment later discovers Cwd=dirExternal and secondary filter drops it!
                        new AcpSessionInfo { SessionId = uuidExt, Title = uuidExt, Cwd = null, UpdatedAt = now.AddMinutes(-2) },
                    ],
                    NextCursor = null,
                });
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
            proj, item, catalog.Find("omp")!, settings, scanner, compiler, launchResolver, fakeFactory, dialects, projects, opener,
            agentSessions: localService);
        vm.SessionHistoryClock = new FixedTimeProvider(now);

        var view = new AgentGuiTabView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        try
        {
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            // 1. Trigger Refresh immediately followed by LoadMore (before page 1 enrichment finishes): BOTH pages must end up enriched.
            await vm.RefreshSessionHistoryAsync();
            await vm.LoadMoreSessionHistoryAsync();
            if (vm.LastSessionHistoryEnrichmentTask is { } t1) await t1;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsEnrichingSessionHistory);
            var p1 = Assert.Single(vm.RemoteSessions, s => s.SessionId == uuidP1);
            var p2 = Assert.Single(vm.RemoteSessions, s => s.SessionId == uuidP2);
            Assert.Equal("Page 1 task", p1.Title);
            Assert.Equal(2, p1.MessageCount);
            Assert.Contains("Initial reply v1", p1.SummaryText);
            Assert.Equal("Page 2 worktree task", p2.Title);

            // 2. Append new turns & model switch to fileP1 on disk, then Refresh: mutable metadata must update (not stuck in cache!).
            File.AppendAllLines(fileP1,
            [
                JsonSerializer.Serialize(new { type = "model_change", id = "m2", provider = "openai", modelId = "gpt-5" }),
                JsonSerializer.Serialize(new { type = "message", id = "u2", timestamp = "2026-12-03T18:30:00Z", message = new { role = "user", content = "Follow-up question" } }),
                JsonSerializer.Serialize(new { type = "message", id = "a2", timestamp = "2026-12-03T18:31:00Z", message = new { role = "assistant", content = "Updated final reply v2" } }),
            ]);
            await vm.RefreshSessionHistoryAsync();
            if (vm.LastSessionHistoryEnrichmentTask is { } t2) await t2;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var refreshedP1 = Assert.Single(vm.RemoteSessions, s => s.SessionId == uuidP1);
            Assert.Equal(4, refreshedP1.MessageCount);
            Assert.Contains("Updated final reply v2", refreshedP1.SummaryText);
            Assert.Equal("openai/gpt-5", refreshedP1.ModelDisplay);

            // 3. Project scope: page 1 has only external repo -> auto-advances to page 2 without empty deadlock;
            //    and after enrichment discovers uuidExt belongs to dirExternal, secondary filter removes it from FilteredSessionGroups!
            vm.SessionHistoryScope = SessionHistoryScope.Project;
            await WaitUntilAsync(() => !vm.IsLoadingSessionHistory && vm.RemoteSessions.Any(s => s.SessionId == uuidP1));
            if (vm.LastSessionHistoryEnrichmentTask is { } t3) await t3;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            var visibleIds = vm.FilteredSessionGroups.SelectMany(g => g.Sessions).Select(s => s.SessionId).ToArray();
            Assert.Equal([uuidP1], visibleIds);

            // 4. Cross-workspace resume: missing directory reports SessionHistoryError instead of silently loading with mismatched cwd.
            var deletedDir = Path.Combine(root, "deleted-workspace");
            var missingEntry = new AcpSessionListEntryViewModel(
                new AcpSessionInfo { SessionId = "sess-missing-dir", Title = "Deleted ws", Cwd = deletedDir },
                isCurrent: false, canDelete: false, onLoad: vm.LoadSessionByIdAsync, onDelete: _ => Task.CompletedTask);
            vm.RemoteSessions.Add(missingEntry);
            await vm.LoadSessionByIdAsync("sess-missing-dir");
            Assert.True(vm.HasSessionHistoryError);
            Assert.Contains(deletedDir, vm.SessionHistoryError);

            // Cross-workspace resume to an existing project worktree updates WorkingDirectory to match the session's cwd.
            var wtEntry = new AcpSessionListEntryViewModel(
                new AcpSessionInfo { SessionId = uuidP2, Title = "Worktree session", Cwd = dirWt },
                isCurrent: false, canDelete: false, onLoad: vm.LoadSessionByIdAsync, onDelete: _ => Task.CompletedTask);
            vm.RemoteSessions.Add(wtEntry);
            await vm.LoadSessionByIdAsync(uuidP2);
            Assert.Equal(SessionHistoryMetadataHelper.NormalizePath(dirWt), SessionHistoryMetadataHelper.NormalizePath(vm.WorkingDirectory));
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
