using System.Net.Sockets;
using AwAUI.WebView;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;

namespace Octopus.App.Preview;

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

    // COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED on Windows WebView2.
    private const int WebView2OperationCanceledCode = 14;

    private AwLocalHtmlPreviewServer? _localServer;
    private Uri? _lastCancelledNavigationUri;
    private bool _stopRequested;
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
        Controller = new WebViewController(new WebViewCreationOptions
        {
            EnableDevTools = true,
        })
        {
            AutoFreezeOnOverlay = true,
        };
        IsDeferredRestore = isDeferredRestore;

        if (!string.IsNullOrWhiteSpace(localFilePath))
        {
            OpenLocalHtmlTarget(localFilePath, navigateController: false);
        }
        else if (!string.IsNullOrWhiteSpace(initialUrl))
        {
            var decision = AwPreviewUrlPolicy.Evaluate(initialUrl);
            if (decision.Kind == AwPreviewUrlDecisionKind.AllowHttp && decision.NormalizedUri is not null)
            {
                AddressText = initialUrl;
                CurrentUri = decision.NormalizedUri;
            }
            else if (decision.Kind == AwPreviewUrlDecisionKind.AllowLocalFile && decision.LocalFilePath is not null)
            {
                OpenLocalHtmlTarget(decision.LocalFilePath, navigateController: false);
            }
            else
            {
                AddressText = initialUrl;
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
    public partial bool IsInitializationError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebViewSurface))]
    public partial bool IsDeferredRestore { get; set; }

    public string? CurrentUrl => CurrentUri?.AbsoluteUri;

    public bool IsLocalHtmlFile => !string.IsNullOrWhiteSpace(LocalFilePath);

    public bool IsServingViaLoopback => _localServer is not null;

    public AwLocalHtmlPreviewServer? LocalServer => _localServer;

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

    public bool IsBlankState => CurrentUri is null && !HasLoadError;

    public bool ShowWebViewSurface => CurrentUri is not null && !IsDeferredRestore && !HasLoadError;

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
                IsInitializationError = false;
                CurrentUri = httpUri;
                AddressText = httpUri.AbsoluteUri;
                Controller.Navigate(httpUri);
                return true;

            case AwPreviewUrlDecisionKind.AllowLocalFile when decision.LocalFilePath is { } filePath:
                PolicyErrorMessage = null;
                return OpenLocalHtmlTarget(filePath, navigateController: true);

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
        if (_disposed)
        {
            return;
        }

        LoadErrorMessage = null;
        IsInitializationError = false;
        PolicyErrorMessage = null;
        IsDeferredRestore = false;

        if (IsLocalHtmlFile && LocalFilePath is { } localPath)
        {
            if (!IsServingViaLoopback || !File.Exists(localPath))
            {
                OpenLocalHtmlTarget(localPath, navigateController: true);
                return;
            }
        }

        if (Controller.State == WebViewState.Ready)
        {
            Controller.Reload();
        }
        else if (CurrentUri is { } uri)
        {
            Controller.Navigate(uri);
        }
        else if (!string.IsNullOrWhiteSpace(AddressText))
        {
            NavigateToInput(AddressText);
        }
    }

    public void StopLoading()
    {
        _stopRequested = true;
        Controller.Stop();
        IsLoading = false;
    }

    public void SyncControllerFailureIfNeeded()
    {
        if (Controller.State == WebViewState.Failed && !HasLoadError)
        {
            IsLoading = false;
            IsInitializationError = true;
            LoadErrorMessage = FormatInitializationFailure(Controller.FailureReason, Controller.FailureMessage);
        }
    }

    public void HandleStateChanged(WebViewStateChangedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        switch (args.CurrentState)
        {
            case WebViewState.Attaching:
            case WebViewState.Initializing:
                if (CurrentUri is not null)
                {
                    IsLoading = true;
                }

                break;

            case WebViewState.Ready:
                CanGoBack = Controller.CanGoBack;
                CanGoForward = Controller.CanGoForward;
                break;

            case WebViewState.Failed:
                IsLoading = false;
                if (!HasLoadError)
                {
                    IsInitializationError = true;
                    LoadErrorMessage = FormatInitializationFailure(Controller.FailureReason, Controller.FailureMessage);
                }

                break;

            case WebViewState.Disposed:
                IsLoading = false;
                break;
        }
    }

    public void HandleInitializationFailed(WebViewInitializationFailedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        IsLoading = false;
        IsInitializationError = true;
        LoadErrorMessage = FormatInitializationFailure(args.Reason, args.Message);
    }

    public void HandleProcessTerminated(WebProcessTerminatedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        IsLoading = false;
        LoadErrorMessage = AppLangResources.Format(AppLangResourceKind.WebPreviewProcessTerminated, args.Kind.ToString());
    }

    public void HandleNavigationStarting(WebNavigationStartingEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        var decision = AwPreviewUrlPolicy.Evaluate(args.Uri.AbsoluteUri);
        if (decision.Kind == AwPreviewUrlDecisionKind.Deny)
        {
            args.Cancel = true;
            _lastCancelledNavigationUri = args.Uri;
            PolicyErrorMessage = decision.Reason;
            return;
        }

        if (ShouldHandOffExternalNavigation(args.Uri))
        {
            args.Cancel = true;
            _lastCancelledNavigationUri = args.Uri;
            _ = OpenExternalUriAsync(args.Uri);
            return;
        }

        _lastCancelledNavigationUri = null;
        _stopRequested = false;
        IsLoading = true;
    }

    public void HandleNavigationCompleted(WebNavigationCompletedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (_disposed)
        {
            return;
        }

        IsLoading = false;
        CanGoBack = Controller.CanGoBack;
        CanGoForward = Controller.CanGoForward;

        if (args.IsSuccess)
        {
            _lastCancelledNavigationUri = null;
            _stopRequested = false;
            LoadErrorMessage = null;
            IsInitializationError = false;

            if (_localServer is not null && _localServer.TryResolveLocalPath(args.Uri, out var resolvedLocalPath))
            {
                if (!UriEquals(args.Uri, _localServer.EntryUri))
                {
                    SetLocalFileMetadata(resolvedLocalPath);
                    AddressText = resolvedLocalPath;
                }

                CurrentUri = args.Uri;
            }
            else if (!IsServingViaLoopback && args.Uri.Scheme is "http" or "https")
            {
                CurrentUri = args.Uri;
                AddressText = args.Uri.AbsoluteUri;
            }

            return;
        }

        if (IsSuppressedCancellation(args))
        {
            _lastCancelledNavigationUri = null;
            _stopRequested = false;
            return;
        }

        LoadErrorMessage = FormatNavigationFailure(args);
    }

    public static string FormatWebErrorStatusName(int platformErrorCode) => platformErrorCode switch
    {
        0 => "Unknown",
        1 => "CertificateCommonNameIsIncorrect",
        2 => "CertificateExpired",
        3 => "ClientCertificateContainsErrors",
        4 => "CertificateRevoked",
        5 => "CertificateIsInvalid",
        6 => "ServerUnreachable",
        7 => "Timeout",
        8 => "InvalidServerResponse",
        9 => "ConnectionAborted",
        10 => "ConnectionReset",
        11 => "Disconnected",
        12 => "CannotConnect",
        13 => "HostNameNotResolved",
        14 => "OperationCanceled",
        15 => "RedirectFailed",
        16 => "UnexpectedError",
        17 => "AuthenticationRequired",
        18 => "ProxyAuthenticationRequired",
        _ => "Error",
    };

    /// <summary>
    /// Returns true when the preview is currently showing a localhost/loopback page and an in-page navigation
    /// targets a non-loopback HTTP(S) origin that should be handed off to the system browser instead.
    /// </summary>
    public bool ShouldHandOffExternalNavigation(Uri? targetUri)
    {
        if (targetUri is null || targetUri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (targetUri.IsLoopback)
        {
            return false;
        }

        var browsingLoopback = IsLocalHtmlFile || CurrentUri is { IsLoopback: true };
        return browsingLoopback && CurrentUri != targetUri;
    }

    /// <summary>Hands off an external URI to the system browser via <see cref="Launcher"/>.</summary>
    public async Task<bool> OpenExternalUriAsync(Uri targetUri, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetUri);
        LastExternalUri = targetUri;

        var launcher = Launcher
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwPlatformServices>()?.Launcher : null);
        if (launcher is { IsSupported: true })
        {
            return await launcher.LaunchUriAsync(targetUri, ct).ConfigureAwait(false);
        }

        return false;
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

    private bool OpenLocalHtmlTarget(string filePath, bool navigateController)
    {
        var fullPath = Path.GetFullPath(filePath);
        SetLocalFileMetadata(fullPath);
        AddressText = fullPath;

        var serverUri = TryStartLocalPreviewServer(fullPath, out var errorMessage);
        if (serverUri is null)
        {
            CurrentUri = null;
            IsInitializationError = false;
            LoadErrorMessage = errorMessage;
            return false;
        }

        IsInitializationError = false;
        LoadErrorMessage = null;
        CurrentUri = serverUri;
        if (navigateController)
        {
            Controller.Navigate(serverUri);
        }

        return true;
    }

    private Uri? TryStartLocalPreviewServer(string filePath, out string? errorMessage)
    {
        DisposeLocalServer();
        errorMessage = null;

        if (!File.Exists(filePath))
        {
            errorMessage = AppLangResources.Format(AppLangResourceKind.WebPreviewLocalFileNotFound, filePath);
            return null;
        }

        var fileInfo = new FileInfo(filePath);
        var resolvedFile = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? fileInfo.FullName;
        var fileDirectory = Path.GetDirectoryName(Path.GetFullPath(resolvedFile))
            ?? Path.GetDirectoryName(filePath);

        // Prefer serving from ProjectRoot so workspace-relative assets resolve, then fall back to the
        // file's own directory when the HTML file lives outside ProjectRoot (or links outside it).
        var candidateRoots = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(ProjectRoot) && Directory.Exists(ProjectRoot))
        {
            candidateRoots.Add(ProjectRoot);
        }

        if (!string.IsNullOrWhiteSpace(fileDirectory)
            && Directory.Exists(fileDirectory)
            && !candidateRoots.Contains(fileDirectory, StringComparer.OrdinalIgnoreCase))
        {
            candidateRoots.Add(fileDirectory);
        }

        Exception? lastError = null;
        foreach (var root in candidateRoots)
        {
            try
            {
                _localServer = new AwLocalHtmlPreviewServer(root, filePath, enableAutoReload: true);
                _localServer.ReloadRequested += OnLocalServerReloadRequested;
                return _localServer.EntryUri;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or DirectoryNotFoundException or SocketException or ArgumentException)
            {
                lastError = e;
                DisposeLocalServer();
            }
        }

        var detail = lastError?.Message ?? "Unable to determine preview root directory.";
        errorMessage = AppLangResources.Format(AppLangResourceKind.WebPreviewLocalServerFailed, Path.GetFileName(filePath), detail);
        return null;
    }

    private bool IsSuppressedCancellation(WebNavigationCompletedEventArgs args)
    {
        if (args.PlatformErrorCode != WebView2OperationCanceledCode)
        {
            return false;
        }

        if (_stopRequested)
        {
            return true;
        }

        if (_lastCancelledNavigationUri is not null && UriEquals(_lastCancelledNavigationUri, args.Uri))
        {
            return true;
        }

        // A superseded in-flight navigation (e.g., user typed a new URL) should not fail the active page.
        return CurrentUri is not null && !UriEquals(CurrentUri, args.Uri);
    }

    private static string FormatInitializationFailure(WebViewFailureReason reason, string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message) ? reason.ToString() : message.Trim();
        return AppLangResources.Format(AppLangResourceKind.WebPreviewInitFailedDetail, reason.ToString(), detail);
    }

    private static string FormatNavigationFailure(WebNavigationCompletedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.ErrorMessage))
        {
            return args.ErrorMessage.Trim();
        }

        if (args.HttpStatusCode is >= 400)
        {
            return AppLangResources.Format(AppLangResourceKind.WebPreviewNavigationHttpError, args.HttpStatusCode.Value);
        }

        if (args.PlatformErrorCode is { } code)
        {
            return AppLangResources.Format(
                AppLangResourceKind.WebPreviewNavigationErrorWithCode,
                FormatWebErrorStatusName(code),
                code);
        }

        return AppLangResources.Get(AppLangResourceKind.WebPreviewLoadFailedHint);
    }

    private static bool UriEquals(Uri? a, Uri? b) =>
        a is not null
        && b is not null
        && string.Equals(a.AbsoluteUri, b.AbsoluteUri, StringComparison.Ordinal);

    private void OnLocalServerReloadRequested(object? sender, EventArgs e)
    {
        if (_disposed || IsDeferredRestore)
        {
            return;
        }

        if (AwAppHost.IsInitialized
            && AwAppHost.TryGetExisting<AwPlatformServices>() is { Dispatcher: { } dispatcher }
            && !dispatcher.CheckAccess())
        {
            dispatcher.Post(() =>
            {
                if (!_disposed && !IsDeferredRestore)
                {
                    Reload();
                }
            });
            return;
        }

        Reload();
    }

    private void DisposeLocalServer()
    {
        if (_localServer is not null)
        {
            _localServer.ReloadRequested -= OnLocalServerReloadRequested;
            _localServer.Dispose();
            _localServer = null;
        }
    }
}
