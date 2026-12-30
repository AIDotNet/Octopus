using System.Net;
using System.Text;
using AwAUI;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.App.Preview;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WebPreviewRegressionTests
{
    [Fact]
    public void WebPreview_InitializationFailure_ShowsErrorCardAndRecoversOnRetry_507()
    {
        using var session = AwTestApp.Fresh();
        var backend = new HeadlessWebViewBackend
        {
            SimulatedFailure = WebViewFailureReason.RuntimeNotFound,
            SimulatedFailureMessage = "WebView2 Runtime is not installed.",
        };

        using var state = new AwWebPreviewTabState(
            initialUrl: "https://octoterm.si/docs",
            backend: backend);
        var view = new AwWebPreviewTabView { State = state };

        using var handle = session.MountNode(view, new Size(960, 640));
        session.PumpFrames(3);

        Assert.True(state.IsInitializationError);
        Assert.True(state.HasLoadError);
        Assert.Contains("RuntimeNotFound", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("WebView2 Runtime is not installed.", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-action", "web-preview-retry"));
        Assert.Null(FindBySlot(handle.Root.RootElement, "web-preview-surface"));

        // Clear simulated failure and retry -> error card clears and WebView mounts cleanly.
        backend.SimulatedFailure = WebViewFailureReason.None;
        state.Reload();
        session.PumpFrames(3);

        Assert.False(state.IsInitializationError);
        Assert.False(state.HasLoadError);
        Assert.Equal(WebViewState.Ready, state.Controller.State);
        Assert.Null(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-surface"));
        Assert.NotEmpty(backend.Instances);
    }

    [Fact]
    public void WebPreview_NavigationFailure_WithPlatformErrorCodeAndNullMessage_ShowsErrorCard_507()
    {
        using var session = AwTestApp.Fresh();
        var backend = new HeadlessWebViewBackend();
        using var state = new AwWebPreviewTabState(
            initialUrl: "http://127.0.0.1:18080/index.html",
            backend: backend);
        var view = new AwWebPreviewTabView { State = state };

        using var handle = session.MountNode(view, new Size(960, 640));
        session.PumpFrames(3);

        Assert.False(state.HasLoadError);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-surface"));

        // Simulate Win32 WebView2 NavigationCompleted: errorMessage is null, platformErrorCode = 10 (ConnectionReset).
        state.HandleNavigationCompleted(new WebNavigationCompletedEventArgs(
            new Uri("http://127.0.0.1:18080/index.html"),
            isSuccess: false,
            httpStatusCode: null,
            errorMessage: null,
            platformErrorCode: 10));
        session.PumpFrames(2);

        Assert.True(state.HasLoadError);
        Assert.Contains("ConnectionReset", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("10", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));

        // Retry clears error card and re-mounts the WebView.
        state.Reload();
        session.PumpFrames(3);
        Assert.False(state.HasLoadError);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-surface"));

        // HTTP status failure without ErrorMessage also surfaces a clear error.
        state.HandleNavigationCompleted(new WebNavigationCompletedEventArgs(
            new Uri("http://127.0.0.1:18080/missing.html"),
            isSuccess: false,
            httpStatusCode: 404,
            errorMessage: null,
            platformErrorCode: null));
        session.PumpFrames(2);

        Assert.True(state.HasLoadError);
        Assert.Contains("404", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
    }

    [Fact]
    public void WebPreview_SuppressedCancellation_DoesNotOverwriteLoadedPageWithError_507()
    {
        using var session = AwTestApp.Fresh();
        var projectDir = Path.Combine(session.Paths.Root, "cancel-proj");
        Directory.CreateDirectory(projectDir);
        var htmlFile = Path.Combine(projectDir, "index.html");
        File.WriteAllText(htmlFile, "<!doctype html><html><body>OK</body></html>");

        var backend = new HeadlessWebViewBackend();
        using var state = new AwWebPreviewTabState(
            localFilePath: htmlFile,
            projectRoot: projectDir,
            backend: backend);
        var view = new AwWebPreviewTabView { State = state };

        using var handle = session.MountNode(view, new Size(960, 640));
        session.PumpFrames(2);

        // External link handoff cancels in-WebView navigation, and WebView2 follows up with OperationCanceled (14).
        var externalUri = new Uri("https://octoterm.si/docs");
        var starting = new WebNavigationStartingEventArgs(externalUri, isMainFrame: true, isUserInitiated: true);
        state.HandleNavigationStarting(starting);
        Assert.True(starting.Cancel);

        state.HandleNavigationCompleted(new WebNavigationCompletedEventArgs(
            externalUri,
            isSuccess: false,
            httpStatusCode: null,
            errorMessage: null,
            platformErrorCode: 14));
        session.PumpFrames(2);

        Assert.False(state.HasLoadError);
        Assert.Null(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-surface"));
    }

    [Fact]
    public void WebPreview_ProcessTerminated_ShowsErrorCard_507()
    {
        using var session = AwTestApp.Fresh();
        var backend = new HeadlessWebViewBackend();
        using var state = new AwWebPreviewTabState(
            initialUrl: "https://octoterm.si/",
            backend: backend);
        var view = new AwWebPreviewTabView { State = state };

        using var handle = session.MountNode(view, new Size(960, 640));
        session.PumpFrames(3);

        Assert.NotEmpty(backend.Instances);
        backend.Instances[0].SimulateProcessTerminated(WebProcessTerminationKind.Crashed);
        session.PumpFrames(2);

        Assert.True(state.HasLoadError);
        Assert.Contains("Crashed", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
    }

    [Fact]
    public async Task WebPreview_OutOfRootCjkLocalHtml_ServesViaLoopbackWithCleanAddressTextAndLargeHeaders_507()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectDir = Path.Combine(session.Paths.Root, "workspace-project");
        var outsideDir = Path.Combine(session.Paths.Root, "外部目录", "中文 子目录");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(outsideDir);

        var htmlFile = Path.Combine(outsideDir, "测试 页面 #1.html");
        const string htmlBody = "<!doctype html><html><body><h1>你好 Octopus</h1></body></html>";
        File.WriteAllText(htmlFile, htmlBody, Encoding.UTF8);

        var backend = new HeadlessWebViewBackend();
        using var state = new AwWebPreviewTabState(
            localFilePath: htmlFile,
            projectRoot: projectDir,
            backend: backend);

        // Must serve via loopback by falling back to the file's directory, with clean local path in AddressText.
        Assert.False(state.HasLoadError);
        Assert.True(state.IsServingViaLoopback);
        Assert.NotNull(state.CurrentUri);
        Assert.True(state.CurrentUri!.IsLoopback);
        Assert.Equal(Path.GetFullPath(htmlFile), state.AddressText);
        Assert.DoesNotContain("%E", state.AddressText, StringComparison.Ordinal);

        // Send a request with > 2 KB of headers (like Chromium/WebView2) and verify full 200 OK without TCP RST.
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, state.CurrentUri);
        request.Headers.TryAddWithoutValidation("X-Large-Header-A", new string('a', 1200));
        request.Headers.TryAddWithoutValidation("X-Large-Header-B", new string('b', 1200));
        using var response = await http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(htmlBody, content);
    }

    [Fact]
    public void WebPreview_MissingLocalHtml_ShowsErrorCardAndRecoversOnRetry_507()
    {
        using var session = AwTestApp.Fresh();
        var projectDir = Path.Combine(session.Paths.Root, "missing-proj");
        Directory.CreateDirectory(projectDir);
        var missingFile = Path.Combine(projectDir, "does-not-exist.html");

        var backend = new HeadlessWebViewBackend();
        using var state = new AwWebPreviewTabState(
            localFilePath: missingFile,
            projectRoot: projectDir,
            backend: backend);
        var view = new AwWebPreviewTabView { State = state };

        using var handle = session.MountNode(view, new Size(960, 640));
        session.PumpFrames(2);

        // Must surface a clear load error instead of silently falling back to file:// with a blank canvas.
        Assert.True(state.HasLoadError);
        Assert.False(state.IsServingViaLoopback);
        Assert.Null(state.CurrentUri);
        Assert.Equal(Path.GetFullPath(missingFile), state.AddressText);
        Assert.Contains("does-not-exist.html", state.LoadErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
        Assert.Null(FindBySlot(handle.Root.RootElement, "web-preview-surface"));

        // Create the file and click Retry (Reload) -> starts local preview server and mounts WebView cleanly.
        File.WriteAllText(missingFile, "<!doctype html><html><body>Recovered</body></html>");
        state.Reload();
        session.PumpFrames(3);

        Assert.False(state.HasLoadError);
        Assert.True(state.IsServingViaLoopback);
        Assert.NotNull(state.CurrentUri);
        Assert.True(state.CurrentUri!.IsLoopback);
        Assert.Null(FindBySlot(handle.Root.RootElement, "web-preview-load-error"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "web-preview-surface"));
    }

    private static Element? FindBySlot(Element root, string slot) =>
        FindByAttr(root, "data-slot", slot);

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        for (var i = 0; i < root.ElementChildren.Count; i++)
        {
            var found = FindByAttr(root.ElementChildren[i], name, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
