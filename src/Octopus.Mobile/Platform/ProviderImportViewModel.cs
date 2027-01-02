using AwA.Arc;
using AwAUI.Svg;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.Mobile.Platform;

/// <summary>A computer the providers can go to.</summary>
public sealed class ProviderImportTargetViewModel(RemoteHost host, bool isSelected)
{
    public RemoteHost Host => host;
    public string Name => host.Name;
    public SvgDocument Icon => host.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public bool IsSelected => isSelected;
    public string Subtitle => MobileLangResources.Get(!host.IsCloud
        ? MobileLangResourceKind.ProviderImportHostOnline
        : host.IsOnline ? MobileLangResourceKind.ProviderImportHostCloudOnline : MobileLangResourceKind.ProviderImportHostCloudWakes);
}

/// <summary>One provider of the link, to take or to leave.</summary>
public sealed partial class ProviderImportItemViewModel(ProviderImportItem item, bool isSelected, Action changed) : ObservableObject
{
    public ProviderImportItem Item => item;
    public string Title => $"{item.Name} ({ProviderProtocolNames.DisplayLabel(item.Protocol)})";
    public string Subtitle => item.BaseUrl;
    [ObservableProperty] public partial bool IsSelected { get; set; } = isSelected;

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>
/// Asks before the model providers of an <c>octopus://provider/import</c> link are set up on a computer: where the key
/// would go, what is taken, and which computer gets it. Nothing is sent before the person confirms.
/// </summary>
public sealed partial class ProviderImportViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly CancellationTokenSource _life = new();
    private readonly ProviderImportPayload? _payload;
    private readonly string _apiKey;
    private RemoteHost? _target;
    private bool _disposed;

    public ProviderImportViewModel(string link, IRemoteWorkspace workspace, INavigator navigator)
    {
        _workspace = workspace;
        _navigator = navigator;
        _ = ProviderImportLink.TryParseString(link, out _payload, out _);
        _apiKey = _payload?.Items.Select(item => item.ApiKey?.Trim()).FirstOrDefault(key => !string.IsNullOrEmpty(key)) ?? "";
        var items = _payload?.Items ?? [];
        var anySelected = items.Any(item => item.SelectedByDefault);
        Items = [.. items.Select((item, index) => new ProviderImportItemViewModel(item, anySelected ? item.SelectedByDefault : index == 0, NotifySelection))];
        _workspace.Hosts.CollectionChanged += OnHostsChanged;
        _workspace.CloudChanged += RebuildTargets;
        RebuildTargets();
    }

    public IReadOnlyList<ProviderImportItemViewModel> Items { get; }
    [ObservableProperty] public partial IReadOnlyList<ProviderImportTargetViewModel> Targets { get; private set; } = [];

