using Octopus.App.Bots;
using Octopus.Core.Bots;
using Octopus.Host;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudDataMigrationTests
{
    [Fact]
    public void ResolvePaths_separates_persistent_user_data_machine_identity_and_ephemeral_cache()
    {
        var tempHome = Directory.CreateTempSubdirectory("octopus-cloud-home-");
        try
        {
            var legacyOptions = new CloudHostOptions
            {
                MachineId = "mch_abc123",
                DataDirectory = CloudDataMigration.EphemeralContainerStateRoot,
            };
            var resolved = CloudDataMigration.ResolvePaths(legacyOptions, tempHome.FullName);

            var expectedData = Path.GetFullPath(Path.Combine(tempHome.FullName, ".octopus"));
            Assert.Equal(expectedData, resolved.DataDirectory);
            Assert.Equal(Path.Combine(CloudDataMigration.EphemeralContainerStateRoot, "cache"), resolved.CacheDirectory);
            Assert.Equal(Path.Combine(expectedData, "machines", "mch_abc123", "remote"), resolved.RemoteDirectory);
            Assert.Equal(CloudDataMigration.EphemeralContainerStateRoot, resolved.LegacyContainerDataDirectory);

            // A new machine reusing the same home volume gets a distinct remote identity folder.
            var nextMachine = CloudDataMigration.ResolvePaths(
                new CloudHostOptions
                {
                    MachineId = "mch_xyz789",
                    DataDirectory = expectedData,
                    StateDirectory = CloudDataMigration.EphemeralContainerStateRoot,
                },
                tempHome.FullName);
            Assert.Equal(expectedData, nextMachine.DataDirectory);
            Assert.Equal(Path.Combine(expectedData, "machines", "mch_xyz789", "remote"), nextMachine.RemoteDirectory);
            Assert.NotEqual(resolved.RemoteDirectory, nextMachine.RemoteDirectory);
        }
        finally
        {
            tempHome.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MigrateLegacyData_copies_bots_secrets_and_device_key_without_overwriting_existing()
    {
        var tempRoot = Directory.CreateTempSubdirectory("octopus-cloud-mig-");
        try
        {
            var legacyDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "legacy")).FullName;
            var dataDir = Path.Combine(tempRoot.FullName, "home", ".octopus");
            var remoteDir = Path.Combine(dataDir, "machines", "mch_1", "remote");

            Directory.CreateDirectory(Path.Combine(legacyDir, "remote"));
            Directory.CreateDirectory(Path.Combine(legacyDir, "bot-channels"));
            File.WriteAllText(Path.Combine(legacyDir, "bots.json"), "{\"bots\":[{\"id\":\"b1\"}]}");
            File.WriteAllText(Path.Combine(legacyDir, "secrets.json"), "{\"migrated\":true}");
            File.WriteAllText(Path.Combine(legacyDir, "bot-channels", "ch1.json"), "{\"ok\":1}");
            File.WriteAllText(Path.Combine(legacyDir, "remote", "device.key"), "legacy-device-key");
            File.WriteAllText(Path.Combine(legacyDir, "remote", "relay.session"), "legacy-relay-session");

            // Pre-existing newer file in dataDir must NOT be overwritten.
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dataDir, "settings.json"), "{\"keep\":\"newer\"}");
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"keep\":\"older\"}");

            var resolved = new CloudDataMigration.ResolvedCloudPaths(
                dataDir,
                Path.Combine(legacyDir, "cache"),
                remoteDir,
                legacyDir,
                legacyDir);

            var migrated = CloudDataMigration.MigrateLegacyDataIfNeeded(resolved);

            Assert.True(migrated >= 5);
            Assert.Equal("{\"bots\":[{\"id\":\"b1\"}]}", File.ReadAllText(Path.Combine(dataDir, "bots.json")));
            Assert.Equal("{\"keep\":\"newer\"}", File.ReadAllText(Path.Combine(dataDir, "settings.json")));
            Assert.Equal("{\"ok\":1}", File.ReadAllText(Path.Combine(dataDir, "bot-channels", "ch1.json")));
            Assert.Equal("legacy-device-key", File.ReadAllText(Path.Combine(remoteDir, "device.key")));

            // CloudSecretStore reads device-key from RemoteDirectory while keeping other secrets in DataDirectory.
            var paths = new CloudAppPaths(dataDir, resolved.CacheDirectory, remoteDir);
            var store = new CloudSecretStore(paths);
            Assert.Equal("legacy-device-key", await store.GetAsync("Octopus/remote", "device-key", TestContext.Current.CancellationToken));
            await store.SetAsync("Octopus/provider", "openai", "sk-test", TestContext.Current.CancellationToken);
            Assert.True(File.Exists(Path.Combine(dataDir, "secrets.json")));
            Assert.Equal("sk-test", await store.GetAsync("Octopus/provider", "openai", TestContext.Current.CancellationToken));
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void RecoverOrphanedBotHomes_restores_missing_bots_from_disk_manifests_without_duplicates()
    {
        var tempHome = Directory.CreateTempSubdirectory("octopus-bot-recover-");
        try
        {
            var manager = new BotHomeManager(new BotRootOptions(tempHome.FullName));
            var existingBot = new BotDefinition
            {
                Id = "bot-existing",
                Name = "Existing Bot",
                Slug = "existing-bot",
                AgentId = "claude",
                Color = "#2563EB",
            };
            var lostBot = new BotDefinition
            {
                Id = "bot-lost",
                Name = "Ops Assistant",
                Slug = "ops-assistant",
                AgentId = "codex",
                Model = "gpt-5",
                Color = "#10B981",
                HomeChatId = "chat-home-1",
            };
            manager.EnsureHome(existingBot);
            manager.EnsureHome(lostBot);

            var store = new InMemoryBotStore(new BotsDocument { Bots = [existingBot] });

            var recovered = CloudDataMigration.RecoverOrphanedBotHomes(store, manager, registryFileExisted: false);

            Assert.Equal(1, recovered);
            Assert.Equal(2, store.Current.Bots.Count);
            var restored = Assert.Single(store.Current.Bots, b => b.Id == "bot-lost");
            Assert.Equal("Ops Assistant", restored.Name);
            Assert.Equal("ops-assistant", restored.Slug);
            Assert.Equal("codex", restored.AgentId);
            Assert.Equal("gpt-5", restored.Model);
            Assert.Equal("#10B981", restored.Color);

            // Second run is idempotent.
            Assert.Equal(0, CloudDataMigration.RecoverOrphanedBotHomes(store, manager, registryFileExisted: false));
        }
        finally
        {
            tempHome.Delete(recursive: true);
        }
    }

    [Fact]
    public void RecoverOrphanedBotHomes_skips_recovery_when_registry_file_exists()
    {
        var tempHome = Directory.CreateTempSubdirectory("octopus-bot-recover-gate-");
        try
        {
            var manager = new BotHomeManager(new BotRootOptions(tempHome.FullName));
            var deletedBot = new BotDefinition
            {
                Id = "bot-deleted",
                Name = "Deleted Bot",
                Slug = "deleted-bot",
                AgentId = "claude",
                Color = "#2563EB",
            };
            manager.EnsureHome(deletedBot);

            var store = new InMemoryBotStore(new BotsDocument());

            // The registry file survives: a missing entry is a deliberate user deletion, not a lost registry (#394).
            Assert.Equal(0, CloudDataMigration.RecoverOrphanedBotHomes(store, manager, registryFileExisted: true));
            Assert.Empty(store.Current.Bots);
        }
        finally
        {
            tempHome.Delete(recursive: true);
        }
    }

    [Fact]
    public void Deleted_bot_without_manifest_is_not_resurrected_even_when_registry_is_lost()
    {
        var tempHome = Directory.CreateTempSubdirectory("octopus-bot-recover-tombstone-");
        try
        {
            var manager = new BotHomeManager(new BotRootOptions(tempHome.FullName));
            var deletedBot = new BotDefinition
            {
                Id = "bot-deleted",
                Name = "Deleted Bot",
                Slug = "deleted-bot",
                AgentId = "claude",
                Color = "#2563EB",
            };
            manager.EnsureHome(deletedBot);
            Assert.True(File.Exists(manager.GetManifestPath(deletedBot)));

            manager.DeleteManifest(deletedBot);
            Assert.False(File.Exists(manager.GetManifestPath(deletedBot)));

            // Even a genuine registry loss must not resurrect the bot: its manifest mirror was removed at deletion.
            var store = new InMemoryBotStore(new BotsDocument());
            Assert.Equal(0, CloudDataMigration.RecoverOrphanedBotHomes(store, manager, registryFileExisted: false));
            Assert.Empty(store.Current.Bots);
        }
        finally
        {
            tempHome.Delete(recursive: true);
        }
    }
}
