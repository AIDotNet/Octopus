using Octopus.Mobile.Account;
using Octopus.Mobile.Hosts;
using Octopus.Remote.Relay;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// End-to-end tests for the rewritten mandatory mobile login: server-driven provider discovery,
/// email verification-code flow, third-party OAuth (GitHub / Google / deep-link callback / iOS
/// ASWebAuthenticationSession), and iOS native Sign in with Apple (with automatic OAuth fallback).
/// </summary>
public class MobileLoginTests
{
    [Fact]
    public void Email_code_field_accepts_typing_and_paste_with_separators()
    {
        using var phone = new Phone(signedIn: false);
        var welcome = phone.Model<WelcomeViewModel>();
        phone.Screen.Tap("EmailInput");
        phone.Screen.Type("demo@example.com");
        phone.Screen.Tap("SendCodeButton");
        Assert.True(Phone.Until(() => phone.Screen.Find("CodeInput") is not null));

        phone.Screen.Tap("CodeInput");
        phone.Screen.Type("0");
        Assert.Equal("0", welcome.Code);
        phone.Screen.Type("12 345");
        Assert.Equal("012345", welcome.Code);
        Assert.True(Phone.Until(() => phone.Account.IsSignedIn));
    }

    [Fact]
    public async Task Login_ui_follows_server_config_and_only_shows_apple_on_ios()
    {
        var prevApple = MobileHost.SupportsAppleSignIn;
        try
        {
            await using var relay = new FakeRelay
            {
                AuthProviders = new RelayAuthProviders(Email: true, GitHub: true, Google: false, Apple: true),
            };

            // Android / non-iOS: Apple button hidden even though server enables apple.
            MobileHost.SupportsAppleSignIn = false;
            using (var androidPhone = new RealPhone(relay))
            {
                var page = androidPhone.Top<WelcomePage>();
                var vm = androidPhone.Model<WelcomeViewModel>();
                Assert.True(Phone.Until(() => vm.IsReady));
                Assert.True(vm.ShowEmailLogin);
                Assert.True(vm.ShowGitHubLogin);
                Assert.False(vm.ShowGoogleLogin);
                Assert.False(vm.ShowAppleLogin);
                Assert.True(androidPhone.Screen.Find("EmailLoginCard") is not null);
                Assert.True(androidPhone.Screen.Find("GitHubSignInButton") is not null);
                Assert.False(androidPhone.Screen.Find("GoogleSignInButton") is not null);
                Assert.False(androidPhone.Screen.Find("AppleSignInButton") is not null);
            }

            // iOS: Apple button shown alongside enabled server providers.
            MobileHost.SupportsAppleSignIn = true;
            using (var iosPhone = new RealPhone(relay))
            {
                var page = iosPhone.Top<WelcomePage>();
                var vm = iosPhone.Model<WelcomeViewModel>();
                Assert.True(Phone.Until(() => vm.IsReady));
                Assert.True(vm.ShowEmailLogin);
                Assert.True(vm.ShowGitHubLogin);
                Assert.False(vm.ShowGoogleLogin);
                Assert.True(vm.ShowAppleLogin);
                Assert.True(iosPhone.Screen.Find("AppleSignInButton") is not null);
            }
        }
        finally
        {
            MobileHost.SupportsAppleSignIn = prevApple;
        }
    }

