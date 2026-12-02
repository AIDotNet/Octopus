using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ConditionalBotFileWriteTests
{
    [AvaloniaFact]
    public async Task A_stale_editor_cannot_overwrite_the_file_saved_by_another_device()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Conditional file", "claude", "#5b5bd6", "blank", null));
        try
        {
            var path = bots.Home.GetSoulPath(bot);
            var first = Request(bot.Id, "SOUL.md", File.ReadAllBytes(path), "first device");
            var stale = Request(bot.Id, "SOUL.md", File.ReadAllBytes(path), "stale second device");
            await host.WriteBotFileAsync(first);
            var error = await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(stale));
            Assert.Equal(RemoteMethods.Conflict, error.Code);
            Assert.Equal("first device", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(bots.GetHomePath(bot), ".octopus-*.tmp"));
        }
        finally { bots.DeleteBot(bot.Id); }
    }

    [AvaloniaFact]
    public async Task Concurrent_network_callers_with_the_same_original_allow_only_one_save()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Concurrent file", "claude", "#5b5bd6", "blank", null));
        try
        {
            var path = bots.Home.GetMemoryPath(bot);
            var original = File.ReadAllBytes(path);
            var attempts = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
            {
                try
                {
                    await host.WriteBotFileAsync(Request(bot.Id, "MEMORY.md", original, $"device-{i}"));
                    return true;
                }
                catch (RemoteException e) when (e.Code == RemoteMethods.Conflict) { return false; }
            })).ToList();
            var all = Task.WhenAll(attempts);
            var deadline = Environment.TickCount64 + 5000;
            while (!all.IsCompleted && Environment.TickCount64 < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            Assert.True(all.IsCompleted);
            Assert.Single(await all, saved => saved);
            Assert.StartsWith("device-", File.ReadAllText(path));
        }
        finally { bots.DeleteBot(bot.Id); }
    }

    [AvaloniaFact]
    public async Task Managed_files_paths_and_oversized_content_are_rejected_before_writing()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Restricted file", "claude", "#5b5bd6", "blank", null));
        try
        {
            var path = bots.Home.GetSoulPath(bot);
            var original = File.ReadAllBytes(path);
            foreach (var name in new[] { "../SOUL.md", "AGENTS.md", "bot.json", path })
            {
                var error = await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(Request(bot.Id, name, original, "replace")));
                Assert.Equal(RemoteProtocol.InvalidParams, error.Code);
            }
            var tooLarge = Request(bot.Id, "SOUL.md", original, new string('x', BotFileLimits.MaxBytes + 1));
            Assert.Equal(RemoteProtocol.InvalidParams, (await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(tooLarge))).Code);
            var invalidHash = Request(bot.Id, "SOUL.md", original, "replace");
            invalidHash.ExpectedSha256 = new string('z', 64);
            Assert.Equal(RemoteProtocol.InvalidParams, (await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(invalidHash))).Code);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { bots.DeleteBot(bot.Id); }
    }

    [AvaloniaFact]
    public async Task A_missing_user_owned_file_can_be_created_only_from_an_empty_baseline()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("Missing file", "claude", "#5b5bd6", "blank", null));
        try
        {
            var path = bots.Home.GetMemoryPath(bot);
            File.Delete(path);
            await host.WriteBotFileAsync(Request(bot.Id, "MEMORY.md", [], "created"));
            Assert.Equal("created", File.ReadAllText(path));
            Assert.Equal(RemoteMethods.Conflict,
                (await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(Request(bot.Id, "MEMORY.md", [], "overwrite")))).Code);
        }
        finally { bots.DeleteBot(bot.Id); }
    }

    [Fact]
    public void Maximum_escaped_content_stays_below_the_protocol_message_limit()
    {
        var request = Request("bot", "SOUL.md", [], new string('\0', BotFileLimits.MaxBytes));
        var wire = JsonSerializer.SerializeToUtf8Bytes(request, RemoteJsonContext.Default.WriteBotFileMessage);
        Assert.True(wire.Length < 900 * 1024);
        var decoded = JsonSerializer.Deserialize(wire, RemoteJsonContext.Default.WriteBotFileMessage);
        Assert.Equal(request.Content, decoded!.Content);
    }

    [AvaloniaFact]
    public async Task Utf8_bom_read_by_the_client_matches_the_hosts_raw_byte_hash()
    {
        var bots = AppHost.Get<IBotService>();
        var host = AppHost.Get<HostWorkspace>();
        var bot = bots.CreateBot(new NewBotRequest("BOM file", "claude", "#5b5bd6", "blank", null));
        try
        {
            var path = bots.Home.GetSoulPath(bot);
            File.WriteAllText(path, "原始内容\r\n", Encoding.UTF8);
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
            // SharedBots.ReadTextAsync decodes the raw RPC bytes rather than stripping a stream BOM.
            var expectedText = Encoding.UTF8.GetString(bytes);
            Assert.Equal('\uFEFF', expectedText[0]);
            await host.WriteBotFileAsync(Request(bot.Id, "SOUL.md", Encoding.UTF8.GetBytes(expectedText), "更新内容\n"));
            Assert.Equal("更新内容\n", File.ReadAllText(path));
            Assert.Equal(RemoteMethods.Conflict,
                (await Assert.ThrowsAsync<RemoteException>(() => host.WriteBotFileAsync(Request(bot.Id, "SOUL.md", bytes, "stale")))).Code);
        }
        finally { bots.DeleteBot(bot.Id); }
    }

    private static WriteBotFileMessage Request(string botId, string name, byte[] original, string content) => new()
    {
        BotId = botId,
        FileName = name,
        ExpectedSha256 = Convert.ToHexString(SHA256.HashData(original)),
        Content = content,
    };
}
