using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class PermissionRiskAndGrantsTests
{
    private static PluginManifest ParseValid(string extra)
    {
        var result = PluginManifestReader.Parse(Package.Manifest(extra: extra), null, PluginSource.File);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        return result.Manifest!;
    }

    [Fact]
    public void Manifest_risk_levels_match_documented_policy()
    {
        var manifest = ParseValid("""
            "permissions": {
              "git": "read",
              "secrets": true,
              "clipboard": ["read", "write"],
              "net": { "hosts": ["*.example.com"] },
              "fs": {
                "project": { "access": "readwrite", "exclude": ["**/secrets/**"] },
                "external": [{ "path": "~/notes/**", "access": "read", "reason": "Read notes" }],
                "agentData": [{ "agent": "claude", "include": ["projects/**/*.jsonl"], "access": "read", "reason": "Usage" }]
              }
            }
            """);

        var byKey = manifest.Permissions.Requests.ToDictionary(r => r.Key);
        Assert.Equal(PermissionRisk.Medium, byKey["git"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["secrets"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["clipboard.read"].Risk);
        Assert.Equal(PermissionRisk.Low, byKey["clipboard.write"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["net"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["fs.project"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["fs.external"].Risk);
        Assert.Equal(PermissionRisk.High, byKey["fs.agentData.claude"].Risk);
    }

    [Fact]
    public void Builtin_plugin_preserves_explicit_denial_for_legacy_denied_record()
    {
        var manifest = ParseValid("""
            "permissions": {
              "secrets": { "optional": true },
              "projects": "read",
              "net": { "hosts": ["api.example.com"], "optional": true }
            }
            """);
        var record = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.Builtin,
            Version = manifest.Version,
            Denied = ["secrets", "net"],
        };

        var grants = new PluginGrants(manifest, record, builtin: true);

        Assert.True(grants.Has("projects"));
        Assert.False(grants.Has("secrets"));
        Assert.False(grants.Has("net"));
        Assert.Empty(grants.Details("net"));
        Assert.Throws<PluginApiException>(() => grants.Require("secrets"));
    }

    [Fact]
    public void Risk_catalog_agrees_with_manifest_reader_across_declared_capabilities()
    {
        var manifest = ParseValid("""
            "unsafeEval": true,
            "permissions": {
              "git": "read",
              "projects": "read",
              "devices": "read",
              "settings": "read",
              "notifications": true,
              "theme": true,
              "workspace": "write",
              "secrets": true,
              "clipboard": ["read", "write"],
              "terminal": ["read", "write", "create"],
              "system": ["metrics", "process.signal"],
              "shell": { "open": ["example.com"] },
              "net": { "hosts": ["api.example.com"] },
              "process": { "run": ["git"], "devices": ["local"] },
              "agents": { "launch": true, "signals": { "claude": ["statusline", "prompt-submit"] }, "probes": { "codex": ["rateLimits"] } },
              "fs": {
                "project": { "access": "read" },
                "external": [{ "path": "~/notes/**", "access": "read", "reason": "Notes" }],
                "agentData": [{ "agent": "claude", "include": ["projects/**/*.jsonl"], "access": "read", "reason": "Usage" }]
              }
            }
            """);

        foreach (var req in manifest.Permissions.Requests)
        {
            var token = req.Key == "fs.project"
                ? $"fs.project:{req.Details.FirstOrDefault() ?? "read"}"
                : req.Key == "net"
                    ? $"net:{string.Join(",", req.Details)}"
                    : req.Key;
            Assert.Equal(req.Risk, PermissionRiskCatalog.RiskOfDeclaredCapability(token));
        }

        // Also check wildcard net and readwrite fs.project agree.
        var highManifest = ParseValid("""
            "permissions": {
              "net": { "hosts": ["*.example.com"] },
              "fs": { "project": { "access": "readwrite" } }
            }
            """);
        foreach (var req in highManifest.Permissions.Requests)
        {
            var token = req.Key == "fs.project" ? "fs.project:readwrite" : "net:*.example.com";
            Assert.Equal(req.Risk, PermissionRiskCatalog.RiskOfDeclaredCapability(token));
        }
    }

    [Fact]
    public void Builtin_plugin_toggle_denial_supports_per_scope_revocation_and_reenable()
    {
        var manifest = ParseValid("""
            "permissions": {
              "secrets": { "optional": true },
              "fs": {
                "project": { "access": "read" },
                "external": [
                  { "path": "~/alpha/**", "access": "read", "reason": "Alpha" },
                  { "path": "~/beta/**", "access": "read", "reason": "Beta" }
                ],
                "agentData": [
                  { "agent": "claude", "include": ["projects/**/*.jsonl"], "access": "read", "reason": "Usage" }
                ]
              }
            }
            """);

        var record = new PluginRecord { Enabled = true, Source = PluginSource.Builtin, Version = manifest.Version };
        var alphaReq = manifest.Permissions.Requests.Single(r => r.Key == "fs.external" && r.Details[0] == "~/alpha/**");
        var betaReq = manifest.Permissions.Requests.Single(r => r.Key == "fs.external" && r.Details[0] == "~/beta/**");
        var projectReq = manifest.Permissions.Requests.Single(r => r.Key == "fs.project");
        var agentReq = manifest.Permissions.Requests.Single(r => r.Key == "fs.agentData.claude");

        PluginGrants.SetGrant(record, manifest, alphaReq, granted: false, PluginSource.Builtin);
        PluginGrants.SetGrant(record, manifest, projectReq, granted: false, PluginSource.Builtin);
        PluginGrants.SetGrant(record, manifest, agentReq, granted: false, PluginSource.Builtin);

        var grants = new PluginGrants(manifest, record, builtin: true, PluginSource.Builtin);
        Assert.True(grants.IsDenied(alphaReq));
        Assert.False(grants.IsGranted(alphaReq));
        Assert.False(grants.IsExternalGranted(manifest.Permissions.FsExternal[0]));
        Assert.False(grants.IsDenied(betaReq));
        Assert.True(grants.IsGranted(betaReq));
        Assert.True(grants.IsExternalGranted(manifest.Permissions.FsExternal[1]));
        Assert.False(grants.TryGetProjectScope(manifest.Permissions.FsProject!, out _));
        Assert.False(grants.IsAgentDataGranted(manifest.Permissions.FsAgentData[0]));
        Assert.True(grants.Has("secrets"));
        Assert.DoesNotContain("fs.external", record.Denied);
        Assert.Contains("fs.project", record.Denied);

        // Re-enabling restores access cleanly.
        PluginGrants.SetGrant(record, manifest, projectReq, granted: true, PluginSource.Builtin);
        var restored = new PluginGrants(manifest, record, builtin: true, PluginSource.Builtin);
        Assert.True(restored.TryGetProjectScope(manifest.Permissions.FsProject!, out var access));
        Assert.Equal(FileAccessKind.Read, access);
        Assert.DoesNotContain("fs.project", record.Denied);
    }

    [Fact]
    public void Upgrade_consent_preserves_compatible_optional_grants_and_drops_broadened_ones()
    {
        var v1 = ParseValid("""
            "permissions": {
              "fs": {
                "project": { "access": "read", "include": ["src/**"], "exclude": ["**/secrets/**"], "optional": true }
              },
              "net": { "hosts": ["api.example.com"], "optional": true },
              "notifications": { "optional": true }
            }
            """);
        var record = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = v1.Version,
        };
        foreach (var req in v1.Permissions.Requests)
        {
            PluginGrants.SetGrant(record, v1, req, granted: true, PluginSource.File);
        }

        // v2 broadens fs.project to readwrite and adds a new host to net.hosts, while notifications stays identical.
        var v2Result = PluginManifestReader.Parse("""
            {
              "schema": 1,
              "id": "acme.sample",
              "name": "Sample",
              "version": "2.0.0",
              "engines": { "api": 0 },
              "permissions": {
                "fs": {
                  "project": { "access": "readwrite", "include": ["src/**"], "exclude": ["**/secrets/**"], "optional": true }
                },
                "net": { "hosts": ["api.example.com", "evil.example.com"], "optional": true },
                "notifications": { "optional": true }
              }
            }
            """, null, PluginSource.File);
        var v2 = v2Result.Manifest!;

        var consent = PluginGrants.PlanInstall(v2, record, isUpgrade: true, previousManifest: v1);
        Assert.Equal(["notifications"], consent.PreservedOptional.Select(r => r.Key));
        Assert.Equal(["fs.project", "net"], consent.UngrantedOptional.Select(r => r.Key));

        PluginGrants.ApplyInstallGrants(record, consent);
        record.Version = v2.Version;
        var grants = new PluginGrants(v2, record, builtin: false, PluginSource.File);
        Assert.True(grants.Has("notifications"));
        Assert.False(grants.Has("fs.project"));
        Assert.False(grants.Has("net"));
    }

    [Fact]
    public void Legacy_migration_is_idempotent_even_when_all_legacy_grants_are_invalid_or_denied()
    {
        var manifest = ParseValid("""
            "permissions": {
              "git": "read",
              "fs": {
                "external": [{ "path": "~/allowed/**", "access": "read", "reason": "Allowed" }]
              }
            }
            """);
        var record = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = manifest.Version,
            Grants = { ["git"] = "read", ["fs.external"] = "~/stale/**" },
            Denied = ["git"],
        };

        Assert.True(PluginGrants.NeedsLegacyMigration(record, manifest, PluginSource.File));
        Assert.True(PluginGrants.TryMigrateLegacyRecord(record, manifest, PluginSource.File));

        // Invalid/denied legacy grants were pruned; Denied stays intact; second call is a no-op.
        Assert.Empty(record.ScopedGrants);
        Assert.Empty(record.Grants);
        Assert.Equal(["git"], record.Denied);
        Assert.False(PluginGrants.NeedsLegacyMigration(record, manifest, PluginSource.File));
        Assert.False(PluginGrants.TryMigrateLegacyRecord(record, manifest, PluginSource.File));

        // Verify valid legacy migration is also idempotent.
        var validRecord = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = manifest.Version,
            Grants = { ["git"] = "read", ["fs.external"] = "~/allowed/**" },
        };
        Assert.True(PluginGrants.TryMigrateLegacyRecord(validRecord, manifest, PluginSource.File));
        Assert.Equal(2, validRecord.ScopedGrants.Count);
        Assert.False(PluginGrants.NeedsLegacyMigration(validRecord, manifest, PluginSource.File));
        Assert.False(PluginGrants.TryMigrateLegacyRecord(validRecord, manifest, PluginSource.File));
    }
}
