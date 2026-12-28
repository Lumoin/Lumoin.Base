using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.MemoryProtection.Tests;

/// <summary>
/// Behavioral tests for <see cref="MemoryProtectionBacking"/>: argument validation, allocation,
/// disposal, pinning, and <see cref="BaseMemoryPool"/> integration (both
/// <see cref="NativeRentMode.PerRentIsolated"/> and <see cref="NativeRentMode.ProtectedSlab"/>)
/// against the real OS locking mechanism (<c>VirtualLock</c>/<c>mlock</c>). Every test here runs
/// unconditionally: <see cref="MemoryProtectionBacking.IsSupported"/> is true on every desktop host.
/// </summary>
[TestClass]
public sealed class MemoryProtectionBackingTests
{
    /// <summary>The context of the running test.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary><see cref="MemoryProtectionBacking.IsSupported"/> is true on a desktop host.</summary>
    [TestMethod]
    public void IsSupportedIsTrueOnThisPlatform()
    {
        //Every desktop host has a supported locking mechanism, so this holds unconditionally.
        Assert.IsTrue(MemoryProtectionBacking.IsSupported, "This platform should have a supported memory-locking mechanism.");
    }


    /// <summary><c>Allocate</c> rejects a zero size and a negative size.</summary>
    [TestMethod]
    public void AllocateRejectsNonPositiveSizes()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MemoryProtectionBacking.Allocate(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MemoryProtectionBacking.Allocate(-1));
    }


    /// <summary>
    /// An allocation has exactly the requested length, is zeroed when handed out, and is writable and
    /// readable at its first and last byte.
    /// </summary>
    [TestMethod]
    public void AllocateReturnsExactSizeZeroedAndUsable()
    {
        //The sizes are small because tests run method-parallel ([assembly: Parallelize] is
        //method-scoped) and every allocation locks whole pages against the platform budget
        //(RLIMIT_MEMLOCK, the Windows working-set quota), so the
        //suite's worst-case concurrent locked footprint must sit far below common defaults. The
        //strict InsufficientMemoryException budget-exhaustion path is not provoked here: quotas are
        //environment-dependent.
        int[] sizes = [1, 16, 32, 64, 4095, 4096, 4097, 16384];

        foreach(int size in sizes)
        {
            using var owner = MemoryProtectionBacking.Allocate(size);
            Assert.HasCount(size, owner.Memory, $"An allocation of size '{size}' should return exactly '{size}' bytes.");

            //Fresh native memory is uninitialized; MemoryProtectionBacking must hand out zeroed
            //bytes regardless, so this is checked before anything is written.
            int firstNonZero = owner.Memory.Span.IndexOfAnyExcept((byte)0);
            Assert.IsLessThan(0, firstNonZero, $"An allocation of size '{size}' should hand out zeroed memory (first non-zero at '{firstNonZero}').");

            owner.Memory.Span.Fill(0xAB);
            Assert.AreEqual<byte>(0xAB, owner.Memory.Span[0], "First byte should be writable and readable.");
            Assert.AreEqual<byte>(0xAB, owner.Memory.Span[size - 1], "Last byte should be writable and readable.");
        }
    }


    /// <summary>Two live allocations of the same size do not share memory.</summary>
    [TestMethod]
    public void AllocationsAreIndependent()
    {
        //Two live locked allocations of the same size must be backed by distinct memory, never
        //aliasing, as AllocationsAreIndependent in SodiumBackingTests holds for guarded allocations.
        //Page-granular allocation (see MemoryProtectionBacking.Allocate) makes this hold: POSIX
        //mlock/munlock are not reference counted, so sharing a page would unlock the other
        //allocation.
        using var a = MemoryProtectionBacking.Allocate(32);
        using var b = MemoryProtectionBacking.Allocate(32);

        a.Memory.Span.Fill(0x11);
        b.Memory.Span.Fill(0x22);

        Assert.AreEqual<byte>(0x11, a.Memory.Span[0], "Independent allocations must not alias.");
        Assert.AreEqual<byte>(0x22, b.Memory.Span[0], "Independent allocations must not alias.");
    }


    /// <summary>A second <c>Dispose</c> of an owner does not throw.</summary>
    [TestMethod]
    public void DisposeIsIdempotent()
    {
        var owner = MemoryProtectionBacking.Allocate(32);
        owner.Memory.Span.Fill(0xFF);

        owner.Dispose();

        //Second dispose should not throw.
        owner.Dispose();
    }


    /// <summary>
    /// A disposed owner throws <see cref="ObjectDisposedException"/> from <c>Memory</c> and from <c>Pin</c>.
    /// </summary>
    [TestMethod]
    public void MemoryAccessAfterDisposeThrows()
    {
        var owner = MemoryProtectionBacking.Allocate(32);
        owner.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owner.Memory);

        //Pin carries its own dispose check, separate from the GetSpan path that Memory exercises;
        //a disposed owner must refuse to hand out a handle to freed, unlocked native memory.
        var manager = (MemoryManager<byte>)owner;
        Assert.ThrowsExactly<ObjectDisposedException>(() => manager.Pin());
    }


    /// <summary>
    /// <c>Pin</c> rejects a negative element index and one past the length, and accepts zero and the
    /// length itself.
    /// </summary>
    [TestMethod]
    public void PinBoundsAreValidated()
    {
        //Pin computes an address into locked native memory with plain pointer arithmetic, so its
        //bounds contract is safety-relevant: negative and beyond-length offsets are rejected, and
        //the documented boundary elementIndex == length is allowed (an empty tail slice pins at
        //the end without dereferencing it).
        using var owner = MemoryProtectionBacking.Allocate(64);
        var manager = (MemoryManager<byte>)owner;

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => manager.Pin(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => manager.Pin(65));

        using(manager.Pin(0)) { }

        using(manager.Pin(64)) { }
    }


    /// <summary>Bytes written through a pinned handle are visible through the owner's memory.</summary>
    [TestMethod]
    public unsafe void PinnedHandleAddressesTheAllocation()
    {
        using var owner = MemoryProtectionBacking.Allocate(64);
        var memory = owner.Memory;
        using var handle = memory.Pin();

        byte* pointer = (byte*)handle.Pointer;
        for(int i = 0; i < 64; i++)
        {
            pointer[i] = (byte)i;
        }

        for(int i = 0; i < 64; i++)
        {
            Assert.AreEqual((byte)i, memory.Span[i], $"Byte '{i}' written through the pinned handle should be visible via Memory.Span.");
        }
    }


    /// <summary>The handle from <c>Pin</c> at an element index points at that byte of the allocation.</summary>
    [TestMethod]
    public unsafe void PinAtANonZeroOffsetAddressesThatByte()
    {
        using var owner = MemoryProtectionBacking.Allocate(64);
        var manager = (MemoryManager<byte>)owner;

        //Fill through GetSpan with a position-dependent pattern so each byte is distinguishable.
        Span<byte> span = manager.GetSpan();
        for(int i = 0; i < span.Length; i++)
        {
            span[i] = (byte)i;
        }

        const int offset = 40;
        using MemoryHandle handle = manager.Pin(offset);

        byte* pointer = (byte*)handle.Pointer;
        Assert.AreEqual((byte)offset, pointer[0], "Pin(N) must address byte N, not byte 0.");
    }


    /// <summary>
    /// Concurrent disposals of one owner unlock and free its region once and leave the owner disposed.
    /// </summary>
    [TestMethod]
    public async Task ConcurrentDisposeFreesExactlyOnce()
    {
        //The owner's contract says concurrent disposals free exactly once (the pointer is claimed
        //by atomic exchange). Race several disposers through a start gate; the signal is the
        //absence of a double-unlock/double-free and the owner being disposed afterwards.
        var owner = MemoryProtectionBacking.Allocate(64);
        owner.Memory.Span.Fill(0xC3);

        using var startGate = new ManualResetEventSlim(false);
        var disposers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            startGate.Wait(TestContext.CancellationToken);
            owner.Dispose();
        }, TestContext.CancellationToken)).ToArray();

        startGate.Set();
        await Task.WhenAll(disposers).ConfigureAwait(false);

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owner.Memory,
            "The owner must be disposed after the concurrent disposals.");
    }


    /// <summary>
    /// The finalizer of a leaked owner zeroes, unlocks and frees its region without crashing the process.
    /// </summary>
    [TestMethod]
    public void FinalizerBackstopDoesNotCrash()
    {
        AllocateAndDrop();

        //The signal here is the absence of a crash, not an assertion: a leaked owner is released by
        //its finalizer, which zeroes, unlocks, and frees the region; surviving these collections
        //proves the finalizer freed the locked allocation exactly once.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }


    /// <summary>
    /// Allocates an owner and returns without disposing it or keeping a reference to it, which leaves
    /// the owner to its finalizer.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndDrop()
    {
        var owner = MemoryProtectionBacking.Allocate(32);
        owner.Memory.Span.Fill(0xEE);

        //There is no Dispose() and no retained reference beyond this frame: NoInlining keeps the
        //JIT from extending the owner's liveness into the caller, so it becomes finalizable as soon as
        //this method returns.
    }


    /// <summary>
    /// A pool without native degradation that is wired to <see cref="MemoryProtectionBacking"/> serves a
    /// native rent of exactly the requested size.
    /// </summary>
    [TestMethod]
    public void StrictPoolServesNativeRentsThroughLockedMemory()
    {
        //The pool is strict: allowNativeDegradation is not set. A MemoryProtectionBacking-wired
        //backing must serve Native directly rather than degrading, matching
        //WiredNativeBackingServesNativeEvenWhenDegradationDisallowed in BaseMemoryPoolTests.
        using var pool = new BaseMemoryPool(nativeBacking: MemoryProtectionBacking.Allocate);
        using var owner = pool.Rent(32, AllocationKind.Native);

        Assert.HasCount(32, owner.Memory, "Rent should return exactly the requested size.");

        owner.Memory.Span.Fill(0x5A);
        Assert.AreEqual<byte>(0x5A, owner.Memory.Span[0]);
        Assert.AreEqual<byte>(0x5A, owner.Memory.Span[31]);
    }


    /// <summary>
    /// Eight protected-slab rents within one slab's capacity share a single locked region, their
    /// segments do not alias, and <c>TrimExcess</c> reclaims the region once all are returned.
    /// </summary>
    [TestMethod]
    public void ProtectedSlabModeWorksOverLockedRegion()
    {
        //One locked region backs a whole slab: capacity 8 means eight 32-byte rents must share a
        //single MemoryProtectionBacking.Allocate call, which a counting wrapper delegate verifies
        //before the segments are checked for aliasing.
        int callCount = 0;
        IMemoryOwner<byte> CountingAllocate(int size)
        {
            Interlocked.Increment(ref callCount);

            return MemoryProtectionBacking.Allocate(size);
        }

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 8,
            nativeBacking: CountingAllocate,
            nativeRentMode: NativeRentMode.ProtectedSlab);

        var rentals = new List<IMemoryOwner<byte>>();
        for(int i = 0; i < 8; i++)
        {
            rentals.Add(pool.Rent(32, AllocationKind.Native));
        }

        Assert.AreEqual(1, callCount, "Eight rents within one slab's capacity should share a single locked backing region.");

        for(int i = 0; i < rentals.Count; i++)
        {
            rentals[i].Memory.Span.Fill((byte)(i + 1));
        }

        for(int i = 0; i < rentals.Count; i++)
        {
            Assert.AreEqual<byte>((byte)(i + 1), rentals[i].Memory.Span[0], "Distinct segments of the shared locked region must not alias.");
            Assert.AreEqual<byte>((byte)(i + 1), rentals[i].Memory.Span[31], "Distinct segments of the shared locked region must not alias.");
        }

        foreach(var rental in rentals)
        {
            rental.Dispose();
        }

        int reclaimed = pool.TrimExcess();
        Assert.IsGreaterThanOrEqualTo(1, reclaimed, "TrimExcess should reclaim the idle protected native slab over the locked region.");
    }


    /// <summary>
    /// The <c>Rent</c> activity of a native rent served by a wired backing carries the allocation kind
    /// <c>Native</c>, no requested-kind tag and no degradation event.
    /// </summary>
    [TestMethod]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The analyzer reports a false positive on testRoot.")]
    public void NativeRentEmitsNoDegradationTelemetry()
    {
        //This is the non-degraded counterpart of DegradedNativeRentReportsEffectiveKindAndEmitsEvent in
        //BaseMemoryPoolTests: a MemoryProtectionBacking-wired strict pool serves Native directly, so the
        //Rent activity must report the effective kind as Native with no degradation markers.
        Activity.Current = null;

        using var testRoot = new Activity(nameof(NativeRentEmitsNoDegradationTelemetry));
        testRoot.Start();
        var testTraceId = testRoot.TraceId;

        var activities = new List<Activity>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BaseMemoryPool",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if(activity.TraceId == testTraceId)
                {
                    activities.Add(activity);
                }
            }
        };

        ActivitySource.AddActivityListener(activityListener);

        using var pool = new BaseMemoryPool(nativeBacking: MemoryProtectionBacking.Allocate);

        using(pool.Rent(32, AllocationKind.Native)) { }

        testRoot.Stop();

        var rentActivity = activities.FirstOrDefault(a => a.OperationName == "Rent");
        Assert.IsNotNull(rentActivity, "Should have captured the Rent lifecycle activity.");

        var allocationKindTag = rentActivity.GetTagItem("allocationKind");
        Assert.IsNotNull(allocationKindTag, "The lifecycle activity must carry the allocationKind tag.");
        Assert.AreEqual("Native", allocationKindTag.ToString(),
            "Telemetry must record the effective kind as Native when a backing is wired.");
        Assert.IsNull(rentActivity.GetTagItem("requestedAllocationKind"),
            "A non-degraded Native rent must not carry a requestedAllocationKind tag.");

        Assert.DoesNotContain(e => e.Name == "AllocationKindDegraded", rentActivity.Events, "A non-degraded Native rent must not emit an AllocationKindDegraded event.");
    }


    /// <summary>
    /// <c>Allocator</c> allocates the requested size and is the same delegate instance on every read.
    /// </summary>
    [TestMethod]
    public void AllocatorDelegateAllocates()
    {
        using var owner = MemoryProtectionBacking.Allocator(24);
        Assert.HasCount(24, owner.Memory, "The cached Allocator delegate should behave exactly like Allocate.");

        //Allocator is a cached delegate instance, not a fresh method-group conversion per read;
        //the locals keep the identity check from reading as a constant-true assertion (MSTEST0032).
        var firstRead = MemoryProtectionBacking.Allocator;
        var secondRead = MemoryProtectionBacking.Allocator;
        Assert.AreSame(firstRead, secondRead);
    }
}
