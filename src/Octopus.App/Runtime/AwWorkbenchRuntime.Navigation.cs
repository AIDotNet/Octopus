using Octopus.App.Plugins.Live;
using Octopus.App.Sidebar;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Runtime;

internal sealed class AwNavigationPage(string id, AwPluginViewDescriptor? view)
{
    public string Id { get; } = id;

    public AwPluginViewDescriptor? View { get; } = view;

    public AwPluginLiveSurface? Surface { get; set; }

    public string? Error { get; set; }
}

public sealed partial class AwWorkbenchRuntime
{
    internal AwNavigationPage? NavigationPage
    {
        get;
        private set
        {
            var previous = field?.Surface;
            field = value;
            if (previous is not null) ReleaseNavigationSurface(previous);
        }
    }

    internal void OpenNavigationPage(string id)
    {
        if (_disposed || !LayoutState.ShowNavigationRail || NavigationPage?.Id == id) return;

        var view = FindNavigationView(id);
        if (id != NavigationOrder.Calendar && view is null) return;

        var page = new AwNavigationPage(id, view);
        ExitCoveringWorkspacePages(page);
        NotifyStateChanged();
        if (view is not null && _pluginHost is { } host)
        {
            _ = LoadNavigationViewAsync(page, host.Views, view.Id, CancellationToken.None);
        }
    }

    internal void CloseNavigationPage()
    {
        if (_disposed || NavigationPage is null) return;
        NavigationPage = null;
        SyncActiveDockVisibility();
        NotifyStateChanged();
    }

    private AwPluginViewDescriptor? FindNavigationView(string id) =>
        _pluginHost?.Views.Views.FirstOrDefault(v => NavigationOrder.IsPluginPage(v.Contribution) && NavigationOrder.PluginPageId(v) == id);

    private void ReleaseNavigationSurface(AwPluginLiveSurface surface)
    {
        // A launcher tab can be using the same singleton. Otherwise close the page's subscriptions and background refreshes.
        if (NavigationPage?.View?.Id == surface.ViewId || _pluginSurfaces.Values.Contains(surface)) return;
        _ = surface.DisposeAsync().AsTask();
    }

    private async Task LoadNavigationViewAsync(AwNavigationPage page, AwPluginViewsHost views, string viewId, CancellationToken cancellationToken)
    {
        AwPluginLiveSurface? surface = null;
        string? error = null;
        try
        {
            // Broadcasting ViewOpened would also create a tab in the current project.
            surface = await views.OpenViewAsync(viewId, cancellationToken: cancellationToken, notifyOpened: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PluginApiException or PluginInvokeException or PluginLoadException
            or TimeoutException or InvalidOperationException or OperationCanceledException or System.Text.Json.JsonException)
        {
            error = ex.Message;
        }

        RunOnUi(() =>
        {
            if (_disposed || NavigationPage != page)
            {
                if (surface is not null) ReleaseNavigationSurface(surface);
                return;
            }

            page.Surface = surface;
            page.Error = error;
            NotifyStateChanged();
        });
    }
}
