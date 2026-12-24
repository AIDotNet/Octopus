namespace Octopus.Mobile.Files;

/// <summary>A file or folder in the list.</summary>
public partial class FileRowView
{
    /// <summary>One download at a time: the page has one running.</summary>
    public bool IsDownloading { get; set; }
}
