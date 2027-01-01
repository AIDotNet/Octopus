using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common.Ui;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace Octopus.Mobile.Account;

/// <summary>
/// Signing in at one service, from asking it for a code to the answer from the browser: the part the welcome page (the
/// official service) and the custom-service page (an address the person typed) share. The shell replaces the page with
/// the host list as soon as the account is signed in.
/// </summary>
public sealed partial class SignInFlow : ObservableObject, IDisposable
{
    private readonly IAccountSession _account;
    private readonly Action<Uri> _openBrowser;
    private SignInChallenge? _challenge;
    private CancellationTokenSource? _starting;
    private CancellationTokenSource? _copiedCts;
    private bool _disposed;

    public SignInFlow(IAccountSession account, Action<Uri> openBrowser)
    {
        _account = account;
        _openBrowser = openBrowser;
        // Signed out by the service, not by the person: said once, where they sign in again.
        ErrorText = account.SignInEnded ? MobileLangResources.Get(MobileLangResourceKind.SignInEnded) : null;
    }

    /// <summary>The code to confirm in the browser; null until the service gave one.</summary>
    [ObservableProperty] public partial string? UserCode { get; private set; }
    /// <summary>The host name of the service this challenge belongs to (e.g. "octoterm.si").</summary>
    [ObservableProperty] public partial string? ServerHost { get; private set; }
    /// <summary>True briefly right after the user copied the code.</summary>
    [ObservableProperty] public partial bool CodeCopied { get; private set; }
    /// <summary>The service is being asked for a code.</summary>
    [ObservableProperty] public partial bool IsStarting { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    public bool HasCode => UserCode is not null;
    public bool HasServerHost => !string.IsNullOrEmpty(ServerHost);
    /// <summary>Nothing is under way: a sign-in can be started.</summary>
    public bool IsIdle => !IsStarting && !HasCode;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    partial void OnUserCodeChanged(string? value)
    {
        if (value is null) CodeCopied = false;
        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(IsIdle));
    }

