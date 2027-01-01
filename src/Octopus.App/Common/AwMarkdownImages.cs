using System.Runtime.CompilerServices;
using Octopus.App.Services;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Images;

namespace Octopus.App.Common;

/// <summary>
/// Local files in Markdown. StreamMark reads no picture unless it is below an allowed folder, so views of local
/// content register the folder they belong to. The temp folders are always allowed: agents put screenshots there.
/// </summary>
public static class AwMarkdownImages
{
    private const int MaxSymlinkHops = 40;
    private static readonly Lock Gate = new();
    private static readonly ConditionalWeakTable<MarkdownServices, MarkdownServices> RemoteServices = new();
    private static readonly ConditionalWeakTable<MarkdownServices, MarkdownServices> LocalTimelineServices = new();
    private static readonly ConditionalWeakTable<MarkdownServices, MarkdownServices> PreviewSources = new();
    private static readonly LinkPolicy LocalTimelineLinks = LinkPolicy.Default with
    {
        // StreamMark treats a drive letter as a scheme. Accept drive paths like D:/dir/file, but keep x:// URLs blocked.
        Override = static (url, decision) => decision == LinkDecision.Block
            && url is [var drive, ':', '/' or '\\', not ('/' or '\\'), ..]
            && char.IsAsciiLetter(drive)
            && Path.IsPathFullyQualified(url)
                ? LinkDecision.Allow
                : decision,
    };

    private static readonly StringComparison DefaultPathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    private static readonly StringComparer DefaultPathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly List<string> AllowedRoots = [.. CreateDefaultAllowedRoots()];
    private static readonly ImagePipeline FallbackLocal = new(new ImagePipelineOptions
    {
        Policy = ImagePolicy.Default with { AllowedFileRoots = [.. AllowedRoots] },
        Fetchers = [new LocalFileImageFetcher()],
    });

    /// <summary>The pipeline of every view that shows content written on this machine.</summary>
    public static ImagePipeline Local => MarkdownImageCacheService.TryCurrent?.Images ?? FallbackLocal;

    internal static IReadOnlyList<string> GetAllowedRoots()
    {
        lock (Gate)
        {
            return [.. AllowedRoots];
        }
    }

    internal static IImageFetcher CreateLocalFileFetcher() => new LocalFileImageFetcher();

    /// <summary>
    /// Allows pictures below <paramref name="directory"/> and returns the normalized directory path, to be used as
    /// the base of relative addresses.
    /// </summary>
    public static string? AllowDirectory(string? directory)
    {
        var normalized = NormalizeDirectoryPath(directory);
        if (normalized is null)
        {
            return null;
        }

        IReadOnlyList<string> snapshot;
        lock (Gate)
        {
            if (!AllowedRoots.Contains(normalized, DefaultPathComparer))
            {
                AllowedRoots.Add(normalized);
            }

            snapshot = [.. AllowedRoots];
            FallbackLocal.Policy = FallbackLocal.Policy with { AllowedFileRoots = snapshot };
        }

        MarkdownImageCacheService.TryCurrent?.SyncAllowedLocalRoots(snapshot);
        return normalized;
    }

    /// <summary>
    /// The same services without access to local files: a path written on another host must never show the file
    /// that happens to have that path here.
    /// </summary>
    public static MarkdownServices ForRemoteContent(MarkdownServices services)
    {
        // A local segment's file URL exceptions must never follow its services into a remote view.
        if (PreviewSources.TryGetValue(services, out var source))
        {
            services = source;
        }

        var remotePipeline = MarkdownImageCacheService.TryCurrent?.RemoteImages ?? MarkdownServices.Default.Images;
        if (RemoteServices.TryGetValue(services, out var cached) && ReferenceEquals(cached.Images, remotePipeline))
        {
            return cached;
        }

        var created = WithPolicies(
            services,
            remotePipeline,
            ReferenceEquals(services.Links, LocalTimelineLinks) ? LinkPolicy.Default : services.Links);
        RemoteServices.AddOrUpdate(services, created);
        return created;
    }

