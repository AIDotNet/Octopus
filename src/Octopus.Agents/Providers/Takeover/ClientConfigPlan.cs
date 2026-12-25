using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Providers.Takeover.Editing;
using Octopus.Storage;

namespace Octopus.Agents.Providers;

internal sealed record ManagedField(string Path, string? Original, string? Applied, string? RefreshedTimestamp = null)
{
    public bool MatchesApplied(string? current)
    {
        if (current == Applied) return true;
        // Cline refreshes updatedAt and serializes keys in its own order on every launch. A change to
        // any other property (especially the endpoint or credential) still belongs to the user.
        if (RefreshedTimestamp is not { } name || current is null || Applied is null
            || JsonNode.Parse(current) is not JsonObject actual || JsonNode.Parse(Applied) is not JsonObject expected
            || actual[name] is not JsonValue timestamp || !timestamp.TryGetValue<DateTimeOffset>(out _))
        {
            return false;
        }
        actual.Remove(name);
        expected.Remove(name);
        return JsonNode.DeepEquals(actual, expected);
    }
}

internal sealed record ManagedConfig(string File, bool Created, List<ManagedField> Fields, List<string> Containers,
    string? YamlDigest = null, List<YamlUndo>? YamlEdits = null);
internal sealed record PendingFile(string File, string? Before, string? After);

// YAML rendering may change quoting, comments and empty sequences. Keep the replaced spans, not
// the full user document. Only replay offsets if the managed file is still byte-for-byte unchanged.
internal sealed record YamlUndo(int Start, int Length, string Original)
{
    public static YamlUndo Capture(string before, string after)
    {
        var start = before.AsSpan().CommonPrefixLength(after);
        if (start > 0 && char.IsHighSurrogate(before[start - 1])) start--;
        var end = 0;
        while (end < Math.Min(before.Length, after.Length) - start && before[^(end + 1)] == after[^(end + 1)]) end++;
        if (end > 0 && char.IsLowSurrogate(before[^end])) end--;
        return new YamlUndo(start, after.Length - end - start, before[start..^end]);
    }

    public string Apply(string text) => string.Concat(text.AsSpan(0, Start), Original, text.AsSpan(Start + Length));
}

/// <summary>Build the whole change in memory before touching any native file. Never restore an unrelated key.</summary>
internal sealed class ClientConfigPlan
{
    private readonly Dictionary<string, ClientConfigFile> _files = new(StringComparer.Ordinal);
    public TakeoverResult RestoreResult { get; private set; } = TakeoverResult.Restored;
    public List<PendingFile> Changes => [.. _files.Values.Where(f => f.Changed).Select(f => f.Change)];
    public List<ManagedConfig> Managed => [.. _files.Values.Where(f => f.Fields.Count > 0).Select(f => f.Tracked)];

    public ClientConfigFile Edit(string file)
    {
        if (!_files.TryGetValue(file, out var editor))
        {
            editor = new ClientConfigFile(file);
            _files.Add(file, editor);
        }
        return editor;
    }

    public void Restore(IEnumerable<ManagedConfig> previous)
    {
        foreach (var config in previous)
        {
            var editor = Edit(config.File);
            var result = editor.Restore(config);
            if (result == TakeoverResult.EndpointConflict || RestoreResult == TakeoverResult.Restored) RestoreResult = result;
        }
    }

    public static void Write(PendingFile file, bool undo)
    {
        var current = ClientConfigFile.Read(file.File);
        var next = undo ? file.Before : file.After;
        if (current == next) return;
        if (current != (undo ? file.After : file.Before)) throw new IOException("Client configuration changed during update.");
        if (next is null) File.Delete(file.File);
        else AtomicFile.WriteAllBytes(file.File, Encoding.UTF8.GetBytes(next), preserveDirectoryMode: true);
    }
}