    partial void OnServerHostChanged(string? value) => OnPropertyChanged(nameof(HasServerHost));
    partial void OnIsStartingChanged(bool value) => OnPropertyChanged(nameof(IsIdle));
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));

    /// <summary>Briefly flips the copy button label to "Copied".</summary>
    public void MarkCodeCopied()
    {
        _copiedCts?.Cancel();
        _copiedCts?.Dispose();
        var cts = _copiedCts = new CancellationTokenSource();
        CodeCopied = true;
        _ = ResetCopiedAsync(cts);
    }

    private async Task ResetCopiedAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(2000, cts.Token);
            if (!_disposed && ReferenceEquals(_copiedCts, cts))
            {
                UiDispatcher.Post(() =>
                {
                    if (!_disposed && ReferenceEquals(_copiedCts, cts)) CodeCopied = false;
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Asks the service at <paramref name="server"/> for a code, shows it and opens the service's page in the browser.</summary>
    public async Task StartAsync(string server)
    {
        if (!IsIdle || _disposed) return;
        ErrorText = null;
        CodeCopied = false;
        IsStarting = true;
        var starting = _starting = new CancellationTokenSource();
        try
        {
            var challenge = await _account.BeginSignInAsync(server.Trim(), starting.Token);
            if (_disposed || starting.IsCancellationRequested)
            {
                challenge.Cancel();
                return;
            }
            _challenge = challenge;
            ServerHost = challenge.VerificationUri.Host;
            UserCode = challenge.UserCode;
            _openBrowser(challenge.VerificationUri);
            _ = WaitAsync(challenge);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException e)
        {
            ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
        }
        finally
        {
            IsStarting = false;
        }
    }

    /// <summary>Signs in directly at a self-hosted relay using its Access Key (no browser code).</summary>
    public async Task StartWithKeyAsync(string server, string accessKey)
    {
        if (!IsIdle || _disposed) return;
        ErrorText = null;
        CodeCopied = false;
        IsStarting = true;
        var starting = _starting = new CancellationTokenSource();
        try
        {
            await _account.SignInWithKeyAsync(server.Trim(), accessKey.Trim(), starting.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException e)
        {
            ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
        }
        finally
        {
            IsStarting = false;
        }
    }

    /// <summary>Opens the service's page again (the browser was closed, or never came up).</summary>
    [RelayCommand]
    private void Browse()
    {
        if (_challenge is { } challenge) _openBrowser(challenge.VerificationUri);
    }

    /// <summary>Gives the code up: the page is back at where the sign-in was started.</summary>
    [RelayCommand]
    public void Cancel()
    {
        try { _starting?.Cancel(); }
        catch (ObjectDisposedException) { }
        _copiedCts?.Cancel();
        _challenge?.Cancel();
        _challenge = null;
        ServerHost = null;
        UserCode = null;
    }

    public void Dispose()
    {
        _disposed = true;
        try { _starting?.Cancel(); }
        catch (ObjectDisposedException) { }
        _copiedCts?.Cancel();
        _copiedCts?.Dispose();
        _challenge?.Cancel();
    }

    private async Task WaitAsync(SignInChallenge challenge)
    {
        SignInOutcome outcome;
        try { outcome = await challenge.Completion.ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { outcome = SignInOutcome.Failed; }
        UiDispatcher.Post(() =>
        {
            // Signed in: the shell is already on its way to the host list. Given up here: nothing to say.
            if (_disposed || !ReferenceEquals(_challenge, challenge) || outcome is SignInOutcome.SignedIn or SignInOutcome.Cancelled) return;
            _challenge = null;
            UserCode = null;
            ErrorText = MobileLangResources.Get(outcome switch
            {
                SignInOutcome.Denied => MobileLangResourceKind.SignInDenied,
                SignInOutcome.Expired => MobileLangResourceKind.SignInExpired,
                _ => MobileLangResourceKind.SignInLost,
            });
        });
    }
}

/// <summary>
/// Mandatory mobile sign-in page: discovers enabled sign-in methods from the server (<c>GET /api/config</c>) and
/// offers only Email (6-digit verification code) and third-party OAuth (GitHub, Google, plus Sign in with Apple on iOS).
/// </summary>
public sealed partial class WelcomeViewModel : ObservableObject, IDisposable
{
    private const int CodeLength = 6;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _authCts;
    private CancellationTokenSource? _resendTimerCts;
    private RelayOAuthLogin? _activeOAuth;
    private TaskCompletionSource<Uri?>? _oauthCallbackTcs;
    private DateTimeOffset _resendAvailableAt;
    private bool _disposed;

    /// <param name="isOnTop">On top of another page rather than the root login page.</param>
    public WelcomeViewModel(IAccountSession account, IRemoteWorkspace workspace, INavigator navigator, Action<Uri> openBrowser, bool isOnTop = false)
    {
        _ = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser;
        IsOnTop = isOnTop;
        ErrorText = account.SignInEnded ? MobileLangResources.Get(MobileLangResourceKind.SignInEnded) : null;
        _ = LoadProvidersAsync();
    }

    public bool IsOnTop { get; }

    [ObservableProperty] public partial bool IsLoadingProviders { get; private set; } = true;
    [ObservableProperty] public partial bool LoadFailed { get; private set; }
    [ObservableProperty] public partial RelayAuthProviders? Providers { get; private set; }
    [ObservableProperty] public partial bool IsCodeStep { get; private set; }
    [ObservableProperty] public partial string Email { get; set; } = "";
    [ObservableProperty] public partial string Code { get; set; } = "";
    [ObservableProperty] public partial bool IsSendingCode { get; private set; }
    [ObservableProperty] public partial bool IsVerifyingCode { get; private set; }
    [ObservableProperty] public partial bool IsAppleBusy { get; private set; }
    [ObservableProperty] public partial bool IsOAuthWaiting { get; private set; }
    [ObservableProperty] public partial string ActiveOAuthProviderName { get; private set; } = "";
    [ObservableProperty] public partial int ResendSecondsLeft { get; private set; }
    [ObservableProperty] public partial string? NoticeText { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasNotice => !string.IsNullOrEmpty(NoticeText);
    public bool HasAnyMethod => Providers is { } p && (p.Email || p.GitHub || p.Google || (p.Apple && MobileHost.SupportsAppleSignIn));
    public bool IsReady => !IsLoadingProviders && !LoadFailed && Providers is not null && HasAnyMethod;
    public bool HasNoMethods => !IsLoadingProviders && !LoadFailed && Providers is not null && !HasAnyMethod;

    public bool ShowEmailLogin => IsReady && Providers!.Email;
    public bool ShowAppleLogin => IsReady && Providers!.Apple && MobileHost.SupportsAppleSignIn;
    public bool ShowGitHubLogin => IsReady && Providers!.GitHub;
    public bool ShowGoogleLogin => IsReady && Providers!.Google;
    public bool ShowThirdPartySection => ShowAppleLogin || ShowGitHubLogin || ShowGoogleLogin;
    public bool ShowDivider => ShowEmailLogin && ShowThirdPartySection;

    public bool IsEmailStep => IsReady && !IsCodeStep && !IsOAuthWaiting;
    public bool ShowCodeCard => IsReady && IsCodeStep && !IsOAuthWaiting;
    public bool IsBusy => IsSendingCode || IsVerifyingCode || IsAppleBusy || IsOAuthWaiting;
    public bool CanInteract => !IsBusy;
    public bool CanSendCode => ShowEmailLogin && !IsBusy;
    public bool CanVerifyCode => ShowCodeCard && !IsBusy && Code.Length == CodeLength;
    public bool IsResendWaiting => ResendSecondsLeft > 0;
    public bool CanResend => ShowCodeCard && !IsBusy && !IsResendWaiting;
    public bool CanStartThirdParty => IsReady && !IsBusy;

    public string NormalizedEmailDisplay => Email.Trim();
    public string? OfficialHost => FormatHost(_account.OfficialServer ?? _account.Server);
    public string ServerHostDisplay => OfficialHost ?? "octoterm.si";
    public bool HasPrivacyUrl => RelayAccountClient.ParseUrl(_account.OfficialServer ?? _account.Server) is not null;

    public string SendCodeButtonText => MobileLangResources.Get(
        IsSendingCode ? MobileLangResourceKind.LoginSendingCode : MobileLangResourceKind.LoginSendCode);

    public string VerifyButtonText => MobileLangResources.Get(
        IsVerifyingCode ? MobileLangResourceKind.LoginVerifying : MobileLangResourceKind.LoginVerify);

    public string ResendButtonText => IsResendWaiting
        ? MobileLangResources.Format(MobileLangResourceKind.LoginResendIn, ResendSecondsLeft)
        : MobileLangResources.Get(MobileLangResourceKind.LoginResend);

    public string AppleButtonText => MobileLangResources.Get(
        IsAppleBusy ? MobileLangResourceKind.LoginAppleSigningIn : MobileLangResourceKind.LoginWithApple);

    public string OAuthWaitingText => MobileLangResources.Format(MobileLangResourceKind.LoginOAuthWaiting, ActiveOAuthProviderName);

    partial void OnIsLoadingProvidersChanged(bool value) => NotifyAllState();
    partial void OnLoadFailedChanged(bool value) => NotifyAllState();
    partial void OnProvidersChanged(RelayAuthProviders? value) => NotifyAllState();
    partial void OnIsCodeStepChanged(bool value) => NotifyAllState();
    partial void OnIsSendingCodeChanged(bool value) => NotifyAllState();
    partial void OnIsVerifyingCodeChanged(bool value) => NotifyAllState();
    partial void OnIsAppleBusyChanged(bool value) => NotifyAllState();
    partial void OnIsOAuthWaitingChanged(bool value) => NotifyAllState();
    partial void OnActiveOAuthProviderNameChanged(string value) => OnPropertyChanged(nameof(OAuthWaitingText));
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnNoticeTextChanged(string? value) => OnPropertyChanged(nameof(HasNotice));

    partial void OnResendSecondsLeftChanged(int value)
    {
        OnPropertyChanged(nameof(IsResendWaiting));
        OnPropertyChanged(nameof(CanResend));
        OnPropertyChanged(nameof(ResendButtonText));
        ResendCodeCommand.NotifyCanExecuteChanged();
    }

    partial void OnEmailChanged(string value)
    {
        if (HasError) ErrorText = null;
        OnPropertyChanged(nameof(NormalizedEmailDisplay));
    }

    partial void OnCodeChanged(string value)
    {
        var digits = CleanDigits(value, CodeLength);
        if (!string.Equals(digits, value, StringComparison.Ordinal))
        {
            Code = digits;
            return;
        }

        if (HasError) ErrorText = null;
        OnPropertyChanged(nameof(CanVerifyCode));
        VerifyCodeCommand.NotifyCanExecuteChanged();

        if (digits.Length == CodeLength && IsCodeStep && !IsBusy)
        {
            _ = VerifyCodeAsync();
        }
    }

    private void NotifyAllState()
    {
        OnPropertyChanged(nameof(HasAnyMethod));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(HasNoMethods));
        OnPropertyChanged(nameof(ShowEmailLogin));
        OnPropertyChanged(nameof(ShowAppleLogin));
        OnPropertyChanged(nameof(ShowGitHubLogin));
        OnPropertyChanged(nameof(ShowGoogleLogin));
        OnPropertyChanged(nameof(ShowThirdPartySection));
        OnPropertyChanged(nameof(ShowDivider));
        OnPropertyChanged(nameof(IsEmailStep));
        OnPropertyChanged(nameof(ShowCodeCard));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(CanSendCode));
        OnPropertyChanged(nameof(CanVerifyCode));
        OnPropertyChanged(nameof(CanResend));
        OnPropertyChanged(nameof(CanStartThirdParty));
        OnPropertyChanged(nameof(SendCodeButtonText));
        OnPropertyChanged(nameof(VerifyButtonText));
        OnPropertyChanged(nameof(AppleButtonText));
        SendCodeCommand.NotifyCanExecuteChanged();
        ResendCodeCommand.NotifyCanExecuteChanged();
        VerifyCodeCommand.NotifyCanExecuteChanged();
        SignInWithAppleCommand.NotifyCanExecuteChanged();
        SignInWithGitHubCommand.NotifyCanExecuteChanged();
        SignInWithGoogleCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Loads enabled sign-in providers from the server's <c>/api/config</c>.</summary>
    public async Task LoadProvidersAsync()
    {
        if (_disposed) return;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = _loadCts = new CancellationTokenSource();
        IsLoadingProviders = true;
        LoadFailed = false;
        try
        {
            var providers = await _account.GetAuthProvidersAsync(cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;
            Providers = providers;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            if (!_disposed && !cts.IsCancellationRequested) LoadFailed = true;
        }
        finally
        {
            if (!_disposed && ReferenceEquals(_loadCts, cts)) IsLoadingProviders = false;
        }
    }

    [RelayCommand]
    private Task RetryLoadProvidersAsync() => LoadProvidersAsync();

    [RelayCommand(CanExecute = nameof(CanSendCode))]
    private Task SendCodeAsync() => SendEmailCodeCoreAsync(isResend: false);

    [RelayCommand(CanExecute = nameof(CanResend))]
    private Task ResendCodeAsync() => SendEmailCodeCoreAsync(isResend: true);

    private async Task SendEmailCodeCoreAsync(bool isResend)
    {
        if (_disposed || IsBusy) return;
        var address = Email.Trim();
        if (string.IsNullOrEmpty(address))
        {
            ErrorText = MobileLangResources.Get(MobileLangResourceKind.LoginErrorEmptyEmail);
            return;
        }

        if (!IsPlausibleEmail(address))
        {
            ErrorText = MobileLangResources.Get(MobileLangResourceKind.LoginErrorInvalidEmail);
            return;
        }

        ErrorText = null;
        IsSendingCode = true;
        var cts = ResetAuthCts();
        try
        {
            var result = await _account.StartEmailSignInAsync(address, cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;
            Code = "";
            NoticeText = MobileLangResources.Get(isResend ? MobileLangResourceKind.LoginCodeResent : MobileLangResourceKind.LoginCodeSent);
            IsCodeStep = true;
            StartResendCountdown(result.ResendIn);
        }
        catch (OperationCanceledException)
        {
        }
        catch (RelayException e)
        {
            if (!_disposed) ErrorText = DescribeRelayAuthError(e);
        }
        catch (IOException e)
        {
            if (!_disposed) ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
        }
        finally
        {
            if (!_disposed && ReferenceEquals(_authCts, cts)) IsSendingCode = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanVerifyCode))]
    private async Task VerifyCodeAsync()
    {
        if (_disposed || IsBusy) return;
        var digits = CleanDigits(Code, CodeLength);
        if (digits.Length < CodeLength)
        {
            ErrorText = MobileLangResources.Get(MobileLangResourceKind.LoginErrorShortCode);
            return;
        }

        ErrorText = null;
        IsVerifyingCode = true;
        var cts = ResetAuthCts();
        try
        {
            await _account.VerifyEmailSignInAsync(Email.Trim(), digits, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (RelayException e)
        {
            if (!_disposed)
            {
                Code = "";
                ErrorText = DescribeRelayAuthError(e);
            }
        }
        catch (IOException e)
        {
            if (!_disposed) ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
        }
        finally
        {
            if (!_disposed && ReferenceEquals(_authCts, cts)) IsVerifyingCode = false;
        }
    }

    [RelayCommand]
    private void ChangeEmail()
    {
        if (IsBusy) return;
        StopResendCountdown();
        IsCodeStep = false;
        Code = "";
        NoticeText = null;
        ErrorText = null;
    }

    [RelayCommand(CanExecute = nameof(CanStartThirdParty))]
    private Task SignInWithGitHubAsync() => StartOAuthAsync("github", "GitHub");

    [RelayCommand(CanExecute = nameof(CanStartThirdParty))]
    private Task SignInWithGoogleAsync() => StartOAuthAsync("google", "Google");

    [RelayCommand(CanExecute = nameof(CanStartThirdParty))]
    private async Task SignInWithAppleAsync()
    {
        if (_disposed || IsBusy) return;
        ErrorText = null;
        NoticeText = null;

        if (MobileHost.NativeAppleSignIn is { } nativeApple)
        {
            IsAppleBusy = true;
            var cts = ResetAuthCts();
            var fallbackToOAuth = false;
            try
            {
                var nativeResult = await nativeApple(cts.Token);
                if (_disposed || cts.IsCancellationRequested) return;
                switch (nativeResult.Status)
                {
                    case NativeAppleSignInStatus.Succeeded when !string.IsNullOrWhiteSpace(nativeResult.IdentityToken):
                        await _account.SignInWithAppleAsync(nativeResult.IdentityToken, nativeResult.AuthorizationCode, nativeResult.FullName, cts.Token);
                        return;
                    case NativeAppleSignInStatus.Cancelled:
                        return;
                    case NativeAppleSignInStatus.Unavailable:
                        fallbackToOAuth = true;
                        break;
                    default:
                        ErrorText = !string.IsNullOrWhiteSpace(nativeResult.ErrorMessage)
                            ? nativeResult.ErrorMessage
                            : MobileLangResources.Get(MobileLangResourceKind.LoginErrorAppleFailed);
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (RelayException e)
            {
                if (!_disposed) ErrorText = DescribeRelayAuthError(e);
                return;
            }
            catch (IOException e)
            {
                if (!_disposed) ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
                return;
            }
            finally
            {
                if (!_disposed && ReferenceEquals(_authCts, cts)) IsAppleBusy = false;
            }

            if (fallbackToOAuth)
            {
                await StartOAuthAsync("apple", "Apple");
            }
            return;
        }

        await StartOAuthAsync("apple", "Apple");
    }

    private async Task StartOAuthAsync(string provider, string displayName)
    {
        if (_disposed || IsBusy) return;
        ErrorText = null;
        NoticeText = null;
        ActiveOAuthProviderName = displayName;
        IsOAuthWaiting = true;
        var cts = ResetAuthCts();
        var callbackTcs = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _oauthCallbackTcs = callbackTcs;
        void OnCallback(Uri uri) => callbackTcs.TrySetResult(uri);
        MobileHost.AuthCallbackReceived += OnCallback;

        try
        {
            var login = await _account.BeginOAuthSignInAsync(provider, cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;
            _activeOAuth = login;

            if (MobileHost.AuthenticateInBrowser is { } authInBrowser)
            {
                // iOS ASWebAuthenticationSession: catches octopus://auth-callback directly and dismisses the sheet.
                var completionTask = _account.CompleteOAuthSignInAsync(login, callbackTcs.Task, cts.Token);
                var callbackUri = await authInBrowser(login.AuthorizeUrl, "octopus", cts.Token);
                if (_disposed || cts.IsCancellationRequested) return;
                if (callbackUri is null)
                {
                    await cts.CancelAsync();
                    return;
                }

                if (ReadCallbackError(callbackUri) is { } callbackError)
                {
                    await cts.CancelAsync();
                    ErrorText = DescribeCallbackError(callbackError);
                    return;
                }

                callbackTcs.TrySetResult(callbackUri);
                var outcome = await completionTask;
                HandleOAuthOutcome(outcome);
            }
            else
            {
                _openBrowser(login.AuthorizeUrl);
                var outcome = await _account.CompleteOAuthSignInAsync(login, callbackTcs.Task, cts.Token);
                if (_disposed || cts.IsCancellationRequested) return;
                if (callbackTcs.Task.IsCompletedSuccessfully && ReadCallbackError(callbackTcs.Task.Result) is { } callbackError)
                {
                    ErrorText = DescribeCallbackError(callbackError);
                    return;
                }

                HandleOAuthOutcome(outcome);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (RelayException e)
        {
            if (!_disposed && ReferenceEquals(_authCts, cts)) ErrorText = DescribeRelayAuthError(e);
        }
        catch (IOException e)
        {
            if (!_disposed && ReferenceEquals(_authCts, cts)) ErrorText = string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message);
        }
        finally
        {
            MobileHost.AuthCallbackReceived -= OnCallback;
            if (ReferenceEquals(_oauthCallbackTcs, callbackTcs)) _oauthCallbackTcs = null;
            if (ReferenceEquals(_authCts, cts))
            {
                _activeOAuth = null;
                if (!_disposed) IsOAuthWaiting = false;
            }
        }
    }

    private void HandleOAuthOutcome(SignInOutcome outcome)
    {
        if (_disposed || outcome is SignInOutcome.SignedIn or SignInOutcome.Cancelled) return;
        ErrorText = MobileLangResources.Get(outcome switch
        {
            SignInOutcome.Denied => MobileLangResourceKind.LoginErrorOAuthDenied,
            SignInOutcome.DeviceLimit => MobileLangResourceKind.LoginErrorDeviceLimit,
            SignInOutcome.Expired => MobileLangResourceKind.SignInExpired,
            _ => MobileLangResourceKind.LoginErrorOAuthFailed,
        });
    }

    [RelayCommand]
    private void ReopenOAuthBrowser()
    {
        if (_activeOAuth is { } oauth) _openBrowser(oauth.AuthorizeUrl);
    }

    [RelayCommand]
    public void CancelOAuth()
    {
        CancelAuthCts();
        _oauthCallbackTcs?.TrySetResult(null);
        _activeOAuth = null;
        IsOAuthWaiting = false;
    }

    [RelayCommand]
    private void OpenPrivacy()
    {
        if (RelayAccountClient.ParseUrl(_account.OfficialServer ?? _account.Server) is { } baseUrl)
        {
            _openBrowser(new Uri(baseUrl, "/privacy"));
        }
    }

    [RelayCommand]
    private void Back()
    {
        CancelAuthCts();
        _navigator.Back();
    }

    public void Dispose()
    {
        _disposed = true;
        try { _loadCts?.Cancel(); } catch (ObjectDisposedException) { }
        _loadCts?.Dispose();
        CancelAuthCts();
        StopResendCountdown();
    }

    private CancellationTokenSource ResetAuthCts()
    {
        CancelAuthCts();
        return _authCts = new CancellationTokenSource();
    }

    private void CancelAuthCts()
    {
        try { _authCts?.Cancel(); } catch (ObjectDisposedException) { }
        _authCts?.Dispose();
        _authCts = null;
    }

    private void StartResendCountdown(int seconds)
    {
        StopResendCountdown();
        var clamped = Math.Clamp(seconds, 1, 600);
        _resendAvailableAt = DateTimeOffset.UtcNow.AddSeconds(clamped);
        ResendSecondsLeft = clamped;
        var cts = _resendTimerCts = new CancellationTokenSource();
        _ = RunResendTimerAsync(cts);
    }

    private void StopResendCountdown()
    {
        try { _resendTimerCts?.Cancel(); } catch (ObjectDisposedException) { }
        _resendTimerCts?.Dispose();
        _resendTimerCts = null;
        ResendSecondsLeft = 0;
    }

    private async Task RunResendTimerAsync(CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested && !_disposed)
            {
                await Task.Delay(500, cts.Token).ConfigureAwait(false);
                var left = Math.Max(0, (int)Math.Ceiling((_resendAvailableAt - DateTimeOffset.UtcNow).TotalSeconds));
                UiDispatcher.Post(() =>
                {
                    if (_disposed || !ReferenceEquals(_resendTimerCts, cts)) return;
                    ResendSecondsLeft = left;
                });
                if (left <= 0) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal static string? FormatHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : url.Trim();
    }

    private static bool IsPlausibleEmail(string email)
    {
        if (email.Length is < 3 or > 254) return false;
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || at > 64) return false;
        var domain = email[(at + 1)..];
        var dot = domain.IndexOf('.');
        if (dot <= 0 || domain.EndsWith('.') || domain.Contains("..", StringComparison.Ordinal)) return false;
        return !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }

    private static string CleanDigits(string? raw, int maxLength)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        Span<char> buffer = stackalloc char[maxLength];
        var count = 0;
        foreach (var ch in raw)
        {
            if (char.IsAsciiDigit(ch))
            {
                buffer[count++] = ch;
                if (count == maxLength) break;
            }
        }
        return new string(buffer[..count]);
    }

    private static string? ReadCallbackError(Uri? uri)
    {
        if (uri is null) return null;
        string? status = null;
        string? error = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            var val = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (string.Equals(key, "status", StringComparison.OrdinalIgnoreCase)) status = val;
            else if (string.Equals(key, "error", StringComparison.OrdinalIgnoreCase)) error = val;
        }
        if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)) return string.IsNullOrWhiteSpace(error) ? "oauth_failed" : error;
        return !string.IsNullOrWhiteSpace(error) ? error : null;
    }

    private static string DescribeCallbackError(string code) => code switch
    {
        "oauth_denied" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorOAuthDenied),
        "no_verified_email" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorNoVerifiedEmail),
        "account_disabled" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorAccountDisabled),
        "device_limit" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorDeviceLimit),
        "expired_token" => MobileLangResources.Get(MobileLangResourceKind.SignInExpired),
        _ => MobileLangResources.Get(MobileLangResourceKind.LoginErrorOAuthFailed),
    };

    private static string DescribeRelayAuthError(RelayException e) => e.Code switch
    {
        "invalid_email" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorInvalidEmail),
        "invalid_code" when e.AttemptsLeft is > 0 => MobileLangResources.Format(MobileLangResourceKind.LoginErrorInvalidCodeAttempts, e.AttemptsLeft.Value),
        "invalid_code" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorInvalidCode),
        "expired_code" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorExpiredCode),
        "too_many_requests" when e.RetryAfter is > 0 => MobileLangResources.Format(MobileLangResourceKind.LoginErrorRateLimitSeconds, e.RetryAfter.Value),
        "too_many_requests" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorRateLimit),
        "email_unavailable" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorEmailUnavailable),
        "account_disabled" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorAccountDisabled),
        "device_limit" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorDeviceLimit),
        "no_verified_email" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorNoVerifiedEmail),
        "invalid_token" => MobileLangResources.Get(MobileLangResourceKind.LoginErrorAppleFailed),
        _ => string.Format(MobileLangResources.Get(MobileLangResourceKind.SignInFailed), e.Message),
    };
}

