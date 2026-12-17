using Octopus.Platform;

namespace Octopus.App.Tests.Explorer;

/// <summary>A temporary project folder, optionally a git repository, deleted with the test.</summary>
internal sealed class ExplorerFixture : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("octopus-explorer-").FullName;

    public static string? FindGit()
    {
        IExecutableLocator locator = OperatingSystem.IsWindows()
            ? new Octopus.Platform.Windows.WindowsExecutableLocator()
            : new Octopus.Platform.Unix.UnixExecutableLocator();
        return locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
    }

    public string Write(string relative, string content = "")
    {
        var path = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Git(params string[] args) => GitAt(null, args);

    /// <summary>Runs git and gives back what it printed, trimmed.</summary>
    public string GitOutput(params string[] args)
    {
        var git = FindGit() ?? throw new InvalidOperationException("git is not installed");
        var result = new ProcessRunner().RunAsync(git, ["-C", Root, .. args]).GetAwaiter().GetResult();
        if (!result.Succeeded) throw new InvalidOperationException(result.StandardError);
        return result.StandardOutput.Trim();
    }

    public void GitAt(string? date, params string[] args)
    {
        var git = FindGit() ?? throw new InvalidOperationException("git is not installed");
        var environment = new Dictionary<string, string>();
        if (date is not null)
        {
            environment["GIT_AUTHOR_DATE"] = date;
            environment["GIT_COMMITTER_DATE"] = date;
        }
        var result = new ProcessRunner()
            .RunAsync(git, ["-C", Root, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", .. args], environment)
            .GetAwaiter().GetResult();
        if (!result.Succeeded) throw new InvalidOperationException(result.StandardError);
    }

    public void InitRepository()
    {
        Git("init", "-q");
        Git("config", "core.autocrlf", "false");
        Git("config", "user.name", "Ada Lovelace");
        Git("config", "user.email", "ada@example.com");
    }

    public void Dispose()
    {
        try
        {
            var directory = new DirectoryInfo(Root);
            if (OperatingSystem.IsWindows())
            {
                // Git creates read-only object files; Windows refuses to delete them without clearing the attribute.
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in directory.EnumerateFiles("*", options))
                {
                    if (file.IsReadOnly) file.IsReadOnly = false;
                }
            }
            directory.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
