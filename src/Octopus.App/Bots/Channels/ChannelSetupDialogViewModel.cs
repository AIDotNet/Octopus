using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common.Abstractions;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Bots.Channels;

public sealed partial class ChannelAuthFieldInput(ChannelAuthFieldContribution fieldDef) : ObservableObject
{
    public string Key { get; } = fieldDef.Key;
    public string Label { get; } = fieldDef.Label;
    public string? Placeholder { get; } = fieldDef.Placeholder;
    public string? Help { get; } = fieldDef.Help;
    public string? HelpUrl { get; } = fieldDef.HelpUrl;
    public bool IsSecret { get; } = string.Equals(fieldDef.Type, "secret", StringComparison.OrdinalIgnoreCase);
    public bool IsPlain => !IsSecret;
    public bool HasHelp => !string.IsNullOrWhiteSpace(fieldDef.Help);
    public bool HasHelpUrl => !string.IsNullOrWhiteSpace(fieldDef.HelpUrl);

    [ObservableProperty] public partial string Value { get; set; } = "";
}

public sealed partial class ChannelDeliveryModeChoice(
    ChannelDeliveryModeOption option,
    Action<string> select) : ObservableObject
{
    public string Mode { get; } = option.Mode;
    public string Label { get; } = option.Recommended
        ? $"{option.Mode} · {AppLangResources.Get(AppLangResourceKind.BotChannelWizardRecommended)}"
        : option.Mode;
    public bool Supported { get; } = option.Supported;
    public bool Recommended { get; } = option.Recommended;
    public string? DisabledReason { get; } = option.DisabledReason;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select()
    {
        if (Supported) select(Mode);
    }
}

/// <summary>
/// 3-step channel onboarding wizard (+ post-setup pairing screen):
/// Step 1: Choose platform (official + marketplace link)
/// Step 2: Connect (dynamic form + help or QR login with countdown &amp; 3 states)
/// Step 3: Access &amp; reply delivery mode (unsupported disabled with reason tooltip; recommended tagged)
/// Step 4: Post-setup pairing code, deep link &amp; QR code with live pairing completion detection.
/// </summary>
public sealed partial class ChannelSetupDialogViewModel : ObservableObject, IDisposable
{
    private readonly IBotChannelBackend _backend;
    private readonly bool _ownsBackend;
    private readonly Action<string>? _openUrl;
    private readonly Action? _openMarketplace;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _qrCts;
    private Dictionary<string, string>? _qrCredentials;
    private BotChannelIdentityMessage? _qrOwner;
    private string? _createdBindingId;

    public ChannelSetupDialogViewModel(
        BotDefinition bot,
        IBotService bots,
        BotChannelRuntime runtime,
        string? preselectedProviderId = null,
        Action<string>? openUrl = null,
        Action? openMarketplace = null)
        : this(new LocalBotChannelBackend(bot, bots, runtime), ownsBackend: true, preselectedProviderId, openUrl, openMarketplace)
    {
    }

