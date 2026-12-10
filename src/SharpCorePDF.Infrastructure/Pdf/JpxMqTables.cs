namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The probability table of the MQ arithmetic coder (ISO/IEC 15444-1 Annex C, Table C.2).
/// </summary>
/// <remarks>
/// <para>
/// A state is an index in <c>0..46</c>. A context adds a most-probable-symbol bit on top of it, but this
/// table keeps the four columns the decoder and the tests both need: the probability estimate, the two
/// transitions, and whether the most probable symbol flips when the least probable one is coded.
/// </para>
/// <para>
/// The values are the normative ones, and the tests compare the first thirteen states against the rows
/// OpenJPEG states, so a transcription slip is caught rather than decoded into wrong samples. The remaining
/// states are validated end to end by the fixture comparison in the tier-1 slice.
/// </para>
/// </remarks>
internal static class JpxMqTables
{
    /// <summary>The number of states in the table.</summary>
    public const int StateCount = 47;

    /// <summary>The probability estimate of each state, as a 16-bit value.</summary>
    public static readonly ushort[] Qe =
    [
        0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401, 0x4801, 0x3801,
        0x3001, 0x2401, 0x1C01, 0x1601, 0x5601, 0x5401, 0x5101, 0x4801, 0x3801, 0x3401,
        0x3001, 0x2801, 0x2401, 0x2201, 0x1C01, 0x1801, 0x1601, 0x1401, 0x1201, 0x1101,
        0x0AC1, 0x09C1, 0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085,
        0x0049, 0x0025, 0x0015, 0x0009, 0x0005, 0x0001, 0x5601,
    ];

    /// <summary>The state a context moves to when the coded symbol is its most probable one.</summary>
    public static readonly byte[] NextMps =
    [
        1, 2, 3, 4, 5, 38, 7, 8, 9, 10,
        11, 12, 13, 29, 15, 16, 17, 18, 19, 20,
        21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
        31, 32, 33, 34, 35, 36, 37, 38, 39, 40,
        41, 42, 43, 44, 45, 45, 46,
    ];

    /// <summary>The state a context moves to when the coded symbol is its least probable one.</summary>
    public static readonly byte[] NextLps =
    [
        1, 6, 9, 12, 29, 33, 6, 14, 14, 14,
        17, 18, 20, 21, 14, 14, 15, 16, 17, 18,
        19, 19, 20, 21, 22, 23, 24, 25, 26, 27,
        28, 29, 30, 31, 32, 33, 34, 35, 36, 37,
        38, 39, 40, 41, 42, 43, 46,
    ];

    /// <summary>Whether the most probable symbol flips when the least probable symbol is coded.</summary>
    public static readonly bool[] SwitchMps =
    [
        true, false, false, false, false, false, true, false, false, false,
        false, false, false, false, true, false, false, false, false, false,
        false, false, false, false, false, false, false, false, false, false,
        false, false, false, false, false, false, false, false, false, false,
        false, false, false, false, false, false, false,
    ];
}
