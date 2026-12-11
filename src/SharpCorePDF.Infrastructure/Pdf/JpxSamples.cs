using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace SharpCorePDF.Infrastructure.Pdf;

/// <summary>One component's decoded samples, with the size that component occupies in the image.</summary>
/// <param name="Width">The component's width in samples.</param>
/// <param name="Height">The component's height in samples.</param>
/// <param name="Samples">The samples, row-major, level-shifted and clamped to the component's precision.</param>
internal sealed record JpxPlane(int Width, int Height, int[] Samples);

/// <summary>The samples a JPEG 2000 payload decodes to, one plane per component.</summary>
/// <param name="Width">The image width in samples.</param>
/// <param name="Height">The image height in samples.</param>
/// <param name="Precision">The precision of the first component.</param>
/// <param name="Planes">The decoded planes, in the order <c>SIZ</c> states.</param>
internal sealed record JpxSampleImage(int Width, int Height, int Precision, JpxPlane[] Planes);

/// <summary>What a JPEG 2000 payload became of the decoder, which is what a caller reports on.</summary>
internal enum JpxSampleOutcome
{
    /// <summary>Every sample the image states was reconstructed.</summary>
    Decoded,

    /// <summary>
    /// The payload is JPEG 2000 and this library has the decoder for it, but the image needs more samples
    /// than the caller's budget allows. Nothing was held, and the payload is not damaged.
    /// </summary>
    TooLarge,

    /// <summary>
    /// The payload is JPEG 2000, and its codestream states a form this build does not reconstruct: a wavelet
    /// decomposition, precinct subdivision, a progression order other than LRCP, a code-block style beyond
    /// the default, a component transform, subsampled components, a second tile-part for one tile, or a
    /// component count other than one, three or four. It is not damaged; it is outside the ported subset.
    /// </summary>
    Variant,

    /// <summary>
    /// The payload identifies itself as JPEG 2000 and cannot be read as one: the data is damage.
    /// </summary>
    Damaged,
}

/// <summary>
/// Reconstructs the samples of a JPEG 2000 payload: the tile-parts, the packets and the code-blocks below them,
/// decoded by <see cref="JpxTier1"/> and level-shifted into each component's sample range.
/// </summary>
/// <remarks>
/// <para>
/// This is the slice <see cref="JpxCodestream"/> leaves for later, and it states its own boundary rather than
/// guessing outside it. What it reads is a codestream with a single resolution (so no wavelet), the default
/// code-block style, the reversible transform, no precinct subdivision, one tile-part per tile, the LRCP
/// progression order and no multiple-component transform. Anything else — including a lossy codestream, where
/// inverse quantization and the 9/7 wavelet are still missing — is refused with <see langword="false"/>, so the
/// caller keeps reporting the filter as undecoded rather than as pixels.
/// </para>
/// <para>
/// The tier-1 values arrive in the doubled domain the coder reconstructs in, and are halved as they are copied
/// into the component, which is what the reference decoder does for the reversible transform. The level shift
/// follows that copy, and clamps to the range the component's precision and sign allow.
/// </para>
/// </remarks>
internal static class JpxSamples
{
    /// <summary>The largest number of samples this decoder allocates for one image, so a lying header cannot.</summary>
    private const long MaximumSamples = 1L << 26;

    /// <summary>The number of coding passes a segment of the default code-block style holds.</summary>
    private const int PassesPerSegment = 109;

