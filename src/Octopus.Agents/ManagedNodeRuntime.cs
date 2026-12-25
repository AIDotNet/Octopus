using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Octopus.Platform;

namespace Octopus.Agents;

/// <summary>One official Node.js archive; <see cref="Folder"/> is the single directory inside it.</summary>
internal sealed record NodePackage(string FileName, string Sha256)
{
    public bool IsZip => FileName.EndsWith(".zip", StringComparison.Ordinal);
    public string Folder => FileName[..^(IsZip ? ".zip" : ".tar.gz").Length];
}

/// <summary>
/// A private Node.js inside Octopus' data folder, for npm agents on a computer whose own Node is missing or too old.
/// Agents are installed into its prefix with its own npm, so nothing on the computer changes and no rights are needed.
/// The version and its checksums are fixed here: that is what makes it safe to download from a mirror.
/// </summary>
public sealed class ManagedNodeRuntime
{
    internal const string Version = "26.15.1";
    private const string OfficialSource = "https://nodejs.org/dist/";
    private const string MirrorSource = "https://cdn.npmmirror.com/binaries/node/";
    /// <summary>Marks a folder as made by this class, so that a launch can recognize it from an agent's path alone.</summary>
    private const string MarkerFile = ".octopus-node";
    private const int SlowBytesPerSecond = 200 * 1024;
    private static readonly TimeSpan SpeedCheckAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>From https://nodejs.org/dist/v26.15.1/SHASUMS256.txt; change it together with <see cref="Version"/>.</summary>
    private static readonly Dictionary<string, NodePackage> Packages = new[]
    {
        ("darwin-arm64", ".tar.gz", "61736b6519adcc3142aba5a7cffe0763cd750f96b58a27ea4c95f109d9fe6515"),
        ("darwin-x64", ".tar.gz", "e03baed9ebdf74d98987bff133984d3546458ace517fe6669c6e995ff0c61a32"),
        ("linux-arm64", ".tar.gz", "445cbe20f8dd106dabd470c81bcb0f7758684dac81dc2b68dffcb8af6de927b5"),
        ("linux-x64", ".tar.gz", "1866b4e5a0116e006cdffd40c32980429760613406df18fa5e8900efd0a662cd"),
        ("win-arm64", ".zip", "41319cc1ed09ff2ec785fcc23343867d03e9479c5ebed3546a7fa50fb220729a"),
        ("win-x64", ".zip", "d2547f11d5f9b9d227c73ae32ce7c47ea9acfdf1fe77421268909c5e0c37de1e"),
    }.ToDictionary(p => p.Item1, p => new NodePackage($"node-v{Version}-{p.Item1}{p.Item2}", p.Item3), StringComparer.Ordinal);

    private readonly string _root;
    private readonly bool _isWindows;
    private readonly NodePackage? _package;
    private readonly HttpClient _http;
    private readonly Func<string?>? _npmRegistry;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ManagedNodeRuntime(IAppPaths paths, Func<string?>? npmRegistry = null, TimeProvider? clock = null)
        : this(paths.DataDirectory, OperatingSystem.IsWindows(), PackageForThisMachine(), handler: null, npmRegistry, clock)
    {
    }

    internal ManagedNodeRuntime(
        string dataDirectory, bool isWindows, NodePackage? package, HttpMessageHandler? handler,
        Func<string?>? npmRegistry = null, TimeProvider? clock = null)
    {
        _root = Root(dataDirectory);
        _isWindows = isWindows;
        _package = package;
        _npmRegistry = npmRegistry;
        _clock = clock ?? TimeProvider.System;
        // The body is read with its own stall and speed limits; this covers only the time to the headers.
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = StallTimeout;
    }

    /// <summary>False where Node publishes no build for this system.</summary>
    public bool IsSupported => _package is not null;

    /// <summary>The npm prefix agents are installed into.</summary>
    public string Prefix => Path.Combine(_root, "v" + Version);

