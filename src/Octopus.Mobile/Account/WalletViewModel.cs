using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using TKCode.Arc;

namespace Octopus.Mobile.Account;

/// <summary>One selectable CoWork billing Team chip on the Mobile Wallet page.</summary>
public sealed partial class MobileWalletTeamOptionViewModel(
    string id,
    string name,
    string role,
    bool isSelected,
    Action<string> select) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Role { get; } = role;
    public string Label => string.IsNullOrWhiteSpace(Role) ? Name : $"{Name} · {Role}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public TKCode.Arc.Mobile.ButtonVariant ButtonVariant => IsSelected ? TKCode.Arc.Mobile.ButtonVariant.Filled : TKCode.Arc.Mobile.ButtonVariant.Tinted;

    [RelayCommand]
    private void Select() => select(Id);
}

/// <summary>One selectable payment currency pill (e.g. USD, HKD, CNY) on the Mobile Wallet page.</summary>
public sealed partial class MobileWalletCurrencyOptionViewModel(
    string code,
    decimal rate,
    bool isSelected,
    Action<string> select) : ObservableObject
{
    public string Code { get; } = code;
    public decimal Rate { get; } = rate;
    public string Label => Code;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public TKCode.Arc.Mobile.ButtonVariant ButtonVariant => IsSelected ? TKCode.Arc.Mobile.ButtonVariant.Filled : TKCode.Arc.Mobile.ButtonVariant.Tinted;

    [RelayCommand]
    private void Select() => select(Code);
}