    public bool IsValid => _payload is { Items.Count: > 0 };
    public bool IsInvalid => !IsValid;
    public string ApiHost => _payload?.Items.Select(item => string.IsNullOrWhiteSpace(item.TargetHost) ? item.BaseUrl : item.TargetHost).FirstOrDefault() ?? "";
    public bool IsInsecure => _payload?.Items.Any(item => item.IsInsecureHttp) == true;
    public string SchemeText => IsInsecure ? "HTTP" : "HTTPS";
    public string Source => _payload?.Source ?? "";
    public bool HasSource => !string.IsNullOrWhiteSpace(Source);
    public bool HasApiKey => _apiKey.Length > 0;
    public string ApiKeyText => IsKeyShown ? _apiKey : Mask(_apiKey);
    public string KeyToggleText => MobileLangResources.Get(IsKeyShown ? MobileLangResourceKind.ProviderImportHideKey : MobileLangResourceKind.ProviderImportShowKey);
    public string EndpointsHeader => MobileLangResources.Format(MobileLangResourceKind.ProviderImportEndpointsHeader, Items.Count);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApiKeyText), nameof(KeyToggleText))]
    public partial bool IsKeyShown { get; private set; }

    /// <summary>The providers also show in the quick-launch menu of the computer.</summary>
    [ObservableProperty] public partial bool PinToLauncher { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm), nameof(ConfirmText))]
    public partial bool IsImporting { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm), nameof(ConfirmText))]
    public partial bool IsDone { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasTargets => Targets.Count > 0;
    // The cloud computer can exist before it has a row: it is woken without one.
    private bool CanWakeCloud => _target is null && _workspace.CloudMachine is not null;
    public bool HasNoTarget => _target is null && _workspace.CloudMachine is null;
    public bool ShowCloudMachineRow => !HasTargets && _workspace.CloudMachine is not null;
    public string CloudMachineName => _workspace.CloudMachine is { Name.Length: > 0 } machine ? machine.Name : "Octopus Cloud";
    public bool CanConfirm => IsDone || (!IsImporting && IsValid && Items.Any(item => item.IsSelected) && (_target is not null || CanWakeCloud));
    public string ConfirmText => MobileLangResources.Get(
        IsImporting ? MobileLangResourceKind.ProviderImportWorking
        : IsDone ? MobileLangResourceKind.ProviderImportDone
        : MobileLangResourceKind.ProviderImportConfirm);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workspace.Hosts.CollectionChanged -= OnHostsChanged;
        _workspace.CloudChanged -= RebuildTargets;
        _life.Cancel();
        _life.Dispose();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void ToggleKey() => IsKeyShown = !IsKeyShown;

    [RelayCommand]
    private void ChooseTarget(ProviderImportTargetViewModel target)
    {
        if (IsImporting) return;
        _target = target.Host;
        RebuildTargets();
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (IsDone)
        {
            _navigator.Back();
            return;
        }
        if (IsImporting || _payload is null) return;
        var selected = Items.Where(item => item.IsSelected).Select(item => item.Item).ToList();
        if (selected.Count == 0)
        {
            ErrorText = MobileLangResources.Get(MobileLangResourceKind.ProviderImportSelectOne);
            return;
        }
        IsImporting = true;
        ErrorText = null;
        StatusText = null;
        try
        {
            var target = _target;
            if (target is null or { IsCloud: true, IsOnline: false })
            {
                StatusText = MobileLangResources.Get(MobileLangResourceKind.ProviderImportWaking);
                target = await _workspace.WakeCloudAsync(target, _life.Token)
                    ?? throw new IOException(MobileLangResources.Get(MobileLangResourceKind.ProviderImportNoTarget));
            }
            else if (target is { IsCloud: true, IsPaired: false })
            {
                target = await _workspace.ConnectCloudHostAsync(target, _life.Token) ?? target;
            }
            StatusText = MobileLangResources.Format(MobileLangResourceKind.ProviderImportSending, target.Name);
            var upserts = selected.ConvertAll(ToMessage);
            await _workspace.UpdateHostSettingsAsync(target, new UpdateHostSettingsMessage { UpsertProviders = upserts }, _life.Token);
            StatusText = MobileLangResources.Format(MobileLangResourceKind.ProviderImportSucceeded, [upserts.Count, target.Name]);
            IsDone = true;
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception e) when (e is IOException or RemoteException or HandshakeException or TimeoutException or NotSupportedException or OperationCanceledException)
        {
            StatusText = null;
            ErrorText = MobileLangResources.Format(MobileLangResourceKind.ProviderImportFailed, e.Message);
        }
        finally
        {
            IsImporting = false;
        }
    }

    private void OnHostsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RebuildTargets();

    private void RebuildTargets()
    {
        List<RemoteHost> hosts =
        [
            .. _workspace.Hosts
                .Where(host => host.IsCloud || (host.IsPaired && host.IsOnline))
                .OrderByDescending(host => host.IsCloud)
                .ThenByDescending(host => host.IsOnline),
        ];
        // What the link names, then the cloud computer: it is the one that is there whatever is switched on at home.
        if (_target is null || !hosts.Contains(_target))
        {
            _target = hosts.Find(host => _payload?.CloudMachineId is { Length: > 0 } id && string.Equals(host.CloudMachineId, id, StringComparison.OrdinalIgnoreCase))
                ?? hosts.FirstOrDefault();
        }
        Targets = [.. hosts.Select(host => new ProviderImportTargetViewModel(host, ReferenceEquals(host, _target)))];
        OnPropertyChanged(string.Empty);
    }

    private void NotifySelection() => OnPropertyChanged(nameof(CanConfirm));

    private HostProviderUpsertMessage ToMessage(ProviderImportItem item) => new()
    {
        ExternalId = NullIfBlank(item.ExternalId),
        Source = NullIfBlank(_payload?.Source) ?? "deep-link",
        Name = NullIfBlank(item.Name) ?? item.TargetHost ?? item.Protocol.ToString(),
        Protocol = ProviderProtocolNames.ToConfigName(item.Protocol),
        BaseUrl = item.Protocol == ProviderProtocol.GeminiOfficialKey ? "" : item.BaseUrl.Trim().TrimEnd('/'),
        Endpoints = item.Endpoints is { Count: > 0 }
            ?
            [
                .. item.Endpoints.Select(static ep => new HostProviderEndpointMessage
                {
                    Protocol = ProviderProtocolNames.ToConfigName(ep.Protocol),
                    BaseUrl = ep.Protocol == ProviderProtocol.GeminiOfficialKey ? "" : (ep.BaseUrl ?? "").Trim().TrimEnd('/'),
                    Enabled = ep.Enabled,
                    AuthEnvPreference = ep.AuthEnvPreference,
                    Headers = ep.Headers.Count > 0 ? new Dictionary<string, string>(ep.Headers, StringComparer.Ordinal) : null,
                }),
            ]
            : null,
        Headers = item.Headers.Count > 0 ? new Dictionary<string, string>(item.Headers, StringComparer.Ordinal) : null,
        Enabled = true,
        AllowRemoteTunnel = item.AllowRemoteTunnel,
        ApiKey = NullIfBlank(item.ApiKey),
        AuthEnvPreference = item.Protocol == ProviderProtocol.Anthropic ? item.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN" : null,
        IsolateConfigDir = item.IsolateConfigDir,
        EnableAutoModeServer = item.Protocol == ProviderProtocol.Anthropic && item.EnableAutoModeServer,
        ReplaceModels = item.Models.Count > 0,
        ModelIds = [.. item.Models.Where(model => model.Enabled).Select(model => model.Id)],
        Models = item.Models.Count == 0 ? null :
        [
            .. item.Models.Select(model => new HostProviderModelMessage
            {
                Id = model.Id,
                DisplayName = model.DisplayName,
                Enabled = model.Enabled,
                Tier = model.Tier == ModelSlotTier.None ? null : model.Tier.ToString(),
                SupportedEfforts = model.SupportedEfforts is { Count: > 0 } efforts ? [.. efforts] : null,
                ContextWindow = model.ContextWindow,
                Protocols = model.Protocols is { Count: > 0 } ? [.. model.Protocols.Select(ProviderProtocolNames.ToConfigName)] : null,
            }),
        ],
        PinAgents = PinToLauncher ? AgentsToPin(item) : null,
    };

    private static List<string> AgentsToPin(ProviderImportItem item)
    {
        if (item.PinAgents.Count > 0) return [.. item.PinAgents.Where(agent => !string.IsNullOrWhiteSpace(agent)).Select(agent => agent.Trim())];
        return item.Protocol switch
        {
            ProviderProtocol.Anthropic => ["claude"],
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => ["gemini"],
            _ => ["codex"],
        };
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Mask(string secret) =>
        secret.Length <= 8 ? new string('•', secret.Length) : $"{secret[..4]}••••••••{secret[^4..]}";
}
