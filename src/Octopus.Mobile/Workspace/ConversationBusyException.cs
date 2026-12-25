namespace Octopus.Mobile.Workspace;

/// <summary>The computer itself is using the conversation right now; it can be opened once the running turn ends.</summary>
public sealed class ConversationBusyException(string message, Exception? innerException = null) : IOException(message, innerException)
{
    /// <summary>How long to wait before asking for the conversation again.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
}
