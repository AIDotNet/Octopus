using AwAUI.Svg;
using AwAUI.UI;

namespace Octopus.Mobile.Common.Ui;

/// <summary>The notices of one page: what its code-behind says goes to the <see cref="MToast"/> in its overlay.</summary>
public sealed class ToastQueue
{
    private static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(180);
    private readonly List<Entry> _entries = [];
    private int _nextId;

    /// <summary>Raised on the UI thread when a notice comes, leaves or is gone.</summary>
    public event Action? Changed;

    internal IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Shows <paramref name="message"/> for a moment; may be called from any thread.</summary>
    public void Show(string message, SvgDocument? icon = null, TimeSpan? duration = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => Show(message, icon, duration));
            return;
        }
        var entry = new Entry(_nextId++, message, icon);
        _entries.Add(entry);
        Changed?.Invoke();
        UiTimer.RunOnce(() => Leave(entry), duration ?? DefaultDuration);
    }

    private void Leave(Entry entry)
    {
        entry.Leaving = true;
        Changed?.Invoke();
        UiTimer.RunOnce(() =>
        {
            _entries.Remove(entry);
            Changed?.Invoke();
        }, ExitDuration);
    }

    internal sealed class Entry(int id, string message, SvgDocument? icon)
    {
        public int Id { get; } = id;
        public string Message { get; } = message;
        public SvgDocument? Icon { get; } = icon;
        public bool Leaving { get; set; }
    }
}

/// <summary>Short notices at the bottom of a page, newest below. They never take a tap away from what is under them.</summary>
public sealed partial class MToast : Component
{
    private ToastQueue? _watched;

    public ToastQueue? Queue { get; set; }
    public string? Name { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        Watch(Queue);
    }

    protected override void OnUnmount()
    {
        Watch(null);
        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (IsMounted) Watch(Queue);
        if (Queue is not { Entries.Count: > 0 } queue) return new Fragment();
        var stack = new NodeList();
        foreach (var entry in queue.Entries)
        {
            var parts = new NodeList();
            if (entry.Icon is not null) parts.Add(KitParts.Icon(entry.Icon, "m-toast-icon"));
            parts.Add(new Text(entry.Message) { Class = "m-toast-text" });
            stack.Add(new Div
            {
                Key = entry.Id,
                Role = Role.Status,
                Class = entry.Leaving ? "m-toast leaving" : "m-toast",
                Children = parts,
            });
        }
        return new Div { Children = stack }.With("m-toasts", null, Name);
    }

    private void Watch(ToastQueue? queue)
    {
        if (ReferenceEquals(_watched, queue)) return;
        _watched?.Changed -= OnChanged;
        _watched = queue;
        _watched?.Changed += OnChanged;
    }

    private void OnChanged()
    {
        if (IsMounted) Invalidate();
    }
}
