using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Octopus.Core.Updates;
using Octopus.Storage;

namespace Octopus.Updates;

public enum CliUpdateStatus
{
    Unknown,
    NotInstalled,
    Checking,
    UpToDate,
    Available,
    Updating,
    Updated,
    Failed,
}

public sealed record CliUpdateSnapshot
{
    public CliUpdateStatus Status { get; init; } = CliUpdateStatus.Unknown;

    public string? BinaryPath { get; init; }

    public AppVersion? InstalledVersion { get; init; }

    public AppVersion? TargetVersion { get; init; }

    public AppVersion? DesktopVersion { get; init; }

    public UpdateChannel Channel { get; init; } = UpdateChannel.Stable;

    public bool IsNewerThanDesktop { get; init; }

    public string? ErrorDetail { get; init; }

    public DateTimeOffset? CheckedAt { get; init; }

    public bool CanUpgrade =>
        Status is CliUpdateStatus.Available or CliUpdateStatus.Failed
        && !string.IsNullOrWhiteSpace(BinaryPath)
        && InstalledVersion is not null
        && TargetVersion is not null
        && TargetVersion > InstalledVersion;
}

public interface ICliUpdateService
{
    CliUpdateSnapshot Current { get; }

    event EventHandler? Changed;

    Task<CliUpdateSnapshot> CheckAsync(CancellationToken cancellationToken = default);

    Task<CliUpdateSnapshot> UpgradeAsync(CancellationToken cancellationToken = default);

    Task<CliUpdateSnapshot?> TryFollowDesktopUpdateAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Detects an officially installed Octopus CLI binary, compares its version against the desktop client's update
/// channel, and downloads, verifies (ECDSA + SHA-256), and replaces the CLI binary safely (#491).
/// Never downgrades a CLI that is already newer than the offered target version, and rolls back to the previous
/// binary if replacement fails (for example, due to file locks or permission errors).
/// </summary>
public sealed class CliUpdateService : ICliUpdateService, IDisposable
{
    private static readonly TimeSpan VersionProbeTimeout = TimeSpan.FromSeconds(4);

    private readonly UpdateOptions _options;
    private readonly ISettingsStore _settings;
    private readonly IUpdateFeed _feed;
    private readonly UpdateDownloader _downloader;
    private readonly TimeProvider _time;
    private readonly Func<string?> _locateBinary;
    private readonly Func<string, CancellationToken, Task<AppVersion?>> _probeVersion;
    private readonly string _target;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _upgradeGate = new(1, 1);
    private CliUpdateSnapshot _snapshot;
    private UpdateOffer? _lastOffer;
    private bool _disposed;

    public CliUpdateService(
        UpdateOptions options,
        ISettingsStore settings,
        IUpdateFeed feed,
        UpdateDownloader downloader,
        TimeProvider? time = null,
        Func<string?>? locateBinary = null,
        Func<string, CancellationToken, Task<AppVersion?>>? probeVersion = null,
        string? targetOverride = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _feed = feed ?? throw new ArgumentNullException(nameof(feed));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _time = time ?? TimeProvider.System;
        _locateBinary = locateBinary ?? LocateInstalledCliBinary;
        _probeVersion = probeVersion ?? ProbeCliVersionAsync;
        _target = string.IsNullOrWhiteSpace(targetOverride) ? ResolveCliTarget() : targetOverride;

        _snapshot = new CliUpdateSnapshot
        {
            Status = CliUpdateStatus.Unknown,
            DesktopVersion = options.CurrentVersion,
            Channel = ResolveChannel(),
        };
    }

    public CliUpdateSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    public event EventHandler? Changed;

    public async Task<CliUpdateSnapshot> CheckAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var channel = ResolveChannel();
        UpdateSnapshot(s => s with
        {
            Status = CliUpdateStatus.Checking,
            Channel = channel,
            DesktopVersion = _options.CurrentVersion,
            ErrorDetail = null,
        });

