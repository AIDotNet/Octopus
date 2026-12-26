using System.IO.Compression;
using System.Text;
using Octopus.Core.Updates;
using Octopus.Storage;

namespace Octopus.Updates.Tests;

public sealed class CliUpdateServiceTests : IDisposable
{
    private readonly TestKey _key = new();
    private readonly FakeHttp _http = new();
    private readonly FakeReleases _releases;
    private readonly TempPaths _paths = new();
    private readonly InMemorySettingsStore _settings = new();

    public CliUpdateServiceTests() => _releases = new FakeReleases(_http, _key);

    public void Dispose()
    {
        _paths.Dispose();
        _key.Dispose();
    }

    [Theory]
    [InlineData("octopus 1.0.3063", "1.0.3063")]
    [InlineData("Octopus CLI v1.1.1000-preview.16+1e8db679\n", "1.1.1000-preview.16")]
    [InlineData("2.0.2", "2.0.2")]
    public void ParseCliVersionOutput_extracts_valid_semver(string output, string expected)
    {
        var parsed = CliUpdateService.ParseCliVersionOutput(output);
        Assert.NotNull(parsed);
        Assert.Equal(expected, parsed.ToString());
    }

    [Fact]
    public void ParseCliVersionOutput_returns_null_for_non_version_output()
    {
        Assert.Null(CliUpdateService.ParseCliVersionOutput("not an octopus binary"));
        Assert.Null(CliUpdateService.ParseCliVersionOutput(""));
    }

    [Fact]
    public async Task CheckAsync_reports_not_installed_when_no_cli_binary_exists()
    {
        var ct = TestContext.Current.CancellationToken;
        using var service = CreateService("2.0.2", locateBinary: () => null, probeVersion: (_, _) => Task.FromResult<AppVersion?>(null));

        var snap = await service.CheckAsync(ct);

        Assert.Equal(CliUpdateStatus.NotInstalled, snap.Status);
        Assert.False(snap.CanUpgrade);
    }

    [Fact]
    public async Task CheckAsync_never_downgrades_when_cli_is_newer_than_desktop_and_feed()
    {
        var ct = TestContext.Current.CancellationToken;
        var binaryPath = CreateDummyCliBinary("old-cli");
        var target = CliUpdateService.ResolveCliTarget();
        _releases.Add("2.0.2", target: target, package: CreateCliZip("new-2.0.2"));

        using var service = CreateService(
            "2.0.2",
            locateBinary: () => binaryPath,
            probeVersion: (_, _) => Task.FromResult<AppVersion?>(new AppVersion(2, 1, 0)));

        var snap = await service.CheckAsync(ct);

        Assert.Equal(CliUpdateStatus.UpToDate, snap.Status);
        Assert.True(snap.IsNewerThanDesktop);
        Assert.False(snap.CanUpgrade);
    }

    [Fact]
    public async Task UpgradeAsync_verifies_signature_and_sha256_extracts_and_replaces_cli_binary()
    {
        var ct = TestContext.Current.CancellationToken;
        var binaryPath = CreateDummyCliBinary("OLD_CLI_1.0.3063");
        var target = CliUpdateService.ResolveCliTarget();
        _releases.Add("2.0.2", target: target, package: CreateCliZip("NEW_CLI_2.0.2"));

        using var service = CreateService(
            "2.0.2",
            locateBinary: () => binaryPath,
            probeVersion: async (path, token) =>
            {
                var content = await File.ReadAllTextAsync(path, token);
                return content.Contains("NEW_CLI_2.0.2", StringComparison.Ordinal)
                    ? new AppVersion(2, 0, 2)
                    : new AppVersion(1, 0, 3063);
            });

        var check = await service.CheckAsync(ct);
        Assert.Equal(CliUpdateStatus.Available, check.Status);
        Assert.True(check.CanUpgrade);
        Assert.Equal("1.0.3063", check.InstalledVersion?.ToString());
        Assert.Equal("2.0.2", check.TargetVersion?.ToString());

        var upgraded = await service.UpgradeAsync(ct);
        Assert.Equal(CliUpdateStatus.Updated, upgraded.Status);
        Assert.Equal("2.0.2", upgraded.InstalledVersion?.ToString());
        Assert.Equal("NEW_CLI_2.0.2", await File.ReadAllTextAsync(binaryPath, ct));
        Assert.True(File.Exists(binaryPath + ".prev"));
    }

