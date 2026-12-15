using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Import;
using Octopus.Runtime.Import;
using TKCode.Arc;

namespace Octopus.App.Import;

/// <summary>Selectable project row in <see cref="ExternalImportDialogView"/>.</summary>
public sealed partial class ExternalImportProjectRow : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public ExternalImportProjectRow(ExternalImportProjectCandidate candidate, Action onSelectionChanged)
    {
        Candidate = candidate;
        _onSelectionChanged = onSelectionChanged;
        IsEnabled = candidate.ExistsOnDisk;
        IsSelected = candidate.ExistsOnDisk;

        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(candidate.GroupName))
        {
            parts.Add(candidate.GroupName);
        }
        var wtCount = candidate.Workspaces.Count(w => w.ExistsOnDisk);
        if (wtCount > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.ExternalImportMetaWorktrees, wtCount));
        }
        if (candidate.RunConfigurations.Count > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.ExternalImportMetaScripts, candidate.RunConfigurations.Count));
        }
        if (candidate.Sessions.Count > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.ExternalImportMetaSessions, candidate.Sessions.Count));
        }
        MetaSummary = string.Join(" · ", parts);
        HasMetaSummary = MetaSummary.Length > 0;

        if (!candidate.ExistsOnDisk)
        {
            StatusLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportStatusMissing);
            StatusTone = BadgeTone.Warning;
        }
        else if (candidate.AlreadyInOctopus)
        {
            StatusLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportStatusExisting);
            StatusTone = BadgeTone.Neutral;
        }
        else
        {
            StatusLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportStatusNew);
            StatusTone = BadgeTone.Success;
        }
    }

    public ExternalImportProjectCandidate Candidate { get; }
    public string SourceId => Candidate.SourceId;
    public string Name => Candidate.Name;
    public string Path => Candidate.Path;
    public bool IsEnabled { get; }
    public string MetaSummary { get; }
    public bool HasMetaSummary { get; }
    public string StatusLabel { get; }
    public BadgeTone StatusTone { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();
}

/// <summary>Selectable Orca Bot row in <see cref="ExternalImportDialogView"/>.</summary>
public sealed partial class ExternalImportBotRow : ObservableObject
{
    private readonly Action _onSelectionChanged;

    public ExternalImportBotRow(ExternalImportBotCandidate candidate, Action onSelectionChanged)
    {
        Candidate = candidate;
        _onSelectionChanged = onSelectionChanged;
        IsEnabled = !candidate.AlreadyInOctopus;
        IsSelected = !candidate.AlreadyInOctopus;

        var parts = new List<string>(4) { candidate.AgentId };
        if (!string.IsNullOrWhiteSpace(candidate.Model))
        {
            parts.Add(candidate.Model);
        }
        if (candidate.HasSoul)
        {
            parts.Add("SOUL.md");
        }
        if (candidate.HasMemory || candidate.MemoryFileCount > 0)
        {
            parts.Add("MEMORY.md");
        }
        MetaSummary = string.Join(" · ", parts);

        if (candidate.AlreadyInOctopus)
        {
            StatusLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportStatusExisting);
            StatusTone = BadgeTone.Neutral;
        }
        else
        {
            StatusLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportStatusNew);
            StatusTone = BadgeTone.Success;
        }
    }

    public ExternalImportBotCandidate Candidate { get; }
    public string SourceId => Candidate.SourceId;
    public string Name => Candidate.Name;
    public string MetaSummary { get; }
    public bool IsEnabled { get; }
    public string StatusLabel { get; }
    public BadgeTone StatusTone { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onSelectionChanged();
}

/// <summary>ViewModel for the one-click Orca / T3 Code import modal dialog.</summary>
public sealed partial class ExternalImportDialogViewModel : ObservableObject, IDisposable
{
    private readonly IExternalImportService _importService;
    private readonly IPickerService? _pickers;
    private readonly Dictionary<ExternalImportSourceKind, string?> _customPathBySource = [];
    private ExternalImportScanResult? _lastScan;
    private CancellationTokenSource? _scanCts;
    private int _scanVersion;
    private bool _suppressReload;
    private bool _disposed;

