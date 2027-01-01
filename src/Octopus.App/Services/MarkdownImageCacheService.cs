using System.Collections.Concurrent;
using System.Security.Cryptography;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Ssh;
using Octopus.Storage;
using StreamMark.AwAUI.Images;

namespace Octopus.App.Services;

/// <summary>Snapshot of Desktop disk and memory cache usage displayed in Settings.</summary>
public sealed record DesktopCacheUsage(
    long MarkdownImageDiskBytes,
    long RemoteFileDiskBytes,
    long MemoryBytes,
    long MaxDiskBytes)
{
    public long TotalDiskBytes => MarkdownImageDiskBytes + RemoteFileDiskBytes;
}

/// <summary>
/// Desktop-wide Markdown &amp; cross-machine image cache built on StreamMark's two-tier <see cref="ImagePipeline"/>:
/// 96 MB L1 decoded bitmap memory cache + persistent L2 disk cache (with disk thumbnails) under
/// <c>{CacheDirectory}/markdown-images</c>, plus LRU-bounded management of cached remote file copies under
/// <c>{CacheDirectory}/remote</c>. Other folders in <see cref="IAppPaths.CacheDirectory"/> (such as
/// <c>acp-adapters</c>, <c>updates</c>, <c>webview2</c>, or <c>provider-homes</c>) are never counted or deleted here.
/// </summary>
public sealed class MarkdownImageCacheService : IDisposable
{
    /// <summary>Subdirectory under <see cref="IAppPaths.CacheDirectory"/> storing cached Markdown images.</summary>
    public const string MarkdownImagesFolderName = "markdown-images";

    /// <summary>Subdirectory under <see cref="IAppPaths.CacheDirectory"/> storing cached cross-machine file copies.</summary>
    public const string RemoteFilesFolderName = "remote";

    /// <summary>Desktop decoded bitmap RAM budget (96 MB).</summary>
    public const long DesktopMemoryBudgetBytes = 96L * 1024 * 1024;

    private static readonly TimeSpan RemoteImageFreshness = TimeSpan.FromDays(7);
    private const long DiskTrimCooldownMs = 30_000;
    private const long MinTrimWriteThresholdBytes = 512L * 1024;
    private const long MaxTrimWriteThresholdBytes = 16L * 1024 * 1024;

    private readonly ISettingsStore _settings;
    private readonly RemoteProjectAccess? _remoteAccess;
    private readonly DesktopRemoteImageFetcher _remoteFetcher;
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private long _maxDiskBytes;
    private long _bytesWrittenSinceTrim;
    private long _lastDiskTrimTick;
    private int _diskTrimRunning;
    private int _disposed;

    public MarkdownImageCacheService(
        IAppPaths paths,
        ISettingsStore settings,
        RemoteProjectAccess? remoteAccess = null,
        HttpMessageHandler? httpHandler = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);

        _settings = settings;
        _remoteAccess = remoteAccess;

        var initialMaxMb = ClampMaxMb(settings.Current.Cache.ImageCacheMaxMb);
        _maxDiskBytes = initialMaxMb * 1024L * 1024;
        DiskCacheDirectory = ResolveSubdirectory(paths.CacheDirectory, MarkdownImagesFolderName);
        RemoteFilesCacheDirectory = ResolveSubdirectory(paths.CacheDirectory, RemoteFilesFolderName);

        _remoteFetcher = new DesktopRemoteImageFetcher(remoteAccess, bytes => EnforceDiskLimitIfNeededAsync(bytes));

        var basePolicy = ImagePolicy.Default with
        {
            AutoLoad = true,
            AutoLoadHttps = true,
            AllowHttp = true,
            MaxBytes = RemoteFiles.MaxCopyBytes,
            Timeout = TimeSpan.FromSeconds(20),
        };

