using System.Globalization;
using System.Text;

namespace Octopus.Platform;

/// <summary>Snapshot entry describing one recent helper command started through <see cref="ProcessRunner"/>.</summary>
public sealed record ProcessLaunchEntry(
    DateTimeOffset TimestampUtc,
    int Pid,
    string Program,
    string Summary);

/// <summary>
/// Bounded in-memory ring buffer of recent helper commands started by <see cref="ProcessRunner"/>.
/// Used for post-signal diagnostics (such as unexpected <c>SIGHUP</c> on macOS) without leaking user paths,
/// URLs, credentials, or arbitrary command arguments into logs.
/// </summary>
public static class ProcessLaunchLog
{
    internal const int Capacity = 32;
    private const int MaxGitArgsInSummary = 16;

    private static readonly Lock Gate = new();
    private static readonly ProcessLaunchEntry?[] Ring = new ProcessLaunchEntry?[Capacity];
    private static int s_nextIndex;
    private static int s_count;

    private static readonly HashSet<string> GitOptionsTakingValue = new(StringComparer.Ordinal)
    {
        "-C",
        "-c",
        "--git-dir",
        "--work-tree",
        "--exec-path",
        "--namespace",
        "--super-prefix",
        "--config-env",
        "--upload-pack",
        "--receive-pack",
        "-n",
        "-m",
        "-F",
        "-o",
        "--format",
        "--pretty",
        "--decorate",
        "--sort",
        "--max-count",
        "--since",
        "--until",
        "--author",
        "--grep",
        "-S",
        "-G",
    };

    /// <summary>Records a started helper command with sanitized summary metadata. Never throws.</summary>
    public static void Record(int pid, string fileName, IReadOnlyList<string> arguments, DateTimeOffset? now = null)
    {
        try
        {
            var program = NormalizeProgramName(fileName);
            var summary = FormatCommandSummary(program, arguments);
            var entry = new ProcessLaunchEntry(now ?? DateTimeOffset.UtcNow, pid, program, summary);
            lock (Gate)
            {
                Ring[s_nextIndex] = entry;
                s_nextIndex = (s_nextIndex + 1) % Capacity;
                if (s_count < Capacity)
                {
                    s_count++;
                }
            }
        }
        catch
        {
            // Diagnostics must never interfere with process execution.
        }
    }

    /// <summary>Returns recent entries ordered from oldest to newest.</summary>
    public static IReadOnlyList<ProcessLaunchEntry> Snapshot(int maxCount = Capacity)
    {
        lock (Gate)
        {
            if (s_count == 0 || maxCount <= 0)
            {
                return [];
            }

            var take = Math.Min(s_count, maxCount);
            var result = new List<ProcessLaunchEntry>(take);
            var start = (s_nextIndex - take + Capacity) % Capacity;
            for (var i = 0; i < take; i++)
            {
                if (Ring[(start + i) % Capacity] is { } item)
                {
                    result.Add(item);
                }
            }
            return result;
        }
    }

    /// <summary>Formats recent helper command launches as a multi-line diagnostic block.</summary>
    public static string FormatRecentLaunches(int maxCount = 12)
    {
        var entries = Snapshot(maxCount);
        if (entries.Count == 0)
        {
            return "  (none)";
        }

        var sb = new StringBuilder(entries.Count * 64);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            sb.Append("  ")
                .Append(e.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture))
                .Append(" pid=")
                .Append(e.Pid.ToString(CultureInfo.InvariantCulture))
                .Append(' ')
                .Append(e.Summary);
            if (i + 1 < entries.Count)
            {
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    /// <summary>Formats a sanitized command summary: sanitized flags/subcommand for git, program + arg count for others.</summary>
    public static string FormatCommandSummary(string fileName, IReadOnlyList<string> arguments)
    {
        var program = NormalizeProgramName(fileName);
        var argCount = arguments?.Count ?? 0;
        if (!IsGitProgram(program))
        {
            return FormattableString.Invariant($"{program} (args={argCount})");
        }

        if (argCount == 0)
        {
            return "git";
        }

        var tokens = new List<string>(Math.Min(argCount, MaxGitArgsInSummary) + 1) { "git" };
        var seenSubcommand = false;
        var expectOptionValue = false;
        var limit = Math.Min(argCount, MaxGitArgsInSummary);

        for (var i = 0; i < limit; i++)
        {
            var arg = arguments![i] ?? string.Empty;
            if (expectOptionValue)
            {
                tokens.Add("<redacted>");
                expectOptionValue = false;
                continue;
            }

            if (arg == "--")
            {
                tokens.Add("--");
                if (i + 1 < argCount)
                {
                    tokens.Add(FormattableString.Invariant($"<{argCount - i - 1} arg(s)>"));
                }
                break;
            }

            if (arg.StartsWith('-'))
            {
                var eqIndex = arg.IndexOf('=');
                if (eqIndex > 0)
                {
                    var optName = arg[..eqIndex];
                    tokens.Add($"{SanitizeOptionToken(optName)}=<redacted>");
                }
                else
                {
                    tokens.Add(SanitizeOptionToken(arg));
                    if (GitOptionsTakingValue.Contains(arg))
                    {
                        expectOptionValue = true;
                    }
                }
                continue;
            }

            if (!seenSubcommand && IsSafeGitSubcommandToken(arg))
            {
                tokens.Add(arg);
                seenSubcommand = true;
                continue;
            }

            tokens.Add("<arg>");
        }

        if (argCount > MaxGitArgsInSummary)
        {
            tokens.Add(FormattableString.Invariant($"...(+{argCount - MaxGitArgsInSummary})"));
        }

        return string.Join(' ', tokens);
    }

    internal static void ClearForTests()
    {
        lock (Gate)
        {
            Array.Clear(Ring);
            s_nextIndex = 0;
            s_count = 0;
        }
    }

    private static string NormalizeProgramName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "unknown";
        }

        var trimmed = fileName.Trim();
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static bool IsGitProgram(string program) =>
        string.Equals(program, "git", StringComparison.OrdinalIgnoreCase)
        || string.Equals(program, "git.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeGitSubcommandToken(string token)
    {
        if (token.Length is 0 or > 40)
        {
            return false;
        }

        foreach (var ch in token)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }
        return true;
    }

    private static string SanitizeOptionToken(string option)
    {
        if (option.Length > 48)
        {
            return option[..48];
        }

        foreach (var ch in option)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                return "<flag>";
            }
        }
        return option;
    }
}