internal sealed class ClientConfigFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string _file;
    private readonly string? _before;
    private readonly string _bom;
    private readonly string _extension;
    private readonly List<string> _containers = [];
    private readonly List<YamlUndo> _yamlEdits = [];
    private string _text;
    private bool _created;

    public ClientConfigFile(string file)
    {
        _file = file;
        _extension = Path.GetExtension(file).ToLowerInvariant();
        _before = Read(file);
        _created = _before is null;
        _bom = _before?.StartsWith('\uFEFF') == true ? "\uFEFF" : "";
        _text = _before?[_bom.Length..] ?? "";
    }

    public static string? Read(string file)
    {
        var info = new FileInfo(file);
        if (info.LinkTarget is not null || (info.Exists && info.Length > 8 * 1024 * 1024))
        {
            throw new IOException("Unsupported client configuration file.");
        }
        return info.Exists ? StrictUtf8.GetString(File.ReadAllBytes(file)) : null;
    }

    public List<ManagedField> Fields { get; } = [];
    private string YamlDigest => Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(_text)));
    public ManagedConfig Tracked => _yamlEdits.Count == 0 ? new(_file, _created, Fields, _containers)
        : new(_file, _created, Fields, _containers, YamlDigest, _yamlEdits);
    public PendingFile Change => new(_file, _before, _created && Fields.Count == 0 && Empty ? null : _bom + _text);
    public bool Changed => Change.Before != Change.After;
    public bool Empty => string.IsNullOrWhiteSpace(_text) || (_extension is ".json" or ".jsonc"
        && !_text.Contains("//", StringComparison.Ordinal) && !_text.Contains("/*", StringComparison.Ordinal)
        && JsonNode.Parse(_text) is JsonObject { Count: 0 } or JsonArray { Count: 0 });

    public string? Get(string path) => _extension switch
    {
        ".toml" => TomlEditor.Validated(_text).GetValue(path),
        ".env" => new DotEnvEditor(_text).GetRaw(path),
        ".yml" or ".yaml" => new YamlEditor(_text).GetJsonText(path),
        _ => new JsoncEditor(_text).Get(path)?.ToJsonString(),
    };

    public void Set(string path, string value) => SetRaw(path, _extension switch
    {
        ".toml" => TomlValueText.ForString(value),
        ".env" => DotEnvEditor.FormatValue(value),
        _ => JsonValue.Create(value).ToJsonString(),
    });

    public void SetRaw(string path, string? raw, string? refreshedTimestamp = null)
    {
        var original = Get(path);
        if (original is null && raw is null) return;
        // A whole native provider or model may have its own indentation and JSONC comments.
        // Preserve its source representation while still comparing applied values structurally.
        if (_extension is ".json" or ".jsonc" && original is ['{' or '[', ..])
        {
            original = new JsoncEditor(_text).GetRaw(path);
        }
        if (raw is not null) TrackContainers(path);
        var before = _text;
        Replace(path, raw);
        if (_extension is ".yml" or ".yaml" && before != _text) _yamlEdits.Add(YamlUndo.Capture(before, _text));
        Fields.Add(new ManagedField(path, original, Get(path), refreshedTimestamp));
    }

    private void TrackContainers(string path)
    {
        if (_extension == ".env") return;
        var parts = JsoncEditor.SplitKeyPath(path);
        for (var i = 1; i < parts.Length; i++)
        {
            var parent = string.Join('.', parts, 0, i);
            var exists = _extension switch
            {
                ".toml" => new TomlEditor(_text).TableExists(parent),
                ".yml" or ".yaml" => Get(parent) is not null,
                _ => new JsoncEditor(_text).Has(parent),
            };
            if (!exists && !_containers.Contains(parent)) _containers.Add(parent);
        }
    }

    private void Replace(string path, string? raw)
    {
        switch (_extension)
        {
            case ".toml":
                var toml = TomlEditor.Validated(_text);
                _text = (raw is null ? toml.Remove(path) : toml.Set(path, raw)).Text;
                break;
            case ".env":
                var env = new DotEnvEditor(_text);
                _text = (raw is null ? env.Remove(path) : env.SetRaw(path, raw)).Text;
                break;
            case ".yml" or ".yaml":
                var yaml = new YamlEditor(_text);
                _text = (raw is null ? yaml.Remove(path) : yaml.SetRaw(path, raw)).Text;
                break;
            default:
                var json = new JsoncEditor(_text);
                _text = (raw is null ? json.Remove(path) : json.SetRaw(path, raw)).Text;
                break;
        }
    }

    public TakeoverResult Restore(ManagedConfig config)
    {
        if (_before is null) return TakeoverResult.RestoredWithConflicts;
        _created = config.Created;
        if (config.YamlEdits is { Count: > 0 } edits && config.YamlDigest == YamlDigest)
        {
            foreach (var edit in edits.AsEnumerable().Reverse()) _text = edit.Apply(_text);
            return TakeoverResult.Restored;
        }
        var clean = true;
        // Don't put the old key on an unfamiliar endpoint or discard the only encrypted copy of it.
        // A manually restored original endpoint (including an unset default) is safe to use on retry.
        if (config.Fields.Any(HasUnknownEndpoint) && config.Fields.Any(WouldRestoreCredential))
        {
            return TakeoverResult.EndpointConflict;
        }
        foreach (var field in config.Fields.AsEnumerable().Reverse())
        {
            var current = Get(field.Path);
            if (current == field.Original) continue;
            if (!field.MatchesApplied(current))
            {
                clean = false;
                continue;
            }
            Replace(field.Path, field.Original);
        }
        foreach (var parent in config.Containers.AsEnumerable().Reverse())
        {
            if (_extension == ".toml")
            {
                _text = new TomlEditor(_text).RemoveEmptyTable(parent).Text;
            }
            else if (Get(parent) is "{}" or "[]")
            {
                Replace(parent, null);
            }
        }
        return clean ? TakeoverResult.Restored : TakeoverResult.RestoredWithConflicts;
    }

    private bool HasUnknownEndpoint(ManagedField field)
    {
        if (!field.Path.EndsWith("base_url", StringComparison.OrdinalIgnoreCase)) return false;
        var current = Get(field.Path);
        return current != field.Applied && current != field.Original;
    }

    private bool WouldRestoreCredential(ManagedField field) => field.Original is not null && field.Original != field.Applied
        && (field.Path.EndsWith("_KEY", StringComparison.OrdinalIgnoreCase) || field.Path.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase))
        && Get(field.Path) == field.Applied;
}