    internal ChannelSetupDialogViewModel(
        IBotChannelBackend backend,
        bool ownsBackend = false,
        string? preselectedProviderId = null,
        Action<string>? openUrl = null,
        Action? openMarketplace = null)
    {
        _backend = backend;
        _ownsBackend = ownsBackend;
        _openUrl = openUrl;
        _openMarketplace = openMarketplace;

        PermissionOptions =
        [
            new SelectOption(ChannelPermissions.Ask, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAsk)),
            new SelectOption(ChannelPermissions.ReadOnly, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionReadOnly)),
            new SelectOption(ChannelPermissions.Auto, AppLangResources.Get(AppLangResourceKind.BotSettingsPermissionAuto)),
        ];
        GroupPolicyOptions =
        [
            new SelectOption(ChannelGroupPolicies.Mention, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyMention)),
            new SelectOption(ChannelGroupPolicies.All, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyAll)),
            new SelectOption(ChannelGroupPolicies.Off, AppLangResources.Get(AppLangResourceKind.BotChannelDetailGroupPolicyOff)),
        ];

        _backend.PairingCompleted += OnPairingSucceeded;
        _ = LoadProvidersAsync(preselectedProviderId);
    }

    private async Task LoadProvidersAsync(string? preselectedProviderId)
    {
        try
        {
            var providers = await _backend.ListProvidersAsync(_lifetimeCts.Token);
            if (_lifetimeCts.IsCancellationRequested) return;
            Providers.Clear();
            foreach (var provider in providers)
            {
                Providers.Add(provider);
            }
            if (!string.IsNullOrWhiteSpace(preselectedProviderId))
            {
                var matched = Providers.FirstOrDefault(p =>
                    string.Equals(p.ProviderId, preselectedProviderId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.ChannelId, preselectedProviderId, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    SelectProvider(matched);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            HasError = true;
            StatusMessage = ex.Message;
        }
    }

    public bool ShowMarketplace => _backend.IsLocal && _openMarketplace is not null;

    public event EventHandler? CloseRequested;

    public ObservableCollection<ChannelProviderDescriptor> Providers { get; } = [];
    public ObservableCollection<ChannelAuthFieldInput> AuthFields { get; } = [];
    public ObservableCollection<ChannelDeliveryModeChoice> DeliveryChoices { get; } = [];
    public ObservableCollection<SelectOption> PermissionOptions { get; }
    public ObservableCollection<SelectOption> GroupPolicyOptions { get; }

    [ObservableProperty] public partial int Step { get; set; } = 1;
    [ObservableProperty] public partial ChannelProviderDescriptor? SelectedProvider { get; set; }
    [ObservableProperty] public partial string DisplayName { get; set; } = "";
    [ObservableProperty] public partial string? VerifiedAccountId { get; set; }
    [ObservableProperty] public partial bool IsVerifying { get; set; }
    [ObservableProperty] public partial bool IsVerified { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage), nameof(HasInfoStatus))]
    public partial string? StatusMessage { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInfoStatus))]
    public partial bool HasError { get; set; }
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasInfoStatus => HasStatusMessage && !HasError;

    // QR auth state
    [ObservableProperty] public partial QrCodeMatrix? QrMatrix { get; set; }
    [ObservableProperty] public partial string QrStateText { get; set; } = "";
    [ObservableProperty] public partial int QrCountdownSeconds { get; set; }
    private string? _qrToken;

    // Step 3 settings
    [ObservableProperty] public partial string SelectedStreamMode { get; set; } = ChannelStreamModes.Auto;
    [ObservableProperty] public partial string SelectedPermission { get; set; } = ChannelPermissions.Ask;
    [ObservableProperty] public partial string SelectedGroupPolicy { get; set; } = ChannelGroupPolicies.Mention;

    // Step 4 pairing
    [ObservableProperty] public partial string PairingCode { get; set; } = "";
    [ObservableProperty] public partial string PairingDeepLink { get; set; } = "";
    [ObservableProperty] public partial QrCodeMatrix? PairingQrMatrix { get; set; }
    [ObservableProperty] public partial bool IsPaired { get; set; }

    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsFormAuth => SelectedProvider?.Auth.Kind != "qr";
    public bool IsQrAuth => SelectedProvider?.Auth.Kind == "qr";
    public bool HasPairingDeepLink => !string.IsNullOrWhiteSpace(PairingDeepLink);
    public LucideIconKind SelectedIcon => BotChannelCardViewModel.ResolveIcon(SelectedProvider?.Icon, SelectedProvider?.ProviderId);

    partial void OnStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(IsStep4));
    }

    partial void OnSelectedProviderChanged(ChannelProviderDescriptor? value)
    {
        OnPropertyChanged(nameof(IsFormAuth));
        OnPropertyChanged(nameof(IsQrAuth));
        OnPropertyChanged(nameof(SelectedIcon));
    }

    [RelayCommand]
    public void SelectProvider(ChannelProviderDescriptor provider)
    {
        SelectedProvider = provider;
        DisplayName = provider.Title;
        IsVerified = false;
        VerifiedAccountId = null;
        StatusMessage = null;
        HasError = false;

        AuthFields.Clear();
        foreach (var field in provider.Auth.Fields)
        {
            AuthFields.Add(new ChannelAuthFieldInput(field));
        }

        DeliveryChoices.Clear();
        var options = ChannelDeliveryPlanner.GetOptions(provider.Capabilities, isGroup: false);
        foreach (var opt in options)
        {
            var choice = new ChannelDeliveryModeChoice(opt, SelectDeliveryMode) { IsSelected = opt.Recommended };
            DeliveryChoices.Add(choice);
            if (opt.Recommended) SelectedStreamMode = opt.Mode;
        }

        Step = 2;
        if (IsQrAuth)
        {
            _ = StartQrFlowAsync();
        }
    }

    private void SelectDeliveryMode(string mode)
    {
        SelectedStreamMode = mode;
        foreach (var c in DeliveryChoices)
        {
            c.IsSelected = string.Equals(c.Mode, mode, StringComparison.Ordinal);
        }
    }

    [RelayCommand]
    private void OpenMarketplace() => _openMarketplace?.Invoke();

    [RelayCommand]
    private void OpenHelpUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url)) _openUrl?.Invoke(url);
    }

    [RelayCommand]
    private void GoBack()
    {
        if (Step > 1 && Step < 4) Step--;
    }

    [RelayCommand]
    private async Task VerifyAsync()
    {
        if (SelectedProvider is null || IsVerifying) return;
        if (!ValidateConnectionStep()) return;
        IsVerifying = true;
        HasError = false;
        StatusMessage = AppLangResources.Get(AppLangResourceKind.BotChannelWizardVerifying);
        try
        {
            var creds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in AuthFields) creds[f.Key] = f.Value.Trim();
            var res = await _backend.VerifyCredentialsAsync(SelectedProvider.ProviderId, creds, _lifetimeCts.Token);
            if (res.Ok)
            {
                IsVerified = true;
                VerifiedAccountId = res.AccountId;
                if (!string.IsNullOrWhiteSpace(res.DisplayName))
                {
                    DisplayName = res.DisplayName!;
                }
                StatusMessage = string.IsNullOrWhiteSpace(VerifiedAccountId) ? "Verified" : $"Verified ({VerifiedAccountId})";
            }
            else
            {
                IsVerified = false;
                HasError = true;
                StatusMessage = res.Error ?? "Verification failed.";
            }
        }
        catch (Exception ex)
        {
            IsVerified = false;
            HasError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsVerifying = false;
        }
    }

    public bool ValidateConnectionStep()
    {
        if (SelectedProvider is null) return false;
        if (IsQrAuth)
        {
            var hasQrCreds = !string.IsNullOrWhiteSpace(_qrToken) || (_qrCredentials is { Count: > 0 });
            if (!hasQrCreds && !IsVerified)
            {
                HasError = true;
                StatusMessage = "Please complete QR code login before continuing.";
                return false;
            }
            HasError = false;
            return true;
        }

        var missing = AuthFields
            .Where(f => string.IsNullOrWhiteSpace(f.Value))
            .Select(f => f.Label)
            .ToList();
        if (missing.Count > 0)
        {
            HasError = true;
            StatusMessage = $"Required field(s) missing: {string.Join(", ", missing)}";
            return false;
        }
        HasError = false;
        return true;
    }

    [RelayCommand]
    private void NextToStep3()
    {
        if (!ValidateConnectionStep()) return;
        Step = 3;
    }

    [RelayCommand]
    private async Task FinishAsync()
    {
        if (!ValidateConnectionStep() || SelectedProvider is null || IsVerifying) return;
        IsVerifying = true;
        HasError = false;
        try
        {
            var secretsToSave = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in AuthFields)
            {
                if (!string.IsNullOrWhiteSpace(field.Value))
                {
                    secretsToSave[field.Key] = field.Value.Trim();
                }
            }
            if (_qrCredentials is { Count: > 0 })
            {
                foreach (var (k, v) in _qrCredentials)
                {
                    if (!string.IsNullOrWhiteSpace(v)) secretsToSave[k] = v;
                }
            }
            else if (!string.IsNullOrWhiteSpace(_qrToken))
            {
                secretsToSave["token"] = _qrToken!;
            }

            var created = await _backend.CreateChannelAsync(new CreateBotChannelMessage
            {
                BotId = _backend.BotId,
                ProviderId = SelectedProvider.ProviderId,
                DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? SelectedProvider.Title : DisplayName.Trim(),
                AccountId = VerifiedAccountId,
                Permission = ChannelPermissions.Normalize(SelectedPermission),
                GroupPolicy = ChannelGroupPolicies.Normalize(SelectedGroupPolicy),
                StreamMode = ChannelStreamModes.Normalize(SelectedStreamMode),
                Owner = _qrOwner,
                Credentials = secretsToSave,
            }, _lifetimeCts.Token);
            _createdBindingId = created.BindingId;

            if (_qrOwner is not null && !string.IsNullOrWhiteSpace(_qrOwner.Id))
            {
                PairingCode = "";
                PairingDeepLink = "";
                PairingQrMatrix = null;
                IsPaired = true;
                OnPropertyChanged(nameof(HasPairingDeepLink));
                Step = 4;
                return;
            }

            PairingCode = created.PairingCode;
            var cleanCode = PairingCode.Replace("-", "");
            if (SelectedProvider.ChannelId.Contains("telegram", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(VerifiedAccountId))
            {
                var botHandle = VerifiedAccountId!.TrimStart('@');
                PairingDeepLink = $"https://t.me/{botHandle}?start=pair-{cleanCode}";
                PairingQrMatrix = QrCodeEncoder.Encode(PairingDeepLink);
            }
            else if (!string.IsNullOrWhiteSpace(PairingCode))
            {
                PairingDeepLink = "";
                PairingQrMatrix = QrCodeEncoder.Encode($"/pair {PairingCode}");
            }
            OnPropertyChanged(nameof(HasPairingDeepLink));
            Step = 4;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            HasError = true;
            StatusMessage = ex.Message;
        }
        finally
        {
            IsVerifying = false;
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private async Task StartQrFlowAsync()
    {
        if (SelectedProvider is null) return;
        _qrCts?.Cancel();
        _qrCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var ct = _qrCts.Token;
        _qrToken = null;
        _qrCredentials = null;
        _qrOwner = null;
        QrStateText = AppLangResources.Get(AppLangResourceKind.BotChannelWizardQrWaiting);
        try
        {
            var start = await _backend.StartQrLoginAsync(SelectedProvider.ProviderId, ct);
            if (!string.IsNullOrWhiteSpace(start.QrUrl))
            {
                QrMatrix = QrCodeEncoder.Encode(start.QrUrl);
            }
            QrCountdownSeconds = start.ExpiresInSec > 0 ? start.ExpiresInSec : 180;

            while (!ct.IsCancellationRequested && QrCountdownSeconds > 0)
            {
                await Task.Delay(2000, ct);
                QrCountdownSeconds = Math.Max(0, QrCountdownSeconds - 2);
                var poll = await _backend.PollQrLoginAsync(SelectedProvider.ProviderId, start.SessionId, ct);
                var st = (poll.State ?? "waiting").ToLowerInvariant();
                if (st == "scanned")
                {
                    QrStateText = AppLangResources.Get(AppLangResourceKind.BotChannelWizardQrScanned);
                }
                else if (st is "connected" or "confirmed")
                {
                    QrStateText = AppLangResources.Get(AppLangResourceKind.BotChannelWizardQrConnected);
                    if (poll.Credentials.Count > 0)
                    {
                        _qrCredentials = new Dictionary<string, string>(poll.Credentials, StringComparer.Ordinal);
                        if (_qrCredentials.TryGetValue("token", out var tok))
                        {
                            _qrToken = tok;
                        }
                    }
                    VerifiedAccountId = poll.AccountId;
                    if (!string.IsNullOrWhiteSpace(poll.DisplayName))
                    {
                        DisplayName = poll.DisplayName;
                    }
                    _qrOwner = poll.Owner;
                    IsVerified = true;
                    HasError = false;
                    StatusMessage = QrStateText;
                    break;
                }
                else if (st is "expired" or "failed")
                {
                    HasError = true;
                    StatusMessage = poll.Message
                        ?? (st == "expired" ? "QR code expired. Select the platform again to refresh." : "QR login failed.");
                    QrStateText = StatusMessage;
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            HasError = true;
            StatusMessage = ex.Message;
        }
    }

    private void OnPairingSucceeded(string bindingId)
    {
        if (string.Equals(bindingId, _createdBindingId, StringComparison.Ordinal))
        {
            UiDispatcher.Current.Post(() => IsPaired = true);
        }
    }

    public void Dispose()
    {
        _backend.PairingCompleted -= OnPairingSucceeded;
        if (_ownsBackend) _backend.Dispose();
        try { _qrCts?.Cancel(); } catch { }
        _qrCts?.Dispose();
        try { _lifetimeCts.Cancel(); } catch { }
        _lifetimeCts.Dispose();
    }
}
