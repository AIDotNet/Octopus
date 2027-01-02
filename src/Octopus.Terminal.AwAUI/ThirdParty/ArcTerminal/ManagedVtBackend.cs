using System.Buffers;
using System.Globalization;
using System.Text;

using AwA.Arc.Terminal;

namespace Octopus.Terminal.AwAUI.ArcTerminal;

/// <summary>
/// Pure-managed VT100/ANSI/xterm terminal state machine implementing <see cref="ITerminalBackend"/>.
/// Supports primary/alternate buffers, scrollback history, SGR 16/256/24-bit TrueColor, cursor styles,
/// OSC 0/2 titles, OSC 8 hyperlinks, OSC 133 prompt markers, CJK wide glyphs, selection, and search.
/// </summary>
internal sealed class ManagedVtBackend : ITerminalBackend
{
    private const int MaxControlPayloadChars = 16 * 1024 * 1024;
    private const int MaxOscPayloadChars = 8 * 1024 * 1024;
    private const int MaxOsc52DecodedBytes = 4 * 1024 * 1024;
    private const int MaxKittyKeyboardStackDepth = 16;

    private enum ParserState : byte
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiParam,
        Osc,
        OscEscape,
        Dcs,
        DcsEscape,
        Apc,
        ApcEscape,
    }

    private sealed class MutableRow
    {
        private const int LinearStyleThreshold = 4;

        public ulong RowId;
        public int Version;
        public ulong[] Cells;
        public List<ResolvedStyle> Styles;
        private Dictionary<ResolvedStyle, int>? _styleLookup;
        private ResolvedStyle _lastStyle;
        private int _lastStyleIndex;
        public Dictionary<int, List<int>>? Graphemes;
        public RowFlags Flags;
        public RowSnapshot? CachedSnapshot;

        public MutableRow(ulong rowId, int cols)
        {
            RowId = rowId;
            Cells = new ulong[cols];
            Styles = [ResolvedStyle.Default];
            _lastStyle = ResolvedStyle.Default;
            _lastStyleIndex = 0;
        }

        public void Recycle(ulong rowId)
        {
            RowId = rowId;
            Version = 0;
            Array.Clear(Cells);
            Styles.Clear();
            Styles.Add(ResolvedStyle.Default);
            _styleLookup = null;
            _lastStyle = ResolvedStyle.Default;
            _lastStyleIndex = 0;
            Graphemes = null;
            Flags = default;
            CachedSnapshot = null;
        }

        public int InternStyle(in ResolvedStyle style)
        {
            if (style.Equals(_lastStyle)) return _lastStyleIndex;

            if (_styleLookup is not null)
            {
                if (_styleLookup.TryGetValue(style, out var cachedIdx))
                {
                    _lastStyle = style;
                    _lastStyleIndex = cachedIdx;
                    return cachedIdx;
                }
            }
            else
            {
                var count = Styles.Count;
                for (var i = 0; i < count; i++)
                {
                    if (Styles[i].Equals(style))
                    {
                        _lastStyle = style;
                        _lastStyleIndex = i;
                        return i;
                    }
                }
            }

            if (Styles.Count >= ushort.MaxValue)
            {
                CompactLiveStyles();
                if (style.Equals(_lastStyle)) return _lastStyleIndex;
                if (_styleLookup is not null && _styleLookup.TryGetValue(style, out var afterCompact))
                {
                    _lastStyle = style;
                    _lastStyleIndex = afterCompact;
                    return afterCompact;
                }
            }

            var idx = Styles.Count;
            Styles.Add(style);
            if (_styleLookup is not null)
            {
                _styleLookup[style] = idx;
            }
            else if (Styles.Count > LinearStyleThreshold)
            {
                var lookup = new Dictionary<ResolvedStyle, int>(Styles.Count * 2);
                for (var i = 0; i < Styles.Count; i++) lookup[Styles[i]] = i;
                _styleLookup = lookup;
            }

            _lastStyle = style;
            _lastStyleIndex = idx;
            return idx;
        }

        private void CompactLiveStyles()
        {
            var compacted = new List<ResolvedStyle>(Math.Min(Styles.Count, Cells.Length + 1)) { ResolvedStyle.Default };
            var lookup = new Dictionary<ResolvedStyle, int>(Math.Min(Styles.Count, Cells.Length + 1))
            {
                [ResolvedStyle.Default] = 0,
            };

            for (var c = 0; c < Cells.Length; c++)
            {
                var cell = Cells[c];
                var oldIdx = TCell.StyleIndex(cell);
                var st = (uint)oldIdx < (uint)Styles.Count ? Styles[oldIdx] : ResolvedStyle.Default;
                if (!lookup.TryGetValue(st, out var newIdx))
                {
                    newIdx = compacted.Count;
                    compacted.Add(st);
                    lookup[st] = newIdx;
                }
                if (newIdx != oldIdx)
                {
                    Cells[c] = (cell & ~(0xFFFFUL << 24)) | ((ulong)(ushort)newIdx << 24);
                }
            }

            Styles.Clear();
            Styles.AddRange(compacted);
            _styleLookup = Styles.Count > LinearStyleThreshold ? lookup : null;
            _lastStyle = ResolvedStyle.Default;
            _lastStyleIndex = 0;
        }

        public void Touch()
        {
            Version++;
            CachedSnapshot = null;
        }

        private static ResolvedStyle NormalizeEraseStyle(in ResolvedStyle eraseStyle)
            => ResolvedStyle.Default with { Background = eraseStyle.Background };

        private void ClearSingleCell(int col)
        {
            Cells[col] = 0;
            Graphemes?.Remove(col);
        }

        public void PrepareOverwrite(int col)
        {
            if ((uint)col >= (uint)Cells.Length) return;
            var width = TCell.Width(Cells[col]);
            if (width == CellWidth.SpacerTail && col > 0)
            {
                ClearSingleCell(col - 1);
            }
            else if (width == CellWidth.Wide && col + 1 < Cells.Length)
            {
                ClearSingleCell(col + 1);
            }
        }

        public void ClearRange(int startCol, int endCol, in ResolvedStyle eraseStyle, bool clearWrapFlags = true)
        {
            var s = Math.Clamp(startCol, 0, Cells.Length);
            var e = Math.Clamp(endCol, 0, Cells.Length);
            if (s >= e) return;

            var bceStyle = NormalizeEraseStyle(eraseStyle);
            var fullRow = s == 0 && e == Cells.Length;
            if (fullRow)
            {
                Styles.Clear();
                Styles.Add(ResolvedStyle.Default);
                _styleLookup = null;
                _lastStyle = ResolvedStyle.Default;
                _lastStyleIndex = 0;
                Graphemes = null;
                Flags &= ~RowFlags.HasHyperlink;
                if (clearWrapFlags)
                {
                    Flags &= ~(RowFlags.SoftWrapped | RowFlags.WrapContinuation);
                }
            }
            else
            {
                if (s > 0 && TCell.Width(Cells[s]) == CellWidth.SpacerTail)
                {
                    ClearSingleCell(s - 1);
                }
                if (e < Cells.Length && TCell.Width(Cells[e - 1]) == CellWidth.Wide)
                {
                    ClearSingleCell(e);
                }
                if (clearWrapFlags)
                {
                    if (e == Cells.Length) Flags &= ~RowFlags.SoftWrapped;
                    if (s == 0) Flags &= ~RowFlags.WrapContinuation;
                }
            }

            var styleIdx = InternStyle(bceStyle);
            var blank = TCell.Pack(0, CellWidth.Narrow, false, styleIdx, SemanticContent.Output, hyperlink: false);
            for (var c = s; c < e; c++)
            {
                Cells[c] = blank;
                Graphemes?.Remove(c);
            }
            Touch();
        }

        public void InsertChars(int col, int count, in ResolvedStyle eraseStyle)
        {
            var len = Cells.Length;
            if (col < 0 || col >= len || count <= 0) return;

            if (TCell.Width(Cells[col]) == CellWidth.SpacerTail)
            {
                if (col > 0) ClearSingleCell(col - 1);
                ClearSingleCell(col);
            }

            var shift = Math.Min(count, len - col);
            var moveCount = len - col - shift;
            if (moveCount > 0)
            {
                Array.Copy(Cells, col, Cells, col + shift, moveCount);
                if (TCell.Width(Cells[len - 1]) == CellWidth.Wide)
                {
                    ClearSingleCell(len - 1);
                }
            }

            if (Graphemes is { Count: > 0 })
            {
                var updated = new Dictionary<int, List<int>>(Graphemes.Count);
                foreach (var kv in Graphemes)
                {
                    if (kv.Key < col)
                    {
                        updated[kv.Key] = kv.Value;
                    }
                    else
                    {
                        var dst = kv.Key + shift;
                        if (dst < len && TCell.HasGrapheme(Cells[dst]))
                        {
                            updated[dst] = kv.Value;
                        }
                    }
                }
                Graphemes = updated.Count > 0 ? updated : null;
            }

            var bceStyle = NormalizeEraseStyle(eraseStyle);
            var styleIdx = InternStyle(bceStyle);
            var blank = TCell.Pack(0, CellWidth.Narrow, false, styleIdx, SemanticContent.Output, hyperlink: false);
            for (var c = col; c < col + shift; c++)
            {
                Cells[c] = blank;
            }

            Flags &= ~RowFlags.SoftWrapped;
            Touch();
        }

        public void DeleteChars(int col, int count, in ResolvedStyle eraseStyle)
        {
            var len = Cells.Length;
            if (col < 0 || col >= len || count <= 0) return;

            if (TCell.Width(Cells[col]) == CellWidth.SpacerTail && col > 0)
            {
                ClearSingleCell(col - 1);
            }

            var del = Math.Min(count, len - col);
            var tailStart = col + del;
            if (tailStart < len && TCell.Width(Cells[tailStart]) == CellWidth.SpacerTail)
            {
                ClearSingleCell(tailStart);
            }

            var moveCount = len - tailStart;
            if (moveCount > 0)
            {
                Array.Copy(Cells, tailStart, Cells, col, moveCount);
            }

            if (Graphemes is { Count: > 0 })
            {
                var updated = new Dictionary<int, List<int>>(Graphemes.Count);
                foreach (var kv in Graphemes)
                {
                    if (kv.Key < col)
                    {
                        updated[kv.Key] = kv.Value;
                    }
                    else if (kv.Key >= tailStart)
                    {
                        var dst = kv.Key - del;
                        if (TCell.HasGrapheme(Cells[dst]))
                        {
                            updated[dst] = kv.Value;
                        }
                    }
                }
                Graphemes = updated.Count > 0 ? updated : null;
            }

            var bceStyle = NormalizeEraseStyle(eraseStyle);
            var styleIdx = InternStyle(bceStyle);
            var blank = TCell.Pack(0, CellWidth.Narrow, false, styleIdx, SemanticContent.Output, hyperlink: false);
            for (var c = len - del; c < len; c++)
            {
                Cells[c] = blank;
            }

            Flags &= ~RowFlags.SoftWrapped;
            Touch();
        }

        public void Resize(int newCols)
        {
            if (Cells.Length == newCols) return;
            var next = new ulong[newCols];
            var copy = Math.Min(Cells.Length, newCols);
            Array.Copy(Cells, next, copy);
            if (newCols < Cells.Length && newCols > 0 && TCell.Width(next[newCols - 1]) == CellWidth.Wide)
            {
                next[newCols - 1] = 0;
                Graphemes?.Remove(newCols - 1);
            }
            if (Graphemes is { Count: > 0 } && newCols < Cells.Length)
            {
                List<int>? toRemove = null;
                foreach (var col in Graphemes.Keys)
                {
                    if (col >= newCols) (toRemove ??= new List<int>()).Add(col);
                }
                if (toRemove is not null)
                {
                    foreach (var col in toRemove) Graphemes.Remove(col);
                }
            }
            Cells = next;
            Touch();
        }

        public RowSnapshot ToSnapshot()
        {
            if (CachedSnapshot is not null) return CachedSnapshot;
            var cellsCopy = new ulong[Cells.Length];
            Array.Copy(Cells, cellsCopy, Cells.Length);
            var stylesCopy = Styles.ToArray();
            Dictionary<int, int[]>? gCopy = null;
            if (Graphemes is { Count: > 0 })
            {
                gCopy = new Dictionary<int, int[]>(Graphemes.Count);
                foreach (var kv in Graphemes) gCopy[kv.Key] = kv.Value.ToArray();
            }

            var hash = ComputeHash(cellsCopy, stylesCopy, gCopy, Flags);
            CachedSnapshot = new RowSnapshot
            {
                RowId = RowId,
                Version = Version,
                ContentHash = hash,
                Cells = cellsCopy,
                Styles = stylesCopy,
                Graphemes = gCopy,
                Flags = Flags,
            };
            return CachedSnapshot;
        }

        private static ulong ComputeHash(ulong[] cells, ResolvedStyle[] styles, Dictionary<int, int[]>? graphemes, RowFlags flags)
        {
            var h = 14695981039346656037UL ^ (ulong)flags;
            for (var i = 0; i < cells.Length; i++)
            {
                h ^= cells[i];
                h *= 1099511628211UL;
            }
            for (var i = 0; i < styles.Length; i++)
            {
                var st = styles[i];
                h ^= st.Foreground.Raw ^ ((ulong)st.Background.Raw << 32);
                h *= 1099511628211UL;
                h ^= ((ulong)st.Flags) | ((ulong)st.Underline << 8) | ((ulong)st.HyperlinkId << 16);
                h *= 1099511628211UL;
            }
            if (graphemes is { Count: > 0 })
            {
                for (var c = 0; c < cells.Length; c++)
                {
                    if (!TCell.HasGrapheme(cells[c]) || !graphemes.TryGetValue(c, out var extra)) continue;
                    h ^= (uint)c;
                    h *= 1099511628211UL;
                    for (var j = 0; j < extra.Length; j++)
                    {
                        h ^= (uint)extra[j];
                        h *= 1099511628211UL;
                    }
                }
            }
            return h;
        }
    }

    /// <summary>
    /// Scrollback rows, oldest first. A full scrollback drops its oldest row for every line printed; with a list that moves every
    /// remaining row, which made heavy output spend most of its time there.
    /// </summary>
    private sealed class RowRing
    {
        private MutableRow?[] _items = [];
        private int _head;

        public int Count { get; private set; }

        public MutableRow this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                return _items[Slot(index)]!;
            }
        }

        public void Add(MutableRow row)
        {
            if (Count == _items.Length)
            {
                var grown = new MutableRow?[Math.Max(16, _items.Length * 2)];
                var first = Math.Min(Count, _items.Length - _head);
                Array.Copy(_items, _head, grown, 0, first);
                Array.Copy(_items, 0, grown, first, Count - first);
                _items = grown;
                _head = 0;
            }

            _items[Slot(Count)] = row;
            Count++;
        }

        public MutableRow RemoveOldest()
        {
            var row = this[0];
            _items[_head] = null;
            _head = Slot(1);
            Count--;
            return row;
        }

        public void Clear()
        {
            Array.Clear(_items);
            _head = 0;
            Count = 0;
        }

        private int Slot(int index)
        {
            var slot = _head + index;
            return slot >= _items.Length ? slot - _items.Length : slot;
        }
    }

    private sealed class ScreenBuffer
    {
        public readonly RowRing Scrollback = new();
        public readonly List<MutableRow> Active = new();
        public readonly KittyGraphicsState Graphics = new();
        public readonly List<KittyKeyboardFlags> KittyKeyboardStack = new();
        public int CursorCol;
        public int CursorRow;
        public int SavedCol;
        public int SavedRow;
        public ResolvedStyle SavedStyle = ResolvedStyle.Default;
        public int ScrollTop;
        public int ScrollBottom;
        public bool WrapPending;
        public long ViewportOffset;
        public bool PinnedToBottom = true;
    }

    private readonly int _maxScrollback;
    private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();
    private readonly List<string> _links = new();
    private readonly Dictionary<string, int> _linkLookup = new(StringComparer.Ordinal);
    private string[] _cachedLinks = [];
    private readonly char[] _csiChars = new char[256];
    private int _csiLen;
    private readonly StringBuilder _oscBuffer = new();
    private readonly StringBuilder _dcsBuffer = new();
    private readonly StringBuilder _apcBuffer = new();
    private bool _oscOverflow;
    private bool _dcsOverflow;
    private bool _apcOverflow;

    private readonly ScreenBuffer _primary = new();
    private readonly ScreenBuffer _alternate = new();
    private ScreenBuffer _current;

    private ulong _nextRowId = 1;
    private long _generation = 1;
    private int _columns;
    private int _rows;
    private ParserState _state = ParserState.Ground;
    private char _escIntermediate;
    private ResolvedStyle _style = ResolvedStyle.Default;
    private SemanticContent _semantic = SemanticContent.Output;
    private bool _cursorVisible = true;
    private bool _cursorBlinking = true;
    private CursorStyle _cursorStyle = CursorStyle.Block;
    private bool _autoWrap = true;
    private bool _originMode;
    private TerminalMouseTrackingMode _mouseTracking = TerminalMouseTrackingMode.None;
    private TerminalMouseEncoding _mouseEncoding = TerminalMouseEncoding.Default;
    private bool _focusReporting;
    private bool _alternateScrollMode = true;
    private bool _synchronizedOutput;
    private bool _pendingSyncFrame;
    private FrameSnapshot? _heldSnapshot;
    private bool _win32InputMode;
    private int _modifyOtherKeysLevel;
    private int _lastPrintedCodepoint;
    private bool _disposed;

    // Selection in absolute row space (0 = oldest scrollback row)
    private bool _hasSelection;
    private bool _rectSelection;
    private long _selStartRow;
    private int _selStartCol;
    private long _selEndRow;
    private int _selEndCol;

    // Search state
    private string _searchNeedle = string.Empty;
    private readonly List<(long AbsRow, int StartCol, int EndCol)> _searchMatches = new();
    private int _selectedMatchIndex = -1;

    public ManagedVtBackend(int columns = 80, int rows = 24, int maxScrollback = 4000)
    {
        _columns = Math.Max(2, columns);
        _rows = Math.Max(1, rows);
        _maxScrollback = Math.Max(0, maxScrollback);
        _current = _primary;
        InitScreen(_primary);
        InitScreen(_alternate);
    }

    public int Columns => _columns;
    public int Rows => _rows;
    public string Title { get; private set; } = string.Empty;
    public bool BracketedPasteMode { get; private set; }
    public bool ApplicationCursorKeys { get; private set; }
    public bool IsAlternateScreen => ReferenceEquals(_current, _alternate);
    public bool IsViewportAtBottom => _current.PinnedToBottom;
    public TerminalPalette Palette { get; set; } = TerminalPalette.DefaultDark;
    public int CellPixelWidth { get; set; } = 8;
    public int CellPixelHeight { get; set; } = 16;
    public int? LastCommandExitCode { get; private set; }

    public TerminalInputModeState InputModes => new(
        ApplicationCursorKeys: ApplicationCursorKeys,
        BracketedPasteMode: BracketedPasteMode,
        MouseTracking: _mouseTracking,
        MouseEncoding: _mouseEncoding,
        FocusReporting: _focusReporting,
        AlternateScrollMode: _alternateScrollMode,
        SynchronizedOutput: _synchronizedOutput,
        Win32InputMode: _win32InputMode,
        ModifyOtherKeysLevel: _modifyOtherKeysLevel,
        KittyKeyboard: CurrentKittyKeyboardFlags);

    private KittyKeyboardFlags CurrentKittyKeyboardFlags
        => _current.KittyKeyboardStack.Count > 0 ? _current.KittyKeyboardStack[^1] : KittyKeyboardFlags.None;

    public event EventHandler? FrameChanged;
    public event EventHandler? Bell;
    public event EventHandler<string>? TitleChanged;
    public event EventHandler<byte[]>? OutputReady;
    public event EventHandler<TerminalShellCommandEvent>? ShellCommandChanged;
    public event EventHandler<TerminalClipboardRequest>? ClipboardRequested;

    private void InitScreen(ScreenBuffer buf)
    {
        buf.Scrollback.Clear();
        buf.Active.Clear();
        buf.Graphics.Reset();
        buf.KittyKeyboardStack.Clear();
        for (var r = 0; r < _rows; r++)
        {
            buf.Active.Add(NewRow());
        }
        buf.CursorCol = 0;
        buf.CursorRow = 0;
        buf.ScrollTop = 0;
        buf.ScrollBottom = _rows - 1;
        buf.WrapPending = false;
        buf.ViewportOffset = 0;
        buf.PinnedToBottom = true;
    }

    private MutableRow NewRow() => new(_nextRowId++, _columns);

    /// <summary>A blank row, made from a discarded one when its width fits. Snapshots own copies of their cells, so none can see the reuse.</summary>
    private MutableRow NewRow(MutableRow? spare)
    {
        if (spare is null || spare.Cells.Length != _columns) return NewRow();
        spare.Recycle(_nextRowId++);
        return spare;
    }

    public void Feed(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        ProcessChars(text.AsSpan());
        FinishFeed();
    }

    public void Feed(ReadOnlySpan<byte> utf8Bytes)
    {
        if (_disposed || utf8Bytes.IsEmpty) return;

        var maxChars = Encoding.UTF8.GetMaxCharCount(utf8Bytes.Length);
        var rented = maxChars > 512 ? ArrayPool<char>.Shared.Rent(maxChars) : null;
        var chars = rented is not null ? rented.AsSpan(0, maxChars) : stackalloc char[512];
        try
        {
            var count = _utf8Decoder.GetChars(utf8Bytes, chars, flush: false);
            ProcessChars(chars[..count]);
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }

        FinishFeed();
    }

    private void ProcessChars(ReadOnlySpan<char> chars)
    {
        var count = chars.Length;
        for (var i = 0; i < count; i++)
        {
            var ch = chars[i];
            if (_state == ParserState.Ground && ch is >= ' ' and <= '~')
            {
                PutAsciiChar(ch);
                continue;
            }

            int cp;
            if (char.IsHighSurrogate(ch) && i + 1 < count && char.IsLowSurrogate(chars[i + 1]))
            {
                cp = char.ConvertToUtf32(ch, chars[++i]);
            }
            else
            {
                cp = ch;
            }

            ProcessCodepoint(cp);
        }
    }

    private void FinishFeed()
    {
        if (_searchNeedle.Length > 0)
        {
            RecomputeSearch();
        }

        _generation++;
        if (_synchronizedOutput)
        {
            _pendingSyncFrame = true;
            return;
        }

        if (_pendingSyncFrame)
        {
            _pendingSyncFrame = false;
        }
        _heldSnapshot = null;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Resize(int columns, int rows)
    {
        columns = Math.Max(2, columns);
        rows = Math.Max(1, rows);
        if (columns == _columns && rows == _rows) return;

        var reflow = columns != _columns;
        _columns = columns;
        _rows = rows;
        _heldSnapshot = null;
        if (reflow) ReflowPrimary();
        else ResizeScreen(_primary);
        ResizeScreen(_alternate);
        if (_searchNeedle.Length > 0)
        {
            RecomputeSearch();
            _selectedMatchIndex = Math.Min(_selectedMatchIndex, _searchMatches.Count - 1);
        }
        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReflowPrimary()
    {
        var buf = _primary;
        long cursor = buf.Scrollback.Count + buf.CursorRow;
        long saved = buf.Scrollback.Count + buf.SavedRow;
        var last = TotalRowsOf(buf) - 1;
        var anchors = new HashSet<long> { cursor, saved, buf.ViewportOffset };
        if (_hasSelection && !IsAlternateScreen)
        {
            anchors.Add(_selStartRow);
            anchors.Add(_selEndRow);
        }
        foreach (var row in buf.Graphics.PlacementRows()) anchors.Add(row);

        // Discard only unused screen padding, otherwise the new wraps push the cursor into history.
        while (last > cursor && !anchors.Contains(last))
        {
            var line = GetAbsoluteRow(buf, last);
            if (line.Flags != RowFlags.None || line.Cells.AsSpan().ContainsAnyExcept(0UL)) break;
            last--;
        }

        var positions = new Dictionary<long, (long Row, int Col)[]>();
        var output = new Queue<MutableRow>();
        long dropped = 0;
        var col = 0;
        MutableRow StartRow(bool continuation)
        {
            if (output.Count >= (long)_maxScrollback + _rows)
            {
                output.Dequeue();
                dropped++;
            }
            var row = NewRow();
            if (continuation) row.Flags = RowFlags.WrapContinuation;
            output.Enqueue(row);
            col = 0;
            return row;
        }

        var dest = StartRow(false);
        for (long r = 0; r <= last; r++)
        {
            var source = GetAbsoluteRow(buf, r);
            var wraps = r < last && (source.Flags & RowFlags.SoftWrapped) != 0
                && (GetAbsoluteRow(buf, r + 1).Flags & RowFlags.WrapContinuation) != 0;
            var length = source.Cells.Length;
            if (!wraps)
            {
                while (length > 0 && source.Cells[length - 1] == 0) length--;
                if (r == cursor) length = Math.Max(length, buf.CursorCol);
            }
            else if (source.Cells[^1] == 0 && TCell.Width(GetAbsoluteRow(buf, r + 1).Cells[0]) == CellWidth.Wide)
            {
                // A wide glyph at the old right margin left an unused padding cell.
                length--;
            }

            var map = anchors.Contains(r) ? new (long Row, int Col)[source.Cells.Length + 1] : null;
            if (map is not null) positions[r] = map;
            for (var c = 0; c < length; c++)
            {
                var cell = source.Cells[c];
                if (col == _columns || (col == _columns - 1 && TCell.Width(cell) == CellWidth.Wide))
                {
                    dest.Flags |= RowFlags.SoftWrapped;
                    dest = StartRow(true);
                }
                map?[c] = (dropped + output.Count - 1, col);
                if (c == 0) dest.Flags |= source.Flags & RowFlags.PromptLine;
                if (TCell.Hyperlink(cell)) dest.Flags |= RowFlags.HasHyperlink;
                if ((cell & (1UL << 43)) != 0) dest.Flags |= RowFlags.KittyPlaceholder;
                var style = dest.InternStyle(source.Styles[TCell.StyleIndex(cell)]);
                dest.Cells[col] = (cell & ~(0xFFFFUL << 24)) | ((ulong)(ushort)style << 24);
                if (source.Graphemes is not null && source.Graphemes.TryGetValue(c, out var extras))
                {
                    (dest.Graphemes ??= new())[col] = extras;
                }
                col++;
            }
            if (length == 0) dest.Flags |= source.Flags & RowFlags.PromptLine;
            if (map is not null)
            {
                for (var c = length; c < map.Length; c++)
                    map[c] = (dropped + output.Count - 1, Math.Min(_columns, col + c - length));
            }
            if (!wraps && r < last) dest = StartRow(false);
        }

        (long Row, int Col) Map(long row, int column)
        {
            if (!positions.TryGetValue(row, out var cells)) return (row, Math.Clamp(column, 0, _columns - 1));
            var point = cells[Math.Clamp(column, 0, cells.Length - 1)];
            return (point.Row, Math.Min(point.Col, _columns - 1));
        }

        buf.Scrollback.Clear();
        buf.Active.Clear();
        while (output.Count > _rows) buf.Scrollback.Add(output.Dequeue());
        buf.Active.AddRange(output);
        while (buf.Active.Count < _rows) buf.Active.Add(NewRow());
        var top = dropped + buf.Scrollback.Count;
        var caret = positions[cursor][buf.CursorCol + (buf.WrapPending ? 1 : 0)];
        buf.CursorRow = (int)Math.Clamp(caret.Row - top, 0, _rows - 1);
        buf.CursorCol = Math.Min(caret.Col, _columns - 1);
        buf.WrapPending = _autoWrap && caret.Col == _columns;
        var restore = Map(saved, buf.SavedCol);
        buf.SavedRow = (int)Math.Clamp(restore.Row - top, 0, _rows - 1);
        buf.SavedCol = restore.Col;
        buf.ScrollTop = 0;
        buf.ScrollBottom = _rows - 1;
        buf.ViewportOffset = Map(buf.ViewportOffset, 0).Row - dropped;
        ClampViewport(buf);
        buf.Graphics.RemapPlacements(Map);
        buf.Graphics.TrimScrollback((int)dropped);
        if (_hasSelection && !IsAlternateScreen)
        {
            (_selStartRow, _selStartCol) = Map(_selStartRow, _selStartCol);
            (_selEndRow, _selEndCol) = Map(_selEndRow, _selEndCol);
            _selStartRow -= dropped;
            _selEndRow -= dropped;
            if (_selStartRow < 0 || _selEndRow < 0) _hasSelection = false;
        }
    }

    private void ResizeScreen(ScreenBuffer buf)
    {
        for (var i = 0; i < buf.Scrollback.Count; i++) buf.Scrollback[i].Resize(_columns);
        foreach (var row in buf.Active) row.Resize(_columns);

        while (buf.Active.Count < _rows)
        {
            buf.Active.Add(NewRow());
        }

        while (buf.Active.Count > _rows)
        {
            if (ReferenceEquals(buf, _primary) && _maxScrollback > 0)
            {
                PushScrollback(buf, buf.Active[0]);
            }
            buf.Active.RemoveAt(0);
            if (buf.CursorRow > 0) buf.CursorRow--;
        }

        buf.CursorCol = Math.Clamp(buf.CursorCol, 0, _columns - 1);
        buf.CursorRow = Math.Clamp(buf.CursorRow, 0, _rows - 1);
        buf.ScrollTop = 0;
        buf.ScrollBottom = _rows - 1;
        buf.WrapPending = false;
        ClampViewport(buf);
    }

    public void Reset()
    {
        _style = ResolvedStyle.Default;
        _semantic = SemanticContent.Output;
        _cursorVisible = true;
        _cursorBlinking = true;
        _cursorStyle = CursorStyle.Block;
        _autoWrap = true;
        _originMode = false;
        BracketedPasteMode = false;
        ApplicationCursorKeys = false;
        _mouseTracking = TerminalMouseTrackingMode.None;
        _mouseEncoding = TerminalMouseEncoding.Default;
        _focusReporting = false;
        _alternateScrollMode = true;
        _synchronizedOutput = false;
        _pendingSyncFrame = false;
        _heldSnapshot = null;
        _win32InputMode = false;
        _modifyOtherKeysLevel = 0;
        _lastPrintedCodepoint = 0;
        LastCommandExitCode = null;
        _state = ParserState.Ground;
        _csiLen = 0;
        ResetControlBuffer(_oscBuffer);
        _oscOverflow = false;
        ResetControlBuffer(_dcsBuffer);
        _dcsOverflow = false;
        ResetControlBuffer(_apcBuffer);
        _apcOverflow = false;
        _current = _primary;
        InitScreen(_primary);
        InitScreen(_alternate);
        ClearSelection();
        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Scroll(ViewportScroll scroll)
    {
        var total = TotalRowsOf(_current);
        var maxOffset = Math.Max(0, total - _rows);
        switch (scroll.Kind)
        {
            case ViewportScrollKind.Top:
                _current.ViewportOffset = 0;
                _current.PinnedToBottom = maxOffset == 0;
                break;
            case ViewportScrollKind.Bottom:
                _current.ViewportOffset = maxOffset;
                _current.PinnedToBottom = true;
                break;
            case ViewportScrollKind.Delta:
                _current.ViewportOffset = Math.Clamp(_current.ViewportOffset + scroll.Amount, 0, maxOffset);
                _current.PinnedToBottom = _current.ViewportOffset >= maxOffset;
                break;
            case ViewportScrollKind.Row:
                _current.ViewportOffset = Math.Clamp(scroll.Amount, 0, maxOffset);
                _current.PinnedToBottom = _current.ViewportOffset >= maxOffset;
                break;
            case ViewportScrollKind.Prompt:
                JumpPrompt(scroll.Amount);
                break;
        }

        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    private void JumpPrompt(long delta)
    {
        var total = TotalRowsOf(_current);
        var maxOffset = Math.Max(0, total - _rows);
        var cur = _current.ViewportOffset;
        var dir = delta < 0 ? -1 : 1;
        var remaining = Math.Abs(delta);
        for (var r = cur + dir; r >= 0 && r < total; r += dir)
        {
            if ((GetAbsoluteRow(_current, r).Flags & RowFlags.PromptLine) != 0)
            {
                cur = r;
                if (--remaining == 0) break;
            }
        }
        _current.ViewportOffset = Math.Clamp(cur, 0, maxOffset);
        _current.PinnedToBottom = _current.ViewportOffset >= maxOffset;
    }

    public void Select(SelectionRequest request)
    {
        var total = TotalRowsOf(_current);
        var top = EffectiveViewportOffset(_current);
        switch (request.Kind)
        {
            case SelectionKind.Range:
                _hasSelection = true;
                _rectSelection = request.Rectangle;
                _selStartRow = Math.Clamp(top + request.Start.Row, 0, Math.Max(0, total - 1));
                _selStartCol = Math.Clamp(request.Start.Column, 0, _columns - 1);
                _selEndRow = Math.Clamp(top + request.End.Row, 0, Math.Max(0, total - 1));
                _selEndCol = Math.Clamp(request.End.Column, 0, _columns - 1);
                break;
            case SelectionKind.Word:
            {
                var absRow = Math.Clamp(top + request.Start.Row, 0, Math.Max(0, total - 1));
                var row = GetAbsoluteRow(_current, absRow);
                var col = Math.Clamp(request.Start.Column, 0, _columns - 1);
                int s = col, e = col;
                while (s > 0 && TerminalUnicode.IsWordChar(TCell.Codepoint(row.Cells[s - 1]))) s--;
                while (e + 1 < _columns && TerminalUnicode.IsWordChar(TCell.Codepoint(row.Cells[e + 1]))) e++;
                _hasSelection = true;
                _rectSelection = false;
                _selStartRow = _selEndRow = absRow;
                _selStartCol = s;
                _selEndCol = e;
                break;
            }
            case SelectionKind.Line:
            {
                var absRow = Math.Clamp(top + request.Start.Row, 0, Math.Max(0, total - 1));
                _hasSelection = true;
                _rectSelection = false;
                _selStartRow = _selEndRow = absRow;
                _selStartCol = 0;
                _selEndCol = _columns - 1;
                break;
            }
            case SelectionKind.All:
                _hasSelection = true;
                _rectSelection = false;
                _selStartRow = 0;
                _selStartCol = 0;
                _selEndRow = Math.Max(0, total - 1);
                _selEndCol = _columns - 1;
                break;
            case SelectionKind.CommandOutput:
            {
                var absRow = Math.Clamp(top + request.Start.Row, 0, Math.Max(0, total - 1));
                var start = absRow;
                while (start > 0 && (GetAbsoluteRow(_current, start).Flags & RowFlags.PromptLine) == 0) start--;
                var end = absRow;
                while (end + 1 < total && (GetAbsoluteRow(_current, end + 1).Flags & RowFlags.PromptLine) == 0) end++;
                _hasSelection = true;
                _rectSelection = false;
                _selStartRow = start;
                _selStartCol = 0;
                _selEndRow = end;
                _selEndCol = _columns - 1;
                break;
            }
        }

        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        if (!_hasSelection) return;
        _hasSelection = false;
        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public string GetSelectedText(TextFormat format = TextFormat.Plain)
    {
        if (!_hasSelection) return string.Empty;
        NormalizeSelection(out var r0, out var c0, out var r1, out var c1);
        var sb = new StringBuilder();
        for (var r = r0; r <= r1; r++)
        {
            var row = GetAbsoluteRow(_current, r);
            var startC = _rectSelection ? Math.Min(c0, c1) : (r == r0 ? c0 : 0);
            var endC = _rectSelection ? Math.Max(c0, c1) : (r == r1 ? c1 : _columns - 1);
            var line = new StringBuilder();
            var lastNonSpace = -1;
            for (var c = startC; c <= endC && c < row.Cells.Length; c++)
            {
                var cell = row.Cells[c];
                if (TCell.Width(cell) == CellWidth.SpacerTail) continue;
                var cp = TCell.Codepoint(cell);
                if (cp == 0 || cp == ' ')
                {
                    line.Append(' ');
                }
                else
                {
                    line.Append(char.ConvertFromUtf32((int)cp));
                    lastNonSpace = line.Length - 1;
                }
            }

            var trimmed = lastNonSpace < 0 ? string.Empty : line.ToString(0, lastNonSpace + 1);
            if (format == TextFormat.Html)
            {
                sb.Append("<span>").Append(System.Net.WebUtility.HtmlEncode(trimmed)).Append("</span>");
            }
            else
            {
                sb.Append(trimmed);
            }

            if (r < r1 && (row.Flags & RowFlags.SoftWrapped) == 0)
            {
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    public void Search(string? needle)
    {
        _searchNeedle = needle ?? string.Empty;
        RecomputeSearch();
        _selectedMatchIndex = _searchMatches.Count > 0 ? _searchMatches.Count - 1 : -1;
        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public void NextMatch()
    {
        if (_searchMatches.Count == 0) return;
        _selectedMatchIndex = (_selectedMatchIndex - 1 + _searchMatches.Count) % _searchMatches.Count;
        ScrollToMatch(_searchMatches[_selectedMatchIndex].AbsRow);
    }

    public void PreviousMatch()
    {
        if (_searchMatches.Count == 0) return;
        _selectedMatchIndex = (_selectedMatchIndex + 1) % _searchMatches.Count;
        ScrollToMatch(_searchMatches[_selectedMatchIndex].AbsRow);
    }

    private void ScrollToMatch(long absRow)
    {
        var total = TotalRowsOf(_current);
        var maxOffset = Math.Max(0, total - _rows);
        var offset = EffectiveViewportOffset(_current);
        if (absRow < offset || absRow >= offset + _rows)
        {
            _current.ViewportOffset = Math.Clamp(absRow - _rows / 2, 0, maxOffset);
            _current.PinnedToBottom = _current.ViewportOffset >= maxOffset;
        }
        _generation++;
        FrameChanged?.Invoke(this, EventArgs.Empty);
    }

    public byte[] EncodeKey(TerminalKeyEvent keyEvent)
        => TerminalInputEncoder.EncodeKey(keyEvent, InputModes);

    public byte[] EncodeMouse(TerminalMouseEvent mouseEvent)
        => TerminalInputEncoder.EncodeMouse(mouseEvent, InputModes);

    public byte[] EncodeFocus(bool focused)
        => TerminalInputEncoder.EncodeFocus(focused, _focusReporting);

    public byte[] EncodeWheel(int deltaLines, int column, int row, TerminalKeyModifiers modifiers = TerminalKeyModifiers.None)
    {
        if (deltaLines == 0)
        {
            return [];
        }

        if (_mouseTracking != TerminalMouseTrackingMode.None)
        {
            var kind = deltaLines < 0 ? TerminalMouseEventKind.WheelUp : TerminalMouseEventKind.WheelDown;
            return EncodeMouse(new TerminalMouseEvent(kind, TerminalMouseButton.None, column, row, modifiers));
        }

        if (IsAlternateScreen && _alternateScrollMode)
        {
            return TerminalInputEncoder.EncodeAlternateScroll(deltaLines, ApplicationCursorKeys);
        }

        return [];
    }

    public FrameSnapshot CaptureFrame()
    {
        if (_synchronizedOutput && _heldSnapshot is not null)
        {
            return _heldSnapshot;
        }

        return BuildFrameSnapshot(renderHeld: _synchronizedOutput);
    }

    private FrameSnapshot BuildFrameSnapshot(bool renderHeld)
    {
        var total = TotalRowsOf(_current);
        var offset = EffectiveViewportOffset(_current);
        var rows = new RowSnapshot[_rows];
        for (var i = 0; i < _rows; i++)
        {
            var absIdx = offset + i;
            rows[i] = absIdx < total ? GetAbsoluteRow(_current, absIdx).ToSnapshot() : NewRow().ToSnapshot();
        }

        // Cursor in viewport coordinates
        long cursorAbsRow = _current.Scrollback.Count + _current.CursorRow;
        var cursorViewRow = (int)(cursorAbsRow - offset);
        var cursorInView = _cursorVisible && cursorViewRow >= 0 && cursorViewRow < _rows;

        // Selection spans in viewport coordinates
        var selSpans = BuildSelectionSpans(offset);

        // Search highlights in viewport coordinates
        var search = BuildSearchHighlights(offset);

        // Inline graphics placements (Sixel / Kitty) in viewport coordinates
        var images = _current.Graphics.CaptureViewportPlacements(offset, _rows, _columns);

        return new FrameSnapshot
        {
            Generation = _generation,
            Columns = _columns,
            Rows = rows,
            Cursor = new CursorState(_current.CursorCol, Math.Clamp(cursorViewRow, 0, _rows - 1), cursorInView, _cursorBlinking, _cursorStyle),
            Palette = Palette,
            Scrollbar = new ScrollbarState(total, offset, _rows),
            Selection = selSpans,
            Search = search,
            Links = _cachedLinks,
            Images = images,
            RenderHeld = renderHeld,
        };
    }

    private CellSpan[] BuildSelectionSpans(long viewportOffset)
    {
        if (!_hasSelection) return [];
        NormalizeSelection(out var r0, out var c0, out var r1, out var c1);
        var spans = new List<CellSpan>();
        for (var vr = 0; vr < _rows; vr++)
        {
            var abs = viewportOffset + vr;
            if (abs < r0 || abs > r1) continue;
            var sc = _rectSelection ? Math.Min(c0, c1) : (abs == r0 ? c0 : 0);
            var ec = _rectSelection ? Math.Max(c0, c1) : (abs == r1 ? c1 : _columns - 1);
            spans.Add(new CellSpan(vr, sc, ec));
        }
        return spans.ToArray();
    }

    private SearchHighlights? BuildSearchHighlights(long viewportOffset)
    {
        if (_searchNeedle.Length == 0) return null;
        var matches = new List<CellSpan>();
        var selected = new List<CellSpan>();
        for (var i = 0; i < _searchMatches.Count; i++)
        {
            var m = _searchMatches[i];
            var vr = (int)(m.AbsRow - viewportOffset);
            if (vr < 0 || vr >= _rows) continue;
            var span = new CellSpan(vr, m.StartCol, m.EndCol);
            matches.Add(span);
            if (i == _selectedMatchIndex) selected.Add(span);
        }
        return new SearchHighlights(matches.ToArray(), selected.ToArray(), _searchMatches.Count, _selectedMatchIndex >= 0 ? _selectedMatchIndex : null);
    }

    private void RecomputeSearch()
    {
        _searchMatches.Clear();
        if (string.IsNullOrEmpty(_searchNeedle)) return;
        var total = TotalRowsOf(_current);
        for (long r = 0; r < total; r++)
        {
            var line = GetAbsoluteRow(_current, r).ToSnapshot().GetPlainText();
            var pos = 0;
            while ((pos = line.IndexOf(_searchNeedle, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                _searchMatches.Add((r, pos, Math.Min(_columns - 1, pos + _searchNeedle.Length - 1)));
                pos += Math.Max(1, _searchNeedle.Length);
            }
        }
    }

    private void NormalizeSelection(out long r0, out int c0, out long r1, out int c1)
    {
        if (_selStartRow < _selEndRow || (_selStartRow == _selEndRow && _selStartCol <= _selEndCol))
        {
            r0 = _selStartRow; c0 = _selStartCol; r1 = _selEndRow; c1 = _selEndCol;
        }
        else
        {
            r0 = _selEndRow; c0 = _selEndCol; r1 = _selStartRow; c1 = _selStartCol;
        }
    }

    private long TotalRowsOf(ScreenBuffer buf) => buf.Scrollback.Count + buf.Active.Count;

    private long EffectiveViewportOffset(ScreenBuffer buf)
    {
        var maxOffset = Math.Max(0, TotalRowsOf(buf) - _rows);
        return buf.PinnedToBottom ? maxOffset : Math.Clamp(buf.ViewportOffset, 0, maxOffset);
    }

    private void ClampViewport(ScreenBuffer buf)
    {
        var maxOffset = Math.Max(0, TotalRowsOf(buf) - _rows);
        buf.ViewportOffset = buf.PinnedToBottom ? maxOffset : Math.Clamp(buf.ViewportOffset, 0, maxOffset);
    }

    private MutableRow GetAbsoluteRow(ScreenBuffer buf, long absIndex)
    {
        if (absIndex < buf.Scrollback.Count) return buf.Scrollback[(int)absIndex];
        var activeIdx = (int)(absIndex - buf.Scrollback.Count);
        return buf.Active[Math.Clamp(activeIdx, 0, buf.Active.Count - 1)];
    }

    /// <summary>Moves a row into the scrollback and returns the row that is no longer on screen or in the scrollback, if any.</summary>
    private MutableRow? PushScrollback(ScreenBuffer buf, MutableRow row)
    {
        if (_maxScrollback <= 0) return row;
        MutableRow? dropped = null;
        if (buf.Scrollback.Count >= _maxScrollback)
        {
            dropped = buf.Scrollback.RemoveOldest();
            buf.Graphics.TrimScrollback(1);
            if (!buf.PinnedToBottom && buf.ViewportOffset > 0) buf.ViewportOffset--;
        }

        buf.Scrollback.Add(row);
        return dropped;
    }

    // ---- VT100/ANSI/xterm State Machine ----

    private void ProcessCodepoint(int cp)
    {
        switch (_state)
        {
            case ParserState.Ground:
                HandleGround(cp);
                break;
            case ParserState.Escape:
                HandleEscape(cp);
                break;
            case ParserState.EscapeIntermediate:
                _state = ParserState.Ground;
                break;
            case ParserState.CsiParam:
                HandleCsiChar(cp);
                break;
            case ParserState.Osc:
                if (cp == 0x07)
                {
                    if (!_oscOverflow) ExecuteOsc(_oscBuffer.ToString());
                    ResetControlBuffer(_oscBuffer);
                    _oscOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_oscBuffer);
                    _oscOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    _state = ParserState.OscEscape;
                }
                else
                {
                    AppendCodepoint(_oscBuffer, cp, MaxOscPayloadChars, ref _oscOverflow);
                }
                break;
            case ParserState.OscEscape:
                if (cp == '\\')
                {
                    if (!_oscOverflow) ExecuteOsc(_oscBuffer.ToString());
                    ResetControlBuffer(_oscBuffer);
                    _oscOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_oscBuffer);
                    _oscOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    // Stay in OscEscape so ESC ESC \ terminates cleanly
                }
                else
                {
                    AppendCodepoint(_oscBuffer, 0x1B, MaxOscPayloadChars, ref _oscOverflow);
                    AppendCodepoint(_oscBuffer, cp, MaxOscPayloadChars, ref _oscOverflow);
                    _state = ParserState.Osc;
                }
                break;
            case ParserState.Dcs:
                if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_dcsBuffer);
                    _dcsOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    _state = ParserState.DcsEscape;
                }
                else
                {
                    AppendCodepoint(_dcsBuffer, cp, MaxControlPayloadChars, ref _dcsOverflow);
                }
                break;
            case ParserState.DcsEscape:
                if (cp == '\\')
                {
                    if (!_dcsOverflow) ExecuteDcs(_dcsBuffer.ToString());
                    ResetControlBuffer(_dcsBuffer);
                    _dcsOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_dcsBuffer);
                    _dcsOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    // Stay in DcsEscape
                }
                else
                {
                    ResetControlBuffer(_dcsBuffer);
                    _dcsOverflow = false;
                    _state = ParserState.Escape;
                    HandleEscape(cp);
                }
                break;
            case ParserState.Apc:
                if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_apcBuffer);
                    _apcOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    _state = ParserState.ApcEscape;
                }
                else
                {
                    AppendCodepoint(_apcBuffer, cp, MaxControlPayloadChars, ref _apcOverflow);
                }
                break;
            case ParserState.ApcEscape:
                if (cp == '\\')
                {
                    if (!_apcOverflow) ExecuteApc(_apcBuffer.ToString());
                    ResetControlBuffer(_apcBuffer);
                    _apcOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp is 0x18 or 0x1A)
                {
                    ResetControlBuffer(_apcBuffer);
                    _apcOverflow = false;
                    _state = ParserState.Ground;
                }
                else if (cp == 0x1B)
                {
                    // Stay in ApcEscape
                }
                else
                {
                    ResetControlBuffer(_apcBuffer);
                    _apcOverflow = false;
                    _state = ParserState.Escape;
                    HandleEscape(cp);
                }
                break;
        }
    }

    private static void AppendCodepoint(StringBuilder sb, int cp, int maxChars, ref bool overflow)
    {
        if (overflow) return;
        var needed = cp <= 0xFFFF ? 1 : 2;
        if (sb.Length + needed > maxChars)
        {
            overflow = true;
            ResetControlBuffer(sb);
            return;
        }

        if (cp <= 0xFFFF)
        {
            sb.Append((char)cp);
        }
        else
        {
            cp -= 0x10000;
            sb.Append((char)(0xD800 + (cp >> 10)));
            sb.Append((char)(0xDC00 + (cp & 0x3FF)));
        }
    }

    private static void ResetControlBuffer(StringBuilder sb)
    {
        sb.Clear();
        if (sb.Capacity > 65536)
        {
            sb.Capacity = 0;
        }
    }

    private void HandleGround(int cp)
    {
        switch (cp)
        {
            case 0x07: // BEL
                _lastPrintedCodepoint = 0;
                Bell?.Invoke(this, EventArgs.Empty);
                return;
            case 0x08: // BS
                _lastPrintedCodepoint = 0;
                _current.WrapPending = false;
                if (_current.CursorCol > 0) _current.CursorCol--;
                return;
            case 0x09: // HT
                _lastPrintedCodepoint = 0;
                _current.WrapPending = false;
                _current.CursorCol = Math.Min(_columns - 1, ((_current.CursorCol / 8) + 1) * 8);
                return;
            case 0x0A: // LF
            case 0x0B: // VT
            case 0x0C: // FF
                _lastPrintedCodepoint = 0;
                LineFeed();
                return;
            case 0x0D: // CR
                _lastPrintedCodepoint = 0;
                _current.CursorCol = 0;
                _current.WrapPending = false;
                return;
            case 0x1B: // ESC
                _state = ParserState.Escape;
                _escIntermediate = '\0';
                return;
        }

        if (cp < 0x20 || cp == 0x7F)
        {
            _lastPrintedCodepoint = 0;
            return;
        }
        PutChar(cp);
    }

    private void HandleEscape(int cp)
    {
        if (cp != '[')
        {
            _lastPrintedCodepoint = 0;
        }

        switch (cp)
        {
            case '[':
                _csiLen = 0;
                _state = ParserState.CsiParam;
                return;
            case ']':
                ResetControlBuffer(_oscBuffer);
                _oscOverflow = false;
                _state = ParserState.Osc;
                return;
            case 'P':
                ResetControlBuffer(_dcsBuffer);
                _dcsOverflow = false;
                _state = ParserState.Dcs;
                return;
            case '_':
                ResetControlBuffer(_apcBuffer);
                _apcOverflow = false;
                _state = ParserState.Apc;
                return;
            case '7': // DECSC
                _current.SavedCol = _current.CursorCol;
                _current.SavedRow = _current.CursorRow;
                _current.SavedStyle = _style;
                _state = ParserState.Ground;
                return;
            case '8': // DECRC
                _current.CursorCol = Math.Clamp(_current.SavedCol, 0, _columns - 1);
                _current.CursorRow = Math.Clamp(_current.SavedRow, 0, _rows - 1);
                _style = _current.SavedStyle;
                _current.WrapPending = false;
                _state = ParserState.Ground;
                return;
            case 'D': // IND
                LineFeed();
                _state = ParserState.Ground;
                return;
            case 'E': // NEL
                _current.CursorCol = 0;
                LineFeed();
                _state = ParserState.Ground;
                return;
            case 'M': // RI
                ReverseIndex();
                _state = ParserState.Ground;
                return;
            case 'c': // RIS
                Reset();
                return;
            case '(':
            case ')':
            case '#':
                _escIntermediate = (char)cp;
                _state = ParserState.EscapeIntermediate;
                return;
            default:
                _state = ParserState.Ground;
                return;
        }
    }

    private void HandleCsiChar(int cp)
    {
        if (cp is >= 0x40 and <= 0x7E)
        {
            var len = _csiLen;
            _csiLen = 0;
            _state = ParserState.Ground;
            ExecuteCsi(_csiChars.AsSpan(0, len), (char)cp);
            return;
        }
        if (cp == 0x1B)
        {
            _csiLen = 0;
            _state = ParserState.Escape;
            return;
        }
        if (cp is 0x18 or 0x1A)
        {
            _csiLen = 0;
            _state = ParserState.Ground;
            return;
        }
        if (_csiLen < _csiChars.Length)
        {
            _csiChars[_csiLen++] = (char)cp;
        }
    }

    private void ExecuteDcs(string payload)
    {
        if (string.IsNullOrEmpty(payload)) return;
        if (TerminalGraphicsDecoder.TryDecodeSixel(payload.AsSpan(), out var decoded))
        {
            var cursorRowAbs = _current.Scrollback.Count + _current.CursorRow;
            var cellW = Math.Max(1, CellPixelWidth);
            var cellH = Math.Max(1, CellPixelHeight);
            _current.Graphics.AddSixelImage(decoded, cursorRowAbs, _current.CursorCol, cellW, cellH, out var advanceRows);
            for (var i = 0; i < advanceRows; i++)
            {
                LineFeed();
            }
        }
    }

    private void ExecuteApc(string payload)
    {
        if (string.IsNullOrEmpty(payload) || payload[0] != 'G') return;
        var cursorRowAbs = _current.Scrollback.Count + _current.CursorRow;
        var cellW = Math.Max(1, CellPixelWidth);
        var cellH = Math.Max(1, CellPixelHeight);
        var reply = _current.Graphics.ProcessApcPayload(
            payload,
            cursorRowAbs,
            _current.CursorCol,
            cellW,
            cellH,
            out var _,
            out var advanceRows);
        EmitReply(reply);
        for (var i = 0; i < advanceRows; i++)
        {
            LineFeed();
        }
    }

    private void EmitReply(string? reply)
    {
        if (!string.IsNullOrEmpty(reply))
        {
            OutputReady?.Invoke(this, Encoding.UTF8.GetBytes(reply));
        }
    }

    private void EmitReply(byte[]? reply)
    {
        if (reply is { Length: > 0 })
        {
            OutputReady?.Invoke(this, reply);
        }
    }

    private void PutAsciiChar(char ch)
    {
        if (_current.WrapPending)
        {
            if (_autoWrap)
            {
                _current.Active[_current.CursorRow].Flags |= RowFlags.SoftWrapped;
                _current.Active[_current.CursorRow].Touch();
                _current.CursorCol = 0;
                LineFeed();
                _current.Active[_current.CursorRow].Flags |= RowFlags.WrapContinuation;
            }
            else
            {
                _current.CursorCol = Math.Max(0, _columns - 1);
            }
            _current.WrapPending = false;
        }

        var row = _current.Active[_current.CursorRow];
        row.PrepareOverwrite(_current.CursorCol);
        var styleIdx = row.InternStyle(_style);
        var hasLink = _style.HyperlinkId > 0;
        if (hasLink) row.Flags |= RowFlags.HasHyperlink;

        row.Cells[_current.CursorCol] = TCell.Pack(
            ch,
            CellWidth.Narrow,
            grapheme: false,
            styleIdx,
            _semantic,
            hasLink);
        row.Graphemes?.Remove(_current.CursorCol);
        row.Touch();
        _lastPrintedCodepoint = ch;

        if (_current.CursorCol + 1 >= _columns)
        {
            _current.CursorCol = _columns - 1;
            _current.WrapPending = _autoWrap;
        }
        else
        {
            _current.CursorCol++;
        }
    }

    private void PutChar(int cp)
    {
        if (cp < 0x80)
        {
            PutAsciiChar((char)cp);
            return;
        }

        if (TerminalUnicode.IsZeroWidth(cp))
        {
            var targetCol = _current.WrapPending ? _columns - 1 : _current.CursorCol - 1;
            if (targetCol < 0) return;

            var r = _current.Active[_current.CursorRow];
            if (TCell.Width(r.Cells[targetCol]) == CellWidth.SpacerTail && targetCol > 0)
            {
                targetCol--;
            }

            var existing = r.Cells[targetCol];
            var baseCp = TCell.Codepoint(existing);
            if (baseCp == 0) return;

            r.Graphemes ??= new Dictionary<int, List<int>>();
            if (!r.Graphemes.TryGetValue(targetCol, out var list))
            {
                list = new List<int>(2);
                r.Graphemes[targetCol] = list;
            }
            list.Add(cp);

            var width = TCell.Width(existing);
            var existingStyleIdx = TCell.StyleIndex(existing);
            var existingSemantic = TCell.Semantic(existing);
            var existingHasLink = TCell.Hyperlink(existing);

            // VS16 promotes a narrow BMP emoji base to wide when room remains on the row.
            if (cp == 0xFE0F && width == CellWidth.Narrow && baseCp >= 0x2300 && targetCol + 1 < _columns)
            {
                r.PrepareOverwrite(targetCol + 1);
                width = CellWidth.Wide;
                r.Cells[targetCol + 1] = TCell.Pack(0, CellWidth.SpacerTail, false, existingStyleIdx, existingSemantic, existingHasLink);
                r.Graphemes.Remove(targetCol + 1);

                if (_current.CursorCol == targetCol + 1)
                {
                    if (targetCol + 2 >= _columns)
                    {
                        _current.CursorCol = _columns - 1;
                        _current.WrapPending = _autoWrap;
                    }
                    else
                    {
                        _current.CursorCol = targetCol + 2;
                    }
                }
            }

            r.Cells[targetCol] = TCell.Pack(
                baseCp,
                width,
                grapheme: true,
                existingStyleIdx,
                existingSemantic,
                existingHasLink);
            r.Touch();
            return;
        }

        var wide = TerminalUnicode.IsWide(cp);
        var cellSpan = wide ? 2 : 1;

        if (_current.WrapPending || (wide && _current.CursorCol == _columns - 1))
        {
            if (_autoWrap)
            {
                var curRow = _current.Active[_current.CursorRow];
                if (wide && !_current.WrapPending && _current.CursorCol == _columns - 1)
                {
                    curRow.PrepareOverwrite(_columns - 1);
                    curRow.Cells[_columns - 1] = 0;
                    curRow.Graphemes?.Remove(_columns - 1);
                }
                curRow.Flags |= RowFlags.SoftWrapped;
                curRow.Touch();
                _current.CursorCol = 0;
                LineFeed();
                _current.Active[_current.CursorRow].Flags |= RowFlags.WrapContinuation;
            }
            else
            {
                _current.CursorCol = Math.Max(0, _columns - cellSpan);
            }
            _current.WrapPending = false;
        }

        var row = _current.Active[_current.CursorRow];
        row.PrepareOverwrite(_current.CursorCol);
        if (wide && _current.CursorCol + 1 < _columns)
        {
            row.PrepareOverwrite(_current.CursorCol + 1);
        }

        var styleIdx = row.InternStyle(_style);
        var hasLink = _style.HyperlinkId > 0;
        if (hasLink) row.Flags |= RowFlags.HasHyperlink;

        row.Cells[_current.CursorCol] = TCell.Pack(
            (uint)cp,
            wide ? CellWidth.Wide : CellWidth.Narrow,
            grapheme: false,
            styleIdx,
            _semantic,
            hasLink);
        row.Graphemes?.Remove(_current.CursorCol);

        if (wide && _current.CursorCol + 1 < _columns)
        {
            row.Cells[_current.CursorCol + 1] = TCell.Pack(0, CellWidth.SpacerTail, false, styleIdx, _semantic, hasLink);
            row.Graphemes?.Remove(_current.CursorCol + 1);
        }
        row.Touch();
        _lastPrintedCodepoint = cp;

        if (_current.CursorCol + cellSpan >= _columns)
        {
            _current.CursorCol = _columns - 1;
            _current.WrapPending = _autoWrap;
        }
        else
        {
            _current.CursorCol += cellSpan;
        }
    }

    private void LineFeed()
    {
        _current.WrapPending = false;
        if (_current.CursorRow == _current.ScrollBottom)
        {
            ScrollUpRegion(_current.ScrollTop, _current.ScrollBottom, 1);
        }
        else if (_current.CursorRow < _rows - 1)
        {
            _current.CursorRow++;
        }
    }

    private void ReverseIndex()
    {
        _current.WrapPending = false;
        if (_current.CursorRow == _current.ScrollTop)
        {
            ScrollDownRegion(_current.ScrollTop, _current.ScrollBottom, 1);
        }
        else if (_current.CursorRow > 0)
        {
            _current.CursorRow--;
        }
    }

    private void ScrollUpRegion(int top, int bottom, int count)
    {
        if (top > bottom) return;
        count = Math.Clamp(count, 1, bottom - top + 1);
        for (var i = 0; i < count; i++)
        {
            var spare = _current.Active[top];
            _current.Active.RemoveAt(top);
            if (top == 0 && ReferenceEquals(_current, _primary))
            {
                spare = PushScrollback(_current, spare);
            }
            _current.Active.Insert(bottom, NewRow(spare));
        }
        ClampViewport(_current);
    }

    private void ScrollDownRegion(int top, int bottom, int count)
    {
        if (top > bottom) return;
        count = Math.Clamp(count, 1, bottom - top + 1);
        for (var i = 0; i < count; i++)
        {
            _current.Active.RemoveAt(bottom);
            _current.Active.Insert(top, NewRow());
        }
    }

    private void ExecuteCsi(ReadOnlySpan<char> rawParams, char final)
    {
        var prefix = '\0';
        var start = 0;
        if (rawParams.Length > 0 && rawParams[0] is '?' or '>' or '=' or '<')
        {
            prefix = rawParams[0];
            start = 1;
        }

        var intermediate = '\0';
        var end = rawParams.Length;
        while (end > start && rawParams[end - 1] is >= (char)0x20 and <= (char)0x2F)
        {
            intermediate = rawParams[end - 1];
            end--;
        }

        var clean = rawParams[start..end];

        if (final == 'm' && prefix == '\0' && intermediate == '\0')
        {
            ApplySgr(clean);
            return;
        }

        if (!(final == 'b' && prefix == '\0' && intermediate == '\0'))
        {
            _lastPrintedCodepoint = 0;
        }

        Span<int> pBuf = stackalloc int[16];
        var pCount = ParseInts(clean, pBuf);
        ReadOnlySpan<int> p = pBuf[..pCount];
        static int GetParam(ReadOnlySpan<int> ps, int idx, int def = 1) => idx < ps.Length && ps[idx] > 0 ? ps[idx] : def;
        static int GetParam0(ReadOnlySpan<int> ps, int idx) => idx < ps.Length ? ps[idx] : 0;

        if (prefix == '?')
        {
            ExecuteQuestionCsi(intermediate, final, p);
            return;
        }

        if (prefix == '>')
        {
            ExecuteGreaterCsi(intermediate, final, p);
            return;
        }

        if (prefix == '=')
        {
            ExecuteEqualsCsi(intermediate, final, p);
            return;
        }

        if (prefix == '<')
        {
            ExecuteLessCsi(intermediate, final, p);
            return;
        }

        if (intermediate == ' ' && final == 'q')
        {
            var shape = GetParam0(p, 0);
            (_cursorStyle, _cursorBlinking) = shape switch
            {
                0 or 1 => (CursorStyle.Block, true),
                2 => (CursorStyle.Block, false),
                3 => (CursorStyle.Underline, true),
                4 => (CursorStyle.Underline, false),
                5 => (CursorStyle.Bar, true),
                6 => (CursorStyle.Bar, false),
                _ => (_cursorStyle, _cursorBlinking),
            };
            return;
        }

        if (intermediate != '\0')
        {
            return;
        }

        if (final == 'c')
        {
            if (GetParam0(p, 0) == 0)
            {
                EmitReply("\x1b[?62;4;22c");
            }
            return;
        }

        if (final == 'n')
        {
            var nMode = GetParam0(p, 0);
            if (nMode == 5)
            {
                EmitReply("\x1b[0n");
            }
            else if (nMode == 6)
            {
                EmitReply(string.Create(CultureInfo.InvariantCulture, $"\x1b[{_current.CursorRow + 1};{_current.CursorCol + 1}R"));
            }
            return;
        }

        if (final != 'b')
        {
            _current.WrapPending = false;
        }

        switch (final)
        {
            case '@': // ICH - Insert Blank Characters
                _current.Active[_current.CursorRow].InsertChars(_current.CursorCol, GetParam(p, 0), _style);
                break;
            case 'A':
            {
                var minRow = _current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom
                    ? _current.ScrollTop
                    : 0;
                _current.CursorRow = Math.Max(minRow, _current.CursorRow - GetParam(p, 0));
                break;
            }
            case 'B':
            case 'e': // VPR - Line Position Relative
            {
                var maxRow = _current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom
                    ? _current.ScrollBottom
                    : _rows - 1;
                _current.CursorRow = Math.Min(maxRow, _current.CursorRow + GetParam(p, 0));
                break;
            }
            case 'C':
            case 'a': // HPR - Character Position Relative
                _current.CursorCol = Math.Min(_columns - 1, _current.CursorCol + GetParam(p, 0));
                break;
            case 'D':
                _current.CursorCol = Math.Max(0, _current.CursorCol - GetParam(p, 0));
                break;
            case 'E':
            {
                var maxRow = _current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom
                    ? _current.ScrollBottom
                    : _rows - 1;
                _current.CursorRow = Math.Min(maxRow, _current.CursorRow + GetParam(p, 0));
                _current.CursorCol = 0;
                break;
            }
            case 'F':
            {
                var minRow = _current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom
                    ? _current.ScrollTop
                    : 0;
                _current.CursorRow = Math.Max(minRow, _current.CursorRow - GetParam(p, 0));
                _current.CursorCol = 0;
                break;
            }
            case 'G':
            case '`': // HPA - Character Position Absolute
                _current.CursorCol = Math.Clamp(GetParam(p, 0) - 1, 0, _columns - 1);
                break;
            case 'I': // CHT - Cursor Forward Tabulation
            {
                var count = GetParam(p, 0);
                var col = _current.CursorCol;
                for (var i = 0; i < count && col < _columns - 1; i++)
                {
                    col = Math.Min(_columns - 1, ((col / 8) + 1) * 8);
                }
                _current.CursorCol = col;
                break;
            }
            case 'P': // DCH - Delete Characters
                _current.Active[_current.CursorRow].DeleteChars(_current.CursorCol, GetParam(p, 0), _style);
                break;
            case 'Z': // CBT - Cursor Backward Tabulation
            {
                var count = GetParam(p, 0);
                var col = _current.CursorCol;
                for (var i = 0; i < count && col > 0; i++)
                {
                    col = Math.Max(0, ((col - 1) / 8) * 8);
                }
                _current.CursorCol = col;
                break;
            }
            case 'b': // REP - Repeat Preceding Graphic Character
            {
                if (_lastPrintedCodepoint != 0)
                {
                    var cp = _lastPrintedCodepoint;
                    var count = Math.Min(GetParam(p, 0), Math.Max(65535, _columns * _rows));
                    if (cp is >= ' ' and <= '~')
                    {
                        for (var i = 0; i < count; i++) PutAsciiChar((char)cp);
                    }
                    else
                    {
                        for (var i = 0; i < count; i++) PutChar(cp);
                    }
                }
                break;
            }
            case 'd':
                _current.CursorRow = Math.Clamp(GetParam(p, 0) - 1, 0, _rows - 1);
                break;
            case 'H':
            case 'f':
            {
                var rowOffset = _originMode ? _current.ScrollTop : 0;
                _current.CursorRow = Math.Clamp(rowOffset + GetParam(p, 0) - 1, 0, _rows - 1);
                _current.CursorCol = Math.Clamp(GetParam(p, 1) - 1, 0, _columns - 1);
                break;
            }
            case 'J':
            {
                var mode = GetParam0(p, 0);
                if (mode == 0)
                {
                    _current.Active[_current.CursorRow].ClearRange(_current.CursorCol, _columns, _style);
                    for (var r = _current.CursorRow + 1; r < _rows; r++) _current.Active[r].ClearRange(0, _columns, _style);
                }
                else if (mode == 1)
                {
                    for (var r = 0; r < _current.CursorRow; r++) _current.Active[r].ClearRange(0, _columns, _style);
                    _current.Active[_current.CursorRow].ClearRange(0, _current.CursorCol + 1, _style);
                }
                else if (mode is 2 or 3)
                {
                    for (var r = 0; r < _rows; r++) _current.Active[r].ClearRange(0, _columns, _style);
                    if (mode == 3) _current.Scrollback.Clear();
                    _current.Graphics.Reset();
                }
                break;
            }
            case 'K':
            {
                var mode = GetParam0(p, 0);
                var row = _current.Active[_current.CursorRow];
                if (mode == 0) row.ClearRange(_current.CursorCol, _columns, _style);
                else if (mode == 1) row.ClearRange(0, _current.CursorCol + 1, _style);
                else if (mode == 2) row.ClearRange(0, _columns, _style);
                break;
            }
            case 'X':
                _current.Active[_current.CursorRow].ClearRange(_current.CursorCol, _current.CursorCol + GetParam(p, 0), _style, clearWrapFlags: false);
                break;
            case 'L':
                if (_current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom)
                {
                    ScrollDownRegion(_current.CursorRow, _current.ScrollBottom, GetParam(p, 0));
                }
                break;
            case 'M':
                if (_current.CursorRow >= _current.ScrollTop && _current.CursorRow <= _current.ScrollBottom)
                {
                    ScrollUpRegion(_current.CursorRow, _current.ScrollBottom, GetParam(p, 0));
                }
                break;
            case 'S':
                ScrollUpRegion(_current.ScrollTop, _current.ScrollBottom, GetParam(p, 0));
                break;
            case 'T':
                ScrollDownRegion(_current.ScrollTop, _current.ScrollBottom, GetParam(p, 0));
                break;
            case 'r':
            {
                var top = Math.Clamp(GetParam(p, 0, 1) - 1, 0, _rows - 1);
                var bot = Math.Clamp((p.Length >= 2 && p[1] > 0 ? p[1] : _rows) - 1, top, _rows - 1);
                _current.ScrollTop = top;
                _current.ScrollBottom = bot;
                _current.CursorCol = 0;
                _current.CursorRow = _originMode ? top : 0;
                break;
            }
            case 's':
                _current.SavedCol = _current.CursorCol;
                _current.SavedRow = _current.CursorRow;
                break;
            case 'u':
                _current.CursorCol = Math.Clamp(_current.SavedCol, 0, _columns - 1);
                _current.CursorRow = Math.Clamp(_current.SavedRow, 0, _rows - 1);
                break;
        }
    }

    private void ExecuteQuestionCsi(char intermediate, char final, ReadOnlySpan<int> p)
    {
        var p0 = p.Length > 0 ? p[0] : 0;

        if (intermediate == '$' && final == 'p')
        {
            var status = QueryDecPrivateMode(p0);
            EmitReply(string.Create(CultureInfo.InvariantCulture, $"\x1b[?{p0};{status}$y"));
            return;
        }

        if (intermediate != '\0')
        {
            return;
        }

        if (final is 'h' or 'l')
        {
            var enable = final == 'h';
            foreach (var mode in p)
            {
                ApplyDecPrivateMode(mode, enable);
            }
            return;
        }

        switch (final)
        {
            case 'n':
                if (p0 == 6)
                {
                    EmitReply(string.Create(CultureInfo.InvariantCulture, $"\x1b[?{_current.CursorRow + 1};{_current.CursorCol + 1}R"));
                }
                break;
            case 'u':
                EmitReply(string.Create(CultureInfo.InvariantCulture, $"\x1b[?{(uint)CurrentKittyKeyboardFlags}u"));
                break;
            case 'm':
                if (p0 == 4)
                {
                    EmitReply(string.Create(CultureInfo.InvariantCulture, $"\x1b[>4;{_modifyOtherKeysLevel}m"));
                }
                break;
        }
    }

    private void ApplyDecPrivateMode(int mode, bool enable)
    {
        switch (mode)
        {
            case 1:
                ApplicationCursorKeys = enable;
                break;
            case 6:
                _originMode = enable;
                _current.CursorCol = 0;
                _current.CursorRow = enable ? _current.ScrollTop : 0;
                break;
            case 7:
                _autoWrap = enable;
                break;
            case 9:
                if (enable) _mouseTracking = TerminalMouseTrackingMode.X10;
                else if (_mouseTracking == TerminalMouseTrackingMode.X10) _mouseTracking = TerminalMouseTrackingMode.None;
                break;
            case 25:
                _cursorVisible = enable;
                break;
            case 47:
                _current = enable ? _alternate : _primary;
                break;
            case 1000:
                if (enable) _mouseTracking = TerminalMouseTrackingMode.Normal;
                else if (_mouseTracking == TerminalMouseTrackingMode.Normal) _mouseTracking = TerminalMouseTrackingMode.None;
                break;
            case 1002:
                if (enable) _mouseTracking = TerminalMouseTrackingMode.ButtonEvent;
                else if (_mouseTracking == TerminalMouseTrackingMode.ButtonEvent) _mouseTracking = TerminalMouseTrackingMode.None;
                break;
            case 1003:
                if (enable) _mouseTracking = TerminalMouseTrackingMode.AnyEvent;
                else if (_mouseTracking == TerminalMouseTrackingMode.AnyEvent) _mouseTracking = TerminalMouseTrackingMode.None;
                break;
            case 1004:
                _focusReporting = enable;
                break;
            case 1005:
                if (enable) _mouseEncoding = TerminalMouseEncoding.Utf8;
                else if (_mouseEncoding == TerminalMouseEncoding.Utf8) _mouseEncoding = TerminalMouseEncoding.Default;
                break;
            case 1006:
                if (enable) _mouseEncoding = TerminalMouseEncoding.Sgr;
                else if (_mouseEncoding == TerminalMouseEncoding.Sgr) _mouseEncoding = TerminalMouseEncoding.Default;
                break;
            case 1007:
                _alternateScrollMode = enable;
                break;
            case 1047:
                if (enable)
                {
                    _current = _alternate;
                }
                else
                {
                    InitScreen(_alternate);
                    _current = _primary;
                }
                break;
            case 1049:
                if (enable)
                {
                    _primary.SavedCol = _primary.CursorCol;
                    _primary.SavedRow = _primary.CursorRow;
                    _current = _alternate;
                    InitScreen(_alternate);
                }
                else
                {
                    _current = _primary;
                    _primary.CursorCol = Math.Clamp(_primary.SavedCol, 0, _columns - 1);
                    _primary.CursorRow = Math.Clamp(_primary.SavedRow, 0, _rows - 1);
                }
                break;
            case 2004:
                BracketedPasteMode = enable;
                break;
            case 2026:
                if (enable)
                {
                    if (!_synchronizedOutput)
                    {
                        _heldSnapshot = BuildFrameSnapshot(renderHeld: true);
                        _synchronizedOutput = true;
                    }
                }
                else if (_synchronizedOutput)
                {
                    _synchronizedOutput = false;
                    _heldSnapshot = null;
                    _pendingSyncFrame = true;
                }
                break;
            case 9001:
                _win32InputMode = enable;
                break;
        }
    }

    private int QueryDecPrivateMode(int mode) => mode switch
    {
        1 => ApplicationCursorKeys ? 1 : 2,
        6 => _originMode ? 1 : 2,
        7 => _autoWrap ? 1 : 2,
        9 => _mouseTracking == TerminalMouseTrackingMode.X10 ? 1 : 2,
        25 => _cursorVisible ? 1 : 2,
        47 or 1047 or 1049 => IsAlternateScreen ? 1 : 2,
        1000 => _mouseTracking == TerminalMouseTrackingMode.Normal ? 1 : 2,
        1002 => _mouseTracking == TerminalMouseTrackingMode.ButtonEvent ? 1 : 2,
        1003 => _mouseTracking == TerminalMouseTrackingMode.AnyEvent ? 1 : 2,
        1004 => _focusReporting ? 1 : 2,
        1005 => _mouseEncoding == TerminalMouseEncoding.Utf8 ? 1 : 2,
        1006 => _mouseEncoding == TerminalMouseEncoding.Sgr ? 1 : 2,
        1007 => _alternateScrollMode ? 1 : 2,
        2004 => BracketedPasteMode ? 1 : 2,
        2026 => _synchronizedOutput ? 1 : 2,
        9001 => _win32InputMode ? 1 : 2,
        _ => 0,
    };

    private void ExecuteGreaterCsi(char intermediate, char final, ReadOnlySpan<int> p)
    {
        if (intermediate != '\0') return;
        var p0 = p.Length > 0 ? p[0] : 0;

        switch (final)
        {
            case 'c':
                if (p0 == 0)
                {
                    EmitReply("\x1b[>1;10;0c");
                }
                break;
            case 'q':
                if (p0 == 0)
                {
                    EmitReply("\x1bP>|AwA.Arc.Terminal 0.3\x1b\\");
                }
                break;
            case 'u':
            {
                var flags = (KittyKeyboardFlags)(uint)Math.Max(0, p0);
                if (_current.KittyKeyboardStack.Count >= MaxKittyKeyboardStackDepth)
                {
                    _current.KittyKeyboardStack.RemoveAt(0);
                }
                _current.KittyKeyboardStack.Add(flags);
                break;
            }
            case 'm':
                if (p.Length == 0)
                {
                    _modifyOtherKeysLevel = 0;
                }
                else if (p[0] == 4)
                {
                    _modifyOtherKeysLevel = p.Length >= 2 ? Math.Clamp(p[1], 0, 2) : 0;
                }
                break;
        }
    }

    private void ExecuteEqualsCsi(char intermediate, char final, ReadOnlySpan<int> p)
    {
        if (intermediate != '\0') return;
        var p0 = p.Length > 0 ? p[0] : 0;

        switch (final)
        {
            case 'c':
                if (p0 == 0)
                {
                    EmitReply("\x1bP!|41774154\x1b\\");
                }
                break;
            case 'u':
            {
                var flags = (KittyKeyboardFlags)(uint)Math.Max(0, p0);
                var mode = p.Length >= 2 && p[1] > 0 ? p[1] : 1;
                if (mode is not (1 or 2 or 3)) break;
                if (_current.KittyKeyboardStack.Count == 0)
                {
                    _current.KittyKeyboardStack.Add(mode == 3 ? KittyKeyboardFlags.None : flags);
                }
                else
                {
                    var top = _current.KittyKeyboardStack.Count - 1;
                    _current.KittyKeyboardStack[top] = mode switch
                    {
                        1 => flags,
                        2 => _current.KittyKeyboardStack[top] | flags,
                        3 => _current.KittyKeyboardStack[top] & ~flags,
                        _ => _current.KittyKeyboardStack[top],
                    };
                }
                break;
            }
        }
    }

    private void ExecuteLessCsi(char intermediate, char final, ReadOnlySpan<int> p)
    {
        if (intermediate != '\0') return;
        if (final == 'u')
        {
            var count = p.Length > 0 && p[0] > 0 ? p[0] : 1;
            var toRemove = Math.Min(count, _current.KittyKeyboardStack.Count);
            if (toRemove > 0)
            {
                _current.KittyKeyboardStack.RemoveRange(_current.KittyKeyboardStack.Count - toRemove, toRemove);
            }
        }
    }

    private void ApplySgr(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty)
        {
            _style = ResolvedStyle.Default with { HyperlinkId = _style.HyperlinkId };
            return;
        }

        var pos = 0;
        Span<int> subBuf = stackalloc int[8];
        while (pos <= raw.Length)
        {
            var token = ReadSemicolonToken(raw, ref pos);
            var colonIdx = token.IndexOf(':');
            if (colonIdx >= 0)
            {
                var subCount = ParseColonInts(token, subBuf);
                var primary = subCount > 0 ? subBuf[0] : 0;
                if (primary == 4)
                {
                    var subMode = subCount > 1 ? subBuf[1] : 1;
                    _style = _style with
                    {
                        Underline = subMode switch
                        {
                            0 => UnderlineStyle.None,
                            1 => UnderlineStyle.Single,
                            2 => UnderlineStyle.Double,
                            3 => UnderlineStyle.Curly,
                            4 => UnderlineStyle.Dotted,
                            5 => UnderlineStyle.Dashed,
                            _ => UnderlineStyle.Single,
                        },
                    };
                    continue;
                }
                if (primary is 38 or 48 or 58 && subCount >= 3)
                {
                    ApplyColonColor(primary, subBuf[..subCount]);
                    continue;
                }
            }

            var code = ParseInt(token, 0);
            switch (code)
            {
                case 0: _style = ResolvedStyle.Default with { HyperlinkId = _style.HyperlinkId }; break;
                case 1: _style = _style with { Flags = _style.Flags | StyleFlags.Bold }; break;
                case 2: _style = _style with { Flags = _style.Flags | StyleFlags.Faint }; break;
                case 3: _style = _style with { Flags = _style.Flags | StyleFlags.Italic }; break;
                case 4: _style = _style with { Underline = UnderlineStyle.Single }; break;
                case 5 or 6: _style = _style with { Flags = _style.Flags | StyleFlags.Blink }; break;
                case 7: _style = _style with { Flags = _style.Flags | StyleFlags.Inverse }; break;
                case 8: _style = _style with { Flags = _style.Flags | StyleFlags.Invisible }; break;
                case 9: _style = _style with { Flags = _style.Flags | StyleFlags.Strikethrough }; break;
                case 21: _style = _style with { Underline = UnderlineStyle.Double }; break;
                case 22: _style = _style with { Flags = _style.Flags & ~(StyleFlags.Bold | StyleFlags.Faint) }; break;
                case 23: _style = _style with { Flags = _style.Flags & ~StyleFlags.Italic }; break;
                case 24: _style = _style with { Underline = UnderlineStyle.None }; break;
                case 25: _style = _style with { Flags = _style.Flags & ~StyleFlags.Blink }; break;
                case 27: _style = _style with { Flags = _style.Flags & ~StyleFlags.Inverse }; break;
                case 28: _style = _style with { Flags = _style.Flags & ~StyleFlags.Invisible }; break;
                case 29: _style = _style with { Flags = _style.Flags & ~StyleFlags.Strikethrough }; break;
                case >= 30 and <= 37: _style = _style with { Foreground = TerminalColor.Palette((byte)(code - 30)) }; break;
                case 38:
                    if (TryReadExtendedColor(raw, ref pos, out var fg)) _style = _style with { Foreground = fg };
                    break;
                case 39: _style = _style with { Foreground = TerminalColor.Default }; break;
                case >= 40 and <= 47: _style = _style with { Background = TerminalColor.Palette((byte)(code - 40)) }; break;
                case 48:
                    if (TryReadExtendedColor(raw, ref pos, out var bg)) _style = _style with { Background = bg };
                    break;
                case 49: _style = _style with { Background = TerminalColor.Default }; break;
                case 53: _style = _style with { Flags = _style.Flags | StyleFlags.Overline }; break;
                case 55: _style = _style with { Flags = _style.Flags & ~StyleFlags.Overline }; break;
                case 58:
                    if (TryReadExtendedColor(raw, ref pos, out var ul)) _style = _style with { UnderlineColor = ul };
                    break;
                case 59: _style = _style with { UnderlineColor = TerminalColor.Default }; break;
                case >= 90 and <= 97: _style = _style with { Foreground = TerminalColor.Palette((byte)(code - 90 + 8)) }; break;
                case >= 100 and <= 107: _style = _style with { Background = TerminalColor.Palette((byte)(code - 100 + 8)) }; break;
            }
        }
    }

    private void ApplyColonColor(int target, ReadOnlySpan<int> sub)
    {
        var mode = sub.Length > 1 ? sub[1] : -1;
        var color = TerminalColor.Default;
        if (mode == 5 && sub.Length >= 3)
        {
            color = TerminalColor.Palette((byte)Math.Clamp(sub[2], 0, 255));
        }
        else if (mode == 2 && sub.Length >= 5)
        {
            var offset = sub.Length >= 6 ? 3 : 2;
            color = TerminalColor.Rgb(
                (byte)Math.Clamp(sub[offset], 0, 255),
                (byte)Math.Clamp(sub[offset + 1], 0, 255),
                (byte)Math.Clamp(sub[offset + 2], 0, 255));
        }

        if (target == 38) _style = _style with { Foreground = color };
        else if (target == 48) _style = _style with { Background = color };
        else if (target == 58) _style = _style with { UnderlineColor = color };
    }

    private static bool TryReadExtendedColor(ReadOnlySpan<char> raw, ref int pos, out TerminalColor color)
    {
        color = TerminalColor.Default;
        if (pos > raw.Length) return false;
        var saved = pos;
        var mode = ParseInt(ReadSemicolonToken(raw, ref pos), -1);
        if (mode == 5 && pos <= raw.Length)
        {
            var idx = ParseInt(ReadSemicolonToken(raw, ref pos), 0);
            color = TerminalColor.Palette((byte)Math.Clamp(idx, 0, 255));
            return true;
        }
        if (mode == 2 && pos <= raw.Length)
        {
            var r = ParseInt(ReadSemicolonToken(raw, ref pos), 0);
            if (pos > raw.Length) { pos = saved; return false; }
            var g = ParseInt(ReadSemicolonToken(raw, ref pos), 0);
            if (pos > raw.Length) { pos = saved; return false; }
            var b = ParseInt(ReadSemicolonToken(raw, ref pos), 0);
            color = TerminalColor.Rgb(
                (byte)Math.Clamp(r, 0, 255),
                (byte)Math.Clamp(g, 0, 255),
                (byte)Math.Clamp(b, 0, 255));
            return true;
        }
        pos = saved;
        return false;
    }

    private static ReadOnlySpan<char> ReadSemicolonToken(ReadOnlySpan<char> raw, ref int pos)
    {
        var start = pos;
        var semi = raw[start..].IndexOf(';');
        if (semi < 0)
        {
            pos = raw.Length + 1;
            return raw[start..];
        }
        pos = start + semi + 1;
        return raw.Slice(start, semi);
    }

    private static int ParseColonInts(ReadOnlySpan<char> token, Span<int> dest)
    {
        var count = 0;
        var pos = 0;
        while (pos <= token.Length && count < dest.Length)
        {
            var colon = token[pos..].IndexOf(':');
            var part = colon < 0 ? token[pos..] : token.Slice(pos, colon);
            dest[count++] = ParseInt(part, 0);
            if (colon < 0) break;
            pos += colon + 1;
        }
        return count;
    }

    private void ExecuteOsc(string payload)
    {
        var semi = payload.IndexOf(';');
        if (semi < 0) return;
        var code = payload[..semi];
        var rest = payload[(semi + 1)..];
        switch (code)
        {
            case "0":
            case "2":
                Title = rest;
                TitleChanged?.Invoke(this, rest);
                break;
            case "8":
            {
                var secondSemi = rest.IndexOf(';');
                if (secondSemi < 0) break;
                var url = rest[(secondSemi + 1)..];
                if (string.IsNullOrEmpty(url))
                {
                    _style = _style with { HyperlinkId = 0 };
                }
                else
                {
                    if (!_linkLookup.TryGetValue(url, out var linkId))
                    {
                        _links.Add(url);
                        linkId = _links.Count;
                        _linkLookup[url] = linkId;
                        _cachedLinks = _links.ToArray();
                    }
                    _style = _style with { HyperlinkId = linkId };
                }
                break;
            }
            case "10":
            case "11":
            case "12":
                if (rest == "?")
                {
                    var rgb = code switch
                    {
                        "10" => Palette.Foreground,
                        "11" => Palette.Background,
                        _ => Palette.Cursor,
                    };
                    EmitReply(string.Create(
                        CultureInfo.InvariantCulture,
                        $"\x1b]{code};rgb:{rgb.R:x2}{rgb.R:x2}/{rgb.G:x2}{rgb.G:x2}/{rgb.B:x2}{rgb.B:x2}\x1b\\"));
                }
                break;
            case "52":
            {
                var secondSemi = rest.IndexOf(';');
                if (secondSemi < 0) break;
                var selection = rest[..secondSemi];
                var data = rest[(secondSemi + 1)..];
                if (data == "?")
                {
                    ClipboardRequested?.Invoke(this, new TerminalClipboardRequest(selection, null, IsQuery: true));
                }
                else if (data.Length == 0)
                {
                    ClipboardRequested?.Invoke(this, new TerminalClipboardRequest(selection, string.Empty, IsQuery: false));
                }
                else
                {
                    var maxBytes = (data.Length / 4) * 3 + 3;
                    if (maxBytes <= MaxOsc52DecodedBytes + 3)
                    {
                        var decodedBuf = ArrayPool<byte>.Shared.Rent(maxBytes);
                        try
                        {
                            if (Convert.TryFromBase64String(data, decodedBuf, out var written) && written <= MaxOsc52DecodedBytes)
                            {
                                var decodedText = Encoding.UTF8.GetString(decodedBuf, 0, written);
                                ClipboardRequested?.Invoke(this, new TerminalClipboardRequest(selection, decodedText, IsQuery: false));
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(decodedBuf);
                        }
                    }
                }
                break;
            }
            case "133":
                if (rest.Length == 0) break;
                if (rest[0] == 'A' && (rest.Length == 1 || rest[1] == ';'))
                {
                    _semantic = SemanticContent.Prompt;
                    _current.Active[_current.CursorRow].Flags |= RowFlags.PromptLine;
                    _current.Active[_current.CursorRow].Touch();
                    ShellCommandChanged?.Invoke(this, new TerminalShellCommandEvent(TerminalShellCommandPhase.PromptStart, null, rest));
                }
                else if (rest[0] == 'B' && (rest.Length == 1 || rest[1] == ';'))
                {
                    _semantic = SemanticContent.Input;
                    ShellCommandChanged?.Invoke(this, new TerminalShellCommandEvent(TerminalShellCommandPhase.CommandStart, null, rest));
                }
                else if (rest[0] == 'C' && (rest.Length == 1 || rest[1] == ';'))
                {
                    _semantic = SemanticContent.Output;
                    ShellCommandChanged?.Invoke(this, new TerminalShellCommandEvent(TerminalShellCommandPhase.CommandExecuted, null, rest));
                }
                else if (rest[0] == 'D' && (rest.Length == 1 || rest[1] == ';'))
                {
                    _semantic = SemanticContent.Output;
                    int? exitCode = null;
                    if (rest.Length > 2 && rest[1] == ';')
                    {
                        var nextSemi = rest.IndexOf(';', 2);
                        var codeSpan = nextSemi >= 0 ? rest.AsSpan(2, nextSemi - 2) : rest.AsSpan(2);
                        if (int.TryParse(codeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        {
                            exitCode = parsed;
                            LastCommandExitCode = parsed;
                        }
                    }
                    ShellCommandChanged?.Invoke(this, new TerminalShellCommandEvent(TerminalShellCommandPhase.CommandFinished, exitCode, rest));
                }
                break;
        }
    }

    private static int ParseInts(ReadOnlySpan<char> s, Span<int> dest)
    {
        if (s.IsEmpty) return 0;
        var count = 0;
        var pos = 0;
        while (pos <= s.Length && count < dest.Length)
        {
            var part = ReadSemicolonToken(s, ref pos);
            dest[count++] = ParseInt(part, 0);
        }
        return count;
    }

    private static int ParseInt(ReadOnlySpan<char> s, int fallback)
        => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public void Dispose()
    {
        _disposed = true;
    }
}