    [Fact]
    public async Task UpgradeAsync_keeps_existing_cli_when_downloaded_archive_lacks_executable()
    {
        var ct = TestContext.Current.CancellationToken;
        var binaryPath = CreateDummyCliBinary("WORKING_CLI_1.0.3063");
        var target = CliUpdateService.ResolveCliTarget();

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("README.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("missing cli exe");
        }

        _releases.Add("2.0.2", target: target, package: ms.ToArray());

        using var service = CreateService(
            "2.0.2",
            locateBinary: () => binaryPath,
            probeVersion: (_, _) => Task.FromResult<AppVersion?>(new AppVersion(1, 0, 3063)));

        var upgraded = await service.UpgradeAsync(ct);

        Assert.Equal(CliUpdateStatus.Failed, upgraded.Status);
        Assert.Contains("did not contain", upgraded.ErrorDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("WORKING_CLI_1.0.3063", await File.ReadAllTextAsync(binaryPath, ct));
    }

    [Fact]
    public async Task TryFollowDesktopUpdateAsync_respects_AutoUpdateCliWithApp_setting()
    {
        var ct = TestContext.Current.CancellationToken;
        var binaryPath = CreateDummyCliBinary("OLD_CLI_1.0.3063");
        var target = CliUpdateService.ResolveCliTarget();
        _releases.Add("2.0.2", target: target, package: CreateCliZip("NEW_CLI_2.0.2"));

        using var service = CreateService(
            "2.0.2",
            locateBinary: () => binaryPath,
            probeVersion: async (path, token) =>
            {
                var content = await File.ReadAllTextAsync(path, token);
                return content.Contains("NEW_CLI_2.0.2", StringComparison.Ordinal)
                    ? new AppVersion(2, 0, 2)
                    : new AppVersion(1, 0, 3063);
            });

        _settings.Update(s => s.Updates.AutoUpdateCliWithApp = false);
        Assert.Null(await service.TryFollowDesktopUpdateAsync(ct));
        Assert.Equal("OLD_CLI_1.0.3063", await File.ReadAllTextAsync(binaryPath, ct));

        _settings.Update(s => s.Updates.AutoUpdateCliWithApp = true);
        var followed = await service.TryFollowDesktopUpdateAsync(ct);
        Assert.NotNull(followed);
        Assert.Equal(CliUpdateStatus.Updated, followed.Status);
        Assert.Equal("NEW_CLI_2.0.2", await File.ReadAllTextAsync(binaryPath, ct));
    }

    private CliUpdateService CreateService(
        string desktopVersion,
        Func<string?> locateBinary,
        Func<string, CancellationToken, Task<AppVersion?>> probeVersion)
    {
        var http = new HttpClient(_http);
        return new CliUpdateService(
            new UpdateOptions
            {
                CurrentVersion = AppVersion.TryParse(desktopVersion, out var v) ? v : null,
                IsDevelopment = false,
            },
            _settings,
            new GitHubReleasesFeed(http, new ManifestVerifier([_key.PublicKey]), FakeReleases.ListUrl),
            new UpdateDownloader(http),
            locateBinary: locateBinary,
            probeVersion: probeVersion);
    }

    private string CreateDummyCliBinary(string content)
    {
        var binDir = Directory.CreateDirectory(Path.Combine(_paths.DataDirectory, "cli-bin")).FullName;
        var exeName = OperatingSystem.IsWindows() ? "octopus.exe" : "octopus";
        var path = Path.Combine(binDir, exeName);
        File.WriteAllText(path, content);
        return path;
    }

    private static byte[] CreateCliZip(string binaryContent)
    {
        var exeName = OperatingSystem.IsWindows() ? "octopus.exe" : "octopus";
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(exeName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(binaryContent);
        }

        return ms.ToArray();
    }
}
