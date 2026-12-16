using System.Text;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.App.Files.Code;
using Octopus.App.Plugins;
using Octopus.App.Services;
using TKCode.Arc;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Lsp;

/// <summary>
/// Wires cross-file LSP navigation (<c>OpenCodeEditor</c>), multi-file workspace edits (<c>ApplyWorkspaceEdit</c>),
/// and CodeLens / code-action commands (<c>ExecuteCommand</c>) onto a <see cref="CodeEditor"/>.
/// </summary>
internal static class CodeEditorActionHostFactory
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void Attach(CodeEditor editor, Func<CodeViewerModel?> getModel)
    {
        CodeEditorInterop.AttachActionHost(
            editor,
            openCodeEditor: (uri, selection, _) => HandleOpenCodeEditorAsync(getModel(), uri, selection),
            applyWorkspaceEdit: entries => HandleApplyWorkspaceEditAsync(getModel(), entries),
            executeCommand: (id, _) => HandleExecuteCommandAsync(editor, id));
    }

    internal static async Task<bool> HandleOpenCodeEditorAsync(CodeViewerModel? currentModel, Uri resource, TextRange? selection)
    {
        if (resource is null) return false;
        if (AppHost.Services.GetService(typeof(IItemOpener)) is not IItemOpener opener) return false;

        int? line = selection is { } s ? s.StartLineNumber : null;
        int? col = selection is { } s2 ? s2.StartColumn : null;
        int? len = selection is { } s3 && s3.StartLineNumber == s3.EndLineNumber && s3.EndColumn > s3.StartColumn
            ? s3.EndColumn - s3.StartColumn
            : null;

        if (currentModel?.RemoteCopy is { MachineId: { Length: > 0 } hostId })
        {
            var remotePath = ExtractRemotePathFromUri(resource);
            if (string.IsNullOrWhiteSpace(remotePath)) return false;
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await opener.OpenRemoteFileAsync(remotePath, line, col, hostId: hostId, preferWebPreviewForHtml: false);
                return true;
            });
        }

        if (!resource.IsFile) return false;
        var localPath = resource.LocalPath;
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) return false;

        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            opener.OpenFile(localPath, line, col, len);
            return true;
        });
    }

    internal static async Task<bool> HandleApplyWorkspaceEditAsync(
        CodeViewerModel? currentModel,
        IReadOnlyList<CodeEditorInterop.WorkspaceTextEditEntry> entries)
    {
        if (entries.Count == 0) return false;

        // Remote edits are restricted to the open editor model for now unless local files match.
        if (currentModel?.RemoteCopy is not null)
        {
            return false;
        }

        var byPath = new Dictionary<string, List<CodeEditorInterop.WorkspaceTextEditEntry>>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!entry.Resource.IsFile) continue;
            var path = Path.GetFullPath(entry.Resource.LocalPath);
            if (!byPath.TryGetValue(path, out var list))
            {
                byPath[path] = list = [];
            }
            list.Add(entry);
        }

        if (byPath.Count == 0) return false;

        var editorService = AppHost.Services.GetService(typeof(PluginTextEditorService)) as PluginTextEditorService;
        var appliedAny = false;

        foreach (var (filePath, fileEdits) in byPath)
        {
            // If the file is currently open in a CodeEditor, apply through the live buffer to preserve undo history.
            if (editorService is not null)
            {
                var pluginEdits = fileEdits
                    .Select(static e => new PluginTextEdit(e.Range, e.Text))
                    .ToList();
                if (await editorService.TryApplyDirectEditsForPathAsync(filePath, pluginEdits))
                {
                    appliedAny = true;
                    continue;
                }
            }

            if (!File.Exists(filePath)) continue;
            var original = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);
            var updated = ApplyTextEdits(original, fileEdits);
            if (!string.Equals(original, updated, StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(filePath, updated, Utf8NoBom).ConfigureAwait(false);
                appliedAny = true;
            }
        }

        return appliedAny;
    }

    private static Task HandleExecuteCommandAsync(CodeEditor editor, string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId)) return Task.CompletedTask;
        if (string.Equals(commandId, "editor.action.showReferences", StringComparison.Ordinal))
        {
            return Dispatcher.UIThread.InvokeAsync(() => CodeEditorInterop.RunAction(editor, CodeEditorInterop.ActionGoToReferences)).GetTask();
        }
        return Dispatcher.UIThread.InvokeAsync(() => CodeEditorInterop.RunAction(editor, commandId)).GetTask();
    }

    internal static string ApplyTextEdits(string text, IReadOnlyList<CodeEditorInterop.WorkspaceTextEditEntry> edits)
    {
        if (edits.Count == 0) return text;
        var lineStarts = ComputeLineStarts(text);
        List<(int Start, int End, int Order, string Text)> ordered = [with(capacity: edits.Count)];
        for (var i = 0; i < edits.Count; i++)
        {
            var e = edits[i];
            var start = OffsetOf(text, lineStarts, e.Range.StartLineNumber, e.Range.StartColumn);
            var end = OffsetOf(text, lineStarts, e.Range.EndLineNumber, e.Range.EndColumn);
            if (start > end) (start, end) = (end, start);
            if (start < 0 || end > text.Length) continue;
            ordered.Add((start, end, i, e.Text));
        }
        if (ordered.Count == 0) return text;

        ordered.Sort(static (a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            if (cmp != 0) return cmp;
            cmp = a.End.CompareTo(b.End);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        // Pre-compute final length in one pass so the StringBuilder never reallocates while splicing.
        var estimatedLength = text.Length;
        var previewCursor = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var (start, end, _, replacement) = ordered[i];
            if (start < previewCursor) continue;
            estimatedLength += (replacement?.Length ?? 0) - (end - start);
            previewCursor = end;
        }

        var sb = new StringBuilder(Math.Max(0, estimatedLength));
        var pos = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var (start, end, _, replacement) = ordered[i];
            if (start < pos) continue;
            if (start > pos)
            {
                sb.Append(text, pos, start - pos);
            }
            if (!string.IsNullOrEmpty(replacement))
            {
                sb.Append(replacement);
            }
            pos = end;
        }
        if (pos < text.Length)
        {
            sb.Append(text, pos, text.Length - pos);
        }
        return sb.ToString();
    }

    private static List<int> ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') starts.Add(i + 1);
        }
        return starts;
    }

    private static int OffsetOf(string text, List<int> lineStarts, int line1, int col1)
    {
        var lineIndex = Math.Clamp(line1 - 1, 0, lineStarts.Count - 1);
        var lineStart = lineStarts[lineIndex];
        var lineEnd = lineIndex + 1 < lineStarts.Count ? lineStarts[lineIndex + 1] - 1 : text.Length;
        if (lineEnd > lineStart && text[lineEnd - 1] == '\r') lineEnd--;
        var colOffset = Math.Max(0, col1 - 1);
        return Math.Min(lineStart + colOffset, lineEnd);
    }

    internal static string? ExtractPathFromUri(Uri uri)
    {
        if (uri.IsFile) return uri.LocalPath;
        return Uri.UnescapeDataString(uri.AbsolutePath);
    }

    internal static string? ExtractRemotePathFromUri(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (uri.IsFile && path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
        {
            return path[1..];
        }
        return path;
    }
}
