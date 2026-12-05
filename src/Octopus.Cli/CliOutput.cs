using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Octopus.Cli;

/// <summary>Unified human/JSON stdout and stderr output writer that respects --json, --quiet, and NO_COLOR.</summary>
internal sealed class CliOutput(CliGlobalOptions options)
{
    public bool IsJson => options.Json;
    public bool IsQuiet => options.Quiet;
    public bool UseColor => !options.Json
        && !Console.IsOutputRedirected
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    public void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, typeInfo));
    }

    public void Info(string message)
    {
        if (options.Json || options.Quiet) return;
        Console.WriteLine(message);
    }

    public void Ok(string message)
    {
        if (options.Json || options.Quiet) return;
        if (UseColor)
        {
            Console.WriteLine($"\x1b[32m✓\x1b[0m {message}");
        }
        else
        {
            Console.WriteLine($"[ok] {message}");
        }
    }

    public void Warn(string message)
    {
        if (options.Json) return;
        if (UseColor)
        {
            Console.Error.WriteLine($"\x1b[33m!\x1b[0m {message}");
        }
        else
        {
            Console.Error.WriteLine($"[!] {message}");
        }
    }

    public void Error(string message)
    {
        if (UseColor)
        {
            Console.Error.WriteLine($"\x1b[31merror:\x1b[0m {message}");
        }
        else
        {
            Console.Error.WriteLine($"error: {message}");
        }
    }

    public void WriteTable(string[] headers, IReadOnlyList<string[]> rows)
    {
        if (options.Json) return;
        var widths = new int[headers.Length];
        for (var i = 0; i < headers.Length; i++)
        {
            widths[i] = headers[i].Length;
        }
        foreach (var row in rows)
        {
            for (var i = 0; i < Math.Min(row.Length, widths.Length); i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        WriteRow(headers, widths, dim: false, bold: true);
        foreach (var row in rows)
        {
            WriteRow(row, widths, dim: false, bold: false);
        }
    }

    private void WriteRow(string[] cells, int[] widths, bool dim, bool bold)
    {
        if (UseColor && bold) Console.Write("\x1b[1m");
        else if (UseColor && dim) Console.Write("\x1b[2m");

        for (var i = 0; i < widths.Length; i++)
        {
            var value = i < cells.Length ? cells[i] : "";
            if (i < widths.Length - 1)
            {
                Console.Write(value.PadRight(widths[i] + 2));
            }
            else
            {
                Console.Write(value);
            }
        }

        if (UseColor && (bold || dim)) Console.Write("\x1b[0m");
        Console.WriteLine();
    }
}
