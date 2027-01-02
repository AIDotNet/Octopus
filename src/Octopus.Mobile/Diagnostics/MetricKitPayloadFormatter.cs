using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Octopus.Mobile.Diagnostics;

/// <summary>
/// Parses Apple MetricKit <c>MXDiagnosticPayload</c> JSON into a compact, human-readable summary placed at the top of
/// the report (so clipboard summaries never lose exception metadata or top stack frames to truncation), followed by a
/// minified copy of the full payload JSON.
/// </summary>
public static class MetricKitPayloadFormatter
{
    private const int MaxFramesPerStack = 48;
    private const int MaxRawJsonChars = 64_000;

    public sealed record FormattedPayload(string Summary, string Details);

    public static FormattedPayload Format(string? rawJson, int crashCount, int hangCount)
    {
        var fallbackSummary = string.Create(
            CultureInfo.InvariantCulture,
            $"Apple MetricKit payload (crashes={crashCount}, hangs={hangCount})");
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new FormattedPayload(fallbackSummary, string.Empty);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new FormattedPayload(fallbackSummary, TruncateRaw(rawJson));
            }

            var sb = new StringBuilder(2048);
            string? headline = null;

            if (root.TryGetProperty("crashDiagnostics", out var crashes) && crashes.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var crash in crashes.EnumerateArray())
                {
                    index++;
                    var summary = AppendDiagnosticEntry(sb, crash, "Crash", index);
                    headline ??= summary;
                }
            }

            if (root.TryGetProperty("hangDiagnostics", out var hangs) && hangs.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var hang in hangs.EnumerateArray())
                {
                    index++;
                    var summary = AppendDiagnosticEntry(sb, hang, "Hang", index);
                    headline ??= summary;
                }
            }

            var minified = MinifyJson(root);
            if (sb.Length > 0)
            {
                sb.AppendLine("--- Raw MetricKit Payload (compact JSON) ---");
            }
            sb.Append(TruncateRaw(minified));

            var finalSummary = !string.IsNullOrWhiteSpace(headline)
                ? $"{headline} (crashes={crashCount}, hangs={hangCount})"
                : fallbackSummary;
            return new FormattedPayload(finalSummary, sb.ToString());
        }
        catch (JsonException)
        {
            return new FormattedPayload(fallbackSummary, TruncateRaw(rawJson));
        }
    }

    private static string? AppendDiagnosticEntry(StringBuilder sb, JsonElement entry, string kind, int index)
    {
        sb.Append("--- ").Append(kind).Append(" #").Append(index.ToString(CultureInfo.InvariantCulture)).AppendLine(" ---");

        string? signal = null;
        string? excType = null;
        string? excCode = null;
        string? termination = null;
        string? vmRegion = null;
        string? hangDuration = null;
        string? osVersion = null;
        string? appBuild = null;

        if (entry.TryGetProperty("diagnosticMetaData", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            signal = ReadScalar(meta, "signal");
            excType = ReadScalar(meta, "exceptionType");
            excCode = ReadScalar(meta, "exceptionCode");
            termination = ReadScalar(meta, "terminationReason");
            vmRegion = ReadScalar(meta, "virtualMemoryRegionInfo");
            hangDuration = ReadScalar(meta, "hangDuration");
            osVersion = ReadScalar(meta, "osVersion");
            appBuild = ReadScalar(meta, "appBuildVersion");
        }

        // MetricKit also places hangDuration at the diagnostic root in some OS versions.
        hangDuration ??= ReadScalar(entry, "hangDuration");

        var metaParts = new List<string>(6);
        if (signal is not null) metaParts.Add($"Signal={FormatSignal(signal)}");
        if (excType is not null) metaParts.Add($"ExceptionType={excType}");
        if (excCode is not null) metaParts.Add($"ExceptionCode={excCode}");
        if (hangDuration is not null) metaParts.Add($"Duration={hangDuration}");
        if (osVersion is not null) metaParts.Add($"OS={osVersion}");
        if (appBuild is not null) metaParts.Add($"Build={appBuild}");
        if (metaParts.Count > 0)
        {
            sb.AppendLine(string.Join(" | ", metaParts));
        }

        if (!string.IsNullOrWhiteSpace(termination))
        {
            sb.Append("TerminationReason: ").AppendLine(SingleLine(termination, 300));
        }
        if (!string.IsNullOrWhiteSpace(vmRegion))
        {
            sb.Append("VirtualMemoryRegionInfo: ").AppendLine(SingleLine(vmRegion, 240));
        }

        if (entry.TryGetProperty("callStackTree", out var tree)
            && tree.ValueKind == JsonValueKind.Object
            && tree.TryGetProperty("callStacks", out var stacks)
            && stacks.ValueKind == JsonValueKind.Array)
        {
            JsonElement? chosen = null;
            var attributed = false;
            foreach (var stack in stacks.EnumerateArray())
            {
                if (chosen is null) chosen = stack;
                if (stack.TryGetProperty("threadAttributed", out var attr) && attr.ValueKind == JsonValueKind.True)
                {
                    chosen = stack;
                    attributed = true;
                    break;
                }
            }

            if (chosen is { } target
                && target.TryGetProperty("callStackRootFrames", out var roots)
                && roots.ValueKind == JsonValueKind.Array
                && roots.GetArrayLength() > 0)
            {
                var frames = ExtractPrimaryChain(roots[0]);
                if (frames.Count > 1 && IsEntryBinary(frames[0].BinaryName) && !IsEntryBinary(frames[^1].BinaryName))
                {
                    frames.Reverse();
                }

                sb.Append(attributed ? "Attributed Thread" : "Thread")
                  .Append(" Stack (")
                  .Append(frames.Count.ToString(CultureInfo.InvariantCulture))
                  .AppendLine(" frames):");

                var count = Math.Min(frames.Count, MaxFramesPerStack);
                for (var i = 0; i < count; i++)
                {
                    var f = frames[i];
                    sb.Append("  #")
                      .Append(i.ToString("00", CultureInfo.InvariantCulture))
                      .Append(' ')
                      .Append(string.IsNullOrWhiteSpace(f.BinaryName) ? "?" : f.BinaryName);
                    if (f.Offset is { } off)
                    {
                        sb.Append(" +0x").Append(off.ToString("x", CultureInfo.InvariantCulture));
                    }
                    if (!string.IsNullOrWhiteSpace(f.BinaryUuid))
                    {
                        sb.Append(" [").Append(f.BinaryUuid).Append(']');
                    }
                    sb.AppendLine();
                }

                if (frames.Count > count)
                {
                    sb.Append("  … (")
                      .Append((frames.Count - count).ToString(CultureInfo.InvariantCulture))
                      .AppendLine(" more frames)");
                }
            }
        }

        sb.AppendLine();

        var headlineParts = new List<string>(4);
        if (signal is not null) headlineParts.Add($"signal={FormatSignal(signal)}");
        if (excType is not null) headlineParts.Add($"excType={excType}");
        if (excCode is not null) headlineParts.Add($"code={excCode}");
        if (hangDuration is not null) headlineParts.Add($"duration={hangDuration}");
        if (!string.IsNullOrWhiteSpace(termination)) headlineParts.Add(SingleLine(termination, 120));

        return headlineParts.Count > 0 ? $"iOS {kind} {string.Join(", ", headlineParts)}" : null;
    }

    private static List<StackFrameInfo> ExtractPrimaryChain(JsonElement rootFrame)
    {
        var chain = new List<StackFrameInfo>(32);
        var current = rootFrame;
        // Guard against malformed cyclic/deep payloads.
        for (var depth = 0; depth < 256 && current.ValueKind == JsonValueKind.Object; depth++)
        {
            var binaryName = ReadScalar(current, "binaryName");
            var binaryUuid = ReadScalar(current, "binaryUUID");
            long? offset = current.TryGetProperty("offsetIntoBinaryTextSegment", out var offEl) && offEl.TryGetInt64(out var parsedOff)
                ? parsedOff
                : null;
            chain.Add(new StackFrameInfo(binaryName, binaryUuid, offset));

            if (!current.TryGetProperty("subFrames", out var subs)
                || subs.ValueKind != JsonValueKind.Array
                || subs.GetArrayLength() == 0)
            {
                break;
            }

            // Pick the heaviest sub-frame (or first when sampleCounts match).
            var next = subs[0];
            var bestSamples = ReadInt64(next, "sampleCount");
            for (var i = 1; i < subs.GetArrayLength(); i++)
            {
                var candidate = subs[i];
                var samples = ReadInt64(candidate, "sampleCount");
                if (samples > bestSamples)
                {
                    bestSamples = samples;
                    next = candidate;
                }
            }
            current = next;
        }
        return chain;
    }

    private static bool IsEntryBinary(string? binaryName) =>
        string.Equals(binaryName, "dyld", StringComparison.OrdinalIgnoreCase)
        || string.Equals(binaryName, "libsystem_pthread.dylib", StringComparison.OrdinalIgnoreCase);

    private static string FormatSignal(string signal) => signal switch
    {
        "4" => "4 (SIGILL)",
        "5" => "5 (SIGTRAP)",
        "6" => "6 (SIGABRT)",
        "7" => "7 (SIGEMT)",
        "8" => "8 (SIGFPE)",
        "9" => "9 (SIGKILL)",
        "10" => "10 (SIGBUS)",
        "11" => "11 (SIGSEGV)",
        "12" => "12 (SIGSYS)",
        _ => signal,
    };

    private static string? ReadScalar(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static long ReadInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.TryGetInt64(out var val) ? val : 0;

    private static string SingleLine(string text, int maxLen)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "…";
    }

    private static string MinifyJson(JsonElement root)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            root.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string TruncateRaw(string raw) =>
        raw.Length <= MaxRawJsonChars ? raw : raw[..MaxRawJsonChars] + "\n… (truncated)";

    private readonly record struct StackFrameInfo(string? BinaryName, string? BinaryUuid, long? Offset);
}
