using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>Anonymous private mappings of macOS.</summary>
public sealed class MacMemoryPages : IMemoryPages
{
    private const int ReadWrite = 0x1 | 0x2;
    private const int PrivateAnonymous = 0x2 | 0x1000;

    public IntPtr Allocate(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var address = Map(IntPtr.Zero, checked((nuint)bytes), ReadWrite, PrivateAnonymous, -1, 0);
        return address != new IntPtr(-1) ? address : throw new InvalidOperationException($"mmap of {bytes} bytes failed: {Marshal.GetLastPInvokeErrorMessage()}");
    }

    public void Free(IntPtr address, long bytes) => _ = Unmap(address, checked((nuint)bytes));

    [DllImport("libc", EntryPoint = "mmap", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr Map(IntPtr address, nuint length, int protection, int flags, int file, long offset);

    [DllImport("libc", EntryPoint = "munmap", ExactSpelling = true)]
    private static extern int Unmap(IntPtr address, nuint length);
}
