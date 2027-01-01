using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Settings;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Local-network host pairing for a signed-in mobile phone: adding a computer by its LAN address or pairing link,
/// validating errors, keeping LAN pairings across restarts, and verifying that signing out always returns to login.
/// </summary>
public class LocalNetworkTests
{
    private static readonly TimeSpan Open = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task Lan_preference_is_per_paired_desktop_and_preserves_relay_only_pairing()
    {
        await using var relay = new FakeRelay();
        await using var computer = await Computer.StartAsync(relay);
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(computer);
        var hostId = computer.Identity.Id;
        Assert.Null(phone.Remote.Workspace.GetLanPreference(hostId));
        phone.Remote.SupportsLanRoaming = true;
        phone.Shell.ShowSettings();
        Phone.Settle();
        var page = phone.Top<SettingsPage>();
        var model = phone.Model<SettingsViewModel>();
        Assert.True(phone.Screen.Find("PreferLanRow") is not null);
        var row = Assert.Single(model.LanHosts);
        Assert.True(row.PreferLan);
        row.PreferLan = false;
        Assert.False(phone.Remote.Workspace.GetLanPreference(hostId));
        var loaded = new PairedPeerStore(Path.Combine(phone.Folder, "hosts.json")).Find(hostId);
        Assert.NotNull(loaded);
        Assert.False(loaded.PreferLan);
        Assert.Empty(loaded.Addresses);
        Assert.True(phone.Remote.Connections.IsThroughRelay(hostId));
    }