    internal static MarkdownServices ForLocalTimeline(MarkdownServices services) =>
        ReferenceEquals(services.Links, LinkPolicy.Default) && Path.DirectorySeparatorChar == '\\'
            ? LocalTimelineServices.GetValue(services, static source => WithPolicies(source, source.Images, LocalTimelineLinks))
            : services;

    // Keep file: escaping intact for the workbench. Only the generated actions in this one local segment
    // need to be clickable. Neither the image fetcher nor unrelated links gain access.
    internal static MarkdownServices WithPreviewLinks(MarkdownServices source, IReadOnlySet<string> fileUrls)
    {
        var links = source.Links;
        if (!ReferenceEquals(links, LinkPolicy.Default) && !ReferenceEquals(links, LocalTimelineLinks))
        {
            return source;
        }

        var scoped = WithPolicies(source, source.Images, links with
        {
            Override = (url, decision) => fileUrls.Contains(url)
                ? LinkDecision.Allow
                : links.Override?.Invoke(url, decision) ?? decision,
        });
        PreviewSources.Add(scoped, source);
        return scoped;
    }

    private static MarkdownServices WithPolicies(MarkdownServices source, ImagePipeline images, LinkPolicy links) =>
        new()
        {
            Plugins = source.Plugins,
            Math = source.Math,
            Highlighter = source.Highlighter,
            Diagrams = source.Diagrams,
            HtmlColors = source.HtmlColors,
            Links = links,
            Sources = source.Sources,
            ContextMenu = source.ContextMenu,
            MenuText = source.MenuText,
            CodeBlocks = source.CodeBlocks,
            Images = images,
        };

    internal static string? NormalizeDirectoryPath(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var trimmed = directory.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            if (!uri.IsLoopback && !string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            trimmed = uri.LocalPath;
        }

        trimmed = StripExtendedPathPrefix(trimmed);
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return null;
        }

        try
        {
            var full = StripExtendedPathPrefix(Path.GetFullPath(trimmed));
            return TrimTrailingSeparatorPreservingRoot(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string StripExtendedPathPrefix(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            && !path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }

    internal static bool IsUnderAllowedRoot(string path, IReadOnlyList<string> roots) =>
        roots.Any(root => IsPathWithinRoot(path, root, DefaultPathComparison));

    internal static bool IsPathWithinRoot(string candidatePath, string rootPath, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath))
        {
            return false;
        }

        var candidate = NormalizeComparablePath(candidatePath);
        var root = TrimTrailingSeparatorPreservingRoot(NormalizeComparablePath(rootPath));
        if (candidate.Length <= root.Length || !candidate.StartsWith(root, comparison))
        {
            return false;
        }

        // Drive roots (e.g. "D:\") and Unix root ("/") retain their trailing separator after trimming.
        if (root[^1] is '/' or '\\')
        {
            return true;
        }

        return candidate[root.Length] is '/' or '\\';
    }

    internal static string? TryResolveAllowedLocalPath(string path, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || roots.Count == 0)
        {
            return null;
        }

        string resolvedCandidate;
        try
        {
            resolvedCandidate = StripExtendedPathPrefix(RealPath(Path.GetFullPath(StripExtendedPathPrefix(path))));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or PathTooLongException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string resolvedRoot;
            try
            {
                resolvedRoot = StripExtendedPathPrefix(RealPath(Path.GetFullPath(StripExtendedPathPrefix(root))));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or PathTooLongException or UnauthorizedAccessException)
            {
                continue;
            }

            if (IsPathWithinRoot(resolvedCandidate, resolvedRoot, DefaultPathComparison))
            {
                return resolvedCandidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> CreateDefaultAllowedRoots()
    {
        var roots = new List<string>(2);
        if (NormalizeDirectoryPath(Path.GetTempPath()) is { } tempRoot)
        {
            roots.Add(tempRoot);
        }

        // "/tmp" is only fully qualified on Unix; on Windows Path.GetFullPath("/tmp") would resolve to "<drive>:\tmp".
        if (Path.IsPathFullyQualified("/tmp")
            && NormalizeDirectoryPath("/tmp") is { } unixTmp
            && !roots.Contains(unixTmp, DefaultPathComparer))
        {
            roots.Add(unixTmp);
        }

        return roots;
    }

    private static string NormalizeComparablePath(string path)
    {
        var stripped = StripExtendedPathPrefix(path.Trim());
        return stripped.Replace('\\', '/');
    }

    private static string TrimTrailingSeparatorPreservingRoot(string path)
    {
        if (path.Length <= 1)
        {
            return path;
        }

        // Preserve Windows drive roots such as "D:\" or "D:/".
        if (path.Length == 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\')
        {
            return path;
        }

        var trimmed = path.TrimEnd('/', '\\');
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return path[..3];
        }

        return trimmed.Length == 0 ? path[..1] : trimmed;
    }

    private static string RealPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        var current = root;
        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var hops = 0;

        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
            {
                if (++hops > MaxSymlinkHops)
                {
                    throw new IOException("too many symbolic links");
                }

                var target = info.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new IOException("broken symbolic link");
                current = RealPath(Path.GetFullPath(StripExtendedPathPrefix(target.FullName)));
            }
        }

        return current;
    }

