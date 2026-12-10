using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using GDK.Net.Interop;

namespace GDK.Net.PlayFab;

/// <summary>
/// A bounded slab allocator for the unmanaged memory a PlayFab request graph needs.
/// </summary>
/// <remarks>
/// <para>
/// PlayFab request structs are deep trees of <c>const char*</c>, optional scalars and arrays that
/// the native library reads while the call is in flight. Small allocations share one unmanaged
/// slab. Larger graphs add slabs, and unusually large single allocations use dedicated blocks.
/// A small, bounded pool reuses standard slabs.
/// </para>
/// <para>
/// Unmanaged memory rather than pinned managed arrays: the native library holds the pointers for
/// the duration of an HTTP round trip, and pinning a request graph for that long fragments the
/// heap.
/// </para>
/// </remarks>
internal sealed unsafe class PlayFabArena : IDisposable
{
    private const int SlabSize = 4096;
    private const int SlabPoolLimit = 16;
    private static readonly ConcurrentBag<IntPtr> SlabPool = new();
    private static int _slabPoolCount;

    private IntPtr _currentSlab;
    private int _currentOffset;
    private List<Slab>? _additionalSlabs;
    private bool _disposed;

    /// <summary>
    /// Copies <paramref name="value"/> into the arena as a null-terminated UTF-8 string, or returns
    /// <see langword="null"/> when it is <see langword="null"/>: the encoding PlayFab uses for an
    /// absent optional string.
    /// </summary>
    internal byte* String(string? value)
    {
        if (value is null)
        {
            return null;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        var buffer = (byte*)Rent(checked(byteCount + 1));

        if (value.Length != 0)
        {
            fixed (char* chars = value)
            {
                Encoding.UTF8.GetBytes(chars, value.Length, buffer, byteCount);
            }
        }

        buffer[byteCount] = 0;
        return buffer;
    }

    /// <summary>Allocates a zeroed array of <paramref name="count"/> values.</summary>
    internal T* Alloc<T>(int count)
        where T : unmanaged
    {
        if (count <= 0)
        {
            return null;
        }

        var block = (T*)Rent(checked(sizeof(T) * count));
        for (int i = 0; i < count; i++)
        {
            block[i] = default;
        }

        return block;
    }

    /// <summary>
    /// Boxes an optional value into the arena. PlayFab spells "field not set" as a null pointer to
    /// the scalar, so <see langword="null"/> in and null pointer out is the whole contract.
    /// </summary>
    internal T* Value<T>(T? value)
        where T : unmanaged
    {
        if (value is null)
        {
            return null;
        }

        T* slot = Alloc<T>(1);
        *slot = value.Value;
        return slot;
    }

    /// <summary>Copies a list of strings into the arena as a <c>const char* const*</c> array.</summary>
    internal byte** StringArray(IReadOnlyList<string?>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        var array = (byte**)Rent(sizeof(byte*) * values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            array[i] = String(values[i]);
        }

        return array;
    }

    /// <summary>Allocates a null-filled array of <paramref name="count"/> pointers.</summary>
    internal T** PointerArray<T>(int count)
        where T : unmanaged
    {
        if (count <= 0)
        {
            return null;
        }

        var array = (T**)Rent(sizeof(T*) * count);
        for (int i = 0; i < count; i++)
        {
            array[i] = null;
        }

        return array;
    }

    /// <summary>
    /// Copies a JSON document into the arena. PlayFab models free-form JSON as a struct wrapping a
    /// single string, which this projection surfaces as a plain <see cref="string"/>.
    /// </summary>
    internal PFJsonObject* Json(string? value)
    {
        if (value is null)
        {
            return null;
        }

        PFJsonObject* slot = Alloc<PFJsonObject>(1);
        slot->StringValue = String(value);
        return slot;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReturnSlab(_currentSlab, SlabSize);
        _currentSlab = IntPtr.Zero;

        if (_additionalSlabs is null)
        {
            return;
        }

        foreach (Slab slab in _additionalSlabs)
        {
            ReturnSlab(slab.Pointer, slab.Size);
        }

        _additionalSlabs.Clear();
    }

    private IntPtr Rent(int byteCount)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PlayFabArena));
        }

        int alignedSize = Align(byteCount);
        if (alignedSize > SlabSize)
        {
            return RentDedicated(alignedSize);
        }

        if (_currentSlab == IntPtr.Zero)
        {
            _currentSlab = RentSlab();
            _currentOffset = 0;
        }

        int alignedOffset = Align(_currentOffset);
        if (alignedOffset > SlabSize - alignedSize)
        {
            _currentSlab = RentAdditionalSlab();
            _currentOffset = 0;
            alignedOffset = 0;
        }

        IntPtr result = IntPtr.Add(_currentSlab, alignedOffset);
        _currentOffset = alignedOffset + alignedSize;
        return result;
    }

    private IntPtr RentDedicated(int size)
    {
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            (_additionalSlabs ??= new List<Slab>()).Add(new Slab(block, size));
            return block;
        }
        catch
        {
            Marshal.FreeHGlobal(block);
            throw;
        }
    }

    private IntPtr RentAdditionalSlab()
    {
        IntPtr block = RentSlab();
        List<Slab> slabs = _additionalSlabs ?? new List<Slab>();
        try
        {
            if (_currentSlab != IntPtr.Zero)
            {
                slabs.Add(new Slab(_currentSlab, SlabSize));
            }

            _additionalSlabs = slabs;
            return block;
        }
        catch
        {
            ReturnSlab(block, SlabSize);
            throw;
        }
    }

    private static IntPtr RentSlab()
    {
        if (SlabPool.TryTake(out IntPtr block))
        {
            Interlocked.Decrement(ref _slabPoolCount);
            return block;
        }

        return Marshal.AllocHGlobal(SlabSize);
    }

    private static void ReturnSlab(IntPtr block, int size)
    {
        if (block == IntPtr.Zero)
        {
            return;
        }

        if (size != SlabSize)
        {
            Marshal.FreeHGlobal(block);
            return;
        }

        while (true)
        {
            int count = Volatile.Read(ref _slabPoolCount);
            if (count >= SlabPoolLimit)
            {
                Marshal.FreeHGlobal(block);
                return;
            }

            if (Interlocked.CompareExchange(ref _slabPoolCount, count + 1, count) == count)
            {
                SlabPool.Add(block);
                return;
            }
        }
    }

    private static int Align(int value)
    {
        const int alignment = 8;
        return checked((value + alignment - 1) & ~(alignment - 1));
    }

    private readonly struct Slab
    {
        internal Slab(IntPtr pointer, int size)
        {
            Pointer = pointer;
            Size = size;
        }

        internal IntPtr Pointer { get; }
        internal int Size { get; }
    }
}
