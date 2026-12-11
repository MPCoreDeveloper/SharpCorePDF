namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The bit reader of ISO/IEC 15444-1 Annex B.10.2, which reads a packet header one bit at a time and skips the
/// bit a <c>0xFF</c> byte inserts below itself so that a length field can never spell a marker.
/// </summary>
/// <remarks>
/// <para>
/// A packet header is read from the packet it introduces, so the reader is a <see langword="ref struct"/> over
/// the codestream slice: it carries no allocation and cannot outlive the span it was given. Bytes are pulled in
/// as the bit counter runs out, and a byte that follows a <c>0xFF</c> contributes seven usable bits instead of
/// eight.
/// </para>
/// <para>
/// A header that runs past the data is reported rather than read from nothing: <see cref="EndOfData"/> is set
/// when a byte input was asked for and the slice had no byte left, and the caller refuses the packet. Reads past
/// that point return zero bits, so a truncated header terminates instead of looping.
/// </para>
/// </remarks>
internal ref struct JpxBitReader
{
    private readonly ReadOnlySpan<byte> data;

    private int position;

    private int buffer;

    private int count;

    /// <summary>Initializes a reader over one packet's bytes.</summary>
    /// <param name="data">The bytes the packet occupies.</param>
    public JpxBitReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
        position = 0;
        buffer = 0;
        count = 0;
        EndOfData = false;
    }

    /// <summary>How many bytes the reads so far have consumed.</summary>
    public readonly int BytesConsumed => position;

    /// <summary>Whether a byte input was asked for and the slice had none left.</summary>
    public bool EndOfData { get; private set; }

    /// <summary>Reads one bit.</summary>
    /// <returns>The bit, 0 or 1.</returns>
    public int ReadBit()
    {
        if (count == 0)
        {
            ByteIn();
        }

        count--;
        return (buffer >> count) & 1;
    }

    /// <summary>Reads a run of bits, most significant first.</summary>
    /// <param name="bits">How many bits to read, in <c>0..32</c>.</param>
    /// <returns>The value those bits state.</returns>
    public int Read(int bits)
    {
        var value = 0;

        for (var index = bits - 1; index >= 0; index--)
        {
            value |= ReadBit() << index;
        }

        return value;
    }

    /// <summary>Aligns the reader on the byte after the bits it has consumed, as a packet header's end does.</summary>
    /// <returns>The number of bytes the header occupied.</returns>
    public int Align()
    {
        if ((buffer & 0xFF) == 0xFF)
        {
            ByteIn();
        }

        count = 0;
        return position;
    }

    /// <summary>Pulls in the next byte, keeping the seven-bit rule a <c>0xFF</c> imposes on its follower.</summary>
    private void ByteIn()
    {
        buffer = (buffer << 8) & 0xFFFF;
        count = buffer == 0xFF00 ? 7 : 8;

        if (position < data.Length)
        {
            buffer |= data[position];
            position++;
            return;
        }

        buffer = 0;
        EndOfData = true;
    }
}
