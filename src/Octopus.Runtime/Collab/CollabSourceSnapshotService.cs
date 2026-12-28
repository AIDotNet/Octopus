using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.App.Common;
using Octopus.Git;

namespace Octopus.App.Collab.Snapshots;

public sealed record CollabSourceSnapshotInfo(
    string SnapshotId,
    string Fingerprint,
    string Head,
    string StagedPatchSha256,
    string UnstagedPatchSha256,
    int UntrackedFileCount,
    long UntrackedBytes,
    bool IncludeUncommitted);

public sealed record CollabSourceSnapshotPrepareResult(
    bool Succeeded,
    CollabSourceSnapshotInfo? Snapshot,
    string? Error,
    string? ErrorKind);

public sealed record CollabSourceSnapshotMaterializeResult(
    bool Succeeded,
    CollabSourceSnapshotInfo? Snapshot,
    string? Error,
    string? ErrorKind);

public sealed record CollabSourceSnapshotEntry(string RelativePath, long Length, string Sha256, uint? UnixMode, string PayloadPath);

public sealed record CollabSourceSnapshotState(
    CollabSourceSnapshotInfo Info,
    string OwnerItemId,
    string CommonDirectory,
    string StoreDirectory,
    string StagedPatchPath,
    string UnstagedPatchPath,
    IReadOnlyList<CollabSourceSnapshotEntry> Entries)
{
    /// <summary>The immutable semantic index scan used to recognize host-written pre-admission materialization state.</summary>
    public string? SourceIndexEntriesNul { get; init; }
}

/// <summary>
/// In-run immutable source snapshots for collaboration. A snapshot pins HEAD, the semantic index, raw regular-file
/// checkout bytes and unignored untracked regular-file bytes in a private bounded store; materialization applies the
/// same state to a fresh git worktree and verifies the raw representation before any agent prompt is sent.
/// Representations the host cannot reproduce (submodules/gitlinks, symlinks, non-regular files, unsafe or oversized
/// paths) are refused instead of certified. Ids are in-run only and are never restored after host shutdown.
/// </summary>
public interface ICollabSourceSnapshotService : IDisposable
{
    Task<CollabSourceSnapshotPrepareResult> PrepareAsync(
        string ownerItemId,
        string sourceDirectory,
        string projectDirectory,
        bool includeUncommitted,
        CancellationToken cancellationToken = default);

    CollabSourceSnapshotState? Find(string snapshotId);

    Task<CollabSourceSnapshotMaterializeResult> MaterializeAsync(
        string snapshotId,
        string targetDirectory,
        CancellationToken cancellationToken = default);

    /// <summary>Retires every pin owned by a caller session. Active in-flight materializations finish their lease first.</summary>
    void RetireOwner(string ownerItemId) { }

    /// <summary>Retires one pin when its exact bridge or terminal generation ends. Active materializations finish their lease first.</summary>
    void Retire(string snapshotId) { }
}

public sealed class CollabSourceSnapshotService(IGitService git) : ICollabSourceSnapshotService
{
    private const int MaxInputFiles = 4096;
    private const long MaxInputFileBytes = 32L * 1024 * 1024;
    private const long MaxInputPayloadBytes = 128L * 1024 * 1024;
    private const int MaxMetadataChars = 16 * 1024 * 1024;
    private const int MaxRetainedSnapshots = 32;
    private const long MaxRetainedPayloadBytes = 256L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, StoredSnapshot> _snapshots = new(StringComparer.Ordinal);
    private bool _disposed;

    private enum PathKind
    {
        Absent,
        Regular,
    }

    private sealed record PathState(
        string RelativePath,
        PathKind Kind,
        bool Untracked,
        long Length,
        string? Sha256,
        uint? UnixMode,
        string? PayloadPath);

    private sealed record SourceScan(
        string Head,
        string TreeEntriesNul,
        string IndexEntriesNul,
        IReadOnlyList<string> UntrackedPaths,
        IReadOnlyList<PathState> Paths,
        int FileCount,
        long PayloadBytes,
        string Digest);

    private sealed class StoredSnapshot
    {
        public required CollabSourceSnapshotState State { get; init; }
        public required SourceScan Scan { get; init; }
        public long StoreBytes { get; init; }
        public int ActiveLeases;
        public bool Retired;
    }

    private sealed class SnapshotScanException(string message) : Exception(message);