    public ExternalImportDialogViewModel(
        IExternalImportService importService,
        IPickerService? pickers = null,
        ExternalImportSourceKind? initialSource = null)
    {
        _importService = importService;
        _pickers = pickers;

        var detections = importService.DetectAll();
        var orca = detections.FirstOrDefault(d => d.Kind == ExternalImportSourceKind.Orca);
        var t3 = detections.FirstOrDefault(d => d.Kind == ExternalImportSourceKind.T3Code);
        IsOrcaDetected = orca?.IsDetected ?? false;
        IsT3CodeDetected = t3?.IsDetected ?? false;

        var chosen = initialSource
            ?? (IsOrcaDetected ? ExternalImportSourceKind.Orca
                : IsT3CodeDetected ? ExternalImportSourceKind.T3Code
                : ExternalImportSourceKind.Orca);

        _suppressReload = true;
        SelectedSourceKey = ExternalImportSourceKinds.ToId(chosen);
        _suppressReload = false;
    }

    public event EventHandler? StateChanged;

    public bool IsOrcaDetected { get; }
    public bool IsT3CodeDetected { get; }

    public ObservableCollection<ExternalImportProjectRow> Projects { get; } = [];
    public ObservableCollection<ExternalImportBotRow> Bots { get; } = [];

    [ObservableProperty] public partial string SelectedSourceKey { get; set; } = ExternalImportSourceKinds.Orca;
    [ObservableProperty] public partial IReadOnlyList<SelectOption> ProfileOptions { get; private set; } = [];
    [ObservableProperty] public partial string? SelectedProfileId { get; set; }
    [ObservableProperty] public partial bool ShowProfilePicker { get; private set; }
    [ObservableProperty] public partial string ResolvedPathText { get; private set; } = "";
    [ObservableProperty] public partial bool IsScanning { get; private set; }
    [ObservableProperty] public partial bool IsImporting { get; private set; }
    [ObservableProperty] public partial bool HasScanData { get; private set; }
    [ObservableProperty] public partial bool ShowNotFound { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial bool HasError { get; private set; }
    [ObservableProperty] public partial string? WarningsText { get; private set; }
    [ObservableProperty] public partial bool HasWarnings { get; private set; }

    [ObservableProperty] public partial bool IncludeGroups { get; set; } = true;
    [ObservableProperty] public partial bool IncludeWorkspaces { get; set; } = true;
    [ObservableProperty] public partial bool IncludeRunConfigurations { get; set; } = true;
    [ObservableProperty] public partial bool IncludeSessions { get; set; } = true;
    [ObservableProperty] public partial bool IncludeBots { get; set; } = true;
    [ObservableProperty] public partial bool IncludeSettings { get; set; }

    [ObservableProperty] public partial bool HasGroups { get; private set; }
    [ObservableProperty] public partial bool HasWorkspaces { get; private set; }
    [ObservableProperty] public partial bool HasRunConfigurations { get; private set; }
    [ObservableProperty] public partial bool HasSessions { get; private set; }
    [ObservableProperty] public partial bool HasBots { get; private set; }
    [ObservableProperty] public partial bool HasSettings { get; private set; }
    [ObservableProperty] public partial bool HasProjects { get; private set; }

    [ObservableProperty] public partial string GroupsToggleLabel { get; private set; } = "";
    [ObservableProperty] public partial string WorkspacesToggleLabel { get; private set; } = "";
    [ObservableProperty] public partial string ScriptsToggleLabel { get; private set; } = "";
    [ObservableProperty] public partial string SessionsToggleLabel { get; private set; } = "";
    [ObservableProperty] public partial string BotsToggleLabel { get; private set; } = "";
    [ObservableProperty] public partial string ProjectsHeaderText { get; private set; } = "";

    public ExternalImportSourceKind SelectedSource =>
        ExternalImportSourceKinds.TryParse(SelectedSourceKey, out var k) ? k : ExternalImportSourceKind.Orca;

    public bool CanImport
    {
        get
        {
            if (IsScanning || IsImporting || _lastScan is null)
            {
                return false;
            }
            var hasProjects = Projects.Any(p => p.IsSelected && p.IsEnabled);
            var hasBots = IncludeBots && Bots.Any(b => b.IsSelected && b.IsEnabled);
            var hasSettings = IncludeSettings && HasSettings;
            return hasProjects || hasBots || hasSettings;
        }
    }

    public string ImportButtonText
    {
        get
        {
            var projectCount = Projects.Count(p => p.IsSelected && p.IsEnabled);
            var botCount = IncludeBots ? Bots.Count(b => b.IsSelected && b.IsEnabled) : 0;
            var total = projectCount + botCount + (IncludeSettings && HasSettings ? 1 : 0);
            return total > 0
                ? AppLangResources.Format(AppLangResourceKind.ExternalImportConfirmWithCount, total)
                : AppLangResources.Get(AppLangResourceKind.ExternalImportConfirm);
        }
    }

    public Task InitializeAsync() => ScanCurrentAsync();

    partial void OnSelectedSourceKeyChanged(string value)
    {
        if (_suppressReload)
        {
            return;
        }
        _suppressReload = true;
        SelectedProfileId = null;
        _suppressReload = false;
        _ = ScanCurrentAsync();
    }

    partial void OnSelectedProfileIdChanged(string? value)
    {
        if (_suppressReload)
        {
            return;
        }
        _ = ScanCurrentAsync();
    }

    partial void OnIncludeBotsChanged(bool value) => NotifyActionState();
    partial void OnIncludeSettingsChanged(bool value) => NotifyActionState();

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        if (_pickers is null || IsScanning || IsImporting)
        {
            return;
        }
        var picked = await _pickers.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }
        _customPathBySource[SelectedSource] = picked;
        _suppressReload = true;
        SelectedProfileId = null;
        _suppressReload = false;
        await ScanCurrentAsync();
    }

    [RelayCommand]
    private Task RescanAsync() => ScanCurrentAsync();

    [RelayCommand]
    private void SelectAllProjects()
    {
        foreach (var row in Projects)
        {
            if (row.IsEnabled)
            {
                row.IsSelected = true;
            }
        }
        NotifyActionState();
    }

    [RelayCommand]
    private void DeselectAllProjects()
    {
        foreach (var row in Projects)
        {
            row.IsSelected = false;
        }
        NotifyActionState();
    }

    public async Task<ExternalImportResult?> ExecuteImportAsync()
    {
        if (!CanImport || _lastScan is null)
        {
            return null;
        }
        IsImporting = true;
        ErrorMessage = null;
        HasError = false;
        NotifyActionState();

        try
        {
            var selection = new ExternalImportSelection
            {
                SelectedProjectSourceIds = Projects
                    .Where(p => p.IsSelected && p.IsEnabled)
                    .Select(p => p.SourceId)
                    .ToHashSet(StringComparer.Ordinal),
                SelectedBotSourceIds = Bots
                    .Where(b => b.IsSelected && b.IsEnabled)
                    .Select(b => b.SourceId)
                    .ToHashSet(StringComparer.Ordinal),
                IncludeGroups = IncludeGroups,
                IncludeWorkspaces = IncludeWorkspaces,
                IncludeRunConfigurations = IncludeRunConfigurations,
                IncludeSessions = IncludeSessions,
                IncludeBots = IncludeBots,
                IncludeSettings = IncludeSettings,
            };

            return await _importService.ExecuteAsync(_lastScan, selection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorMessage = ex.Message;
            HasError = true;
            return null;
        }
        finally
        {
            IsImporting = false;
            NotifyActionState();
        }
    }

    private async Task ScanCurrentAsync()
    {
        if (IsImporting || _disposed)
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        var version = ++_scanVersion;

        IsScanning = true;
        ErrorMessage = null;
        HasError = false;
        WarningsText = null;
        HasWarnings = false;
        NotifyActionState();

        var source = SelectedSource;
        _customPathBySource.TryGetValue(source, out var customPath);

        try
        {
            var scan = await _importService.ScanAsync(
                source,
                customPath,
                SelectedProfileId,
                ExternalImportDefaults.SessionMaxAgeDays,
                cts.Token);

            if (version != _scanVersion || _disposed)
            {
                return;
            }
            ApplyScan(scan);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (version != _scanVersion || _disposed)
            {
                return;
            }
            _lastScan = null;
            Projects.Clear();
            Bots.Clear();
            HasScanData = false;
            ShowNotFound = true;
            ErrorMessage = ex.Message;
            HasError = true;
        }
        finally
        {
            if (version == _scanVersion && !_disposed)
            {
                IsScanning = false;
                NotifyActionState();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
    }

    private void ApplyScan(ExternalImportScanResult scan)
    {
        _lastScan = scan;
        ResolvedPathText = string.IsNullOrWhiteSpace(scan.RootPath)
            ? AppLangResources.Get(AppLangResourceKind.ExternalImportPathNotDetected)
            : scan.RootPath;

        _suppressReload = true;
        ProfileOptions = [.. scan.Profiles.Select(p => new SelectOption(p.Id, p.Name))];
        SelectedProfileId = scan.ProfileId;
        ShowProfilePicker = scan.Profiles.Count > 1;
        _suppressReload = false;

        Projects.Clear();
        foreach (var project in scan.Projects)
        {
            Projects.Add(new ExternalImportProjectRow(project, NotifyActionState));
        }

        Bots.Clear();
        foreach (var bot in scan.Bots)
        {
            Bots.Add(new ExternalImportBotRow(bot, NotifyActionState));
        }

        HasProjects = Projects.Count > 0;
        HasGroups = scan.Groups.Count > 0;
        HasWorkspaces = scan.TotalWorkspaceCount > 0;
        HasRunConfigurations = scan.TotalRunConfigurationCount > 0;
        HasSessions = scan.TotalSessionCount > 0;
        HasBots = Bots.Count > 0;
        HasSettings = scan.Settings?.HasAnyValue ?? false;

        GroupsToggleLabel = AppLangResources.Format(AppLangResourceKind.ExternalImportOptionGroups, scan.Groups.Count);
        WorkspacesToggleLabel = AppLangResources.Format(AppLangResourceKind.ExternalImportOptionWorktrees, scan.TotalWorkspaceCount);
        ScriptsToggleLabel = AppLangResources.Format(AppLangResourceKind.ExternalImportOptionScripts, scan.TotalRunConfigurationCount);
        SessionsToggleLabel = AppLangResources.Format(AppLangResourceKind.ExternalImportOptionSessions, scan.TotalSessionCount, scan.SessionMaxAgeDays);
        BotsToggleLabel = AppLangResources.Format(AppLangResourceKind.ExternalImportOptionBots, Bots.Count);
        ProjectsHeaderText = AppLangResources.Format(AppLangResourceKind.ExternalImportProjectsHeader, scan.ExistingOnDiskProjectCount, scan.Projects.Count);

        HasScanData = scan.HasAnythingToImport || Projects.Count > 0;
        ShowNotFound = !HasScanData;

        if (scan.Warnings.Count > 0)
        {
            WarningsText = string.Join(Environment.NewLine, scan.Warnings);
            HasWarnings = true;
        }
        else
        {
            WarningsText = null;
            HasWarnings = false;
        }

        NotifyActionState();
    }

    private void NotifyActionState()
    {
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(ImportButtonText));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
