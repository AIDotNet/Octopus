using AwAUI;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Settings.General;
using Octopus.Core.Common;
using Octopus.FileSystem;
using Octopus.Platform;
using StreamMark.AwAUI.Images;
using Xunit;

namespace Octopus.App.Tests;

public sealed class MarkdownImageCacheTests : IDisposable
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-img-cache-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Usage_excludes_non_image_cache_subdirectories_and_clear_preserves_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new FixedAppPaths(_root);
        var settings = new InMemoryTestSettingsStore();

        var adapterFile = SeedFile(Path.Combine(paths.CacheDirectory, "acp-adapters", "codex", "bundle.js"), 128 * 1024);
        var updateFile = SeedFile(Path.Combine(paths.CacheDirectory, "updates", "octopus-setup.exe"), 256 * 1024);
        var webviewFile = SeedFile(Path.Combine(paths.CacheDirectory, "webview2", "EBWebView", "cache.dat"), 256 * 1024);
        var providerFile = SeedFile(Path.Combine(paths.CacheDirectory, "provider-homes", "codex", "auth.json"), 4 * 1024);

        var imageFile = SeedFile(Path.Combine(paths.CacheDirectory, MarkdownImageCacheService.MarkdownImagesFolderName, "sample.bin"), 10 * 1024);
        var remoteFile = SeedFile(Path.Combine(paths.CacheDirectory, MarkdownImageCacheService.RemoteFilesFolderName, "abc123", "README.md"), 8 * 1024);

        using var cache = new MarkdownImageCacheService(paths, settings);
        var usage = await cache.GetUsageAsync(ct);

        Assert.Equal(10 * 1024, usage.MarkdownImageDiskBytes);
        Assert.Equal(8 * 1024, usage.RemoteFileDiskBytes);
        Assert.Equal(18 * 1024, usage.TotalDiskBytes);

        await cache.ClearCacheAsync(ct);
        var afterClear = await cache.GetUsageAsync(ct);

        Assert.Equal(0, afterClear.MarkdownImageDiskBytes);
        Assert.Equal(0, afterClear.RemoteFileDiskBytes);
        Assert.Equal(0, afterClear.TotalDiskBytes);
        Assert.Equal(0, afterClear.MemoryBytes);

        Assert.False(File.Exists(imageFile));
        Assert.False(File.Exists(remoteFile));
        Assert.True(File.Exists(adapterFile));
        Assert.True(File.Exists(updateFile));
        Assert.True(File.Exists(webviewFile));
        Assert.True(File.Exists(providerFile));
    }

    [Fact]
    public async Task Trimming_evicts_oldest_entries_by_lru_and_set_max_updates_persisted_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new FixedAppPaths(_root);
        var settings = new InMemoryTestSettingsStore();

        var remoteDir = Path.Combine(paths.CacheDirectory, MarkdownImageCacheService.RemoteFilesFolderName, "hash1");
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var oldestRemote = SeedFile(Path.Combine(remoteDir, "01-oldest.txt"), 6 * 1024, baseTime);
        var middleRemote = SeedFile(Path.Combine(remoteDir, "02-middle.txt"), 6 * 1024, baseTime.AddMinutes(1));
        var newestRemote = SeedFile(Path.Combine(remoteDir, "03-newest.txt"), 6 * 1024, baseTime.AddMinutes(2));

        // Load two real remote images through the pipeline so ImageDiskCache writes genuine entries.
        var paddedPng = BuildPaddedPng(OneByOnePng, 8 * 1024);
        var handler = new StaticImageHttpHandler(paddedPng);
        using var cache = new MarkdownImageCacheService(paths, settings, httpHandler: handler);

        using (var first = await cache.Images.LoadAsync("https://cache.test/first.png", decodeWidth: 64, ct))
        {
            Assert.Equal(ImageLoadStatus.Loaded, first.Status);
        }

        using (var second = await cache.Images.LoadAsync("https://cache.test/second.png", decodeWidth: 64, ct))
        {
            Assert.Equal(ImageLoadStatus.Loaded, second.Status);
        }

        var before = await cache.GetUsageAsync(ct);
        Assert.True(before.MarkdownImageDiskBytes >= 16 * 1024);
        Assert.Equal(18 * 1024, before.RemoteFileDiskBytes);

        // Trim combined cache so remote files must evict oldest first while keeping the newest two (12 KiB).
        var capBytes = before.MarkdownImageDiskBytes + 12 * 1024;
        await cache.TrimToBytesAsync(capBytes, ct);

        var afterRemoteTrim = await cache.GetUsageAsync(ct);
        Assert.True(afterRemoteTrim.TotalDiskBytes <= capBytes);
        Assert.False(File.Exists(oldestRemote));
        Assert.True(File.Exists(middleRemote));
        Assert.True(File.Exists(newestRemote));

        // Trim aggressively below a single image entry -> both markdown-images and remote caches shrink within cap.
        var tightCap = 10 * 1024L;
        await cache.TrimToBytesAsync(tightCap, ct);

        var afterTightTrim = await cache.GetUsageAsync(ct);
        Assert.True(afterTightTrim.TotalDiskBytes <= tightCap);
        Assert.True(afterTightTrim.MarkdownImageDiskBytes < before.MarkdownImageDiskBytes);

        await cache.SetMaxDiskCacheMbAsync(256, ct);
        Assert.Equal(256, settings.Current.Cache.ImageCacheMaxMb);
        Assert.Equal(256L * 1024 * 1024, cache.MaxDiskBytes);
    }

    [Fact]
    public async Task Remote_images_cache_to_disk_for_offline_reuse_and_remote_pipeline_blocks_local_files()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new FixedAppPaths(_root);
        var settings = new InMemoryTestSettingsStore();
        var remoteTree = new StubRemoteTree(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/repo/app/assets/arch.png"] = OneByOnePng,
        });

        var localDir = Path.Combine(_root, "local-project");
        var localPng = SeedFile(Path.Combine(localDir, "local.png"), OneByOnePng);
        AwMarkdownImages.AllowDirectory(localDir);

        var remoteUri = RemoteMarkdownImageUri.BuildHostUri("host-mac-studio", "/repo/app/assets/arch.png")!;
        var localUri = new Uri(localPng).AbsoluteUri;

        using (var cache1 = new MarkdownImageCacheService(paths, settings))
        {
            cache1.RegisterRemoteTree("host-mac-studio", remoteTree);

            using var r1 = await cache1.Images.LoadAsync(remoteUri, decodeWidth: 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, r1.Status);
            Assert.Equal(1, remoteTree.ReadCount);

            // Second read hits L1 memory cache (0 extra remote reads).
            using var r2 = await cache1.Images.LoadAsync(remoteUri, decodeWidth: 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, r2.Status);
            Assert.Equal(1, remoteTree.ReadCount);

            var usage = await cache1.GetUsageAsync(ct);
            Assert.True(usage.MarkdownImageDiskBytes > 0);
            Assert.True(usage.MemoryBytes > 0);

            // RemoteImages must block local file:// URLs even for allowed local directories.
            using var blocked = await cache1.RemoteImages.LoadAsync(localUri, decodeWidth: 64, ct);
            Assert.Equal(ImageLoadStatus.Blocked, blocked.Status);
        }

        // Simulated restart with offline host: served from L2 disk cache with 0 remote reads.
        remoteTree.Offline = true;
        using (var cache2 = new MarkdownImageCacheService(paths, settings))
        {
            cache2.RegisterRemoteTree("host-mac-studio", remoteTree);
            using var r3 = await cache2.Images.LoadAsync(remoteUri, decodeWidth: 64, ct);
            Assert.Equal(ImageLoadStatus.Loaded, r3.Status);
            Assert.Equal(1, remoteTree.ReadCount);
        }
    }

    [Fact]
    public void General_settings_page_reports_managed_cache_breakdown_updates_limit_and_preserves_other_caches()
    {
        using var session = AwTestApp.Fresh();
        var paths = session.Paths;
        var settings = session.Settings;

        var webviewFile = SeedFile(Path.Combine(paths.CacheDirectory, "webview2", "blob.bin"), 300 * 1024);
        var imageFile = SeedFile(Path.Combine(paths.CacheDirectory, MarkdownImageCacheService.MarkdownImagesFolderName, "img.bin"), 12 * 1024);
        var remoteFile = SeedFile(Path.Combine(paths.CacheDirectory, MarkdownImageCacheService.RemoteFilesFolderName, "h1", "doc.md"), 6 * 1024);

        using var cache = new MarkdownImageCacheService(paths, settings);
        var general = new AwGeneralPageView
        {
            Settings = settings,
            ImageCache = cache,
            AppPaths = paths,
        };

        using var mounted = session.MountNode(general, new Size(920, 720));

        // Wait synchronously on the headless UI thread while the async usage measurement posts back.
        Assert.True(PumpUntilWallClock(session, () => general.CacheImageDiskBytes == 12 * 1024 && general.CacheRemoteFileDiskBytes == 6 * 1024));
        Assert.Equal(18 * 1024, general.CacheDiskBytes);

        // Update cache limit through General Settings -> persists and updates cache service cap.
        general.SetImageCacheMaxMb("256");
        Assert.True(PumpUntilWallClock(session, () => settings.Current.Cache.ImageCacheMaxMb == 256 && cache.MaxDiskBytes == 256L * 1024 * 1024));

        // Clear cache -> deletes managed markdown-images and remote caches while keeping webview2 intact.
        var clearTask = general.ClearCacheAsync(TestContext.Current.CancellationToken);
        Assert.True(PumpUntilWallClock(session, () => clearTask.IsCompleted && general.CacheDiskBytes == 0));
        Assert.True(clearTask.IsCompletedSuccessfully);

        Assert.False(File.Exists(imageFile));
        Assert.False(File.Exists(remoteFile));
        Assert.True(File.Exists(webviewFile));
    }

    private static bool PumpUntilWallClock(AwTestSession session, Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            session.PumpFrames(1);
            if (condition())
            {
                return true;
            }

            Thread.Sleep(5);
        }

        session.PumpFrames(2);
        return condition();
    }

    private static string SeedFile(string path, int byteLength, DateTime? timestampUtc = null)
    {
        var data = new byte[byteLength];
        Array.Fill(data, (byte)0x5A);
        return SeedFile(path, data, timestampUtc);
    }

    private static string SeedFile(string path, byte[] data, DateTime? timestampUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        if (timestampUtc is { } ts)
        {
            File.SetLastWriteTimeUtc(path, ts);
            File.SetLastAccessTimeUtc(path, ts);
        }

        return path;
    }

    private static byte[] BuildPaddedPng(byte[] validPng, int targetLength)
    {
        var padded = new byte[Math.Max(validPng.Length, targetLength)];
        Buffer.BlockCopy(validPng, 0, padded, 0, validPng.Length);
        return padded;
    }

    private sealed class StaticImageHttpHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(response);
        }
    }

    private sealed class StubRemoteTree(Dictionary<string, byte[]> files) : IRemoteFileTree
    {
        private int _reads;

        public int ReadCount => Volatile.Read(ref _reads);

        public bool Offline { get; set; }

        public string? Status => null;

        public event EventHandler<string?>? StatusChanged { add { } remove { } }

        public bool IsBusy => false;

        public event EventHandler<bool>? BusyChanged { add { } remove { } }

        public IReadOnlyList<FileEntry> List(string directory) => [];

        public IDisposable Watch(string root, Action<string> onChanged) => EmptyDisposable.Instance;

        public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce) => EmptyDisposable.Instance;

        public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;

        public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce) => EmptyDisposable.Instance;

        public Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(path);

        public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(files.ContainsKey(path));

        public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            if (Offline)
            {
                throw new IOException("host offline");
            }

            if (!files.TryGetValue(path, out var data))
            {
                throw new IOException("not found");
            }

            return Task.FromResult(data);
        }

        public Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
