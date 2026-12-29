using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.Core.Mcp;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class CodexBrowserAccessHostTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FixedAppPaths _paths;

    public CodexBrowserAccessHostTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-browser-access-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new FixedAppPaths(Path.Combine(_tempDir, "app"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    // RFC 8032 §7.1 Test Vector 1 (empty message)
    [InlineData(
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    // RFC 8032 §7.1 Test Vector 2 (1-byte message 0x72)
    [InlineData(
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    // RFC 8032 §7.1 Test Vector 3 (2-byte message 0xaf82)
    [InlineData(
        "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    public void Ed25519Signer_matches_rfc8032_test_vectors(
        string seedHex,
        string expectedPublicKeyHex,
        string messageHex,
        string expectedSignatureHex)
    {
        var signer = Ed25519Signer.FromSeed(Convert.FromHexString(seedHex));

        Assert.Equal(expectedPublicKeyHex, Convert.ToHexStringLower(signer.PublicKey));

        var spki = signer.ExportSubjectPublicKeyInfo();
        Assert.Equal(44, spki.Length);
        Assert.Equal("302a300506032b6570032100" + expectedPublicKeyHex, Convert.ToHexStringLower(spki));

        var signature = signer.Sign(Convert.FromHexString(messageHex));
        Assert.Equal(expectedSignatureHex, Convert.ToHexStringLower(signature));
    }

    [Fact]
    public void BuildCanonicalPayload_matches_codex_browser_access_schema_and_escaping()
    {
        var payload = CodexBrowserAccessHost.BuildCanonicalPayload(
            executorId: "exec+1",
            sessionId: "sess<2>&'3",
            turnId: "turn\"4\\5",
            nonce: "deadbeef",
            allowed: true);

        Assert.Equal(
            "{\"domain\":\"codex.browserAccess.v1\",\"request\":{\"executorId\":\"exec+1\",\"sessionId\":\"sess<2>&'3\",\"turnId\":\"turn\\\"4\\\\5\",\"nonce\":\"deadbeef\"},\"allowed\":true}",
            payload);

        var withPipeKey = CodexBrowserAccessHost.BuildCanonicalPayload(
            executorId: "exec-1",
            sessionId: "sess-1",
            turnId: "turn-1",
            nonce: "abcd",
            allowed: true,
            browserSessionId: "bs-1",
            sessionPipeKey: "pipekey123456789");

        Assert.Equal(
            "{\"domain\":\"codex.browserAccess.v1\",\"request\":{\"executorId\":\"exec-1\",\"sessionId\":\"sess-1\",\"turnId\":\"turn-1\",\"nonce\":\"abcd\"},\"allowed\":true,\"browserSessionId\":\"bs-1\",\"sessionPipeKey\":\"pipekey123456789\"}",
            withPipeKey);
    }

    [Fact]
    public async Task Live_ipc_host_answers_browser_access_requests_and_rejects_mismatched_executor_or_method()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new CodexBrowserAccessHost(_paths, executorId: "octopus-test-exec");
        host.Start();
        Assert.True(host.IsRunning);
        Assert.False(string.IsNullOrWhiteSpace(host.PipePath));

        // 1. Valid request with prepareIab: true -> allowed: true + valid signature.
        var okResponse = await SendFramedRpcAsync(
            host.PipePath!,
            """{"jsonrpc":"2.0","id":1,"method":"browser/access","params":{"executorId":"octopus-test-exec","sessionId":"sess-1","turnId":"turn-1","nonce":"0123456789abcdef","browserSessionId":"bs-1","prepareIab":true}}""",
            ct);
        using (var doc = JsonDocument.Parse(okResponse))
        {
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
            var result = doc.RootElement.GetProperty("result");
            var payload = result.GetProperty("payload").GetString();
            var signature = result.GetProperty("signature").GetString();
            Assert.Equal(
                CodexBrowserAccessHost.BuildCanonicalPayload("octopus-test-exec", "sess-1", "turn-1", "0123456789abcdef", allowed: true),
                payload);
            Assert.Equal(64, Convert.FromBase64String(signature!).Length);
        }

        // 2. Mismatched executorId -> allowed: false.
        var deniedResponse = await SendFramedRpcAsync(
            host.PipePath!,
            """{"jsonrpc":"2.0","id":"req-2","method":"browser/access","params":{"executorId":"other-exec","sessionId":"sess-1","turnId":"turn-1","nonce":"ff"}}""",
            ct);
        using (var doc = JsonDocument.Parse(deniedResponse))
        {
            Assert.Equal("req-2", doc.RootElement.GetProperty("id").GetString());
            var payload = doc.RootElement.GetProperty("result").GetProperty("payload").GetString();
            Assert.Contains("\"allowed\":false", payload, StringComparison.Ordinal);
        }

        // 3. Unknown method -> JSON-RPC error -1.
        var errorResponse = await SendFramedRpcAsync(
            host.PipePath!,
            """{"jsonrpc":"2.0","id":3,"method":"browser/unknown","params":{}}""",
            ct);
        using (var doc = JsonDocument.Parse(errorResponse))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(-1, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task Live_ipc_host_passes_real_nodejs_codex_browser_service_verification()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!TryFindNodeExecutable(out var nodePath))
        {
            return;
        }

        using var host = new CodexBrowserAccessHost(_paths);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        Assert.True(host.ApplyEnvironment(env));

        // Mirrors Wke() + pF() + ed/KS framing in Codex's browser-service.mjs verbatim.
        const string script = """
            const crypto = require("node:crypto");
            const net = require("node:net");
            const os = require("node:os");

            const pipePath = process.env.BROWSER_USE_ACCESS_PIPE_PATH;
            const executorId = process.env.BROWSER_USE_ACCESS_EXECUTOR_ID;
            const verifyingIdentity = process.env.BROWSER_USE_ACCESS_VERIFYING_IDENTITY;
            if (!pipePath || !executorId || !verifyingIdentity) {
              throw new Error("The browser access host is unavailable");
            }

            const pubKey = crypto.createPublicKey({
              key: Buffer.from(verifyingIdentity, "base64"),
              type: "spki",
              format: "der",
            });

            const req = {
              executorId,
              sessionId: "sess+unicode-中文-<tag>&'quote\"",
              turnId: "turn\\1",
              nonce: crypto.randomBytes(32).toString("hex"),
              browserSessionId: "bs-1",
            };

            function expectedPayload(r, allowed, sessionPipeKey) {
              return JSON.stringify({
                domain: "codex.browserAccess.v1",
                request: {
                  executorId: r.executorId,
                  sessionId: r.sessionId,
                  turnId: r.turnId,
                  nonce: r.nonce,
                },
                allowed,
                browserSessionId: sessionPipeKey == null ? undefined : r.browserSessionId,
                sessionPipeKey,
              });
            }

            function writeUInt32Native(buf, val, offset) {
              if (os.endianness() === "LE") buf.writeUInt32LE(val, offset);
              else buf.writeUInt32BE(val, offset);
            }

            function readUInt32Native(buf, offset) {
              return os.endianness() === "LE" ? buf.readUInt32LE(offset) : buf.readUInt32BE(offset);
            }

            const socket = net.createConnection(pipePath);
            socket.on("error", (err) => {
              console.error(err);
              process.exit(1);
            });

            const body = Buffer.from(JSON.stringify({
              jsonrpc: "2.0",
              id: 1,
              method: "browser/access",
              params: { ...req, prepareIab: true },
            }), "utf8");
            const frame = Buffer.alloc(4 + body.length);
            writeUInt32Native(frame, body.length, 0);
            body.copy(frame, 4);
            socket.write(frame);

            let received = Buffer.alloc(0);
            socket.on("data", (chunk) => {
              received = Buffer.concat([received, chunk]);
              if (received.length < 4) return;
              const len = readUInt32Native(received, 0);
              if (received.length < 4 + len) return;
              const msg = JSON.parse(received.subarray(4, 4 + len).toString("utf8"));
              const res = msg.result;
              if (typeof res?.payload !== "string" || typeof res?.signature !== "string") {
                throw new Error("Missing payload or signature");
              }
              if (!crypto.verify(null, Buffer.from(res.payload), pubKey, Buffer.from(res.signature, "base64"))) {
                throw new Error("Cannot authenticate the browser access response");
              }
              const { sessionPipeKey } = JSON.parse(res.payload);
              if ((sessionPipeKey !== undefined && typeof sessionPipeKey !== "string")
                  || res.payload !== expectedPayload(req, true, sessionPipeKey)) {
                throw new Error("Local browser access is unavailable for this chat: " + res.payload);
              }
              socket.end();
              process.stdout.write("VERIFIED_OK");
            });
            """;

        var psi = new ProcessStartInfo(nodePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(script);
        foreach (var (k, v) in env)
        {
            psi.Environment[k] = v;
        }

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        Assert.True(proc.ExitCode == 0, $"Node verification failed (exit {proc.ExitCode}): {stderr}");
        Assert.Equal("VERIFIED_OK", stdout);
    }

    [Fact]
    public void ApplyEnvironment_preserves_complete_caller_triplet_and_replaces_partial_triplet()
    {
        using var host = new CodexBrowserAccessHost(_paths);

        var complete = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CodexBrowserAccessHost.PipePathEnv] = "/custom/pipe.sock",
            [CodexBrowserAccessHost.ExecutorIdEnv] = "custom-exec",
            [CodexBrowserAccessHost.VerifyingIdentityEnv] = "custom-key",
        };
        Assert.False(host.ApplyEnvironment(complete));
        Assert.Equal("/custom/pipe.sock", complete[CodexBrowserAccessHost.PipePathEnv]);
        Assert.Equal("custom-exec", complete[CodexBrowserAccessHost.ExecutorIdEnv]);
        Assert.Equal("custom-key", complete[CodexBrowserAccessHost.VerifyingIdentityEnv]);

        var partial = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CodexBrowserAccessHost.ExecutorIdEnv] = "stale-only",
        };
        Assert.True(host.ApplyEnvironment(partial));
        Assert.Equal(host.PipePath, partial[CodexBrowserAccessHost.PipePathEnv]);
        Assert.Equal(host.ExecutorId, partial[CodexBrowserAccessHost.ExecutorIdEnv]);
        Assert.Equal(host.VerifyingIdentityBase64, partial[CodexBrowserAccessHost.VerifyingIdentityEnv]);
    }

    [Fact]
    public void McpConfigInjector_injects_browser_access_env_for_codex_node_repl_only()
    {
        using var host = new CodexBrowserAccessHost(_paths);
        var injector = new McpConfigInjector(codexBrowserAccessHost: host);

        var servers = new[]
        {
            new McpServerRecord
            {
                Id = "node-repl",
                Name = "node_repl",
                Transport = McpTransportKinds.Stdio,
                Command = "node_repl",
                Enabled = true,
                AssignMode = McpAssignModes.All,
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["BROWSER_USE_AVAILABLE_BACKENDS"] = "chrome,iab,mcpapps",
                },
            },
            new McpServerRecord
            {
                Id = "other",
                Name = "filesystem",
                Transport = McpTransportKinds.Stdio,
                Command = "fs-mcp",
                Enabled = true,
                AssignMode = McpAssignModes.All,
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["FOO"] = "bar",
                },
            },
        };

        var resolved = injector.ResolveForAgent(servers, "codex");
        var nodeRepl = Assert.Single(resolved, static s => s.Name == "node_repl");
        var other = Assert.Single(resolved, static s => s.Name == "filesystem");

        Assert.Equal(host.PipePath, nodeRepl.Env[CodexBrowserAccessHost.PipePathEnv]);
        Assert.Equal(host.ExecutorId, nodeRepl.Env[CodexBrowserAccessHost.ExecutorIdEnv]);
        Assert.Equal(host.VerifyingIdentityBase64, nodeRepl.Env[CodexBrowserAccessHost.VerifyingIdentityEnv]);
        Assert.False(other.Env.ContainsKey(CodexBrowserAccessHost.PipePathEnv));
    }

    private static async Task<string> SendFramedRpcAsync(string pipePath, string json, CancellationToken ct)
    {
        await using var stream = await ConnectAsync(pipePath, ct);

        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + payload.Length];
        CodexBrowserAccessHost.WriteNativeUInt32(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var responseLength = CodexBrowserAccessHost.ReadNativeUInt32(header);
        var responseBytes = new byte[responseLength];
        await stream.ReadExactlyAsync(responseBytes, ct);
        return Encoding.UTF8.GetString(responseBytes);
    }

    private static async Task<Stream> ConnectAsync(string pipePath, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            const string prefix = @"\\.\pipe\";
            var pipeName = pipePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? pipePath[prefix.Length..]
                : pipePath;
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000, ct);
            return client;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(pipePath), ct);
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static bool TryFindNodeExecutable(out string path)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe", "node.cmd" } : new[] { "node" };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
        }

        path = "";
        return false;
    }

    private sealed class FixedAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogsDirectory => Path.Combine(root, "logs");
        public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string DatabaseFile => Path.Combine(DataDirectory, "octopus.db");
    }
}
