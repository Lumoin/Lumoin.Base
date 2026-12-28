using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lumoin.Base.Tests;

/// <summary>
/// Tests for <see cref="Tag"/>: a type-keyed metadata set whose equality is by content and
/// order-independent, with values written and read only through their type.
/// </summary>
[TestClass]
public sealed class TagTests
{
    /// <summary>
    /// A struct value of the tag tests. A boxed struct entry takes part in content equality by value, not
    /// by box identity.
    /// </summary>
    private readonly record struct Kind(int Code);


    /// <summary>A tag created from one value returns that value by its type and has one entry.</summary>
    [TestMethod]
    public void CreateAndGetRoundTrip()
    {
        Tag tag = Tag.Create(42);

        Assert.AreEqual(42, tag.Get<int>());
        Assert.AreEqual(1, tag.Count);
    }


    /// <summary>
    /// <c>With</c> adds a value of a new type and replaces the value of a type that is present.
    /// </summary>
    [TestMethod]
    public void WithAddsAndReplaces()
    {
        Tag tag = Tag.Create(42).With("hello").With(new Kind(7));

        Assert.AreEqual(42, tag.Get<int>());
        Assert.AreEqual("hello", tag.Get<string>());
        Assert.AreEqual(new Kind(7), tag.Get<Kind>());
        Assert.AreEqual(3, tag.Count);

        //A second value of the same type replaces the first.
        Tag replaced = tag.With(99);
        Assert.AreEqual(99, replaced.Get<int>());
        Assert.AreEqual(3, replaced.Count);
    }


    /// <summary>
    /// <c>Without</c> removes the entry of the type, returns the same instance when the type is absent, and
    /// returns <see cref="Tag.Empty"/> when it removes the last entry.
    /// </summary>
    [TestMethod]
    public void WithoutRemovesAndReturnsSameWhenAbsentAndEmptyWhenLast()
    {
        Tag tag = Tag.Create(42).With("hello");

        Tag withoutInt = tag.Without<int>();
        Assert.IsFalse(withoutInt.Contains<int>());
        Assert.IsTrue(withoutInt.Contains<string>());

        //Removing an absent key returns the same instance.
        Assert.AreSame(tag, tag.Without<bool>());

        //Removing the last entry yields the shared Empty.
        Assert.AreSame(Tag.Empty, Tag.Create(42).Without<int>());
    }


    /// <summary><c>TryGet</c> and <c>Contains</c> report whether a value of the type is present.</summary>
    [TestMethod]
    public void TryGetAndContainsReportPresence()
    {
        Tag tag = Tag.Create("value");

        Assert.IsTrue(tag.TryGet(out string? present));
        Assert.AreEqual("value", present);
        Assert.IsTrue(tag.Contains<string>());

        Assert.IsFalse(tag.TryGet(out int _));
        Assert.IsFalse(tag.Contains<int>());
    }


    /// <summary>
    /// <c>Get</c> throws <see cref="KeyNotFoundException"/> when no value of the type is present.
    /// </summary>
    [TestMethod]
    public void GetThrowsWhenAbsent()
    {
        Tag tag = Tag.Empty;

        Assert.ThrowsExactly<KeyNotFoundException>(() => tag.Get<int>());
    }


    /// <summary><see cref="Tag.Empty"/> has a count of zero and no entries.</summary>
    [TestMethod]
    public void EmptyHasNoEntries()
    {
        Assert.AreEqual(0, Tag.Empty.Count);
        Assert.IsEmpty(Tag.Empty.Entries);
    }


    /// <summary>
    /// Two separately built tags with the same content are equal and have the same hash code.
    /// </summary>
    [TestMethod]
    public void EqualityIsByContentAcrossDistinctInstances()
    {
        //Two independently built tags with identical content must be equal: Tag compares its entries by
        //content.
        Tag a = Tag.Create(42).With("hello").With(new Kind(7));
        Tag b = Tag.Create(42).With("hello").With(new Kind(7));

        Assert.AreNotSame(a, b);
        Assert.AreEqual(a, b);
        Assert.IsTrue(a == b);
        Assert.IsFalse(a != b);
        Assert.AreEqual(a.GetHashCode(), b.GetHashCode());
    }


