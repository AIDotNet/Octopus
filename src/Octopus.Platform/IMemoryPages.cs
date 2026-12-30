using System.Runtime.InteropServices;

namespace Octopus.Platform;

/// <summary>
/// Memory taken from the operating system directly, for blocks of many megabytes that come and go. The native heap keeps such blocks
/// after they are freed, so the process stays as large as it once was.
/// </summary>
public interface IMemoryPages
{
    /// <summary>Returns zeroed memory. Throws <see cref="InvalidOperationException"/> when there is none.</summary>
    IntPtr Allocate(long bytes);

    /// <summary>Gives the memory back at once. <paramref name="bytes"/> is the size it was allocated with.</summary>
    void Free(IntPtr address, long bytes);
}

/// <summary>The native heap, for tests and platforms without an implementation of their own.</summary>
public sealed unsafe class HeapMemoryPages : IMemoryPages
{
    public static HeapMemoryPages Instance { get; } = new();

    public IntPtr Allocate(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return (IntPtr)NativeMemory.AllocZeroed(checked((nuint)bytes));
    }

    public void Free(IntPtr address, long bytes) => NativeMemory.Free((void*)address);
}
