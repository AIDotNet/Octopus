using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.Files.Images;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>
/// An attachment pill shown in the composer or inside a sent user turn. An image attachment turns into a small thumbnail
/// card as soon as its thumbnail is decoded (off the UI thread); until then, and for every other kind, it is the
/// icon + name pill.
/// </summary>
public sealed class AttachmentChipViewModel : ObservableObject
{
    /// <summary>Longest side an attachment thumbnail is decoded at: a 56–64 dp card at 2× scale.</summary>
    public const int ThumbnailMaxSidePx = 128;

    /// <summary>Pictures bigger than this are not read for a thumbnail from disk (the composer never attaches more than the agent accepts).</summary>
    internal const long MaxThumbnailSourceBytes = 32L * 1024 * 1024;

    private Bitmap? _thumbnail;
    private Func<byte[]?>? _originalBytes;
    private int _previewing;

    public AttachmentChipViewModel(AcpPromptAttachment attachment, Action<AttachmentChipViewModel>? onRemove = null)
        : this(attachment, onRemove, null)
    {
    }

    private AttachmentChipViewModel(AcpPromptAttachment attachment, Action<AttachmentChipViewModel>? onRemove, Func<byte[]?>? bytes, bool spillToTemp = false)
    {
        Attachment = attachment;
        if (onRemove is not null)
        {
            CanRemove = true;
            RemoveChipCommand = new RelayCommand(() => onRemove(this));
        }
        if (!CanHaveThumbnail(attachment) && bytes is null) return;

        var source = bytes ?? (() => ReadImageBytes(attachment));
        _originalBytes = source;
        ThumbnailTask = Task.Run(() => LoadThumbnail(source, attachment, spillToTemp));
    }

    public AcpPromptAttachment Attachment { get; }

    /// <summary>Completes once the thumbnail decode has finished (with or without a picture); <see cref="Task.CompletedTask"/> for non-images.</summary>
    internal Task ThumbnailTask { get; } = Task.CompletedTask;

    /// <summary>The decoded thumbnail, or null while it is decoding, when it could not be decoded, and for every non-image attachment.</summary>
    public Bitmap? Thumbnail => _thumbnail;

    /// <summary>Show the thumbnail card instead of the icon + name pill.</summary>
    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>Show the icon + name pill: every non-image attachment, and an image whose thumbnail is not (yet) available.</summary>
    public bool ShowPlainChip => _thumbnail is null;

    /// <summary>Whether clicking the thumbnail can open the full picture.</summary>
    public bool CanPreview => _thumbnail is not null && _originalBytes is not null;

