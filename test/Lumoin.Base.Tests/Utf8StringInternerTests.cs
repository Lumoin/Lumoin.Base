using System.Diagnostics.Metrics;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Tests;

/// <summary>
/// Tests for <see cref="Utf8StringInterner"/>: a concurrent, GC-evictable interner that deduplicates recurring
/// UTF-8 values, bounds its working set by hot/cold generation eviction, and keeps already-returned values valid
/// after eviction because each roots its own managed bytes.
/// </summary>
[TestClass]
public sealed class Utf8StringInternerTests
{
    /// <summary>Interning the same bytes twice returns equal values and keeps one entry.</summary>
    [TestMethod]
    public void InternReturnsEqualValueForDuplicateBytes()
    {
        Utf8StringInterner interner = new();

        Utf8String first = interner.Intern("http://example.org/resource"u8);
        Utf8String second = interner.Intern("http://example.org/resource"u8);

        Assert.AreEqual(first, second);
        Assert.AreEqual(1, interner.Count);
    }


    /// <summary>
    /// An interned value holds its own copy of the bytes, so clearing the caller's buffer leaves it
    /// unchanged.
    /// </summary>
    [TestMethod]
    public void InternCopiesIntoOwnedMemoryNotCallerSpan()
    {
        Utf8StringInterner interner = new();
        byte[] source = "mutable"u8.ToArray();

        Utf8String interned = interner.Intern(source);
        Array.Clear(source);

        //The interned value must hold its own copy, not alias the caller's now-cleared buffer.
        Assert.AreEqual("mutable", interned.ToString());
    }


    /// <summary>Interning a string and interning its UTF-8 bytes yield one entry.</summary>
    [TestMethod]
    public void InternStringDeduplicatesWithByteVersion()
    {
        Utf8StringInterner interner = new();

        Utf8String fromBytes = interner.Intern("term"u8);
        Utf8String fromString = interner.Intern("term");

        Assert.AreEqual(fromBytes, fromString);
        Assert.AreEqual(1, interner.Count);
    }


    /// <summary>
    /// A string longer than the stack buffer limit round-trips and equals the value interned from its UTF-8
    /// bytes.
    /// </summary>
    [TestMethod]
    public void InternLongStringFallsBackToPooledEncodeBuffer()
    {
        Utf8StringInterner interner = new();
        string longValue = new('a', 500);

        Utf8String interned = interner.Intern(longValue);

        Assert.AreEqual(longValue, interned.ToString());
        Assert.AreEqual(interned, interner.Intern(Encoding.UTF8.GetBytes(longValue)));
    }


    /// <summary>
    /// The empty string interns to an empty value equal to the one interned from an empty span.
    /// </summary>
    [TestMethod]
    public void InternEmptyValueRoundTrips()
    {
        Utf8StringInterner interner = new();

        Utf8String empty = interner.Intern("");

        Assert.IsTrue(empty.IsEmpty);
        Assert.AreEqual(empty, interner.Intern(ReadOnlySpan<byte>.Empty));
    }


