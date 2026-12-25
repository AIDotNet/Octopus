// Adapted from LocalGate (MIT, copyright 2026 token). See LICENSE in this directory.
namespace Octopus.Agents.Providers.Takeover.Editing;

/// <summary>Raised when an editor self-check (re-parse and compare) fails, or the document is malformed.</summary>
internal sealed class EditorException : InvalidOperationException
{
    public EditorException(string message) : base(message) { }
}
