using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>Committed pages of their own, from <c>VirtualAlloc</c>.</summary>
public sealed class WindowsMemoryPages : IMemoryPages
{
    private const uint CommitAndReserve = 0x1000 | 0x2000;
    private const uint Release = 0x8000;
    private const uint ReadWrite = 0x04;

    public IntPtr Allocate(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var address = VirtualAlloc(IntPtr.Zero, checked((nuint)bytes), CommitAndReserve, ReadWrite);
        return address != IntPtr.Zero ? address : throw new InvalidOperationException($"VirtualAlloc of {bytes} bytes failed: {Marshal.GetLastPInvokeErrorMessage()}");
    }

    // The size has to be zero when a whole allocation is released.
    public void Free(IntPtr address, long bytes) => _ = VirtualFree(address, 0, Release);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protection);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
}
