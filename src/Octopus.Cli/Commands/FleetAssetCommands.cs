using Octopus.Core.Fleet;

namespace Octopus.Cli.Commands;

internal static class FleetAssetCommands
{
    public static async Task<int> RunAsync(CliContext ctx, string[] args, CancellationToken ct)
    {
        string? target = null, preview = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--preview" && i + 1 < args.Length)
            {
                preview = args[++i];
            }
            else
            {
                target ??= args[i];
            }
        }

        if (args is not ["check", ..] || target is null)
        {
            ctx.Output.Error("Usage: octopus assets check <asset.json|folder> [--preview <file.png>]");
            return CliExitCodes.Usage;
        }

        var path = Directory.Exists(target) ? Path.Combine(target, FleetAssetCatalog.FileName) : target;
        var result = await FleetAssetReader.ReadAsync(path, ct).ConfigureAwait(false);
        foreach (var error in result.Errors)
        {
            ctx.Output.Error(error.ToString());
        }

        if (!result.IsValid)
        {
            return CliExitCodes.Error;
        }

        if (preview is not null)
        {
            await File.WriteAllBytesAsync(preview, FleetPreview.Png(result.Asset!), ct).ConfigureAwait(false);
        }

        ctx.Output.Ok(preview is null ? $"{result.Asset!.Id} is valid." : $"{result.Asset!.Id} is valid. Preview: {Path.GetFullPath(preview)}");
        return CliExitCodes.Success;
    }
}
