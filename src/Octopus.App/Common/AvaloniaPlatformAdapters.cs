using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Octopus.App.Common.Abstractions;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Platform;

namespace Octopus.App.Common;

/// <summary>Avalonia adapter for <see cref="IAppClipboard"/> anchored to the main window.</summary>
internal sealed class AvaloniaAppClipboard(IWindowAccessor windows, IUiDispatcher dispatcher) : IAppClipboard
{
    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return null;
            return await clipboard.TryGetTextAsync();
        });
    }

    public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(text);
        });
    }

    public Task<string?> GetHtmlAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return null;
            using var data = await clipboard.TryGetDataAsync();
            if (data is null) return null;
            var format = data.Formats.FirstOrDefault(IsHtmlFormat);
            if (format is null) return null;
            foreach (var item in data.Items)
            {
                if (!item.Formats.Contains(format)) continue;
                var raw = await item.TryGetRawAsync(format);
                var decoded = DecodeHtml(raw);
                if (decoded is not null) return decoded;
            }
            return null;
        });
    }

    public Task SetHtmlAsync(string plainText, string htmlFragment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ArgumentNullException.ThrowIfNull(htmlFragment);
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return;
            await RichClipboardWriter.WriteAsync(clipboard, plainText, htmlFragment);
        });
    }

    public Task<AppClipboardImage?> GetImageAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return null;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null) return null;
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            return new AppClipboardImage(stream.ToArray(), "image/png");
        });
    }

    public Task SetImageAsync(byte[] imageBytes, string mimeType = "image/png", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null || imageBytes.Length == 0) return;
            using var stream = new MemoryStream(imageBytes);
            using var bitmap = new Bitmap(stream);
            var item = new DataTransferItem();
            item.SetBitmap(bitmap);
            using var data = new DataTransfer();
            data.Add(item);
            await clipboard.SetDataAsync(data);
        });
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var clipboard = windows.Window?.Clipboard;
            if (clipboard is null) return;
            await clipboard.ClearAsync();
        });
    }

    private static bool IsHtmlFormat(DataFormat format) =>
        string.Equals(format.Identifier, "HTML Format", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format.Identifier, "public.html", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format.Identifier, "text/html", StringComparison.OrdinalIgnoreCase);

    private static string? DecodeHtml(object? raw) => raw switch
    {
        byte[] bytes when HtmlClipboardMarkdown.IsCfHtml(bytes) => HtmlClipboardMarkdown.ExtractCfHtmlFragment(bytes, ansi: null),
        _ => ComposerRichPaste.DecodeClipboardValue(raw),
    };
}

