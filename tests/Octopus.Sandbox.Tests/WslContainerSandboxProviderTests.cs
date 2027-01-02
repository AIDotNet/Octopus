using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Sandbox.Providers.WslContainer;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class WslContainerSandboxProviderTests
{
    [Fact]
    public async Task DetectAsync_distinguishes_non_windows_missing_unsupported_unavailable_and_ready()
    {
        var ct = TestContext.Current.CancellationToken;
        var pty = new CapturingTerminalFactory();

        // 1. Non-Windows host
        var nonWindows = new WslContainerSandboxProvider(
            pty,
            (_, _, _) => throw new InvalidOperationException("CLI should not be invoked off Windows."),
            isWindows: () => false);
        var nonWinResult = await nonWindows.DetectAsync(cancellationToken: ct);
        Assert.False(nonWinResult.Available);
        Assert.Contains("Windows", nonWinResult.Detail, StringComparison.OrdinalIgnoreCase);

        // 2. wslc.exe not installed
        var missing = new WslContainerSandboxProvider(
            pty,
            (_, _, _) => Task.FromResult(new WslCliResult(-1, "", "The system cannot find the file specified.", NotFound: true)),
            isWindows: () => true);
        var missingResult = await missing.DetectAsync(cancellationToken: ct);
        Assert.False(missingResult.Available);
        Assert.Contains("wsl --update", missingResult.Detail, StringComparison.OrdinalIgnoreCase);

        // 3. Unsupported wslc version (< 2.9.3)
        var oldVersion = new WslContainerSandboxProvider(
            pty,
            (_, args, _) => Task.FromResult(args[0] == "version"
                ? new WslCliResult(0, "wslc version 2.8.1.0", "")
                : new WslCliResult(0, "", "")),
            isWindows: () => true);
        var oldResult = await oldVersion.DetectAsync(cancellationToken: ct);
        Assert.False(oldResult.Available);
        Assert.Equal("2.8.1.0", oldResult.Version);
        Assert.Contains("2.9.3", oldResult.Detail, StringComparison.Ordinal);

        // 4. Runtime unreachable (`wslc info` fails)
        var unavailable = new WslContainerSandboxProvider(
            pty,
            (_, args, _) => Task.FromResult(args[0] switch
            {
                "version" => new WslCliResult(0, "wslc 3.0.5.0", ""),
                "info" => new WslCliResult(1, "", "WSL service is not running"),
                _ => new WslCliResult(1, "", "unexpected"),
            }),
            isWindows: () => true);
        var unavailResult = await unavailable.DetectAsync(cancellationToken: ct);
        Assert.False(unavailResult.Available);
        Assert.Equal("3.0.5.0", unavailResult.Version);
        Assert.Contains("WSL service is not running", unavailResult.Detail, StringComparison.Ordinal);

        // 5. Ready (`wslc 3.0.5.0` + `wslc info` succeeds)
        var ready = new WslContainerSandboxProvider(
            pty,
            (_, args, _) => Task.FromResult(args[0] switch
            {
                "version" => new WslCliResult(0, "wslc 3.0.5.0", ""),
                "info" => new WslCliResult(0, "Runtime: wslc", ""),
                _ => new WslCliResult(1, "", "unexpected"),
            }),
            isWindows: () => true);
        var readyResult = await ready.DetectAsync(cancellationToken: ct);
        Assert.True(readyResult.Available);
        Assert.Equal("3.0.5.0", readyResult.Version);
        Assert.Equal("wslc.exe", readyResult.Endpoint);
    }

    [Fact]
    public async Task EnsureInstanceAsync_creates_labeled_container_with_cjk_space_mount_ports_and_reuses_stopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<IReadOnlyList<string>>();
        var inspectCount = 0;

        var provider = new WslContainerSandboxProvider(
            new CapturingTerminalFactory(),
            (_, args, _) =>
            {
                calls.Add(args);
                if (args[0] == "inspect")
                {
                    inspectCount++;
                    return inspectCount switch
                    {
                        // First call: container does not exist yet
                        1 => Task.FromResult(new WslCliResult(1, "", "No such container")),
                        // Second call: after run, container is running with port mapping
                        2 => Task.FromResult(new WslCliResult(0, """
                            [{
                              "Id": "wslc-123",
                              "Name": "/octo-sbx-proj1",
                              "Config": {
                                "WorkingDir": "/workspace",
                                "Labels": {
                                  "octopus.managed": "true",
                                  "octopus.project": "proj-1"
                                }
                              },
                              "State": { "Status": "running", "Running": true },
                              "NetworkSettings": {
                                "Ports": {
                                  "8080/tcp": [{ "HostIp": "127.0.0.1", "HostPort": "8080" }]
                                }
                              }
                            }]
                            """, "")),
                        // Third call: simulate stopped container on reopen
                        3 => Task.FromResult(new WslCliResult(0, """
                            {
                              "Name": "octo-sbx-proj1",
                              "State": { "Status": "exited", "Running": false },
                              "Config": { "WorkingDir": "/workspace", "Labels": { "octopus.managed": "true" } }
                            }
                            """, "")),
                        // Fourth call: running again after start
                        _ => Task.FromResult(new WslCliResult(0, """
                            {
                              "Name": "octo-sbx-proj1",
                              "State": { "Status": "running", "Running": true },
                              "Config": { "WorkingDir": "/workspace", "Labels": { "octopus.managed": "true" } }
                            }
                            """, "")),
                    };
                }

                return Task.FromResult(new WslCliResult(0, "ok", ""));
            },
            isWindows: () => true);

        var profile = new SandboxProfile
        {
            Id = "p-wslc",
            Name = "WSL Containers",
            ProviderKind = SandboxProviderKind.WslContainer,
            Image = "ubuntu:24.04",
            NetworkPolicy = SandboxNetworkPolicy.Allow,
            ExposedPorts = [8080],
        };
        var spec = new SandboxInstanceSpec(
            InstanceName: "octo-sbx-proj1",
            ProjectId: "proj-1",
            WorkspaceId: "ws-1",
            ProfileId: profile.Id,
            Profile: profile,
            HostWorkingDirectory: @"C:\Users\张三\My Project",
            ContainerWorkdir: "/workspace",
            Image: profile.Image,
            Shell: "/bin/sh",
            NetworkPolicy: SandboxNetworkPolicy.Deny,
            GitMountMode: SandboxGitMountMode.WorktreeGitEnabled,
            Resources: new SandboxResourceLimits { CpuMilli = 2000, MemoryMb = 4096, PidsLimit = 256 },
            ExposedPorts: [8080],
            Mounts:
            [
                new SandboxBindMount(@"C:\Users\张三\My Project", "/workspace"),
                new SandboxBindMount(@"C:\Users\张三\Shared Config", "/etc/cfg", ReadOnly: true),
            ],
            Environment: new Dictionary<string, string>(StringComparer.Ordinal) { ["APP_ENV"] = "dev" },
            InitCommands: ["echo init"],
            Labels: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SandboxLabels.Managed] = SandboxLabels.ManagedValue,
                [SandboxLabels.ProjectId] = "proj-1",
            });

        var created = await provider.EnsureInstanceAsync(spec, cancellationToken: ct);
        Assert.Equal(SandboxInstanceState.Running, created.State);
        Assert.Equal(SandboxProviderKind.WslContainer, created.ProviderKind);
        var port = Assert.Single(created.PortMappings);
        Assert.Equal(8080, port.ContainerPort);
        Assert.Equal(8080, port.HostPort);

        var runCall = Assert.Single(calls, static c => c[0] == "run");
        Assert.Contains("C:/Users/张三/My Project:/workspace", runCall);
        Assert.Contains("C:/Users/张三/Shared Config:/etc/cfg:ro", runCall);
        Assert.Contains("127.0.0.1:8080:8080", runCall);
        Assert.Contains("octopus.managed=true", runCall);
        Assert.Contains("octopus.project=proj-1", runCall);
        Assert.Contains("octopus.workspace=ws-1", runCall);
        Assert.Contains("APP_ENV=dev", runCall);
        Assert.Contains("--network", runCall);
        Assert.Contains("none", runCall);

        var initCall = Assert.Single(calls, static c => c[0] == "exec");
        Assert.Equal(["exec", "-w", "/workspace", "octo-sbx-proj1", "/bin/sh", "-lc", "echo init"], initCall);

        // Re-opening a stopped project sandbox starts and reuses the existing instance instead of calling run again.
        var restarted = await provider.EnsureInstanceAsync(spec, cancellationToken: ct);
        Assert.Equal(SandboxInstanceState.Running, restarted.State);
        Assert.Contains(calls, static c => c is ["start", "octo-sbx-proj1"]);
        Assert.Single(calls, static c => c[0] == "run");
    }

    [Fact]
    public async Task ListManaged_and_Destroy_isolate_octopus_containers_and_preserve_user_containers_and_volumes()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<IReadOnlyList<string>>();

        var provider = new WslContainerSandboxProvider(
            new CapturingTerminalFactory(),
            (_, args, _) =>
            {
                calls.Add(args);
                if (args[0] == "list")
                {
                    return Task.FromResult(new WslCliResult(0, """
                        [
                          {
                            "Name": "octo-sbx-1",
                            "State": "running",
                            "Labels": { "octopus.managed": "true", "octopus.project": "p1" }
                          },
                          {
                            "Name": "user-postgres",
                            "State": "running",
                            "Labels": { "app": "manual" }
                          }
                        ]
                        """, ""));
                }
                if (args is ["inspect", "user-postgres"])
                {
                    return Task.FromResult(new WslCliResult(0, """
                        { "Name": "user-postgres", "State": { "Running": true }, "Config": { "Labels": { "app": "manual" } } }
                        """, ""));
                }
                if (args is ["inspect", "octo-sbx-1"])
                {
                    return Task.FromResult(new WslCliResult(0, """
                        { "Name": "octo-sbx-1", "State": { "Running": true }, "Config": { "Labels": { "octopus.managed": "true" } } }
                        """, ""));
                }

                return Task.FromResult(new WslCliResult(0, "", ""));
            },
            isWindows: () => true);

        var profile = new SandboxProfile { Id = "p-wslc", ProviderKind = SandboxProviderKind.WslContainer };
        var managed = await provider.ListManagedInstancesAsync(profile, cancellationToken: ct);
        var onlyManaged = Assert.Single(managed);
        Assert.Equal("octo-sbx-1", onlyManaged.InstanceId);

        // Refuses to remove a user-created container.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.DestroyInstanceAsync(profile, "user-postgres", cancellationToken: ct));

        // Destroying an Octopus-managed container stops and removes it without `-v` / `--volumes`.
        await provider.DestroyInstanceAsync(profile, "octo-sbx-1", cancellationToken: ct);
        var rmCall = Assert.Single(calls, static c => c[0] == "rm");
        Assert.Equal(["rm", "octo-sbx-1"], rmCall);
        Assert.DoesNotContain("-v", rmCall);
        Assert.DoesNotContain("--volumes", rmCall);
    }

    [Fact]
    public async Task BuildImage_and_AttachTerminal_pass_expected_wslc_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<IReadOnlyList<string>>();
        var pty = new CapturingTerminalFactory();
        var provider = new WslContainerSandboxProvider(
            pty,
            (_, args, _) =>
            {
                calls.Add(args);
                return Task.FromResult(new WslCliResult(0, "built", ""));
            },
            isWindows: () => true);

        var profile = new SandboxProfile { Id = "p-wslc", ProviderKind = SandboxProviderKind.WslContainer };
        await provider.BuildImageAsync(
            profile,
            @"C:\work\my app",
            "Dockerfile.dev",
            "octopus-dev:latest",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["NODE_VERSION"] = "22" },
            cancellationToken: ct);

        var buildCall = Assert.Single(calls);
        Assert.Equal("build", buildCall[0]);
        Assert.Contains("-t", buildCall);
        Assert.Contains("octopus-dev:latest", buildCall);
        Assert.Contains("-f", buildCall);
        Assert.Contains("NODE_VERSION=22", buildCall);
        Assert.Equal(@"C:\work\my app", buildCall[^1]);

        _ = await provider.AttachTerminalAsync(
            profile,
            "octo-sbx-1",
            new SandboxExecSpec(
                ["uname", "-s"],
                "/workspace",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["TERM"] = "xterm-256color" }),
            columns: 120,
            rows: 36,
            cancellationToken: ct);

        Assert.NotNull(pty.LastSpec);
        Assert.Equal("wslc.exe", pty.LastSpec.FileName);
        Assert.Equal(["exec", "-i", "-t", "-w", "/workspace", "-e", "TERM=xterm-256color", "octo-sbx-1", "uname", "-s"], pty.LastSpec.Arguments);
    }

    [Fact]
    public async Task WslContainerStdioConnection_captures_stdout_stderr_and_exact_exit_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "cmd.exe",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
            : new ProcessStartInfo
            {
                FileName = "/bin/sh",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("echo hello-wslc & exit /b 7");
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("printf 'hello-wslc'; exit 7");
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start shell.");
        await using var conn = new WslContainerStdioConnection(proc);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        await conn.ReadLoopAsync(
            chunk => stdout.Append(Encoding.UTF8.GetString(chunk.Span)),
            chunk => stderr.Append(Encoding.UTF8.GetString(chunk.Span)),
            ct);

        var exitCode = await conn.WaitForExitAsync(ct);
        Assert.Equal(7, exitCode);
        Assert.Contains("hello-wslc", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceRegistration_registers_WslContainerSandboxProvider_with_full_capabilities()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISandboxStore>(new InMemorySandboxStore(new SandboxesDocument()));
        services.AddSingleton<ISecretStore>(new MemorySecretStore());
        services.AddSingleton<ITerminalConnectionFactory>(new CapturingTerminalFactory());
        services.AddOctopusSandbox();

        using var sp = services.BuildServiceProvider();
        var manager = sp.GetRequiredService<ISandboxManager>();
        var provider = manager.GetProvider(SandboxProviderKind.WslContainer);
        Assert.NotNull(provider);
        Assert.True(provider.Capabilities.SupportsPerWorktreeSandbox);
        Assert.True(provider.Capabilities.SupportsBindMount);
        Assert.True(provider.Capabilities.SupportsDynamicPortMapping);
        Assert.True(provider.Capabilities.SupportsAcpStdio);
    }

    private sealed class CapturingTerminalFactory : ITerminalConnectionFactory
    {
        public LaunchSpec? LastSpec { get; private set; }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            LastSpec = spec;
            return new DummyTerminalConnection();
        }
    }

    private sealed class DummyTerminalConnection : ITerminalConnection
    {
        public int ProcessId => 0;
        public Task<TerminalExit> Exited => Task.FromResult(new TerminalExit(0, null));
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth = 0, int pixelHeight = 0) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
