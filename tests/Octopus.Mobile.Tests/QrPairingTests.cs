using Avalonia.Headless.XUnit;
using Octopus.Mobile.Account;
using Octopus.Mobile.Hosts;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// End-to-end verification of in-app QR scanning (AddHost, CustomServer), system-camera deep links
/// (<c>octopus://pair?…</c> and <c>octopus://relay?…</c>), mandatory login gating of deep links,
/// and multi-address concurrent pairing race.
/// </summary>
public class QrPairingTests
{
    private static readonly TimeSpan Open = TimeSpan.FromMinutes(1);

    [AvaloniaFact]
    public async Task Scanning_pairing_qr_from_add_host_pairs_immediately_and_connects()
    {
        var previousScanner = MobileHost.ScanQrCode;
        try
        {
            await using var relay = new FakeRelay();
            await using var den = Computer.StartLocal();
            den.Workspace.AddProject("Octopus", "~/code/Octopus");
            den.Service.OpenPairing(Open);
            var link = den.Service.CreatePairingLink([$"ws://{den.Address}"])!.ToString();

            MobileHost.ScanQrCode = () => Task.FromResult<string?>(link);

            using var phone = new RealPhone(relay);
            phone.SignIn(relay);
            phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
            phone.Top<AddHostPage>();
            var add = phone.Model<AddHostViewModel>();
            Assert.True(add.CanScanQr);
            Assert.True(add.ScanQrCommand.CanExecute(null));

            add.ScanQrCommand.Execute(null);

            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage), "QR scan pairs without comparing digits: " + add.ErrorText);
            var hosts = phone.Model<HostsViewModel>();
            Assert.True(Phone.Until(() => hosts.Online.Count == 1), "scanned computer connects");
            Assert.Equal("Den", hosts.Online[0].Name);
            Assert.Empty(den.Service.PairingRequests);
            // One-time token was consumed; host can issue a fresh one for a second device.
            Assert.Null(den.Service.CreatePairingLink([$"ws://{den.Address}"]));
            Assert.True(den.Service.RefreshPairingToken());
            Assert.NotNull(den.Service.CreatePairingLink([$"ws://{den.Address}"]));
        }
        finally
        {
            MobileHost.ScanQrCode = previousScanner;
        }
    }

    [AvaloniaFact]
    public async Task Scanning_relay_qr_from_add_host_routes_to_custom_server_with_key_filled()
    {
        var previousScanner = MobileHost.ScanQrCode;
        try
        {
            await using var relay = new FakeRelay();
            const string relayQr = "octopus://relay?v=1&url=https%3A%2F%2Frelay.example.com&key=my-access-key-01";
            MobileHost.ScanQrCode = () => Task.FromResult<string?>(relayQr);

            using var phone = new RealPhone(relay);
            phone.SignIn(relay);
            phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
            phone.Top<AddHostPage>();
            phone.Model<AddHostViewModel>().ScanQrCommand.Execute(null);

            Assert.True(Phone.Until(() => phone.Shell.Top is CustomServerPage));
            var custom = phone.Model<CustomServerViewModel>();
            Assert.Equal("https://relay.example.com", custom.Server);
            Assert.Equal("my-access-key-01", custom.AccessKey);
        }
        finally
        {
            MobileHost.ScanQrCode = previousScanner;
        }
    }

    [AvaloniaFact]
    public async Task Deep_link_pair_and_relay_require_sign_in_and_work_once_signed_in()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        den.Service.OpenPairing(Open);
        var pairLink = den.Service.CreatePairingLink([$"ws://{den.Address}"])!.ToString();

        // Signed out: deep links must not bypass the mandatory login page.
        using (var phone = new RealPhone(relay))
        {
            phone.Top<WelcomePage>();
            MobileHost.ResetDeepLinkDeduplicationForTests();
            MobileHost.HandleDeepLink(new Uri(pairLink));
            Phone.Settle(150);
            phone.Top<WelcomePage>();

            // Sign in, then handle the pairing deep link.
            phone.SignIn(relay);
            MobileHost.ResetDeepLinkDeduplicationForTests();
            MobileHost.HandleDeepLink(new Uri(pairLink));
            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage && phone.Model<HostsViewModel>().Online.Count == 1), "signed-in deep link pairs automatically");
            Assert.Equal("Den", phone.Model<HostsViewModel>().Online[0].Name);

            // Signed-in relay deep link opens CustomServerPage with key populated.
            MobileHost.ResetDeepLinkDeduplicationForTests();
            MobileHost.HandleDeepLink(new Uri("octopus://relay?v=1&url=https%3A%2F%2Fself.example.com&key=cold-key"));
            Assert.True(Phone.Until(() => phone.Shell.Top is CustomServerPage));
            var custom = phone.Model<CustomServerViewModel>();
            Assert.Equal("https://self.example.com", custom.Server);
            Assert.Equal("cold-key", custom.AccessKey);
        }
    }

    [AvaloniaFact]
    public async Task Pairing_link_with_unreachable_first_address_races_and_connects_via_live_address()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        den.Service.OpenPairing(Open);
        var link = den.Service.CreatePairingLink(["ws://127.0.0.1:9", $"ws://{den.Address}"])!.ToString();

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
        var add = phone.Model<AddHostViewModel>();
        add.Target = link;
        add.ConnectCommand.Execute(null);

        Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage, 5_000), "concurrent dial race connects quickly: " + add.ErrorText);
        var hosts = phone.Model<HostsViewModel>();
        Assert.True(Phone.Until(() => hosts.Online.Count == 1));
        Assert.Equal("Den", hosts.Online[0].Name);
    }

    [AvaloniaFact]
    public async Task Pairing_link_with_line_breaks_parses_and_addressless_link_shows_clear_error()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        den.Service.OpenPairing(Open);

        var fullLink = den.Service.CreatePairingLink([$"ws://{den.Address}"])!.ToString();
        var wrapped = fullLink.Insert(24, "\r\n  ");
        using (var phone = new RealPhone(relay))
        {
            phone.SignIn(relay);
            phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
            var add = phone.Model<AddHostViewModel>();
            add.Target = wrapped;
            add.ConnectCommand.Execute(null);
            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage, 5_000), "wrapped link should pair: " + add.ErrorText);
        }

        den.Service.RefreshPairingToken();
        var emptyAddrLink = den.Service.CreatePairingLink([])!.ToString();
        using (var phone = new RealPhone(relay))
        {
            phone.SignIn(relay);
            phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
            var add = phone.Model<AddHostViewModel>();
            add.Target = emptyAddrLink;
            add.ConnectCommand.Execute(null);
            Assert.True(Phone.Until(() => add.HasError, 5_000));
            Assert.NotEqual(Octopus.Mobile.Localization.MobileLangResources.Get(Octopus.Mobile.Localization.MobileLangResourceKind.AddHostNotAnAddress), add.ErrorText);
            Assert.Equal(Octopus.Mobile.Localization.MobileLangResources.Get(Octopus.Mobile.Localization.MobileLangResourceKind.AddHostPairingLinkNoAddress), add.ErrorText);
        }
    }
}
