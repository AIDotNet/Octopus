using AwAUI.WebView;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.AwAUI.Platform;

namespace Octopus.App.AwAUI.Preview;

/// <summary>Responsive viewport presets for <see cref="AwWebPreviewTabView"/>.</summary>
public enum AwPreviewViewportPreset
{
    Desktop,
    Tablet,
    Mobile,
}

/// <summary>
/// View-model backing <see cref="AwWebPreviewTabView"/>: active HTTP(S) &amp; <c>file://</c> navigation (#387),
/// viewport presets, DevTools, external launch, and HTML preview file operations (#408: copy path, copy
/// relative path, reveal in file manager).
/// </summary>
public sealed partial class AwWebPreviewTabState : ObservableObject, IDisposable
{
    public const float TabletViewportWidth = 768f;
    public const float TabletViewportHeight = 1024f;
    public const float MobileViewportWidth = 390f;
    public const float MobileViewportHeight = 844f;

    private AwLocalHtmlPreviewServer? _localServer;
    private bool _disposed;

    public AwWebPreviewTabState(
        string? initialUrl = null,
        string? localFilePath = null,
        string? projectRoot = null,
        WebViewBackend? backend = null,
        AwClipboard? clipboard = null,
        AwLauncher? launcher = null,
        bool isDeferredRestore = false)
    {
        ProjectRoot = projectRoot;
        Backend = backend;
        Clipboard = clipboard;
        Launcher = launcher;
        Controller = new WebViewController
        {
            AutoFreezeOnOverlay = true,
        };
        IsDeferredRestore = isDeferredRestore;

        if (!string.IsNullOrWhiteSpace(localFilePath))
        {
            SetLocalFileMetadata(localFilePath);
            AddressText = new Uri(Path.GetFullPath(localFilePath)).AbsoluteUri;
            CurrentUri = new Uri(Path.GetFullPath(localFilePath));
        }
        else if (!string.IsNullOrWhiteSpace(initialUrl))
        {
            AddressText = initialUrl;
            var decision = AwPreviewUrlPolicy.Evaluate(initialUrl);
            if (decision.Kind == AwPreviewUrlDecisionKind.AllowHttp && decision.NormalizedUri is not null)
            {
                CurrentUri = decision.NormalizedUri;
            }
            else if (decision.Kind == AwPreviewUrlDecisionKind.AllowLocalFile && decision.LocalFilePath is not null)
            {
                SetLocalFileMetadata(decision.LocalFilePath);
                CurrentUri = decision.NormalizedUri;
            }
        }
    }

    public string? ProjectRoot { get; }

    public WebViewBackend? Backend { get; }

    public WebViewController Controller { get; }

    public AwClipboard? Clipboard { get; set; }

    public AwLauncher? Launcher { get; set; }