/// <summary>Signing in at a service of the person's own: its address and "Sign in", then the code to confirm in the browser.</summary>
public sealed partial class CustomServerViewModel : ObservableObject, IDisposable
{
    private readonly INavigator _navigator;

    public CustomServerViewModel(IAccountSession account, INavigator navigator, Action<Uri> openBrowser, string? initialLink = null)
    {
        _navigator = navigator;
        Server = account.Server;
        SignIn = new SignInFlow(account, openBrowser);
        SignIn.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(SignInFlow.IsIdle) or nameof(SignInFlow.HasCode))) return;
            OnPropertyChanged(nameof(IsEntering));
            Notify();
        };
        if (!string.IsNullOrWhiteSpace(initialLink))
        {
            Server = initialLink.Trim();
        }
    }

    public SignInFlow SignIn { get; }
    /// <summary>The address as typed; the last one used is there to start with. Also accepts <c>octopus://relay?…</c>.</summary>
    [ObservableProperty] public partial string Server { get; set; }
    /// <summary>Optional Access Key for browser-free sign-in on a self-hosted Octopus Relay.</summary>
    [ObservableProperty] public partial string AccessKey { get; set; } = "";
    [ObservableProperty] public partial bool IsScanning { get; private set; }

    /// <summary>The address is showing rather than the code.</summary>
    public bool IsEntering => !SignIn.HasCode;
    public bool CanScanQr => MobileHost.ScanQrCode is not null;
    public bool CanStartScan => CanScanQr && SignIn.IsIdle && !IsScanning;
    public bool CanStart => SignIn.IsIdle && !string.IsNullOrWhiteSpace(Server);

    partial void OnIsScanningChanged(bool value) => Notify();

    partial void OnServerChanged(string value)
    {
        if (RelayConfigLink.TryParse(value) is { } link)
        {
            Server = link.Url.GetLeftPart(UriPartial.Authority);
            if (!string.IsNullOrEmpty(link.AccessKey))
            {
                AccessKey = link.AccessKey;
            }
            return;
        }

        Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStartScan));
        StartCommand.NotifyCanExecuteChanged();
        ScanQrCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync()
    {
        var server = Server.Trim();
        var key = AccessKey.Trim();
        if (RelayConfigLink.TryParse(server) is { } link)
        {
            server = link.Url.GetLeftPart(UriPartial.Authority);
            if (!string.IsNullOrEmpty(link.AccessKey)) key = link.AccessKey;
        }

        return string.IsNullOrEmpty(key) ? SignIn.StartAsync(server) : SignIn.StartWithKeyAsync(server, key);
    }

    [RelayCommand(CanExecute = nameof(CanStartScan))]
    private async Task ScanQrAsync()
    {
        if (IsScanning || MobileHost.ScanQrCode is not { } scan) return;
        IsScanning = true;
        string? scanned;
        try { scanned = await scan(); }
        finally { IsScanning = false; }
        if (string.IsNullOrWhiteSpace(scanned)) return;
        var trimmed = scanned.Trim();
        if (PairingLink.TryParse(trimmed) is not null)
        {
            _navigator.ShowAddHost(trimmed, autoConnect: true);
            return;
        }
        Server = trimmed;
    }

    [RelayCommand]
    private void Back()
    {
        SignIn.Cancel();
        _navigator.Back();
    }

    public void Dispose() => SignIn.Dispose();
}