    public async Task<CollabSourceSnapshotPrepareResult> PrepareAsync(
        string ownerItemId,
        string sourceDirectory,
        string projectDirectory,
        bool includeUncommitted,
        CancellationToken cancellationToken = default)
    {
        string? store = null;
        var registered = false;
        try
        {
            if (_disposed) return Failure("The snapshot service is no longer available.", "source_snapshot_unavailable");
            if (!Directory.Exists(sourceDirectory)) return Failure("The caller's working directory does not exist.", "source_snapshot_unavailable");
            var sourceRoot = await git.FindRepositoryRootAsync(sourceDirectory, cancellationToken).ConfigureAwait(false);
            if (sourceRoot is null)
            {
                return Failure("Source snapshots require a local git working tree; the caller is not inside one.", "source_snapshot_unavailable");
            }
            var sourceDirs = await git.GetGitDirectoriesAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
            var projectDirs = await git.GetGitDirectoriesAsync(projectDirectory, cancellationToken).ConfigureAwait(false);
            if (sourceDirs is null || projectDirs is null || !SamePath(sourceDirs.CommonDirectory, projectDirs.CommonDirectory))
            {
                return Failure("The caller's working tree and project do not share the same git object store.", "source_snapshot_unavailable");
            }
            var operation = await git.GetOperationStateAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
            if (operation.IsActive)
            {
                return Failure($"The source repository has an in-progress {operation.Kind.ToString().ToLowerInvariant()} or conflicted paths; snapshot preparation is uncertain.", "source_snapshot_unavailable");
            }
            var head = await git.GetHeadHashAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                return Failure("The source repository has no commit at HEAD to pin.", "source_snapshot_unavailable");
            }

            store = Directory.CreateTempSubdirectory("octopus-collab-snapshot-").FullName;
            var stagedPatch = Path.Combine(store, "staged.patch");
            var unstagedPatch = Path.Combine(store, "unstaged.patch");
            SourceScan scan;
            string stagedSha;
            string unstagedSha;
            if (includeUncommitted)
            {
                var inputBounds = await ValidateInputBoundsBeforeCaptureAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
                if (inputBounds is not null) return CleanupFailure(store, inputBounds);
                var stagedResult = await git.WriteWorktreePatchAsync(sourceRoot, stagedPatch, staged: true, cancellationToken).ConfigureAwait(false);
                if (!stagedResult.Succeeded) return CleanupFailure(store, $"Could not capture the staged source patch: {stagedResult.Error}");
                var unstagedResult = await git.WriteWorktreePatchAsync(sourceRoot, unstagedPatch, staged: false, cancellationToken).ConfigureAwait(false);
                if (!unstagedResult.Succeeded) return CleanupFailure(store, $"Could not capture the unstaged source patch: {unstagedResult.Error}");
                scan = await ScanAsync(sourceRoot, store, copyPayloads: true, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(scan.Head, head, StringComparison.OrdinalIgnoreCase))
                {
                    return CleanupFailure(store, "The source HEAD changed while the snapshot was being prepared; no mixed state was certified.");
                }

                var checkDir = Path.Combine(store, "capture-check");
                Directory.CreateDirectory(checkDir);
                var stagedCheck = Path.Combine(checkDir, "staged.patch");
                var unstagedCheck = Path.Combine(checkDir, "unstaged.patch");
                var stagedAgain = await git.WriteWorktreePatchAsync(sourceRoot, stagedCheck, staged: true, cancellationToken).ConfigureAwait(false);
                if (!stagedAgain.Succeeded) return CleanupFailure(store, $"Could not validate the staged source patch: {stagedAgain.Error}");
                var unstagedAgain = await git.WriteWorktreePatchAsync(sourceRoot, unstagedCheck, staged: false, cancellationToken).ConfigureAwait(false);
                if (!unstagedAgain.Succeeded) return CleanupFailure(store, $"Could not validate the unstaged source patch: {unstagedAgain.Error}");
                stagedSha = await Sha256FileAsync(stagedPatch, cancellationToken).ConfigureAwait(false);
                unstagedSha = await Sha256FileAsync(unstagedPatch, cancellationToken).ConfigureAwait(false);
                var stagedCheckSha = await Sha256FileAsync(stagedCheck, cancellationToken).ConfigureAwait(false);
                var unstagedCheckSha = await Sha256FileAsync(unstagedCheck, cancellationToken).ConfigureAwait(false);
                var validation = await ScanAsync(sourceRoot, store, copyPayloads: false, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(stagedSha, stagedCheckSha, StringComparison.Ordinal)
                    || !string.Equals(unstagedSha, unstagedCheckSha, StringComparison.Ordinal)
                    || !string.Equals(scan.Digest, validation.Digest, StringComparison.Ordinal))
                {
                    return CleanupFailure(store, "The source changed while the snapshot was being prepared; no mixed state was certified.");
                }
                Directory.Delete(checkDir, recursive: true);
            }
            else
            {
                await File.WriteAllBytesAsync(stagedPatch, [], cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(unstagedPatch, [], cancellationToken).ConfigureAwait(false);
                scan = await ScanHeadOnlyAsync(sourceRoot, head, cancellationToken).ConfigureAwait(false);
                stagedSha = await Sha256FileAsync(stagedPatch, cancellationToken).ConfigureAwait(false);
                unstagedSha = await Sha256FileAsync(unstagedPatch, cancellationToken).ConfigureAwait(false);
            }

            var untrackedEntries = scan.Paths
                .Where(path => path is { Untracked: true, Kind: PathKind.Regular })
                .Select(path => new CollabSourceSnapshotEntry(path.RelativePath, path.Length, path.Sha256!, path.UnixMode, path.PayloadPath!))
                .ToArray();
            var untrackedBytes = untrackedEntries.Sum(entry => entry.Length);
            var snapshotId = "snap-" + Guid.NewGuid().ToString("N");
            var fingerprint = Fingerprint(head, stagedSha, unstagedSha, untrackedEntries, scan.Digest);
            var publicInfo = new CollabSourceSnapshotInfo(
                snapshotId,
                fingerprint,
                head,
                stagedSha,
                unstagedSha,
                untrackedEntries.Length,
                untrackedBytes,
                includeUncommitted);
            var state = new CollabSourceSnapshotState(
                publicInfo,
                ownerItemId,
                Normalize(sourceDirs.CommonDirectory),
                store,
                stagedPatch,
                unstagedPatch,
                untrackedEntries)
            {
                SourceIndexEntriesNul = scan.IndexEntriesNul,
            };
            await WriteManifestAsync(state, scan, cancellationToken).ConfigureAwait(false);
            var storeBytes = MeasureStoreBytes(store);
            lock (_gate)
            {
                if (_disposed) return CleanupFailure(store, "The snapshot service is no longer available.");
                var retainedBytes = _snapshots.Values.Sum(snapshot => snapshot.StoreBytes);
                if (_snapshots.Count >= MaxRetainedSnapshots || retainedBytes + storeBytes > MaxRetainedPayloadBytes)
                {
                    return CleanupFailure(store, $"The retained source snapshot limit ({MaxRetainedSnapshots} snapshots or {MaxRetainedPayloadBytes} bytes) would be exceeded. Release unneeded pins with release_source_snapshot and retry.");
                }
                _snapshots[snapshotId] = new StoredSnapshot { State = state, Scan = scan, StoreBytes = storeBytes };
                registered = true;
            }
            return new CollabSourceSnapshotPrepareResult(true, publicInfo, null, null);
        }
        catch (SnapshotScanException e)
        {
            return CleanupFailure(store, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return CleanupFailure(store, $"Could not prepare the source snapshot: {e.Message}");
        }
        finally
        {
            if (!registered) DeleteOwnedStore(store);
        }

        CollabSourceSnapshotPrepareResult Failure(string message, string kind) => new(false, null, message, kind);
        CollabSourceSnapshotPrepareResult CleanupFailure(string? path, string message)
        {
            DeleteOwnedStore(path);
            return Failure(message, "source_snapshot_unavailable");
        }
    }

    public CollabSourceSnapshotState? Find(string snapshotId)
    {
        lock (_gate)
        {
            return _snapshots.TryGetValue(snapshotId, out var snapshot) && !snapshot.Retired ? snapshot.State : null;
        }
    }

    public void RetireOwner(string ownerItemId)
    {
        List<StoredSnapshot> removeNow = [];
        lock (_gate)
        {
            foreach (var (id, snapshot) in _snapshots.Where(pair => pair.Value.State.OwnerItemId == ownerItemId).ToArray())
            {
                snapshot.Retired = true;
                if (snapshot.ActiveLeases == 0)
                {
                    _snapshots.Remove(id);
                    removeNow.Add(snapshot);
                }
            }
        }
        foreach (var snapshot in removeNow) DeleteOwnedStore(snapshot.State.StoreDirectory);
    }

    public void Retire(string snapshotId)
    {
        StoredSnapshot? removeNow = null;
        lock (_gate)
        {
            if (_snapshots.TryGetValue(snapshotId, out var snapshot))
            {
                snapshot.Retired = true;
                if (snapshot.ActiveLeases == 0)
                {
                    _snapshots.Remove(snapshotId);
                    removeNow = snapshot;
                }
            }
        }
        if (removeNow is not null) DeleteOwnedStore(removeNow.State.StoreDirectory);
    }

    public async Task<CollabSourceSnapshotMaterializeResult> MaterializeAsync(
        string snapshotId,
        string targetDirectory,
        CancellationToken cancellationToken = default)
    {
        var stored = Acquire(snapshotId);
        if (stored is null)
        {
            return new(false, null, "The source snapshot id is unknown, retired, released, or belongs to a prior host run.", "source_snapshot_unavailable");
        }

        var verifyDir = Path.Combine(stored.State.StoreDirectory, "verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = stored.State;
            var scan = stored.Scan;
            var targetRoot = await git.FindRepositoryRootAsync(targetDirectory, cancellationToken).ConfigureAwait(false);
            var targetDirs = targetRoot is null ? null : await git.GetGitDirectoriesAsync(targetRoot, cancellationToken).ConfigureAwait(false);
            if (targetRoot is null || targetDirs is null || !SamePath(targetDirs.CommonDirectory, state.CommonDirectory))
            {
                return new(false, null, "The target worktree is not in the pinned source repository.", "source_snapshot_mismatch");
            }
            var targetHead = await git.GetHeadHashAsync(targetRoot, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(targetHead, state.Info.Head, StringComparison.OrdinalIgnoreCase))
            {
                return new(false, null, "The target worktree HEAD does not match the pinned source HEAD.", "source_snapshot_mismatch");
            }
            var targetStatus = await git.GetStatusAsync(targetRoot, cancellationToken).ConfigureAwait(false);
            if (targetStatus is null)
            {
                return new(false, null, "Could not prove that the target worktree is clean before materialization.", "source_snapshot_mismatch");
            }
            if (targetStatus.Changes.Count != 0)
            {
                return new(false, null, "The target worktree is not clean; snapshot materialization never overwrites unrelated or dirty user work.", "source_snapshot_mismatch");
            }

            if (new FileInfo(state.StagedPatchPath).Length > 0)
            {
                var stagedApply = await git.ApplyPatchAsync(targetRoot, state.StagedPatchPath, updateIndex: true, CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!stagedApply.Succeeded) return new(false, null, $"Could not apply the pinned staged patch: {stagedApply.Error}", "source_snapshot_mismatch");
            }
            if (new FileInfo(state.UnstagedPatchPath).Length > 0)
            {
                var unstagedApply = await git.ApplyPatchAsync(targetRoot, state.UnstagedPatchPath, updateIndex: false, CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!unstagedApply.Succeeded) return new(false, null, $"Could not apply the pinned unstaged patch: {unstagedApply.Error}", "source_snapshot_mismatch");
            }

            var replacedIndex = await git.ReplaceIndexEntriesAsync(targetRoot, Encoding.UTF8.GetBytes(scan.IndexEntriesNul), cancellationToken).ConfigureAwait(false);
            if (!replacedIndex.Succeeded)
            {
                return new(false, null, $"Could not restore the pinned source index: {replacedIndex.Error}", "source_snapshot_mismatch");
            }

            foreach (var path in scan.Paths)
            {
                if (!TryResolveInside(targetRoot, path.RelativePath, out var targetFile))
                {
                    return new(false, null, $"Snapshot payload path '{path.RelativePath}' escapes the target worktree.", "source_snapshot_mismatch");
                }
                if (HasLinkedPathComponent(targetRoot, path.RelativePath, includeLeaf: false))
                {
                    return new(false, null, $"Snapshot payload path '{path.RelativePath}' crosses a linked directory in the target worktree.", "source_snapshot_mismatch");
                }
                var info = new FileInfo(targetFile);
                if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    File.Delete(targetFile);
                }
                if (path.Kind == PathKind.Absent)
                {
                    if (Directory.Exists(targetFile)) return new(false, null, $"Snapshot path '{path.RelativePath}' is an unsupported directory in the target worktree.", "source_snapshot_mismatch");
                    if (File.Exists(targetFile)) File.Delete(targetFile);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
                File.Copy(path.PayloadPath!, targetFile, overwrite: true);
                if (!OperatingSystem.IsWindows() && path.UnixMode is { } mode)
                {
                    File.SetUnixFileMode(targetFile, (UnixFileMode)mode);
                }
            }

            Directory.CreateDirectory(verifyDir);
            var stagedPath = Path.Combine(verifyDir, "staged.patch");
            var unstagedPath = Path.Combine(verifyDir, "unstaged.patch");
            var staged = await git.WriteWorktreePatchAsync(targetRoot, stagedPath, staged: true, cancellationToken).ConfigureAwait(false);
            if (!staged.Succeeded) return new(false, null, $"Could not verify the materialized staged patch: {staged.Error}", "source_snapshot_mismatch");
            var unstaged = await git.WriteWorktreePatchAsync(targetRoot, unstagedPath, staged: false, cancellationToken).ConfigureAwait(false);
            if (!unstaged.Succeeded) return new(false, null, $"Could not verify the materialized unstaged patch: {unstaged.Error}", "source_snapshot_mismatch");
            var stagedSha = await Sha256FileAsync(stagedPath, cancellationToken).ConfigureAwait(false);
            var unstagedSha = await Sha256FileAsync(unstagedPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(stagedSha, state.Info.StagedPatchSha256, StringComparison.Ordinal)
                || !string.Equals(unstagedSha, state.Info.UnstagedPatchSha256, StringComparison.Ordinal))
            {
                return new(false, null, "The materialized tracked working state does not match the pinned patch hashes.", "source_snapshot_mismatch");
            }

            var materializedScan = state.Info.IncludeUncommitted
                ? await ScanAsync(targetRoot, state.StoreDirectory, copyPayloads: false, cancellationToken).ConfigureAwait(false)
                : await ScanHeadOnlyAsync(targetRoot, state.Info.Head, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(materializedScan.Digest, scan.Digest, StringComparison.Ordinal))
            {
                return new(false, null, "The materialized HEAD, index, raw checkout bytes, modes, or untracked payload do not match the pinned source scan.", "source_snapshot_mismatch");
            }
            return new(true, state.Info, null, null);
        }
        catch (SnapshotScanException e)
        {
            return new(false, null, e.Message, "source_snapshot_mismatch");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, null, $"Could not materialize the pinned source snapshot: {e.Message}", "source_snapshot_mismatch");
        }
        finally
        {
            try { if (Directory.Exists(verifyDir)) Directory.Delete(verifyDir, recursive: true); } catch { }
            Release(stored);
        }
    }