    public Action<string>? RevealInFileManagerHandler { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBlankState), nameof(ShowWebViewSurface), nameof(CanOpenExternal))]
    public partial string AddressText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentUrl), nameof(IsBlankState), nameof(ShowWebViewSurface), nameof(CanOpenExternal))]
    public partial Uri? CurrentUri { get; private set; }

    [ObservableProperty]
    public partial string? PageTitle { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool CanGoBack { get; set; }

    [ObservableProperty]
    public partial bool CanGoForward { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocalHtmlFile), nameof(LocalFileName), nameof(RelativeFilePath), nameof(CanOpenExternal))]
    public partial string? LocalFilePath { get; private set; }

    [ObservableProperty]
    public partial AwPreviewViewportPreset ViewportPreset { get; set; } = AwPreviewViewportPreset.Desktop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPolicyError), nameof(ShowWebViewSurface))]
    public partial string? PolicyErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError), nameof(ShowWebViewSurface))]
    public partial string? LoadErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebViewSurface))]
    public partial bool IsDeferredRestore { get; set; }

    public string? CurrentUrl => CurrentUri?.AbsoluteUri;

    public bool IsLocalHtmlFile => !string.IsNullOrWhiteSpace(LocalFilePath);

    public string? LocalFileName => IsLocalHtmlFile ? Path.GetFileName(LocalFilePath!) : null;

    public string? RelativeFilePath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LocalFilePath))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(ProjectRoot))
            {
                var rel = Path.GetRelativePath(ProjectRoot, LocalFilePath).Replace('\\', '/');
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                {
                    return rel;
                }
            }

            return LocalFilePath.Replace('\\', '/');
        }
    }

    public bool HasPolicyError => !string.IsNullOrWhiteSpace(PolicyErrorMessage);

    public bool HasLoadError => !string.IsNullOrWhiteSpace(LoadErrorMessage);

    public bool IsBlankState => !IsLocalHtmlFile && CurrentUri is null && !HasPolicyError && !HasLoadError;

    public bool ShowWebViewSurface => !IsBlankState && !IsDeferredRestore && !HasLoadError;

    public bool CanOpenExternal => CurrentUri is not null || (IsLocalHtmlFile && File.Exists(LocalFilePath));

    public string? LastCopiedText { get; private set; }

    public string? LastRevealedPath { get; private set; }

    public Uri? LastExternalUri { get; private set; }

    public bool NavigateToInput(string? rawInput)
    {
        if (_disposed)
        {
            return false;
        }

        IsDeferredRestore = false;
        var decision = AwPreviewUrlPolicy.Evaluate(rawInput);
        switch (decision.Kind)
        {
            case AwPreviewUrlDecisionKind.AllowHttp when decision.NormalizedUri is { } httpUri:
                DisposeLocalServer();
                LocalFilePath = null;
                PolicyErrorMessage = null;
                LoadErrorMessage = null;
                CurrentUri = httpUri;
                AddressText = httpUri.AbsoluteUri;
                Controller.Navigate(httpUri);
                return true;

            case AwPreviewUrlDecisionKind.AllowLocalFile when decision.LocalFilePath is { } filePath && decision.NormalizedUri is { } fileUri:
                PolicyErrorMessage = null;
                LoadErrorMessage = null;
                SetLocalFileMetadata(filePath);
                AddressText = fileUri.AbsoluteUri;
                var targetUri = TryStartLocalPreviewServer(filePath) ?? fileUri;
                CurrentUri = targetUri;
                Controller.Navigate(targetUri);
                return true;

            default:
                PolicyErrorMessage = decision.Reason ?? "Blocked URL.";
                return false;
        }
    }

    public void LoadNow()
    {
        IsDeferredRestore = false;
        if (CurrentUri is { } uri)
        {
            Controller.Navigate(uri);
        }
        else if (!string.IsNullOrWhiteSpace(AddressText))
        {
            NavigateToInput(AddressText);
        }
    }

    public void GoBack() => Controller.GoBack();

    public void GoForward() => Controller.GoForward();

    public void Reload()
    {
        LoadErrorMessage = null;
        Controller.Reload();
    }

    public void OpenDevTools() => Controller.OpenDevTools();

    /// <summary>Copies the full local HTML file path (or current URL) to the clipboard (#408).</summary>
    public async Task<string?> CopyFilePathAsync(CancellationToken ct = default)
    {
        var value = LocalFilePath ?? CurrentUrl;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        LastCopiedText = value;
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(value, ct);
        }

        return value;
    }

    /// <summary>Copies the workspace-relative HTML file path to the clipboard (#408).</summary>
    public async Task<string?> CopyRelativePathAsync(CancellationToken ct = default)
    {
        var value = RelativeFilePath ?? LocalFilePath ?? CurrentUrl;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        LastCopiedText = value;
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(value, ct);
        }

        return value;
    }

    /// <summary>Reveals the local HTML file (or its containing folder) in the OS file manager (#408).</summary>
    public async Task<bool> RevealInFileManagerAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(LocalFilePath))
        {
            return false;
        }

        LastRevealedPath = LocalFilePath;
        if (RevealInFileManagerHandler is not null)
        {
            RevealInFileManagerHandler(LocalFilePath);
            return true;
        }

        var dir = Path.GetDirectoryName(LocalFilePath) ?? LocalFilePath;
        if (Launcher is not null)
        {
            return await Launcher.LaunchUriAsync(new Uri(Path.GetFullPath(dir)), ct);
        }

        return true;
    }

    /// <summary>Opens the active preview URL or local HTML file in the external browser.</summary>
    public async Task<bool> OpenExternalAsync(CancellationToken ct = default)
    {
        var target = CurrentUri ?? (IsLocalHtmlFile ? new Uri(Path.GetFullPath(LocalFilePath!)) : null);
        if (target is null)
        {
            return false;
        }

        LastExternalUri = target;
        if (Launcher is not null)
        {
            return await Launcher.LaunchUriAsync(target, ct);
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeLocalServer();
        Controller.Dispose();
    }

    private void SetLocalFileMetadata(string localFilePath)
    {
        LocalFilePath = Path.GetFullPath(localFilePath);
    }

    private Uri? TryStartLocalPreviewServer(string filePath)
    {
        DisposeLocalServer();
        if (!File.Exists(filePath))
        {
            return null;
        }

        var root = !string.IsNullOrWhiteSpace(ProjectRoot) && Directory.Exists(ProjectRoot)
            ? ProjectRoot
            : Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        try
        {
            _localServer = new AwLocalHtmlPreviewServer(root, filePath, enableAutoReload: false);
            return _localServer.EntryUri;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void DisposeLocalServer()
    {
        _localServer?.Dispose();
        _localServer = null;
    }
}
