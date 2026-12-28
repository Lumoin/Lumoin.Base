using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Lumoin.Base.Smoke;

/// <summary>
/// The checks of the managed surface of Lumoin.Base: what a consumer calls on the pool, the UTF-8
/// string types, the tag, the slab writer and the sensitive-memory base. They hold on every host,
/// so a host that fails one computes a different answer from the same code.
/// </summary>
internal static class BaseChecks
{
    /// <summary>A purpose stored in a tag, the value type of the tag checks.</summary>
    private enum SmokePurpose
    {
        /// <summary>No purpose.</summary>
        None = 0,

        /// <summary>The value is for signing.</summary>
        Signing = 1
    }


    /// <summary>An origin stored in a tag, the composite value of the tag checks.</summary>
    /// <param name="Source">Where the value came from.</param>
    /// <param name="Sequence">Its position there.</param>
    private readonly record struct SmokeOrigin(string Source, int Sequence);


    /// <summary>The concrete carrier the sensitive-memory checks derive, as a consumer does.</summary>
    /// <param name="owner">The owned bytes.</param>
    /// <param name="tag">The metadata of the bytes.</param>
    /// <param name="lifetime">The activity bounding the value's lifetime, if any.</param>
    private sealed class SmokeSecret(IMemoryOwner<byte> owner, Tag tag, Activity? lifetime = null): SensitiveMemory(owner, tag, lifetime);


    /// <summary>One segment of a multi-segment byte sequence.</summary>
    private sealed class SequenceSegment: ReadOnlySequenceSegment<byte>
    {
        /// <summary>Initializes the first segment of a sequence.</summary>
        /// <param name="memory">The bytes of the segment.</param>
        public SequenceSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }


        /// <summary>Links a segment after this one.</summary>
        /// <param name="memory">The bytes of the next segment.</param>
        /// <returns>The next segment.</returns>
        public SequenceSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new SequenceSegment(memory)
            {
                RunningIndex = RunningIndex + Memory.Length
            };

            Next = next;

