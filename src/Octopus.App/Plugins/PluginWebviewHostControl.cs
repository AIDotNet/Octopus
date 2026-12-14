using Avalonia.Controls;
using Avalonia.Layout;
using Octopus.App.Preview;
using Octopus.Platform;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Plugins;

/// <summary>
/// Hosts a sandboxed plugin WebView session using <see cref="WebViewHost"/> (with airspace coordination and
/// same-origin main-frame lock), falling back cleanly to a declarative <c>UiRenderer</c> subtree or notice
/// on platforms/tests where native WebViews are unavailable.
/// </summary>
public sealed class PluginWebviewHostControl : UserControl, IDisposable
{
    private readonly PluginWebviewSession _session;
    private readonly Border _fallbackHost = new();
    private WebViewHost? _webView;
    private bool _disposed;

    public PluginWebviewHostControl(PluginWebviewSession session, Control? fallbackContent = null)
    {
        _session = session;
        var host = new WebViewHost();
        if (host.IsSupported)
        {
            IsNativeWebView = true;
            _webView = host;
            _webView.NavigationStarting += OnNavigationStarting;
            _webView.Navigate(session.EntryUri);
            Content = _webView;
        }
        else
        {
            IsNativeWebView = false;
            Content = _fallbackHost;
            SetFallbackContent(fallbackContent);
        }
    }

    public bool IsNativeWebView { get; }
    public PluginWebviewSession Session => _session;

    public void SetHostVisible(bool visible)
    {
        if (_disposed) return;
        _webView?.SetHostVisible(visible);
    }

    public void SetFallbackContent(Control? content)
    {
        if (_disposed || IsNativeWebView) return;
        _fallbackHost.Child = content ?? new EmptyState
        {
            Title = PluginText.Get("当前环境不支持 WebView", "WebView is not available on this platform"),
            Description = PluginText.Get("此插件视图需要原生 WebView 支持，且未提供声明式回退界面。", "This plugin view requires a native WebView and did not provide a fallback render tree."),
            Icon = new LucideIcon { Kind = LucideIconKind.Globe, Size = 24 },
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private void OnNavigationStarting(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (!e.IsMainFrame) return;
        // Keep the top-level frame locked strictly to this session's tokenized loopback origin.
        if (!e.Uri.AbsoluteUri.StartsWith(_session.BaseUri.AbsoluteUri, StringComparison.Ordinal))
        {
            e.Cancel = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_webView is not null)
        {
            _webView.NavigationStarting -= OnNavigationStarting;
            _webView.DisposeWebView();
            _webView = null;
        }
        _session.Dispose();
    }
}
