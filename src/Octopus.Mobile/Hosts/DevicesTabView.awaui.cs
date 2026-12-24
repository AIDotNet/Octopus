using AwAUI.UI;
using Octopus.Mobile.Common;

namespace Octopus.Mobile.Hosts;

/// <summary>The computers of the account: holding a row opens what can be done to that computer.</summary>
public partial class DevicesTabView
{
    private readonly Ref<Element> _content = new();
    private readonly HoldArea _hold;
    private readonly Dictionary<string, HostRowViewModel> _rows = new(StringComparer.Ordinal);

    public DevicesTabView() => _hold = new HoldArea(OnRowHeld, TimeSpan.FromMilliseconds(500), edgeGuard: 16);

    protected override void OnUnmount()
    {
        _hold.Attach(null);
        base.OnUnmount();
    }

    private Action? AttachHold()
    {
        _hold.Attach(_content.Current);
        return null;
    }

    private string HoldKey(HostRowViewModel row)
    {
        _rows[row.Host.Id] = row;
        return row.Host.Id;
    }

    private void OnRowHeld(string id)
    {
        if (_rows.TryGetValue(id, out var row)) Vm.ShowHostMenu(row);
    }
}