    private StoredSnapshot? Acquire(string snapshotId)
    {
        lock (_gate)
        {
            if (!_snapshots.TryGetValue(snapshotId, out var snapshot) || snapshot.Retired) return null;
            snapshot.ActiveLeases++;
            return snapshot;
        }
    }

    private void Release(StoredSnapshot snapshot)
    {
        var delete = false;
        lock (_gate)
        {
            snapshot.ActiveLeases--;
            delete = snapshot.ActiveLeases == 0 && (snapshot.Retired || _disposed);
            if (delete) _snapshots.Remove(snapshot.State.Info.SnapshotId);
        }
        if (delete) DeleteOwnedStore(snapshot.State.StoreDirectory);
    }

    private async Task<SourceScan> ScanHeadOnlyAsync(string sourceRoot, string head, CancellationToken cancellationToken)
    {
        var tree = await git.ListHeadTreeEntriesNulAsync(sourceRoot, cancellationToken).ConfigureAwait(false)
            ?? throw new SnapshotScanException("Could not enumerate the pinned HEAD tree.");
        var entries = ParseTreeEntries(tree);
        var index = new StringBuilder();
        foreach (var entry in entries)
        {
            RejectUnsupportedMode(entry.Mode, entry.Path);
            index.Append(entry.Mode).Append(' ').Append(entry.ObjectId).Append(" 0\t").Append(entry.Path).Append('\0');
        }
        var indexText = index.ToString();
        var digest = Digest(head, tree, indexText, [], []);
        return new SourceScan(head, tree, indexText, [], [], 0, 0, digest);
    }

