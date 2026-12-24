using System.Runtime.InteropServices;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class MemoryPagesTests
{
    private const int Size = (3 << 20) + 5;

    [Fact]
    public void Memory_is_zeroed_writable_and_can_be_given_back()
    {
        IMemoryPages own = OperatingSystem.IsWindows() ? new WindowsMemoryPages() : OperatingSystem.IsMacOS() ? new MacMemoryPages() : new LinuxMemoryPages();
        foreach (var pages in new[] { own, HeapMemoryPages.Instance })
        {
            for (var turn = 0; turn < 3; turn++)
            {
                var address = pages.Allocate(Size);
                var bytes = new byte[Size];
                Marshal.Copy(address, bytes, 0, Size);
                Assert.True(bytes.All(static b => b == 0));
                Marshal.WriteByte(address, Size - 1, 7);
                Assert.Equal(7, Marshal.ReadByte(address, Size - 1));
                pages.Free(address, Size);
            }

            _ = Assert.Throws<ArgumentOutOfRangeException>(() => pages.Allocate(0));
        }
    }

    [Fact]
    public void Impossible_size_is_an_error_and_not_an_address()
    {
        IMemoryPages own = OperatingSystem.IsWindows() ? new WindowsMemoryPages() : OperatingSystem.IsMacOS() ? new MacMemoryPages() : new LinuxMemoryPages();
        _ = Assert.Throws<InvalidOperationException>(() => own.Allocate(long.MaxValue / 2));
    }
}
