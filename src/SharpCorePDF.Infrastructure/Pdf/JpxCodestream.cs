using System.Buffers.Binary;

namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>
/// The framing a JPEG 2000 payload states about its image, before any sample is decoded.
/// </summary>
/// <param name="Width">The image width in samples, from <c>SIZ</c> (<c>Xsiz − XOsiz</c>).</param>
/// <param name="Height">The image height in samples, from <c>SIZ</c> (<c>Ysiz − YOsiz</c>).</param>
/// <param name="Components">The number of components <c>Csiz</c> states.</param>
/// <param name="BitsPerComponent">The precision of the first component, from its <c>Ssiz</c>.</param>
/// <param name="HasUniformPrecision">Whether every component states that same precision.</param>
/// <param name="DecompositionLevels">The wavelet decomposition levels <c>COD</c> states.</param>
/// <param name="UsesReversibleWavelet">Whether <c>COD</c> selects the 5/3 reversible transform.</param>
/// <param name="UsesComponentTransform">Whether <c>COD</c> states a multiple-component transform (RCT/ICT).</param>
/// <param name="IsJp2Container">Whether the payload is a JP2 file rather than a raw codestream.</param>
internal readonly record struct JpxImageInfo(
    int Width,
    int Height,
    int Components,
    int BitsPerComponent,
    bool HasUniformPrecision,
    int DecompositionLevels,
    bool UsesReversibleWavelet,
    bool UsesComponentTransform,
    bool IsJp2Container)
{
    /// <inheritdoc />
    public override string ToString() =>
        $"{Width}x{Height}, {Components} component(s), {BitsPerComponent}-bit, " +
        $"{(IsJp2Container ? "JP2" : "J2K")}, {(UsesReversibleWavelet ? "5/3" : "9/7")}";
}

/// <summary>
/// Reads the framing of a JPEG 2000 payload — the JP2 container or the raw codestream — far enough to know
/// the image's geometry, components and coding style without decoding a single sample.
/// </summary>
/// <remarks>
/// <para>
/// A <c>JPXDecode</c> payload in PDF is either a JP2 file or a bare J2K codestream. The main header of that
/// codestream states everything this type answers: <c>SIZ</c> carries the geometry, tile size and
/// per-component precision, and <c>COD</c> carries the wavelet (5/3 reversible or 9/7 irreversible) and
/// whether a multiple-component transform applies. Decoding the samples — tier-1, tier-2 and the wavelet — is
/// a separate step this type deliberately does not take.
/// </para>
/// <para>
/// Every read is a bounds-checked slice and every failure is a <see langword="false"/>; a truncated, lying or
/// absent marker never throws. That is what lets the reader call this on any payload before deciding whether
/// it is damaged or merely undecoded.
/// </para>
/// </remarks>
internal static class JpxCodestream
{
    private const ushort SocMarker = 0xFF4F;
    private const byte SizMarker = 0x51;
    private const byte CodMarker = 0x52;
    private const byte SotMarker = 0x90;
    private const byte SodMarker = 0x93;
    private const byte EocMarker = 0xD9;
    private const byte TemMarker = 0x01;
    private const byte FillMarker = 0xFF;
    private const byte ReservedMarker = 0x00;

    /// <summary>Reads the framing of a JPEG 2000 payload.</summary>
    /// <param name="data">The payload: a JP2 file or a raw codestream.</param>
    /// <param name="info">The framing, when one could be read.</param>
    /// <returns><see langword="true"/> when the payload is a well-formed codestream or JP2 file.</returns>
    public static bool TryRead(ReadOnlySpan<byte> data, out JpxImageInfo info)
    {
        info = default;

        if (data.Length < 2)
        {
            return false;
        }

        return BinaryPrimitives.ReadUInt16BigEndian(data) == SocMarker
            ? TryReadCodestream(data, isJp2: false, out info)
            : TryReadJp2(data, out info);
    }

    /// <summary>
    /// Determines whether a payload positively identifies itself as JPEG 2000 — a raw codestream's
    /// <c>SOC</c> or a complete JP2 signature box — so a failure to read the rest can be called damage.
    /// </summary>
    /// <param name="data">The payload to inspect.</param>
    /// <returns><see langword="true"/> when the first bytes are a JPEG 2000 signature this library knows.</returns>
    /// <remarks>
    /// A payload that merely has a <c>JPXDecode</c> name but no recognisable signature is left as an
    /// unsupported filter, exactly as an invented filter name is: a reader that cannot even identify the
    /// framing has no evidence the document is damaged, only that it is newer than the reader.
    /// </remarks>
    public static bool LooksLikeJpx(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(data) == SocMarker)
        {
            return true;
        }

