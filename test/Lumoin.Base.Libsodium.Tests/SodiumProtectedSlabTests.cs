using System.Buffers;
using System.Diagnostics.Metrics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Libsodium.Tests;

/// <summary>
/// Behavioral tests for the protected-slab <see cref="AllocationKind.Native"/> tier
/// (<see cref="NativeRentMode.ProtectedSlab"/>) wired to the real libsodium backing, gated behind
/// <see cref="LibsodiumTestEnvironment.RequireSodium"/> since every case exercises the native library.
/// </summary>
[TestClass]
public sealed class SodiumProtectedSlabTests
{
    /// <summary>The context of the running test.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// Eight native rents within one slab's capacity share a single guarded region from libsodium, and
    /// their segments do not alias.
    /// </summary>
    [TestMethod]
    public void SlabModePoolServesManyRentsFromOneGuardedRegion()
    {
        LibsodiumTestEnvironment.RequireSodium();

        int callCount = 0;
        NativeBackingAllocator countingSodiumBacking = size =>
        {
            Interlocked.Increment(ref callCount);
            return SodiumBacking.Allocate(size);
        };

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 8,
            nativeBacking: countingSodiumBacking,
            nativeRentMode: NativeRentMode.ProtectedSlab);

        const int bufferSize = 32;
        var rentals = new List<IMemoryOwner<byte>>();

        for(int i = 0; i < 8; i++)
        {
            rentals.Add(pool.Rent(bufferSize, AllocationKind.Native));
        }

        Assert.AreEqual(1, callCount, "Eight rents within one slab's capacity should share a single sodium_malloc'd guarded region.");

        //Fill each segment with a value unique to its index, then verify none of them aliases.
        for(int i = 0; i < rentals.Count; i++)
        {
            rentals[i].Memory.Span.Fill((byte)(i + 1));
        }

        for(int i = 0; i < rentals.Count; i++)
        {
            byte expected = (byte)(i + 1);
            int mismatch = rentals[i].Memory.Span.IndexOfAnyExcept(expected);
            Assert.AreEqual(-1, mismatch, $"Segment '{i}' must not alias with any other segment sharing the guarded region.");
        }

        foreach(var rental in rentals)
        {
            rental.Dispose();
        }
    }


    /// <summary>
    /// A protected-slab segment that is written and returned to the pool reads as zeroes when the next
    /// rent reuses it.
    /// </summary>
    [TestMethod]
    public void SlabModeRoundTripsAndZeroesOnReuse()
    {
        LibsodiumTestEnvironment.RequireSodium();

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 1,
            nativeBacking: SodiumBacking.Allocate,
            nativeRentMode: NativeRentMode.ProtectedSlab);

        var first = pool.Rent(32, AllocationKind.Native);
        first.Memory.Span.Fill(0xDE);
        first.Dispose();

        //With capacity 1, the second rent must reuse the segment the first rent returned.
        using var second = pool.Rent(32, AllocationKind.Native);
        foreach(byte b in second.Memory.Span)
        {
            Assert.AreEqual(0, b, "Returned protected-slab memory backed by libsodium must be zeroed for security.");
        }
    }


    /// <summary>
    /// <c>TrimExcess</c> reclaims an idle guarded slab region, and freeing the region does not abort
    /// the process.
    /// </summary>
    [TestMethod]
    public void TrimExcessReleasesGuardedRegion()
    {
        LibsodiumTestEnvironment.RequireSodium();

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 1,
            nativeBacking: SodiumBacking.Allocate,
            nativeRentMode: NativeRentMode.ProtectedSlab);

        var owner = pool.Rent(32, AllocationKind.Native);
        owner.Memory.Span.Fill(0xAB);
        owner.Dispose();

        //The reclaim path zeroes the whole region and disposes the region owner; for a sodium-backed
        //region that runs sodium_free's own canary check, which aborts the process on corruption. The
        //process surviving this call is part of the signal that the protected-slab machinery
        //works with a libsodium guarded allocation, not only the managed stand-ins used elsewhere.
        int reclaimed = pool.TrimExcess();
        Assert.IsGreaterThanOrEqualTo(1, reclaimed, "TrimExcess should reclaim the idle guarded native slab region.");
    }
}
