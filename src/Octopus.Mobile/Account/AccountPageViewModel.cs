using System.Collections.Specialized;
using System.ComponentModel;
using AwA.Arc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Account;

/// <summary>
/// Dedicated Liquid Glass Account &amp; Services page pushed from <see cref="Bots.BotHomePage"/>'s Left Drawer,
/// replacing the legacy 4-tab "Me" tab with zero bottom tab bar clutter.
/// </summary>
public sealed partial class AccountPageViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private CoWorkIntegrationStatus? _walletStatus;
    private bool _walletLoadedOnce;
    private int _walletRefreshing;
    private bool _disposed;

    public AccountPageViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        MobileUpdater? updater = null)
    {
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser ?? (_ => { });
        Updater = updater ?? MobileUpdater.Unsupported;
        IsSignedIn = account.IsSignedIn;
        QuickSearch = new QuickSearchViewModel(workspace, navigator);

        _walletStatus = workspace.CachedCoWorkStatus;
        if (_walletStatus is not null) _walletLoadedOnce = true;

        workspace.Hosts.CollectionChanged += OnHostsChanged;
        workspace.WalletChanged += OnWalletChanged;
        MobileDiagnostics.CollectionEnabledChanged += OnDiagnosticsConsentChanged;
        Updater.PropertyChanged += OnUpdaterChanged;
    }

    public MobileUpdater Updater { get; }
    public QuickSearchViewModel QuickSearch { get; }
    public bool IsSignedIn { get; }
    public bool IsSignedOut => !IsSignedIn;

    [ObservableProperty] public partial bool IsAccountOpen { get; set; }
    [ObservableProperty] public partial bool IsDeleteAccountConfirmOpen { get; set; }
    [ObservableProperty] public partial bool IsDeletingAccount { get; private set; }
    [ObservableProperty] public partial string? DeleteAccountErrorText { get; private set; }

    public bool HasDeleteAccountError => !string.IsNullOrEmpty(DeleteAccountErrorText);
    public bool CanConfirmDeleteAccount => !IsDeletingAccount;
    public string DeleteAccountConfirmActionText => MobileLangResources.Get(
        IsDeletingAccount ? MobileLangResourceKind.DeleteAccountDeleting : MobileLangResourceKind.DeleteAccountConfirmAction);

    partial void OnIsDeletingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirmDeleteAccount));
        OnPropertyChanged(nameof(DeleteAccountConfirmActionText));
        ConfirmDeleteAccountCommand.NotifyCanExecuteChanged();
    }

    partial void OnDeleteAccountErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasDeleteAccountError));

    public string AccountName => IsSignedIn
        ? _account.Name ?? MobileLangResources.Get(MobileLangResourceKind.Account)
        : MobileLangResources.Get(MobileLangResourceKind.NotSignedIn);

    public string AccountInitial
    {
        get
        {
            var name = _account.Name?.Trim();
            return string.IsNullOrEmpty(name) ? "O" : char.ToUpperInvariant(name[0]).ToString();
        }
    }

    public string? ActiveServerUrl => !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
    public string ServerHostDisplay => WelcomeViewModel.FormatHost(ActiveServerUrl) ?? "octoterm.si";
    public int OnlineHostCount => _workspace.Hosts.Count(h => h.IsOnline && h.IsPaired);
    public string AccountHostSummary => MobileLangResources.Format(MobileLangResourceKind.MeHostSummary, ServerHostDisplay, OnlineHostCount);
    public string AccountStatusBadge => MobileLangResources.Get(IsSignedIn ? MobileLangResourceKind.MeStatusOnline : MobileLangResourceKind.MeStatusLocal);

    public Uri? AccountWebUri
    {
        get
        {
            if (!IsSignedIn || string.IsNullOrWhiteSpace(ActiveServerUrl)) return null;
            var raw = ActiveServerUrl.Trim();
            if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
            return Uri.TryCreate(raw.TrimEnd('/') + "/account", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public bool HasAccountWeb => AccountWebUri is not null;

    public bool ShowWalletCard => IsSignedIn && (_walletStatus is null || _walletStatus.Enabled);
    public bool IsWalletActive => _walletStatus is { Bound: true, Status: "active" };
    public bool IsWalletReauth => _walletStatus is { Bound: true } s && !string.Equals(s.Status, "active", StringComparison.OrdinalIgnoreCase);

    public string WalletBalanceDisplay => _walletStatus is { Bound: true, Status: "active", Wallet: { } w }
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.AvailableBalance)
        : "—";

    public string WalletSubtitle
    {
        get
        {
            if (!_walletLoadedOnce && _walletStatus is null)
            {
                return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleLoading);
            }
            if (_walletStatus is { Bound: true, Status: "active" } s)
            {
                var team = !string.IsNullOrWhiteSpace(s.SelectedTeamName)
                    ? s.SelectedTeamName
                    : (s.CoWorkDisplayName ?? s.CoWorkEmail ?? "CoWork");
                return MobileLangResources.Format(MobileLangResourceKind.WalletMeSubtitleBound, team);
            }
            if (IsWalletReauth)
            {
                return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleReauth);
            }
            return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleUnbound);
        }
    }

    public string WalletActionText => MobileLangResources.Get(
        IsWalletActive && MobileHost.SupportsExternalTopUp
            ? MobileLangResourceKind.WalletTopUpAction
            : MobileLangResourceKind.WalletMeViewAction);

    public BadgeVariant DiagnosticsBadgeVariant => MobileDiagnostics.IsCollectionEnabled ? BadgeVariant.Success : BadgeVariant.Secondary;
    public string DiagnosticsBadgeText => MobileLangResources.Get(
        MobileDiagnostics.IsCollectionEnabled ? MobileLangResourceKind.DiagnosticsStatusOn : MobileLangResourceKind.DiagnosticsStatusOff);

    private RemoteHost? PreferredHost => _workspace.Hosts.FirstOrDefault(h => h.IsOnline && h.IsPaired);

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void OpenWallet() => _navigator.ShowWallet();

    [RelayCommand]
    private void OpenUsage() => _navigator.ShowUsage(PreferredHost);

    [RelayCommand]
    private void OpenTeams() => _navigator.ShowTeams();

    [RelayCommand]
    private void OpenTunnels() => _navigator.ShowTunnels(PreferredHost);

    [RelayCommand]
    private void OpenDesktopSettings() => _navigator.ShowDesktopSettings(PreferredHost);

    [RelayCommand]
    private void OpenQuickSearch() => QuickSearch.Open();

    [RelayCommand]
    private void OpenAccountWeb()
    {
        if (AccountWebUri is { } uri) _openBrowser(uri);
    }

    [RelayCommand]
    private void OpenCustomServer() => _navigator.ShowCustomServer();

    [RelayCommand]
    private void OpenSettings() => _navigator.ShowSettings();

    [RelayCommand]
    private void OpenDiagnostics() => _navigator.ShowDiagnostics();

    [RelayCommand]
    private void OpenAccount()
    {
        if (_account.IsSignedIn) IsAccountOpen = true;
    }

    [RelayCommand]
    private void SignIn() => _navigator.ShowSignIn();

    [RelayCommand]
    private void SignOut()
    {
        IsAccountOpen = false;
        _account.SignOut();
    }

    [RelayCommand]
    private void RequestDeleteAccount()
    {
        IsAccountOpen = false;
        DeleteAccountErrorText = null;
        IsDeleteAccountConfirmOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmDeleteAccount))]
    private async Task ConfirmDeleteAccountAsync()
    {
        if (IsDeletingAccount) return;
        IsDeletingAccount = true;
        DeleteAccountErrorText = null;
        try
        {
            await _account.DeleteAccountAsync();
            IsDeleteAccountConfirmOpen = false;
        }
        catch (IOException e)
        {
            DeleteAccountErrorText = MobileLangResources.Format(MobileLangResourceKind.DeleteAccountFailed, e.Message);
        }
        finally
        {
            IsDeletingAccount = false;
        }
    }

    public async Task RefreshWalletQuietlyAsync()
    {
        if (_disposed || !IsSignedIn) return;
        if (Interlocked.Exchange(ref _walletRefreshing, 1) != 0) return;
        try
        {
            var status = await _workspace.GetCoWorkStatusAsync().ConfigureAwait(false);
            if (_disposed) return;
            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                _walletStatus = status;
                _walletLoadedOnce = true;
                NotifyWalletProperties();
            });
        }
        catch (Exception)
        {
            if (!_disposed)
            {
                UiDispatcher.Post(() =>
                {
                    if (_disposed) return;
                    _walletLoadedOnce = true;
                    NotifyWalletProperties();
                });
            }
        }
        finally
        {
            Volatile.Write(ref _walletRefreshing, 0);
        }
    }

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(OnlineHostCount));
        OnPropertyChanged(nameof(AccountHostSummary));
    }

    private void OnWalletChanged()
    {
        if (_disposed) return;
        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            _walletStatus = _workspace.CachedCoWorkStatus;
            _walletLoadedOnce = true;
            NotifyWalletProperties();
        });
    }

    private void NotifyWalletProperties()
    {
        OnPropertyChanged(nameof(ShowWalletCard));
        OnPropertyChanged(nameof(IsWalletActive));
        OnPropertyChanged(nameof(IsWalletReauth));
        OnPropertyChanged(nameof(WalletBalanceDisplay));
        OnPropertyChanged(nameof(WalletSubtitle));
        OnPropertyChanged(nameof(WalletActionText));
    }

    private void OnDiagnosticsConsentChanged(bool _) =>
        UiDispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(DiagnosticsBadgeVariant));
            OnPropertyChanged(nameof(DiagnosticsBadgeText));
        });

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e)
    {
    }

    public void Dispose()
    {
        _disposed = true;
        _workspace.Hosts.CollectionChanged -= OnHostsChanged;
        _workspace.WalletChanged -= OnWalletChanged;
        MobileDiagnostics.CollectionEnabledChanged -= OnDiagnosticsConsentChanged;
        Updater.PropertyChanged -= OnUpdaterChanged;
    }
}