        Images = new ImagePipeline(new ImagePipelineOptions
        {
            Policy = basePolicy with { AllowedFileRoots = AwMarkdownImages.GetAllowedRoots() },
            MemoryBudgetBytes = DesktopMemoryBudgetBytes,
            NegativeCacheDuration = TimeSpan.FromMinutes(2),
            DiskCacheDirectory = DiskCacheDirectory,
            DiskCacheMaxBytes = _maxDiskBytes,
            DiskThumbnails = true,
            Fetchers = [AwMarkdownImages.CreateLocalFileFetcher(), _remoteFetcher],
            HttpHandler = httpHandler,
        });

        // Content authored on another host must never read local files via file:// even while sharing the disk cache.
        RemoteImages = new ImagePipeline(new ImagePipelineOptions
        {
            Policy = basePolicy with { AllowedFileRoots = [] },
            MemoryBudgetBytes = DesktopMemoryBudgetBytes / 2,
            NegativeCacheDuration = TimeSpan.FromMinutes(2),
            DiskCacheDirectory = DiskCacheDirectory,
            DiskCacheMaxBytes = _maxDiskBytes,
            DiskThumbnails = true,
            Fetchers = [_remoteFetcher],
            HttpHandler = httpHandler,
        });

        _settings.Changed += OnSettingsChanged;