    /// <summary>Decodes a JPEG 2000 payload to the samples of its components.</summary>
    /// <param name="payload">The payload: a JP2 file or a raw codestream.</param>
    /// <param name="sampleBudget">
    /// The largest number of samples the caller will hold. An image that needs more is refused rather than
    /// allocated, so a header that lies about its geometry cannot size an allocation; zero holds nothing.
    /// </param>
    /// <param name="image">The decoded image, when the payload is within the boundary this type states.</param>
    /// <param name="outcome">What became of the payload: decoded, refused for its size, outside the subset, or damaged.</param>
    /// <returns><see langword="true"/> when every sample the image states was reconstructed.</returns>
    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        int sampleBudget,
        [NotNullWhen(true)] out JpxSampleImage? image,
        out JpxSampleOutcome outcome)
    {
        image = null;
        outcome = JpxSampleOutcome.Damaged;

        if (!JpxCodestream.TryReadLayout(payload, out var layout))
        {
            return false;
        }

        if (!Supports(layout))
        {
            outcome = JpxSampleOutcome.Variant;
            return false;
        }

        var samples = (long)layout.Width * layout.Height * layout.Components.Length;

        if (sampleBudget <= 0 || samples > sampleBudget || samples > MaximumSamples)
        {
            outcome = JpxSampleOutcome.TooLarge;
            return false;
        }

        outcome = TryDecodeTiles(payload.Slice(layout.CodestreamOffset, layout.CodestreamLength), layout, out image);
        return outcome == JpxSampleOutcome.Decoded;
    }

    /// <summary>Interleaves a decoded image's planes into the one-byte-per-channel form a caller reads.</summary>
    /// <param name="image">An image <see cref="TryDecode"/> returned as <see cref="JpxSampleOutcome.Decoded"/>.</param>
    /// <returns>
    /// <c>Gray8</c>, <c>Rgb24</c> or <c>Cmyk32</c> and the samples interleaved per pixel, top row first.
    /// </returns>
    /// <remarks>
    /// The component count and the plane geometry are already settled by <see cref="TryDecode"/>, so this is
    /// a copy and not a decision: one plane is grey, three are RGB and four are the device samples of a
    /// CMYK image, which this library states rather than converts.
    /// </remarks>
    public static (string Format, ReadOnlyMemory<byte> Pixels) Interleave(JpxSampleImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var planes = image.Planes;
        var channels = planes.Length;
        var format = channels switch
        {
            1 => ImagePixels.Gray8,
            3 => ImagePixels.Rgb24,
            _ => ImagePixels.Cmyk32,
        };

        var pixels = new byte[(long)image.Width * image.Height * channels];
        var target = 0;

        for (var row = 0; row < image.Height; row++)
        {
            for (var column = 0; column < image.Width; column++)
            {
                var index = (row * image.Width) + column;

                for (var component = 0; component < channels; component++)
                {
                    pixels[target++] = (byte)planes[component].Samples[index];
                }
            }
        }

        return (format, pixels);
    }

    /// <summary>Whether a layout is inside the subset this decoder states, as opposed to a variant of it.</summary>
    /// <param name="layout">The main header's layout.</param>
    /// <returns><see langword="true"/> when every part of the codestream is one this build reconstructs.</returns>
    private static bool Supports(JpxLayout layout)
    {
        if (!layout.Reversible
            || layout.DecompositionLevels != 0
            || layout.CodingStyle != 0
            || layout.ProgressionOrder != 0
            || layout.CodeBlockStyle != 0
            || layout.QuantizationStyle != 0
            || layout.ComponentTransform
            || layout.Layers < 1
            || layout.TilePartOffset < 0
            || layout.Exponent < 1
            || layout.CodeBlockWidthExponent is < 0 or > 8
            || layout.CodeBlockHeightExponent is < 0 or > 8
            || layout.Components.Length is not (1 or 3 or 4))
        {
            return false;
        }

        // One sample per pixel per component is what the read model can interleave; a subsampled component
        // would need an upsampling rule this library does not state.
        foreach (var component in layout.Components)
        {
            if (component.HorizontalSubsampling != 1 || component.VerticalSubsampling != 1)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The <c>EOC</c> marker byte that ends the codestream.</summary>
    private const byte EndOfCodestreamMarker = 0xD9;

    /// <summary>The <c>SOT</c> marker byte that starts a tile-part.</summary>
    private const byte StartOfTilePartMarker = 0x90;

    /// <summary>The <c>SOD</c> marker byte that ends a tile-part's header.</summary>
    private const byte StartOfDataMarker = 0x93;

    /// <summary>Allocates each component's plane and walks the tile-parts into them.</summary>
    /// <param name="codestream">The codestream, already sliced out of the payload.</param>
    /// <param name="layout">The main header's layout.</param>
    /// <param name="image">The decoded image, when every tile and sample was read.</param>
    /// <returns>
    /// <see cref="JpxSampleOutcome.Decoded"/> when the tiles cover the image and every packet was consumed; a
    /// <c>SOT</c> that names a second tile-part for one tile is a variant this build does not join, and every
    /// other interruption is damage.
    /// </returns>
    private static JpxSampleOutcome TryDecodeTiles(
        ReadOnlySpan<byte> codestream,
        JpxLayout layout,
        out JpxSampleImage? image)
    {
        image = null;

        var components = layout.Components;
        var bounds = new PlaneBounds[components.Length];
        var planes = new JpxPlane[components.Length];
        long total = 0;

        for (var index = 0; index < components.Length; index++)
        {
            var component = components[index];
            var x0 = CeilDiv(layout.OriginX, component.HorizontalSubsampling);
            var x1 = CeilDiv(layout.OriginX + layout.Width, component.HorizontalSubsampling);
            var y0 = CeilDiv(layout.OriginY, component.VerticalSubsampling);
            var y1 = CeilDiv(layout.OriginY + layout.Height, component.VerticalSubsampling);

            var width = x1 - x0;
            var height = y1 - y0;

            if (width <= 0 || height <= 0)
            {
                return JpxSampleOutcome.Damaged;
            }

            total += (long)width * height;

            if (total > MaximumSamples)
            {
                return JpxSampleOutcome.Damaged;
            }

            bounds[index] = new PlaneBounds(x0, y0, width, height);
            planes[index] = new JpxPlane(width, height, new int[width * height]);
        }

        var tilesAcross = CeilDiv(layout.OriginX + layout.Width - layout.TileOriginX, layout.TileWidth);
        var tilesDown = CeilDiv(layout.OriginY + layout.Height - layout.TileOriginY, layout.TileHeight);

        if (tilesAcross <= 0 || tilesDown <= 0 || (long)tilesAcross * tilesDown > MaximumSamples)
        {
            return JpxSampleOutcome.Damaged;
        }

        var decoded = new bool[tilesAcross * tilesDown];
        var decodedCount = 0;
        var position = layout.TilePartOffset;
        var sawEnd = false;

        while (position + 2 <= codestream.Length)
        {
            if (codestream[position] != 0xFF)
            {
                return JpxSampleOutcome.Damaged;
            }

            var marker = codestream[position + 1];

            if (marker == EndOfCodestreamMarker)
            {
                sawEnd = true;
                break;
            }

            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker != StartOfTilePartMarker || position + 14 > codestream.Length)
            {
                return JpxSampleOutcome.Damaged;
            }

            if (BinaryPrimitives.ReadUInt16BigEndian(codestream.Slice(position + 2, 2)) != 10)
            {
                return JpxSampleOutcome.Damaged;
            }

            var tileIndex = BinaryPrimitives.ReadUInt16BigEndian(codestream.Slice(position + 4, 2));
            var tilePartBytes = BinaryPrimitives.ReadUInt32BigEndian(codestream.Slice(position + 6, 4));
            var tilePartIndex = codestream[position + 10];

            if (tileIndex >= decoded.Length)
            {
                return JpxSampleOutcome.Damaged;
            }

            // A second tile-part for a tile, or a tile-part numbered above zero, is a codestream split
            // across a progression this build does not join. It is a variant, not damage.
            if (tilePartIndex != 0 || decoded[tileIndex])
            {
                return JpxSampleOutcome.Variant;
            }

            if (codestream[position + 12] != 0xFF || codestream[position + 13] != StartOfDataMarker)
            {
                return JpxSampleOutcome.Damaged;
            }

            var end = tilePartBytes == 0 ? codestream.Length : position + (long)tilePartBytes;

            if (end > codestream.Length || end < position + 14)
            {
                return JpxSampleOutcome.Damaged;
            }

            var data = codestream.Slice(position + 14, (int)end - position - 14);

            if (!DecodeTilePart(data, layout, tileIndex, tilesAcross, bounds, planes))
            {
                return JpxSampleOutcome.Damaged;
            }

            decoded[tileIndex] = true;
            decodedCount++;
            position = (int)end;
        }

        if (!sawEnd || decodedCount != decoded.Length)
        {
            return JpxSampleOutcome.Damaged;
        }

        for (var index = 0; index < planes.Length; index++)
        {
            LevelShift(planes[index], components[index]);
        }

        image = new JpxSampleImage(layout.Width, layout.Height, components[0].Precision, planes);
        return JpxSampleOutcome.Decoded;
    }

    /// <summary>Reads one tile-part's packets and writes the decoded samples of every component.</summary>
    /// <param name="data">The tile-part's bytes, from after <c>SOD</c> to the end of the tile-part.</param>
    /// <param name="layout">The main header's layout.</param>
    /// <param name="tileIndex">The tile this tile-part belongs to.</param>
    /// <param name="tilesAcross">How many tiles the grid states across the image.</param>
    /// <param name="bounds">Each component's plane origin and size in the image.</param>
    /// <param name="planes">Each component's sample buffer.</param>
    /// <returns><see langword="true"/> when every packet was read and every code-block decoded.</returns>
    private static bool DecodeTilePart(
        ReadOnlySpan<byte> data,
        JpxLayout layout,
        int tileIndex,
        int tilesAcross,
        PlaneBounds[] bounds,
        JpxPlane[] planes)
    {
        var tileX = tileIndex % tilesAcross;
        var tileY = tileIndex / tilesAcross;

        var imageRight = layout.OriginX + (long)layout.Width;
        var imageBottom = layout.OriginY + (long)layout.Height;
        var tileLeft = Math.Max(layout.TileOriginX + ((long)tileX * layout.TileWidth), layout.OriginX);
        var tileRight = Math.Min(layout.TileOriginX + ((long)(tileX + 1) * layout.TileWidth), imageRight);
        var tileTop = Math.Max(layout.TileOriginY + ((long)tileY * layout.TileHeight), layout.OriginY);
        var tileBottom = Math.Min(layout.TileOriginY + ((long)(tileY + 1) * layout.TileHeight), imageBottom);

        var states = new BandState?[planes.Length];
        var blockWidth = 1 << (layout.CodeBlockWidthExponent + 2);
        var blockHeight = 1 << (layout.CodeBlockHeightExponent + 2);

        for (var index = 0; index < planes.Length; index++)
        {
            var component = layout.Components[index];
            var x0 = CeilDiv(tileLeft, component.HorizontalSubsampling);
            var x1 = CeilDiv(tileRight, component.HorizontalSubsampling);
            var y0 = CeilDiv(tileTop, component.VerticalSubsampling);
            var y1 = CeilDiv(tileBottom, component.VerticalSubsampling);
            var width = x1 - x0;
            var height = y1 - y0;

            if (width <= 0 || height <= 0)
            {
                continue;
            }

            var across = CeilDiv(width, blockWidth);
            var down = CeilDiv(height, blockHeight);

            states[index] = new BandState(x0, y0, width, height, blockWidth, blockHeight, across, down);
        }

        var bitPlanes = layout.Exponent + layout.GuardBits - 1;
        var position = 0;

        for (var layer = 0; layer < layout.Layers; layer++)
        {
            for (var index = 0; index < states.Length; index++)
            {
                if (states[index] is { } state && !ReadPacket(data, ref position, state, bitPlanes, layer))
                {
                    return false;
                }
            }
        }

        if (position != data.Length)
        {
            return false;
        }

        for (var index = 0; index < states.Length; index++)
        {
            if (states[index] is { } state && !WriteSamples(state, bounds[index], planes[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Reads one packet's header and the code-block data that follows it.</summary>
    /// <param name="data">The tile-part's bytes.</param>
    /// <param name="position">How far the previous packet reached; advanced over this one.</param>
    /// <param name="state">The band whose precinct the packet covers.</param>
    /// <param name="bitPlanes">The number of bit-planes the quantization states for the band.</param>
    /// <param name="layer">The quality layer being read.</param>
    /// <returns><see langword="true"/> when the packet was read and its data sits inside the tile-part.</returns>
    private static bool ReadPacket(
        ReadOnlySpan<byte> data,
        ref int position,
        BandState state,
        int bitPlanes,
        int layer)
    {
        var reader = new JpxBitReader(data.Slice(position));

        if (reader.ReadBit() == 0)
        {
            // An empty packet: the header is the single zero bit, aligned, and nothing follows it.
            position += reader.Align();
            return !reader.EndOfData;
        }

        var blocks = state.Blocks;
        var allocations = new PacketAllocation[blocks.Length];

        for (var leaf = 0; leaf < blocks.Length; leaf++)
        {
            var block = blocks[leaf];

            var included = block.Passes == 0
                ? state.Inclusion.Decode(ref reader, leaf, layer + 1)
                : reader.ReadBit() != 0;

            if (!included)
            {
                continue;
            }

            if (block.Passes == 0)
            {
                var missing = 0;

                while (!state.ZeroPlanes.Decode(ref reader, leaf, missing))
                {
                    missing++;

                    if (missing > bitPlanes)
                    {
                        return false;
                    }
                }

                block.BitPlanes = bitPlanes - missing + 1;
                block.LengthBits = 3;
            }

            var passes = ReadPassCount(ref reader);

            if (passes > PassesPerSegment - block.Passes)
            {
                return false;
            }

            block.LengthBits += ReadCommaCode(ref reader);

            if (block.LengthBits > 32)
            {
                return false;
            }

            allocations[leaf] = new PacketAllocation(passes, reader.Read(block.LengthBits + FloorLog2(passes)));
        }

        var body = position + reader.Align();

        if (reader.EndOfData)
        {
            return false;
        }

        for (var leaf = 0; leaf < blocks.Length; leaf++)
        {
            var allocation = allocations[leaf];

            if (allocation.Passes == 0)
            {
                continue;
            }

            if (body + allocation.Length > data.Length)
            {
                return false;
            }

            blocks[leaf].Append(data.Slice(body, allocation.Length));
            blocks[leaf].Passes += allocation.Passes;
            body += allocation.Length;
        }

        position = body;
        return true;
    }

    /// <summary>Decodes every code-block of one band and copies its samples into the component's plane.</summary>
    /// <param name="state">The band to decode.</param>
    /// <param name="bounds">The component's plane origin in the image.</param>
    /// <param name="plane">The component's sample buffer.</param>
    /// <returns><see langword="true"/> when every included code-block could be decoded.</returns>
    private static bool WriteSamples(BandState state, in PlaneBounds bounds, JpxPlane plane)
    {
        var across = state.BlocksAcross;
        var down = state.Blocks.Length / across;

        for (var row = 0; row < down; row++)
        {
            for (var column = 0; column < across; column++)
            {
                var block = state.Blocks[(row * across) + column];

                if (block.Passes == 0)
                {
                    continue;
                }

                var width = Math.Min(state.BlockWidth, state.Width - (column * state.BlockWidth));
                var height = Math.Min(state.BlockHeight, state.Height - (row * state.BlockHeight));

                if (!JpxTier1.TryDecode([.. block.Data], width, height, 0, block.BitPlanes, block.Passes, 0, out var coefficients))
                {
                    return false;
                }

                var left = state.X0 - bounds.X0 + (column * state.BlockWidth);
                var top = state.Y0 - bounds.Y0 + (row * state.BlockHeight);

                if (left < 0 || top < 0 || left + width > plane.Width || top + height > plane.Height)
                {
                    return false;
                }

                for (var y = 0; y < height; y++)
                {
                    var target = ((top + y) * plane.Width) + left;
                    var source = y * width;

                    for (var x = 0; x < width; x++)
                    {
                        // The tier-1 values are in the doubled domain; the reversible transform halves them.
                        plane.Samples[target + x] = coefficients[source + x] / 2;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>Adds the level shift a component's sign and precision state, and clamps to its range.</summary>
    /// <param name="plane">The component's plane, shifted in place.</param>
    /// <param name="component">The component the plane belongs to.</param>
    private static void LevelShift(JpxPlane plane, in JpxComponent component)
    {
        var shift = component.Signed ? 0 : 1 << (component.Precision - 1);
        var minimum = component.Signed ? -(1 << (component.Precision - 1)) : 0;
        var maximum = component.Signed ? (1 << (component.Precision - 1)) - 1 : (1 << component.Precision) - 1;

        for (var index = 0; index < plane.Samples.Length; index++)
        {
            plane.Samples[index] = Math.Clamp(plane.Samples[index] + shift, minimum, maximum);
        }
    }

    /// <summary>Reads the number of coding passes a code-block contributes to a packet.</summary>
    /// <param name="reader">The reader over the packet header.</param>
    /// <returns>The pass count the header's variable-length code states.</returns>
    private static int ReadPassCount(ref JpxBitReader reader)
    {
        if (reader.ReadBit() == 0)
        {
            return 1;
        }

        if (reader.ReadBit() == 0)
        {
            return 2;
        }

        var count = reader.Read(2);

        if (count != 3)
        {
            return 3 + count;
        }

        count = reader.Read(5);
        return count != 31 ? 6 + count : 37 + reader.Read(7);
    }

    /// <summary>Reads the comma-separated increment the length field's bit count grows by.</summary>
    /// <param name="reader">The reader over the packet header.</param>
    /// <returns>The number of one bits before the terminating zero, capped at 31.</returns>
    private static int ReadCommaCode(ref JpxBitReader reader)
    {
        var count = 0;

        while (reader.ReadBit() != 0)
        {
            count++;

            if (count > 31)
            {
                break;
            }
        }

        return count;
    }

    /// <summary>The floor of a value's base-two logarithm, which the length field's bit count adds.</summary>
    /// <param name="value">The value, at least one.</param>
    /// <returns>The number of times it can be halved before reaching one.</returns>
    private static int FloorLog2(int value)
    {
        var result = 0;

        while (value > 1)
        {
            value >>= 1;
            result++;
        }

        return result;
    }

    /// <summary>Divides and rounds up, so a partial sample or tile still counts as one.</summary>
    /// <param name="value">The extent to divide.</param>
    /// <param name="divisor">The subsampling factor or tile size.</param>
    /// <returns>The number of whole units the extent needs.</returns>
    private static int CeilDiv(long value, int divisor) => (int)((value + divisor - 1) / divisor);

    /// <summary>Where a component's plane sits in the image, and how large it is.</summary>
    /// <param name="X0">The plane's horizontal origin in image coordinates.</param>
    /// <param name="Y0">The plane's vertical origin in image coordinates.</param>
    /// <param name="Width">The plane's width in samples.</param>
    /// <param name="Height">The plane's height in samples.</param>
    private readonly record struct PlaneBounds(int X0, int Y0, int Width, int Height);

    /// <summary>What one packet contributes to one code-block: how many passes and how many bytes.</summary>
    /// <param name="Passes">The number of coding passes the packet adds.</param>
    /// <param name="Length">The number of bytes the packet adds.</param>
    private readonly record struct PacketAllocation(int Passes, int Length);

    /// <summary>One code-block's state across the packets of every layer.</summary>
    private sealed class CodeBlock
    {
        /// <summary>The number of coding passes the packets have delivered so far.</summary>
        public int Passes { get; set; }

        /// <summary>The number of bit-planes the zero-bit-plane tree stated at first inclusion.</summary>
        public int BitPlanes { get; set; }

        /// <summary>How many bits the length field of the next packet uses.</summary>
        public int LengthBits { get; set; } = 3;

        /// <summary>The code-block's bytes, in the order the packets delivered them.</summary>
        public List<byte> Data { get; } = [];

        /// <summary>Adds one packet's bytes to the code-block.</summary>
        /// <param name="bytes">The bytes the packet states for this code-block.</param>
        public void Append(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
            {
                Data.Add(value);
            }
        }
    }

    /// <summary>One component's band inside one tile, with the state its packets share across the layers.</summary>
    private sealed class BandState
    {
        /// <summary>Initializes the state of one band.</summary>
        /// <param name="x0">The band's horizontal origin in component coordinates.</param>
        /// <param name="y0">The band's vertical origin in component coordinates.</param>
        /// <param name="width">The band's width in coefficients.</param>
        /// <param name="height">The band's height in coefficients.</param>
        /// <param name="blockWidth">The code-block width.</param>
        /// <param name="blockHeight">The code-block height.</param>
        /// <param name="blocksAcross">How many code-blocks the band states across.</param>
        /// <param name="blocksDown">How many code-block rows the band states.</param>
        public BandState(
            int x0,
            int y0,
            int width,
            int height,
            int blockWidth,
            int blockHeight,
            int blocksAcross,
            int blocksDown)
        {
            X0 = x0;
            Y0 = y0;
            Width = width;
            Height = height;
            BlockWidth = blockWidth;
            BlockHeight = blockHeight;
            BlocksAcross = blocksAcross;
            Inclusion = new JpxTagTree(blocksAcross, blocksDown);
            ZeroPlanes = new JpxTagTree(blocksAcross, blocksDown);
            Blocks = new CodeBlock[blocksAcross * blocksDown];

            for (var index = 0; index < Blocks.Length; index++)
            {
                Blocks[index] = new CodeBlock();
            }
        }

        /// <summary>The band's horizontal origin in component coordinates.</summary>
        public int X0 { get; }

        /// <summary>The band's vertical origin in component coordinates.</summary>
        public int Y0 { get; }

        /// <summary>The band's width in coefficients.</summary>
        public int Width { get; }

        /// <summary>The band's height in coefficients.</summary>
        public int Height { get; }

        /// <summary>The code-block width.</summary>
        public int BlockWidth { get; }

        /// <summary>The code-block height.</summary>
        public int BlockHeight { get; }

        /// <summary>How many code-blocks the band states across.</summary>
        public int BlocksAcross { get; }

        /// <summary>The code-blocks, in the order the packet header names them.</summary>
        public CodeBlock[] Blocks { get; }

        /// <summary>The tree that answers whether each code-block has contributed yet.</summary>
        public JpxTagTree Inclusion { get; }

        /// <summary>The tree that answers how many bit-planes each code-block starts below the band.</summary>
        public JpxTagTree ZeroPlanes { get; }
    }
}