    [Fact]
    public async Task Signed_in_a_computer_is_added_by_its_lan_address_with_sas_confirmation()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        den.Workspace.AddProject("Octopus", "~/code/Octopus");
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);

        var hosts = phone.Model<HostsViewModel>();
        hosts.AddHostCommand.Execute(null);
        phone.Top<AddHostPage>();
        var add = phone.Model<AddHostViewModel>();
        Assert.False(add.ConnectCommand.CanExecute(null));

        den.Service.OpenPairing(Open);
        add.Target = "  " + den.Address + " ";
        add.ConnectCommand.Execute(null);
        Assert.True(add.IsConnecting);

        Assert.True(Phone.Until(() => phone.Shell.Top is PairingPage && phone.Shell.Top.Model() is PairingViewModel { HasCode: true }), "the number is shown: " + add.ErrorText);
        var pairing = phone.Model<PairingViewModel>();
        var request = Assert.Single(den.Service.PairingRequests);
        Assert.Equal(request.Sas, pairing.Code!.Replace(" ", ""));
        Assert.Equal(den.Address, pairing.HostName);
        Assert.Equal("Ada 的 iPhone", request.Device.Name);
        Assert.True(pairing.IsComparing);
        Assert.Empty(phone.Remote.Connections.Hosts.Peers);

        request.Allow();
        Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage), "the host list returns once paired");
        Assert.True(phone.Remote.Account.IsSignedIn);
        Assert.False(phone.Remote.Account.IsLocalOnly);
        Assert.Equal(1, phone.Shell.Stack!.Depth);
        Assert.True(Phone.Until(() => hosts.Online.Count == 1 && hosts.Online[0].Host.Projects.Count == 1), "the computer is connected and shows its project");
        Assert.Equal(("Den", "局域网 · 1 个项目"), (hosts.Online[0].Name, hosts.Online[0].Summary));
        Assert.Equal(DeviceKind.Phone, Assert.Single(den.Service.Devices.Peers).Kind);

        var peer = Assert.Single(phone.Remote.Connections.Hosts.Peers);
        Assert.Equal(den.Identity.Id, peer.Id);
        Assert.Contains(peer.Addresses, address => address.Contains(den.Address, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_bot_group_receives_a_completed_reply_from_the_paired_host()
    {
        await using var computer = Computer.StartLocal();
        var group = new BotGroupMessageDto { Id = "release", Name = "Release", Revision = 1 };
        var first = new BotGroupEntryDto { Id = "first", GroupId = group.Id, Sequence = 1, Text = "Start the discussion" };
        computer.Workspace.PublishBotGroupRoom(new() { Group = group, Messages = [first] });
        await using var relay = new FakeRelay();
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        computer.Service.OpenPairing(Open);
        phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
        phone.Top<AddHostPage>();
        phone.Add(computer, computer.Address);

        var host = Assert.Single(phone.Model<HostsViewModel>().Online).Host;
        Assert.True(Phone.Until(() => host.BotGroups.Count == 1), "The paired host must advertise its group.");
        phone.Shell.ShowBotGroup(Assert.Single(host.BotGroups));
        var page = phone.Top<BotGroupDetailPage>();
        var room = phone.Model<BotGroupDetailViewModel>();
        Assert.True(Phone.Until(() => room.Entries.Count == 1 && !room.IsLoading), "The initial snapshot must arrive.");
        Assert.Equal(first.Text, room.Entries[0].Text);

        // A turn that starts and finishes on the host between snapshots leaves the group summary unchanged.
        var next = new BotGroupEntryDto
        {
            Id = "second",
            GroupId = group.Id,
            Sequence = 2,
            Text = "Is it ready?",
            Turns = [new() { OperationId = "check", BotId = "builder", BotName = "Builder", Status = "completed", Reply = "Build passed." }],
        };
        computer.Workspace.PublishBotGroupRoom(new() { Group = group, Messages = [first, next] });

        Assert.True(Phone.Until(() => room.Entries.LastOrDefault()?.Turns.FirstOrDefault()?.BodyText == "Build passed."),
            "The workspace notification must update the open room even when the host stays idle.");
        Assert.Same(page, phone.Shell.Top);
        Assert.Equal(2, room.Entries.Count);
        Assert.True(Assert.Single(room.Entries[1].Turns).IsCompleted);
    }

    [Fact]
    public async Task A_pairing_link_pairs_without_a_number()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
        var add = phone.Model<AddHostViewModel>();

        den.Service.OpenPairing(Open);
        var link = den.Service.CreatePairingLink([$"ws://{den.Address}"])!;
        add.Target = link.ToString();
        add.ConnectCommand.Execute(null);

        Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage), "the computer is paired: " + add.ErrorText);
        Assert.Empty(den.Service.PairingRequests);
        Assert.Single(den.Service.Devices.Peers);
        var hosts = phone.Model<HostsViewModel>();
        Assert.True(Phone.Until(() => hosts.Online.Count == 1), "the computer is connected");
        Assert.Equal("Den", hosts.Online[0].Name);
        Assert.StartsWith("局域网", hosts.Online[0].Summary);
    }

    [Fact]
    public async Task What_cannot_be_added_says_why_and_the_page_stays_to_try_again()
    {
        await using var relay = new FakeRelay();
        await using var den = Computer.StartLocal();
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
        var add = phone.Model<AddHostViewModel>();

        void Try(string target)
        {
            add.Target = target;
            add.ConnectCommand.Execute(null);
        }

        // Neither an address nor a link.
        Try("two words");
        Assert.True(Phone.Until(() => add.HasError && !add.IsConnecting));
        Assert.Equal("这不是一个地址，也不是配对链接。", add.ErrorText);

        // A computer that is not accepting new devices: where to turn that on.
        Try(den.Address);
        Assert.False(add.HasError);
        Assert.True(Phone.Until(() => add.HasError && !add.IsConnecting));
        Assert.Contains("开始配对", add.ErrorText);

        // An address nothing answers at.
        Try("127.0.0.1:9");
        Assert.True(Phone.Until(() => add.HasError && !add.IsConnecting, 20_000));
        Assert.StartsWith("连不上那台电脑。", add.ErrorText);
        phone.Top<AddHostPage>();

        // Refused at the computer, after the number was shown.
        den.Service.OpenPairing(Open);
        Try(den.Address);
        Assert.True(Phone.Until(() => phone.Shell.Top is PairingPage && den.Service.PairingRequests.Count == 1));
        var pairing = phone.Model<PairingViewModel>();
        den.Service.PairingRequests[0].Refuse();
        Assert.True(Phone.Until(() => pairing.HasFailed && add.HasError));
        Assert.Equal("主机没有允许这台手机。", pairing.FailureText);
        Assert.Equal("主机没有允许这台手机。", add.ErrorText);
        pairing.CancelCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is AddHostPage));
        Assert.True(add.ConnectCommand.CanExecute(null));

        Assert.Empty(phone.Remote.Connections.Hosts.Peers);
        add.BackCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage));
    }

    [Fact]
    public async Task Signed_out_returns_to_login_page_and_keeps_paired_lan_host_for_next_sign_in()
    {
        await using var relay = new FakeRelay();
        await using var studio = await Computer.StartAsync(relay);
        await using var den = Computer.StartLocal();
        den.Workspace.AddProject("Octopus", "~/code/Octopus");
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        var hosts = phone.Model<HostsViewModel>();
        Assert.True(Phone.Until(() => hosts.Unpaired.Count == 1));

        hosts.AddHostCommand.Execute(null);
        phone.Top<AddHostPage>();
        den.Service.OpenPairing(Open);
        phone.Add(den, den.Address);
        den.Service.ClosePairing();

        Assert.Equal("Ada", hosts.AccountName);
        Assert.Equal("Den", Assert.Single(hosts.Online).Name);
        Assert.StartsWith("局域网", hosts.Online[0].Summary);
        Assert.Equal("Studio", Assert.Single(hosts.Unpaired).Name);

        // Signing out always returns to WelcomePage (mandatory login) and drops connections.
        hosts.SignOutCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is WelcomePage), "signing out returns to login page");
        Assert.False(phone.Remote.Account.IsSignedIn);
        Assert.False(phone.Remote.Account.IsLocalOnly);
        Assert.True(Phone.Until(() => den.Service.Connections.Count == 0, 20_000), "LAN connection closed on sign-out");

        // Signing in again reconnects the remembered LAN computer without pairing again.
        phone.SignIn(relay);
        var after = phone.Model<HostsViewModel>();
        Assert.True(Phone.Until(() => after.Online.Count == 1, 20_000), "remembered LAN computer reconnects after sign-in");
        Assert.Equal("Den", after.Online[0].Name);
        Assert.Empty(den.Service.PairingRequests);
    }

    [Fact]
    public async Task A_device_list_finishing_after_sign_out_does_not_reopen_a_paired_lan_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("octopus-lan-sign-out-");
        try
        {
            await using var relay = new FakeRelay();
            await using var den = Computer.StartLocal();
            using var identity = DeviceIdentity.Create();
            Task<DeviceIdentity> GetIdentity() => Task.FromResult(identity);
            var session = new RelaySession(() => relay.Url, new MobileVault(new FileMobileStore(directory.FullName)), GetIdentity, kind: "phone");
            const string email = "ada@example.com";
            await session.StartEmailSignInAsync(email, ct);
            await session.VerifyEmailSignInAsync(email, Assert.IsType<string>(relay.LastEmailCode), "Phone", ct);
            using var connections = new RemoteHostConnections(GetIdentity, () => new PairedPeerStore(null),
                () => new DeviceDescription("Phone", DeviceKind.Phone), MobileRemote.Hello, session);

            den.Service.OpenPairing(Open);
            var link = den.Service.CreatePairingLink([$"ws://{den.Address}"]);
            Assert.NotNull(link);
            await connections.PairAsync(link.ToString(), onPending: null, ct);
            Assert.Equal(RemoteHostState.Connected, connections.StateOf(den.Identity.Id));

            using var workspace = new RemoteWorkspace(session, connections, new MobileSettings(directory.FullName, relay.Url));
            var devicesRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDevices = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            relay.BeforeDevicesReplyAsync = () =>
            {
                devicesRequested.TrySetResult();
                return releaseDevices.Task;
            };
            var staleRefresh = workspace.RefreshAsync();
            try
            {
                await devicesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await session.SignOutAsync();
                Assert.Null(session.Account);
                Assert.True(Phone.Until(() => den.Service.Connections.Count == 0), "the original LAN connection closes");
            }
            finally
            {
                releaseDevices.TrySetResult();
                await staleRefresh.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            Assert.Equal(RemoteHostState.Disconnected, connections.StateOf(den.Identity.Id));
            Assert.Empty(workspace.Hosts);
            Assert.Single(connections.Hosts.Peers);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fresh_install_LAN_pairing_requests_permission_and_shows_guidance_when_denied()
    {
        await using var relay = new FakeRelay();
        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        var prompts = new List<bool>();
        phone.Remote.SetLanAccessProvider(interactive =>
        {
            prompts.Add(interactive);
            return Task.FromResult(false);
        });

        phone.Model<HostsViewModel>().AddHostCommand.Execute(null);
        var add = phone.Model<AddHostViewModel>();
        add.Target = "192.168.1.143:47600";
        add.ConnectCommand.Execute(null);

        Assert.True(Phone.Until(() => add.HasError && !add.IsConnecting, 5_000));
        Assert.Equal([true], prompts);
        Assert.Contains("附近设备", add.ErrorText);
    }
}
