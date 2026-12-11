using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Tests;

/// <summary>
/// Tests of the tag tree (ISO/IEC 15444-1 Annex B.10.2): that a single leaf answers its own value, that a
/// threshold stops the descent, and that a value a parent was given is not coded again for its other leaves.
/// </summary>
public sealed class JpxTagTreeTests
{
    /// <summary>A one-leaf tree answers from a single bit: one sets the value to zero, zero leaves it unknown.</summary>
    [Fact]
    public void Reads_a_single_leaf_from_a_single_bit()
    {
        var known = new JpxTagTree(1, 1);
        var set = new JpxBitReader([0x80]);

        Assert.True(known.Decode(ref set, 0, 1));

        var unknown = new JpxTagTree(1, 1);
        var clear = new JpxBitReader([0x00]);

        Assert.False(unknown.Decode(ref clear, 0, 1));
    }

    /// <summary>
    /// A parent's value serves every leaf below it: the second leaf costs only its own bits, so the reader has
    /// still consumed one byte after two leaves were read from a two-by-two tree.
    /// </summary>
    [Fact]
    public void Shares_a_parent_value_between_its_leaves()
    {
        var tree = new JpxTagTree(2, 2);
        var reader = new JpxBitReader([0b1100_0000]);

        Assert.True(tree.Decode(ref reader, 0, 2));
        Assert.False(tree.Decode(ref reader, 1, 2));
        Assert.Equal(1, reader.BytesConsumed);
    }

    /// <summary>A value already known to a leaf is answered without reading another bit.</summary>
    [Fact]
    public void Answers_a_known_leaf_without_reading_again()
    {
        var tree = new JpxTagTree(2, 2);
        var reader = new JpxBitReader([0b1100_0000]);

        Assert.True(tree.Decode(ref reader, 0, 1));
        Assert.True(tree.Decode(ref reader, 0, 1));
        Assert.Equal(1, reader.BytesConsumed);
    }

    /// <summary>A tree of no leaves or no rows is a caller's mistake and is refused.</summary>
    [Fact]
    public void Rejects_a_tree_without_leaves()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JpxTagTree(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JpxTagTree(1, 0));
    }

    /// <summary>A leaf outside the tree is a caller's mistake and is refused.</summary>
    [Fact]
    public void Rejects_a_leaf_outside_the_tree()
    {
        var tree = new JpxTagTree(2, 2);

        Assert.Throws<ArgumentOutOfRangeException>(() => ReadLeaf(tree, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ReadLeaf(tree, 4));
    }

    /// <summary>Reads one leaf, so a refusal can be asserted without capturing a reader in a lambda.</summary>
    /// <param name="tree">The tree to read from.</param>
    /// <param name="leaf">The leaf to read.</param>
    private static void ReadLeaf(JpxTagTree tree, int leaf)
    {
        var reader = new JpxBitReader([0b1000_0000]);
        tree.Decode(ref reader, leaf, 1);
    }
}
