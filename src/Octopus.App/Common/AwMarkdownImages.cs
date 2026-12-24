using System.Runtime.CompilerServices;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Images;

namespace Octopus.App.Common;

/// <summary>
/// Local pictures in Markdown. StreamMark reads no file unless it is below an allowed folder, so views of local
/// content register the folder they belong to. The temp folders are always allowed: agents put screenshots there.
/// </summary>
public static class AwMarkdownImages
{
    private static readonly Lock Gate = new();
    private static readonly ConditionalWeakTable<MarkdownServices, MarkdownServices> RemoteServices = new();

    /// <summary>The pipeline of every view that shows content written on this machine.</summary>
    public static ImagePipeline Local { get; } = new(new ImagePipelineOptions
    {
        Policy = ImagePolicy.Default with { AllowedFileRoots = [Path.GetTempPath(), "/tmp"] },
    });

    /// <summary>
    /// Allows pictures below <paramref name="directory"/> and returns it, to be used as the base of relative addresses.
    /// </summary>
    public static string? AllowDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
        {
            return null;
        }

        lock (Gate)
        {
            var roots = Local.Policy.AllowedFileRoots;
            if (!roots.Contains(directory, StringComparer.Ordinal))
            {
                Local.Policy = Local.Policy with { AllowedFileRoots = [.. roots, directory] };
            }
        }

        return directory;
    }

    /// <summary>
    /// The same services without access to local files: a path written on another host must never show the file
    /// that happens to have that path here.
    /// </summary>
    public static MarkdownServices ForRemoteContent(MarkdownServices services) =>
        RemoteServices.GetValue(services, static source => new MarkdownServices
        {
            Plugins = source.Plugins,
            Math = source.Math,
            Highlighter = source.Highlighter,
            Diagrams = source.Diagrams,
            HtmlColors = source.HtmlColors,
            Links = source.Links,
            Sources = source.Sources,
            ContextMenu = source.ContextMenu,
            MenuText = source.MenuText,
            CodeBlocks = source.CodeBlocks,
            Images = MarkdownServices.Default.Images,
        });
}
