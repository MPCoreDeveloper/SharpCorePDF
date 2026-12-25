using System.Buffers.Binary;
using System.Text;

namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The header boxes a JPEG 2000 file states: how many channels it has, how deep they are, and which colour
/// space specifications it carries.
/// </summary>
/// <remarks>
/// ISO 19005-2 6.2.8.3 judges a JPEG 2000 image by what its <c>ihdr</c> and <c>colr</c> boxes state rather
/// than by what its codestream decodes to: the channel count, the bit depth, the method of each colour space
/// specification, how many of them claim the best approximation, and whether the enumerated space is the one
/// the clause forbids. A stream that states no JP2 signature states none of these boxes, and nothing is read.
/// </remarks>
internal sealed class Jp2Header
{
    private Jp2Header()
    {
    }

    /// <summary>Gets the number of colour channels the <c>ihdr</c> box states.</summary>
    public int Channels { get; private set; }

    /// <summary>Gets the bit depth the header states.</summary>
    public int BitsPerComponent { get; private set; }

    /// <summary>Gets a value stating whether a <c>bpcc</c> box states a different depth for some channel.</summary>
    public bool DepthsDiffer { get; private set; }

    /// <summary>Gets the colour space specifications the <c>colr</c> boxes state.</summary>
    public List<Jp2ColourSpecification> Colours { get; } = [];

    /// <summary>Reads the header boxes of a JPEG 2000 file.</summary>
    /// <param name="data">The bytes of the image stream.</param>
    /// <returns>The header, or <see langword="null"/> when the bytes are not a JP2 file this library reads.</returns>
    public static Jp2Header? Read(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (data.Length < 12 || !IsBox(data, 4, "jP  "))
        {
            return null;
        }

        var header = new Jp2Header();
        var position = 0;

        foreach (var box in Boxes(data, ref position, data.Length))
        {
            if (box.Type == "jp2h")
            {
                header.ReadHeaderBoxes(data, box);
            }
        }

        return header.Channels > 0 ? header : null;
    }

    /// <summary>Reads the boxes of the <c>jp2h</c> super box.</summary>
    /// <param name="data">The bytes of the file.</param>
    /// <param name="super">The super box.</param>
    private void ReadHeaderBoxes(byte[] data, Jp2Box super)
    {
        var position = super.Payload;
        var end = Math.Min(super.Payload + super.Length, data.Length);

        foreach (var box in Boxes(data, ref position, end))
        {
            if (box.Type == "ihdr" && box.Length >= 14)
            {
                Channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(box.Payload + 8));
                BitsPerComponent = data[box.Payload + 10] == 0xFF ? 0 : data[box.Payload + 10] + 1;
            }
            else if (box.Type == "bpcc" && box.Length > 0)
            {
                ReadDepths(data, box);
            }
            else if (box.Type == "colr" && box.Length >= 3)
            {
                var method = data[box.Payload];
                var approximation = data[box.Payload + 1];
                var enumeration = method == 1 && box.Length >= 7
                    ? (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(box.Payload + 3))
                    : 0;

                Colours.Add(new Jp2ColourSpecification(method, approximation, enumeration));
            }
        }
    }

    /// <summary>Reads the per-channel depths a <c>bpcc</c> box states.</summary>
    /// <param name="data">The bytes of the file.</param>
    /// <param name="box">The box.</param>
    private void ReadDepths(byte[] data, Jp2Box box)
    {
        BitsPerComponent = data[box.Payload] + 1;

        for (var index = 1; index < box.Length; index++)
        {
            if (data[box.Payload + index] + 1 != BitsPerComponent)
            {
                DepthsDiffer = true;
            }
        }
    }

    /// <summary>Enumerates the boxes of one range of a JP2 file.</summary>
    /// <param name="data">The bytes of the file.</param>
    /// <param name="position">Where the range starts, which moves to its end.</param>
    /// <param name="end">Where the range ends.</param>
    /// <returns>The boxes, in the order the file states them.</returns>
    private static List<Jp2Box> Boxes(byte[] data, ref int position, int end)
    {
        var boxes = new List<Jp2Box>();

        while (position + 8 <= end)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            var header = 8;

            if (length == 1 && position + 16 <= end)
            {
                var extended = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(position + 8));
                length = extended > int.MaxValue ? 0 : (int)extended;
                header = 16;
            }
            else if (length == 0)
            {
                length = end - position;
            }

            if (length < header || position + length > end)
            {
                break;
            }

            boxes.Add(new Jp2Box(Encoding.ASCII.GetString(data, position + 4, 4), position + header, length - header));
            position += length;
        }

        return boxes;
    }

    /// <summary>Determines whether the bytes at one offset are a box of the name a test names.</summary>
    /// <param name="data">The bytes of the file.</param>
    /// <param name="offset">Where the box type starts.</param>
    /// <param name="name">The four-character name.</param>
    /// <returns><see langword="true"/> when the box states that name.</returns>
    private static bool IsBox(byte[] data, int offset, string name) =>
        string.Equals(Encoding.ASCII.GetString(data, offset, 4), name, StringComparison.Ordinal);
}

/// <summary>One box of a JP2 file: its four-character name and where its payload sits.</summary>
/// <param name="Type">The four-character name.</param>
/// <param name="Payload">Where the payload starts.</param>
/// <param name="Length">How long the payload is.</param>
internal readonly record struct Jp2Box(string Type, int Payload, int Length);

/// <summary>One colour space specification a JP2 file states.</summary>
/// <param name="Method">The <c>METH</c> field: 1 enumerated, 2 restricted ICC, 3 any ICC.</param>
/// <param name="Approximation">The <c>APPROX</c> field, which one states the colour the file was made for.</param>
/// <param name="EnumColourSpace">The enumerated colour space, whose value 19 is CIEJab.</param>
internal readonly record struct Jp2ColourSpecification(int Method, int Approximation, int EnumColourSpace);
