using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Tests;

/// <summary>
/// Behavioral and concurrency tests for <see cref="BaseMemoryPool"/> across the <see cref="AllocationKind"/>
/// dimension: exact-size rents, zeroize-on-return, native backing injection and strict degradation,
/// <c>TrimExcess</c>, lifecycle tracing and metrics, and cross-thread rent/return.
/// </summary>
[TestClass]
public sealed class BaseMemoryPoolTests
{
    /// <summary>The context of the running test.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A stand-in for a real native owner: a managed array, enough to prove the native backing seam is
    /// invoked and that the returned memory is exactly the requested size and usable.
    /// </summary>
    private sealed class ArrayBackedNativeOwner(int size): IMemoryOwner<byte>
    {
        /// <summary>The managed array that stands in for native memory.</summary>
        private readonly byte[] buffer = new byte[size];

        /// <summary>The whole backing array.</summary>
        public Memory<byte> Memory => buffer;

        /// <summary>Clears the backing array.</summary>
        public void Dispose() => Array.Clear(buffer);
    }


    /// <summary>
    /// A backing owner whose Dispose always throws, standing in for a misbehaving native backing (a
    /// third-party allocator, or a locked-memory release that fails).
    /// </summary>
    private sealed class ThrowingOnDisposeOwner(int size): IMemoryOwner<byte>
    {
        /// <summary>The managed array that stands in for native memory.</summary>
        private readonly byte[] buffer = new byte[size];

        /// <summary>The whole backing array.</summary>
        public Memory<byte> Memory => buffer;

        /// <summary>Throws <see cref="InvalidOperationException"/> on every call.</summary>
        public void Dispose() => throw new InvalidOperationException("Simulated backing dispose failure.");
    }


    /// <summary>An allocator that serves Native requests from managed arrays and counts how often it is called.</summary>
    private static NativeBackingAllocator CountingBacking(StrongBox<int> callCount)
    {
        return size =>
        {
            Interlocked.Increment(ref callCount.Value);

            return new ArrayBackedNativeOwner(size);
        };
    }


    /// <summary>
    /// Builds a pool whose Native tier is wired, so the AllocationKind.Native data rows exercise
    /// the injected backing path rather than degrading to Pinned.
    /// </summary>
    private static BaseMemoryPool NewWiredPool()
    {
        return new BaseMemoryPool(CountingBacking(new StrongBox<int>(0)));
    }


    /// <summary>A rent of each allocation kind returns a buffer of exactly the requested size.</summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public void RentReturnsExactBufferSizeForKind(AllocationKind kind)
    {
        using var pool = NewWiredPool();

        int[] testSizes = [1, 16, 32, 64, 128, 256, 512, 1024];

        foreach(int size in testSizes)
        {
            using var buffer = pool.Rent(size, kind);
            Assert.HasCount(size, buffer.Memory, $"Buffer size should be exactly '{size}' bytes for '{kind}'.");
        }
    }


    /// <summary>
    /// A rent without an allocation kind returns a writable buffer of exactly the requested size.
    /// </summary>
    [TestMethod]
    public void DefaultRentIsManagedAndExactSize()
    {
        using var pool = new BaseMemoryPool();
        using var buffer = pool.Rent(37);

        Assert.HasCount(37, buffer.Memory);

        buffer.Memory.Span.Fill(0xAB);
        Assert.AreEqual<byte>(0xAB, buffer.Memory.Span[0]);
        Assert.AreEqual<byte>(0xAB, buffer.Memory.Span[36]);
    }


    /// <summary>Ten simultaneous rents of one size each return a buffer of exactly that size.</summary>
    [TestMethod]
    public void RentReusesSlabsForSameSize()
    {
        using var pool = new BaseMemoryPool();
        const int bufferSize = 64;
        const int rentCount = 10;

        var buffers = new List<IMemoryOwner<byte>>();

        try
        {
            for(int i = 0; i < rentCount; i++)
            {
                buffers.Add(pool.Rent(bufferSize));
            }

            foreach(var buffer in buffers)
            {
                Assert.HasCount(bufferSize, buffer.Memory);
            }
        }
        finally
        {
            foreach(var buffer in buffers)
            {
                buffer.Dispose();
            }
        }
    }


    /// <summary>
    /// Ten simultaneous rents of one size and kind each return a buffer of exactly that size.
    /// </summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public void RentReusesSlabsForSameSizeAndKind(AllocationKind kind)
    {
        using var pool = NewWiredPool();
        const int bufferSize = 64;
        const int rentCount = 10;

        var buffers = new List<IMemoryOwner<byte>>();

        try
        {
            for(int i = 0; i < rentCount; i++)
            {
                buffers.Add(pool.Rent(bufferSize, kind));
            }

            foreach(var buffer in buffers)
            {
                Assert.HasCount(bufferSize, buffer.Memory);
            }
        }
        finally
        {
            foreach(var buffer in buffers)
            {
                buffer.Dispose();
            }
        }
    }


