using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Tests;

/// <summary>
/// Tests for <see cref="SlabBufferWriter"/>: it must hand back exactly the bytes written, concatenating across
/// slab boundaries, and return its slabs to the pool on detach/reset/dispose.
/// </summary>
[TestClass]
public sealed class SlabBufferWriterTests
{
    /// <summary>
    /// Writes the bytes to the writer one at a time, each through its own <c>GetSpan</c> and <c>Advance</c>
    /// call.
    /// </summary>
    private static void WriteBytes(SlabBufferWriter writer, ReadOnlySpan<byte> data)
    {
        foreach(byte b in data)
        {
            Span<byte> span = writer.GetSpan(1);
            span[0] = b;
            writer.Advance(1);
        }
    }


    /// <summary>
    /// <c>Detach</c> returns exactly the written bytes when the payload spans several slabs.
    /// </summary>
    [TestMethod]
    public void DetachReturnsExactlyTheWrittenBytesAcrossSlabBoundaries()
    {
        //A tiny slab size forces the 10-byte payload to span several slabs.
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared, slabSize: 4);
        byte[] payload = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];

        WriteBytes(writer, payload);
        Assert.AreEqual(10, writer.BytesWritten);

        using IMemoryOwner<byte> owned = writer.Detach();
        Assert.AreSequenceEqual(payload, owned.Memory, "Detach must concatenate the slab chain into exactly the written bytes.");
    }


    /// <summary><c>Detach</c> on a writer with nothing written returns an empty owner.</summary>
    [TestMethod]
    public void DetachWithNothingWrittenReturnsAnEmptyOwner()
    {
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared);

        using IMemoryOwner<byte> owned = writer.Detach();
        Assert.IsEmpty(owned.Memory);
    }


    /// <summary>
    /// <c>Reset</c> sets the byte count to zero, and <c>Detach</c> returns only the bytes written after it.
    /// </summary>
    [TestMethod]
    public void ResetAllowsReuse()
    {
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared, slabSize: 8);

        WriteBytes(writer, [1, 2, 3]);
        writer.Reset();
        Assert.AreEqual(0, writer.BytesWritten);

        WriteBytes(writer, [9, 8]);
        using IMemoryOwner<byte> owned = writer.Detach();
        Assert.AreSequenceEqual(new byte[] { 9, 8 }, owned.Memory);
    }


    /// <summary><c>GetSpan</c> on a disposed writer throws <see cref="ObjectDisposedException"/>.</summary>
    [TestMethod]
    public void UseAfterDisposeThrows()
    {
        SlabBufferWriter writer = new(BaseMemoryPool.Shared);
        writer.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => writer.GetSpan(1));
    }


    /// <summary>
    /// The constructor throws <see cref="ArgumentOutOfRangeException"/> for a slab size of zero.
    /// </summary>
    [TestMethod]
    public void ConstructorRejectsNonPositiveSlabSize()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SlabBufferWriter(BaseMemoryPool.Shared, 0));
    }


    /// <summary><c>Advance(0)</c> before any write leaves the byte count at zero.</summary>
    [TestMethod]
    public void AdvanceZeroBeforeAnyWriteIsANoOp()
    {
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared);

        writer.Advance(0);

        Assert.AreEqual(0, writer.BytesWritten);
    }


    /// <summary>
    /// <c>Advance</c> by one byte before any <c>GetSpan</c> call throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    [TestMethod]
    public void AdvanceBeforeAnyWriteThrows()
    {
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared);

        Assert.ThrowsExactly<InvalidOperationException>(() => writer.Advance(1));
    }


    /// <summary>
    /// <c>Advance</c> past the tail of the active slab throws <see cref="InvalidOperationException"/>.
    /// </summary>
    [TestMethod]
    public void AdvancePastActiveSlabTailThrows()
    {
        //GetSpan(n) with n at the slab size hands back exactly the whole (empty) slab; advancing one byte
        //further than that must trip the "moved past the active slab's tail" guard.
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared, slabSize: 8);

        int spanLength = writer.GetSpan(8).Length;
        Assert.AreEqual(8, spanLength);

        Assert.ThrowsExactly<InvalidOperationException>(() => writer.Advance(spanLength + 1));
    }


    /// <summary>Bytes written through <c>GetMemory</c> come back from <c>Detach</c>.</summary>
    [TestMethod]
    public void WriteThroughGetMemoryRoundTripsIntoDetach()
    {
        using SlabBufferWriter writer = new(BaseMemoryPool.Shared);
        byte[] payload = [1, 2, 3, 4];

        Memory<byte> memory = writer.GetMemory(payload.Length);
        payload.CopyTo(memory);
        writer.Advance(payload.Length);

        using IMemoryOwner<byte> owned = writer.Detach();
        Assert.AreSequenceEqual(payload, owned.Memory, "A write through GetMemory must round-trip into Detach.");
    }


    /// <summary><c>Detach</c> on a disposed writer throws <see cref="ObjectDisposedException"/>.</summary>
    [TestMethod]
    public void DetachAfterDisposeThrows()
    {
        SlabBufferWriter writer = new(BaseMemoryPool.Shared);
        writer.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => writer.Detach());
    }


    /// <summary>A second dispose of the writer does not throw.</summary>
    [TestMethod]
    public void DisposeTwiceIsSafe()
    {
        SlabBufferWriter writer = new(BaseMemoryPool.Shared);
        writer.Dispose();

        //Second dispose should not throw.
        writer.Dispose();
    }


    /// <summary>Dispose returns every slab the writer rented to the pool.</summary>
    [TestMethod]
    public void DisposeReleasesEveryCommittedSlab()
    {
        CountingMemoryPool pool = new();

        using(SlabBufferWriter writer = new(pool, slabSize: 4))
        {
            WriteBytes(writer, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
            Assert.IsGreaterThanOrEqualTo(2, pool.RentCount, "A tiny slab size must force at least two committed slabs.");
        }

        Assert.AreEqual(pool.RentCount, pool.DisposeCount, "Dispose must return every rented slab, not only the active one.");
    }


    /// <summary>
    /// A <see cref="MemoryPool{T}"/> stand-in that counts rents and returns, so a test can prove that every
    /// rented slab, not only the active one, is released.
    /// </summary>
    private sealed class CountingMemoryPool: MemoryPool<byte>
    {
        /// <summary>The number of buffers rented from this pool.</summary>
        public int RentCount { get; private set; }

        /// <summary>The number of rented buffers that are disposed.</summary>
        public int DisposeCount { get; private set; }

        /// <summary>The largest buffer size the pool serves, which is <c>int.MaxValue</c>.</summary>
        public override int MaxBufferSize => int.MaxValue;

        /// <summary>
        /// Counts the rent and returns an owner over a new array of the requested size, or of 4096 bytes when
        /// no size is given.
        /// </summary>
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            RentCount++;
            int size = minBufferSize < 0 ? 4096 : minBufferSize;

            return new CountingOwner(new byte[size], this);
        }

        /// <summary>Does nothing; the pool holds no resources.</summary>
        protected override void Dispose(bool disposing)
        {
        }


        /// <summary>
        /// An owner over a managed array that counts its disposal on the pool that rented it.
        /// </summary>
        private sealed class CountingOwner(byte[] buffer, CountingMemoryPool pool): IMemoryOwner<byte>
        {
            /// <summary>The whole rented array.</summary>
            public Memory<byte> Memory => buffer;

            /// <summary>Adds one to the dispose count of the pool.</summary>
            public void Dispose() => pool.DisposeCount++;
        }
    }
}
