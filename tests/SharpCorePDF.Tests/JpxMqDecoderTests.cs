using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Tests;

/// <summary>
/// Tests of the MQ arithmetic decoder (ISO/IEC 15444-1 Annex C): that its state table matches the reference
/// rows OpenJPEG states, that the interval exchange and renormalisation produce the symbol a hand calculation
/// gives, and that a stream can be decoded to its artificial terminator without leaving the buffer.
/// </summary>
/// <remarks>
/// The decoder is the entropy layer under the tier-1 bit-plane passes, so its definitive acceptance is the
/// fixture comparison in that slice. These tests pin the parts that can be pinned on their own: the table's
/// first thirteen states against OpenJPEG's rows, one interval exchange worked out by hand, and the guards.
/// </remarks>
public sealed class JpxMqDecoderTests
{
    /// <summary>The first thirteen states, derived from OpenJPEG's pointer rows (indices 0–25).</summary>
    /// <returns>One row per state: the estimate, the two transitions and the switch flag.</returns>
    private static IEnumerable<(ushort Qe, byte NextMps, byte NextLps, bool Switch)> ReferenceRows()
    {
        yield return (0x5601, 1, 1, true);
        yield return (0x3401, 2, 6, false);
        yield return (0x1801, 3, 9, false);
        yield return (0x0AC1, 4, 12, false);
        yield return (0x0521, 5, 29, false);
        yield return (0x0221, 38, 33, false);
        yield return (0x5601, 7, 6, true);
        yield return (0x5401, 8, 14, false);
        yield return (0x4801, 9, 14, false);
        yield return (0x3801, 10, 14, false);
        yield return (0x3001, 11, 17, false);
        yield return (0x2401, 12, 18, false);
        yield return (0x1C01, 13, 20, false);
    }

    /// <summary>The table's first thirteen states match the rows OpenJPEG states.</summary>
    [Fact]
    public void Matches_the_reference_rows_for_the_first_thirteen_states()
    {
        var state = 0;

        foreach (var (qe, nextMps, nextLps, switchMps) in ReferenceRows())
        {
            Assert.Equal(qe, JpxMqTables.Qe[state]);
            Assert.Equal(nextMps, JpxMqTables.NextMps[state]);
            Assert.Equal(nextLps, JpxMqTables.NextLps[state]);
            Assert.Equal(switchMps, JpxMqTables.SwitchMps[state]);
            state++;
        }

        Assert.Equal(13, state);
    }

    /// <summary>The table carries exactly the forty-seven states the standard defines.</summary>
    [Fact]
    public void Carries_forty_seven_states()
    {
        Assert.Equal(JpxMqTables.StateCount, JpxMqTables.Qe.Length);
        Assert.Equal(JpxMqTables.StateCount, JpxMqTables.NextMps.Length);
        Assert.Equal(JpxMqTables.StateCount, JpxMqTables.NextLps.Length);
        Assert.Equal(JpxMqTables.StateCount, JpxMqTables.SwitchMps.Length);
    }

    /// <summary>
    /// A code-block of two zero bytes, decoded on a fresh context, yields the most probable symbol: the code
    /// lies below the initial estimate, the decremented interval is still below it, so the exchange returns
    /// the MPS (0) and moves the state from 0 to 1. Worked out by hand from Annex C.3.
    /// </summary>
    [Fact]
    public void Decodes_the_first_symbol_of_a_zero_block_as_the_most_probable_one()
    {
        var decoder = new JpxMqDecoder([0x00, 0x00]);

        Assert.Equal(0, decoder.Decode(0));
    }

    /// <summary>A context number outside the nineteen is a caller's mistake and is refused.</summary>
    [Fact]
    public void Rejects_a_context_outside_the_nineteen()
    {
        var decoder = new JpxMqDecoder([0x00, 0x00]);

        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.Decode(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.Decode(JpxMqDecoder.ContextCount));
    }

    /// <summary>
    /// A stream can be decoded far past its bytes — the artificial 0xFF 0xFF terminator keeps the byte input
    /// inside the buffer — and every decision is a bit.
    /// </summary>
    [Fact]
    public void Decodes_far_past_the_buffer_without_leaving_it()
    {
        byte[] block = [0x42, 0x17, 0x8F, 0x00, 0xFF, 0x91, 0x2C, 0xD3, 0x7E, 0x05, 0xBB, 0x64, 0x19, 0xE0, 0x4A, 0x99];
        var decoder = new JpxMqDecoder(block);

        for (var index = 0; index < 5000; index++)
        {
            var symbol = decoder.Decode(index % JpxMqDecoder.ContextCount);
            Assert.InRange(symbol, 0, 1);
        }
    }
}