/// <summary>
/// Adding a computer without a service's help: its address on the local network, or a pairing link copied from it
/// (~/code/Octopus/design/mobile/01-登录与连接方式.md §4). With an address the computer shows a number, which the
/// pairing page shows too; with a link there is nothing to compare.
/// </summary>
public sealed partial class AddHostViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private PairingAttempt? _attempt;
    private bool _disposed;

    public AddHostViewModel(IRemoteWorkspace workspace, IAccountSession account, INavigator navigator, string? initialTarget = null, bool autoConnect = false)
    {
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        if (!string.IsNullOrWhiteSpace(initialTarget))
        {
            Target = initialTarget.Trim();
            if (autoConnect)
            {
                UiDispatcher.Post(() =>
                {
                    if (!_disposed && ConnectCommand.CanExecute(null)) ConnectCommand.Execute(null);
                });
            }
        }
    }

    /// <summary>What the person typed or pasted: an address or a pairing link.</summary>
    [ObservableProperty] public partial string Target { get; set; } = "";
    /// <summary>The computer is being reached, or the person there is being waited for.</summary>
    [ObservableProperty] public partial bool IsConnecting { get; private set; }
    [ObservableProperty] public partial bool IsScanning { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool CanScanQr => MobileHost.ScanQrCode is not null;
    public bool CanStartScan => CanScanQr && !IsConnecting && !IsScanning;
    public bool CanConnect => !IsConnecting && !IsScanning && !string.IsNullOrWhiteSpace(Target);

    partial void OnTargetChanged(string value) => Notify();
    partial void OnIsConnectingChanged(bool value) => Notify();
    partial void OnIsScanningChanged(bool value) => Notify();
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));

    private void Notify()
    {
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanStartScan));
        ConnectCommand.NotifyCanExecuteChanged();
        ScanQrCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStartScan))]
    private async Task ScanQrAsync()
    {
        if (MobileHost.ScanQrCode is not { } scan) return;
        ErrorText = null;
        IsScanning = true;
        string? scanned;
        try { scanned = await scan(); }
        finally { IsScanning = false; }
        if (_disposed || string.IsNullOrWhiteSpace(scanned)) return;
        var trimmed = scanned.Trim();
        if (RelayConfigLink.TryParse(trimmed) is not null)
        {
            _navigator.ShowCustomServer(trimmed);
            return;
        }
        Target = trimmed;
        await ConnectAsync();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        var target = Target.Trim();
        ErrorText = null;
        IsConnecting = true;
        var attempt = _attempt = _workspace.AddHost(target);
        _ = ShowNumberAsync(attempt, target);
        PairingOutcome outcome;
        try { outcome = await attempt.Completion; }
        catch (OperationCanceledException) { outcome = PairingOutcome.Cancelled; }
        catch (IOException) { outcome = PairingOutcome.Unreachable; }
        // Left, or tried again meanwhile: this answer is nobody's any more.
        if (_disposed || !ReferenceEquals(_attempt, attempt)) return;
        _attempt = null;
        IsConnecting = false;
        switch (outcome)
        {
            case PairingOutcome.Paired:
                _navigator.ShowFirst();
                break;
            case PairingOutcome.Cancelled:
                break;
            default:
                var baseError = MobileLangResources.Get(outcome switch
                {
                    PairingOutcome.NotAnAddress => MobileLangResourceKind.AddHostNotAnAddress,
                    PairingOutcome.PairingLinkNoAddress => MobileLangResourceKind.AddHostPairingLinkNoAddress,
                    PairingOutcome.NotPairing => MobileLangResourceKind.PairingNotOpen,
                    PairingOutcome.LocalNetworkDenied => MobileLangResourceKind.PairingLocalNetworkDenied,
                    PairingOutcome.Unreachable => MobileLangResourceKind.PairingUnreachable,
                    _ => MobileLangResourceKind.PairingFailed,
                });
                var detail = outcome == PairingOutcome.Unreachable ? attempt.ErrorDetail?.Invoke() : null;
                ErrorText = string.IsNullOrWhiteSpace(detail) ? baseError : $"{baseError} ({detail})";
                break;
        }
    }

    [RelayCommand]
    private void Back()
    {
        Abandon();
        _navigator.Back();
    }

    public void Dispose()
    {
        _disposed = true;
        Abandon();
    }

    private void Abandon()
    {
        var attempt = _attempt;
        _attempt = null;
        IsConnecting = false;
        attempt?.Cancel();
    }

    // The computer answered with its number: from here on the page is the one every pairing has.
    private async Task ShowNumberAsync(PairingAttempt attempt, string target)
    {
        try { await attempt.Code; }
        catch (Exception e) when (e is OperationCanceledException or IOException) { return; }
        if (_disposed || !ReferenceEquals(_attempt, attempt)) return;
        _navigator.ShowPairing(target, attempt);
    }
}

