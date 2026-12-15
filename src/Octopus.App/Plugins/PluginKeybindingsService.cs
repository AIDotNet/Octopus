using Avalonia.Input;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>
/// Pre-parsed O(1) lookup dispatcher for <c>contributes.keybindings</c> (Engine &gt;= 2.7.0).
/// Parses chords once when plugin hosts change (zero allocations per keystroke), blocks bare unmodified
/// printable keys so plugins cannot hijack normal typing, and evaluates <c>when</c> clauses through
/// <see cref="PluginContextService"/>.
/// </summary>
public sealed class PluginKeybindingsService
{
    private readonly PluginManager _manager;
    private readonly PluginContextService _context;
    private readonly bool _isMac;
    private volatile Dictionary<(Key Key, KeyModifiers Modifiers), List<KeybindingEntry>> _table = new();

    public PluginKeybindingsService(PluginManager manager, PluginContextService context)
        : this(manager, context, OperatingSystem.IsMacOS())
    {
    }

    internal PluginKeybindingsService(PluginManager manager, PluginContextService context, bool isMac)
    {
        _manager = manager;
        _context = context;
        _isMac = isMac;
        _manager.HostChanged += (_, _) => Rebuild();
        Rebuild();
    }

    /// <summary>Rebuilds the pre-parsed keybinding index from enabled plugins.</summary>
    public void Rebuild()
    {
        var next = new Dictionary<(Key Key, KeyModifiers Modifiers), List<KeybindingEntry>>();
        foreach (var host in _manager.Hosts)
        {
            if (host.State is PluginHostState.Failed or PluginHostState.Stopped) continue;
            foreach (var kb in host.Manifest.Contributes.Keybindings)
            {
                var spec = _isMac ? (kb.Mac ?? kb.Other) : (kb.Other ?? kb.Mac);
                if (string.IsNullOrWhiteSpace(spec)) continue;
                if (!TryParseChord(spec, out var key, out var mods)) continue;
                // Refuse unmodified non-function keys so plugins can never intercept normal text typing.
                if (mods == KeyModifiers.None && !IsFunctionKey(key)) continue;

                var lookupKey = (key, mods);
                if (!next.TryGetValue(lookupKey, out var list))
                {
                    list = [];
                    next[lookupKey] = list;
                }
                list.Add(new KeybindingEntry(host.Id, kb.Command, kb.When));
            }
        }
        _table = next;
    }

    /// <summary>Matches a key event against registered plugin keybindings; executes the first matching command.</summary>
    public bool TryHandleKeyDown(KeyEventArgs e)
    {
        if (e.Handled) return false;
        var table = _table;
        if (table.Count == 0) return false;

        var normalizedMods = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta);
        if (!table.TryGetValue((e.Key, normalizedMods), out var entries)) return false;

        foreach (var entry in entries)
        {
            if (!_context.EvaluateWhen(entry.When)) continue;
            e.Handled = true;
            _ = ExecuteQuietlyAsync(entry.Command);
            return true;
        }
        return false;
    }

    /// <summary>Parses a key chord string such as <c>cmd+shift+e</c>, <c>ctrl+alt+k</c>, or <c>f8</c>.</summary>
    public static bool TryParseChord(string raw, out Key key, out KeyModifiers modifiers)
    {
        key = Key.None;
        modifiers = KeyModifiers.None;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "cmd" or "meta" or "super" or "command":
                    modifiers |= KeyModifiers.Meta;
                    break;
                case "ctrl" or "control":
                    modifiers |= KeyModifiers.Control;
                    break;
                case "alt" or "opt" or "option":
                    modifiers |= KeyModifiers.Alt;
                    break;
                case "shift":
                    modifiers |= KeyModifiers.Shift;
                    break;
                default:
                    return false;
            }
        }

        return TryParseKey(parts[^1], out key);
    }

    private static bool TryParseKey(string token, out Key key)
    {
        if (token.Length == 1)
        {
            var ch = char.ToUpperInvariant(token[0]);
            if (ch is >= 'A' and <= 'Z')
            {
                key = Key.A + (ch - 'A');
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                key = Key.D0 + (ch - '0');
                return true;
            }
            key = ch switch
            {
                '/' => Key.OemQuestion,
                '.' => Key.OemPeriod,
                ',' => Key.OemComma,
                ';' => Key.OemSemicolon,
                '[' => Key.OemOpenBrackets,
                ']' => Key.OemCloseBrackets,
                '-' => Key.OemMinus,
                '=' => Key.OemPlus,
                '`' => Key.OemTilde,
                _ => Key.None,
            };
            return key != Key.None;
        }

        switch (token.ToLowerInvariant())
        {
            case "enter" or "return": key = Key.Enter; return true;
            case "esc" or "escape": key = Key.Escape; return true;
            case "tab": key = Key.Tab; return true;
            case "space": key = Key.Space; return true;
            case "backspace": key = Key.Back; return true;
            case "delete" or "del": key = Key.Delete; return true;
            case "up": key = Key.Up; return true;
            case "down": key = Key.Down; return true;
            case "left": key = Key.Left; return true;
            case "right": key = Key.Right; return true;
            case "home": key = Key.Home; return true;
            case "end": key = Key.End; return true;
            case "pageup": key = Key.PageUp; return true;
            case "pagedown": key = Key.PageDown; return true;
        }

        if (Enum.TryParse<Key>(token, ignoreCase: true, out var parsed) && parsed != Key.None)
        {
            key = parsed;
            return true;
        }
        key = Key.None;
        return false;
    }

    private static bool IsFunctionKey(Key key) => key is >= Key.F1 and <= Key.F24;

    private async Task ExecuteQuietlyAsync(string commandId)
    {
        try
        {
            await _manager.ExecuteCommandAsync(commandId, []).ConfigureAwait(false);
        }
        catch (Exception e) when (e is PluginApiException or PluginInvokeException or TimeoutException or OperationCanceledException)
        {
        }
    }

    private sealed record KeybindingEntry(string PluginId, string Command, string? When);
}