    /// <summary>
    /// Equality and the hash code do not depend on the order in which the entries are added.
    /// </summary>
    [TestMethod]
    public void EqualityAndHashAreOrderIndependent()
    {
        Tag built1 = Tag.Create(42).With("hello").With(new Kind(7));
        Tag built2 = Tag.Create(new Kind(7)).With(42).With("hello");

        Assert.AreEqual(built1, built2);
        Assert.AreEqual(built1.GetHashCode(), built2.GetHashCode());
    }


    /// <summary>Tags that differ in a value or in the set of entries are not equal.</summary>
    [TestMethod]
    public void DifferentContentIsNotEqual()
    {
        Tag a = Tag.Create(42).With("hello");
        Tag b = Tag.Create(42).With("world");
        Tag c = Tag.Create(42);

        Assert.AreNotEqual(a, b);
        Assert.AreNotEqual(a, c);
        Assert.IsTrue(a != b);
    }


    /// <summary>
    /// A tag is not equal to null through <c>Equals</c> or through the equality operators with null on either
    /// side.
    /// </summary>
    [TestMethod]
    [DataRow(null)]
    public void NullComparisonsAreConsistent(Tag? nullTag)
    {
        //The null comes in through a parameter, so the compiler cannot prove the comparisons below are
        //dead code and they run.
        Tag tag = Tag.Create(42);

        Assert.IsFalse(tag.Equals(nullTag));
        Assert.IsFalse(tag == nullTag);
        Assert.IsFalse(nullTag == tag);
        Assert.IsTrue(tag != nullTag);
    }


    /// <summary>
    /// <c>Equals(object)</c> is true for a tag with the same content and false for an object of another type.
    /// </summary>
    [TestMethod]
    public void ObjectEqualsMatchesTypedEqualityAndRejectsOtherTypes()
    {
        Tag a = Tag.Create(42).With("hello");
        Tag b = Tag.Create(42).With("hello");

        Assert.IsTrue(((object)a).Equals(b));
        Assert.IsFalse(((object)a).Equals("not a tag"));
    }


    /// <summary>
    /// <c>ToString</c> renders the empty tag as "Tag: (empty)" and a single-entry tag as "Tag: [Int32=42]".
    /// </summary>
    [TestMethod]
    public void ToStringFormatsEmptyAndSingleEntryTags()
    {
        Assert.AreEqual("Tag: (empty)", Tag.Empty.ToString());
        Assert.AreEqual("Tag: [Int32=42]", Tag.Create(42).ToString());
    }


    /// <summary><c>ToString</c> of a two-entry tag is bracketed and contains both entries.</summary>
    [TestMethod]
    public void ToStringFormatsTwoEntryTagWithBracketsAndBothEntries()
    {
        //FrozenDictionary order is unspecified, so a multi-entry tag can only be asserted structurally and
        //by substring — no exact full-string comparison, unlike the single-entry case above.
        string result = Tag.Create(42).With("hello").ToString();

        Assert.IsTrue(result.StartsWith("Tag: [", StringComparison.Ordinal), $"'{result}' should start with 'Tag: ['.");
        Assert.AreEqual(']', result[^1], $"'{result}' should end with ']'.");
        Assert.Contains("Int32=42", result, "The Int32 entry must be present.");
        Assert.Contains("String=hello", result, "The String entry must be present.");
    }


    /// <summary><c>Entries</c> holds one pair per value, keyed by the type of the value.</summary>
    [TestMethod]
    public void EntriesProjectsTypeKeyedPairs()
    {
        Tag tag = Tag.Create(42).With("hello");

        HashSet<Type> keys = tag.Entries.Select(entry => entry.Key).ToHashSet();

        Assert.HasCount(2, tag.Entries);
        Assert.Contains(typeof(int), keys);
        Assert.Contains(typeof(string), keys);
    }


    /// <summary>A tag emptied by <c>Without</c> equals <see cref="Tag.Empty"/>.</summary>
    [TestMethod]
    public void EmptyTagsAreEqual()
    {
        Assert.AreEqual(Tag.Empty, Tag.Create(1).Without<int>());
        Assert.IsTrue(Tag.Empty == Tag.Create(1).Without<int>());
    }
}
