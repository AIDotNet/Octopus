using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.Mobile.Bots;

/// <summary>Conversational task creation template row in the Bot Workspace Tasks tab.</summary>
public sealed class BotTaskTemplateItemViewModel
{
    private readonly Action<string> _pick;

    public BotTaskTemplateItemViewModel(LucideIconKind iconKind, string title, string prompt, Action<string> pick)
    {
        IconKind = iconKind;
        Title = title;
        Prompt = prompt;
        _pick = pick;
        PickCommand = new RelayCommand(() => _pick(Prompt));
    }

    public LucideIconKind IconKind { get; }
    public string Title { get; }
    public string Prompt { get; }
    public IRelayCommand PickCommand { get; }
}

/// <summary>One deliverable, media asset, or system file/folder entry inside the Bot Space tab.</summary>
public sealed class BotSpaceItemViewModel
{
    private readonly Action<BotSpaceItemViewModel> _open;

    public BotSpaceItemViewModel(
        string name,
        string fullPath,
        bool isDirectory,
        string typeLabel,
        LucideIconKind iconKind,
        IBrush iconTint,
        Action<BotSpaceItemViewModel> open,
        bool isAudio = false,
        bool isImage = false,
        bool isVideo = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        TypeLabel = typeLabel;
        IconKind = iconKind;
        IconTint = iconTint;
        IsAudio = isAudio;
        IsImage = isImage;
        IsVideo = isVideo;
        _open = open;
        OpenCommand = new RelayCommand(() => _open(this));
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public string TypeLabel { get; }
    public LucideIconKind IconKind { get; }
    public IBrush IconTint { get; }
    public bool IsAudio { get; }
    public bool IsImage { get; }
    public bool IsVideo { get; }
    public IRelayCommand OpenCommand { get; }
}

/// <summary>One skill discovered under the Bot's <c>skills/</c> home directory.</summary>
public sealed class BotSkillItemViewModel
{
    private readonly Action<BotSkillItemViewModel> _open;

    public BotSkillItemViewModel(string name, string fullPath, bool isDirectory, string subtitle, Action<BotSkillItemViewModel> open)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Subtitle = subtitle;
        _open = open;
        OpenCommand = new RelayCommand(() => _open(this));
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public string Subtitle { get; }
    public IRelayCommand OpenCommand { get; }
}

/// <summary>Date-grouped session/activity bucket for the Bot Control Center timeline.</summary>
public sealed partial class BotActivityGroupViewModel : ObservableObject
{
    public BotActivityGroupViewModel(string dateHeader, IReadOnlyList<BotChatItemViewModel> items)
    {
        DateHeader = dateHeader;
        Items = items;
    }

    public string DateHeader { get; }
    public IReadOnlyList<BotChatItemViewModel> Items { get; }
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}

/// <summary>Pending or resolved decision/approval row shown in the Bot Control Center Security tab.</summary>
public sealed class BotApprovalRecordViewModel
{
    public BotApprovalRecordViewModel(
        RemoteBotWorkItem item,
        Func<RemoteBotWorkItem, string?, Task> resolve,
        bool isBusy = false)
    {
        Item = item;
        NumberText = $"#{item.Number}";
        Title = item.Title;
        var status = (item.Status ?? "").ToLowerInvariant();
        IsPending = status == "needsyou";
        IsDeclined = status == "canceled";
        IsApproved = status == "done";

        DetailText = !string.IsNullOrWhiteSpace(item.Question)
            ? item.Question!
            : !string.IsNullOrWhiteSpace(item.Meta)
                ? item.Meta!
                : item.Title;

        var stateLabel = IsPending
            ? MobileLangResources.Get(MobileLangResourceKind.BotControlApprovalPending)
            : IsDeclined
                ? MobileLangResources.Get(MobileLangResourceKind.BotControlApprovalCanceled)
                : IsApproved
                    ? MobileLangResources.Get(MobileLangResourceKind.BotControlApprovalApproved)
                    : MobileLangResources.Get(MobileLangResourceKind.BotsStatusWorking);

        StatusLine = !string.IsNullOrWhiteSpace(item.Meta) && !IsPending
            ? $"{stateLabel} · {item.Meta}"
            : stateLabel;

        Options = IsPending
            ? [.. item.Options.Select(opt => new BotWorkItemOptionViewModel(opt, chosen => resolve(item, chosen), isBusy))]
            : [];
    }

    public RemoteBotWorkItem Item { get; }
    public string NumberText { get; }
    public string Title { get; }
    public string DetailText { get; }
    public string StatusLine { get; }
    public bool IsPending { get; }
    public bool IsApproved { get; }
    public bool IsDeclined { get; }
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }

    public void SetBusy(bool busy)
    {
        foreach (var option in Options) option.IsBusy = busy;
    }
}
