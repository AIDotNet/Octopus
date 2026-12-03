using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Host;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.App.Tests;

public class CloudHostUpdaterTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static (byte[] Bytes, string Sha256) CreateRuntimeTarGz(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var data = Encoding.UTF8.GetBytes(content);
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data, writable: false),
                };
                writer.WriteEntry(entry);
            }
        }

        var bytes = ms.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha);
    }

    [Fact]
    public async Task ApplyUpdate_StagesVerifiesFlipsSymlinkAndRequestsHotReload()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-test-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, sha) = CreateRuntimeTarGz(
                ("octopus-host", "#!/bin/sh\necho new-host\n"),
                ("octopus-signal", "#!/bin/sh\necho new-signal\n"));

            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true,
                baseImageVersionOverride: "2026.12.04");

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", sha, archiveBytes.Length),
                CancellationToken.None);

            Assert.True(hotReloadCalled);
            Assert.True(updater.HotReloadRequested);
            Assert.Contains(statuses, s => s.State == "downloading" && s.Version == "1.0.3020");
            Assert.Contains(statuses, s => s.State == "restarting" && s.Version == "1.0.3020");

            var currentLink = Path.Combine(tempRoot, "current");
            Assert.True(Directory.Exists(currentLink));
            Assert.True(File.Exists(Path.Combine(currentLink, "octopus-host")));
            Assert.Equal("1.0.3020", File.ReadAllText(Path.Combine(currentLink, "version.txt")).Trim());
            Assert.True(File.Exists(Path.Combine(tempRoot, "pending-validation")));

            // Confirming boot health clears pending-validation sentinel.
            updater.MarkBootHealthy();
            Assert.False(File.Exists(Path.Combine(tempRoot, "pending-validation")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyUpdate_RejectsChecksumMismatchWithoutRestarting()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-badsha-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, _) = CreateRuntimeTarGz(("octopus-host", "payload"));
            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true);

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", new string('0', 64)),
                CancellationToken.None);

            Assert.False(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "failed" && s.Error == "sha256_mismatch");
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "current")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ApplyUpdate_RejectsPathTraversalInArchive()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octo-updater-traversal-{Guid.NewGuid():N}");
        try
        {
            var (archiveBytes, sha) = CreateRuntimeTarGz(("../escaped.txt", "pwned"));
            var statuses = new List<(string State, string? Version, string? Error)>();
            var hotReloadCalled = false;
            using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            }));

            using var updater = new CloudHostUpdater(
                runtimeDir: tempRoot,
                relayUrl: "https://octoterm.si",
                reportStatus: (state, ver, err, _) =>
                {
                    statuses.Add((state, ver, err));
                    return Task.CompletedTask;
                },
                requestHotReload: () => hotReloadCalled = true,
                httpClient: http,
                currentVersionOverride: "1.0.3016",
                hotUpdateSupportedOverride: true);

            await updater.ApplyUpdateAsync(
                new RelayHostUpdateRequest("1.0.3020", "https://octoterm.si/releases/download/v1.0.3020/Octopus-Host-1.0.3020-linux-x64.tar.gz", sha),
                CancellationToken.None);

            Assert.False(hotReloadCalled);
            Assert.Contains(statuses, s => s.State == "failed" && (s.Error?.Contains("escapes", StringComparison.OrdinalIgnoreCase) ?? false));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