    [Fact]
    public async Task Ios_native_apple_sign_in_succeeds_and_enters_hosts()
    {
        var prevApple = MobileHost.SupportsAppleSignIn;
        var prevNative = MobileHost.NativeAppleSignIn;
        try
        {
            await using var relay = new FakeRelay();
            MobileHost.SupportsAppleSignIn = true;
            MobileHost.NativeAppleSignIn = _ => Task.FromResult(new NativeAppleSignInResult(
                NativeAppleSignInStatus.Succeeded,
                IdentityToken: "fake.apple.id.token",
                AuthorizationCode: "fake.apple.auth.code",
                FullName: "Ada Lovelace"));

            using var phone = new RealPhone(relay);
            var vm = phone.Model<WelcomeViewModel>();
            Assert.True(Phone.Until(() => vm.IsReady));
            Assert.True(vm.ShowAppleLogin);

            vm.SignInWithAppleCommand.Execute(null);
            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage && phone.Remote.Account.IsSignedIn), "native Apple sign-in succeeded: " + vm.ErrorText);
            Assert.Null(phone.Opened);
        }
        finally
        {
            MobileHost.SupportsAppleSignIn = prevApple;
            MobileHost.NativeAppleSignIn = prevNative;
        }
    }

    [Fact]
    public async Task Ios_native_apple_unavailable_falls_back_to_as_web_auth_session_oauth()
    {
        var prevApple = MobileHost.SupportsAppleSignIn;
        var prevNative = MobileHost.NativeAppleSignIn;
        var prevBrowserAuth = MobileHost.AuthenticateInBrowser;
        try
        {
            await using var relay = new FakeRelay();
            MobileHost.SupportsAppleSignIn = true;
            MobileHost.NativeAppleSignIn = _ => Task.FromResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Unavailable));
            Uri? capturedAuthUrl = null;
            MobileHost.AuthenticateInBrowser = (url, scheme, _) =>
            {
                capturedAuthUrl = url;
                Assert.Equal("octopus", scheme);
                var code = relay.PendingCodes.Single();
                Assert.True(relay.Approve(code, "ada"));
                return Task.FromResult<Uri?>(new Uri("octopus://auth-callback?status=ok"));
            };

            using var phone = new RealPhone(relay);
            var vm = phone.Model<WelcomeViewModel>();
            Assert.True(Phone.Until(() => vm.IsReady));

            vm.SignInWithAppleCommand.Execute(null);
            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage && phone.Remote.Account.IsSignedIn), "fallback Apple OAuth succeeded: " + vm.ErrorText);
            Assert.NotNull(capturedAuthUrl);
            Assert.Contains("/api/auth/oauth/apple/start?mobile_code=", capturedAuthUrl!.AbsoluteUri);
        }
        finally
        {
            MobileHost.SupportsAppleSignIn = prevApple;
            MobileHost.NativeAppleSignIn = prevNative;
            MobileHost.AuthenticateInBrowser = prevBrowserAuth;
        }
    }

    [Fact]
    public async Task Third_party_oauth_with_deep_link_callback_signs_in_immediately()
    {
        var prevBrowserAuth = MobileHost.AuthenticateInBrowser;
        try
        {
            await using var relay = new FakeRelay();
            MobileHost.AuthenticateInBrowser = null;

            using var phone = new RealPhone(relay);
            var vm = phone.Model<WelcomeViewModel>();
            Assert.True(Phone.Until(() => vm.IsReady));

            vm.SignInWithGoogleCommand.Execute(null);
            Assert.True(Phone.Until(() => vm.IsOAuthWaiting && relay.PendingCodes.Count == 1 && phone.Opened is not null));
            Assert.NotNull(phone.Opened);
            Assert.Contains("/api/auth/oauth/google/start?mobile_code=", phone.Opened!.AbsoluteUri);

            Assert.True(relay.Approve(relay.PendingCodes.Single(), "ada"));
            MobileHost.ResetDeepLinkDeduplicationForTests();
            MobileHost.HandleDeepLink(new Uri("octopus://auth-callback?status=ok"));

            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage && phone.Remote.Account.IsSignedIn), "Google OAuth signed in: " + vm.ErrorText);
        }
        finally
        {
            MobileHost.AuthenticateInBrowser = prevBrowserAuth;
        }
    }

    [Fact]
    public async Task OAuth_error_callback_shows_localized_message_and_returns_to_login()
    {
        var prevBrowserAuth = MobileHost.AuthenticateInBrowser;
        try
        {
            await using var relay = new FakeRelay();
            MobileHost.AuthenticateInBrowser = (_, _, _) =>
                Task.FromResult<Uri?>(new Uri("octopus://auth-callback?status=error&error=no_verified_email"));

            using var phone = new RealPhone(relay);
            var vm = phone.Model<WelcomeViewModel>();
            Assert.True(Phone.Until(() => vm.IsReady));

            vm.SignInWithGitHubCommand.Execute(null);
            Assert.True(Phone.Until(() => vm.HasError && !vm.IsOAuthWaiting));
            Assert.Contains("未验证邮箱", vm.ErrorText);
            Assert.False(phone.Remote.Account.IsSignedIn);
            phone.Top<WelcomePage>();
        }
        finally
        {
            MobileHost.AuthenticateInBrowser = prevBrowserAuth;
        }
    }

    [Fact]
    public async Task Delete_account_requires_confirmation_calls_server_and_returns_to_login()
    {
        await using var relay = new FakeRelay();
        using var phone = new RealPhone(relay);
        phone.SignIn(relay, account: "ada");

        var hosts = phone.Model<HostsViewModel>();
        hosts.SelectedTab = HostsViewModel.TabAccount;
        Phone.Pump();

        // Requesting account deletion opens confirmation dialog without deleting immediately.
        hosts.RequestDeleteAccountCommand.Execute(null);
        Assert.True(hosts.IsDeleteAccountConfirmOpen);
        Assert.True(phone.Remote.Account.IsSignedIn);
        Assert.Empty(relay.DeletedAccounts);

        // Confirming invokes DELETE /v1/me, clears local session, and returns to mandatory login page.
        await hosts.ConfirmDeleteAccountCommand.ExecuteAsync(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is WelcomePage && !phone.Remote.Account.IsSignedIn));
        Assert.Contains("ada", relay.DeletedAccounts);
    }
}