            return next;
        }
    }


    /// <summary>Exact-size rents, clearing on return, and the pool's own refusals.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Pool(SmokeRun run)
    {
        using var pool = new BaseMemoryPool();

        bool isExact = true;
        bool isCleared = true;
        foreach(AllocationKind kind in (ReadOnlySpan<AllocationKind>)[AllocationKind.Managed, AllocationKind.Pinned])
        {
            foreach(int size in (ReadOnlySpan<int>)[1, 31, 32, 4096, 70_000])
            {
                IMemoryOwner<byte> owner = pool.Rent(size, kind);
                Memory<byte> view = owner.Memory;
                isExact &= view.Length == size;

                view.Span.Fill(0xA5);
                owner.Dispose();
                isCleared &= IsAllZero(view.Span);
            }
        }

        run.Check("managed and pinned rents are exactly the requested size", isExact);
        run.Check("a returned buffer is cleared", isCleared);

        using(IMemoryOwner<byte> viaBase = ((MemoryPool<byte>)pool).Rent(48))
        {
            run.Check("a rent through MemoryPool<byte> is exactly the requested size", viaBase.Memory.Length == 48);
        }

        IMemoryOwner<byte> returned = pool.Rent(64);
        returned.Dispose();
        returned.Dispose();
        run.Check("a returned owner refuses its memory", SmokeRun.Throws<ObjectDisposedException>(() => _ = returned.Memory));

        using(IMemoryOwner<byte> first = pool.Rent(64))
        using(IMemoryOwner<byte> second = pool.Rent(64))
        {
            first.Memory.Span.Fill(1);
            second.Memory.Span.Fill(2);
            run.Check("two live rents of one size do not share bytes",
                first.Memory.Span.IndexOfAnyExcept((byte)1) < 0 && second.Memory.Span.IndexOfAnyExcept((byte)2) < 0);
        }

        run.Check("a rent of zero bytes is refused", SmokeRun.Throws<ArgumentOutOfRangeException>(() => pool.Rent(0).Dispose()));
        run.Check("the pool reclaims its idle slabs", pool.TrimExcess() > 0);

        using(IMemoryOwner<byte> afterTrim = pool.Rent(64))
        {
            run.Check("the pool serves a rent after reclaiming", afterTrim.Memory.Length == 64 && IsAllZero(afterTrim.Memory.Span));
        }

        run.Check("the default capacity strategy sizes slabs by segment size",
            BaseMemoryPool.DefaultCapacityStrategy(32) == 32 && BaseMemoryPool.DefaultCapacityStrategy(5000) == 4);

        using var meter = new Meter("Lumoin.Base.Smoke.Capacity");
        int strategyCalls = 0;
        using(var custom = new BaseMemoryPool(meter, capacityStrategy: _ => { strategyCalls++; return 2; }, tracingEnabled: false))
        {
            using IMemoryOwner<byte> one = custom.Rent(16);
            using IMemoryOwner<byte> two = custom.Rent(16);
            using IMemoryOwner<byte> three = custom.Rent(16);
            run.Check("a custom capacity strategy sizes the slabs", strategyCalls == 2 && !custom.TracingEnabled && three.Memory.Length == 16);
        }

        var disposed = new BaseMemoryPool();
        disposed.Dispose();
        run.Check("a disposed pool refuses a rent", SmokeRun.Throws<ObjectDisposedException>(() => disposed.Rent(8).Dispose()));

        using(IMemoryOwner<byte> shared = BaseMemoryPool.Shared.Rent(24))
        {
            run.Check("the shared pool is one instance and serves rents",
                ReferenceEquals(BaseMemoryPool.Shared, BaseMemoryPool.Shared) && shared.Memory.Length == 24 && pool.MaxBufferSize == int.MaxValue);
        }
    }


    /// <summary>The counters, the observable instruments and the rental activity of the pool.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void PoolTelemetry(SmokeRun run)
    {
        using var meter = new Meter("Lumoin.Base.Smoke.Telemetry");

        long rents = 0;
        long returns = 0;
        long bufferSizeSum = 0;
        int activeRentals = -1;
        int totalSlabs = -1;
        long totalMemoryAllocated = -1;

        //The listener takes only the instruments of this run's own meter, so nothing another pool in
        //the process records reaches the counts.
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(ReferenceEquals(instrument.Meter, meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolRentOperationsTotal)
            {
                rents += measurement;
            }
            else if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolReturnOperationsTotal)
            {
                returns += measurement;
            }
            else if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolTotalMemoryAllocated)
            {
                totalMemoryAllocated = measurement;
            }
        });

        listener.SetMeasurementEventCallback<int>((instrument, measurement, _, _) =>
        {
            if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolBufferSizeDistribution)
            {
                bufferSizeSum += measurement;
            }
            else if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolActiveRentals)
            {
                activeRentals = measurement;
            }
            else if(instrument.Name == BaseMemoryPoolMetrics.BaseMemoryPoolTotalSlabs)
            {
                totalSlabs = measurement;
            }
        });

        listener.Start();

        using(var pool = new BaseMemoryPool(meter))
        {
            IMemoryOwner<byte> first = pool.Rent(100);
            IMemoryOwner<byte> second = pool.Rent(200, AllocationKind.Pinned);
            IMemoryOwner<byte> third = pool.Rent(300);
            third.Dispose();
            third.Dispose();

            listener.RecordObservableInstruments();
            run.Check("the rent and return counters count each operation once", rents == 3 && returns == 1);
            run.Check("the buffer size histogram records every requested size", bufferSizeSum == 600);
            run.Check("the observable instruments report the live state", activeRentals == 2 && totalSlabs == 3 && totalMemoryAllocated >= 600);

            first.Dispose();
            second.Dispose();
            listener.RecordObservableInstruments();
            run.Check("the active rentals fall to zero when every rent is returned", activeRentals == 0 && returns == 3);
        }

        using var source = new ActivitySource("Lumoin.Base.Smoke");
        List<Activity> stopped = [];
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name is "BaseMemoryPool" or "Lumoin.Base.Smoke",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Add
        };

        ActivitySource.AddActivityListener(activityListener);

        //The rental activities are told apart by the trace of this run's own root activity.
        ActivityTraceId trace = default;
        using(var degrading = new BaseMemoryPool(allowNativeDegradation: true))
        using(Activity? root = source.StartActivity("smoke"))
        {
            trace = root?.TraceId ?? default;
            degrading.Rent(40, AllocationKind.Native).Dispose();
        }

        Activity? rental = stopped.Find(activity => activity.TraceId == trace && activity.OperationName == "Rent");
        run.Check("a rental is one activity under the caller's trace", trace != default && rental is not null);
        run.Check("the rental activity names the effective and the requested allocation kind",
            rental?.GetTagItem("allocationKind") as string == nameof(AllocationKind.Pinned)
            && rental?.GetTagItem("requestedAllocationKind") as string == nameof(AllocationKind.Native)
            && rental?.GetTagItem("bufferSize") as string == "40");

        bool hasDegradedEvent = false;
        bool hasReturnEvent = false;
        if(rental is not null)
        {
            foreach(ActivityEvent recorded in rental.Events)
            {
                hasDegradedEvent |= recorded.Name == "AllocationKindDegraded";
                hasReturnEvent |= recorded.Name == "Return";
            }
        }

        run.Check("the rental activity records the degradation and the return", hasDegradedEvent && hasReturnEvent);
    }


    /// <summary>
    /// The native tier as Lumoin.Base implements it: strict without a backing, degrading on
    /// request, and serving per-rent and protected-slab rentals from an injected backing. The
    /// backing here is another pool's pinned memory, so the seam runs on every host; the native
    /// backings are checked by the hosts that have them.
    /// </summary>
    /// <param name="run">The run the checks report to.</param>
    public static void NativeTierSeam(SmokeRun run)
    {
        using(var strict = new BaseMemoryPool())
        {
            run.Check("a native rent without a backing is refused",
                !strict.AllowNativeDegradation && SmokeRun.Throws<InvalidOperationException>(() => strict.Rent(32, AllocationKind.Native).Dispose()));
        }

        using(var degrading = new BaseMemoryPool(allowNativeDegradation: true))
        using(IMemoryOwner<byte> degraded = degrading.Rent(32, AllocationKind.Native))
        {
            run.Check("a native rent degrades to pinned memory when the pool allows it", degrading.AllowNativeDegradation && degraded.Memory.Length == 32);
        }

        using var backingPool = new BaseMemoryPool();

        int isolatedAllocations = 0;
        NativeBackingAllocator isolatedBacking = size =>
        {
            isolatedAllocations++;

            return backingPool.Rent(size, AllocationKind.Pinned);
        };

        using(var isolated = new BaseMemoryPool(nativeBacking: isolatedBacking))
        using(IMemoryOwner<byte> first = isolated.Rent(48, AllocationKind.Native))
        using(IMemoryOwner<byte> second = isolated.Rent(48, AllocationKind.Native))
        {
            first.Memory.Span.Fill(7);
            run.Check("per-rent isolated native rents are exact and one backing allocation each",
                isolated.NativeRentMode == NativeRentMode.PerRentIsolated
                && first.Memory.Length == 48 && second.Memory.Length == 48
                && isolatedAllocations == 2 && IsAllZero(second.Memory.Span));
        }

        int slabAllocations = 0;
        IMemoryOwner<byte>? region = null;
        NativeBackingAllocator slabBacking = size =>
        {
            slabAllocations++;
            region = backingPool.Rent(size, AllocationKind.Pinned);

            return region;
        };

        using(var slabbed = new BaseMemoryPool(nativeBacking: slabBacking, nativeRentMode: NativeRentMode.ProtectedSlab))
        {
            using IMemoryOwner<byte> first = slabbed.Rent(32, AllocationKind.Native);
            using IMemoryOwner<byte> second = slabbed.Rent(32, AllocationKind.Native);
            first.Memory.Span.Fill(1);
            second.Memory.Span.Fill(2);
            run.Check("protected-slab native rents are exact segments of one backing region",
                first.Memory.Length == 32 && second.Memory.Length == 32 && slabAllocations == 1
                && first.Memory.Span.IndexOfAnyExcept((byte)1) < 0 && second.Memory.Span.IndexOfAnyExcept((byte)2) < 0);

            //A write one byte past the rented span lands on the trailing canary of the segment.
            bool isInRegion = false;
            if(region is not null && region.Memory.Span.Overlaps(second.Memory.Span, out int offset))
            {
                isInRegion = true;
                region.Memory.Span[offset + 32] ^= 0xFF;
            }

            run.Check("a write past a protected-slab segment is reported when the segment returns",
                isInRegion && SmokeRun.Throws<CanaryViolationException>(second.Dispose));

            using IMemoryOwner<byte> third = slabbed.Rent(32, AllocationKind.Native);
            run.Check("the pool serves native rents after a canary violation", third.Memory.Length == 32 && IsAllZero(third.Memory.Span));
        }
    }


    /// <summary>The value semantics of <see cref="Utf8String"/>: equality, hashing, ordering, searching, slicing and formatting.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Utf8Strings(SmokeRun run)
    {
        using var pool = new BaseMemoryPool();
        using var arena = new Utf8StringPool();

        using IMemoryOwner<byte> owner = Copy(pool, "hello wörld"u8);
        var eager = new Utf8String(owner.Memory);
        Utf8String deferred = Utf8String.WithoutPrecomputedHash(owner.Memory);

        run.Check("a view covers exactly its bytes",
            eager.Length == 12 && !eager.IsEmpty && eager.Span.SequenceEqual("hello wörld"u8) && eager.Memory.Equals(owner.Memory));
        run.Check("an eager and a deferred view of the same bytes are equal and hash equal",
            eager.HasPrecomputedHash && !deferred.HasPrecomputedHash
            && eager == deferred && eager.Equals((object)deferred) && eager.GetHashCode() == deferred.GetHashCode());

        var eagerEmpty = new Utf8String(ReadOnlyMemory<byte>.Empty);
        run.Check("the empty value equals an eager empty view",
            Utf8String.Empty.IsEmpty && Utf8String.Empty == eagerEmpty && Utf8String.Empty.GetHashCode() == eagerEmpty.GetHashCode());

        ReadOnlySpan<byte> converted = eager;
        run.Check("a view converts to a span and compares with one", converted.SequenceEqual("hello wörld"u8) && eager.SequenceEqual("hello wörld"u8));

        run.Check("a view is searched by byte and by span",
            eager.StartsWith("hello"u8) && eager.EndsWith("rld"u8) && !eager.StartsWith("world"u8)
            && eager.Contains((byte)'w') && eager.Contains("wör"u8) && !eager.Contains("xyz"u8)
            && eager.IndexOf((byte)'w') == 6 && eager.IndexOf("lo"u8) == 3 && eager.IndexOf("xyz"u8) == -1
            && eager.IndexOfAny(SearchValues.Create(" w"u8)) == 5);

        run.Check("a slice is a deferred view over the same bytes",
            eager.Slice(6).SequenceEqual("wörld"u8) && eager.Slice(0, 5).SequenceEqual("hello"u8) && eager[^3..].SequenceEqual("rld"u8)
            && !eager.Slice(6).HasPrecomputedHash && eager.Slice(0, 5) == arena.Intern("hello"u8));

        Span<char> characters = stackalloc char[32];
        Span<byte> bytes = stackalloc byte[32];
        run.Check("a view decodes to text",
            eager.ToString() == "hello wörld"
            && eager.ToString(null, CultureInfo.InvariantCulture) == "hello wörld"
            && eager.TryFormat(characters, out int charsWritten, default, CultureInfo.InvariantCulture) && characters[..charsWritten].SequenceEqual("hello wörld")
            && !eager.TryFormat(characters[..3], out _, default, CultureInfo.InvariantCulture));
        run.Check("a view formats into interpolated text and into UTF-8",
            string.Create(CultureInfo.InvariantCulture, $"[{eager}]") == "[hello wörld]"
            && eager.TryFormat(bytes, out int bytesWritten, default, CultureInfo.InvariantCulture) && bytes[..bytesWritten].SequenceEqual("hello wörld"u8)
            && Utf8.TryWrite(bytes, CultureInfo.InvariantCulture, $"<{eager}>", out int interpolated) && bytes[..interpolated].SequenceEqual("<hello wörld>"u8));

        Utf8String a = arena.Intern("a"u8);
        Utf8String ab = arena.Intern("ab"u8);
        Utf8String b = arena.Intern("b"u8);
        Utf8String lastAscii = arena.Intern([0x7F]);
        Utf8String firstTwoByte = arena.Intern([0xC2, 0x80]);
        run.Check("views order by unsigned byte value, a prefix first",
            a < ab && ab < b && b > a && a <= arena.Intern("a"u8) && b >= ab
            && a.CompareTo(b) < 0 && b.CompareTo(a) > 0 && ab.CompareTo(arena.Intern("ab"u8)) == 0
            && lastAscii < firstTwoByte && a != b);

        using IMemoryOwner<byte> invalid = Copy(pool, [0xC3, 0x28]);
        run.Check("validation accepts well-formed UTF-8 and rejects the rest",
            Utf8String.TryFromUtf8(owner.Memory, out Utf8String validated) && validated == eager && validated.HasPrecomputedHash
            && !Utf8String.TryFromUtf8(invalid.Memory, out Utf8String rejected) && rejected.IsEmpty);
    }


    /// <summary>
    /// <see cref="Utf8String"/> as an element and a key of the collections a consumer keeps it in,
    /// by its own equality, through <see cref="Utf8StringComparer"/>, and probed by a raw span.
    /// </summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Utf8StringCollections(SmokeRun run)
    {
        using var pool = new BaseMemoryPool();
        using var arena = new Utf8StringPool();

        Utf8String alpha = arena.Intern("alpha"u8);
        Utf8String beta = arena.Intern("beta"u8);
        Utf8String gamma = arena.Intern("gamma"u8);
        Utf8String absent = arena.Intern("delta"u8);

        var dictionary = new Dictionary<Utf8String, int>(Utf8StringComparer.Ordinal)
        {
            [alpha] = 1,
            [beta] = 2,
            [gamma] = 3
        };

        run.Check("a dictionary keyed by the comparer finds its keys", dictionary[beta] == 2 && dictionary.ContainsKey(alpha) && !dictionary.ContainsKey(absent));

        Dictionary<Utf8String, int>.AlternateLookup<ReadOnlySpan<byte>> bySpan = dictionary.GetAlternateLookup<ReadOnlySpan<byte>>();
        run.Check("a dictionary is probed by a raw span",
            bySpan.TryGetValue("gamma"u8, out int gammaValue) && gammaValue == 3 && bySpan.ContainsKey("alpha"u8) && !bySpan.ContainsKey("delta"u8));
        run.Check("an insertion by a raw span is refused",
            SmokeRun.Throws<NotSupportedException>(() => dictionary.GetAlternateLookup<ReadOnlySpan<byte>>().TryAdd("epsilon"u8, 5)));

        //The same bytes are held in other memory, with the hash deferred: they are found only if
        //equality and hashing go by content.
        using IMemoryOwner<byte> betaCopy = Copy(pool, "beta"u8);
        Utf8String betaElsewhere = Utf8String.WithoutPrecomputedHash(betaCopy.Memory);

        List<Utf8String> list = [alpha, beta, gamma, alpha];
        var set = new HashSet<Utf8String>(list);
        run.Check("a set built from a list holds each value once", set.Count == 3 && set.Contains(beta) && set.Contains(betaElsewhere) && !set.Contains(absent));

        FrozenDictionary<Utf8String, int> frozen = dictionary.ToFrozenDictionary(Utf8StringComparer.Ordinal);
        run.Check("a frozen dictionary finds its keys",
            frozen.Count == 3 && frozen.ContainsKey(alpha) && frozen.ContainsKey(betaElsewhere) && frozen[gamma] == 3 && !frozen.ContainsKey(absent));
        run.Check("a frozen dictionary is probed by a raw span",
            frozen.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue("alpha"u8, out int alphaValue) && alphaValue == 1
            && !frozen.GetAlternateLookup<ReadOnlySpan<byte>>().ContainsKey("delta"u8));

        FrozenSet<Utf8String> frozenSet = list.ToFrozenSet();
        FrozenSet<Utf8String> frozenByComparer = list.ToFrozenSet(Utf8StringComparer.Ordinal);
        run.Check("a frozen set finds its values",
            frozenSet.Count == 3 && frozenSet.Contains(gamma) && frozenSet.Contains(betaElsewhere) && !frozenSet.Contains(absent)
            && frozenByComparer.GetAlternateLookup<ReadOnlySpan<byte>>().Contains("beta"u8)
            && !frozenByComparer.GetAlternateLookup<ReadOnlySpan<byte>>().Contains("delta"u8));

        ImmutableArray<Utf8String> immutable = [alpha, beta, gamma];
        run.Check("an immutable array finds its values",
            immutable.Contains(beta) && immutable.Contains(betaElsewhere) && !immutable.Contains(absent) && immutable.IndexOf(gamma) == 2);

        List<Utf8String> byDefault = [gamma, alpha, beta];
        byDefault.Sort();
        List<Utf8String> byComparer = [gamma, alpha, beta];
        byComparer.Sort(Utf8StringComparer.Ordinal);
        run.Check("values sort by their own order and by the comparer",
            byDefault[0] == alpha && byDefault[1] == beta && byDefault[2] == gamma
            && byComparer[0] == alpha && byComparer[1] == beta && byComparer[2] == gamma);

        Utf8StringComparer deterministic = Utf8StringComparer.Create(Fnv1a);
        var stable = new Dictionary<Utf8String, int>(deterministic)
        {
            [alpha] = 1,
            [beta] = 2
        };

        run.Check("a comparer with a caller's hash function agrees on both of its faces",
            deterministic.GetHashCode(alpha) == deterministic.GetHashCode("alpha"u8)
            && deterministic.Equals("alpha"u8, alpha) && !deterministic.Equals("alpha"u8, beta)
            && deterministic.Equals(beta, betaElsewhere) && deterministic.Compare(alpha, beta) < 0
            && stable.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue("beta"u8, out int betaValue) && betaValue == 2
            && stable.ContainsKey(betaElsewhere));
    }


    /// <summary>The arena pool: one copy per value, lookups by span, growth past a slab, reset and disposal.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Utf8StringPools(SmokeRun run)
    {
        using var meter = new Meter("Lumoin.Base.Smoke.StringPool");
        long operations = 0;
        long hits = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(ReferenceEquals(instrument.Meter, meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if(instrument.Name == Utf8StringPoolMetrics.InternOperationsTotal)
            {
                operations += measurement;
            }
            else if(instrument.Name == Utf8StringPoolMetrics.InternHitsTotal)
            {
                hits += measurement;
            }
        });

        listener.Start();

        using var backing = new BaseMemoryPool();
        using(var strings = new Utf8StringPool(backing, slabSize: 64, allocationKind: AllocationKind.Pinned, meter: meter))
        {
            Utf8String first = strings.Intern("urn:example:term"u8);
            Utf8String second = strings.Intern("urn:example:term"u8);
            Utf8String fromText = strings.Intern("urn:example:term");
            run.Check("the same bytes intern to one value",
                first == second && first.Memory.Equals(second.Memory) && fromText.Memory.Equals(first.Memory)
                && strings.Count == 1 && first.HasPrecomputedHash);
            run.Check("the intern counters count operations and hits", operations == 3 && hits == 2);

            run.Check("text interns as its UTF-8 bytes", strings.Intern("päivää").SequenceEqual("päivää"u8) && strings.Intern("päivää").ToString() == "päivää");

            using IMemoryOwner<byte> head = Copy(backing, "urn:exa"u8);
            using IMemoryOwner<byte> tail = Copy(backing, "mple:term"u8);
            var firstSegment = new SequenceSegment(head.Memory);
            SequenceSegment lastSegment = firstSegment.Append(tail.Memory);
            var sequence = new ReadOnlySequence<byte>(firstSegment, 0, lastSegment, lastSegment.Memory.Length);
            run.Check("a value spanning segments interns to the value already held",
                !sequence.IsSingleSegment && strings.Intern(sequence).Memory.Equals(first.Memory)
                && strings.Intern(new ReadOnlySequence<byte>(head.Memory)).SequenceEqual("urn:exa"u8));

            //Forty values of a dozen bytes do not fit one 64-byte slab, so the arena grows.
            bool isEachRetained = true;
            for(int i = 0; i < 40; i++)
            {
                strings.Intern(string.Create(CultureInfo.InvariantCulture, $"grown-{i:D6}"));
            }

            Span<byte> expected = stackalloc byte[12];
            for(int i = 0; i < 40; i++)
            {
                Utf8.TryWrite(expected, CultureInfo.InvariantCulture, $"grown-{i:D6}", out _);
                isEachRetained &= strings.TryGet(expected, out Utf8String grown) && grown.SequenceEqual(expected);
            }

            run.Check("values stay intact as the arena grows past a slab",
                isEachRetained && first.SequenceEqual("urn:example:term"u8) && strings.Count == 43);
            run.Check("a probe neither adds nor finds an absent value",
                strings.TryGet("urn:example:term"u8, out Utf8String probed) && probed.Memory.Equals(first.Memory)
                && !strings.TryGet("urn:example:absent"u8, out Utf8String missing) && missing.IsEmpty && strings.Count == 43);
            run.Check("ill-formed UTF-8 is refused", SmokeRun.Throws<ArgumentException>(() => strings.Intern([0xC3, 0x28])));

            using(IMemoryOwner<byte> scratch = strings.RentScratch(17))
            {
                run.Check("a scratch rent is exactly the requested size", scratch.Memory.Length == 17);
            }

            strings.Reset();
            run.Check("a reset pool is empty and interns again", strings.Count == 0 && strings.Intern("again"u8).SequenceEqual("again"u8) && strings.Count == 1);

            strings.Dispose();
            run.Check("a disposed pool refuses its count", SmokeRun.Throws<ObjectDisposedException>(() => _ = strings.Count));
        }

        Utf8StringComparer deterministic = Utf8StringComparer.Create(Fnv1a);
        using var stamped = new Utf8StringPool(comparer: deterministic);
        run.Check("a pool stamps its values with its comparer's hash",
            stamped.Intern("alpha"u8).GetHashCode() == deterministic.GetHashCode("alpha"u8)
            && stamped.Intern("alpha"u8).HasPrecomputedHash);
        run.Check("no ambient pool exists until an application installs one", Utf8StringPool.Instance is null);
    }


    /// <summary>The interner: one copy per value, bounded by rotation, with evicted values still readable.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Utf8StringInterners(SmokeRun run)
    {
        var interner = new Utf8StringInterner();
        Utf8String first = interner.Intern("alpha"u8);
        Utf8String second = interner.Intern("alpha"u8);
        run.Check("the same bytes intern to one value",
            first == second && first.Memory.Equals(second.Memory) && interner.Intern("alpha").Memory.Equals(first.Memory) && interner.Count == 1);
        run.Check("a probe finds a held value and no other",
            interner.TryGet("alpha"u8, out Utf8String found) && found.Memory.Equals(first.Memory) && !interner.TryGet("absent"u8, out _));

        const string UnpairedSurrogate = "\uD800";
        run.Check("the strict text path reports ill-formed UTF-16 and the lossy one replaces it",
            interner.TryIntern("beta", out Utf8String beta) && beta.ToString() == "beta"
            && !interner.TryIntern(UnpairedSurrogate, out Utf8String unpaired) && unpaired.IsEmpty
            && interner.Intern(UnpairedSurrogate).ToString() == "\uFFFD");
        run.Check("ill-formed UTF-8 is refused", SmokeRun.Throws<ArgumentException>(() => interner.Intern([0xC3, 0x28])));

        interner.Clear();
        run.Check("a cleared interner is empty and the values it gave stay readable", interner.Count == 0 && first.SequenceEqual("alpha"u8));

        using var meter = new Meter("Lumoin.Base.Smoke.Interner");
        long rotations = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(ReferenceEquals(instrument.Meter, meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if(instrument.Name == Utf8StringInternerMetrics.RotationsTotal)
            {
                rotations += measurement;
            }
        });

        listener.Start();

        var bounded = new Utf8StringInterner(maxEntries: 4, meter: meter);
        Utf8String earliest = bounded.Intern("value-000000"u8);
        for(int i = 1; i < 40; i++)
        {
            bounded.Intern(string.Create(CultureInfo.InvariantCulture, $"value-{i:D6}"));
        }

        run.Check("the interner rotates its generations and stays bounded", rotations == 10 && bounded.Count <= 8);
        run.Check("an evicted value stays readable and interns anew",
            earliest.SequenceEqual("value-000000"u8) && !bounded.TryGet("value-000000"u8, out _)
            && bounded.Intern("value-000000"u8) == earliest);

        var capped = new Utf8StringInterner(maxValueLength: 4);
        run.Check("a value over the length cap is returned without being held", capped.Intern("toolong"u8).SequenceEqual("toolong"u8) && capped.Count == 0);

        run.Check("the shared interner is one instance and interns",
            ReferenceEquals(Utf8StringInterner.Shared, Utf8StringInterner.Shared) && Utf8StringInterner.Shared.Intern("shared"u8).SequenceEqual("shared"u8));
        run.Check("no ambient interner exists until an application installs one", Utf8StringInterner.Instance is null);
    }


    /// <summary>The tag: typed entries keyed by type, immutability, and equality by content.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void Tags(SmokeRun run)
    {
        var origin = new SmokeOrigin("source", 7);
        Tag tag = Tag.Create(SmokePurpose.Signing).With(42).With("label").With(origin);

        run.Check("a tag returns each value by its type",
            tag.Count == 4 && tag.Get<SmokePurpose>() == SmokePurpose.Signing && tag.Get<int>() == 42
            && tag.Get<string>() == "label" && tag.Get<SmokeOrigin>() == origin);
        run.Check("a tag reports what it holds and what it does not",
            tag.TryGet(out int number) && number == 42 && !tag.TryGet(out long _)
            && tag.Contains<string>() && !tag.Contains<Guid>()
            && SmokeRun.Throws<KeyNotFoundException>(() => tag.Get<Guid>()));

        Tag replaced = tag.With(43);
        run.Check("a value of a type already present replaces it in a new tag",
            replaced.Get<int>() == 43 && replaced.Count == 4 && tag.Get<int>() == 42 && replaced != tag);

        Tag reordered = Tag.Create(origin).With("label").With(42).With(SmokePurpose.Signing);
        HashSet<Tag> distinct = [tag, reordered, replaced];
        run.Check("tags are equal by content, whatever the order they were built in",
            tag == reordered && tag.Equals((object)reordered) && tag.GetHashCode() == reordered.GetHashCode() && distinct.Count == 2);

        Tag without = tag.Without<int>();
        run.Check("removal gives a new tag, the same tag when nothing was held, and the empty tag at the end",
            without.Count == 3 && !without.Contains<int>() && tag.Contains<int>()
            && ReferenceEquals(tag.Without<Guid>(), tag)
            && ReferenceEquals(Tag.Create(1).Without<int>(), Tag.Empty) && Tag.Empty.Count == 0);

        int entries = 0;
        bool hasPurposeEntry = false;
        foreach(KeyValuePair<Type, object> entry in tag.Entries)
        {
            entries++;
            hasPurposeEntry |= entry.Key == typeof(SmokePurpose) && entry.Value is SmokePurpose.Signing;
        }

        run.Check("the entries are projected by type", entries == 4 && hasPurposeEntry && tag.ToString().Length > 0);
    }


    /// <summary>The slab writer: growth across slabs, an exact-length detach, and use through the writer interface.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void SlabBufferWriters(SmokeRun run)
    {
        using var pool = new BaseMemoryPool();
        using var writer = new SlabBufferWriter(pool, slabSize: 256);

        using(IMemoryOwner<byte> nothing = writer.Detach())
        {
            run.Check("a detach with nothing written is the shared empty owner",
                writer.BytesWritten == 0 && ReferenceEquals(nothing, EmptyMemoryOwner.Instance) && nothing.Memory.IsEmpty);
        }

        const int Total = 10_000;
        int written = 0;
        while(written < Total)
        {
            Span<byte> span = writer.GetSpan(1);
            int count = Math.Min(span.Length, Math.Min(97, Total - written));
            for(int i = 0; i < count; i++)
            {
                span[i] = (byte)((written + i) % 251);
            }

            writer.Advance(count);
            written += count;
        }

        run.Check("the writer counts the bytes written across its slabs", writer.BytesWritten == Total);

        using(IMemoryOwner<byte> detached = writer.Detach())
        {
            bool isInOrder = detached.Memory.Length == Total;
            ReadOnlySpan<byte> output = detached.Memory.Span;
            for(int i = 0; isInOrder && i < Total; i++)
            {
                isInOrder = output[i] == (byte)(i % 251);
            }

            run.Check("a detach is one buffer of exactly the bytes written, in order", isInOrder && writer.BytesWritten == 0);
        }

        run.Check("a request larger than a slab is served whole", writer.GetMemory(1000).Length >= 1000);
        writer.Reset();

        //An encoder sees the writer through IBufferWriter<byte>.
        long encoded = Encoding.UTF8.GetBytes("päivää, maailma", writer);
        using(IMemoryOwner<byte> text = writer.Detach())
        {
            run.Check("an encoder writes through the writer interface",
                encoded == 18 && text.Memory.Length == 18 && text.Memory.Span.SequenceEqual("päivää, maailma"u8));
        }

        writer.GetSpan(8);
        run.Check("an advance past the slab is refused", SmokeRun.Throws<InvalidOperationException>(() => writer.Advance(1_000_000)));

        writer.Advance(8);
        writer.Reset();
        run.Check("a reset writer holds nothing", writer.BytesWritten == 0);

        writer.Dispose();
        run.Check("a disposed writer refuses a span", SmokeRun.Throws<ObjectDisposedException>(() => writer.GetSpan(1)));
    }


    /// <summary>The sensitive-memory base: read-only views, equality by content, the wipe on disposal and the lifetime activity.</summary>
    /// <param name="run">The run the checks report to.</param>
    public static void SensitiveMemories(SmokeRun run)
    {
        using var pool = new BaseMemoryPool();
        Tag tag = Tag.Create(SmokePurpose.Signing);

        IMemoryOwner<byte> owner = pool.Rent(32, AllocationKind.Pinned);
        Memory<byte> view = owner.Memory;
        view.Span.Fill(0x3C);

        using var secret = new SmokeSecret(owner, tag);
        using var same = new SmokeSecret(Copy(pool, view.Span), Tag.Empty);
        using var other = new SmokeSecret(Copy(pool, "other"u8), tag);
        run.Check("a sensitive value exposes its bytes read-only and carries its tag",
            secret.AsReadOnlySpan().SequenceEqual(view.Span) && secret.AsReadOnlyMemory().Length == 32
            && secret.Tag == tag && secret.Tag.Get<SmokePurpose>() == SmokePurpose.Signing);
        run.Check("sensitive values are equal by content",
            secret == same && secret.Equals(same) && secret.GetHashCode() == same.GetHashCode() && secret != other);

        secret.Dispose();
        secret.Dispose();
        run.Check("a disposed sensitive value is wiped and refuses its bytes",
            IsAllZero(view.Span) && SmokeRun.Throws<ObjectDisposedException>(() => _ = secret.AsReadOnlyMemory()));

        using var source = new ActivitySource("Lumoin.Base.Smoke.Sensitive");
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };

        ActivitySource.AddActivityListener(activityListener);

        using Activity? lifetime = source.StartActivity("secret");
        using(var timed = new SmokeSecret(pool.Rent(16), tag, lifetime))
        {
            run.Check("a lifetime activity runs while the value lives", lifetime is not null && !lifetime.IsStopped);
        }

        run.Check("disposal stops the lifetime activity and stamps the lifetime",
            lifetime is not null && lifetime.IsStopped && lifetime.GetTagItem(SensitiveMemoryTelemetry.LifetimeMs) is double and >= 0);

        using var empty = new SmokeSecret(EmptyMemoryOwner.Instance, Tag.Empty);
        empty.Dispose();
        run.Check("a value over the shared empty owner survives disposal",
            empty.AsReadOnlySpan().IsEmpty && EmptyMemoryOwner.Instance.Memory.IsEmpty);
    }


    /// <summary>Rents exactly the given bytes from <paramref name="pool"/> and copies them in.</summary>
    /// <param name="pool">The pool to rent from.</param>
    /// <param name="bytes">The bytes to hold.</param>
    /// <returns>The owner of the copy.</returns>
    private static IMemoryOwner<byte> Copy(BaseMemoryPool pool, ReadOnlySpan<byte> bytes)
    {
        IMemoryOwner<byte> owner = pool.Rent(bytes.Length);
        bytes.CopyTo(owner.Memory.Span);

        return owner;
    }


    /// <summary>Reports whether every byte of <paramref name="span"/> is zero.</summary>
    /// <param name="span">The bytes to test.</param>
    /// <returns><see langword="true"/> when no byte is set.</returns>
    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        return span.IndexOfAnyExcept((byte)0) < 0;
    }


    /// <summary>The 32-bit FNV-1a hash: a hash function that gives the same value in every process.</summary>
    /// <param name="utf8Bytes">The bytes to hash.</param>
    /// <returns>The hash.</returns>
    private static int Fnv1a(ReadOnlySpan<byte> utf8Bytes)
    {
        uint hash = 2166136261;
        foreach(byte value in utf8Bytes)
        {
            hash = (hash ^ value) * 16777619;
        }

        return (int)hash;
    }
}
