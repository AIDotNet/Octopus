using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Services;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExternalCaptureTests
{
    internal static byte[] Png => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNQnvABAAJ9AaRY3aYUAAAAAElFTkSuQmCC");
    private const string Metadata = """{"version":1,"source":"Screenshot tool","context":"Window\nFull text","cardBounds":true}""";

    [Fact]
    public async Task Reads_versioned_message_and_preserves_original_png_and_context()
    {
        using var frame = Frame(Metadata, Png);
        var capture = Assert.IsType<ExternalCapture>(await ExternalCaptureProtocol.ReadAsync(frame, TestContext.Current.CancellationToken));
        Assert.Equal("Screenshot tool", capture.Source);
        Assert.Equal("Window\nFull text", capture.Context);
        Assert.True(capture.WantsCardBounds);
        Assert.Equal(Png, capture.Png);

        using var withoutBounds = Frame("""{"version":1,"source":"Screenshot tool","context":"Window"}""", Png);
        Assert.False(Assert.IsType<ExternalCapture>(
            await ExternalCaptureProtocol.ReadAsync(withoutBounds, TestContext.Current.CancellationToken)).WantsCardBounds);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"source":"tool","context":"body"}""")]
    [InlineData("""{"version":2,"source":"tool","context":"body"}""")]
    [InlineData("""{"version":1,"source":12,"context":"body"}""")]
    [InlineData("""{"version":1,"source":" ","context":"body"}""")]
    [InlineData("""{"version":1,"source":"tool","context":""}""")]
    [InlineData("""{"version":1,"source":"tool","context":"body","cardBounds":1}""")]
    public async Task Rejects_invalid_metadata(string metadata)
    {
        using var frame = Frame(metadata, Png);
        Assert.Null(await ExternalCaptureProtocol.ReadAsync(frame, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(-1, 69)]
    [InlineData(0, 69)]
    [InlineData(2_000_001, 69)]
    [InlineData(12, 40_000_001)]
    [InlineData(12, 19)]
    public async Task Rejects_out_of_range_lengths_using_only_the_header(int metadataLength, int pngLength)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, metadataLength);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), pngLength);
        using var frame = new MemoryStream(header);
        Assert.Null(await ExternalCaptureProtocol.ReadAsync(frame, TestContext.Current.CancellationToken));
        Assert.Equal(8, frame.Position);
    }

    [Fact]
    public async Task Rejects_truncated_and_corrupt_png_data()
    {
        using var complete = Frame(Metadata, Png);
        using var truncated = new MemoryStream(complete.ToArray()[..^1]);
        Assert.Null(await ExternalCaptureProtocol.ReadAsync(truncated, TestContext.Current.CancellationToken));

        var broken = Png;
        broken[41] ^= 0xff;
        using var corrupt = Frame(Metadata, broken);
        Assert.Null(await ExternalCaptureProtocol.ReadAsync(corrupt, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Formats_rejection_receipt_and_optional_card_rectangle()
    {
        Assert.Equal(new byte[] { 0 }, ExternalCaptureProtocol.Reply(false, new Rect(1, 2, 3, 4)));
        Assert.Equal(new byte[] { 1 }, ExternalCaptureProtocol.Reply(true, null));
        var receipt = ExternalCaptureProtocol.Reply(true, new Rect(-123, 22, 148, 82));
        Assert.Equal(33, receipt.Length);
        Assert.Equal(2, receipt[0]);
        Assert.Equal(new double[] { -123, 22, 148, 82 }, Enumerable.Range(0, 4)
            .Select(i => BinaryPrimitives.ReadDoubleBigEndian(receipt.AsSpan(1 + i * 8))));
    }

    [AvaloniaFact]
    public async Task Card_receipt_waits_for_two_matching_frames_after_the_window_is_ready()
    {
        var frames = new Queue<Action<TimeSpan>>();
        var card = new Border();
        var moving = new CaptureCardPlacement(card, new Rect(12, 25, 146, 82));
        var settled = moving with { Target = new Rect(100, 250, 146, 82) };
        CaptureCardPlacement? sample = null;
        var receipt = CaptureCardPlacement.WaitAsync(frames.Enqueue, () => sample, TestContext.Current.CancellationToken);

        void Render(CaptureCardPlacement? placement)
        {
            sample = placement;
            frames.Dequeue()(TimeSpan.Zero);
        }

        Render(null); // The window is still minimized or on a different Space.
        Render(moving);
        Render(null); // Losing readiness must also discard the last rectangle.
        Render(moving);
        Assert.False(receipt.IsCompleted);
        Render(settled);
        Assert.False(receipt.IsCompleted);
        Render(settled);
        Assert.Equal(settled, await receipt);
        Assert.Empty(frames);
    }

    [AvaloniaFact]
    public async Task Cancelling_card_receipt_stops_waiting_even_when_frames_stop()
    {
        var frames = new Queue<Action<TimeSpan>>();
        using var stopping = new CancellationTokenSource();
        var receipt = CaptureCardPlacement.WaitAsync(frames.Enqueue, () => null, stopping.Token);

        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receipt);
        frames.Dequeue()(TimeSpan.Zero);
        Assert.Empty(frames);
    }

    [Fact]
    public async Task Socket_is_owner_only_and_another_listener_cannot_replace_it()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var directory = Path.Combine(Path.GetTempPath(), $"oc-{Guid.NewGuid():N}"[..12]);
        try
        {
            var (listener, ownership) = ExternalCaptureDraftReceiver.Bind(directory)!.Value;
            var path = Path.Combine(directory, "draft.sock");
            using (ownership)
            using (listener)
            {
                var owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.Equal(owner | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
                Assert.Equal(owner, File.GetUnixFileMode(path));
                Assert.Null(ExternalCaptureDraftReceiver.Bind(directory));

                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await client.ConnectAsync(new UnixDomainSocketEndPoint(path), deadline.Token);
                using var peer = await listener.AcceptAsync(deadline.Token);
                Assert.True(ExternalCaptureDraftReceiver.IsCurrentUser(peer));
            }
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Receiver_defaults_off_and_rejects_an_insecure_directory_or_symlink()
    {
        Assert.False(new AppSettingsModel().AcceptExternalCaptures);
        if (!OperatingSystem.IsMacOS()) return;
        var directory = Directory.CreateTempSubdirectory("oct-cap-").FullName;
        var link = directory + "-link";
        try
        {
            Directory.CreateSymbolicLink(link, directory);
            Assert.Null(ExternalCaptureDraftReceiver.Bind(link));
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            Assert.Null(ExternalCaptureDraftReceiver.Bind(directory));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(directory);
        }
    }

    private static MemoryStream Frame(string metadata, byte[] png)
    {
        var bytes = Encoding.UTF8.GetBytes(metadata);
        var frame = new byte[8 + bytes.Length + png.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, bytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), png.Length);
        bytes.CopyTo(frame, 8);
        png.CopyTo(frame, 8 + bytes.Length);
        return new MemoryStream(frame);
    }
}