    private async Task<SourceScan> ScanAsync(string root, string store, bool copyPayloads, CancellationToken cancellationToken)
    {
        var head = await git.GetHeadHashAsync(root, cancellationToken).ConfigureAwait(false)
            ?? throw new SnapshotScanException("Could not read the source HEAD while scanning.");
        var tree = await git.ListHeadTreeEntriesNulAsync(root, cancellationToken).ConfigureAwait(false)
            ?? throw new SnapshotScanException("Could not enumerate the HEAD tree while scanning.");
        var index = await git.ListIndexEntriesNulAsync(root, cancellationToken).ConfigureAwait(false)
            ?? throw new SnapshotScanException("Could not enumerate the semantic source index while scanning.");
        var untrackedNul = await git.ListUntrackedFilesNulAsync(root, cancellationToken).ConfigureAwait(false)
            ?? throw new SnapshotScanException("Could not enumerate unignored untracked source files.");
        if (tree.Length > MaxMetadataChars || index.Length > MaxMetadataChars || untrackedNul.Length > MaxMetadataChars)
        {
            throw new SnapshotScanException($"The source metadata exceeds the bounded snapshot input limit of {MaxMetadataChars} characters.");
        }

        var treeEntries = ParseTreeEntries(tree);
        var indexEntries = ParseIndexEntries(index);
        foreach (var entry in treeEntries) RejectUnsupportedMode(entry.Mode, entry.Path);
        foreach (var entry in indexEntries) RejectUnsupportedMode(entry.Mode, entry.Path);
        var untrackedPaths = untrackedNul.Split('\0', StringSplitOptions.RemoveEmptyEntries).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        var untracked = new HashSet<string>(untrackedPaths, StringComparer.Ordinal);
        var union = treeEntries.Select(entry => entry.Path)
            .Concat(indexEntries.Select(entry => entry.Path))
            .Concat(untrackedPaths)
            .ToHashSet(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        await RejectUnsupportedOmittedFilesystemEntriesAsync(root, cancellationToken).ConfigureAwait(false);

        var paths = new List<PathState>(union.Length);
        long payloadBytes = 0;
        var presentFiles = 0;
        foreach (var relativePath in union)
        {
            if (!TryResolveInside(root, relativePath, out var fullPath))
            {
                throw new SnapshotScanException($"Path '{relativePath}' escapes the source worktree or contains an unsafe component.");
            }
            if (HasLinkedPathComponent(root, relativePath, includeLeaf: false))
            {
                throw new SnapshotScanException($"Path '{relativePath}' crosses a linked directory; source snapshots do not follow intermediate symlinks.");
            }
            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new SnapshotScanException($"Path '{relativePath}' is a symlink; source snapshots do not copy or follow symlinks.");
            }
            if (Directory.Exists(fullPath))
            {
                throw new SnapshotScanException($"Path '{relativePath}' is a directory where a file representation was expected; this representation is not supported.");
            }
            if (!info.Exists)
            {
                if (ProbeExistingNonRegularKind(fullPath) is { } unsupportedKind)
                {
                    throw new SnapshotScanException($"Path '{relativePath}' is an unsupported {unsupportedKind}; only regular source files can be certified.");
                }
                paths.Add(new PathState(relativePath, PathKind.Absent, untracked.Contains(relativePath), 0, null, null, null));
                continue;
            }
            if ((info.Attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
            {
                throw new SnapshotScanException($"Path '{relativePath}' is not a local regular file.");
            }
            if (info.Length > MaxInputFileBytes)
            {
                throw new SnapshotScanException($"Path '{relativePath}' is {info.Length} bytes, exceeding the per-file snapshot input limit of {MaxInputFileBytes} bytes.");
            }
            presentFiles++;
            if (presentFiles > MaxInputFiles)
            {
                throw new SnapshotScanException($"The source has more than the bounded snapshot input limit of {MaxInputFiles} files.");
            }
            payloadBytes += info.Length;
            if (payloadBytes > MaxInputPayloadBytes)
            {
                throw new SnapshotScanException($"The source payload exceeds the bounded snapshot input limit of {MaxInputPayloadBytes} bytes.");
            }

            uint? mode = null;
            if (!OperatingSystem.IsWindows()) mode = (uint)File.GetUnixFileMode(fullPath);
            var payloadPath = copyPayloads
                ? Path.Combine(store, "payload-" + paths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : null;
            var (sha, bytes) = await HashFileAsync(fullPath, payloadPath, cancellationToken).ConfigureAwait(false);
            if (bytes != info.Length)
            {
                throw new SnapshotScanException($"Path '{relativePath}' changed while it was being read; no mixed state was certified.");
            }
            if (!OperatingSystem.IsWindows() && copyPayloads && payloadPath is not null && mode is { } unixMode)
            {
                File.SetUnixFileMode(payloadPath, (UnixFileMode)unixMode);
            }
            paths.Add(new PathState(relativePath, PathKind.Regular, untracked.Contains(relativePath), bytes, sha, mode, payloadPath));
        }

        var digest = Digest(head, tree, index, untrackedPaths, paths);
        return new SourceScan(head, tree, index, untrackedPaths, paths, presentFiles, payloadBytes, digest);
    }

    private async Task<string?> ValidateInputBoundsBeforeCaptureAsync(string sourceRoot, CancellationToken cancellationToken)
    {
        try
        {
            var indexNul = await git.ListIndexEntriesNulAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
            if (indexNul is null) return "Could not inspect the semantic source index before patch capture.";
            if (indexNul.Length > MaxMetadataChars)
            {
                return $"The source index metadata exceeds the bounded snapshot input limit of {MaxMetadataChars} characters before patch capture.";
            }
            var indexEntries = ParseIndexEntries(indexNul);
            if (indexEntries.Length > MaxInputFiles)
            {
                return $"The source index has more than the bounded snapshot input limit of {MaxInputFiles} files before patch capture.";
            }

            var present = new List<(GitEntry Entry, string FullPath)>();
            foreach (var entry in indexEntries)
            {
                RejectUnsupportedMode(entry.Mode, entry.Path);
                if (!TryResolveInside(sourceRoot, entry.Path, out var fullPath))
                {
                    return $"Path '{entry.Path}' escapes the source worktree or contains an unsafe component.";
                }
                if (HasLinkedPathComponent(sourceRoot, entry.Path, includeLeaf: false))
                {
                    return $"Path '{entry.Path}' crosses a linked directory; source snapshots do not follow intermediate symlinks.";
                }
                var info = new FileInfo(fullPath);
                if (info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    return $"Path '{entry.Path}' is a symlink; source snapshots do not copy or follow symlinks.";
                }
                if (Directory.Exists(fullPath))
                {
                    return $"Path '{entry.Path}' is a directory where a file representation was expected; this representation is not supported.";
                }
                if (!info.Exists) continue;
                if ((info.Attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
                {
                    return $"Path '{entry.Path}' is not a local regular file.";
                }
                present.Add((entry, fullPath));
            }

            var kinds = await ProbeFilesystemKindsAsync(present.Select(item => item.FullPath).ToArray(), cancellationToken).ConfigureAwait(false);
            if (kinds is null) return "Could not classify tracked source files before patch capture; snapshot input bounds are uncertain.";
            long worktreePayloadBytes = 0;
            for (var index = 0; index < present.Count; index++)
            {
                var (entry, fullPath) = present[index];
                if (kinds[index] is { } unsupportedKind)
                {
                    return $"Path '{entry.Path}' is an unsupported {unsupportedKind}; only regular source files can be certified.";
                }
                var length = new FileInfo(fullPath).Length;
                if (length > MaxInputFileBytes)
                {
                    return $"Path '{entry.Path}' is {length} bytes, exceeding the per-file snapshot input limit of {MaxInputFileBytes} bytes before patch capture.";
                }
                worktreePayloadBytes += length;
                if (worktreePayloadBytes > MaxInputPayloadBytes)
                {
                    return $"The tracked source payload exceeds the bounded snapshot input limit of {MaxInputPayloadBytes} bytes before patch capture.";
                }
            }

            var boundaryEntries = new List<(bool Staged, DiffInputEntry Entry)>();
            foreach (var staged in new[] { true, false })
            {
                var raw = await git.ListWorktreeDiffRawNulAsync(sourceRoot, staged, cancellationToken).ConfigureAwait(false);
                if (raw is null) return $"Could not enumerate the {(staged ? "staged" : "unstaged")} source diff metadata before patch capture.";
                if (raw.Length > MaxMetadataChars)
                {
                    return $"The {(staged ? "staged" : "unstaged")} diff metadata exceeds the bounded snapshot input limit of {MaxMetadataChars} characters before patch capture.";
                }
                var entries = ParseDiffRawEntries(raw);
                if (entries.Length > MaxInputFiles)
                {
                    return $"The {(staged ? "staged" : "unstaged")} diff has more than the bounded snapshot input limit of {MaxInputFiles} files before patch capture.";
                }
                foreach (var entry in entries) boundaryEntries.Add((staged, entry));
            }

            var objectIds = boundaryEntries
                .SelectMany(item => new[] { item.Entry.OldObjectId, item.Entry.NewObjectId })
                .Where(id => !IsZeroObjectId(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var blobSizes = await git.GetBlobSizesAsync(sourceRoot, objectIds, cancellationToken).ConfigureAwait(false);
            if (blobSizes is null) return "Could not inspect patch preimage or postimage blob sizes before patch capture; snapshot input bounds are uncertain.";
            long patchInputBytes = 0;
            foreach (var (staged, entry) in boundaryEntries)
            {
                RejectUnsupportedMode(entry.OldMode, entry.Path);
                RejectUnsupportedMode(entry.NewMode, entry.Path);
                foreach (var (objectId, role) in new[] { (entry.OldObjectId, "preimage"), (entry.NewObjectId, "postimage") })
                {
                    if (IsZeroObjectId(objectId)) continue;
                    if (!blobSizes.TryGetValue(objectId, out var size))
                    {
                        return $"Could not inspect the {(staged ? "staged" : "unstaged")} {role} blob for '{entry.Path}'; snapshot input bounds are uncertain.";
                    }
                    if (size > MaxInputFileBytes)
                    {
                        return $"The {(staged ? "staged" : "unstaged")} {role} for '{entry.Path}' is {size} bytes, exceeding the per-file snapshot input limit of {MaxInputFileBytes} bytes before patch capture.";
                    }
                    patchInputBytes += size;
                    if (patchInputBytes > MaxInputPayloadBytes)
                    {
                        return $"The patch input payload exceeds the bounded snapshot input limit of {MaxInputPayloadBytes} bytes before patch capture.";
                    }
                }
            }
            await RejectUnsupportedOmittedFilesystemEntriesAsync(sourceRoot, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (SnapshotScanException e)
        {
            return e.Message;
        }
    }

    private static bool IsZeroObjectId(string objectId) =>
        objectId.Length == 0 || objectId.All(character => character == '0');

    private sealed record DiffInputEntry(string OldMode, string NewMode, string OldObjectId, string NewObjectId, string Status, string Path);

    private static DiffInputEntry[] ParseDiffRawEntries(string nulSeparated)
    {
        var tokens = nulSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var entries = new List<DiffInputEntry>();
        for (var index = 0; index < tokens.Length;)
        {
            var header = tokens[index++];
            var fields = header.StartsWith(':') ? header[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
            if (fields.Length != 5 || index >= tokens.Length)
            {
                throw new SnapshotScanException("git returned malformed diff metadata before patch capture.");
            }
            entries.Add(new DiffInputEntry(fields[0], fields[1], fields[2], fields[3], fields[4], tokens[index++]));
        }
        return entries.ToArray();
    }

    private static async Task<IReadOnlyList<string?>?> ProbeFilesystemKindsAsync(IReadOnlyList<string> fullPaths, CancellationToken cancellationToken)
    {
        var results = new string?[fullPaths.Count];
        if (fullPaths.Count == 0) return results;
        if (OperatingSystem.IsWindows()) return results;
        const int batchSize = 128;
        for (var offset = 0; offset < fullPaths.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, fullPaths.Count - offset);
            var start = new System.Diagnostics.ProcessStartInfo("stat")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.Environment["LC_ALL"] = "C";
            if (OperatingSystem.IsMacOS()) start.ArgumentList.Add("-f"); else start.ArgumentList.Add("-c");
            start.ArgumentList.Add(OperatingSystem.IsMacOS() ? "%HT" : "%F");
            start.ArgumentList.Add("--");
            for (var index = 0; index < count; index++) start.ArgumentList.Add(fullPaths[offset + index]);
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (cancellationToken.IsCancellationRequested) throw;
                return null;
            }
            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) return null;
            var lines = (await stdout.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length != count) return null;
            for (var index = 0; index < count; index++)
            {
                var kind = lines[index].Trim();
                results[offset + index] = kind.Contains("regular", StringComparison.OrdinalIgnoreCase) ? null : kind;
            }
        }
        return results;
    }

    private async Task RejectUnsupportedOmittedFilesystemEntriesAsync(string root, CancellationToken cancellationToken)
    {
        const int maxFilesystemProbeEntries = 16384;
        var pending = new List<(string FullPath, string RelativePath)> { (root, "") };
        var visited = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = new List<(string FullPath, string RelativePath)>();
            var candidates = new List<(string FullPath, string RelativePath, bool IsLink)>();
            foreach (var (directory, relativeDirectory) in pending)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    visited++;
                    if (visited > maxFilesystemProbeEntries)
                    {
                        throw new SnapshotScanException($"The source filesystem scan exceeds the bounded unsupported-file check limit of {maxFilesystemProbeEntries} entries.");
                    }
                    var name = Path.GetFileName(entry);
                    var relative = string.IsNullOrEmpty(relativeDirectory) ? name : relativeDirectory + "/" + name;
                    if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    var file = new FileInfo(entry);
                    var directoryInfo = new DirectoryInfo(entry);
                    var attributes = File.GetAttributes(entry);
                    var isLink = (attributes & FileAttributes.ReparsePoint) != 0
                        || file.LinkTarget is not null || directoryInfo.LinkTarget is not null;
                    var isDirectory = !isLink && (attributes & FileAttributes.Directory) != 0;
                    if (isDirectory)
                    {
                        next.Add((entry, relative));
                        continue;
                    }
                    candidates.Add((entry, relative, isLink));
                }
            }

            var query = next.Select(entry => entry.RelativePath).Concat(candidates.Select(entry => entry.RelativePath)).ToArray();
            var ignored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var batch in query.Chunk(200))
            {
                var batchIgnored = await git.FilterIgnoredPathsAsync(root, batch, cancellationToken).ConfigureAwait(false)
                    ?? throw new SnapshotScanException("Could not evaluate git ignore rules while checking for unsupported omitted source files.");
                ignored.UnionWith(batchIgnored);
            }
            pending = next.Where(entry => !ignored.Contains(entry.RelativePath)).ToList();
            var unignored = candidates.Where(candidate => !ignored.Contains(candidate.RelativePath)).ToArray();
            var kinds = await ProbeFilesystemKindsAsync(unignored.Select(candidate => candidate.FullPath).ToArray(), cancellationToken).ConfigureAwait(false)
                ?? throw new SnapshotScanException("Could not classify omitted filesystem entries while checking unsupported source files.");
            for (var index = 0; index < unignored.Length; index++)
            {
                var candidate = unignored[index];
                if (candidate.IsLink)
                {
                    throw new SnapshotScanException($"Path '{candidate.RelativePath}' is an unsupported symlink; only regular source files can be certified.");
                }
                if (kinds[index] is { } kind)
                {
                    throw new SnapshotScanException($"Path '{candidate.RelativePath}' is an unsupported {kind}; only regular source files can be certified.");
                }
            }
        }
    }

    private static string? ProbeExistingNonRegularKind(string fullPath)
    {
        if (OperatingSystem.IsWindows()) return null;
        var arguments = OperatingSystem.IsMacOS() ? new[] { "-f", "%HT", "--", fullPath } : new[] { "-c", "%F", "--", fullPath };
        var start = new System.Diagnostics.ProcessStartInfo("stat")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return "filesystem object of uncertain kind";
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return "filesystem object of uncertain kind";
            }
            stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) return null;
            var kind = stdout.GetAwaiter().GetResult().Trim();
            if (kind.Contains("regular", StringComparison.OrdinalIgnoreCase)) return null;
            return kind.Length == 0 ? "non-regular filesystem object" : kind;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "filesystem object of uncertain kind";
        }
    }