    /// <summary>Its npm, whether or not it is there yet.</summary>
    public string NpmPath => _isWindows ? Path.Combine(Prefix, "npm.cmd") : Path.Combine(Prefix, "bin", "npm");

    /// <summary>
    /// The npm cache of installs made with this Node. A failed or timed out install leaves it, so that the next try goes on
    /// from there; it has no other use and is deleted after a success.
    /// </summary>
    internal string NpmCache => Path.Combine(_root, ".npm-cache");

    internal void ClearNpmCache()
    {
        try { if (Directory.Exists(NpmCache)) Directory.Delete(NpmCache, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only disk space; the next success tries again */ }
    }

    /// <summary>True for a path below the prefix of this or an earlier version, or that prefix itself.</summary>
    internal bool Owns(string path) => AgentUpgradePlanner.Normalize(path).StartsWith(
        AgentUpgradePlanner.Normalize(_root) + "/", _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The folders that hold the commands of agents installed this way, the newest Node first.</summary>
    public static IReadOnlyList<string> CommandDirectories(string dataDirectory)
    {
        try
        {
            var root = Root(dataDirectory);
            if (!Directory.Exists(root)) return [];
            return [.. Directory.GetDirectories(root)
                .Where(directory => File.Exists(Path.Combine(directory, MarkerFile)))
                .OrderByDescending(directory => AgentUpgradePlanner.TryParseSemver(Path.GetFileName(directory), out var v) ? v : new Version(0, 0))
                .Select(directory => OperatingSystem.IsWindows() ? directory : Path.Combine(directory, "bin"))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The Node that has to run <paramref name="executable"/>, when that was installed into a managed prefix; else null.</summary>
    public static string? NodeFor(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || Path.GetDirectoryName(executable) is not { Length: > 0 } directory) return null;
        var windows = OperatingSystem.IsWindows();
        var prefix = windows ? directory : Path.GetDirectoryName(directory);
        return prefix is not null && File.Exists(Path.Combine(prefix, MarkerFile))
            ? Path.Combine(directory, windows ? "node.exe" : "node")
            : null;
    }

    /// <summary>
    /// <paramref name="path"/> with the managed Node first when <paramref name="executable"/> belongs to one: its
    /// <c>env node</c> line must not find the older Node of the user. Any other program leaves the value as it is.
    /// </summary>
    public static string? PathFor(string? executable, string? path)
    {
        if (NodeFor(executable) is not { } node || Path.GetDirectoryName(node) is not { } directory) return path;
        return string.IsNullOrEmpty(path) ? directory : directory + Path.PathSeparator + path;
    }

    /// <summary>
    /// Downloads and unpacks Node unless it is there. Throws <see cref="HttpRequestException"/>, <see cref="IOException"/>,
    /// <see cref="InvalidDataException"/> or <see cref="UnauthorizedAccessException"/> when that fails.
    /// </summary>
    public async Task EnsureAsync(Action<ProcessOutputLine>? onLine = null, CancellationToken cancellationToken = default)
    {
        if (_package is not { } package) throw new InvalidDataException("Node.js has no build for this system.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(Path.Combine(Prefix, MarkerFile)) && File.Exists(NpmPath)) return;

            Directory.CreateDirectory(_root);
            // On the same volume as the target, so that the last step is a rename and nothing half-made is ever used.
            var work = Path.Combine(_root, ".tmp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var archive = Path.Combine(work, package.FileName);
                await DownloadAsync(package, archive, onLine, cancellationToken).ConfigureAwait(false);
                onLine?.Invoke(new ProcessOutputLine($"Unpacking Node.js {Version}", IsTransient: false));
                await UnpackAsync(package, archive, work, cancellationToken).ConfigureAwait(false);
                var unpacked = Path.Combine(work, package.Folder);
                await File.WriteAllTextAsync(Path.Combine(unpacked, MarkerFile), Version, cancellationToken).ConfigureAwait(false);
                if (Directory.Exists(Prefix)) Directory.Delete(Prefix, recursive: true);
                Directory.Move(unpacked, Prefix);
            }
            finally
            {
                try { Directory.Delete(work, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only a leftover download */ }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DownloadAsync(NodePackage package, string archive, Action<ProcessOutputLine>? onLine, CancellationToken cancellationToken)
    {
        string[] sources = _npmRegistry?.Invoke()?.Contains("npmmirror", StringComparison.OrdinalIgnoreCase) == true
            ? [MirrorSource, OfficialSource]
            : [OfficialSource, MirrorSource];
        for (var i = 0; ; i++)
        {
            var isLast = i == sources.Length - 1;
            var address = $"{sources[i]}v{Version}/{package.FileName}";
            onLine?.Invoke(new ProcessOutputLine($"Downloading Node.js {Version} from {new Uri(address).Host}", IsTransient: false));
            try
            {
                await DownloadFromAsync(address, package, archive, mayBeSlow: isLast, onLine, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (!isLast && !cancellationToken.IsCancellationRequested
                && e is HttpRequestException or IOException or InvalidDataException)
            {
                onLine?.Invoke(new ProcessOutputLine($"{e.Message} Trying another source.", IsTransient: false));
            }
        }
    }

    private async Task DownloadFromAsync(
        string address, NodePackage package, string archive, bool mayBeSlow, Action<ProcessOutputLine>? onLine, CancellationToken cancellationToken)
    {
        using var stall = new CancellationTokenSource(StallTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stall.Token);
        try
        {
            using var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false))
            await using (var output = File.Create(archive))
            {
                var started = _clock.GetTimestamp();
                var buffer = new byte[128 * 1024];
                long received = 0;
                var shown = -1L;
                int read;
                while ((read = await input.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
                    received += read;
                    var elapsed = _clock.GetElapsedTime(started);
                    if (!mayBeSlow && elapsed > SpeedCheckAfter && received / elapsed.TotalSeconds < SlowBytesPerSecond)
                    {
                        throw new IOException("The download is very slow.");
                    }
                    if (total is > 0 && received * 100 / total.Value is var percent && percent != shown)
                    {
                        shown = percent;
                        onLine?.Invoke(new ProcessOutputLine($"Downloading Node.js {Version}: {percent}%", IsTransient: true));
                    }
                }
            }
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), package.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The downloaded Node.js does not match its checksum.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Connection timed out while downloading Node.js.");
        }
    }

    private static async Task UnpackAsync(NodePackage package, string archive, string directory, CancellationToken cancellationToken)
    {
        if (package.IsZip)
        {
            await ZipFile.ExtractToDirectoryAsync(archive, directory, cancellationToken).ConfigureAwait(false);
            return;
        }
        await using var file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, directory, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
    }

    private static string Root(string dataDirectory) => Path.Combine(dataDirectory, "node");

    private static NodePackage? PackageForThisMachine()
    {
        var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : null;
        var processor = RuntimeInformation.OSArchitecture switch { Architecture.Arm64 => "arm64", Architecture.X64 => "x64", _ => null };
        return Packages.GetValueOrDefault(system + "-" + processor);
    }

    /// <summary>
    /// Whether <paramref name="version"/> is in an npm <c>engines</c> range made of <c>^x.y.z</c> and <c>&gt;=x.y.z</c>
    /// joined by <c>||</c>. Anything else matches nothing, which leads to the managed Node.
    /// </summary>
    internal static bool Satisfies(string? version, string range) =>
        AgentUpgradePlanner.TryParseSemver(version, out var actual)
        && range.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(part =>
            part.StartsWith('^') ? AgentUpgradePlanner.TryParseSemver(part[1..], out var caret) && actual >= caret && actual.Major == caret.Major
            : part.StartsWith(">=", StringComparison.Ordinal) && AgentUpgradePlanner.TryParseSemver(part[2..], out var least) && actual >= least);
}
