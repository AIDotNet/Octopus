using Octopus.Agents.Sessions;

namespace Octopus.Agents.Tests;

public sealed class ClaudeSessionLocatorTests : IDisposable
{
    private const string Project = "/work/proj-a";
    private readonly string _home = Path.Combine(Path.GetTempPath(), "octopus-locator-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string Account(string relative)
    {
        var dir = Path.Combine(_home, relative);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void Transcript(string accountDirectory, string id)
    {
        var folder = Path.Combine(accountDirectory, "projects", ClaudeProjectFolder.Encode(Project));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, id + ".jsonl"), "{}\n");
    }

    [Fact]
    public void Default_directory_holding_the_session_needs_no_override()
    {
        Transcript(Account(".claude"), "s1");
        Assert.Null(ClaudeSessionLocator.FindOtherDirectory(_home, null, Project, "s1"));
    }

    [Fact]
    public void Wrapper_account_directory_holding_the_session_is_found()
    {
        Account(".claude");
        var account = Account(Path.Combine(".rec", "claude", "accounts", "1", "config"));
        File.WriteAllText(Path.Combine(account, ".claude.json"), "{}");
        Transcript(account, "s1");

        Assert.Equal(account, ClaudeSessionLocator.FindOtherDirectory(_home, null, Project, "s1"));
    }

    [Fact]
    public void Configured_directory_holding_the_session_needs_no_override()
    {
        var account = Account(Path.Combine(".rec", "claude", "accounts", "1", "config"));
        File.WriteAllText(Path.Combine(account, ".claude.json"), "{}");
        Transcript(account, "s1");

        Assert.Null(ClaudeSessionLocator.FindOtherDirectory(_home, account, Project, "s1"));
    }

    [Fact]
    public void Unknown_session_gives_nothing()
    {
        Account(".claude");
        Assert.Null(ClaudeSessionLocator.FindOtherDirectory(_home, null, Project, "missing"));
    }

    [Theory]
    [InlineData("../s1")]
    [InlineData("a/b")]
    [InlineData("")]
    public void Ids_that_are_not_plain_are_refused(string id)
    {
        Transcript(Account(".claude"), "s1");
        Assert.False(ClaudeSessionLocator.Holds(Path.Combine(_home, ".claude"), Project, id));
        Assert.Null(ClaudeSessionLocator.FindOtherDirectory(_home, null, Project, id));
    }
}
