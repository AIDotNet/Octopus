namespace Octopus.Core.Fleet;

/// <summary>An asset people can pick. <see cref="Asset"/> is null when the file has <see cref="Errors"/>.</summary>
/// <param name="Key">What is stored for a device: the id, prefixed with <see cref="FleetAssetCatalog.UserPrefix"/> for a person's own assets.</param>
/// <param name="FilePath">Null for built-in assets.</param>
/// <param name="PluginName">The plugin that brings it; null for the person's own and for built-in assets.</param>
public sealed record FleetAssetEntry(
    string Key, string FolderName, FleetAsset? Asset, string? FilePath, IReadOnlyList<FleetAssetError> Errors, string? PluginName = null)
{
    /// <summary>Only a person's own assets are edited in place; of the others they edit a copy.</summary>
    public bool IsEditable => FilePath is not null && PluginName is null;
}

/// <summary>An asset file that an enabled plugin brings along.</summary>
public sealed record FleetPluginAsset(string PluginId, string PluginName, string FilePath);

/// <summary>
/// Built-in assets, those of plugins, and the person's own, which live in one folder each: <c>&lt;root&gt;/&lt;id&gt;/asset.json</c>.
/// </summary>
/// <param name="userDirectory">The folder of the person's own assets.</param>
/// <param name="ofPlugins">Asked whenever the files are looked at; it may be called on any thread.</param>
public sealed class FleetAssetCatalog(string userDirectory, Func<IReadOnlyList<FleetPluginAsset>>? ofPlugins = null)
{
    public const string UserPrefix = "user:";
    public const string PluginPrefix = "plugin:";
    public const string FileName = "asset.json";
    public const string DefaultRoom = "studio";
    public const string DefaultDevice = "laptop";
    private const int MaxUserAssets = 200;
    private const int MaxPluginAssets = 100;

    // Gallery order.
    private static readonly string[] DeviceIds = ["laptop", "mini", "aio", "tower", "rack", "nas", "cloud", "container", "board"];
    private static readonly string[] RoomIds = [DefaultRoom, "server", "terrace"];
    private static readonly Lazy<IReadOnlyList<FleetAssetEntry>> LazyBuiltin = new(LoadBuiltin);

    private IReadOnlyList<FleetAssetEntry> _user = [];
    private IReadOnlyList<FleetAssetEntry> _plugins = [];
    private string? _stamp;

    public static IReadOnlyList<FleetAssetEntry> Builtin => LazyBuiltin.Value;

    public string UserDirectory { get; } = userDirectory;

    public IReadOnlyList<FleetAssetEntry> User => Volatile.Read(ref _user);

    public IReadOnlyList<FleetAssetEntry> Plugins => Volatile.Read(ref _plugins);

    public IEnumerable<FleetAssetEntry> All => Builtin.Concat(Plugins).Concat(User);

    /// <summary>The asset for a stored key, or the default one when it was deleted or no longer loads.</summary>
    public FleetAsset Device(string? key) => Find(key, FleetAsset.DeviceKind) ?? Find(DefaultDevice, FleetAsset.DeviceKind)!;

    public FleetAsset Room(string? key) => Find(key, FleetAsset.RoomKind) ?? Find(DefaultRoom, FleetAsset.RoomKind)!;

    public FleetAsset? Find(string? key, string kind) => All.FirstOrDefault(e => e.Key == key && e.Asset?.Kind == kind)?.Asset;