/// <summary>Pairing with one host: the number both sides show, until the host allows this phone or refuses.</summary>
public sealed partial class PairingViewModel : ObservableObject, IDisposable
{
    private readonly INavigator _navigator;
    private readonly Func<PairingAttempt>? _retryFactory;
    private PairingAttempt _attempt;
    // The page that started the pairing decides where to go once it worked; this one only leaves when it failed or was given up.
    private readonly bool _isShared;
    private int _attemptGeneration;
    private bool _left;

    /// <summary>Pairs with a computer of the account's list.</summary>
    public PairingViewModel(RemoteHost host, IRemoteWorkspace workspace, INavigator navigator)
        : this(host.Name, workspace.BeginPairing(host), navigator, isShared: false, retryFactory: () => workspace.BeginPairing(host))
    {
    }

    /// <summary>Shows a pairing that is already under way (a computer added by its address), from the number on.</summary>
    public PairingViewModel(string hostName, PairingAttempt attempt, INavigator navigator)
        : this(hostName, attempt, navigator, isShared: true, retryFactory: null)
    {
    }

    private PairingViewModel(string hostName, PairingAttempt attempt, INavigator navigator, bool isShared, Func<PairingAttempt>? retryFactory)
    {
        _navigator = navigator;
        _isShared = isShared;
        _retryFactory = retryFactory;
        HostName = hostName;
        _attempt = attempt;
        StartAttempt(attempt, ++_attemptGeneration);
    }