    private static async Task<(string Sha256, long Bytes)> HashFileAsync(string sourceFile, string? copyTo, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using var output = copyTo is null ? null : new FileStream(copyTo, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
        }
        return (Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), total);
    }

    private sealed record GitEntry(string Mode, string Type, string ObjectId, int Stage, string Path);

    private static GitEntry[] ParseTreeEntries(string nulSeparated)
    {
        return nulSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row =>
        {
            var tab = row.IndexOf('\t');
            var fields = tab < 0 ? [] : row[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tab < 0 || fields.Length != 3) throw new SnapshotScanException("git returned a malformed HEAD tree row while scanning.");
            return new GitEntry(fields[0], fields[1], fields[2], 0, row[(tab + 1)..]);
        }).ToArray();
    }

    private static GitEntry[] ParseIndexEntries(string nulSeparated)
    {
        return nulSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(row =>
        {
            var tab = row.IndexOf('\t');
            var fields = tab < 0 ? [] : row[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tab < 0 || fields.Length != 3 || !int.TryParse(fields[2], out var stage)) throw new SnapshotScanException("git returned a malformed index row while scanning.");
            if (stage != 0) throw new SnapshotScanException("The source index contains unmerged stages; snapshot preparation is uncertain.");
            return new GitEntry(fields[0], "blob", fields[1], stage, row[(tab + 1)..]);
        }).ToArray();
    }

    private static void RejectUnsupportedMode(string mode, string path)
    {
        if (mode == "160000")
        {
            throw new SnapshotScanException($"Path '{path}' is a submodule/gitlink; nested source repositories cannot be reproduced by this snapshot and are explicitly refused.");
        }
        if (mode == "120000")
        {
            throw new SnapshotScanException($"Path '{path}' is a tracked symlink; symlink representations cannot be reproduced safely by this snapshot and are explicitly refused.");
        }
    }

    private static string Digest(string head, string tree, string index, IReadOnlyList<string> untracked, IReadOnlyList<PathState> paths)
    {
        var builder = new StringBuilder();
        builder.Append("scan-v1\n").Append(head).Append('\n')
            .Append(Sha256Text(tree)).Append('\n')
            .Append(Sha256Text(index)).Append('\n');
        foreach (var path in untracked.OrderBy(path => path, StringComparer.Ordinal)) builder.Append("U\x1f").Append(path).Append('\n');
        foreach (var path in paths.OrderBy(path => path.RelativePath, StringComparer.Ordinal))
        {
            builder.Append(path.RelativePath).Append('\x1f')
                .Append(path.Kind).Append('\x1f')
                .Append(path.Length).Append('\x1f')
                .Append(path.UnixMode?.ToString("x8") ?? "-").Append('\x1f')
                .Append(path.Sha256 ?? "-").Append('\n');
        }
        return Sha256Text(builder.ToString());
    }

    private static string Sha256Text(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static async Task WriteManifestAsync(CollabSourceSnapshotState state, SourceScan scan, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("SnapshotId", state.Info.SnapshotId);
            writer.WriteString("Fingerprint", state.Info.Fingerprint);
            writer.WriteString("Head", state.Info.Head);
            writer.WriteString("StagedPatchSha256", state.Info.StagedPatchSha256);
            writer.WriteString("UnstagedPatchSha256", state.Info.UnstagedPatchSha256);
            writer.WriteBoolean("IncludeUncommitted", state.Info.IncludeUncommitted);
            writer.WriteString("scanDigest", scan.Digest);
            writer.WriteNumber("inputFiles", scan.FileCount);
            writer.WriteNumber("inputBytes", scan.PayloadBytes);
            writer.WriteStartArray("entries");
            foreach (var entry in state.Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("path", entry.RelativePath);
                writer.WriteNumber("Length", entry.Length);
                writer.WriteString("sha256", entry.Sha256);
                if (entry.UnixMode is { } unixMode) writer.WriteNumber("unixMode", unixMode);
                else writer.WriteNull("unixMode");
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        await File.WriteAllBytesAsync(
            Path.Combine(state.StoreDirectory, "manifest.json"),
            bytes.ToArray(),
            cancellationToken).ConfigureAwait(false);
    }

    private static string Fingerprint(string head, string stagedSha, string unstagedSha, IReadOnlyList<CollabSourceSnapshotEntry> entries, string scanDigest)
    {
        var builder = new StringBuilder();
        builder.Append("v2\n").Append(head).Append('\n').Append(stagedSha).Append('\n').Append(unstagedSha).Append('\n').Append(scanDigest).Append('\n');
        foreach (var entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            builder.Append(entry.RelativePath).Append('\x1f')
                .Append(entry.Length).Append('\x1f')
                .Append(entry.UnixMode?.ToString("x8") ?? "-").Append('\x1f')
                .Append(entry.Sha256).Append('\n');
        }
        return Sha256Text(builder.ToString());
    }

    private static async Task<string> Sha256FileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TryResolveInside(string root, string relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath.StartsWith('/')
            || relativePath.Contains('\\')
            || relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part => part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var rootFull = Path.GetFullPath(root);
        var candidate = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal)) return false;
        fullPath = candidate;
        return true;
    }

    private static bool HasLinkedPathComponent(string root, string relativePath, bool includeLeaf)
    {
        var current = Path.GetFullPath(root);
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var count = includeLeaf ? parts.Length : Math.Max(0, parts.Length - 1);
        for (var index = 0; index < count; index++)
        {
            current = Path.Combine(current, parts[index]);
            var directory = new DirectoryInfo(current);
            var file = new FileInfo(current);
            if (directory.LinkTarget is not null || file.LinkTarget is not null
                || (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                || (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                return true;
            }
        }
        return false;
    }

    private static long MeasureStoreBytes(string store) =>
        Directory.EnumerateFiles(store, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);

    private static string Normalize(string path) => RealPath.Resolve(Path.GetFullPath(path)).TrimEnd(Path.DirectorySeparatorChar);

    private static bool SamePath(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void DeleteOwnedStore(string? path)
    {
        try
        {
            if (path is null) return;
            var full = Path.GetFullPath(path);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var info = new DirectoryInfo(full);
            if (Path.GetFileName(full).StartsWith("octopus-collab-snapshot-", StringComparison.Ordinal)
                && full.StartsWith(temp, StringComparison.Ordinal)
                && info.LinkTarget is null
                && Directory.Exists(full))
            {
                if (OperatingSystem.IsWindows())
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var attrs = File.GetAttributes(entry);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                            {
                                File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                Directory.Delete(full, recursive: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        List<StoredSnapshot> deleteNow = [];
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var snapshot in _snapshots.Values)
            {
                snapshot.Retired = true;
                if (snapshot.ActiveLeases == 0) deleteNow.Add(snapshot);
            }
            _snapshots.Clear();
        }
        foreach (var snapshot in deleteNow) DeleteOwnedStore(snapshot.State.StoreDirectory);
    }
}
