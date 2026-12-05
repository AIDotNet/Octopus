namespace Octopus.App.Services;

/// <summary>Light background trim: clears render caches and detaches off-screen views.</summary>
internal sealed record class LightTrimStage;

/// <summary>Deep background trim: also releases clean file tabs, runs GC, and hints the OS allocator.</summary>
internal sealed record class DeepTrimStage;

/// <summary>
/// Discriminated pending-trim stage. <see langword="null"/> means no trim is scheduled.
/// The compiler enforces exhaustiveness on every switch over this union.
/// </summary>
internal union TrimStage(LightTrimStage, DeepTrimStage);
