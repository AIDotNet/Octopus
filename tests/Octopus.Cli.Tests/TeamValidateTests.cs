using System.Text.Json;
using Octopus.Cli.Commands;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class TeamValidateTests : IDisposable
{
    private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory();

    public void Dispose() => _workspace.Delete(recursive: true);

    [Fact]
    public async Task Validate_reports_executable_entries_without_authorizing_or_modifying_them()
    {
        var path = WriteConfig("""
            {
              // Comments and trailing commas follow the desktop loader.
              "schemaVersion": 1,
              "agentDefaults": { "codex": { "surface": "gui", "model": "sample" } },
              "mcpServers": [{ "name": "docs", "command": "sample-mcp" }],
              "runConfigurations": [{ "name": "test", "command": "sample-test" }],
            }
            """);
        var original = File.ReadAllText(path);
        var (code, stdout, stderr) = await RunAsync(["validate", _workspace.FullName], true);
        Assert.Equal(CliExitCodes.Success, code);
        Assert.Empty(stderr);
        using var json = JsonDocument.Parse(stdout);
        var root = json.RootElement;
        Assert.True(root.GetProperty("valid").GetBoolean());
        Assert.True(root.GetProperty("requiresWorkspaceTrust").GetBoolean());
        Assert.Equal(1, root.GetProperty("agentDefaults").GetInt32());
        Assert.Equal(1, root.GetProperty("mcpServers").GetInt32());
        Assert.Equal(1, root.GetProperty("runConfigurations").GetInt32());
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Single(_workspace.EnumerateFiles("*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(null, "MissingOrEmptyFile")]
    [InlineData("", "MissingOrEmptyFile")]
    [InlineData("{", "InvalidJson")]
    [InlineData("""{"mcpServers":null}""", "InvalidJson")]
    [InlineData("""{"mcpServers":[{"name":"docs","command":"one"},{"name":"docs","command":"two"}]}""", "InvalidEntry")]
    [InlineData("""{"schemaVersion":99}""", "SchemaVersionUnsupported")]
    [InlineData("""{"schemaVersion":1,"schemaVersion":1}""", "InvalidJson")]
    [InlineData("""{"agentDefaults":{"codex":{"permission":"private-value"}}}""", "InvalidEntry")]
    [InlineData("""{"mcpServers":[{"name":"private-value","command":"../bad"}]}""", "PathTraversalRejected")]
    [InlineData("""{"runConfigurations":[{"name":"test","command":"test","env":{"API_KEY":"private-value"}}]}""", "SecretDetected")]
    public async Task Validate_rejects_invalid_input_without_printing_values(string? config, string issue)
    {
        if (config is not null) WriteConfig(config);
        foreach (var asJson in new[] { true, false })
        {
            var (code, stdout, stderr) = await RunAsync(["validate", _workspace.FullName], asJson);
            Assert.Equal(CliExitCodes.Error, code);
            Assert.Contains(issue, asJson ? stdout : stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("private-value", stdout + stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Validate_rejects_unknown_nested_fields_without_changing_workspace_loading()
    {
        WriteConfig("""{"agentDefaults":{"codex":{"modle":"private-value"}}}""");
        var (code, stdout, stderr) = await RunAsync(["validate", _workspace.FullName], false);
        Assert.Equal(CliExitCodes.Error, code);
        Assert.Empty(stdout);
        Assert.Contains("InvalidJson", stderr, StringComparison.Ordinal);
        var loader = new TeamConfigService(new InMemorySettingsStore());
        Assert.True(loader.LoadFromRoot(_workspace.FullName).IsValid);
    }

    private string WriteConfig(string json)
    {
        var path = Path.Combine(_workspace.CreateSubdirectory(".octopus").FullName, "team.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string[] args, bool json)
    {
        var options = new CliGlobalOptions(json, false, null, null, args);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await TeamCommands.RunTeamCoreAsync(
            new CliOutput(options, stdout, stderr),
            _ => throw new InvalidOperationException("Offline validation must not access the relay."),
            args, null, TestContext.Current.CancellationToken);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
