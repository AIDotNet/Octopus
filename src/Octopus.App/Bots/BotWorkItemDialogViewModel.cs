using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using TKCode.Arc;

namespace Octopus.App.Bots;

public sealed record BotWorkItemDraft(
    string Title,
    BotWorkItemStatus Status,
    string? Question,
    IReadOnlyList<string> Options);

/// <summary>Localized display labels and wire keys for <see cref="BotWorkItemStatus"/>.</summary>
public static class BotWorkItemStatusFormatter
{
    public static string Label(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusWorking),
        BotWorkItemStatus.NeedsYou => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusNeedsYou),
        BotWorkItemStatus.Done => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusDone),
        BotWorkItemStatus.Canceled => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusCanceled),
        _ => AppLangResources.Get(AppLangResourceKind.BotWorkItemStatusPlanned),
    };

    public static string WireValue(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Working => "working",
        BotWorkItemStatus.NeedsYou => "needsYou",
        BotWorkItemStatus.Done => "done",
        BotWorkItemStatus.Canceled => "canceled",
        _ => "planned",
    };

    public static BotWorkItemStatus ParseWireValue(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "working" => BotWorkItemStatus.Working,
        "needsyou" or "needs_you" or "needs-you" => BotWorkItemStatus.NeedsYou,
        "done" => BotWorkItemStatus.Done,
        "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
        _ => BotWorkItemStatus.Planned,
    };

    public static IReadOnlyList<SelectOption> BuildSelectOptions() =>
    [
        new(WireValue(BotWorkItemStatus.Planned), Label(BotWorkItemStatus.Planned)),
        new(WireValue(BotWorkItemStatus.Working), Label(BotWorkItemStatus.Working)),
        new(WireValue(BotWorkItemStatus.NeedsYou), Label(BotWorkItemStatus.NeedsYou)),
        new(WireValue(BotWorkItemStatus.Done), Label(BotWorkItemStatus.Done)),
        new(WireValue(BotWorkItemStatus.Canceled), Label(BotWorkItemStatus.Canceled)),
    ];
}

/// <summary>ViewModel for creating or editing a <see cref="BotWorkItem"/>.</summary>
public sealed partial class BotWorkItemDialogViewModel : ObservableObject
{
    public BotWorkItemDialogViewModel(BotWorkItem? existing = null)
    {
        IsEdit = existing is not null;
        foreach (var opt in BotWorkItemStatusFormatter.BuildSelectOptions())
        {
            StatusOptions.Add(opt);
        }

        if (existing is not null)
        {
            Title = existing.Title;
            SelectedStatusKey = BotWorkItemStatusFormatter.WireValue(existing.Status);
            Question = existing.Question ?? "";
            OptionsText = existing.Options.Count > 0 ? string.Join("\n", existing.Options) : "";
        }
        else
        {
            SelectedStatusKey = BotWorkItemStatusFormatter.WireValue(BotWorkItemStatus.Planned);
        }

        UpdateValidation();
    }

    public bool IsEdit { get; }
    public ObservableCollection<SelectOption> StatusOptions { get; } = [];

    public event EventHandler? ValidationChanged;

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string SelectedStatusKey { get; set; } = "planned";
    [ObservableProperty] public partial string Question { get; set; } = "";
    [ObservableProperty] public partial string OptionsText { get; set; } = "";
    [ObservableProperty] public partial bool CanConfirm { get; private set; }

    partial void OnTitleChanged(string value)
    {
        UpdateValidation();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    public BotWorkItemDraft? BuildResult()
    {
        var title = Title.Trim();
        if (title.Length == 0) return null;

        var status = BotWorkItemStatusFormatter.ParseWireValue(SelectedStatusKey);
        var question = string.IsNullOrWhiteSpace(Question) ? null : Question.Trim();
        var options = ParseOptions(OptionsText);
        return new BotWorkItemDraft(title, status, question, options);
    }

    public static IReadOnlyList<string> ParseOptions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var parts = raw.Split(['\r', '\n', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> list = [with(capacity: parts.Length)];
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                list.Add(part);
            }
        }
        return list;
    }

    private void UpdateValidation()
    {
        CanConfirm = !string.IsNullOrWhiteSpace(Title);
    }
}