/// <summary>Avalonia adapter for <see cref="IAppStoragePicker"/> anchored to the main window.</summary>
internal sealed class AvaloniaAppStoragePicker(IWindowAccessor windows, IUiDispatcher dispatcher) : IAppStoragePicker
{
    public async Task<string?> OpenFileAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        var effective = (options ?? new AppOpenFileOptions()) with { AllowMultiple = false };
        var files = await OpenFilesAsync(effective, cancellationToken).ConfigureAwait(false);
        return files.Count == 0 ? null : files[0];
    }

    public Task<IReadOnlyList<string>> OpenFilesAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? new AppOpenFileOptions(AllowMultiple: true);
        return dispatcher.InvokeAsync<IReadOnlyList<string>>(async () =>
        {
            var storage = windows.Window?.StorageProvider;
            if (storage is null) return [];
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(effective.StartDirectory) && Directory.Exists(effective.StartDirectory))
            {
                start = await storage.TryGetFolderFromPathAsync(effective.StartDirectory);
            }
            var pickerOptions = new FilePickerOpenOptions
            {
                Title = effective.Title,
                AllowMultiple = effective.AllowMultiple,
                SuggestedStartLocation = start,
                FileTypeFilter = MapFilters(effective.FileTypes),
            };
            var files = await storage.OpenFilePickerAsync(pickerOptions);
            return files
                .Select(static f => f.TryGetLocalPath())
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToList();
        });
    }

    public Task<string?> SaveFileAsync(AppSaveFileOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            var storage = windows.Window?.StorageProvider;
            if (storage is null) return null;
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(options.StartDirectory) && Directory.Exists(options.StartDirectory))
            {
                start = await storage.TryGetFolderFromPathAsync(options.StartDirectory);
            }
            var pickerOptions = new FilePickerSaveOptions
            {
                Title = options.Title,
                SuggestedFileName = options.SuggestedFileName,
                SuggestedStartLocation = start,
                DefaultExtension = options.DefaultExtension,
                ShowOverwritePrompt = options.ShowOverwritePrompt,
                FileTypeChoices = MapFilters(options.FileTypes),
            };
            var file = await storage.SaveFilePickerAsync(pickerOptions);
            return file?.TryGetLocalPath();
        });
    }

    public async Task<string?> PickFolderAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        var effective = (options ?? new AppFolderPickerOptions()) with { AllowMultiple = false };
        var folders = await PickFoldersAsync(effective, cancellationToken).ConfigureAwait(false);
        return folders.Count == 0 ? null : folders[0];
    }

    public Task<IReadOnlyList<string>> PickFoldersAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? new AppFolderPickerOptions(AllowMultiple: true);
        return dispatcher.InvokeAsync<IReadOnlyList<string>>(async () =>
        {
            var storage = windows.Window?.StorageProvider;
            if (storage is null) return [];
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(effective.StartDirectory) && Directory.Exists(effective.StartDirectory))
            {
                start = await storage.TryGetFolderFromPathAsync(effective.StartDirectory);
            }
            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = effective.Title,
                AllowMultiple = effective.AllowMultiple,
                SuggestedStartLocation = start,
            });
            return folders
                .Select(static f => f.TryGetLocalPath())
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToList();
        });
    }

    private static List<FilePickerFileType>? MapFilters(IReadOnlyList<AppFileTypeFilter>? filters)
    {
        if (filters is not { Count: > 0 }) return null;
        return filters
            .Select(static f => new FilePickerFileType(f.Name)
            {
                Patterns = f.Patterns,
                MimeTypes = f.MimeTypes,
                AppleUniformTypeIdentifiers = f.AppleUniformTypeIdentifiers,
            })
            .ToList();
    }
}