    /// <summary>A second dispose of a rented buffer does not throw.</summary>
    [TestMethod]
    public void DoubleDisposeIsIdempotent()
    {
        using var pool = new BaseMemoryPool();
        var buffer = pool.Rent(32);

        buffer.Memory.Span.Fill(0xFF);
        buffer.Dispose();

        //Second dispose should not throw.
        buffer.Dispose();
    }


    /// <summary>A rent that follows a return of the same size and kind reads as zeros.</summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public void ReturnedMemoryIsZeroedForKind(AllocationKind kind)
    {
        //Wire a native backing whose stand-in owner clears on dispose, so the Native row holds the
        //same zeroize-on-return invariant the slab-pooled kinds enforce.
        using var pool = new BaseMemoryPool(
            new Meter("Test", "1.0.0"),
            capacityStrategy: _ => 1,
            nativeBacking: CountingBacking(new StrongBox<int>(0)));

        //Rent, fill with a recognizable pattern, and return.
        var first = pool.Rent(32, kind);
        first.Memory.Span.Fill(0xDE);
        first.Dispose();

        //Rent again (same size + kind reuses the slab segment for the pooled kinds) and verify zeroed.
        using var second = pool.Rent(32, kind);
        Assert.AreEqual(-1, second.Memory.Span.IndexOfAnyExcept((byte)0), $"Returned memory must be zeroed for security ('{kind}').");
    }


