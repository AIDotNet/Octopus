using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class FleetAssetContributionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-fleet-plugin-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Looks_need_neither_code_nor_permissions()
    {
        _ = Directory.CreateDirectory(Path.Combine(_root, "fleet", "pier"));
        File.WriteAllText(Path.Combine(_root, "fleet", "pier", "asset.json"), "{}");
        var result = Read("fleet/pier/asset.json");
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Equal("fleet/pier/asset.json", Assert.Single(result.Manifest!.Contributes.FleetAssets).Path);
        Assert.Empty(result.Manifest.Permissions.Requests);
        Assert.Contains("fleetAssets.v1", EnvModule.HostCapabilities);
    }

    [Theory]
    [InlineData("../outside/asset.json")]
    [InlineData("fleet/missing/asset.json")]
    public void Looks_outside_the_package_or_missing_ones_are_reported(string path) => Assert.NotEmpty(Read(path).Issues);

    private ManifestReadResult Read(string path) => PluginManifestReader.Parse(
        $$$"""{"schema":1,"id":"acme.harbor","name":"Harbor","version":"1.0.0","engines":{"api":0},"contributes":{"fleetAssets":[{"path":"{{{path}}}"}]}}""",
        _root,
        PluginSource.Dev);
}