    /// <summary><c>Intern</c> throws <see cref="ArgumentNullException"/> for a null string.</summary>
    [TestMethod]
    public void InternStringRejectsNull()
    {
        Utf8StringInterner interner = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => interner.Intern((string)null!));
    }


    /// <summary>
    /// The constructor throws <see cref="ArgumentOutOfRangeException"/> for a zero or negative
    /// <c>maxEntries</c>.
    /// </summary>
    [TestMethod]
    public void ConstructorRejectsNonPositiveMaxEntries()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Utf8StringInterner(maxEntries: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Utf8StringInterner(maxEntries: -1));
    }


    /// <summary>
    /// Malformed UTF-8 is rejected by default and interned as opaque bytes when validation is off.
    /// </summary>
    [TestMethod]
    public void ValidationIsOnByDefaultAndCanBeOptedOut()
    {
        Utf8StringInterner validating = new();
        Assert.ThrowsExactly<ArgumentException>(() => validating.Intern([0xC3, 0x28]));

        Utf8StringInterner lenient = new(validateOnIntern: false);
        Utf8String interned = lenient.Intern([0xC3, 0x28]);
        Assert.AreEqual(2, interned.Length);
    }


    /// <summary>
    /// <c>TryGet</c> returns the interned value for present bytes and false for absent ones.
    /// </summary>
    [TestMethod]
    public void TryGetFindsInternedAndMissesAbsent()
    {
        Utf8StringInterner interner = new();

        Assert.IsFalse(interner.TryGet("absent"u8, out _));

        Utf8String interned = interner.Intern("present"u8);
        Assert.IsTrue(interner.TryGet("present"u8, out Utf8String found));
        Assert.AreEqual(interned, found);
    }


    /// <summary>
    /// <c>Clear</c> removes every entry: the count is zero and a cleared value is not found.
    /// </summary>
    [TestMethod]
    public void ClearEmptiesTheInterner()
    {
        Utf8StringInterner interner = new();
        interner.Intern("a"u8);
        interner.Intern("b"u8);

        interner.Clear();

        Assert.AreEqual(0, interner.Count);
        Assert.IsFalse(interner.TryGet("a"u8, out _));
    }


    /// <summary>
    /// Eviction keeps the count of a stream of unique values within twice <c>MaxEntries</c>.
    /// </summary>
    [TestMethod]
    public void EvictionBoundsTheLiveSetToAboutTwiceMaxEntries()
    {
        const int maxEntries = 8;
        Utf8StringInterner interner = new(maxEntries: maxEntries);

        //Without eviction, Count reaches the length of this stream of unique values.
        for(int i = 0; i < maxEntries * 20; i++)
        {
            interner.Intern(Encoding.UTF8.GetBytes($"unique-value-{i}"));
        }

        Assert.IsLessThanOrEqualTo(maxEntries * 2, interner.Count,
            "Two-generation eviction must bound a unique stream to about twice MaxEntries.");
    }


    /// <summary>A value held by the caller stays readable after the interner evicts it.</summary>
    [TestMethod]
    public void EvictedValueStillHeldStaysReadable()
    {
        const int maxEntries = 4;
        Utf8StringInterner interner = new(maxEntries: maxEntries);

        Utf8String held = interner.Intern("survivor"u8);

        //Push enough unique values to rotate several times, evicting the original from both generations.
        for(int i = 0; i < maxEntries * 8; i++)
        {
            interner.Intern(Encoding.UTF8.GetBytes($"filler-{i}"));
        }

        Assert.IsFalse(interner.TryGet("survivor"u8, out _), "The original value should have been evicted.");

        //A handed-out value roots its own bytes, so eviction never invalidates it.
        Assert.AreEqual("survivor", held.ToString());
    }


    /// <summary>
    /// A hit in the cold generation promotes the value to hot, so it survives the next rotation.
    /// </summary>
    [TestMethod]
    public void ColdHitIsPromotedAndSurvivesNextRotation()
    {
        const int maxEntries = 4;
        Utf8StringInterner interner = new(maxEntries: maxEntries);

        Utf8String original = interner.Intern("keeper"u8);

        //Fill hot to force a rotation, moving "keeper" into the cold generation.
        for(int i = 0; i < maxEntries; i++)
        {
            interner.Intern(Encoding.UTF8.GetBytes($"a-{i}"));
        }

        //Touch "keeper" so the cold hit promotes it back into hot.
        Assert.AreEqual(original, interner.Intern("keeper"u8));

        //Another rotation drops the old cold; the promoted copy must keep "keeper" alive.
        for(int i = 0; i < maxEntries; i++)
        {
            interner.Intern(Encoding.UTF8.GetBytes($"b-{i}"));
        }

        Assert.IsTrue(interner.TryGet("keeper"u8, out _), "A promoted cold hit must survive the next rotation.");
    }


    /// <summary>
    /// With a custom comparer, an interned value carries the comparer's normalized hash and repeated
    /// interning returns an equal value.
    /// </summary>
    [TestMethod]
    public void CustomComparerGivesDeterministicHashAndStillInterns()
    {
        Utf8StringComparer deterministic = Utf8StringComparer.Create(Fnv1a32);
        Utf8StringInterner interner = new(comparer: deterministic);

        Utf8String interned = interner.Intern("stable"u8);

        Assert.AreEqual(Utf8String.NormalizeHash(Fnv1a32("stable"u8)), interned.GetHashCode());
        Assert.AreEqual(interned, interner.Intern("stable"u8));
    }


    /// <summary>Concurrent interning of the same bytes produces one entry.</summary>
    [TestMethod]
    public void ConcurrentInterningOfOneValueProducesASingleEntry()
    {
        Utf8StringInterner interner = new();
        byte[] value = "contended"u8.ToArray();

        Parallel.For(0, 128, _ => interner.Intern(value));

        //GetOrAdd settles the race, so identical bytes collapse to exactly one interned entry.
        Assert.AreEqual(1, interner.Count);
    }


    /// <summary>
    /// Under concurrent interning of unique values every result round-trips its bytes and the count stays
    /// within four times <c>MaxEntries</c>.
    /// </summary>
    [TestMethod]
    public void ConcurrentInterningStaysConsistentAndBounded()
    {
        const int maxEntries = 64;
        Utf8StringInterner interner = new(maxEntries: maxEntries);

        Parallel.For(0, 20_000, i =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes($"value-{i}");
            Utf8String interned = interner.Intern(bytes);
            Assert.AreSequenceEqual(bytes, interned, "Every interned value must round-trip its bytes.");
        });

        //20,000 unique values stream through under contention; eviction keeps the live set near twice MaxEntries.
        Assert.IsLessThanOrEqualTo(maxEntries * 4, interner.Count);
    }


    /// <summary>
    /// A value longer than <c>maxValueLength</c> is returned without being cached, and a value within the
    /// limit is cached.
    /// </summary>
    [TestMethod]
    public void OversizedValuesAreReturnedButNotCached()
    {
        Utf8StringInterner interner = new(maxValueLength: 8);
        byte[] big = Encoding.UTF8.GetBytes(new string('x', 64));

        Utf8String oversized = interner.Intern(big);

        //The value is returned but never retained: the guard keeps one huge value from bloating the resident set.
        Assert.AreEqual(64, oversized.Length);
        Assert.IsFalse(interner.TryGet(big, out _));
        Assert.AreEqual(0, interner.Count);

        //A value within the limit is cached and deduplicated as usual.
        Utf8String small = interner.Intern("small"u8);
        Assert.IsTrue(interner.TryGet("small"u8, out _));
        Assert.AreEqual(small, interner.Intern("small"u8));
        Assert.AreEqual(1, interner.Count);
    }


    /// <summary>
    /// A value of exactly <c>maxValueLength</c> bytes is cached and a value one byte longer is not.
    /// </summary>
    [TestMethod]
    public void ValueAtExactlyMaxValueLengthIsCachedButOneByteOverIsNot()
    {
        const int maxValueLength = 8;
        Utf8StringInterner interner = new(maxValueLength: maxValueLength);

        byte[] atLimit = Encoding.UTF8.GetBytes(new string('x', maxValueLength));
        byte[] overLimit = Encoding.UTF8.GetBytes(new string('x', maxValueLength + 1));

        Utf8String first = interner.Intern(atLimit);
        Utf8String second = interner.Intern(atLimit);
        Assert.AreEqual(first, second);
        Assert.AreEqual(1, interner.Count, "A value of exactly MaxValueLength bytes must be cached.");

        interner.Intern(overLimit);
        Assert.AreEqual(1, interner.Count, "A value one byte past MaxValueLength must be returned uncached.");
    }


    /// <summary>
    /// <c>Intern</c> and <c>TryIntern</c> of a string match interning its UTF-8 bytes on both sides of the
    /// stackalloc size limit.
    /// </summary>
    [TestMethod]
    public void InternAndTryInternRoundTripAcrossTheStackallocBoundary()
    {
        //Encoding.UTF8.GetMaxByteCount(charCount) computes (charCount + 1) * 3. An 84-char string gives
        //85 * 3 = 255 bytes (<= the interner's 256-byte MaxStackallocBytes, so Intern(string) and
        //TryIntern(string, out _) take the stackalloc path); an 85-char string gives 86 * 3 = 258 bytes
        //(> 256, so they take the ArrayPool-backed path instead). Both must produce the same bytes as
        //interning the UTF-8 span directly.
        string stackallocBoundary = new('a', 84);
        string pooledBoundary = new('b', 85);

        Utf8StringInterner interner = new();

        Utf8String internedStackalloc = interner.Intern(stackallocBoundary);
        Assert.AreEqual(interner.Intern(Encoding.UTF8.GetBytes(stackallocBoundary)), internedStackalloc);

        Utf8String internedPooled = interner.Intern(pooledBoundary);
        Assert.AreEqual(interner.Intern(Encoding.UTF8.GetBytes(pooledBoundary)), internedPooled);

        Assert.IsTrue(interner.TryIntern(stackallocBoundary, out Utf8String tryStackalloc));
        Assert.AreEqual(internedStackalloc, tryStackalloc);

        Assert.IsTrue(interner.TryIntern(pooledBoundary, out Utf8String tryPooled));
        Assert.AreEqual(internedPooled, tryPooled);
    }


    /// <summary>
    /// The constructor throws <see cref="ArgumentOutOfRangeException"/> for a zero or negative
    /// <c>maxValueLength</c>.
    /// </summary>
    [TestMethod]
    public void ConstructorRejectsNonPositiveMaxValueLength()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Utf8StringInterner(maxValueLength: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Utf8StringInterner(maxValueLength: -1));
    }


    /// <summary>The interner records intern operations, hits and rotations on the supplied meter.</summary>
    [TestMethod]
    public void MeterRecordsInternOperationsHitsAndRotations()
    {
        using Meter meter = new("Test.Utf8StringInterner.Metrics");
        long operations = 0;
        long hits = 0;
        long rotations = 0;

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if(instrument.Meter == meter)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if(instrument.Name == Utf8StringInternerMetrics.InternOperationsTotal)
            {
                operations += measurement;
            }
            else if(instrument.Name == Utf8StringInternerMetrics.InternHitsTotal)
            {
                hits += measurement;
            }
            else if(instrument.Name == Utf8StringInternerMetrics.RotationsTotal)
            {
                rotations += measurement;
            }
        });

        listener.Start();

        Utf8StringInterner interner = new(maxEntries: 4, meter: meter);
        interner.Intern("repeat"u8);
        interner.Intern("repeat"u8);
        for(int i = 0; i < 12; i++)
        {
            interner.Intern(Encoding.UTF8.GetBytes($"v-{i}"));
        }

        Assert.IsGreaterThanOrEqualTo(14, operations, "Every intern call records an operation.");
        Assert.IsGreaterThanOrEqualTo(1, hits, "The repeated value records a hit.");
        Assert.IsGreaterThanOrEqualTo(1, rotations, "Filling past MaxEntries records rotations.");
    }


    /// <summary>
    /// The hot generation rotates once when the number of distinct values reaches <c>MaxEntries</c> and not
    /// before.
    /// </summary>
    [TestMethod]
    public void RotationTriggersExactlyAtTheHotGenerationBoundary()
    {
        //Rotate() fires when Interlocked.Increment(ref HotCount) >= MaxEntries. HotCount only advances on an
        //add to the hot table, so with maxEntries 4 the first three distinct values must record zero
        //rotations and the fourth must tip HotCount to 4 and rotate exactly once.
        const int maxEntries = 4;

        using Meter meter = new("Test.Utf8StringInterner.RotationBoundary");
        long rotations = 0;

        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if(instrument.Meter == meter && instrument.Name == Utf8StringInternerMetrics.RotationsTotal)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            Interlocked.Add(ref rotations, measurement);
        });

        listener.Start();

        Utf8StringInterner interner = new(maxEntries: maxEntries, meter: meter);

        interner.Intern("a"u8);
        interner.Intern("b"u8);
        interner.Intern("c"u8);

        Assert.AreEqual(0L, Interlocked.Read(ref rotations), "Three distinct values below MaxEntries must not rotate.");

        interner.Intern("d"u8);

        Assert.AreEqual(1L, Interlocked.Read(ref rotations), "The fourth distinct value tips HotCount to MaxEntries and rotates exactly once.");
    }


    /// <summary><see cref="Utf8StringInterner.Instance"/> returns the interner assigned to it.</summary>
    [TestMethod]
    [DoNotParallelize]
    public void AmbientInstanceIsSettable()
    {
        Utf8StringInterner? previous = Utf8StringInterner.Instance;
        try
        {
            Utf8StringInterner interner = new();
            Utf8StringInterner.Instance = interner;

            Assert.AreSame(interner, Utf8StringInterner.Instance);
        }
        finally
        {
            Utf8StringInterner.Instance = previous;
        }
    }


    /// <summary>
    /// <see cref="Utf8StringInterner.Shared"/> is not null and returns the same instance on every access.
    /// </summary>
    [TestMethod]
    public void SharedIsNeverNullAndIsTheSameInstanceEveryAccess()
    {
        Utf8StringInterner first = Utf8StringInterner.Shared;
        Utf8StringInterner second = Utf8StringInterner.Shared;

        Assert.IsNotNull(first, "Shared creates itself on first access, so it always exists.");
        Assert.AreSame(first, second, "Shared is a singleton: every access returns the one process-wide interner.");
    }


    /// <summary>
    /// Interning equal text twice through <see cref="Utf8StringInterner.Shared"/> returns one backing array.
    /// </summary>
    [TestMethod]
    public void SharedInternsEqualTextToOneValue()
    {
        //Shared is process-wide, so this test uses a literal no other test interns.
        const string Text = "shared-interns-equal-text-to-one-value";

        Utf8String first = Utf8StringInterner.Shared.Intern(Text);
        Utf8String second = Utf8StringInterner.Shared.Intern(Text);

        //Utf8String equality is pure content comparison, so only equal backing memory proves the value was cached.
        Assert.AreEqual(first.Memory, second.Memory,
            "Interning equal text twice through Shared must hand back the one interned backing array.");
        Assert.AreEqual(Text, first.ToString());
    }


    /// <summary>
    /// <see cref="Utf8StringInterner.Shared"/> is a separate instance from the ambient
    /// <see cref="Utf8StringInterner.Instance"/> and keeps its own table.
    /// </summary>
    [TestMethod]
    [DoNotParallelize]
    public void SharedIsIndependentOfTheAmbientInstance()
    {
        const string Text = "shared-is-independent-of-the-ambient-instance";

        Utf8StringInterner? previous = Utf8StringInterner.Instance;
        try
        {
            Utf8StringInterner ambient = new();
            Utf8StringInterner.Instance = ambient;
            Utf8StringInterner shared = Utf8StringInterner.Shared;

            //The ambient slot is an application's own installation; Shared is the self-created default beside it.
            Assert.AreNotSame(ambient, shared, "Installing an ambient interner must not become Shared.");
            Assert.AreSame(shared, Utf8StringInterner.Shared, "Shared stays the same instance across an ambient set.");

            Utf8String sharedValue = shared.Intern(Text);
            Assert.IsTrue(shared.TryGet(Encoding.UTF8.GetBytes(Text), out _));
            Assert.IsFalse(ambient.TryGet(Encoding.UTF8.GetBytes(Text), out _),
                "The two interners keep separate tables.");
            Assert.AreEqual(Text, sharedValue.ToString());
        }
        finally
        {
            Utf8StringInterner.Instance = previous;
        }
    }


    /// <summary>
    /// <c>TryIntern</c> returns false with the empty value for a string that contains an unpaired surrogate,
    /// and interns nothing.
    /// </summary>
    [TestMethod]
    public void TryInternRejectsUnpairedSurrogateWithoutInterningIt()
    {
        Utf8StringInterner interner = new();

        Assert.IsFalse(interner.TryIntern("\ud800", out Utf8String lone));
        Assert.AreEqual(Utf8String.Empty, lone);

        Assert.IsFalse(interner.TryIntern("a\ud800b", out Utf8String embedded));
        Assert.AreEqual(Utf8String.Empty, embedded);

        //The string is long enough to take the pooled-buffer branch rather than the stackalloc one.
        string longIllFormed = new string('a', 200) + "\ud800";
        Assert.IsFalse(interner.TryIntern(longIllFormed, out Utf8String pooled));
        Assert.AreEqual(Utf8String.Empty, pooled);

        //A rejected value must leave no trace: nothing was hashed, copied or cached.
        Assert.AreEqual(0, interner.Count, "A rejected string must not be interned.");
        Assert.IsFalse(interner.TryGet("a\ufffdb"u8, out _),
            "The strict path must not fall back to the replacement encoding.");
    }


    /// <summary>
    /// <c>TryIntern</c> accepts well-formed text, surrogate pairs and long strings included, and shares one
    /// table with <c>Intern</c>.
    /// </summary>
    [TestMethod]
    public void TryInternSucceedsForWellFormedTextAndSharesInternStringsTable()
    {
        Utf8StringInterner interner = new();

        Assert.IsTrue(interner.TryIntern("well-formed", out Utf8String strict));
        Assert.AreEqual("well-formed", strict.ToString());

        //The strict and lossy paths delegate to one intern, so they hand back one interned value.
        Utf8String lossy = interner.Intern("well-formed");
        Assert.AreEqual(strict, lossy);
        Assert.AreEqual(1, interner.Count);

        //Well-formed surrogate pairs transcode fine and take the same path.
        Assert.IsTrue(interner.TryIntern("emoji \ud83d\ude00", out Utf8String pair));
        Assert.AreEqual("emoji \ud83d\ude00", pair.ToString());
        Assert.AreEqual(pair.Memory, interner.Intern("emoji \ud83d\ude00").Memory,
            "The surrogate-pair value must come back as the one interned backing array.");

        //The string is long enough to take the pooled-buffer branch rather than the stackalloc one.
        string longValue = new('b', 400);
        Assert.IsTrue(interner.TryIntern(longValue, out Utf8String pooled));
        Assert.AreEqual(longValue, pooled.ToString());
        Assert.AreEqual(pooled.Memory, interner.Intern(longValue).Memory,
            "The pooled-branch value must come back as the one interned backing array.");

        //Each distinct value is one entry: the surrogate-pair and pooled branches are interned, not merely
        //returned.
        Assert.AreEqual(3, interner.Count);
    }


    /// <summary><c>TryIntern</c> throws <see cref="ArgumentNullException"/> for a null string.</summary>
    [TestMethod]
    public void TryInternRejectsNull()
    {
        Utf8StringInterner interner = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => interner.TryIntern(null!, out _));
    }


    /// <summary>
    /// <c>Intern</c> encodes an unpaired surrogate as U+FFFD, so the result equals the value interned from
    /// the replacement-character string.
    /// </summary>
    [TestMethod]
    public void InternStringReplacesIllFormedUtf16WithReplacementCharacter()
    {
        Utf8StringInterner interner = new();

        Utf8String illFormed = interner.Intern("a\ud800b");
        Utf8String replacement = interner.Intern("a\ufffdb");

        //Under the lossy contract Encoding.UTF8's replacement fallback collapses distinct .NET strings onto
        //one value.
        Assert.AreEqual(replacement, illFormed);
        Assert.AreEqual("a\ufffdb", illFormed.ToString());
        Assert.AreEqual(1, interner.Count);
    }


    /// <summary>
    /// Values interned concurrently with <c>Clear</c> round-trip their bytes, and a final <c>Clear</c> leaves
    /// the interner empty.
    /// </summary>
    [TestMethod]
    public void ConcurrentClearAndInternStayConsistent()
    {
        Utf8StringInterner interner = new(maxEntries: 16);

        //Interleave Clears with interning across threads: every returned value must still round-trip,
        //and a Clear must never be undone by a concurrent rotation.
        Parallel.For(0, 20_000, i =>
        {
            if(i % 250 == 0)
            {
                interner.Clear();
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes($"value-{i}");
            Utf8String interned = interner.Intern(bytes);
            Assert.AreSequenceEqual(bytes, interned, "A value interned during a Clear must never be torn.");
        });

        //A final Clear with no concurrent interning must leave the interner empty.
        interner.Clear();
        Assert.AreEqual(0, interner.Count);
    }


    /// <summary>
    /// A small, fixed-seed, dependency-free deterministic hash standing in for a cross-process-stable function.
    /// </summary>
    private static int Fnv1a32(ReadOnlySpan<byte> bytes)
    {
        const uint OffsetBasis = 2166136261;
        const uint Prime = 16777619;

        uint hash = OffsetBasis;
        foreach(byte b in bytes)
        {
            hash = (hash ^ b) * Prime;
        }

        return unchecked((int)hash);
    }
}