        // The JP2 signature box is the first box and is exactly twelve bytes: a length, 'jP  ' and a magic.
        return data.Length >= 12
            && BinaryPrimitives.ReadUInt32BigEndian(data) == 12
            && IsBox(data.Slice(4, 4), "jP  ")
            && BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4)) == 0x0D0A870A;
    }

    /// <summary>Walks a JP2 file's boxes and reads the codestream the <c>jp2c</c> box carries.</summary>
    /// <param name="data">The JP2 payload.</param>
    /// <param name="info">The framing of the codestream, when one was found and read.</param>
    /// <returns><see langword="true"/> when a signature box and a readable codestream are both present.</returns>
    private static bool TryReadJp2(ReadOnlySpan<byte> data, out JpxImageInfo info)
    {
        info = default;
        var position = 0;
        var sawSignature = false;
        var sawCodestream = false;

        while (position + 8 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(position, 4));
            var type = data.Slice(position + 4, 4);
            long boxLength;
            var headerLength = 8;

            if (length == 1)
            {
                if (position + 16 > data.Length)
                {
                    return false;
                }

                var extended = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(position + 8, 8));

                if (extended < 16 || extended > (ulong)(data.Length - position))
                {
                    return false;
                }

                boxLength = (long)extended;
                headerLength = 16;
            }
            else if (length == 0)
            {
                boxLength = data.Length - position;
            }
            else
            {
                boxLength = length;
            }

            if (boxLength < headerLength || boxLength > data.Length - position)
            {
                return false;
            }

            var payload = data.Slice(position + headerLength, (int)boxLength - headerLength);

            if (IsBox(type, "jP  "))
            {
                if (payload.Length != 4 || BinaryPrimitives.ReadUInt32BigEndian(payload) != 0x0D0A870A)
                {
                    return false;
                }

                sawSignature = true;
            }
            else if (IsBox(type, "jp2c"))
            {
                if (!TryReadCodestream(payload, isJp2: true, out info))
                {
                    return false;
                }

                sawCodestream = true;
            }

            position += (int)boxLength;

            if (sawCodestream)
            {
                break;
            }
        }

        return sawSignature && sawCodestream;
    }

    /// <summary>Walks a codestream's main header until <c>SOT</c>, reading <c>SIZ</c> and <c>COD</c>.</summary>
    /// <param name="data">The codestream.</param>
    /// <param name="isJp2">Whether the codestream came from a JP2 <c>jp2c</c> box.</param>
    /// <param name="info">The framing, when both markers were read.</param>
    /// <returns><see langword="true"/> when <c>SIZ</c> and <c>COD</c> were both read before the tile data.</returns>
    private static bool TryReadCodestream(ReadOnlySpan<byte> data, bool isJp2, out JpxImageInfo info)
    {
        info = default;

        if (data.Length < 4 || BinaryPrimitives.ReadUInt16BigEndian(data) != SocMarker)
        {
            return false;
        }

        SizFields siz = default;
        CodFields cod = default;
        var sawSiz = false;
        var sawCod = false;
        var position = 2;

        while (position + 2 <= data.Length)
        {
            if (data[position] != FillMarker)
            {
                return false;
            }

            var marker = data[position + 1];

            switch (marker)
            {
                case FillMarker:
                    position++;
                    continue;
                case ReservedMarker:
                    return false;
                case SotMarker:
                case SodMarker:
                case EocMarker:
                    return sawSiz && sawCod && Build(siz, cod, isJp2, out info);
                case TemMarker:
                case >= 0xD0 and <= 0xD7:
                    position += 2;
                    continue;
            }

            if (position + 4 > data.Length)
            {
                return false;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(position + 2, 2));

            if (segmentLength < 2 || position + 2 + segmentLength > data.Length)
            {
                return false;
            }

            var segment = data.Slice(position + 4, segmentLength - 2);

            if (marker == SizMarker)
            {
                if (!TryReadSiz(segment, out siz))
                {
                    return false;
                }

                sawSiz = true;
            }
            else if (marker == CodMarker)
            {
                if (!TryReadCod(segment, out cod))
                {
                    return false;
                }

                sawCod = true;
            }

            position += 2 + segmentLength;

            if (sawSiz && sawCod)
            {
                return Build(siz, cod, isJp2, out info);
            }
        }

        return false;
    }

    /// <summary>Combines the two marker's fields into the framing this type answers.</summary>
    /// <param name="siz">The geometry <c>SIZ</c> stated.</param>
    /// <param name="cod">The coding style <c>COD</c> stated.</param>
    /// <param name="isJp2">Whether the codestream came from a JP2 container.</param>
    /// <param name="info">The framing.</param>
    /// <returns><see langword="true"/>, because both markers were already validated.</returns>
    private static bool Build(in SizFields siz, in CodFields cod, bool isJp2, out JpxImageInfo info)
    {
        info = new JpxImageInfo(
            siz.Width,
            siz.Height,
            siz.Components,
            siz.Precision,
            siz.UniformPrecision,
            cod.DecompositionLevels,
            cod.Reversible,
            cod.ComponentTransform,
            isJp2);

        return true;
    }

    /// <summary>Reads the geometry, tile size and per-component precision a <c>SIZ</c> segment states.</summary>
    /// <param name="segment">The segment's payload, after its length field.</param>
    /// <param name="siz">The geometry, when the segment is well formed.</param>
    /// <returns><see langword="true"/> when the segment states a positive image and at least one component.</returns>
    private static bool TryReadSiz(ReadOnlySpan<byte> segment, out SizFields siz)
    {
        siz = default;

        // The segment lists its fields in a fixed order: the register set, the image and offset extents,
        // the tile extents and the component count, followed by one precision triple per component.
        if (segment.Length < 36)
        {
            return false;
        }

        var components = BinaryPrimitives.ReadUInt16BigEndian(segment.Slice(34, 2));

        if (components == 0 || segment.Length < 36 + (3 * components))
        {
            return false;
        }

        var width = (long)BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(2, 4))
            - BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(10, 4));
        var height = (long)BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(6, 4))
            - BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(14, 4));

        if (width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(18, 4)) == 0
            || BinaryPrimitives.ReadUInt32BigEndian(segment.Slice(22, 4)) == 0)
        {
            return false;
        }

        var precision = (segment[36] & 0x7F) + 1;
        var uniform = true;

        for (var index = 1; index < components; index++)
        {
            if (((segment[36 + (3 * index)] & 0x7F) + 1) != precision)
            {
                uniform = false;
                break;
            }
        }

        siz = new SizFields((int)width, (int)height, components, precision, uniform);
        return true;
    }

    /// <summary>Reads the wavelet, component transform and decomposition levels a <c>COD</c> segment states.</summary>
    /// <param name="segment">The segment's payload, after its length field.</param>
    /// <param name="cod">The coding style, when the segment is well formed.</param>
    /// <returns><see langword="true"/> when the segment states a defined transform and component transform.</returns>
    private static bool TryReadCod(ReadOnlySpan<byte> segment, out CodFields cod)
    {
        cod = default;

        // The segment lists its fields in a fixed order: the coding-style flags, the progression order,
        // the layer count, the component transform, the decomposition levels, the block exponents, the
        // code-block style and the wavelet transform.
        if (segment.Length < 10)
        {
            return false;
        }

        var componentTransform = segment[4];
        var transform = segment[9];

        if (componentTransform > 1 || transform > 1)
        {
            return false;
        }

        cod = new CodFields(segment[5], transform == 1, componentTransform == 1);
        return true;
    }

    /// <summary>Compares a four-byte box type against its ASCII spelling.</summary>
    /// <param name="type">The four bytes the box states.</param>
    /// <param name="name">The four characters to compare against.</param>
    /// <returns><see langword="true"/> when the two are the same four ASCII bytes.</returns>
    private static bool IsBox(ReadOnlySpan<byte> type, ReadOnlySpan<char> name)
    {
        if (type.Length != 4 || name.Length != 4)
        {
            return false;
        }

        for (var index = 0; index < 4; index++)
        {
            if (type[index] != (byte)name[index])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The fields a <c>SIZ</c> segment carries that this type answers with.</summary>
    /// <param name="Width">The image width in samples.</param>
    /// <param name="Height">The image height in samples.</param>
    /// <param name="Components">The number of components.</param>
    /// <param name="Precision">The first component's precision in bits.</param>
    /// <param name="UniformPrecision">Whether every component states that precision.</param>
    private readonly record struct SizFields(int Width, int Height, int Components, int Precision, bool UniformPrecision);

    /// <summary>The fields a <c>COD</c> segment carries that this type answers with.</summary>
    /// <param name="DecompositionLevels">The wavelet decomposition levels.</param>
    /// <param name="Reversible">Whether the 5/3 reversible wavelet is selected.</param>
    /// <param name="ComponentTransform">Whether a multiple-component transform is stated.</param>
    private readonly record struct CodFields(int DecompositionLevels, bool Reversible, bool ComponentTransform);
}
