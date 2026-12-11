namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The MQ arithmetic decoder of ISO/IEC 15444-1 Annex C.3, which turns a JPEG 2000 code-block's bytes back
/// into the binary decisions the tier-1 coder made.
/// </summary>
/// <remarks>
/// <para>
/// One decoder owns the nineteen contexts a code-block uses. Each context carries a state index and a
/// most-probable-symbol bit; <see cref="Decode"/> exchanges an interval, renormalises, and returns the
/// decision as 0 or 1. The byte input follows the standard's rule that a <c>0xFF</c> followed by a byte above
/// <c>0x8F</c> is a marker rather than data, and a buffer that runs out is read as the artificial
/// <c>0xFF 0xFF</c> terminator the standard prescribes.
/// </para>
/// <para>
/// This is the entropy layer only. The bit-plane passes that call it are the next slice, and the fixture
/// comparison there is what proves the pair end to end.
/// </para>
/// </remarks>
internal sealed class JpxMqDecoder
{
    /// <summary>The number of contexts a tier-1 code-block uses.</summary>
    public const int ContextCount = 19;

    private static readonly ushort[] Qe = JpxMqTables.Qe;
    private static readonly byte[] NextMps = JpxMqTables.NextMps;
    private static readonly byte[] NextLps = JpxMqTables.NextLps;
    private static readonly bool[] SwitchMps = JpxMqTables.SwitchMps;

    private readonly byte[] data;
    private readonly byte[] state = new byte[ContextCount];
    private readonly bool[] mps = new bool[ContextCount];
    private int bp;
    private uint c;
    private uint a;
    private int ct;

    /// <summary>Initializes the decoder over one code-block's bytes.</summary>
    /// <param name="codeBlock">The code-block data, without any packet header.</param>
    public JpxMqDecoder(ReadOnlySpan<byte> codeBlock)
    {
        data = codeBlock.ToArray();
        a = 0x8000;
        ct = 0;
        bp = 0;
        c = data.Length == 0 ? 0xFFu << 16 : (uint)data[0] << 16;
        ByteIn();
        c <<= 7;
        ct -= 7;
        a = 0x8000;
    }

    /// <summary>Returns every context to the state a code-block starts in: state 0, most probable symbol 0.</summary>
    public void ResetStates()
    {
        Array.Clear(state);
        Array.Clear(mps);
    }

    /// <summary>Sets one context's initial state, which the standard does for three of the nineteen.</summary>
    /// <param name="context">The context, in <c>0..18</c>.</param>
    /// <param name="mostProbable">The most probable symbol the context starts with.</param>
    /// <param name="stateIndex">The state, in <c>0..46</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A context or state index outside the table.</exception>
    public void SetState(int context, bool mostProbable, int stateIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(context);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(context, ContextCount);
        ArgumentOutOfRangeException.ThrowIfNegative(stateIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(stateIndex, JpxMqTables.StateCount);

        state[context] = (byte)stateIndex;
        mps[context] = mostProbable;
    }

    /// <summary>Decodes one binary decision for a context.</summary>
    /// <param name="context">The context, in <c>0..18</c>.</param>
    /// <returns>The decoded symbol, 0 or 1.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="context"/> is outside the nineteen.</exception>
    public int Decode(int context)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(context);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(context, ContextCount);

        var index = state[context];
        var qe = Qe[index];
        a -= qe;

        if ((c >> 16) < qe)
        {
            return DecodeLps(context, index, qe);
        }

        c -= (uint)qe << 16;

        if ((a & 0x8000) == 0)
        {
            return DecodeMps(context, index, qe);
        }

        return mps[context] ? 1 : 0;
    }

    /// <summary>The least-probable-symbol exchange, taken when the code lies below the estimate.</summary>
    /// <param name="context">The context being decoded.</param>
    /// <param name="index">The context's current state.</param>
    /// <param name="qe">The current probability estimate.</param>
    /// <returns>The decoded symbol.</returns>
    private int DecodeLps(int context, int index, ushort qe)
    {
        int symbol;

        if (a < qe)
        {
            a = qe;
            symbol = mps[context] ? 1 : 0;
            index = NextMps[index];
        }
        else
        {
            a = qe;
            symbol = mps[context] ? 0 : 1;

            if (SwitchMps[index])
            {
                mps[context] = !mps[context];
            }

            index = NextLps[index];
        }

        state[context] = (byte)index;
        Renorm();
        return symbol;
    }

    /// <summary>The most-probable-symbol exchange, taken when the code lies above the estimate.</summary>
    /// <param name="context">The context being decoded.</param>
    /// <param name="index">The context's current state.</param>
    /// <param name="qe">The current probability estimate.</param>
    /// <returns>The decoded symbol.</returns>
    private int DecodeMps(int context, int index, ushort qe)
    {
        int symbol;

        if (a < qe)
        {
            symbol = mps[context] ? 0 : 1;

            if (SwitchMps[index])
            {
                mps[context] = !mps[context];
            }

            index = NextLps[index];
        }
        else
        {
            symbol = mps[context] ? 1 : 0;
            index = NextMps[index];
        }

        state[context] = (byte)index;
        Renorm();
        return symbol;
    }

    /// <summary>Renormalises the interval, taking input bytes as the counter runs out.</summary>
    private void Renorm()
    {
        do
        {
            if (ct == 0)
            {
                ByteIn();
            }

            a <<= 1;
            c <<= 1;
            ct--;
        }
        while ((a & 0x8000) == 0);
    }

    /// <summary>Reads the next byte, treating a marker and the end of the buffer as the standard prescribes.</summary>
    private void ByteIn()
    {
        var current = ByteAt(bp);

        if (current == 0xFF)
        {
            if (ByteAt(bp + 1) > 0x8F)
            {
                c += 0xFF00;
                ct = 8;
            }
            else
            {
                bp++;
                c += (uint)(ByteAt(bp) << 9);
                ct = 7;
            }
        }
        else
        {
            bp++;
            c += (uint)(ByteAt(bp) << 8);
            ct = 8;
        }
    }

    /// <summary>Reads a byte, returning the artificial terminator beyond the code-block's end.</summary>
    /// <param name="index">The byte index.</param>
    /// <returns>The byte at that index, or <c>0xFF</c> past the end.</returns>
    private byte ByteAt(int index) => index >= 0 && index < data.Length ? data[index] : (byte)0xFF;
}