    public string Label
    {
        get
        {
            var raw = string.IsNullOrWhiteSpace(Attachment.DisplayName)
                ? Attachment.Path
                : Attachment.DisplayName;
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (Attachment.Kind is "file" or "folder" or "image" && Path.IsPathRooted(raw))
            {
                var trimmed = Path.TrimEndingDirectorySeparator(raw);
                var name = Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? raw : name;
            }
            return raw;
        }
    }
    public bool HasContext => !string.IsNullOrWhiteSpace(Attachment.TextContent);
    public string? ContextBadge => !HasContext
        ? null
        : string.IsNullOrWhiteSpace(Attachment.ContextBadge) ? "ctx" : Attachment.ContextBadge.Trim();
    public string? Tooltip
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Attachment.Path)) parts.Add(Attachment.Path);
            if (!string.IsNullOrWhiteSpace(Attachment.ContextSource)) parts.Add(Attachment.ContextSource.Trim());
            if (!string.IsNullOrWhiteSpace(Attachment.TextContent))
            {
                var preview = Attachment.TextContent.Trim();
                if (preview.Length > 400) preview = preview[..400] + "…";
                parts.Add(preview);
            }
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }
    }

    /// <summary>Tooltip of a thumbnail card: the file name first (a pasted picture has no path), then the same details as the pill.</summary>
    public string ThumbnailTooltip => Tooltip is { } details && !string.Equals(details, Label, StringComparison.Ordinal)
        ? Label + "\n" + details
        : Label;

    public LucideIconKind Icon => Attachment.Kind switch
    {
        "image" => LucideIconKind.Image,
        "folder" => LucideIconKind.Folder,
        "session" => LucideIconKind.MessageSquare,
        "agent" => LucideIconKind.Bot,
        _ => LucideIconKind.FileText,
    };
    public bool IsCollabMention => Attachment.Kind is "session" or "agent";
    public bool CanRemove { get; }
    public IRelayCommand? RemoveChipCommand { get; }

    public static AttachmentChipViewModel Removable(AcpPromptAttachment attachment, Action<AttachmentChipViewModel> onRemove) =>
        new(attachment, onRemove);

    /// <summary>A removable composer chip for a picture whose bytes the caller already holds (e.g. just uploaded to a remote host).</summary>
    public static AttachmentChipViewModel RemovableImage(AcpPromptAttachment attachment, byte[] imageBytes, Action<AttachmentChipViewModel> onRemove) =>
        new(attachment, onRemove, () => imageBytes);

    /// <summary>
    /// The chip a sent (or replayed) user message shows. The Base64 payload is dropped from the stored attachment so a long
    /// conversation does not keep every picture in memory; the thumbnail is decoded from it first, and when the picture has
    /// no file of its own it is parked in a temp file so a click can still open it full size.
    /// </summary>
    public static AttachmentChipViewModel ForSentMessage(AcpPromptAttachment attachment)
    {
        if (string.IsNullOrEmpty(attachment.Base64Data))
        {
            return new AttachmentChipViewModel(attachment);
        }
        var lightweight = new AcpPromptAttachment
        {
            Kind = attachment.Kind,
            Path = attachment.Path,
            DisplayName = attachment.DisplayName,
            MimeType = attachment.MimeType,
        };
        if (attachment.Kind != "image") return new AttachmentChipViewModel(lightweight);
        var base64 = attachment.Base64Data;
        return new AttachmentChipViewModel(lightweight, null, () => DecodeBase64(base64) ?? ReadImageBytes(lightweight), spillToTemp: true);
    }

    /// <summary>Whether an attachment is a picture that has something local to make a thumbnail from (inline data, or an existing file).</summary>
    public static bool CanHaveThumbnail(AcpPromptAttachment attachment) =>
        attachment.Kind == "image"
        && (!string.IsNullOrEmpty(attachment.Base64Data)
            || (!string.IsNullOrWhiteSpace(attachment.Path) && Path.IsPathRooted(attachment.Path)));

    /// <summary>The encoded picture behind an image attachment: its inline data, else the existing local file; null when neither is usable.</summary>
    internal static byte[]? ReadImageBytes(AcpPromptAttachment attachment)
    {
        if (attachment.Kind != "image") return null;
        if (!string.IsNullOrEmpty(attachment.Base64Data))
        {
            return DecodeBase64(attachment.Base64Data);
        }
        if (string.IsNullOrWhiteSpace(attachment.Path) || !Path.IsPathRooted(attachment.Path)) return null;
        try
        {
            var info = new FileInfo(attachment.Path);
            return info.Exists && info.Length is > 0 and <= MaxThumbnailSourceBytes ? File.ReadAllBytes(attachment.Path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[]? DecodeBase64(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }

    private void LoadThumbnail(Func<byte[]?> source, AcpPromptAttachment attachment, bool spillToTemp)
    {
        try
        {
            var bytes = source();
            if (bytes is null || bytes.Length == 0) return;
            var bitmap = ImageDecoders.DecodeThumbnail(bytes, ThumbnailMaxSidePx);
            if (bitmap is null) return;

            // A sent picture without a file of its own keeps only its bytes on disk, not in memory.
            var original = source;
            if (spillToTemp)
            {
                original = AttachmentPreviewFiles.Park(bytes, attachment.MimeType) is { } parked
                    ? () => AttachmentPreviewFiles.Read(parked)
                    : () => null;
            }
            Dispatcher.UIThread.Post(() =>
            {
                _originalBytes = original;
                _thumbnail = bitmap;
                OnPropertyChanged(nameof(Thumbnail));
                OnPropertyChanged(nameof(HasThumbnail));
                OnPropertyChanged(nameof(ShowPlainChip));
                OnPropertyChanged(nameof(CanPreview));
            }, DispatcherPriority.Background);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An unreadable or unsupported picture just stays an icon + name pill.
        }
    }

    /// <summary>Decodes the full picture for the viewer; the caller disposes it when the viewer closes. Null when it can't be read any more.</summary>
    internal async Task<ConversationOriginalImage?> LoadOriginalAsync(CancellationToken cancellationToken = default)
    {
        var read = _originalBytes;
        if (!CanPreview || read is null || Interlocked.Exchange(ref _previewing, 1) == 1) return null;
        try
        {
            var bitmap = await Task.Run(() => read() is { } bytes ? ImageDecoders.DecodeOriginal(bytes) : null, cancellationToken).ConfigureAwait(true);
            return bitmap is null ? null : new ConversationOriginalImage(bitmap, bitmap);
        }
        finally
        {
            Volatile.Write(ref _previewing, 0);
        }
    }
}

/// <summary>Temp files that let a sent message's pasted picture open full size without its bytes staying in memory.</summary>
internal static class AttachmentPreviewFiles
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);
    private static int s_pruned;

    internal static string DirectoryPath => Path.Combine(Path.GetTempPath(), "octopus-attachment-previews");

    /// <summary>Writes the picture to a fresh temp file and returns its path; null when the disk refuses.</summary>
    public static string? Park(byte[] bytes, string? mimeType)
    {
        try
        {
            var dir = DirectoryPath;
            Directory.CreateDirectory(dir);
            if (Interlocked.Exchange(ref s_pruned, 1) == 0) Prune(dir);
            var ext = mimeType switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                "image/bmp" => ".bmp",
                _ => ".png",
            };
            var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public static byte[]? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Removes parked pictures from earlier runs so pasted screenshots do not pile up in the temp folder.</summary>
    private static void Prune(string dir)
    {
        try
        {
            var cutoff = DateTime.UtcNow - MaxAge;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
