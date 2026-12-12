namespace Octopus.FileSystem;

internal sealed class FileContentIndex(TimeProvider timeProvider) : IDisposable
{
    private static readonly StringComparison PathComparison =
        PathGlob.PlatformIgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private Workspace? _workspace;
    private bool _disposed;

    public bool IsReady(string root) => GetWorkspace(root)?.IsReady == true;

    public List<string>? FindCandidates(string root, string query, CancellationToken cancellationToken) =>
        GetWorkspace(root)?.FindCandidates(query, cancellationToken);

    private Workspace? GetWorkspace(string root) =>
        NormalizeRoot(root) is { } normalized
        && Volatile.Read(ref _workspace) is { } workspace
        && string.Equals(workspace.Root, normalized, PathComparison)
            ? workspace
            : null;

    public void Warm(string root)
    {
        if (NormalizeRoot(root) is not { } normalized) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (_workspace is null || !string.Equals(_workspace.Root, normalized, PathComparison))
            {
                _workspace?.Dispose();
                _workspace = new Workspace(normalized, timeProvider);
            }
            _workspace.Warm();
        }
    }

    public void PathReplaced(string path) => Volatile.Read(ref _workspace)?.PathReplaced(path);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _workspace?.Dispose();
            _workspace = null;
        }
    }

    private static string? NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        try
        {
            var full = Path.GetFullPath(root);
            var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
            while (full.Length > rootLength && Path.EndsInDirectorySeparator(full))
            {
                full = Path.TrimEndingDirectorySeparator(full);
            }
            return full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private sealed class Workspace : IDisposable
    {
        private const int MinimumFiles = 256;
        private const int MaximumFiles = 80_000;
        private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(5);
        private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<IndexedFile> _dirty = [];
        private readonly TimeProvider _timeProvider;
        private readonly FileSystemWatcher? _watcher;
        private Snapshot? _snapshot;
        private int _generation;
        private bool _building;
        private bool _refreshing;
        private bool _outsideSizeLimit;
        private bool _unreliable;
        private bool _disposed;

        public Workspace(string normalizedRoot, TimeProvider timeProvider)
        {
            Root = normalizedRoot;
            _timeProvider = timeProvider;
            try
            {
                _watcher = new FileSystemWatcher(normalizedRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                        | NotifyFilters.Attributes | NotifyFilters.Security,
                    InternalBufferSize = 64 * 1024,
                };
                _watcher.Changed += (_, e) => OnFileChanged(e.FullPath);
                _watcher.Created += (_, e) => OnFileCreated(e.FullPath);
                _watcher.Deleted += (_, e) => PathReplaced(e.FullPath);
                _watcher.Renamed += (_, e) =>
                {
                    PathReplaced(e.OldFullPath);
                    PathReplaced(e.FullPath);
                };
                _watcher.Error += (_, e) => Invalidate(e.GetException() is not InternalBufferOverflowException);
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _watcher?.Dispose();
                _watcher = null;
            }
        }

        public string Root { get; }

        public bool IsReady
        {
            get
            {
                lock (_gate) return CurrentSnapshot is not null;
            }
        }

        private Snapshot? CurrentSnapshot => _snapshot is { } snapshot && _timeProvider.GetElapsedTime(snapshot.CreatedAt) < SnapshotLifetime
            ? snapshot : null;

        public List<string>? FindCandidates(string query, CancellationToken cancellationToken)
        {
            Snapshot? snapshot;
            int generation;
            lock (_gate)
            {
                snapshot = CurrentSnapshot;
                generation = _generation;
            }
            if (snapshot is null) return null;

            var bits = ContentTrigrams.QueryBits(query);
            var candidates = new List<string>();
            foreach (var file in snapshot.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ContentTrigrams.MightContain(file.Filter, bits)) candidates.Add(file.Path);
            }

            lock (_gate) return generation == _generation ? candidates : null;
        }

        public void Warm()
        {
            lock (_gate)
            {
                if (_disposed || _unreliable || _watcher is null || _outsideSizeLimit || _building) return;
                if (CurrentSnapshot is not null) return;
                if (_snapshot is not null)
                {
                    _snapshot = null;
                    _dirty.Clear();
                }
                _building = true;
                var generation = _generation;
                var cancellationToken = _stop.Token;
                _ = Task.Run(() => Build(generation, cancellationToken));
            }
        }

        private void Build(int generation, CancellationToken cancellationToken)
        {
            try
            {
                var files = FileSearchService.EnumerateContentFiles(Root, cancellationToken).Take(MaximumFiles + 1).ToArray();
                if (files.Length is < MinimumFiles or > MaximumFiles)
                {
                    lock (_gate) _outsideSizeLimit = _generation == generation;
                    return;
                }

                var ordered = new IndexedFile[files.Length];
                var byPath = new Dictionary<string, IndexedFile?>(files.Length, PathComparer);
                for (var i = 0; i < files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref _generation)) return;
                    var (path, isLink) = files[i];
                    var entry = new IndexedFile(path, isLink ? null : ContentTrigrams.ReadFilter(path));
                    ordered[i] = entry;
                    if (!isLink && !byPath.TryAdd(path, entry))
                    {
                        // Two distinct files collided under case-insensitive comparison (e.g. a case-sensitive macOS
                        // volume): mark the key ambiguous so edits safely fall back to PathReplaced.
                        byPath[path] = null;
                    }
                }
                lock (_gate)
                {
                    if (generation == _generation) _snapshot = new Snapshot(_timeProvider.GetTimestamp(), ordered, byPath);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate) _building = false;
            }
        }

        public void PathReplaced(string path)
        {
            if (_watcher is null || string.IsNullOrWhiteSpace(path)) return;
            string relativePath;
            try
            {
                relativePath = Path.GetRelativePath(Root, path);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return;
            }
            var relative = relativePath.AsSpan();
            if (relative is ".." || Path.IsPathRooted(relative)) return;
            var split = relative.IndexOfAny(Separators);
            while (split >= 0)
            {
                var directory = relative[..split];
                if (directory is ".." || FileSearchService.IsSkippedDirectory(directory)) return;
                relative = relative[(split + 1)..];
                split = relative.IndexOfAny(Separators);
            }
            if (FileSearchService.IsSkippedDirectory(relative) && Directory.Exists(path)) return;
            Invalidate();
        }

        private void OnFileCreated(string path)
        {
            var isTrackedFile = false;
            lock (_gate)
            {
                if (_disposed) return;
                isTrackedFile = CurrentSnapshot is { } snapshot
                    && snapshot.ByPath.TryGetValue(path, out var entry)
                    && entry is not null;
            }
            // macOS FSEvents frequently emits Created alongside Changed for in-place edits of recently created files.
            // Keep the index warm via incremental refresh when the path is already a tracked regular file.
            if (isTrackedFile && IsRegularFile(path))
            {
                OnFileChanged(path);
                return;
            }
            PathReplaced(path);
        }

        private static bool IsRegularFile(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private void OnFileChanged(string path)
        {
            var shouldReplace = false;
            lock (_gate)
            {
                if (_disposed) return;
                var snapshot = CurrentSnapshot;
                if (snapshot is null && _snapshot is not null)
                {
                    _snapshot = null;
                    _dirty.Clear();
                }
                if (snapshot is null || !snapshot.ByPath.TryGetValue(path, out var entry) || entry is null)
                {
                    shouldReplace = _building || snapshot is not null;
                }
                else
                {
                    _generation++;
                    entry.Filter = null;
                    _dirty.Add(entry);
                    if (!_refreshing)
                    {
                        _refreshing = true;
                        var cancellationToken = _stop.Token;
                        _ = Task.Run(() => RefreshChangedFiles(cancellationToken));
                    }
                }
            }
            if (shouldReplace) PathReplaced(path);
        }

        private void RefreshChangedFiles(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    IndexedFile[] dirty;
                    Snapshot snapshot;
                    lock (_gate)
                    {
                        if (_disposed || _snapshot is not { } current || _dirty.Count == 0)
                        {
                            _refreshing = false;
                            return;
                        }
                        snapshot = current;
                        dirty = [.. _dirty];
                        _dirty.Clear();
                    }
                    foreach (var file in dirty)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        var filter = ContentTrigrams.ReadFilter(file.Path);
                        lock (_gate)
                        {
                            if (_disposed || !ReferenceEquals(snapshot, _snapshot)) break;
                            if (!_dirty.Contains(file)) file.Filter = filter;
                        }
                    }
                }
                lock (_gate) _refreshing = false;
            }
            catch (Exception)
            {
                lock (_gate)
                {
                    _refreshing = false;
                    Invalidate();
                }
            }
        }

        private void Invalidate(bool unreliable = false)
        {
            lock (_gate)
            {
                _snapshot = null;
                _outsideSizeLimit = false;
                _unreliable |= unreliable;
                _dirty.Clear();
                _generation++;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Invalidate();
                _stop.Cancel();
                _stop.Dispose();
            }
            _watcher?.Dispose();
        }

        private sealed record Snapshot(long CreatedAt, IndexedFile[] Files, Dictionary<string, IndexedFile?> ByPath);

        private sealed class IndexedFile(string path, ulong[]? filter)
        {
            private volatile ulong[]? _filter = filter;
            public string Path { get; } = path;
            public ulong[]? Filter { get => _filter; set => _filter = value; }
        }
    }
}
