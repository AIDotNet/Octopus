using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Security;
using Octopus.Storage;

namespace Octopus.App.Plugins;

/// <summary>
/// Implements Issue #373 pre-authorized background project creation and independent-permission Bot project binding
/// without switching active projects, sessions, or Bot mode.
/// </summary>
public sealed class PluginProjectAdminService(
    IProjectService projects,
    IBotService? bots,
    IPluginStateStore state,
    FsModule fsModule,
    IAgentCatalog agents,
    IAppPaths appPaths,
    PathComparer pathComparer)
{
    private const string LedgerFileName = "plugin-project-admin.json";
    private readonly Lock _gate = new();
    private ProjectAdminLedgerDocument? _ledger;

    private string LedgerPath => Path.Combine(appPaths.DataDirectory, LedgerFileName);

    public JsonArray GetAuthorizedRoots(PluginHost plugin)
    {
        var liveGrants = ResolveLiveGrants(plugin);
        liveGrants.Require("projectAdmin");

        var roots = CollectWritableRoots(plugin, liveGrants);
        var array = new JsonArray();
        foreach (var root in roots)
        {
            var obj = new JsonObject
            {
                ["kind"] = root.Kind,
                ["root"] = root.RealRoot,
                ["access"] = "readwrite",
            };
            array.Add((JsonNode)obj);
        }
        return array;
    }

    public JsonObject CreateProjectInAuthorizedRoot(PluginCall call)
    {
        var plugin = call.Plugin;
        var liveGrants = ResolveLiveGrants(plugin);
        liveGrants.Require("projectAdmin");

        var parentDir = call.RequiredString("parentDir").Trim();
        var relativeDir = call.RequiredString("relativeDir").Trim();
        var name = call.RequiredString("name").Trim();
        var idempotencyKey = call.RequiredString("idempotencyKey").Trim();

        if (name.Length == 0)
        {
            throw PluginApiException.Invalid("The project name is empty.");
        }
        if (idempotencyKey.Length is 0 or > 200)
        {
            throw PluginApiException.Invalid("idempotencyKey must be between 1 and 200 characters.");
        }

        var resolution = ResolveAuthorizedTarget(plugin, liveGrants, parentDir, relativeDir);
        var fingerprint = ComputeFingerprint(
            plugin.Id,
            "project",
            resolution.Root.RealRoot,
            resolution.RealParent,
            resolution.NormalizedRelativeDir,
            name);

        lock (_gate)
        {
            var doc = LoadLedgerLocked();
            var entry = FindEntryLocked(doc, plugin.Id, "project", idempotencyKey);
            if (entry is not null)
            {
                if (!string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new PluginApiException("IdempotencyConflict", $"Idempotency key \"{idempotencyKey}\" was already used with different parameters.");
                }

                var existingProject = !string.IsNullOrWhiteSpace(entry.ProjectId)
                    ? projects.Projects.FirstOrDefault(p => string.Equals(p.Id, entry.ProjectId, StringComparison.Ordinal))
                    : null;
                if (existingProject is not null && pathComparer.Equals(existingProject.Path, resolution.TargetRealPath))
                {
                    return BuildProjectResult(existingProject.Id, existingProject.Path, existingProject.Name, entry.Created);
                }

                EnsureNoProjectConflicts(resolution.TargetRealPath, name);
                EnsureTargetDirectoryCreatedWithoutSymlinkEscape(resolution);

                var recreated = projects.AddProject(resolution.TargetRealPath, name, sshHost: null, activate: false);
                entry.ProjectId = recreated.Id;
                entry.Path = recreated.Path;
                entry.Name = recreated.Name;
                SaveLedgerLocked(doc);
                return BuildProjectResult(recreated.Id, recreated.Path, recreated.Name, entry.Created);
            }

            EnsureNoProjectConflicts(resolution.TargetRealPath, name);
            EnsureTargetDirectoryCreatedWithoutSymlinkEscape(resolution);

            var project = projects.AddProject(resolution.TargetRealPath, name, sshHost: null, activate: false);
            doc.Entries.Add(new ProjectAdminLedgerEntry
            {
                PluginId = plugin.Id,
                Operation = "project",
                IdempotencyKey = idempotencyKey,
                Fingerprint = fingerprint,
                ProjectId = project.Id,
                Path = project.Path,
                Name = project.Name,
                Created = true,
            });
            SaveLedgerLocked(doc);
            return BuildProjectResult(project.Id, project.Path, project.Name, created: true);
        }
    }

    public JsonArray GetBotTemplates(PluginHost plugin)
    {
        var liveGrants = ResolveLiveGrants(plugin);
        liveGrants.Require("bots");

        var isZh = CultureIsChinese();
        var list = new JsonArray();
        foreach (var template in BotCatalog.Templates)
        {
            list.Add((JsonNode)new JsonObject
            {
                ["id"] = template.Id,
                ["name"] = isZh ? template.DefaultName : template.EnglishName,
                ["englishName"] = template.EnglishName,
                ["description"] = isZh ? template.DefaultSoulZh : template.DefaultSoulEn,
                ["color"] = template.Color,
                ["icon"] = template.IconName,
            });
        }
        return list;
    }

    public JsonObject BindBotToProject(PluginCall call)
    {
        var plugin = call.Plugin;
        var liveGrants = ResolveLiveGrants(plugin);
        liveGrants.Require("projectAdmin");
        liveGrants.RequireLevel("bots", "write");

        var botService = bots ?? throw new PluginApiException("Unavailable", "Bot service is unavailable.");
        var projectId = call.RequiredString("projectId").Trim();
        var idempotencyKey = call.RequiredString("idempotencyKey").Trim();
        if (idempotencyKey.Length is 0 or > 200)
        {
            throw PluginApiException.Invalid("idempotencyKey must be between 1 and 200 characters.");
        }

        var project = projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal))
            ?? throw new PluginApiException("NotFound", $"Project \"{projectId}\" was not found.");
        if (project.RemoteHost is not null || project.SshHost is not null)
        {
            throw PluginApiException.Invalid("Only local projects can be bound via this API.");
        }

        var requestedBotId = call.String("botId")?.Trim();
        var createObj = call["create"] as JsonObject;
        if (string.IsNullOrEmpty(requestedBotId) == (createObj is null))
        {
            throw PluginApiException.Invalid("Provide either \"botId\" or \"create\", but not both.");
        }

        BotTemplateDefinition? approvedTemplate = null;
        string? createName = null;
        string? createAgentId = null;
        string? createColor = null;
        if (createObj is not null)
        {
            var templateId = createObj["templateId"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(templateId))
            {
                throw PluginApiException.Invalid("create.templateId is required.");
            }
            approvedTemplate = BotCatalog.Templates.FirstOrDefault(t => string.Equals(t.Id, templateId, StringComparison.OrdinalIgnoreCase))
                ?? throw new PluginApiException("InvalidTemplate", $"Unknown or unapproved bot template \"{templateId}\".");

            createName = createObj["name"]?.GetValue<string>()?.Trim();
            createAgentId = createObj["agentId"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(createAgentId) && agents.Find(createAgentId) is null)
            {
                throw PluginApiException.Invalid($"Unknown agent \"{createAgentId}\".");
            }
            createColor = createObj["color"]?.GetValue<string>()?.Trim();
        }

        var channelObj = call["channel"] as JsonObject;
        var channelRequest = channelObj is not null ? ParseChannelRequest(channelObj) : null;

        var fingerprint = ComputeFingerprint(
            plugin.Id,
            "botBind",
            project.Id,
            PackagePath.RealPath(project.Path),
            requestedBotId ?? "",
            approvedTemplate?.Id ?? "",
            createName ?? "",
            createAgentId ?? "",
            createColor ?? "",
            channelRequest?.BindingId ?? "",
            channelRequest?.ProviderId ?? "",
            channelRequest?.DisplayName ?? "",
            channelRequest?.AccountId ?? "",
            channelRequest?.Permission ?? "");

        lock (_gate)
        {
            var doc = LoadLedgerLocked();
            var existingEntry = FindEntryLocked(doc, plugin.Id, "botBind", idempotencyKey);
            if (existingEntry is not null)
            {
                if (!string.Equals(existingEntry.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw new PluginApiException("IdempotencyConflict", $"Idempotency key \"{idempotencyKey}\" was already used with different parameters.");
                }

                var replayedBot = !string.IsNullOrWhiteSpace(existingEntry.BotId)
                    ? FindBot(botService, existingEntry.BotId!)
                    : null;
                if (replayedBot is not null)
                {
                    return BuildBotBindResult(
                        existingEntry.BindingId!,
                        replayedBot.Id,
                        project.Id,
                        replayedBot.WorkingDirectory ?? project.Path,
                        existingEntry.ChannelBindingId,
                        existingEntry.Created);
                }
            }

            BotDefinition targetBot;
            bool createdBot;
            if (!string.IsNullOrEmpty(requestedBotId))
            {
                targetBot = FindBot(botService, requestedBotId)
                    ?? throw new PluginApiException("NotFound", $"Bot \"{requestedBotId}\" was not found.");
                EnsureBotCanBindToProject(doc, targetBot, project);
                if (string.IsNullOrWhiteSpace(targetBot.WorkingDirectory))
                {
                    botService.UpdateBotSettings(targetBot.Id, b => b.WorkingDirectory = project.Path);
                    targetBot = FindBot(botService, targetBot.Id) ?? targetBot;
                }
                createdBot = false;
            }
            else
            {
                var isZh = CultureIsChinese();
                var botName = !string.IsNullOrWhiteSpace(createName)
                    ? createName!
                    : !string.IsNullOrWhiteSpace(approvedTemplate!.DefaultName)
                        ? (isZh ? approvedTemplate.DefaultName : approvedTemplate.EnglishName)
                        : project.Name;
                var soul = isZh ? approvedTemplate!.DefaultSoulZh : approvedTemplate!.DefaultSoulEn;
                var color = !string.IsNullOrWhiteSpace(createColor) ? createColor! : approvedTemplate.Color;
                targetBot = botService.CreateBot(new NewBotRequest(
                    Name: botName,
                    AgentId: createAgentId ?? "",
                    Color: color,
                    TemplateId: approvedTemplate.Id,
                    Soul: string.IsNullOrWhiteSpace(soul) ? null : soul,
                    HostDeviceKey: "local",
                    WorkingDirectory: project.Path,
                    Activate: false,
                    LookAroundEnabled: false,
                    TidyUpMemoryEnabled: false));
                createdBot = true;
            }

            string? channelBindingId = null;
            if (channelRequest is not null)
            {
                channelBindingId = AttachOrMatchChannel(botService, targetBot.Id, channelRequest);
            }

            var bindingId = existingEntry?.BindingId ?? $"bind_{Guid.NewGuid():N}"[..17];
            if (existingEntry is null)
            {
                doc.Entries.Add(new ProjectAdminLedgerEntry
                {
                    PluginId = plugin.Id,
                    Operation = "botBind",
                    IdempotencyKey = idempotencyKey,
                    Fingerprint = fingerprint,
                    ProjectId = project.Id,
                    Path = project.Path,
                    BotId = targetBot.Id,
                    BindingId = bindingId,
                    ChannelBindingId = channelBindingId,
                    Created = createdBot,
                });
            }
            else
            {
                existingEntry.BotId = targetBot.Id;
                existingEntry.ChannelBindingId = channelBindingId;
                existingEntry.Path = project.Path;
                existingEntry.Created = createdBot;
            }
            SaveLedgerLocked(doc);

            return BuildBotBindResult(
                bindingId,
                targetBot.Id,
                project.Id,
                targetBot.WorkingDirectory ?? project.Path,
                channelBindingId,
                createdBot);
        }
    }

    private void EnsureNoProjectConflicts(string targetRealPath, string name)
    {
        foreach (var existing in projects.Projects)
        {
            if (existing.RemoteHost is not null || existing.SshHost is not null) continue;

            var existingReal = NormalizeExistingOrLexical(existing.Path);
            if (pathComparer.Equals(existingReal, targetRealPath))
            {
                throw new PluginApiException("DirectoryInUse", $"Directory \"{targetRealPath}\" is already registered as project \"{existing.Name}\".");
            }
            if (string.Equals(existing.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginApiException("NameConflict", $"A local project named \"{name}\" already exists.");
            }
        }
    }

    private void EnsureBotCanBindToProject(ProjectAdminLedgerDocument doc, BotDefinition bot, Project project)
    {
        if (string.Equals(bot.TemplateId, "octopus-default", StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginApiException("BotInUse", "The default Octopus bot cannot be reassigned to a specific project.");
        }

        var targetPath = NormalizeExistingOrLexical(project.Path);
        if (!string.IsNullOrWhiteSpace(bot.WorkingDirectory))
        {
            var currentDir = NormalizeExistingOrLexical(bot.WorkingDirectory);
            if (!pathComparer.Equals(currentDir, targetPath))
            {
                throw new PluginApiException("BotInUse", $"Bot \"{bot.Name}\" is already bound to working directory \"{bot.WorkingDirectory}\".");
            }
        }

        var boundElsewhere = doc.Entries.Any(e =>
            string.Equals(e.Operation, "botBind", StringComparison.Ordinal)
            && string.Equals(e.BotId, bot.Id, StringComparison.Ordinal)
            && !string.Equals(e.ProjectId, project.Id, StringComparison.Ordinal));
        if (boundElsewhere)
        {
            throw new PluginApiException("BotInUse", $"Bot \"{bot.Name}\" is already bound to another project.");
        }
    }

    private static string AttachOrMatchChannel(IBotService botService, string botId, ParsedChannelRequest request)
    {
        string? assignedId = null;
        botService.MutateChannels(botId, channels =>
        {
            var existing = !string.IsNullOrWhiteSpace(request.BindingId)
                ? channels.FirstOrDefault(c => string.Equals(c.Id, request.BindingId, StringComparison.Ordinal))
                : channels.FirstOrDefault(c =>
                    string.Equals(c.ProviderId, request.ProviderId, StringComparison.Ordinal)
                    && string.Equals(c.AccountId ?? "", request.AccountId ?? "", StringComparison.Ordinal));
            if (existing is not null)
            {
                assignedId = existing.Id;
                return false;
            }

            var created = new BotChannelBinding
            {
                Id = string.IsNullOrWhiteSpace(request.BindingId) ? BotChannelBinding.NewId() : request.BindingId!,
                ProviderId = request.ProviderId,
                DisplayName = request.DisplayName ?? request.ProviderId,
                AccountId = request.AccountId,
                Permission = request.Permission,
                DailyTurnLimit = request.DailyTurnLimit,
                WebhookEnabled = false,
            };
            channels.Add(created);
            assignedId = created.Id;
            return true;
        });

        return assignedId ?? throw new PluginApiException("Unavailable", $"Bot \"{botId}\" could not be updated.");
    }

    private static ParsedChannelRequest ParseChannelRequest(JsonObject channel)
    {
        var providerId = channel["providerId"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(providerId) || !providerId.Contains('/', StringComparison.Ordinal))
        {
            throw PluginApiException.Invalid("channel.providerId must be in \"<pluginId>/<channelId>\" format.");
        }

        var permissionRaw = channel["permission"]?.GetValue<string>()?.Trim();
        var permission = permissionRaw?.ToLowerInvariant() switch
        {
            null or "" or ChannelPermissions.Ask => ChannelPermissions.Ask,
            ChannelPermissions.ReadOnly => ChannelPermissions.ReadOnly,
            ChannelPermissions.Auto => throw PluginApiException.Denied("channels", canRequest: false),
            _ => throw PluginApiException.Invalid("channel.permission must be \"read_only\" or \"ask\"."),
        };

        var bindingId = channel["bindingId"]?.GetValue<string>()?.Trim();
        var displayName = channel["displayName"]?.GetValue<string>()?.Trim();
        var accountId = channel["accountId"]?.GetValue<string>()?.Trim();
        var dailyTurnLimit = channel["dailyTurnLimit"]?.GetValue<int?>() is { } limit
            ? Math.Clamp(limit, 1, 2000)
            : 200;

        return new ParsedChannelRequest(
            BindingId: string.IsNullOrWhiteSpace(bindingId) ? null : bindingId,
            ProviderId: providerId,
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName,
            AccountId: string.IsNullOrWhiteSpace(accountId) ? null : accountId,
            Permission: permission,
            DailyTurnLimit: dailyTurnLimit);
    }

    private PluginGrants ResolveLiveGrants(PluginHost plugin)
    {
        var liveRecord = state.Current.Find(plugin.Id) ?? plugin.Grants.Record;
        var builtin = plugin.Package.Source == PluginSource.Builtin;
        return new PluginGrants(plugin.Grants.Manifest, liveRecord, builtin, plugin.Package.Source);
    }

    private List<AuthorizedRoot> CollectWritableRoots(PluginHost plugin, PluginGrants liveGrants)
    {
        var candidates = new List<(string Kind, string RawPath)>();
        foreach (var pathGrant in liveGrants.Record?.PathGrants ?? [])
        {
            if (string.Equals(pathGrant.Scope, "picked", StringComparison.Ordinal)
                && pathGrant.Access == FileAccessKind.ReadWrite)
            {
                candidates.Add(("picked", pathGrant.Path));
            }
        }

        foreach (var external in liveGrants.Manifest.Permissions.FsExternal)
        {
            if (external.Access != FileAccessKind.ReadWrite || !liveGrants.IsExternalGranted(external))
            {
                continue;
            }
            if (external.Path.Contains('*', StringComparison.Ordinal) || external.Path.Contains('?', StringComparison.Ordinal))
            {
                continue;
            }
            candidates.Add(("external", ExpandHome(external.Path)));
        }

        var result = new List<AuthorizedRoot>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (kind, rawPath) in candidates)
        {
            if (!TryNormalizeRoot(rawPath, out var lexical, out var realRoot))
            {
                continue;
            }
            if (!Directory.Exists(realRoot))
            {
                continue;
            }

            var scope = new FileScope(kind == "picked" ? FileScopeKind.Picked : FileScopeKind.External, realRoot, FileAccessKind.ReadWrite);
            var decision = fsModule.CheckScopedPolicy(plugin, [scope], realRoot, FileAccessKind.ReadWrite, isDirectory: true, "projects.authorizedRoots");
            if (!decision.Allowed || !seen.Add(realRoot))
            {
                continue;
            }
            result.Add(new AuthorizedRoot(kind, lexical, realRoot, scope));
        }

        return result;
    }

    private AuthorizedTargetResolution ResolveAuthorizedTarget(PluginHost plugin, PluginGrants liveGrants, string parentDir, string relativeDir)
    {
        var parentSyntaxError = PathSyntax.Check(parentDir, OperatingSystem.IsWindows(), out var isUnc);
        if (parentSyntaxError is not null || isUnc)
        {
            throw new PluginApiException("InvalidPath", parentSyntaxError ?? "UNC parent paths are not supported.");
        }

        var roots = CollectWritableRoots(plugin, liveGrants);
        if (roots.Count == 0)
        {
            throw new PluginApiException("PermissionDenied", "No writable authorized parent directory has been granted to this plugin.")
            {
                Path = parentDir,
                Permission = "fs",
                CanRequest = true,
            };
        }

        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDir));
        var matchingRoot = roots
            .Where(r => IsInsideOrEqual(r.LexicalRoot, fullParent) || IsInsideOrEqual(r.RealRoot, NormalizeExistingOrLexical(fullParent)))
            .OrderByDescending(r => r.RealRoot.Length)
            .FirstOrDefault()
            ?? throw new PluginApiException("PermissionDenied", $"\"{parentDir}\" is not inside an authorized writable parent directory.")
            {
                Path = parentDir,
                Permission = "fs",
                CanRequest = true,
            };

        var segments = ParseRelativeSegments(relativeDir);
        if (!Directory.Exists(fullParent))
        {
            if (File.Exists(fullParent))
            {
                throw new PluginApiException("InvalidPath", $"\"{parentDir}\" is a file, not a directory.");
            }
            // If an ancestor symlink in parentDir redirects outside the authorized root, report SymlinkEscape explicitly.
            EnsureExistingPrefixInsideRoot(fullParent, matchingRoot.RealRoot);
            throw new PluginApiException("NotFound", $"Parent directory \"{parentDir}\" does not exist.");
        }

        var realParent = EnsureExistingPrefixInsideRoot(fullParent, matchingRoot.RealRoot);
        var currentPath = realParent;
        foreach (var segment in segments)
        {
            var nextPath = Path.Combine(currentPath, segment);
            if (Directory.Exists(nextPath) || IsSymbolicLink(nextPath))
            {
                EnsureDirectorySegmentSafe(nextPath, matchingRoot.RealRoot);
            }
            if (File.Exists(nextPath))
            {
                throw new PluginApiException("InvalidPath", $"\"{nextPath}\" is a file and cannot be part of relativeDir.");
            }
            currentPath = nextPath;
        }

        var targetRealPath = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(currentPath));
        if (!IsInsideOrEqual(matchingRoot.RealRoot, targetRealPath))
        {
            throw new PluginApiException("SymlinkEscape", $"Target path \"{targetRealPath}\" resolves outside authorized root \"{matchingRoot.RealRoot}\".");
        }

        var policyDecision = fsModule.CheckScopedPolicy(
            plugin,
            [matchingRoot.Scope],
            targetRealPath,
            FileAccessKind.ReadWrite,
            isDirectory: true,
            "projects.createInAuthorizedRoot");
        if (!policyDecision.Allowed)
        {
            throw new PluginApiException("PermissionDenied", policyDecision.Reason)
            {
                Path = targetRealPath,
                Permission = "fs",
                CanRequest = false,
            };
        }

        return new AuthorizedTargetResolution(matchingRoot, realParent, string.Join('/', segments), currentPath, targetRealPath);
    }

    private static void EnsureTargetDirectoryCreatedWithoutSymlinkEscape(AuthorizedTargetResolution resolution)
    {
        try
        {
            Directory.CreateDirectory(resolution.TargetLexicalPath);
            var actualReal = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(resolution.TargetLexicalPath));
            if (!IsInsideOrEqual(resolution.Root.RealRoot, actualReal))
            {
                throw new PluginApiException("SymlinkEscape", $"Created path \"{actualReal}\" escaped authorized root \"{resolution.Root.RealRoot}\".");
            }
        }
        catch (PluginApiException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PluginApiException("Io", ex.Message);
        }
    }

    private static string EnsureExistingPrefixInsideRoot(string path, string realRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var probe = full;
        while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
        {
            var next = Path.GetDirectoryName(probe);
            if (next is null || string.Equals(next, probe, StringComparison.Ordinal)) break;
            probe = next;
        }

        if (Directory.Exists(probe))
        {
            EnsureDirectorySegmentSafe(probe, realRoot);
        }

        var resolved = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(full));
        if (!IsInsideOrEqual(realRoot, resolved))
        {
            throw new PluginApiException("SymlinkEscape", $"Path \"{path}\" resolves outside authorized root \"{realRoot}\".");
        }
        return resolved;
    }

    private static void EnsureDirectorySegmentSafe(string dirPath, string realRoot)
    {
        if (TryGetLinkTarget(dirPath) is { } rawTarget)
        {
            var resolvedTarget = Path.IsPathRooted(rawTarget)
                ? rawTarget
                : Path.GetFullPath(rawTarget, Path.GetDirectoryName(dirPath) ?? realRoot);
            var realTarget = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(resolvedTarget));
            if (!IsInsideOrEqual(realRoot, realTarget))
            {
                throw new PluginApiException("SymlinkEscape", $"Symlink \"{dirPath}\" points outside authorized root \"{realRoot}\".");
            }
        }

        var realSegment = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(dirPath));
        if (!IsInsideOrEqual(realRoot, realSegment))
        {
            throw new PluginApiException("SymlinkEscape", $"Symlink \"{dirPath}\" points outside authorized root \"{realRoot}\".");
        }
    }

    private static string? TryGetLinkTarget(string path)
    {
        try
        {
            return Directory.ResolveLinkTarget(path, returnFinalTarget: false)?.FullName
                ?? new DirectoryInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return new FileInfo(path).LinkTarget;
        }
    }

    private static bool IsSymbolicLink(string path) => TryGetLinkTarget(path) is not null;

    private static IReadOnlyList<string> ParseRelativeSegments(string relativeDir)
    {
        if (relativeDir.Contains('\0', StringComparison.Ordinal))
        {
            throw new PluginApiException("InvalidPath", "relativeDir contains NUL characters.");
        }
        if (Path.IsPathRooted(relativeDir) || relativeDir.StartsWith('/') || relativeDir.StartsWith('\\') || relativeDir.StartsWith('~'))
        {
            throw new PluginApiException("InvalidPath", "relativeDir must be a relative path inside parentDir.");
        }
        if (relativeDir.Length >= 2 && char.IsLetter(relativeDir[0]) && relativeDir[1] == ':')
        {
            throw new PluginApiException("InvalidPath", "relativeDir must not contain a drive prefix.");
        }

        var trimmed = relativeDir.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
        {
            throw new PluginApiException("InvalidPath", "relativeDir must specify at least one subdirectory.");
        }

        var parts = trimmed.Split(['/', '\\']);
        var segments = new List<string>(parts.Length);
        foreach (var raw in parts)
        {
            if (string.IsNullOrEmpty(raw) || raw == "." || raw == ".." || string.Equals(raw, ".git", StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginApiException("InvalidPath", $"Invalid segment \"{raw}\" in relativeDir.");
            }
            if (raw.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new PluginApiException("InvalidPath", $"Segment \"{raw}\" contains invalid file name characters.");
            }
            segments.Add(raw);
        }

        return segments;
    }

    private static bool TryNormalizeRoot(string rawPath, out string lexicalRoot, out string realRoot)
    {
        lexicalRoot = "";
        realRoot = "";
        if (string.IsNullOrWhiteSpace(rawPath) || PathSyntax.Check(rawPath, OperatingSystem.IsWindows(), out var isUnc) is not null || isUnc)
        {
            return false;
        }
        try
        {
            lexicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            realRoot = Path.TrimEndingDirectorySeparator(PackagePath.RealPath(lexicalRoot));
            return !string.IsNullOrWhiteSpace(realRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private string NormalizeExistingOrLexical(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(PackagePath.RealPath(Path.GetFullPath(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
    }

    private static BotDefinition? FindBot(IBotService botService, string botId) =>
        botService.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));

    private static string ExpandHome(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Path.Combine(UserHome.Current.Path, path[2..]);
        }
        return path;
    }

    private static bool IsInsideOrEqual(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(root, candidate, comparison)) return true;
        if (!candidate.StartsWith(root, comparison)) return false;
        return root.Length == 0
            || root[^1] is '/' or '\\'
            || candidate[root.Length] is '/' or '\\';
    }

    private static bool CultureIsChinese() =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    private static string ComputeFingerprint(params string[] parts)
    {
        var payload = string.Join("\u001f", parts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }

    private ProjectAdminLedgerDocument LoadLedgerLocked()
    {
        if (_ledger is not null) return _ledger;
        try
        {
            if (File.Exists(LedgerPath))
            {
                var json = File.ReadAllText(LedgerPath);
                _ledger = JsonSerializer.Deserialize(json, ProjectAdminLedgerJsonContext.Default.ProjectAdminLedgerDocument)
                    ?? new ProjectAdminLedgerDocument();
                return _ledger;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Recover with an empty ledger if unreadable/corrupt; callers can re-issue with new keys.
        }
        _ledger = new ProjectAdminLedgerDocument();
        return _ledger;
    }

    private void SaveLedgerLocked(ProjectAdminLedgerDocument document)
    {
        var dir = Path.GetDirectoryName(LedgerPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var temp = $"{LedgerPath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(document, ProjectAdminLedgerJsonContext.Default.ProjectAdminLedgerDocument);
        File.WriteAllText(temp, json);
        File.Move(temp, LedgerPath, overwrite: true);
    }

    private static ProjectAdminLedgerEntry? FindEntryLocked(ProjectAdminLedgerDocument doc, string pluginId, string operation, string key) =>
        doc.Entries.FirstOrDefault(e =>
            string.Equals(e.PluginId, pluginId, StringComparison.Ordinal)
            && string.Equals(e.Operation, operation, StringComparison.Ordinal)
            && string.Equals(e.IdempotencyKey, key, StringComparison.Ordinal));

    private static JsonObject BuildProjectResult(string projectId, string path, string name, bool created) => new()
    {
        ["projectId"] = projectId,
        ["path"] = path,
        ["name"] = name,
        ["created"] = created,
    };

    private static JsonObject BuildBotBindResult(
        string bindingId,
        string botId,
        string projectId,
        string workingDirectory,
        string? channelBindingId,
        bool created)
    {
        var obj = new JsonObject
        {
            ["bindingId"] = bindingId,
            ["botId"] = botId,
            ["projectId"] = projectId,
            ["workingDirectory"] = workingDirectory,
            ["created"] = created,
        };
        if (!string.IsNullOrWhiteSpace(channelBindingId))
        {
            obj["channelBindingId"] = channelBindingId;
        }
        return obj;
    }

    private sealed record AuthorizedRoot(string Kind, string LexicalRoot, string RealRoot, FileScope Scope);

    private sealed record AuthorizedTargetResolution(
        AuthorizedRoot Root,
        string RealParent,
        string NormalizedRelativeDir,
        string TargetLexicalPath,
        string TargetRealPath);

    private sealed record ParsedChannelRequest(
        string? BindingId,
        string ProviderId,
        string? DisplayName,
        string? AccountId,
        string Permission,
        int DailyTurnLimit);
}

internal sealed class ProjectAdminLedgerDocument
{
    public List<ProjectAdminLedgerEntry> Entries { get; set; } = [];
}

internal sealed class ProjectAdminLedgerEntry
{
    public string PluginId { get; set; } = "";
    public string Operation { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string? ProjectId { get; set; }
    public string? Path { get; set; }
    public string? Name { get; set; }
    public string? BotId { get; set; }
    public string? BindingId { get; set; }
    public string? ChannelBindingId { get; set; }
    public bool Created { get; set; }
}

[JsonSerializable(typeof(ProjectAdminLedgerDocument))]
internal sealed partial class ProjectAdminLedgerJsonContext : JsonSerializerContext;
