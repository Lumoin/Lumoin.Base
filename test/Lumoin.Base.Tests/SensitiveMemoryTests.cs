using System.Buffers;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Tests;

/// <summary>
/// Tests for the <see cref="SensitiveMemory"/> base: it owns its buffer, exposes only read-only views, clears the
/// bytes on disposal, and compares by content.
/// </summary>
[TestClass]
public sealed class SensitiveMemoryTests
{
    /// <summary>A concrete subclass for exercising the abstract base.</summary>
    private sealed class TestDocument(IMemoryOwner<byte> owner, Tag tag, Activity? lifetime = null): SensitiveMemory(owner, tag, lifetime);

    /// <summary>
    /// An owner over a caller-held array, whose Dispose does not clear, so a test can observe that
    /// SensitiveMemory.Dispose itself wiped the bytes.
    /// </summary>
    private sealed class HeldOwner(byte[] buffer): IMemoryOwner<byte>
    {
        /// <summary>The caller-held array.</summary>
        public byte[] Buffer => buffer;

        /// <summary>The whole caller-held array.</summary>
        public Memory<byte> Memory => buffer;

        /// <summary>Does nothing; the array keeps its content.</summary>
        public void Dispose()
        {
        }
    }


    /// <summary>The read-only span and the read-only memory both expose the owned bytes.</summary>
    [TestMethod]
    public void ExposesTheBytesAsReadOnly()
    {
        byte[] bytes = [10, 20, 30];
        using TestDocument document = new(new HeldOwner(bytes), Tag.Empty);

        Assert.AreSequenceEqual(bytes, document.AsReadOnlySpan());
        Assert.AreSequenceEqual(bytes, document.AsReadOnlyMemory());
    }


    /// <summary>Dispose zeroes the bytes of the owned buffer.</summary>
    [TestMethod]
    public void DisposeClearsTheUnderlyingBytes()
    {
        byte[] bytes = [1, 2, 3, 4];
        HeldOwner owner = new(bytes);
        TestDocument document = new(owner, Tag.Empty);

        document.Dispose();

        Assert.AreSequenceEqual(new byte[] { 0, 0, 0, 0 }, owner.Buffer, "Dispose must wipe the sensitive bytes.");
    }


    /// <summary>
    /// <c>AsReadOnlySpan</c> on a disposed instance throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    [TestMethod]
    public void AccessingAfterDisposeThrows()
    {
        TestDocument document = new(new HeldOwner([1, 2, 3]), Tag.Empty);
        document.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => document.AsReadOnlySpan().Length);
    }


    /// <summary>
    /// <c>AsReadOnlyMemory</c> on a disposed instance throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    [TestMethod]
    public void AsReadOnlyMemoryAfterDisposeThrows()
    {
        TestDocument document = new(new HeldOwner([1, 2, 3]), Tag.Empty);
        document.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => document.AsReadOnlyMemory().Length);
    }


    /// <summary>A second dispose does not throw and leaves the bytes zeroed.</summary>
    [TestMethod]
    public void DisposingTwiceDoesNotThrow()
    {
        byte[] bytes = [1, 2, 3];
        TestDocument document = new(new HeldOwner(bytes), Tag.Empty);

        document.Dispose();
        document.Dispose();

        Assert.AreSequenceEqual(new byte[] { 0, 0, 0 }, bytes, "The bytes must be wiped exactly once by the first dispose, not corrupted by the second.");
    }


    /// <summary>
    /// Instances with equal bytes are equal and have the same hash code, and instances with different bytes
    /// are not equal.
    /// </summary>
    [TestMethod]
    public void EqualityIsByContent()
    {
        using TestDocument a = new(new HeldOwner([1, 2, 3]), Tag.Empty);
        using TestDocument b = new(new HeldOwner([1, 2, 3]), Tag.Empty);
        using TestDocument c = new(new HeldOwner([1, 2, 4]), Tag.Empty);

        Assert.AreEqual(a, b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());
        Assert.AreNotEqual(a, c);
    }


    /// <summary>The constructor throws <see cref="ArgumentNullException"/> for a null owner.</summary>
    [TestMethod]
    public void ConstructorRejectsNullOwner()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new TestDocument(null!, Tag.Empty));
    }


    /// <summary>Dispose stops the lifetime activity and tags it with the lifetime in milliseconds.</summary>
    [TestMethod]
    public void LifetimeActivityIsStoppedAndStampedOnDispose()
    {
        using ActivitySource source = new("Test.SensitiveMemory.Lifetime");
        using ActivityListener listener = new()
        {
            ShouldListenTo = static s => s.Name == "Test.SensitiveMemory.Lifetime",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };

        ActivitySource.AddActivityListener(listener);

        Activity activity = source.StartActivity("lifetime")!;
        Assert.IsNotNull(activity);

        TestDocument document = new(new HeldOwner([1, 2, 3]), Tag.Empty, activity);
        document.Dispose();

        Assert.IsTrue(activity.IsStopped, "Dispose must stop the bounded lifetime activity.");
        Assert.IsNotNull(activity.GetTagItem(SensitiveMemoryTelemetry.LifetimeMs));
    }


    /// <summary>
    /// An instance over <see cref="EmptyMemoryOwner.Instance"/> stays readable and empty after it is
    /// disposed.
    /// </summary>
    [TestMethod]
    public void DisposingEmptyOwnerBackedValueDoesNotPoisonTheSingleton()
    {
        TestDocument shared = new(EmptyMemoryOwner.Instance, Tag.Empty);

        shared.Dispose();

        //The guard skipped the disposed transition, so a shared empty stays usable for later callers.
        Assert.IsEmpty(shared.AsReadOnlySpan());
        Assert.IsEmpty(shared.AsReadOnlyMemory());
    }
}