/// <summary>Avalonia + <see cref="IFileOpener"/> adapter for <see cref="IAppLauncher"/>.</summary>
internal sealed class AvaloniaAppLauncher(
    IWindowAccessor windows,
    IFileOpener fileOpener,
    IUiDispatcher dispatcher) : IAppLauncher
{
    public Task<bool> OpenUriAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();
        return dispatcher.InvokeAsync(async () =>
        {
            if (windows.Window?.Launcher is { } launcher)
            {
                return await launcher.LaunchUriAsync(uri);
            }
            return fileOpener.OpenUrl(uri.AbsoluteUri);
        });
    }

    public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TryRun(() => fileOpener.Open(path), path));
    }

    public Task<bool> OpenFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TryRun(() => fileOpener.Open(path), path));
    }

    public Task<bool> RevealInFileManagerAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TryRun(() => fileOpener.Reveal(path), path));
    }

    private static bool TryRun(Action action, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>Adapter bridging <see cref="IAppNotificationService"/> to <see cref="ISystemNotificationService"/>.</summary>
internal sealed class AvaloniaAppNotificationService : IAppNotificationService, IDisposable
{
    private readonly ISystemNotificationService _inner;

    public AvaloniaAppNotificationService(ISystemNotificationService inner)
    {
        _inner = inner;
        _inner.Activated += OnInnerActivated;
    }

    public event EventHandler<string?>? Activated;

    public void Initialize() => _inner.Initialize();

    public void Send(AppNotificationRequest notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        _inner.Send(notification.Title, notification.Body, notification.PlaySound, notification.ActionId);
    }

    public void Dispose() => _inner.Activated -= OnInnerActivated;

    private void OnInnerActivated(object? sender, string? actionId) => Activated?.Invoke(this, actionId);
}

/// <summary>Avalonia adapter bridging <see cref="IAppTrayService"/> to <see cref="TrayService"/> and <see cref="TrayIcon"/>.</summary>
internal sealed class AvaloniaAppTrayService(TrayService tray, IUiDispatcher dispatcher) : IAppTrayService
{
    public bool CanHideToTray => tray.CanHideToTray;

    public bool HidesOnClose => tray.HidesOnClose;

    public bool AsksOnClose => tray.AsksOnClose;

    public bool IsVisible
    {
        get => PrimaryIcon()?.IsVisible ?? false;
        set
        {
            void Apply()
            {
                if (PrimaryIcon() is { } icon) icon.IsVisible = value;
            }
            if (dispatcher.CheckAccess()) Apply();
            else dispatcher.Post(Apply);
        }
    }

    public string? ToolTipText
    {
        get => PrimaryIcon()?.ToolTipText;
        set
        {
            void Apply()
            {
                if (PrimaryIcon() is { } icon) icon.ToolTipText = value;
            }
            if (dispatcher.CheckAccess()) Apply();
            else dispatcher.Post(Apply);
        }
    }

    public void ShowMainWindow()
    {
        if (dispatcher.CheckAccess()) tray.ShowWindow();
        else dispatcher.Post(tray.ShowWindow);
    }

    private static TrayIcon? PrimaryIcon() =>
        Application.Current is { } app ? TrayIcon.GetIcons(app)?.FirstOrDefault() : null;
}

/// <summary>Avalonia adapter bridging <see cref="IAppWindowService"/> to <see cref="IWindowAccessor"/>.</summary>
internal sealed class AvaloniaAppWindowService : IAppWindowService, IDisposable
{
    private readonly IWindowAccessor _windows;
    private readonly IUiDispatcher _dispatcher;

    public AvaloniaAppWindowService(IWindowAccessor windows, IUiDispatcher dispatcher)
    {
        _windows = windows;
        _dispatcher = dispatcher;
        _windows.WindowChanged += OnWindowChanged;
    }

    public bool HasMainWindow => _windows.Window is not null;

    public bool IsVisible => _windows.Window is Window { IsVisible: true };

    public bool IsActive => _windows.Window is Window { IsActive: true, IsVisible: true };

    public bool IsHeadless => Application.Current?.ApplicationLifetime is null;

    public AppWindowState State
    {
        get
        {
            if (_windows.Window is not Window window) return AppWindowState.Hidden;
            if (!window.IsVisible) return AppWindowState.Hidden;
            return window.WindowState switch
            {
                WindowState.Minimized => AppWindowState.Minimized,
                WindowState.Maximized => AppWindowState.Maximized,
                WindowState.FullScreen => AppWindowState.FullScreen,
                _ => AppWindowState.Normal,
            };
        }
    }

    public AppWindowSize ClientSize =>
        _windows.Window is { } top
            ? new AppWindowSize(top.ClientSize.Width, top.ClientSize.Height)
            : default;

    public AppWindowBounds? Bounds =>
        _windows.Window is Window window
            ? new AppWindowBounds(window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height)
            : null;

    public event EventHandler? MainWindowChanged;

    public void Show() => RunOnUi(static window =>
    {
        if (!window.IsVisible) window.Show();
    });

    public void Hide() => RunOnUi(static window =>
    {
        if (window.IsVisible) window.Hide();
    });

    public void Activate() => RunOnUi(static window => window.Activate());

    public void RestoreAndActivate() => RunOnUi(static window =>
    {
        if (!window.IsVisible) window.Show();
        WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(window);
    });

    public void Close() => RunOnUi(static window => window.Close());

    public void Dispose() => _windows.WindowChanged -= OnWindowChanged;

    private void RunOnUi(Action<Window> action)
    {
        void Execute()
        {
            if (_windows.Window is Window window) action(window);
        }
        if (_dispatcher.CheckAccess()) Execute();
        else _dispatcher.Post(Execute);
    }

    private void OnWindowChanged(object? sender, TopLevel? e) => MainWindowChanged?.Invoke(this, EventArgs.Empty);
}
