using SharpCorePDF.Domain.ReadModels;
using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Reading.LayoutAnalysis;

namespace SharpCorePDF.Tests;

/// <summary>
/// Tests of the rule that turns glyphs into words: where a word ends, and what the two glyphs of one line
/// compared against each other decide.
/// </summary>
/// <remarks>
/// The fixtures carry the three shapes the sample documents did not, which the scoped mutation reading in
/// <c>docs/mutation-testing.md</c> named as the survivors of <c>WordExtractor</c>: two glyph sizes on one
/// baseline, a drift that equals the tolerance and a drift that passes it. Each test below fails on one of
/// those mutants, and the read is asserted to the word's text and its glyph order rather than to a count.
/// </remarks>
public sealed class WordExtractorTests
{
    /// <summary>
    /// Two glyphs of different sizes whose baselines drift within the larger size's tolerance are one word: the
    /// allowance is the larger of the two sizes, not the smaller.
    /// </summary>
    [Fact]
    public void Groups_glyphs_of_two_sizes_on_one_baseline_as_one_word()
    {
        var words = Extract(
            Raw,
            Glyph("a", 0d, 100d, 5d, 10d),
            Glyph("b", 6d, 108d, 10d, 20d));

        Assert.Equal("ab", Assert.Single(words).Text);
    }

    /// <summary>A drift of exactly the tolerance is still the same line: the comparison includes its boundary.</summary>
    [Fact]
    public void Keeps_glyphs_whose_baseline_drift_equals_the_tolerance_in_one_word()
    {
        var words = Extract(
            Raw,
            Glyph("a", 0d, 100d, 5d, 10d),
            Glyph("b", 6d, 105d, 5d, 10d));

        Assert.Equal("ab", Assert.Single(words).Text);
    }

    /// <summary>A drift past the tolerance is another line, which is what the tolerance is for.</summary>
    [Fact]
    public void Splits_glyphs_whose_baseline_drift_passes_the_tolerance()
    {
        var words = Extract(
            Raw,
            Glyph("a", 0d, 100d, 5d, 10d),
            Glyph("b", 6d, 110d, 5d, 10d));

        Assert.Equal(["a", "b"], words.Select(word => word.Text));
    }

    /// <summary>
    /// A right-to-left run is read in its own direction once the page's order puts it on one line, and a pair
    /// only the larger size keeps together is still one run.
    /// </summary>
    [Fact]
    public void Reverses_a_right_to_left_run_that_only_the_larger_size_keeps_on_one_line()
    {
        var words = Extract(
            PageOrder,
            Glyph("a", 30d, 100d, -10d, 10d),
            Glyph("b", 20d, 108d, -10d, 20d));

        Assert.Equal("ab", string.Concat(words.Select(word => word.Text)));
    }

    /// <summary>
    /// A right-to-left pair whose baselines drift past the tolerance is two runs of one, and reversing one glyph
    /// changes nothing: the drawing order is what the words keep.
    /// </summary>
    [Fact]
    public void Does_not_reverse_a_right_to_left_pair_whose_baseline_drift_passes_the_tolerance()
    {
        var words = Extract(
            PageOrder,
            Glyph("a", 30d, 100d, -10d, 10d),
            Glyph("b", 20d, 108d, -10d, 10d));

        Assert.Equal("ba", string.Concat(words.Select(word => word.Text)));
    }

    /// <summary>A drift of exactly the tolerance keeps the right-to-left pair on one line, so it is reversed.</summary>
    [Fact]
    public void Reverses_a_right_to_left_pair_whose_baseline_drift_equals_the_tolerance()
    {
        var words = Extract(
            PageOrder,
            Glyph("a", 30d, 100d, -10d, 10d),
            Glyph("b", 20d, 105d, -10d, 10d));

        Assert.Equal("ab", string.Concat(words.Select(word => word.Text)));
    }

    private static PdfWordExtractionOptions Raw => new() { Strategy = PdfWordExtractionStrategy.Raw };

    private static PdfWordExtractionOptions PageOrder => new() { Strategy = PdfWordExtractionStrategy.NearestNeighbour };

    private static PdfGlyph Glyph(string text, double x, double y, double width, double size) =>
        new() { Text = text, PageNumber = 1, X = x, Y = y, Width = width, FontSize = size };

    private static IReadOnlyList<PdfWord> Extract(PdfWordExtractionOptions options, params PdfGlyph[] glyphs) =>
        WordExtractor.Extract(new PdfReadResult<PdfGlyph> { Items = glyphs }, options).Items;
}
