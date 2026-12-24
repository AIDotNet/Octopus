using System.IO.Pipelines;
using Octopus.Remote.Desktop.Odp;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class FlvH264ReaderTests
{
    private static readonly byte[] FileHeader = [(byte)'F', (byte)'L', (byte)'V', 1, 1, 0, 0, 0, 9, 0, 0, 0, 0];

    // AVCDecoderConfigurationRecord with SPS 67 42 and PPS 68 CE.
    private static readonly byte[] Configuration =
        Tag(9, [0x17, 0, 0, 0, 0, 1, 0x42, 0, 0x1E, 0xFF, 0xE1, 0, 2, 0x67, 0x42, 1, 0, 2, 0x68, 0xCE]);

    private static readonly byte[] Script = Tag(18, [2, 0, 1, 0x41]);

    [Fact]
    public async Task ReadAsync_ReturnsAPicture_BeforeTheNextOneStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = new Pipe();
        var reader = new FlvH264Reader(pipe.Reader.AsStream());
        await pipe.Writer.WriteAsync(
            (byte[])[.. FileHeader, .. Script, .. Configuration, .. Tag(9, [0x27, 1, 0, 0, 0, 0, 0, 0, 2, 0x41, 0x9A])], ct);

        // The writer stays open: only the stated size can end this picture.
        var unit = await reader.ReadAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.NotNull(unit);
        Assert.False(unit.Value.IsKeyFrame);
        Assert.Equal([0, 0, 0, 1, 0x41, 0x9A], unit.Value.AnnexB);
        await pipe.Writer.CompleteAsync();
        Assert.Null(await reader.ReadAsync(ct));
    }

    [Fact]
    public async Task ReadAsync_KeyFrameWithoutParameterSets_GetsThemFromTheHeader()
    {
        var unit = await ReadOneAsync(Tag(9, [0x17, 1, 0, 0, 0, 0, 0, 0, 2, 0x65, 0x88]));

        Assert.True(unit.IsKeyFrame);
        Assert.Equal([0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 0, 1, 0x65, 0x88], unit.AnnexB);
    }

    [Fact]
    public async Task ReadAsync_KeyFrameWithParameterSets_IsNotGivenThemTwice()
    {
        var unit = await ReadOneAsync(Tag(9, [0x17, 1, 0, 0, 0, 0, 0, 0, 2, 0x67, 0x42, 0, 0, 0, 2, 0x65, 0x88]));

        Assert.Equal([0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x65, 0x88], unit.AnnexB);
    }

    [Fact]
    public async Task ReadAsync_InfoBeforeTheDelimiter_IsDropped()
    {
        var unit = await ReadOneAsync(Tag(9, [0x27, 1, 0, 0, 0, 0, 0, 0, 2, 0x06, 5, 0, 0, 0, 2, 0x09, 0xF0, 0, 0, 0, 2, 0x41, 0x9A]));
        Assert.Equal([0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, 0x41, 0x9A], unit.AnnexB);

        // Without a delimiter the information belongs to the picture.
        unit = await ReadOneAsync(Tag(9, [0x27, 1, 0, 0, 0, 0, 0, 0, 2, 0x06, 5, 0, 0, 0, 2, 0x41, 0x9A]));
        Assert.Equal([0, 0, 0, 1, 0x06, 5, 0, 0, 0, 1, 0x41, 0x9A], unit.AnnexB);
    }

    [Fact]
    public async Task ReadAsync_BrokenStream_Throws()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadOneAsync(Tag(9, [0x27, 1, 0, 0, 0, 0, 0, 0, 9, 0x41])));
        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadOneAsync([9, 0, 0, 50, 0, 0, 0, 0, 0, 0, 0, 1]));
    }

    private static async Task<(byte[] AnnexB, bool IsKeyFrame)> ReadOneAsync(byte[] tag)
    {
        using var stream = new MemoryStream([.. FileHeader, .. Configuration, .. tag]);
        var unit = await new FlvH264Reader(stream).ReadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(unit);
        return unit.Value;
    }

    private static byte[] Tag(byte type, byte[] body) =>
        [type, 0, 0, (byte)body.Length, 0, 0, 0, 0, 0, 0, 0, .. body, 0, 0, 0, (byte)(body.Length + 11)];
}