    /// <summary>
    /// A rent of one byte succeeds, and a rent of zero or of a negative size throws
    /// <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    [TestMethod]
    public void RentHandlesEdgeCases()
    {
        using var pool = new BaseMemoryPool();

        using(var buffer = pool.Rent(1))
        {
            Assert.HasCount(1, buffer.Memory);
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pool.Rent(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pool.Rent(-1));
    }


    /// <summary>
    /// A rent of zero or of a negative size throws <see cref="ArgumentOutOfRangeException"/> for each
    /// allocation kind.
    /// </summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public void RentByKindRejectsNonPositiveSizes(AllocationKind kind)
    {
        using var pool = NewWiredPool();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pool.Rent(0, kind));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pool.Rent(-1, kind));
    }


    /// <summary>
    /// A rent whose buffer size times the slab capacity exceeds the maximum array length throws
    /// <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    [TestMethod]
    public void RentRejectsASlabWhoseBackingWouldOverflowAnArray()
    {
        //A buffer size whose product with the slab capacity exceeds the maximum array length is rejected
        //before any allocation: the 64-bit bound check fails fast, so the int multiply can never wrap into a
        //too-small backing that a later segment slice would read past. The capacity strategy returns two, so
        //a near-int.MaxValue buffer size makes the product overflow an int while staying allocation-free.
        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 2);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => pool.Rent(int.MaxValue));
    }


    /// <summary>A rent from a disposed pool throws <see cref="ObjectDisposedException"/>.</summary>
    [TestMethod]
    public void RentThrowsWhenPoolDisposed()
    {
        var pool = new BaseMemoryPool();
        pool.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => pool.Rent(32));
    }


    /// <summary>
    /// A rent of each allocation kind from a disposed pool throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public void RentByKindThrowsWhenPoolDisposed(AllocationKind kind)
    {
        var pool = NewWiredPool();
        pool.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => pool.Rent(32, kind));
    }


    /// <summary>Disposing a rental after its pool is disposed does not throw.</summary>
    [TestMethod]
    public void DisposingRentalAfterPoolDisposedDoesNotThrow()
    {
        var pool = new BaseMemoryPool();
        var owner = pool.Rent(32);
        owner.Memory.Span.Fill(0xCC);

        //Disposing the pool clears all slabs while a rental is still active.
        pool.Dispose();

        //The rental's Dispose calls Pool.Return on an already-disposed slab.
        //This must not throw — the error is caught internally and the lifecycle
        //activity records an error status instead.
        owner.Dispose();
    }


    /// <summary>Disposing a native rental after its pool is disposed does not throw.</summary>
    [TestMethod]
    public void DisposingNativeRentalAfterPoolDisposedDoesNotThrow()
    {
        var pool = NewWiredPool();
        var owner = pool.Rent(32, AllocationKind.Native);
        owner.Memory.Span.Fill(0xCC);

        pool.Dispose();

        //The native owner releases its own memory; the pool-side return accounting is skipped
        //when the pool's meter is gone.
        owner.Dispose();
    }


    /// <summary>
    /// Disposing a rental after its pool is disposed records an error status with a description on the Rent
    /// lifecycle activity, and a second dispose does not throw.
    /// </summary>
    [TestMethod]
    public void DisposingRentalAfterPoolDisposedRecordsErrorStatusOnActivity()
    {
        //Disposing the pool disposes the managed Slab too, so returning the still-outstanding rental hits
        //SlabMemoryOwner.Dispose's catch(ObjectDisposedException): the lifecycle activity must record the
        //error status and description the code sets there, and the owner dispose itself must not throw.
        Activity.Current = null;

        using var testRoot = new Activity(nameof(DisposingRentalAfterPoolDisposedRecordsErrorStatusOnActivity));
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

        var pool = new BaseMemoryPool();
        var owner = pool.Rent(32);

        pool.Dispose();

        //This must not throw: the ObjectDisposedException from the disposed Slab is caught internally.
        owner.Dispose();

        testRoot.Stop();

        var rentActivity = activities.FirstOrDefault(a => a.OperationName == "Rent");
        Assert.IsNotNull(rentActivity, "Should have captured the Rent lifecycle activity.");
        Assert.AreEqual(ActivityStatusCode.Error, rentActivity.Status,
            "A return against an already-disposed slab must record an error status on the lifecycle activity.");
        Assert.IsFalse(string.IsNullOrEmpty(rentActivity.StatusDescription),
            "The error status must carry the caught ObjectDisposedException's message as its description.");
        Assert.Contains("disposed", rentActivity.StatusDescription!, "The description should name the disposed-object failure.");

        //A second dispose must remain safe even after the catch path already ran.
        owner.Dispose();
    }


    /// <summary>
    /// Disposing a per-rent native rental after its pool is disposed records the Ok status with no
    /// description on the Rent lifecycle activity.
    /// </summary>
    [TestMethod]
    public void DisposingNativeRentalAfterPoolDisposedRecordsOkStatusOnActivity()
    {
        //Per-rent isolated native rentals are never slab-pooled, so pool disposal does not touch them: the
        //owner's Dispose runs Inner.Dispose() and then Pool.ReturnNative(), which only records the return
        //counter, and a disposed meter ignores that measurement. The happy path runs to completion and the
        //lifecycle activity records Ok with no description.
        Activity.Current = null;

        using var testRoot = new Activity(nameof(DisposingNativeRentalAfterPoolDisposedRecordsOkStatusOnActivity));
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

        var pool = NewWiredPool();
        var owner = pool.Rent(32, AllocationKind.Native);

        pool.Dispose();

        owner.Dispose();

        testRoot.Stop();

        var rentActivity = activities.FirstOrDefault(a => a.OperationName == "Rent");
        Assert.IsNotNull(rentActivity, "Should have captured the Rent lifecycle activity.");
        Assert.AreEqual(ActivityStatusCode.Ok, rentActivity.Status,
            "A per-rent isolated native return after pool disposal completes normally and records Ok.");
        Assert.IsNull(rentActivity.StatusDescription, "The Ok status is set without a description.");

        //A second dispose must remain safe.
        owner.Dispose();
    }


    /// <summary>
    /// An exception from the backing owner's Dispose propagates to the caller, the rental is marked disposed,
    /// and the active-rentals metric reads zero.
    /// </summary>
    [TestMethod]
    public void ThrowingNativeBackingDisposePropagatesButStillMarksOwnerDisposed()
    {
        //When a backing owner's own Dispose throws, NativeMemoryOwner.Dispose's outer catch(Exception) records
        //an error status and rethrows, but the finally still marks the owner disposed, so a caller that
        //observes and swallows the exception is left with a safely-disposed owner, not a half-open one.
        //Per-rent isolated native rentals never increment the active-rentals metric in the first place (only
        //the pooled/protected-slab tiers do), so it must read zero both before and after this failure.
        using var meter = new Meter(BaseMemoryPoolMetrics.MeterName, "1.0.0");
        int activeRentals = -1;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(instrument.Meter == meter && instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolActiveRentals)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, state) =>
        {
            activeRentals = measurement;
        });
        listener.Start();

        using var pool = new BaseMemoryPool(meter, nativeBacking: size => new ThrowingOnDisposeOwner(size));
        var owner = pool.Rent(32, AllocationKind.Native);

        Assert.ThrowsExactly<InvalidOperationException>(() => owner.Dispose());

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owner.Memory,
            "The finally block must mark the owner disposed even though Dispose itself threw.");

        listener.RecordObservableInstruments();

        Assert.AreEqual(0, activeRentals,
            "Per-rent isolated native rentals never increment the active-rentals metric, so it stays at zero.");
    }


    /// <summary><c>TrimExcess</c> on a disposed pool throws <see cref="ObjectDisposedException"/>.</summary>
    [TestMethod]
    public void TrimExcessThrowsWhenPoolDisposed()
    {
        var pool = new BaseMemoryPool();
        pool.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => pool.TrimExcess());
    }


    /// <summary>
    /// <see cref="BaseMemoryPool.Shared"/> returns the same instance on every read, and that instance serves
    /// rents.
    /// </summary>
    [TestMethod]
    public void SharedReturnsSingletonInstance()
    {
        var first = BaseMemoryPool.Shared;
        var second = BaseMemoryPool.Shared;

        Assert.AreSame(first, second, "Shared should return the same instance.");

        using var buffer = first.Rent(64);
        Assert.HasCount(64, buffer.Memory);
    }


    /// <summary>The default capacity strategy gives smaller buffer sizes more segments per slab.</summary>
    [TestMethod]
    public void DefaultCapacityStrategyReturnsMoreSegmentsForSmallerSizes()
    {
        int smallCapacity = BaseMemoryPool.DefaultCapacityStrategy(32);
        int mediumCapacity = BaseMemoryPool.DefaultCapacityStrategy(128);
        int largeCapacity = BaseMemoryPool.DefaultCapacityStrategy(8192);

        Assert.IsGreaterThan(mediumCapacity, smallCapacity,
            "Small buffers should get more segments per slab than medium buffers.");
        Assert.IsGreaterThan(largeCapacity, mediumCapacity,
            "Medium buffers should get more segments per slab than large buffers.");
    }


    /// <summary>
    /// The default capacity strategy yields 32, 16, 8 and 4 segments per slab, and the tiers end at the
    /// segment sizes 64, 256 and 4096.
    /// </summary>
    [TestMethod]
    [DataRow(64, 32)]
    [DataRow(65, 16)]
    [DataRow(256, 16)]
    [DataRow(257, 8)]
    [DataRow(4096, 8)]
    [DataRow(4097, 4)]
    public void DefaultCapacityStrategyTierBoundaries(int segmentSize, int expectedCapacity)
    {
        Assert.AreEqual(expectedCapacity, BaseMemoryPool.DefaultCapacityStrategy(segmentSize),
            $"Segment size '{segmentSize}' should fall in the tier that yields '{expectedCapacity}' segments per slab.");
    }


    /// <summary>The pool calls a custom capacity strategy for each slab it creates.</summary>
    [TestMethod]
    public void CustomCapacityStrategyIsUsed()
    {
        int strategyCallCount = 0;

        int customStrategy(int segmentSize)
        {
            Interlocked.Increment(ref strategyCallCount);
            return 2;
        }

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: customStrategy);

        //Rent three buffers of the same size to force slab creation and overflow.
        using var b1 = pool.Rent(32);
        using var b2 = pool.Rent(32);
        using var b3 = pool.Rent(32);

        //The strategy should have been invoked at least twice (first slab holds 2, second slab for the third rent).
        Assert.IsGreaterThanOrEqualTo(2, strategyCallCount,
            $"Custom strategy should have been called at least twice, was called '{strategyCallCount}' times.");
    }


    /// <summary><c>TrimExcess</c> reclaims slabs whose segments are all returned.</summary>
    [TestMethod]
    public void TrimExcessReclaimsUnusedSlabs()
    {
        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 2);

        //Hold three buffers simultaneously to force creation of a second slab (capacity 2 per slab).
        var b1 = pool.Rent(32);
        var b2 = pool.Rent(32);
        var b3 = pool.Rent(32);

        //Return all buffers so both slabs become fully available.
        b1.Dispose();
        b2.Dispose();
        b3.Dispose();

        int reclaimed = pool.TrimExcess();
        Assert.IsGreaterThan(0, reclaimed, "TrimExcess should reclaim at least one unused slab.");
    }


    /// <summary><c>TrimExcess</c> reclaims nothing from a slab that has an active rental.</summary>
    [TestMethod]
    public void TrimExcessDoesNotReclaimSlabsWithActiveRentals()
    {
        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 2);

        //Keep a rental alive so the slab cannot be reclaimed.
        using var active = pool.Rent(32);

        int reclaimed = pool.TrimExcess();
        Assert.AreEqual(0, reclaimed, "TrimExcess should not reclaim slabs with active rentals.");
    }


    /// <summary>A rent after <c>TrimExcess</c> returns a buffer of the requested size.</summary>
    [TestMethod]
    public void RentWorksAfterTrimExcess()
    {
        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 2);

        //Create slabs, return everything, then trim.
        var b1 = pool.Rent(64);
        var b2 = pool.Rent(64);
        b1.Dispose();
        b2.Dispose();
        pool.TrimExcess();

        //Pool should create fresh slabs on demand after trimming.
        using var afterTrim = pool.Rent(64);
        Assert.HasCount(64, afterTrim.Memory, "Rent should work after TrimExcess reclaims slabs.");
    }


    /// <summary>
    /// A native rent from a degrading pool with no backing wired returns a writable buffer of the requested
    /// size.
    /// </summary>
    [TestMethod]
    public void NativeRequestDegradesToPinnedWhenNoBackingWired()
    {
        using var pool = new BaseMemoryPool(allowNativeDegradation: true);
        using var owner = pool.Rent(32, AllocationKind.Native);

        Assert.HasCount(32, owner.Memory);

        owner.Memory.Span.Fill(0xAB);
        Assert.AreEqual<byte>(0xAB, owner.Memory.Span[31]);
    }


    /// <summary>An injected native backing serves a native rent at exactly the requested size.</summary>
    [TestMethod]
    public void InjectedNativeBackingServesNativeRequests()
    {
        var callCount = new StrongBox<int>(0);

        using var pool = new BaseMemoryPool(CountingBacking(callCount));
        using var owner = pool.Rent(24, AllocationKind.Native);

        Assert.IsGreaterThanOrEqualTo(1, callCount.Value, "A wired native backing must serve AllocationKind.Native.");
        Assert.HasCount(24, owner.Memory);
    }


    /// <summary>
    /// Each per-rent native rental calls the backing once and gets memory that no other rental aliases.
    /// </summary>
    [TestMethod]
    public void NativeRentalsAreNotSlabPooled()
    {
        //Each Native rent calls the backing afresh; two concurrent rents must invoke it twice and
        //yield independent buffers.
        var callCount = new StrongBox<int>(0);

        using var pool = new BaseMemoryPool(CountingBacking(callCount));

        using var a = pool.Rent(32, AllocationKind.Native);
        using var b = pool.Rent(32, AllocationKind.Native);

        Assert.AreEqual(2, callCount.Value, "Native rentals are allocated per rent, not slab-pooled.");

        a.Memory.Span.Fill(0x11);
        b.Memory.Span.Fill(0x22);

        Assert.AreEqual<byte>(0x11, a.Memory.Span[0], "Native buffers must not alias.");
        Assert.AreEqual<byte>(0x22, b.Memory.Span[0], "Native buffers must not alias.");
    }


    /// <summary>
    /// A native rent throws <see cref="InvalidOperationException"/> when no backing is wired and degradation
    /// is disallowed.
    /// </summary>
    [TestMethod]
    public void NativeRequestThrowsWhenDegradationDisallowedAndNoBackingWired()
    {
        //With no backing wired and degradation disallowed, the Native request must throw rather than
        //hand back weaker (Pinned) memory.
        using var pool = new BaseMemoryPool(allowNativeDegradation: false);

        Assert.ThrowsExactly<InvalidOperationException>(() => pool.Rent(32, AllocationKind.Native));
    }


    /// <summary>A wired native backing serves a native rent when degradation is disallowed.</summary>
    [TestMethod]
    public void WiredNativeBackingServesNativeEvenWhenDegradationDisallowed()
    {
        //Disallowing degradation only governs the no-backing case; a wired backing still serves Native.
        var callCount = new StrongBox<int>(0);

        using var pool = new BaseMemoryPool(CountingBacking(callCount), allowNativeDegradation: false);
        using var owner = pool.Rent(48, AllocationKind.Native);

        Assert.HasCount(48, owner.Memory);
        Assert.AreEqual(1, callCount.Value, "A wired native backing must serve Native even when degradation is disallowed.");
    }


    /// <summary>
    /// A degraded native rent tags the Rent activity with the effective kind Pinned and the requested kind
    /// Native, and emits an <c>AllocationKindDegraded</c> event that carries both.
    /// </summary>
    [TestMethod]
    public void DegradedNativeRentReportsEffectiveKindAndEmitsEvent()
    {
        //A default (degrading) pool with no backing wired must record the effective kind (Pinned) on the
        //Rent activity, flag the requested kind (Native), and emit the degradation event, so an operator
        //sees the kind that was served.
        Activity.Current = null;

        using var testRoot = new Activity(nameof(DegradedNativeRentReportsEffectiveKindAndEmitsEvent));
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

        using var pool = new BaseMemoryPool(allowNativeDegradation: true);

        using(pool.Rent(32, AllocationKind.Native)) { }

        testRoot.Stop();

        var rentActivity = activities.FirstOrDefault(a => a.OperationName == "Rent");
        Assert.IsNotNull(rentActivity, "Should have captured the Rent lifecycle activity.");

        var allocationKindTag = rentActivity.GetTagItem("allocationKind");
        Assert.IsNotNull(allocationKindTag, "The lifecycle activity must carry the allocationKind tag.");
        Assert.AreEqual("Pinned", allocationKindTag.ToString(),
            "Telemetry must record the effective kind (Pinned), not the requested Native.");
        var requestedAllocationKindTag = rentActivity.GetTagItem("requestedAllocationKind");
        Assert.IsNotNull(requestedAllocationKindTag, "The lifecycle activity must carry the requestedAllocationKind tag.");
        Assert.AreEqual("Native", requestedAllocationKindTag.ToString(),
            "Telemetry must preserve the originally requested kind (Native).");

        Assert.Contains(e => e.Name == "AllocationKindDegraded", rentActivity.Events, "A degraded Native rent must emit an AllocationKindDegraded event.");

        ActivityEvent degradationEvent = rentActivity.Events.First(e => e.Name == "AllocationKindDegraded");
        Assert.Contains(new KeyValuePair<string, object?>("requested", "Native"), degradationEvent.Tags,
            "The degradation event must tag the originally requested kind.");
        Assert.Contains(new KeyValuePair<string, object?>("effective", "Pinned"), degradationEvent.Tags,
            "The degradation event must tag the effective kind served.");
    }


    /// <summary>A pool with tracing disabled starts no activity for a rent.</summary>
    [TestMethod]
    public void TracingCanBeDisabled()
    {
        //The BaseMemoryPool ActivitySource is process-wide, so test classes running in parallel start
        //Rent activities of their own; only activities under this test's trace count as evidence.
        Activity.Current = null;

        using var testRoot = new Activity(nameof(TracingCanBeDisabled));
        testRoot.Start();
        var testTraceId = testRoot.TraceId;

        var activities = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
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

        ActivitySource.AddActivityListener(listener);

        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            tracingEnabled: false);

        using(pool.Rent(32)) { }

        testRoot.Stop();

        Assert.IsEmpty(activities,
            "No activities should be created when tracing is disabled.");
    }


    /// <summary>
    /// Two live rentals of different sizes report two slabs and the total memory the default capacity
    /// strategy allocates for them.
    /// </summary>
    [TestMethod]
    public async Task MetricsAreReportedCorrectly()
    {
        using var meter = new Meter(BaseMemoryPoolMetrics.MeterName, "1.0.0");
        var reportedMetrics = new ConcurrentDictionary<string, long>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(instrument.Meter == meter)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            reportedMetrics.AddOrUpdate(instrument.Name, measurement, (_, _) => measurement);
        });

        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, state) =>
        {
            reportedMetrics.AddOrUpdate(instrument.Name, measurement, (_, _) => measurement);
        });

        listener.Start();

        using var pool = new BaseMemoryPool(meter);

        using(pool.Rent(100))
        {
            using(pool.Rent(200))
            {
                listener.RecordObservableInstruments();
                await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(false);

                bool isTotalSlabsReported = reportedMetrics.TryGetValue(BaseMemoryPoolMetrics.BaseMemoryPoolTotalSlabs, out long totalSlabs);
                Assert.IsTrue(isTotalSlabsReported, "TotalSlabs metric should be reported.");
                Assert.AreEqual(2, totalSlabs, "Should have created two slabs for different buffer sizes.");

                bool isTotalMemoryReported = reportedMetrics.TryGetValue(BaseMemoryPoolMetrics.BaseMemoryPoolTotalMemoryAllocated, out long totalMemory);
                Assert.IsTrue(isTotalMemoryReported, "TotalMemoryAllocated metric should be reported.");

                //Expected memory uses the default capacity strategy.
                int expectedCapacity100 = BaseMemoryPool.DefaultCapacityStrategy(100);
                int expectedCapacity200 = BaseMemoryPool.DefaultCapacityStrategy(200);
                long expectedMemory = (100 * expectedCapacity100) + (200 * expectedCapacity200);
                Assert.AreEqual(expectedMemory, totalMemory, "Total memory should match expected allocation.");
            }
        }
    }


    /// <summary>
    /// Returning every rental brings the active-rentals metric to zero and records one return operation per
    /// rental, and <c>TrimExcess</c> then brings the slab and allocated-memory metrics to zero.
    /// </summary>
    [TestMethod]
    public async Task MetricsReturnToBaselineAfterReturnAndTrimExcess()
    {
        using var meter = new Meter(BaseMemoryPoolMetrics.MeterName, "1.0.0");
        var reportedMetrics = new ConcurrentDictionary<string, long>();
        long returnOperationsTotal = 0;

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(instrument.Meter == meter)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolReturnOperationsTotal)
            {
                returnOperationsTotal += measurement;

                return;
            }

            reportedMetrics.AddOrUpdate(instrument.Name, measurement, (_, _) => measurement);
        });

        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, state) =>
        {
            reportedMetrics.AddOrUpdate(instrument.Name, measurement, (_, _) => measurement);
        });

        listener.Start();

        using var pool = new BaseMemoryPool(meter);

        //Two different sizes force two distinct slabs, mirroring MetricsAreReportedCorrectly.
        var first = pool.Rent(100);
        var second = pool.Rent(200);

        listener.RecordObservableInstruments();
        await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(2L, reportedMetrics[BaseMemoryPoolMetrics.BaseMemoryPoolActiveRentals],
            "Two live rentals should report two active rentals.");

        first.Dispose();
        second.Dispose();

        listener.RecordObservableInstruments();
        await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0L, reportedMetrics[BaseMemoryPoolMetrics.BaseMemoryPoolActiveRentals],
            "Returning every rental should bring active rentals back to zero.");
        Assert.AreEqual(2L, returnOperationsTotal, "Each returned rental must record a return operation.");

        int reclaimed = pool.TrimExcess();
        Assert.IsGreaterThan(0, reclaimed, "TrimExcess should reclaim the now-idle slabs.");

        listener.RecordObservableInstruments();
        await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(false);

        Assert.AreEqual(0L, reportedMetrics[BaseMemoryPoolMetrics.BaseMemoryPoolTotalSlabs],
            "TrimExcess should reclaim every idle slab, bringing TotalSlabs back to zero.");
        Assert.AreEqual(0L, reportedMetrics[BaseMemoryPoolMetrics.BaseMemoryPoolTotalMemoryAllocated],
            "TrimExcess should release every idle slab's backing memory, bringing TotalMemoryAllocated back to zero.");
    }


    /// <summary>
    /// Each rental produces one Rent activity that carries its buffer size, and no Dispose activity.
    /// </summary>
    [TestMethod]
    public void TracingRecordsSingleLifecycleActivityPerRental()
    {
        Activity.Current = null;

        using var testRoot = new Activity("TestRoot").Start();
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

        using var pool = new BaseMemoryPool();

        using(pool.Rent(100)) { }
        using(pool.Rent(200)) { }

        testRoot.Stop();

        //Each rental lifecycle is one "Rent" activity.
        var rentActivities = activities.Where(a => a.OperationName == "Rent").ToList();
        Assert.HasCount(2, rentActivities, "Should have exactly two lifecycle activities.");

        var firstRent = rentActivities.FirstOrDefault(a => a.GetTagItem("bufferSize")?.ToString() == "100");
        var secondRent = rentActivities.FirstOrDefault(a => a.GetTagItem("bufferSize")?.ToString() == "200");

        Assert.IsNotNull(firstRent, "Should have lifecycle activity for 100-byte buffer.");
        Assert.IsNotNull(secondRent, "Should have lifecycle activity for 200-byte buffer.");

        //No separate dispose activities should exist.
        Assert.DoesNotContain(a => a.OperationName == "Dispose", activities,
            "Single-activity model should not create separate dispose activities.");
    }


    /// <summary>The Rent lifecycle activity is a child of the activity that is ambient at the rent.</summary>
    [TestMethod]
    public async Task TracingMaintainsParentChildRelationships()
    {
        Activity.Current = null;

        var capturedActivities = new ConcurrentBag<Activity>();

        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => capturedActivities.Add(activity)
        };

        ActivitySource.AddActivityListener(listener);

        using var parentSource = new ActivitySource("TestSource");
        using var parentActivity = parentSource.StartActivity("ParentActivity", ActivityKind.Internal);

        Assert.IsNotNull(parentActivity, "Parent activity should be created.");

        var expectedTraceId = parentActivity.TraceId;

        using var pool = new BaseMemoryPool();

        using(pool.Rent(100))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.CancellationToken).ConfigureAwait(false);

        var activities = capturedActivities
            .Where(a => a.TraceId == expectedTraceId)
            .ToList();

        TestContext.WriteLine($"Activities from this test run: '{activities.Count}'.");
        foreach(var act in activities)
        {
            TestContext.WriteLine($"Activity: '{act.OperationName}', SpanId: '{act.SpanId}', ParentSpanId: '{act.ParentSpanId}'.");
        }

        var rentAct = activities.FirstOrDefault(a => a.OperationName == "Rent");
        Assert.IsNotNull(rentAct, "Should have captured the lifecycle activity.");

        Assert.AreEqual(parentActivity.SpanId, rentAct.ParentSpanId,
            "Lifecycle activity should be a child of the parent activity.");
    }


    /// <summary>
    /// The Rent lifecycle activity is ambient while a rental is held, and disposing the rental restores the
    /// caller's activity as the ambient one, across an await as well.
    /// </summary>
    [TestMethod]
    public async Task DisposeRestoresAmbientActivityToParent()
    {
        Activity.Current = null;

        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };

        ActivitySource.AddActivityListener(listener);

        using var parentSource = new ActivitySource("TestSource");
        using var parentActivity = parentSource.StartActivity("CallerActivity", ActivityKind.Internal);

        Assert.IsNotNull(parentActivity, "Parent activity should be created.");
        Assert.AreSame(parentActivity, Activity.Current,
            "Parent should be the ambient activity before rent.");

        using var pool = new BaseMemoryPool();

        //During the rental scope, Activity.Current is the lifecycle activity (child of parent).
        var owner = pool.Rent(64);
        var lifecycleActivity = Activity.Current;
        Assert.IsNotNull(lifecycleActivity, "A lifecycle activity should be ambient during the rental scope.");
        Assert.AreEqual("Rent", lifecycleActivity.OperationName,
            "During rental scope, Activity.Current should be the lifecycle activity.");
        Assert.AreEqual(parentActivity.SpanId, lifecycleActivity.ParentSpanId,
            "Lifecycle activity should be a child of the caller's activity.");

        //Dispose stops the lifecycle activity, which restores Activity.Current to its parent.
        owner.Dispose();
        Assert.AreSame(parentActivity, Activity.Current,
            "After dispose, Activity.Current should be restored to the parent.");

        //Verify the same holds across an async boundary with ConfigureAwait(false).
        var owner2 = pool.Rent(64);
        await Task.Delay(TimeSpan.FromMilliseconds(5), TestContext.CancellationToken).ConfigureAwait(false);
        owner2.Dispose();

        //After ConfigureAwait(false), Activity.Current flows via AsyncLocal.
        //Activity.Stop restores it to the parent on whatever thread the continuation runs on.
        var afterAsync = Activity.Current;
        if(afterAsync is not null)
        {
            Assert.AreSame(parentActivity, afterAsync,
                "After async dispose, ambient activity should be the caller's, not the pool's.");
        }
    }


    /// <summary>
    /// A rental disposed after an await that may switch threads becomes inaccessible, and the pool serves
    /// further rents.
    /// </summary>
    [TestMethod]
    public async Task RentOnOneThreadDisposeOnAnotherWithConfigureAwaitFalse()
    {
        using var pool = new BaseMemoryPool();

        //Rent on the current thread.
        var owner = pool.Rent(128);
        owner.Memory.Span.Fill(0xBB);

        //Force a thread switch via ConfigureAwait(false).
        await Task.Yield();
        await Task.Delay(TimeSpan.FromMilliseconds(5), TestContext.CancellationToken).ConfigureAwait(false);

        //Dispose may now execute on a thread pool thread.
        owner.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owner.Memory,
            "Buffer must be inaccessible after cross-thread dispose.");

        //Pool should still be functional after cross-thread return.
        using var subsequent = pool.Rent(128);
        Assert.HasCount(128, subsequent.Memory,
            "Pool must remain usable after cross-thread disposal.");
    }


    /// <summary>
    /// The Rent lifecycle activity of a rental held across an await with <c>ConfigureAwait(true)</c> shares
    /// the caller's trace and is a child of the caller's activity.
    /// </summary>
    [TestMethod]
    public async Task ConfigureAwaitTruePreservesActivityContext()
    {
        Activity.Current = null;

        var capturedActivities = new ConcurrentBag<Activity>();

        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => capturedActivities.Add(activity)
        };

        ActivitySource.AddActivityListener(listener);

        using var parentSource = new ActivitySource("TestSource");
        using var parentActivity = parentSource.StartActivity("CallerContext", ActivityKind.Internal);

        Assert.IsNotNull(parentActivity, "Parent activity should be created.");

        var expectedTraceId = parentActivity.TraceId;

        using var pool = new BaseMemoryPool();

        //ConfigureAwait(true) preserves the synchronization context when available.
        using(pool.Rent(64))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.CancellationToken).ConfigureAwait(true);
        }

        var rentAct = capturedActivities.FirstOrDefault(
            a => a.Source.Name == "BaseMemoryPool" && a.TraceId == expectedTraceId);

        Assert.IsNotNull(rentAct, "Lifecycle activity should share the parent trace.");
        Assert.AreEqual(parentActivity.SpanId, rentAct.ParentSpanId,
            "Lifecycle activity should be a child of the caller's activity.");
    }


    /// <summary>
    /// Fifty concurrent rent and dispose cycles that yield between rent and dispose all complete.
    /// </summary>
    [TestMethod]
    public async Task ConcurrentRentAndDisposeAcrossThreads()
    {
        using var pool = new BaseMemoryPool();

        var tasks = Enumerable.Range(0, 50).Select(async i =>
        {
            var owner = pool.Rent((i % 8 + 1) * 16);
            owner.Memory.Span.Fill((byte)(i % 256));

            //Yield to force potential thread switches.
            await Task.Yield();

            int length = owner.Memory.Length;
            owner.Dispose();

            return length;
        }).ToArray();

        int[] results = await Task.WhenAll(tasks).ConfigureAwait(false);

        Assert.HasCount(50, results, "All concurrent rent-dispose cycles should complete.");
    }


    /// <summary>
    /// Under concurrent rent and return with heavy segment reuse, no two live rentals of an allocation kind
    /// share backing memory.
    /// </summary>
    [TestMethod]
    [DataRow(AllocationKind.Managed)]
    [DataRow(AllocationKind.Pinned)]
    [DataRow(AllocationKind.Native)]
    public async Task ConcurrentRentReturnNeverAliasesBackingMemory(AllocationKind kind)
    {
        //A small per-slab capacity forces heavy segment reuse, so concurrent renters
        //contend for the same backing slabs. The pool must never hand the same backing
        //segment to two live renters. Each task fills its buffer with a value unique to
        //that task+iteration and, after a yield that lets other renters interleave,
        //verifies every byte still holds that value. A shared/overlapping segment would
        //corrupt the pattern and be detected.
        using var meter = new Meter("Test", "1.0.0");
        using var pool = new BaseMemoryPool(
            meter,
            capacityStrategy: _ => 4,
            nativeBacking: CountingBacking(new StrongBox<int>(0)));

        const int taskCount = 64;
        const int iterationsPerTask = 500;
        const int bufferSize = 32;

        var failures = new ConcurrentQueue<string>();
        var cancellationToken = TestContext.CancellationToken;

        var tasks = Enumerable.Range(0, taskCount).Select(taskIndex => Task.Run(async () =>
        {
            for(int iteration = 0; iteration < iterationsPerTask; iteration++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                byte pattern = (byte)((taskIndex * 31 + iteration) & 0xFF);

                using var owner = pool.Rent(bufferSize, kind);
                if(owner.Memory.Length != bufferSize)
                {
                    failures.Enqueue($"Rented length '{owner.Memory.Length}', expected '{bufferSize}' (task '{taskIndex}', iteration '{iteration}').");
                    return;
                }

                owner.Memory.Span.Fill(pattern);

                //Yield so other renters interleave while this buffer is held and filled.
                await Task.Yield();

                int mismatch = owner.Memory.Span.IndexOfAnyExcept(pattern);
                if(mismatch >= 0)
                {
                    failures.Enqueue($"Aliasing detected at byte '{mismatch}': was '{owner.Memory.Span[mismatch]}', expected '{pattern}' (task '{taskIndex}', iteration '{iteration}').");
                    return;
                }
            }
        }, cancellationToken)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        Assert.IsEmpty(failures, $"No renter should ever observe aliased or mis-sized memory. First failures: '{string.Join(" | ", failures.Take(5))}'.");

        //After the concurrent run every rental has been returned, so the pool must be
        //fully reusable.
        using var afterStorm = pool.Rent(bufferSize, kind);
        Assert.HasCount(bufferSize, afterStorm.Memory, "Pool must remain usable after concurrent rent/return.");
    }
}