        try
        {
            var binaryPath = _locateBinary();
            if (string.IsNullOrWhiteSpace(binaryPath) || !File.Exists(binaryPath))
            {
                _lastOffer = null;
                return UpdateSnapshot(s => s with
                {
                    Status = CliUpdateStatus.NotInstalled,
                    BinaryPath = null,
                    InstalledVersion = null,
                    TargetVersion = null,
                    Channel = channel,
                    IsNewerThanDesktop = false,
                    ErrorDetail = null,
                    CheckedAt = _time.GetUtcNow(),
                });
            }

            var installedVersion = await _probeVersion(binaryPath, cancellationToken).ConfigureAwait(false);
            if (installedVersion is null)
            {
                _lastOffer = null;
                return UpdateSnapshot(s => s with
                {
                    Status = CliUpdateStatus.Failed,
                    BinaryPath = binaryPath,
                    InstalledVersion = null,
                    TargetVersion = null,
                    Channel = channel,
                    IsNewerThanDesktop = false,
                    ErrorDetail = "Could not determine the installed Octopus CLI version.",
                    CheckedAt = _time.GetUtcNow(),
                });
            }

            var offer = await _feed.FindAsync(installedVersion, channel, _target, cancellationToken).ConfigureAwait(false);
            var isNewerThanDesktop = _options.CurrentVersion is { } desktopVer && installedVersion > desktopVer;
            if (offer?.Asset is null || offer.Version <= installedVersion)
            {
                _lastOffer = null;
                return UpdateSnapshot(s => s with
                {
                    Status = CliUpdateStatus.UpToDate,
                    BinaryPath = binaryPath,
                    InstalledVersion = installedVersion,
                    TargetVersion = installedVersion,
                    Channel = channel,
                    IsNewerThanDesktop = isNewerThanDesktop,
                    ErrorDetail = null,
                    CheckedAt = _time.GetUtcNow(),
                });
            }

            _lastOffer = offer;
            return UpdateSnapshot(s => s with
            {
                Status = CliUpdateStatus.Available,
                BinaryPath = binaryPath,
                InstalledVersion = installedVersion,
                TargetVersion = offer.Version,
                Channel = channel,
                IsNewerThanDesktop = isNewerThanDesktop,
                ErrorDetail = null,
                CheckedAt = _time.GetUtcNow(),
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or FormatException)
        {
            _lastOffer = null;
            return UpdateSnapshot(s => s with
            {
                Status = CliUpdateStatus.Failed,
                Channel = channel,
                ErrorDetail = ex.Message,
                CheckedAt = _time.GetUtcNow(),
            });
        }
    }

    public async Task<CliUpdateSnapshot> UpgradeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _upgradeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snap = Current;
            if (snap.Status != CliUpdateStatus.Available || _lastOffer?.Asset is null || string.IsNullOrWhiteSpace(snap.BinaryPath))
            {
                snap = await CheckAsync(cancellationToken).ConfigureAwait(false);
            }

            if (snap.Status != CliUpdateStatus.Available
                || _lastOffer?.Asset is not { } asset
                || string.IsNullOrWhiteSpace(snap.BinaryPath)
                || snap.InstalledVersion is null
                || _lastOffer.Version <= snap.InstalledVersion)
            {
                return snap;
            }

            var targetOffer = _lastOffer;
            var binaryPath = snap.BinaryPath;
            UpdateSnapshot(s => s with
            {
                Status = CliUpdateStatus.Updating,
                ErrorDetail = null,
            });

            var tempDir = Directory.CreateTempSubdirectory("octopus-cli-desktop-update-").FullName;
            try
            {
                var archivePath = await _downloader.DownloadAsync(asset, tempDir, progress: null, cancellationToken).ConfigureAwait(false);
                var extractDir = Path.Combine(tempDir, "extract");
                Directory.CreateDirectory(extractDir);
                await ExtractArchiveAsync(archivePath, extractDir, cancellationToken).ConfigureAwait(false);

                var exeName = OperatingSystem.IsWindows() ? "octopus.exe" : "octopus";
                var extractedBinary = Directory.EnumerateFiles(extractDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
                if (extractedBinary is null)
                {
                    return UpdateSnapshot(s => s with
                    {
                        Status = CliUpdateStatus.Failed,
                        ErrorDetail = $"Downloaded CLI archive did not contain {exeName}.",
                    });
                }

                ReplaceBinaryWithRollback(binaryPath, extractedBinary);

                var verifiedVersion = await _probeVersion(binaryPath, cancellationToken).ConfigureAwait(false) ?? targetOffer.Version;
                _lastOffer = null;
                var isNewerThanDesktop = _options.CurrentVersion is { } dv && verifiedVersion > dv;
                return UpdateSnapshot(s => s with
                {
                    Status = CliUpdateStatus.Updated,
                    BinaryPath = binaryPath,
                    InstalledVersion = verifiedVersion,
                    TargetVersion = verifiedVersion,
                    IsNewerThanDesktop = isNewerThanDesktop,
                    ErrorDetail = null,
                    CheckedAt = _time.GetUtcNow(),
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException or FormatException)
            {
                return UpdateSnapshot(s => s with
                {
                    Status = CliUpdateStatus.Failed,
                    ErrorDetail = ex.Message,
                });
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            _upgradeGate.Release();
        }
    }

    public async Task<CliUpdateSnapshot?> TryFollowDesktopUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_settings.Current.Updates.AutoUpdateCliWithApp)
        {
            return null;
        }

        try
        {
            var checkedSnap = await CheckAsync(cancellationToken).ConfigureAwait(false);
            if (checkedSnap.Status == CliUpdateStatus.Available)
            {
                return await UpgradeAsync(cancellationToken).ConfigureAwait(false);
            }

            return checkedSnap;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
        {
            return UpdateSnapshot(s => s with
            {
                Status = CliUpdateStatus.Failed,
                ErrorDetail = ex.Message,
            });
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _upgradeGate.Dispose();
    }

    public static string ResolveCliTarget()
    {
        var os = OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsWindows() ? "win"
            : "linux";
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64",
        };
        return $"cli-{os}-{arch}";
    }

    /// <summary>Extracts an <see cref="AppVersion"/> from <c>octopus --version</c> stdout.</summary>
    public static AppVersion? ParseCliVersionOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var tokens = output.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].Trim().TrimStart('v', 'V');
            if (AppVersion.TryParse(token, out var parsed) && parsed is not null)
            {
                return parsed;
            }
        }

