using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using GDK.Net.Interop;
using GDK.Net.PlayFab;
using Xunit;

namespace GDK.Net.Tests;

public sealed class AsyncOperationTests
{
    private sealed class Lifetime : IDisposable
    {
        internal int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public async Task CompletionDisposesOwnedLifetimeExactlyOnce()
    {
        IntPtr block = IntPtr.Zero;
        var lifetime = new Lifetime();

        Task<int> task = AsyncOperation<int>.RunAsync(
            IntPtr.Zero,
            value =>
            {
                block = value;
                return HResult.SOk;
            },
            ReadInt,
            default,
            lifetime);

        AsyncOperation.Dispatch(block);

        Assert.Equal(42, await task);
        Assert.Equal(1, lifetime.DisposeCount);
    }

    [Fact]
    public void FailedStartDisposesOwnedLifetime()
    {
        var lifetime = new Lifetime();

        Action start = () => _ = AsyncOperation<int>.RunAsync(
            IntPtr.Zero, static _ => HResult.EFail, ReadInt, default, lifetime);

        Assert.ThrowsAny<Exception>(start);

        Assert.Equal(1, lifetime.DisposeCount);
    }

    [Fact]
    public unsafe void PlayFabStartFailureReturnsFaultedTaskAndDisposesArena()
    {
        var arena = new PlayFabArena();

        Task<int> task = PlayFabCall.InvokeAsync<int>(
            arena, static _ => HResult.EFail, ReadInt, default);

        Assert.True(task.IsFaulted);
        Assert.Throws<ObjectDisposedException>(() => arena.String("released"));
    }

    [Fact]
    public unsafe void PlayFabPreCanceledCallReturnsCanceledTaskAndDisposesArena()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var arena = new PlayFabArena();

        Task<int> task = PlayFabCall.InvokeAsync<int>(
            arena, static _ => HResult.SOk, ReadInt, source.Token);

        Assert.True(task.IsCanceled);
        Assert.Throws<ObjectDisposedException>(() => arena.String("released"));
    }

    [Fact]
    public void NoResultOperationCompletesWithoutResultAdapter()
    {
        IntPtr block = IntPtr.Zero;
        Task task = AsyncOperation.RunAsync(
            IntPtr.Zero,
            value =>
            {
                block = value;
                return HResult.SOk;
            },
            static _ => HResult.SOk,
            default);

        AsyncOperation.Dispatch(block);

        Assert.True(task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task InlineCompletionDisposesCancellationRegistration()
    {
        (CancellationTokenSource source, WeakReference operation, Task<int> task) = StartInline();
        using (source)
        {
            Assert.Equal(42, await task);
            ForceCollection();
            Assert.False(operation.IsAlive);
        }
    }

    [Fact]
    public unsafe void ArenaPacksAlignedValuesAndKeepsDedicatedAllocationsValid()
    {
        using var arena = new PlayFabArena();
        int* first = arena.Alloc<int>(1);
        int* second = arena.Alloc<int>(1);
        *first = 17;
        *second = 23;

        byte* large = arena.Alloc<byte>(8192);
        large[0] = 31;
        large[8191] = 47;

        Assert.Equal((long)IntPtr.Size, (byte*)second - (byte*)first);
        Assert.Equal(17, *first);
        Assert.Equal(23, *second);
        Assert.Equal(31, large[0]);
        Assert.Equal(47, large[8191]);
    }

    [Fact]
    public unsafe void ArenaAllocatesAdditionalSlabsWithoutInvalidatingEarlierPointers()
    {
        using var arena = new PlayFabArena();
        int* first = arena.Alloc<int>(1);
        *first = 17;

        for (int i = 0; i < 600; i++)
        {
            *arena.Alloc<int>(1) = i;
        }

        Assert.Equal(17, *first);
    }

    private static int ReadInt(IntPtr block, out int value)
    {
        value = 42;
        return HResult.SOk;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe (CancellationTokenSource Source, WeakReference Operation, Task<int> Task) StartInline()
    {
        var source = new CancellationTokenSource();
        WeakReference? operation = null;
        Task<int> task = AsyncOperation<int>.RunAsync(
            IntPtr.Zero,
            block =>
            {
                GCHandle handle = GCHandle.FromIntPtr(((XAsyncBlock*)block)->Context);
                operation = new WeakReference(handle.Target);
                AsyncOperation.Dispatch(block);
                return HResult.SOk;
            },
            ReadInt,
            source.Token);

        return (source, operation!, task);
    }

    private static void ForceCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
