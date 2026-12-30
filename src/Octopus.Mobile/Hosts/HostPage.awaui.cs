using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.Hosts;

/// <summary>The projects and sessions of one computer, with the "New" sheet over it.</summary>
public partial class HostPage
{
    private readonly Ref<Element> _content = new();
    private readonly HoldArea _hold;
    private readonly Dictionary<string, SessionRowViewModel> _rows = new(StringComparer.Ordinal);

    public HostPage() => _hold = new HoldArea(OnRowHeld, TimeSpan.FromMilliseconds(500), edgeGuard: 16);

    protected override void OnOpened() => Vm.GroupEditor.MoveSheetChanged += Refresh;

    protected override void Close() => Vm.GroupEditor.MoveSheetChanged -= Refresh;

    protected override void OnUnmount()
    {
        _hold.Attach(null);
        base.OnUnmount();
    }

    public override void OnRevealed() => Vm.RefreshPendingApprovalsAsync().SafeFireAndForget("APPROVALS");

    private Action? AttachHold()
    {
        _hold.Attach(_content.Current);
        return null;
    }

    private static void ToggleChildren(PointerEvent e, SessionRowViewModel row)
    {
        e.StopPropagation();
        Execute(row.ToggleChildrenCommand);
    }

    private string HoldKey(SessionRowViewModel row)
    {
        _rows[row.Session.Id] = row;
        return row.Session.Id;
    }

    // Holding a session opens its menu.
    private void OnRowHeld(string id)
    {
        if (!_rows.TryGetValue(id, out var row)) return;
        row.Held();
        Vm.ShowMenu(row.Session);
    }

    private sealed record Choice(string Label, bool IsChecked, Action Run);

    private List<Choice> ModelChoices(NewSessionViewModel creation)
    {
        List<Choice> rows =
        [
            new(creation.DefaultModelChoiceLabel,
                creation.SelectedModelChoice is null && string.IsNullOrEmpty(creation.SelectedModel),
                () => Execute(creation.SelectModelChoiceCommand)),
        ];
        foreach (var option in Watch(creation.ModelChoices))
        {
            rows.Add(new(option.DisplayLabel, Equals(creation.SelectedModelChoice, option), () => Execute(creation.SelectModelChoiceCommand, option)));
        }
        return rows;
    }

    private List<Choice> BaseBranchChoices(NewSessionViewModel creation) =>
    [
        .. Watch(creation.BaseBranches).Select(branch => new Choice(
            branch.Name,
            string.Equals(creation.SelectedBaseBranch, branch.Name, StringComparison.Ordinal),
            () => Execute(creation.SelectBaseBranchCommand, branch.Name))),
    ];

    private List<Choice> ExistingBranchChoices(NewSessionViewModel creation) =>
    [
        .. Watch(creation.AvailableExistingBranches).Select(branch => new Choice(
            branch.Name,
            string.Equals(creation.SelectedExistingBranch?.Name, branch.Name, StringComparison.Ordinal),
            () => Execute(creation.SelectExistingBranchCommand, branch))),
    ];

    private List<Choice> TaskChoices(NewSessionViewModel creation) =>
    [
        .. Watch(creation.CurrentTaskOptions).Select(task => new Choice(
            $"{task.Key} · {task.Title}",
            string.Equals(creation.SelectedTaskOption?.Key, task.Key, StringComparison.Ordinal),
            () => Execute(creation.SelectTaskCommand, task))),
    ];

    private List<Choice> GroupChoices(ProjectGroupEditorViewModel editor)
    {
        List<Choice> rows = [];
        if (editor.MoveProjectTarget is not { } target) return rows;
        foreach (var group in Watch(Vm.Host.ProjectGroups))
        {
            rows.Add(new(
                group.Name,
                string.Equals(target.GroupId, group.Id, StringComparison.Ordinal),
                () => Execute(editor.MoveProjectToGroupCommand, group.Id)));
        }
        if (!string.IsNullOrWhiteSpace(target.GroupId))
        {
            rows.Add(new(L(MobileLangResourceKind.ProjectGroupMoveRemove), false, () => Execute(editor.MoveProjectToGroupCommand)));
        }
        rows.Add(new(L(MobileLangResourceKind.ProjectGroupMoveNew), false, () => Execute(editor.MoveProjectToNewGroupCommand)));
        return rows;
    }
}