        return null;
    }

    internal static void ReplaceBinaryWithRollback(string targetBinaryPath, string replacementBinaryPath)
    {
        var backupPath = targetBinaryPath + ".prev";
        var movedToBackup = false;
        try
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            File.Move(targetBinaryPath, backupPath, overwrite: true);
            movedToBackup = true;
            File.Copy(replacementBinaryPath, targetBinaryPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    targetBinaryPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        catch
        {
            if (movedToBackup && File.Exists(backupPath) && !File.Exists(targetBinaryPath))
            {
                try
                {
                    File.Move(backupPath, targetBinaryPath, overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }

            throw;
        }
    }

    private UpdateChannel ResolveChannel() =>
        UpdateSettingValues.ResolveChannel(_settings.Current.Updates.Channel, _options.CurrentVersion);

    private CliUpdateSnapshot UpdateSnapshot(Func<CliUpdateSnapshot, CliUpdateSnapshot> update)
    {
        CliUpdateSnapshot next;
        lock (_gate)
        {
            next = update(_snapshot);
            _snapshot = next;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return next;
    }

    private static string? LocateInstalledCliBinary()
    {
        var exeName = OperatingSystem.IsWindows() ? "octopus.exe" : "octopus";
        var candidates = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    candidates.Add(full);
                }
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            foreach (var dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddCandidate(Path.Combine(dir, exeName));
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                AddCandidate(Path.Combine(localAppData, "Octopus", "bin", exeName));
                AddCandidate(Path.Combine(localAppData, "Programs", "OctopusCli", exeName));
            }

            if (!string.IsNullOrWhiteSpace(home))
            {
                AddCandidate(Path.Combine(home, ".local", "bin", exeName));
                AddCandidate(Path.Combine(home, ".octopus", "bin", exeName));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(home))
            {
                AddCandidate(Path.Combine(home, ".local", "bin", exeName));
                AddCandidate(Path.Combine(home, ".octopus", "bin", exeName));
            }

            AddCandidate("/opt/homebrew/bin/octopus");
            AddCandidate("/usr/local/bin/octopus");
        }

        var desktopProcessPath = Environment.ProcessPath;
        var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (!File.Exists(candidate))
            {
                continue;
            }

            // Never mistake the desktop GUI executable itself for the headless CLI binary.
            if (!string.IsNullOrWhiteSpace(desktopProcessPath)
                && string.Equals(Path.GetFullPath(desktopProcessPath), candidate, pathComparison))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static async Task<AppVersion?> ProbeCliVersionAsync(string binaryPath, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(VersionProbeTimeout);

        var startInfo = new ProcessStartInfo
        {
            FileName = binaryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("--version");

        using var proc = Process.Start(startInfo);
        if (proc is null)
        {
            return null;
        }

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return proc.ExitCode == 0
                ? ParseCliVersionOutput(stdout) ?? ParseCliVersionOutput(stderr)
                : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            return null;
        }
    }

    private static async Task ExtractArchiveAsync(string archivePath, string destination, CancellationToken cancellationToken)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, destination, overwriteFiles: true);
            return;
        }

        await using var file = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
    }
}