    public string HostName { get; }
    /// <summary>Where "back" leads: the page the computer was added on, or the list.</summary>
    public string BackText => MobileLangResources.Get(_isShared ? MobileLangResourceKind.Back : MobileLangResourceKind.Hosts);
    /// <summary>The number to compare with the one on the computer; null until the computer answered.</summary>
    [ObservableProperty] public partial string? Code { get; private set; }
    [ObservableProperty] public partial bool IsWaiting { get; private set; } = true;
    [ObservableProperty] public partial string? FailureText { get; private set; }

    public bool HasCode => Code is not null;
    /// <summary>Before the number: the computer is being reached.</summary>
    public bool IsContacting => IsWaiting && !HasCode;
    /// <summary>The number is shown and the person at the computer has to allow.</summary>
    public bool IsComparing => IsWaiting && HasCode;
    public bool HasFailed => FailureText is not null;
    public bool CanRetry => HasFailed && !IsWaiting;

    partial void OnCodeChanged(string? value) => NotifyStage();
    partial void OnIsWaitingChanged(bool value) => NotifyStage();
    partial void OnFailureTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(CanRetry));
        RetryCommand.NotifyCanExecuteChanged();
    }

    private void NotifyStage()
    {
        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(IsContacting));
        OnPropertyChanged(nameof(IsComparing));
        OnPropertyChanged(nameof(CanRetry));
        RetryCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRetry))]
    private void Retry()
    {
        if (_left) return;
        if (_retryFactory is null)
        {
            Leave();
            return;
        }
        _attempt.Cancel();
        var next = _retryFactory();
        _attempt = next;
        Code = null;
        FailureText = null;
        IsWaiting = true;
        StartAttempt(next, ++_attemptGeneration);
    }

    [RelayCommand]
    private void Cancel()
    {
        _attempt.Cancel();
        Leave();
    }

    public void Dispose() => _attempt.Cancel();

    private void StartAttempt(PairingAttempt attempt, int generation)
    {
        _ = ShowCodeAsync(attempt, generation);
        _ = WaitAsync(attempt, generation);
    }

    private async Task ShowCodeAsync(PairingAttempt attempt, int generation)
    {
        string code;
        try { code = await attempt.Code.ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { return; }
        // Three digits, a gap, three digits: easier to compare with the number on the computer.
        var shown = code.Length == 6 ? code[..3] + " " + code[3..] : code;
        UiDispatcher.Post(() =>
        {
            if (!_left && generation == _attemptGeneration) Code = shown;
        });
    }

    private async Task WaitAsync(PairingAttempt attempt, int generation)
    {
        PairingOutcome outcome;
        try { outcome = await attempt.Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) { outcome = PairingOutcome.Cancelled; }
        catch (IOException) { outcome = PairingOutcome.Unreachable; }
        UiDispatcher.Post(() =>
        {
            if (generation != _attemptGeneration) return;
            IsWaiting = false;
            if (outcome == PairingOutcome.Paired)
            {
                if (!_isShared) Leave();
            }
            else if (!_left && outcome != PairingOutcome.Cancelled)
            {
                FailureText = MobileLangResources.Get(outcome switch
                {
                    PairingOutcome.NotPairing => MobileLangResourceKind.PairingNotOpen,
                    PairingOutcome.LocalNetworkDenied => MobileLangResourceKind.PairingLocalNetworkDenied,
                    PairingOutcome.Unreachable => MobileLangResourceKind.PairingUnreachable,
                    _ => MobileLangResourceKind.PairingFailed,
                });
            }
        });
    }

    // Once: the host's answer and the Cancel button can both arrive.
    private void Leave()
    {
        if (_left) return;
        _left = true;
        _navigator.Back();
    }
}