    /// <summary>Loads the folder again when a file in it was added, changed or removed since the last time.</summary>
    public async Task<bool> ReloadIfChangedAsync(CancellationToken cancellationToken = default)
    {
        if (Stamp() == Volatile.Read(ref _stamp))
        {
            return false;
        }

        await ReloadAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        // Taken first: a file written while this reads is loaded again the next time.
        var stamp = Stamp();
        var entries = new List<FleetAssetEntry>();
        foreach (var folder in ListFolders())
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path))
            {
                continue;
            }

            var name = Path.GetFileName(folder);
            var result = await FleetAssetReader.ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var errors = result.Errors;
            if (result.IsValid && result.Asset!.Id != name)
            {
                errors = [new FleetAssetError("id", $"must match the folder name \"{name}\"")];
            }

            entries.Add(new FleetAssetEntry(UserPrefix + name, name, errors.Count == 0 ? result.Asset : null, path, errors));
        }

        var contributed = new List<FleetAssetEntry>();
        foreach (var file in ListPluginAssets())
        {
            var result = await FleetAssetReader.ReadAsync(file.FilePath, cancellationToken).ConfigureAwait(false);
            var id = result.Asset?.Id is { Length: > 0 } known ? known : Path.GetFileName(Path.GetDirectoryName(file.FilePath)) ?? "";
            var key = $"{PluginPrefix}{file.PluginId}/{id}";
            if (contributed.TrueForAll(e => e.Key != key))
            {
                contributed.Add(new FleetAssetEntry(key, id, result.IsValid ? result.Asset : null, file.FilePath, result.Errors, file.PluginName));
            }
        }

        Volatile.Write(ref _plugins, contributed);
        Volatile.Write(ref _user, entries);
        Volatile.Write(ref _stamp, stamp);
    }

    /// <summary>Saves a copy under a free id and returns its key.</summary>
    public async Task<string> SaveCopyAsync(FleetAsset asset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var id = asset.Id;
        for (var n = 2; Directory.Exists(Path.Combine(UserDirectory, id)) || Builtin.Any(e => e.Key == id); n++)
        {
            var suffix = "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            id = asset.Id[..Math.Min(asset.Id.Length, 40 - suffix.Length)] + suffix;
        }

        var folder = Path.Combine(UserDirectory, id);
        Directory.CreateDirectory(folder);
        foreach (var name in asset is { Folder: not null, Image: { } image } ? image.Files.Distinct() : [])
        {
            File.Copy(Path.Combine(asset.Folder!, name), Path.Combine(folder, name));
        }

        await File.WriteAllTextAsync(Path.Combine(folder, FileName), FleetAssetReader.Write(asset with { Id = id }), cancellationToken).ConfigureAwait(false);
        await ReloadAsync(cancellationToken).ConfigureAwait(false);
        return UserPrefix + id;
    }

    public async Task<string> ReadFileAsync(FleetAssetEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.FilePath is { } path ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)
            : entry.Asset is { } asset ? FleetAssetReader.Write(asset)
            : "";
    }

    /// <summary>What is wrong with a new text for this file; the folder decides the id.</summary>
    public static IReadOnlyList<FleetAssetError> Check(FleetAssetEntry entry, string json, out FleetAsset? asset)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var result = FleetAssetReader.Parse(json, Path.GetDirectoryName(entry.FilePath));
        asset = result.IsValid ? result.Asset : null;
        return asset is not null && asset.Id != entry.FolderName ? [new FleetAssetError("id", $"must stay \"{entry.FolderName}\"")]
            : asset is not null && entry.Asset is { } before && asset.Kind != before.Kind ? [new FleetAssetError("kind", $"must stay \"{before.Kind}\"")]
            : result.Errors;
    }

    public async Task SaveFileAsync(FleetAssetEntry entry, string json, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry is { IsEditable: true, FilePath: { } path })
        {
            await File.WriteAllTextAsync(path, json, cancellationToken).ConfigureAwait(false);
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes one of the person's own assets with its folder.</summary>
    public async Task DeleteAsync(FleetAssetEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsEditable && Path.GetDirectoryName(entry.FilePath) is { } folder && Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        await ReloadAsync(cancellationToken).ConfigureAwait(false);
    }

    private string Stamp() => string.Join('|', ListFolders().Select(static folder => Path.Combine(folder, FileName)).Concat(ListPluginAssets().Select(static p => p.FilePath)).Select(static path =>
    {
        // A missing file has a fixed time long ago. A new picture counts as a change, too.
        var newest = File.GetLastWriteTimeUtc(path).Ticks;
        try
        {
            foreach (var picture in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.png")) newest = Math.Max(newest, File.GetLastWriteTimeUtc(picture).Ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Reading the asset itself reports the problem.
        }

        return FormattableString.Invariant($"{path}:{newest}");
    }));

    private IEnumerable<FleetPluginAsset> ListPluginAssets() => (ofPlugins?.Invoke() ?? []).Take(MaxPluginAssets);

    private IEnumerable<string> ListFolders()
    {
        try
        {
            return Directory.Exists(UserDirectory)
                ? [.. Directory.EnumerateDirectories(UserDirectory).Order(StringComparer.OrdinalIgnoreCase).Take(MaxUserAssets)]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static FleetAssetEntry[] LoadBuiltin() =>
        [.. DeviceIds.Select(static id => Load(FleetAsset.DeviceKind, id)), .. RoomIds.Select(static id => Load(FleetAsset.RoomKind, id))];

    private static FleetAssetEntry Load(string kind, string id)
    {
        using var stream = typeof(FleetAssetCatalog).Assembly.GetManifestResourceStream($"fleet/{kind}/{id}")
            ?? throw new InvalidOperationException($"The built-in asset {id} is missing.");
        using var reader = new StreamReader(stream);
        var result = FleetAssetReader.Parse(reader.ReadToEnd());
        return new FleetAssetEntry(id, id, result.IsValid ? result.Asset : null, null, result.Errors);
    }
}
