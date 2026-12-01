namespace Octopus.Remote.Protocol;

/// <summary>Conditionally replaces one user-owned Bot file. Paths and managed configuration files are never accepted.</summary>
public sealed class WriteBotFileMessage
{
    public string BotId { get; set; } = "";
    /// <summary>Exactly <c>SOUL.md</c> or <c>MEMORY.md</c>.</summary>
    public string FileName { get; set; } = "";
    /// <summary>SHA-256 of the UTF-8 bytes originally read; a missing file has the hash of an empty byte array.</summary>
    public string ExpectedSha256 { get; set; } = "";
    public string Content { get; set; } = "";
}

public static class BotFileLimits
{
    // A JSON-escaped UTF-8 string can be six times larger; leave room in the 1 MiB encrypted message.
    public const int MaxBytes = 128 * 1024;
}
