// Adapted from LocalGate (MIT, copyright 2026 token). See LICENSE in this directory.
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Octopus.Agents.Providers.Takeover.Editing;

// Use generated metadata rather than Tomlyn's reflection-based model loader for NativeAOT.
[TomlSerializable(typeof(TomlTable))]
internal partial class ClientTomlContext : TomlSerializerContext
{
}
