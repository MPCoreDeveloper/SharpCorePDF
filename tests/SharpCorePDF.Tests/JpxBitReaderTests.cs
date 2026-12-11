namespace SharpCorePDF.Tests;

using SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// Tests of the packet header's bit reader (ISO/IEC 15444-1 Annex B.10.2): the seven bits a <c>0xFF</c> byte
/// leaves its follower, the byte alignment a header's end performs, and the refusal to read past the data.
/// </summary>
public sealed class JpxBitReaderTests
{
    /// <summary>A byte that follows <c>0xFF</c> contributes seven bits, the highest of them being stuffing.</summary>
    [Fact]
    public void Skips_the_bit_a_ff_byte_inserts_below_itself()
    {
        var reader = new JpxBitReader([0xFF, 0x7F]);

        for (var index = 0; index < 8; index++)
        {
            Assert.Equal(1, reader.ReadBit());
        }

        for (var index = 0; index < 7; index++)
        {
            Assert.Equal(1, reader.ReadBit());
        }
    }

    /// <summary>Reading past the data reports it and yields zero bits rather than walking off the slice.</summary>
    [Fact]
    public void Reports_the_end_of_the_data_rather_than_reading_past_it()
    {
        var reader = new JpxBitReader([0xF0]);

        Assert.Equal(1, reader.ReadBit());
        Assert.False(reader.EndOfData);

        for (var index = 0; index < 8; index++)
        {
            reader.ReadBit();
        }

        Assert.True(reader.EndOfData);
        Assert.Equal(0, reader.ReadBit());
    }

    /// <summary>A run of bits is read most significant first.</summary>
    [Fact]
    public void Reads_a_run_of_bits_most_significant_first()
    {
        var reader = new JpxBitReader([0b1011_0000]);

        Assert.Equal(0b1011, reader.Read(4));
        Assert.Equal(0b0000, reader.Read(4));
    }

    /// <summary>Aligning consumes the byte the header ended in, and one more when that byte was <c>0xFF</c>.</summary>
    [Fact]
    public void Aligns_on_the_byte_after_the_bits_it_consumed()
    {
        var three = new JpxBitReader([0x37, 0x65, 0xD9, 0x39]);

        three.ReadBit();
        Assert.Equal(1, three.Align());

        var stuffed = new JpxBitReader([0xFF, 0x00, 0x65]);

        stuffed.ReadBit();
        Assert.Equal(2, stuffed.Align());
    }
}