/// <summary>One preset recharge amount tier button on the Mobile Wallet page.</summary>
public sealed partial class MobileWalletAmountOptionViewModel(
    decimal amount,
    string baseCurrency,
    string? payCurrency,
    decimal payRate,
    bool isSelected,
    Action<decimal> select) : ObservableObject
{
    public decimal Amount { get; } = amount;

    public string PrimaryText { get; } = FormatMoney(baseCurrency, amount);

    public string? SecondaryText { get; } = !string.IsNullOrEmpty(payCurrency)
        && !string.Equals(payCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase)
        && payRate > 0m
            ? $"≈ {FormatMoney(payCurrency, Math.Round(amount * payRate, 2, MidpointRounding.AwayFromZero))}"
            : null;

    public bool HasSecondaryText => !string.IsNullOrEmpty(SecondaryText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public TKCode.Arc.Mobile.ButtonVariant ButtonVariant => IsSelected ? TKCode.Arc.Mobile.ButtonVariant.Filled : TKCode.Arc.Mobile.ButtonVariant.Tinted;

    [RelayCommand]
    private void Select() => select(Amount);

    internal static string FormatMoney(string? currency, decimal amount)
    {
        var code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var formatted = amount == Math.Truncate(amount)
            ? amount.ToString("0", CultureInfo.InvariantCulture)
            : amount.ToString("0.00", CultureInfo.InvariantCulture);
        return code switch
        {
            "USD" => $"${formatted}",
            "CNY" => $"¥{formatted}",
            "HKD" => $"HK${formatted}",
            "EUR" => $"€{formatted}",
            "GBP" => $"£{formatted}",
            "JPY" => $"¥{amount:0}",
            _ => $"{formatted} {code}",
        };
    }

    internal static string FormatBalance(string? currency, decimal amount)
    {
        var code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var formatted = amount.ToString("0.00", CultureInfo.InvariantCulture);
        return code switch
        {
            "USD" => $"${formatted}",
            "CNY" => $"¥{formatted}",
            "HKD" => $"HK${formatted}",
            "EUR" => $"€{formatted}",
            "GBP" => $"£{formatted}",
            _ => $"{formatted} {code}",
        };
    }
}

/// <summary>
/// Mobile Wallet page view model reached from the "Me" tab: displays live CoWork balance breakdown,
/// billing Team switcher, Stripe Checkout recharge tiers, and foreground-aware order polling.
/// </summary>
public sealed partial class WalletViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly TimeSpan _pollInterval;
    private CancellationTokenSource? _pollCts;
    private CoWorkIntegrationStatus? _status;
    private CoWorkRechargeOptionsInfo? _rechargeOptions;
    private CoWorkRechargeCheckoutInfo? _activeCheckout;
    private CoWorkRechargeOrderInfo? _activeOrder;
    private bool _disposed;

    public WalletViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser = null)
        : this(workspace, account, navigator, openBrowser, TimeSpan.FromSeconds(3), autoLoad: true)
    {
    }

    internal WalletViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser,
        TimeSpan pollInterval,
        bool autoLoad)
    {
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser ?? (_ => { });
        _pollInterval = pollInterval;
        _status = workspace.CachedCoWorkStatus;
        MobileHost.Foregrounded += OnAppForegrounded;
        if (autoLoad)
        {
            _ = RefreshAsync();
        }
    }

    public event Action<string>? ToastRequested;

    public ObservableCollection<MobileWalletTeamOptionViewModel> TeamOptions { get; } = [];
    public ObservableCollection<MobileWalletCurrencyOptionViewModel> CurrencyOptions { get; } = [];
    public ObservableCollection<MobileWalletAmountOptionViewModel> AmountOptions { get; } = [];

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsCheckingOut { get; set; }
    [ObservableProperty] public partial bool IsPollingOrder { get; set; }
    [ObservableProperty] public partial decimal SelectedAmount { get; set; }
    [ObservableProperty] public partial string SelectedPayCurrency { get; set; } = "USD";
    [ObservableProperty] public partial string? ErrorText { get; set; }
    [ObservableProperty] public partial string? NoticeText { get; set; }
    [ObservableProperty] public partial AlertTone NoticeTone { get; set; } = AlertTone.Info;

    public bool IsSignedIn => _account.IsSignedIn;
    public bool IsBound => _status is { Bound: true };
    public bool IsActive => _status is { Bound: true, Status: "active" };
    public bool IsReauthRequired => _status is { Bound: true } s && !string.Equals(s.Status, "active", StringComparison.OrdinalIgnoreCase);
    /// <summary>False on iOS to keep Wallet strictly read-only (no external Stripe top-up links or recharge tiers).</summary>
    public bool SupportsExternalTopUp => MobileHost.SupportsExternalTopUp;
    public bool ShowNotBound => IsSignedIn && !IsBusy && !HasError && !IsBound;
    public bool ShowReauthRequired => IsSignedIn && IsReauthRequired;
    public bool ShowWalletContent => IsSignedIn && IsActive;
    public bool ShowLoadingPlaceholder => IsBusy && !ShowWalletContent && !ShowReauthRequired;
    public bool ShowRechargeCard => ShowWalletContent && SupportsExternalTopUp;
    public bool ShowOrderCard => ShowWalletContent && SupportsExternalTopUp && HasActiveOrder;
    public bool ShowExternalPortalButton => ShowWalletContent && SupportsExternalTopUp;
    public string NotBoundHintText => MobileLangResources.Get(
        SupportsExternalTopUp ? MobileLangResourceKind.WalletNotBoundHint : MobileLangResourceKind.WalletNotBoundHintReadOnly);
    public string ReauthHintText => MobileLangResources.Get(
        SupportsExternalTopUp ? MobileLangResourceKind.WalletReauthHint : MobileLangResourceKind.WalletReauthHintReadOnly);
    public bool HasMultipleTeams => TeamOptions.Count > 1;
    public bool HasMultipleCurrencies => CurrencyOptions.Count > 1;
    public bool HasAmountOptions => AmountOptions.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasNotice => !string.IsNullOrWhiteSpace(NoticeText);
    public bool HasActiveOrder => _activeCheckout is not null || _activeOrder is not null;
    public bool CanReopenCheckout => !string.IsNullOrWhiteSpace(_activeCheckout?.CheckoutUrl) && !(_activeOrder?.IsSettled ?? false);

    public string AvailableBalanceText => _status?.Wallet is { } w
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.AvailableBalance)
        : "$0.00";

    public string CashBalanceText => _status?.Wallet is { } w
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.CashBalance)
        : "$0.00";

    public string GiftBalanceText => _status?.Wallet is { } w
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.GiftBalance)
        : "$0.00";

    public string FrozenAmountText => _status?.Wallet is { } w
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.FrozenAmount)
        : "$0.00";

    public string TotalConsumedText => _status?.Wallet is { } w
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.TotalConsumed)
        : "$0.00";

    public string AccountIdentityText
    {
        get
        {
            var s = _status;
            if (s is null) return "";
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(s.CoWorkDisplayName)) parts.Add(s.CoWorkDisplayName);
            if (!string.IsNullOrWhiteSpace(s.CoWorkEmail)
                && !string.Equals(s.CoWorkEmail, s.CoWorkDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(s.CoWorkEmail);
            }
            if (!string.IsNullOrWhiteSpace(s.SelectedTeamName))
            {
                parts.Add(string.IsNullOrWhiteSpace(s.TeamRole)
                    ? s.SelectedTeamName
                    : $"{s.SelectedTeamName} ({s.TeamRole})");
            }
            return string.Join(" · ", parts);
        }
    }

    public string StatusBadgeText => MobileLangResources.Get(
        IsActive
            ? MobileLangResourceKind.WalletStatusConnected
            : IsReauthRequired
                ? MobileLangResourceKind.WalletStatusReauth
                : MobileLangResourceKind.WalletStatusUnbound);

    public BadgeTone StatusBadgeTone => IsActive ? BadgeTone.Success : IsReauthRequired ? BadgeTone.Warning : BadgeTone.Neutral;

    public string? BlockedNoticeText
    {
        get
        {
            if (_rechargeOptions is not { } opt) return null;
            if (!opt.RechargeEnabled) return MobileLangResources.Get(MobileLangResourceKind.WalletBlockedDisabled);
            if (!opt.CanRecharge)
            {
                return opt.BlockedReason switch
                {
                    "role" => MobileLangResources.Get(MobileLangResourceKind.WalletBlockedRole),
                    "wallet" => MobileLangResources.Get(MobileLangResourceKind.WalletBlockedWallet),
                    _ => MobileLangResources.Get(MobileLangResourceKind.WalletBlockedGeneric),
                };
            }
            return null;
        }
    }

    public bool HasBlockedNotice => !string.IsNullOrEmpty(BlockedNoticeText);

    public bool CanSubmitRecharge =>
        SupportsExternalTopUp
        && ShowWalletContent
        && !IsBusy
        && !IsCheckingOut
        && _rechargeOptions is { RechargeEnabled: true, CanRecharge: true }
        && SelectedAmount > 0m;

    public string RechargeButtonText
    {
        get
        {
            if (IsCheckingOut) return MobileLangResources.Get(MobileLangResourceKind.WalletTopUpCreating);
            if (SelectedAmount <= 0m) return MobileLangResources.Get(MobileLangResourceKind.WalletSelectAmount);
            var baseCurrency = _rechargeOptions?.Currency ?? _status?.Wallet?.Currency ?? "USD";
            var baseText = MobileWalletAmountOptionViewModel.FormatMoney(baseCurrency, SelectedAmount);
            var rate = GetSelectedCurrencyRate();
            if (!string.Equals(SelectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase) && rate > 0m)
            {
                var converted = MobileWalletAmountOptionViewModel.FormatMoney(
                    SelectedPayCurrency,
                    Math.Round(SelectedAmount * rate, 2, MidpointRounding.AwayFromZero));
                return MobileLangResources.Format(MobileLangResourceKind.WalletTopUpButtonConvertedFormat, baseText, converted);
            }
            return MobileLangResources.Format(MobileLangResourceKind.WalletTopUpButtonFormat, baseText);
        }
    }

    public string ActiveOrderNo => _activeOrder?.OrderNo ?? _activeCheckout?.OrderNo ?? "";

    public string ActiveOrderAmountText
    {
        get
        {
            var amount = _activeOrder?.Amount ?? _activeCheckout?.Amount ?? 0m;
            var currency = _activeOrder?.Currency ?? _activeCheckout?.Currency ?? "USD";
            var baseText = MobileWalletAmountOptionViewModel.FormatMoney(currency, amount);
            var payCurrency = _activeOrder?.PayCurrency ?? _activeCheckout?.PayCurrency;
            var payAmount = _activeOrder?.PayAmount ?? _activeCheckout?.PayAmount;
            if (!string.IsNullOrEmpty(payCurrency)
                && !string.Equals(payCurrency, currency, StringComparison.OrdinalIgnoreCase)
                && payAmount is > 0m)
            {
                return $"{baseText} ({MobileWalletAmountOptionViewModel.FormatMoney(payCurrency, payAmount.Value)})";
            }
            return baseText;
        }
    }

    public string ActiveOrderStatusText
    {
        get
        {
            var status = _activeOrder?.Status ?? "Pending";
            return status.ToUpperInvariant() switch
            {
                "PAID" or "COMPLETED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderPaid),
                "FAILED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderFailed),
                "EXPIRED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderExpired),
                "CANCELLED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderCancelled),
                _ => MobileLangResources.Get(IsPollingOrder ? MobileLangResourceKind.WalletOrderPolling : MobileLangResourceKind.WalletOrderPending),
            };
        }
    }

    public BadgeTone ActiveOrderStatusTone
    {
        get
        {
            var status = _activeOrder?.Status ?? "Pending";
            return status.ToUpperInvariant() switch
            {
                "PAID" or "COMPLETED" => BadgeTone.Success,
                "FAILED" or "EXPIRED" or "CANCELLED" => BadgeTone.Danger,
                _ => BadgeTone.Warning,
            };
        }
    }

    partial void OnIsBusyChanged(bool value) => NotifyComputed();
    partial void OnIsCheckingOutChanged(bool value) => NotifyComputed();
    partial void OnIsPollingOrderChanged(bool value) => NotifyComputed();
    partial void OnSelectedAmountChanged(decimal value) => NotifyComputed();
    partial void OnSelectedPayCurrencyChanged(string value) => NotifyComputed();
    partial void OnErrorTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowNotBound));
    }
    partial void OnNoticeTextChanged(string? value) => OnPropertyChanged(nameof(HasNotice));

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var status = await _workspace.GetCoWorkStatusAsync().ConfigureAwait(false);
            CoWorkTeamsInfo? teams = null;
            CoWorkRechargeOptionsResult? options = null;
            if (status is { Bound: true, Status: "active" })
            {
                var teamsTask = _workspace.GetCoWorkTeamsAsync();
                if (SupportsExternalTopUp)
                {
                    var optionsTask = _workspace.GetCoWorkRechargeOptionsAsync();
                    await Task.WhenAll(teamsTask, optionsTask).ConfigureAwait(false);
                    teams = await teamsTask.ConfigureAwait(false);
                    options = await optionsTask.ConfigureAwait(false);
                }
                else
                {
                    teams = await teamsTask.ConfigureAwait(false);
                }
            }

            await RunOnUiAsync(() =>
            {
                _status = status;
                RebuildTeamOptions(teams);
                if (options is not null)
                {
                    ApplyRechargeOptions(options);
                }
                else
                {
                    _rechargeOptions = null;
                    CurrencyOptions.Clear();
                    AmountOptions.Clear();
                    SelectedAmount = 0m;
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                IsBusy = false;
                NotifyComputed();
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenBindPage()
    {
        if (ResolveBindUri() is { } uri)
        {
            _openBrowser(uri);
        }
    }

    [RelayCommand]
    private void OpenCoWorkSite()
    {
        if (!string.IsNullOrWhiteSpace(_status?.GatewayBaseUrl)
            && Uri.TryCreate(_status.GatewayBaseUrl, UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
            return;
        }
        OpenBindPage();
    }

    [RelayCommand]
    public async Task StartRechargeAsync()
    {
        if (!CanSubmitRecharge) return;
        IsCheckingOut = true;
        ErrorText = null;
        NoticeText = null;
        try
        {
            var baseCurrency = _rechargeOptions?.Currency ?? "USD";
            var requestCurrency = string.Equals(SelectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase)
                ? null
                : SelectedPayCurrency;
            var result = await _workspace.CreateCoWorkRechargeCheckoutAsync(SelectedAmount, requestCurrency).ConfigureAwait(false);
            if (!result.Succeeded || result.Checkout is null)
            {
                await RunOnUiAsync(() => ErrorText = FormatRechargeError(result.Error, result.Detail)).ConfigureAwait(false);
                return;
            }

            var checkout = result.Checkout;
            await RunOnUiAsync(() =>
            {
                _activeCheckout = checkout;
                _activeOrder = new CoWorkRechargeOrderInfo(
                    checkout.OrderNo,
                    "Pending",
                    checkout.Amount,
                    checkout.Amount,
                    0m,
                    checkout.Currency,
                    checkout.PayCurrency,
                    checkout.PayAmount,
                    null,
                    null,
                    checkout.ExpiresAt);
                NoticeTone = AlertTone.Info;
                NoticeText = MobileLangResources.Get(MobileLangResourceKind.WalletCheckoutOpened);
                NotifyComputed();
            }).ConfigureAwait(false);

            if (Uri.TryCreate(checkout.CheckoutUrl, UriKind.Absolute, out var checkoutUri))
            {
                _openBrowser(checkoutUri);
            }

            StartOrderPolling(checkout.OrderNo);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsCheckingOut = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ReopenCheckout()
    {
        if (!string.IsNullOrWhiteSpace(_activeCheckout?.CheckoutUrl)
            && Uri.TryCreate(_activeCheckout.CheckoutUrl, UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
        }
    }

    [RelayCommand]
    public async Task CheckOrderStatusAsync()
    {
        var orderNo = ActiveOrderNo;
        if (string.IsNullOrWhiteSpace(orderNo)) return;
        ErrorText = null;
        try
        {
            var res = await _workspace.GetCoWorkRechargeOrderAsync(orderNo).ConfigureAwait(false);
            if (!res.Succeeded || res.Order is null)
            {
                await RunOnUiAsync(() => ErrorText = FormatRechargeError(res.Error, res.Detail)).ConfigureAwait(false);
                return;
            }

            await ApplyOrderResultAsync(res.Order).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
    }

    private void SelectTeam(string teamId)
    {
        if (IsBusy || string.Equals(teamId, _status?.SelectedTeamId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _ = SwitchTeamAsync(teamId);
    }

    private async Task SwitchTeamAsync(string teamId)
    {
        IsBusy = true;
        ErrorText = null;
        try
        {
            var res = await _workspace.SelectCoWorkTeamAsync(teamId).ConfigureAwait(false);
            if (!res.Succeeded)
            {
                await RunOnUiAsync(() => ErrorText = FormatRechargeError(res.Error, null)).ConfigureAwait(false);
                return;
            }

            var status = await _workspace.GetCoWorkStatusAsync().ConfigureAwait(false);
            var teams = await _workspace.GetCoWorkTeamsAsync().ConfigureAwait(false);
            var options = SupportsExternalTopUp ? await _workspace.GetCoWorkRechargeOptionsAsync().ConfigureAwait(false) : null;
            await RunOnUiAsync(() =>
            {
                _status = status;
                RebuildTeamOptions(teams);
                if (options is not null) ApplyRechargeOptions(options);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                IsBusy = false;
                NotifyComputed();
            }).ConfigureAwait(false);
        }
    }

    private void StartOrderPolling(string orderNo)
    {
        CancelOrderPolling();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _ = PollOrderLoopAsync(orderNo, cts);
    }

    private async Task PollOrderLoopAsync(string orderNo, CancellationTokenSource cts)
    {
        await RunOnUiAsync(() => IsPollingOrder = true).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 60 && !cts.IsCancellationRequested && !_disposed; attempt++)
            {
                await Task.Delay(_pollInterval, cts.Token).ConfigureAwait(false);
                if (MobileHost.IsBackgrounded)
                {
                    continue;
                }

                var res = await _workspace.GetCoWorkRechargeOrderAsync(orderNo, cts.Token).ConfigureAwait(false);
                if (res.Succeeded && res.Order is { } order)
                {
                    await ApplyOrderResultAsync(order).ConfigureAwait(false);
                    if (order.IsTerminal)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_pollCts, cts))
            {
                _pollCts = null;
            }
            cts.Dispose();
            if (!_disposed)
            {
                await RunOnUiAsync(() => IsPollingOrder = false).ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyOrderResultAsync(CoWorkRechargeOrderInfo order)
    {
        var wasSettled = _activeOrder?.IsSettled ?? false;
        await RunOnUiAsync(() =>
        {
            _activeOrder = order;
            if (order.IsSettled)
            {
                var credited = MobileWalletAmountOptionViewModel.FormatMoney(order.Currency, order.ActualAmount > 0m ? order.ActualAmount : order.Amount);
                var message = MobileLangResources.Format(MobileLangResourceKind.WalletPaymentReceivedFormat, credited);
                NoticeTone = AlertTone.Success;
                NoticeText = message;
                ToastRequested?.Invoke(message);
            }
            else if (order.IsTerminal)
            {
                NoticeTone = AlertTone.Warning;
                NoticeText = $"{order.OrderNo} · {ActiveOrderStatusText}";
            }
            NotifyComputed();
        }).ConfigureAwait(false);

        if (order.IsSettled && !wasSettled)
        {
            CancelOrderPolling();
            var freshStatus = await _workspace.GetCoWorkStatusAsync().ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                _status = freshStatus ?? _status;
                NotifyComputed();
            }).ConfigureAwait(false);
        }
    }

    private void OnAppForegrounded()
    {
        if (_disposed) return;
        // When returning from Stripe Checkout in Safari/Chrome, check pending order & refresh balance immediately.
        if (!string.IsNullOrWhiteSpace(ActiveOrderNo) && !(_activeOrder?.IsTerminal ?? false))
        {
            _ = CheckOrderStatusAsync();
        }
        else if (IsSignedIn)
        {
            _ = RefreshAsync();
        }
    }

    private void RebuildTeamOptions(CoWorkTeamsInfo? teams)
    {
        TeamOptions.Clear();
        if (teams is null) return;
        var selectedId = _status?.SelectedTeamId ?? teams.SelectedTeamId;
        foreach (var team in teams.Teams)
        {
            var isSelected = team.IsSelected || string.Equals(team.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            TeamOptions.Add(new MobileWalletTeamOptionViewModel(team.Id, team.Name, team.Role, isSelected, SelectTeam));
        }
    }

    private void ApplyRechargeOptions(CoWorkRechargeOptionsResult result)
    {
        if (!result.Succeeded || result.Options is null)
        {
            _rechargeOptions = null;
            CurrencyOptions.Clear();
            AmountOptions.Clear();
            SelectedAmount = 0m;
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                ErrorText = FormatRechargeError(result.Error, result.Detail);
            }
            NotifyComputed();
            return;
        }

        _rechargeOptions = result.Options;
        var baseCurrency = string.IsNullOrWhiteSpace(result.Options.Currency) ? "USD" : result.Options.Currency;
        CurrencyOptions.Clear();
        var currencies = new List<(string Code, decimal Rate)> { (baseCurrency, 1m) };
        foreach (var pay in result.Options.PayCurrencies)
        {
            if (!currencies.Any(c => string.Equals(c.Code, pay.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                currencies.Add((pay.Currency, pay.Rate));
            }
        }

        if (!currencies.Any(c => string.Equals(c.Code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedPayCurrency = baseCurrency;
        }

        foreach (var (code, rate) in currencies)
        {
            CurrencyOptions.Add(new MobileWalletCurrencyOptionViewModel(
                code,
                rate,
                string.Equals(code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase),
                SelectCurrency));
        }

        var amounts = result.Options.Amounts;
        if (amounts.Count > 0 && !amounts.Contains(SelectedAmount))
        {
            SelectedAmount = amounts.Contains(20m) ? 20m : amounts[0];
        }
        else if (amounts.Count == 0)
        {
            SelectedAmount = 0m;
        }

        RebuildAmountOptions();
        NotifyComputed();
    }

    private void SelectCurrency(string code)
    {
        SelectedPayCurrency = code;
        foreach (var item in CurrencyOptions)
        {
            item.IsSelected = string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase);
        }
        RebuildAmountOptions();
        NotifyComputed();
    }

    private void SelectAmount(decimal amount)
    {
        SelectedAmount = amount;
        foreach (var item in AmountOptions)
        {
            item.IsSelected = item.Amount == amount;
        }
        NotifyComputed();
    }

    private void RebuildAmountOptions()
    {
        AmountOptions.Clear();
        if (_rechargeOptions is null) return;
        var baseCurrency = string.IsNullOrWhiteSpace(_rechargeOptions.Currency) ? "USD" : _rechargeOptions.Currency;
        var rate = GetSelectedCurrencyRate();
        foreach (var amount in _rechargeOptions.Amounts)
        {
            AmountOptions.Add(new MobileWalletAmountOptionViewModel(
                amount,
                baseCurrency,
                SelectedPayCurrency,
                rate,
                amount == SelectedAmount,
                SelectAmount));
        }
    }

    private decimal GetSelectedCurrencyRate()
    {
        var match = CurrencyOptions.FirstOrDefault(c => string.Equals(c.Code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase));
        return match?.Rate ?? 1m;
    }

    private Uri? ResolveBindUri()
    {
        if (!string.IsNullOrWhiteSpace(_status?.BindUrl) && Uri.TryCreate(_status.BindUrl, UriKind.Absolute, out var direct))
        {
            return direct;
        }
        var server = !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
        if (string.IsNullOrWhiteSpace(server)) return null;
        var raw = server.Trim();
        if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
        return Uri.TryCreate(raw.TrimEnd('/') + "/account?view=settings", UriKind.Absolute, out var uri) ? uri : null;
    }

    private static string FormatRechargeError(string? error, string? detail)
    {
        if (!string.IsNullOrWhiteSpace(detail)) return detail;
        return error switch
        {
            "cowork_not_bound" => MobileLangResources.Get(MobileLangResourceKind.WalletNotBoundHint),
            "cowork_reauth_required" => MobileLangResources.Get(MobileLangResourceKind.WalletReauthHint),
            "recharge_forbidden" => MobileLangResources.Get(MobileLangResourceKind.WalletBlockedRole),
            "recharge_unavailable" => MobileLangResources.Get(MobileLangResourceKind.WalletBlockedDisabled),
            "network_error" or "cowork_unavailable" => MobileLangResources.Get(MobileLangResourceKind.WalletErrorNetwork),
            _ => MobileLangResources.Format(MobileLangResourceKind.WalletErrorGeneric, error ?? "unknown"),
        };
    }

    private void NotifyComputed()
    {
        OnPropertyChanged(nameof(IsBound));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsReauthRequired));
        OnPropertyChanged(nameof(ShowNotBound));
        OnPropertyChanged(nameof(ShowReauthRequired));
        OnPropertyChanged(nameof(ShowWalletContent));
        OnPropertyChanged(nameof(ShowLoadingPlaceholder));
        OnPropertyChanged(nameof(SupportsExternalTopUp));
        OnPropertyChanged(nameof(ShowRechargeCard));
        OnPropertyChanged(nameof(ShowOrderCard));
        OnPropertyChanged(nameof(ShowExternalPortalButton));
        OnPropertyChanged(nameof(NotBoundHintText));
        OnPropertyChanged(nameof(ReauthHintText));
        OnPropertyChanged(nameof(HasMultipleTeams));
        OnPropertyChanged(nameof(HasMultipleCurrencies));
        OnPropertyChanged(nameof(HasAmountOptions));
        OnPropertyChanged(nameof(HasActiveOrder));
        OnPropertyChanged(nameof(CanReopenCheckout));
        OnPropertyChanged(nameof(AvailableBalanceText));
        OnPropertyChanged(nameof(CashBalanceText));
        OnPropertyChanged(nameof(GiftBalanceText));
        OnPropertyChanged(nameof(FrozenAmountText));
        OnPropertyChanged(nameof(TotalConsumedText));
        OnPropertyChanged(nameof(AccountIdentityText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeTone));
        OnPropertyChanged(nameof(BlockedNoticeText));
        OnPropertyChanged(nameof(HasBlockedNotice));
        OnPropertyChanged(nameof(CanSubmitRecharge));
        OnPropertyChanged(nameof(RechargeButtonText));
        OnPropertyChanged(nameof(ActiveOrderNo));
        OnPropertyChanged(nameof(ActiveOrderAmountText));
        OnPropertyChanged(nameof(ActiveOrderStatusText));
        OnPropertyChanged(nameof(ActiveOrderStatusTone));
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private void CancelOrderPolling()
    {
        try
        {
            _pollCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;
        MobileHost.Foregrounded -= OnAppForegrounded;
        CancelOrderPolling();
    }
}
