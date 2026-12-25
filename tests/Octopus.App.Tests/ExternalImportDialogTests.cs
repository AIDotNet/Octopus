using System.Text;
using System.Text.Json;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Import;
using Octopus.App.Services;
using Octopus.Core.Import;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Runtime.Import;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExternalImportDialogTests
{
    [Fact]
    public void AwAppHost_RegistersExternalImportService_AndDialogDetectsScansAndImportsOrcaBots()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var orcaRoot = Path.Combine(session.Paths.Root, "orca");
        var orcaBotsRoot = Path.Combine(session.Paths.Root, ".orca", "bots");
        var repoPath = Path.Combine(session.Paths.Root, "code", "demo-repo");
        var botHome = Path.Combine(orcaBotsRoot, "helper-bot");
        Directory.CreateDirectory(repoPath);
        Directory.CreateDirectory(botHome);
        File.WriteAllText(Path.Combine(botHome, "SOUL.md"), "# Helper Soul\nBe concise.\n");
        File.WriteAllText(Path.Combine(botHome, "MEMORY.md"), "# Helper Memory\nRemembers builds.\n");

        CreateMinimalOrcaFixture(orcaRoot, repoPath, botHome);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton<IExternalToolPaths>(
                    new FixedExternalToolPaths([orcaRoot], orcaBotsRoot, [])));
            };

            // Verify IExternalImportService is registered in the desktop DI graph.
            var importService = AwAppHost.TryGet<IExternalImportService>();
            Assert.NotNull(importService);

            // Mount AwExternalImportDialogView without passing ImportService explicitly so it resolves via AwAppHost.
            var dialog = new AwExternalImportDialogView
            {
                Settings = AwAppHost.Get<ISettingsStore>(),
            };
            using var handle = session.MountNode(dialog, new Size(640, 720));

            Assert.True(WaitUntil(session, () => dialog.LastScanResult is not null), "Initial Orca scan did not complete.");
            var scan = dialog.LastScanResult!;
            Assert.Equal(ExternalImportSourceKind.Orca, scan.Kind);
            Assert.Equal(orcaRoot, scan.RootPath);
            Assert.Single(scan.Projects);
            Assert.Single(scan.Bots);

            session.PumpFrames(2);
            var root = handle.Root.RootElement;
            var pathEl = FindBySlot(root, "external-import-path");
            Assert.NotNull(pathEl);
            Assert.Contains(orcaRoot, CollectText(pathEl!), StringComparison.Ordinal);
            Assert.NotNull(FindBySlot(root, "external-import-project-row"));
            Assert.NotNull(FindBySlot(root, "external-import-bot-row"));
            Assert.Contains("Helper", CollectText(root), StringComparison.Ordinal);

            // Execute import through the dialog and verify both project and bot land in Octopus stores.
            Assert.True(dialog.ConfirmImport());
            Assert.True(WaitUntil(session, () => dialog.LastImportResult is not null), "External import did not complete.");

            var result = dialog.LastImportResult!;
            Assert.Equal(1, result.ProjectsAdded);
            Assert.Equal(1, result.BotsAdded);

            var bots = AwAppHost.Get<IBotService>();
            var importedBot = Assert.Single(bots.Bots, b => string.Equals(b.Name, "Helper", StringComparison.Ordinal));
            Assert.Contains("Be concise.", File.ReadAllText(bots.Home.GetSoulPath(importedBot)), StringComparison.Ordinal);

            var projects = AwAppHost.Get<IProjectService>();
            Assert.Contains(projects.Projects, p => string.Equals(p.Name, "Demo Repo", StringComparison.Ordinal));
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    [Fact]
    public void Dialog_StopsPointerDownPropagation_SoModalScrimDoesNotDismissOnInnerClick()
    {
        using var session = AwTestApp.Fresh();
        var scrimDismissed = false;
        var dialog = new AwExternalImportDialogView
        {
            ImportService = new StubT3OnlyImportService(),
            PlatformServices = session.PlatformServices,
        };

        var scrim = new Div
        {
            OnPointerDown = _ => scrimDismissed = true,
            Children = [dialog],
        };

        using var handle = session.MountNode(scrim, new Size(640, 720));
        Assert.True(WaitUntil(session, () => dialog.LastScanResult is not null));
        session.PumpFrames(2);

        // When no SourceKind/SourceName is passed and only T3 Code is detected, auto-select T3 Code.
        Assert.Equal(ExternalImportSourceKinds.T3Code, dialog.EffectiveSourceId);

        var dialogEl = FindBySlot(handle.Root.RootElement, "external-import-dialog");
        Assert.NotNull(dialogEl);

        ClickElement(handle, dialogEl!);
        session.PumpFrames(2);

        Assert.False(scrimDismissed);
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var point = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static bool WaitUntil(AwTestSession session, Func<bool> condition, int maxAttempts = 200)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            session.PumpFrames(2);
            if (condition())
            {
                return true;
            }

            Thread.Sleep(15);
        }

        return condition();
    }

    private static void CreateMinimalOrcaFixture(string orcaRoot, string repoPath, string botHome)
    {
        var profileDir = Path.Combine(orcaRoot, "profiles", "local-default");
        Directory.CreateDirectory(profileDir);

        File.WriteAllText(
            Path.Combine(orcaRoot, "orca-profile-index.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                activeProfileId = "local-default",
                profiles = new[] { new { id = "local-default", name = "Personal", kind = "local" } },
            }));

        var dbPath = Path.Combine(profileDir, "profile-state.db");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE profile_state_documents (
                    domain TEXT PRIMARY KEY,
                    payload TEXT NOT NULL,
                    domain_version INTEGER NOT NULL,
                    revision INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    content_hash TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }

        InsertDoc(conn, "repos", JsonSerializer.Serialize(new[]
        {
            new { id = "repo-1", path = repoPath, displayName = "Demo Repo", badgeColor = "#10B981" },
        }));
        InsertDoc(conn, "folderWorkspaces", JsonSerializer.Serialize(new[]
        {
            new { id = "fw-bot", name = "Helper", folderPath = botHome, isArchived = false },
        }));
        InsertDoc(conn, "bots", JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "bot-1",
                name = "Helper",
                hostId = "local",
                folder = "helper-bot",
                folderWorkspaceId = "fw-bot",
                agent = "claude",
                paused = false,
                launch = new { model = "claude-sonnet-4-5" },
                notifications = new { needsPermission = true, taskComplete = true, couldNotFinish = true },
            },
        }));
    }

    private static void InsertDoc(SqliteConnection conn, string domain, string payload)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO profile_state_documents (domain, payload, domain_version, revision, updated_at, content_hash)
            VALUES ($domain, $payload, 1, 1, 1, 'hash')
            """;
        cmd.Parameters.AddWithValue("$domain", domain);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(element.TextContent))
        {
            sb.Append(element.TextContent).Append(' ');
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }

    private sealed class StubT3OnlyImportService : IExternalImportService
    {
        public IReadOnlyList<ExternalImportDetection> DetectAll() =>
        [
            new(ExternalImportSourceKind.Orca, "Orca", false, null, []),
            new(ExternalImportSourceKind.T3Code, "T3 Code", true, "/tmp/t3", [new("default", "Default", true, "/tmp/t3/statev2.sqlite")]),
        ];

        public ExternalImportDetection Detect(ExternalImportSourceKind kind, string? customRootPath = null) =>
            DetectAll().First(d => d.Kind == kind);

        public Task<ExternalImportScanResult> ScanAsync(
            ExternalImportSourceKind kind,
            string? customRootPath = null,
            string? profileId = null,
            int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExternalImportScanResult(
                kind,
                "/tmp/t3",
                "default",
                [new("default", "Default", true, "/tmp/t3/statev2.sqlite")],
                [],
                [],
                [],
                null,
                [],
                sessionMaxAgeDays));

        public Task<ExternalImportResult> ExecuteAsync(
            ExternalImportScanResult scan,
            ExternalImportSelection? selection = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExternalImportResult(scan.Kind, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []));
    }
}
