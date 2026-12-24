using System.Text.Json.Nodes;
using Octopus.Core.Fleet;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessCollabHandler
{
    /// <summary>Lets an agent that draws a look for the fleet workbench see its mistakes and the result.</summary>
    private static async Task<JsonObject> HandleCheckFleetAssetAsync(JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (Str(arguments, "path") is not { } path || !Path.IsPathFullyQualified(path))
        {
            return Error("path must be the absolute path of an asset.json file or of its folder.");
        }

        if (Directory.Exists(path)) path = Path.Combine(path, FleetAssetCatalog.FileName);
        var result = await FleetAssetReader.ReadAsync(path, cancellationToken).ConfigureAwait(false);
        var errors = new JsonArray();
        foreach (var error in result.Errors) errors.Add((JsonNode)error.ToString());
        if (result.Asset is { } named && Path.GetFileName(Path.GetDirectoryName(path)) is { } folder && named.Id != folder)
        {
            errors.Add((JsonNode)$"id: must match the folder name \"{folder}\"");
        }

        var payload = new JsonObject { ["valid"] = errors.Count == 0, ["errors"] = errors };
        if (result.IsValid)
        {
            try
            {
                var pictures = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "octopus-fleet-preview"));
                var picture = Path.Combine(pictures.FullName, result.Asset!.Id + ".png");
                await File.WriteAllBytesAsync(picture, FleetPreview.Png(result.Asset), cancellationToken).ConfigureAwait(false);
                payload["preview_path"] = picture;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                payload["preview_error"] = e.Message;
            }
        }

        return Ok(payload);
    }
}