        if (Directory.Exists(DiskCacheDirectory) || Directory.Exists(RemoteFilesCacheDirectory))
        {
            _ = TrimStartupIfOverLimitAsync();
        }
    }

    public string? DiskCacheDirectory { get; }

    public string? RemoteFilesCacheDirectory { get; }

    /// <summary>Pipeline for local views (allows registered local roots plus remote/cached images).</summary>
    public ImagePipeline Images { get; }

    /// <summary>Pipeline for remote-origin content (blocks local <c>file://</c> access while sharing the disk cache).</summary>
    public ImagePipeline RemoteImages { get; }

    public long MaxDiskBytes => Volatile.Read(ref _maxDiskBytes);

    public int MaxDiskMb => (int)Math.Clamp(MaxDiskBytes / (1024L * 1024), CacheSettings.MinImageCacheMaxMb, CacheSettings.MaxImageCacheMaxMb);

    /// <summary>
    /// Returns the DI-registered singleton when <see cref="AwAppHost"/> is already initialized
    /// (returns <see langword="null"/> in isolated unit tests without bootstrapping disk stores).
    /// </summary>
    public static MarkdownImageCacheService? TryCurrent =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<MarkdownImageCacheService>() : null;

    /// <summary>Associates a paired host ID or SSH alias with its <see cref="IRemoteFileTree"/> for <c>octopus-file://</c> fetches.</summary>
    public void RegisterRemoteTree(string machineId, IRemoteFileTree tree)
    {
        if (string.IsNullOrWhiteSpace(machineId))
        {
            return;
        }

        _remoteFetcher.Register(machineId, tree);
    }

    /// <summary>Ensures a paired host ID's <see cref="HostFileTree"/> is registered using <see cref="RemoteProjectAccess"/>.</summary>
    public void RegisterRemoteHost(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId) || _remoteAccess is null)
        {
            return;
        }

        _remoteFetcher.Register(hostId, _remoteAccess.TreeOfHost(hostId));
    }

    internal void SyncAllowedLocalRoots(IReadOnlyList<string> roots)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Images.Policy = Images.Policy with { AllowedFileRoots = roots };
    }

    /// <summary>Measures current Markdown image disk cache, remote file copy cache, and decoded memory cache usage.</summary>
    public async Task<DesktopCacheUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        var diskSizeFromPipeline = Images.Disk is { } disk
            ? await disk.GetSizeAsync().ConfigureAwait(false)
            : 0L;
        var diskSizeFromFolder = await Task.Run(() => MeasureDirectoryBytes(DiskCacheDirectory), cancellationToken).ConfigureAwait(false);
        var imageDiskBytes = Math.Max(diskSizeFromPipeline, diskSizeFromFolder);
        var remoteCopyBytes = await Task.Run(() => MeasureDirectoryBytes(RemoteFilesCacheDirectory), cancellationToken).ConfigureAwait(false);
        var memoryBytes = Images.Memory.CurrentBytes + RemoteImages.Memory.CurrentBytes;
        return new DesktopCacheUsage(imageDiskBytes, remoteCopyBytes, memoryBytes, MaxDiskBytes);
    }

    /// <summary>Updates the persisted disk cache cap and trims excess cached files on disk immediately.</summary>
    public async Task SetMaxDiskCacheMbAsync(int maxMb, CancellationToken cancellationToken = default)
    {
        var clamped = ClampMaxMb(maxMb);
        var nextBytes = clamped * 1024L * 1024;
        Volatile.Write(ref _maxDiskBytes, nextBytes);
        if (_settings.Current.Cache.ImageCacheMaxMb != clamped)
        {
            _settings.Update(s => s.Cache.ImageCacheMaxMb = clamped);
        }

        Interlocked.Exchange(ref _bytesWrittenSinceTrim, 0);
        Volatile.Write(ref _lastDiskTrimTick, Environment.TickCount64);
        await TrimDiskToLimitAsync(nextBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Clears only the L1 decoded bitmap RAM cache while preserving the L2 disk cache so images reload
    /// instantaneously from disk when the window returns.
    /// </summary>
    public void ClearMemoryCache()
    {
        Images.Memory.Clear();
        RemoteImages.Memory.Clear();
    }

    /// <summary>Clears L1 decoded memory cache, L2 Markdown image disk cache, and cached cross-machine file copies.</summary>
    public async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        Images.Memory.Clear();
        RemoteImages.Memory.Clear();
        Interlocked.Exchange(ref _bytesWrittenSinceTrim, 0);

        await _trimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Images.Disk is { } disk)
            {
                await disk.ClearAsync().ConfigureAwait(false);
            }

            if (RemoteImages.Disk is { } remoteDisk)
            {
                await remoteDisk.ClearAsync().ConfigureAwait(false);
            }

            await Task.Run(() =>
            {
                ClearDirectorySafe(DiskCacheDirectory);
                ClearDirectorySafe(RemoteFilesCacheDirectory);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _trimGate.Release();
        }
    }

    /// <summary>Measures managed cache directories (<c>markdown-images</c> and <c>remote</c>) without an active service instance.</summary>
    public static DesktopCacheUsage MeasureManagedCacheUsage(string? cacheDirectory, int maxMb)
    {
        var clampedMb = ClampMaxMb(maxMb);
        var imageBytes = MeasureDirectoryBytes(ResolveSubdirectory(cacheDirectory, MarkdownImagesFolderName));
        var remoteBytes = MeasureDirectoryBytes(ResolveSubdirectory(cacheDirectory, RemoteFilesFolderName));
        return new DesktopCacheUsage(imageBytes, remoteBytes, 0L, clampedMb * 1024L * 1024);
    }

    /// <summary>Clears only the managed cache subdirectories (<c>markdown-images</c> and <c>remote</c>).</summary>
    public static void ClearManagedDiskCache(string? cacheDirectory)
    {
        ClearDirectorySafe(ResolveSubdirectory(cacheDirectory, MarkdownImagesFolderName));
        ClearDirectorySafe(ResolveSubdirectory(cacheDirectory, RemoteFilesFolderName));
    }

    /// <summary>Trims managed cache subdirectories (<c>markdown-images</c> and <c>remote</c>) to <paramref name="maxMb"/> MiB.</summary>
    public static Task TrimManagedDiskCacheAsync(string? cacheDirectory, int maxMb, CancellationToken cancellationToken = default) =>
        TrimDirectoriesToLimitAsync(
            ResolveSubdirectory(cacheDirectory, MarkdownImagesFolderName),
            ResolveSubdirectory(cacheDirectory, RemoteFilesFolderName),
            ClampMaxMb(maxMb) * 1024L * 1024,
            cancellationToken);

    internal Task TrimToBytesAsync(long limitBytes, CancellationToken cancellationToken = default) =>
        TrimDiskToLimitAsync(Math.Max(0L, limitBytes), cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settings.Changed -= OnSettingsChanged;
        Images.Dispose();
        RemoteImages.Dispose();
        _trimGate.Dispose();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var clamped = ClampMaxMb(_settings.Current.Cache.ImageCacheMaxMb);
        var nextBytes = clamped * 1024L * 1024;
        var previous = Interlocked.Exchange(ref _maxDiskBytes, nextBytes);
        if (nextBytes < previous)
        {
            _ = TrimBackgroundSafeAsync(nextBytes);
        }
    }

    private async Task TrimStartupIfOverLimitAsync()
    {
        try
        {
            await TrimDiskToLimitAsync(MaxDiskBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private async Task TrimBackgroundSafeAsync(long limitBytes)
    {
        try
        {
            await TrimDiskToLimitAsync(limitBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private async Task EnforceDiskLimitIfNeededAsync(long writtenBytes)
    {
        if (writtenBytes <= 0 || DiskCacheDirectory is null || Images.Disk is null)
        {
            return;
        }

        var limit = MaxDiskBytes;
        if (limit >= Images.Disk.MaxBytes)
        {
            return;
        }

        // Avoid rescanning the whole cache directory on every small write; wait until enough new bytes accumulate.
        var pending = Interlocked.Add(ref _bytesWrittenSinceTrim, writtenBytes);
        var threshold = Math.Clamp(limit / 16, MinTrimWriteThresholdBytes, MaxTrimWriteThresholdBytes);
        if (pending < threshold)
        {
            return;
        }

        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastDiskTrimTick);
        if (last != 0 && now - last < DiskTrimCooldownMs)
        {
            return;
        }

        if (Interlocked.Exchange(ref _diskTrimRunning, 1) != 0)
        {
            return;
        }

        try
        {
            Volatile.Write(ref _lastDiskTrimTick, now);
            Interlocked.Exchange(ref _bytesWrittenSinceTrim, 0);
            await TrimDiskToLimitAsync(limit, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _diskTrimRunning, 0);
        }
    }

    private async Task TrimDiskToLimitAsync(long limitBytes, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _trimGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await TrimDirectoriesToLimitAsync(DiskCacheDirectory, RemoteFilesCacheDirectory, limitBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _trimGate.Release();
        }
    }

    private static async Task TrimDirectoriesToLimitAsync(
        string? imageDirectory,
        string? remoteDirectory,
        long limitBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clampedLimit = Math.Max(0L, limitBytes);

        if (!string.IsNullOrWhiteSpace(imageDirectory) && Directory.Exists(imageDirectory))
        {
            var trimmer = new ImageDiskCache(imageDirectory, clampedLimit);
            await trimmer.TrimAsync().ConfigureAwait(false);

            // If untracked or legacy files in markdown-images still exceed the cap, evict oldest entries by LRU.
            await Task.Run(() => TrimDirectoryByLru(imageDirectory, clampedLimit), cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(remoteDirectory) && Directory.Exists(remoteDirectory))
        {
            await Task.Run(() =>
            {
                var remainingImageBytes = MeasureDirectoryBytes(imageDirectory);
                var remoteBudget = Math.Max(0L, clampedLimit - remainingImageBytes);
                TrimDirectoryByLru(remoteDirectory, remoteBudget);
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void TrimDirectoryByLru(string directory, long maxBytes)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var entries = new List<(string Path, long Length, DateTime LastUsedUtc)>();
        long total = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    var lastUsed = info.LastAccessTimeUtc > info.LastWriteTimeUtc
                        ? info.LastAccessTimeUtc
                        : info.LastWriteTimeUtc;
                    entries.Add((path, info.Length, lastUsed));
                    total += info.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (total <= maxBytes)
        {
            return;
        }

        entries.Sort(static (a, b) => a.LastUsedUtc.CompareTo(b.LastUsedUtc));
        foreach (var entry in entries)
        {
            if (total <= maxBytes)
            {
                break;
            }

            try
            {
                var attrs = File.GetAttributes(entry.Path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(entry.Path, attrs & ~FileAttributes.ReadOnly);
                }

                File.Delete(entry.Path);
                total -= entry.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        PruneEmptySubdirectories(directory);
    }

    private static void PruneEmptySubdirectories(string root)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(static d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? ResolveSubdirectory(string? cacheDirectory, string folderName) =>
        string.IsNullOrWhiteSpace(cacheDirectory)
            ? null
            : Path.Combine(cacheDirectory, folderName);

    public static int ClampMaxMb(int mb) =>
        Math.Clamp(
            mb <= 0 ? CacheSettings.DefaultImageCacheMaxMb : mb,
            CacheSettings.MinImageCacheMaxMb,
            CacheSettings.MaxImageCacheMaxMb);

    private static long MeasureDirectoryBytes(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return total;
    }

    private static void ClearDirectorySafe(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }

                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, recursive: true);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class DesktopRemoteImageFetcher(
        RemoteProjectAccess? remoteAccess,
        Func<long, Task> onRemoteWrite) : IImageFetcher
    {
        private readonly ConcurrentDictionary<string, IRemoteFileTree> _treesByHostKey = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _machineIdsByHostKey = new(StringComparer.Ordinal);

        public bool IsRemote => true;

        public bool CanFetch(string scheme) =>
            string.Equals(scheme, RemoteMarkdownImageUri.Scheme, StringComparison.OrdinalIgnoreCase);

        public void Register(string machineId, IRemoteFileTree tree)
        {
            var key = RemoteMarkdownImageUri.StableHostKey(machineId);
            _treesByHostKey[key] = tree;
            _machineIdsByHostKey[key] = machineId;
        }

        public async Task<ImageFetchResult> FetchAsync(ImageFetchRequest request, CancellationToken cancellationToken)
        {
            if (request.Uri is not { } uri || !RemoteMarkdownImageUri.TryParseHostPath(uri, out var hostKey, out var hostPath))
            {
                return ImageFetchResult.Failed("invalid remote image uri");
            }

            if (!TryResolveTree(hostKey, out var tree))
            {
                return ImageFetchResult.Failed("remote host unavailable");
            }

            try
            {
                var maxBytes = Math.Min(request.Policy.MaxBytes, RemoteFiles.MaxCopyBytes);
                var data = await tree.ReadAsync(hostPath, maxBytes, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0)
                {
                    return ImageFetchResult.Failed("empty image");
                }

                var contentType = RemoteMarkdownImageUri.GuessContentType(data, hostPath);
                var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(data).AsSpan(0, 16))}\"";
                var headers = new ImageCacheHeaders
                {
                    MaxAge = RemoteImageFreshness,
                    ETag = etag,
                    MustRevalidate = false,
                };
                _ = onRemoteWrite(data.Length);
                return ImageFetchResult.Ok(data, contentType, headers);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or RemoteFileTooLargeException or SshCommandException or SshFileTooLargeException)
            {
                return ImageFetchResult.Failed(ex.Message);
            }
        }

        private bool TryResolveTree(string hostKey, out IRemoteFileTree tree)
        {
            if (_treesByHostKey.TryGetValue(hostKey, out tree!))
            {
                return true;
            }

            if (remoteAccess is not null && _machineIdsByHostKey.TryGetValue(hostKey, out var machineId))
            {
                tree = remoteAccess.TreeOfHost(machineId);
                _treesByHostKey[hostKey] = tree;
                return true;
            }

            tree = null!;
            return false;
        }
    }
}