    /// <summary>
    /// Local <c>file:</c> fetcher running ahead of StreamMark's built-in <see cref="FileFetcher"/> so Windows drive
    /// roots, extended <c>\\?\</c> junction targets, and percent-encoded CJK paths in drive-absolute references all
    /// resolve cleanly without relaxing allowed-root containment.
    /// </summary>
    private sealed class LocalFileImageFetcher : IImageFetcher
    {
        public bool IsRemote => false;

        public bool CanFetch(string scheme) => string.Equals(scheme, "file", StringComparison.OrdinalIgnoreCase);

        public async Task<ImageFetchResult> FetchAsync(ImageFetchRequest request, CancellationToken cancellationToken)
        {
            var uri = request.Uri;
            if (uri is null || !uri.IsFile)
            {
                return ImageFetchResult.Failed("invalid file url");
            }

            if (!uri.IsLoopback && !string.IsNullOrEmpty(uri.Host))
            {
                return ImageFetchResult.Blocked("remote file share not allowed");
            }

            var resolved = TryResolveAllowedLocalPath(uri.LocalPath, request.Policy.AllowedFileRoots);
            if (resolved is null)
            {
                return ImageFetchResult.Blocked("path outside allowed roots");
            }

            // A raw drive-absolute path containing percent-encoded CJK/spaces (e.g. D:/Demo/docs/%E8%AE%BE%E8%AE%A1/a.png)
            // has its '%' escaped to '%25' by .NET Uri, leaving literal '%XX' in LocalPath. If that literal file does not
            // exist, try unescaping once and re-validate against AllowedFileRoots so traversal cannot escape.
            if (!File.Exists(resolved) && uri.LocalPath.Contains('%', StringComparison.Ordinal))
            {
                string? unescaped = null;
                try
                {
                    unescaped = Uri.UnescapeDataString(uri.LocalPath);
                }
                catch (UriFormatException)
                {
                    unescaped = null;
                }

                if (!string.IsNullOrWhiteSpace(unescaped)
                    && !string.Equals(unescaped, uri.LocalPath, StringComparison.Ordinal)
                    && TryResolveAllowedLocalPath(unescaped, request.Policy.AllowedFileRoots) is { } unescapedResolved
                    && File.Exists(unescapedResolved))
                {
                    resolved = unescapedResolved;
                }
            }

            try
            {
                var info = new FileInfo(resolved);
                if (!info.Exists)
                {
                    return ImageFetchResult.Failed("file not found");
                }

                if (info.Length > request.Policy.MaxBytes)
                {
                    return ImageFetchResult.Failed("image too large");
                }

                var bytes = await File.ReadAllBytesAsync(resolved, cancellationToken).ConfigureAwait(false);
                return ImageFetchResult.Ok(bytes, ContentTypeFromExtension(resolved));
            }
            catch (IOException ex)
            {
                return ImageFetchResult.Failed("io error: " + ex.Message);
            }
            catch (UnauthorizedAccessException)
            {
                return ImageFetchResult.Failed("access denied");
            }
        }

        private static string? ContentTypeFromExtension(string path) =>
            Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                _ => null,
            };
    }
}
