using SharpCorePDF.Domain.Exceptions;
using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Infrastructure.Authoring;

/// <summary>Checks the colour-space rules of ISO 19005-2 6.2.4.4 and 6.1.13-9.</summary>
/// <remarks>
/// The check follows the colour space arrays a document uses: a Separation or DeviceN space is painted
/// through its alternate when the colorant is unavailable, and the standard also requires that spot
/// colorants in a DeviceN space name their separation in the Colorants dictionary and that two
/// Separation arrays with the same name state the same tint transform and alternate space. Object
/// identity is ignored — direct and indirect values, and compressed and uncompressed streams, compare
/// by their resolved content.
/// </remarks>
internal sealed class PdfAColorSpaceChecks
{
    private static readonly HashSet<string> BaseColourSpaces = new(StringComparer.Ordinal)
    {
        "DeviceGray", "DeviceRGB", "DeviceCMYK", "G", "RGB", "CMYK", "Pattern",
    };

    private static readonly HashSet<string> ProcessColorants = new(StringComparer.Ordinal)
    {
        "Cyan", "Magenta", "Yellow", "Black", "None",
    };

    private readonly PdfFileReader reader;
    private readonly PdfAProfile profile;
    private readonly List<string> unsatisfied;
    private readonly Dictionary<string, (PdfObject Alternate, PdfObject Tint, string Where)> separations =
        new(StringComparer.Ordinal);
    private byte[]? intentProfile;
    private byte[]? blendingProfile;

    /// <summary>Initializes the colour-space check for one analysis.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    public PdfAColorSpaceChecks(PdfFileReader reader, PdfAProfile profile, List<string> unsatisfied)
    {
        this.reader = reader;
        this.profile = profile;
        this.unsatisfied = unsatisfied;
    }

    /// <summary>Checks one colour space value.</summary>
    /// <param name="value">The colour space value.</param>
    /// <param name="resources">The resources that may hold a named colour space.</param>
    /// <param name="where">The description of what states the space, used in the report.</param>
    /// <param name="used">Whether the content paints in the space, rather than a resource dictionary listing it.</param>
    public void Check(PdfObject? value, PdfDictionary? resources, string where, bool used = false)
    {
        if (value is null)
        {
            return;
        }

        switch (reader.Resolve(value))
        {
            case PdfName name:
                if (!BaseColourSpaces.Contains(name.Value)
                    && reader.ResolveDictionary(resources?.Get("ColorSpace")) is { } colourSpaces
                    && colourSpaces.Get(name.Value) is { } entry)
                {
                    Check(entry, resources, where, used);
                }

                break;

            case PdfArray array:
                CheckArray(array, resources, where, used);
                break;
        }
    }

    private void CheckArray(PdfArray array, PdfDictionary? resources, string where, bool used)
    {
        if (array.Items.Count == 0 || reader.Resolve(array.Items[0]) is not PdfName family)
        {
            return;
        }

        switch (family.Value)
        {
            case "Indexed" or "I":
                if (array.Items.Count > 1)
                {
                    Check(array.Items[1], resources, where, used);
                }

                break;

            case "Separation":
                CheckSeparation(array, resources, where, used);
                break;

            case "DeviceN" or "NChannel":
                CheckDeviceN(array, resources, where, used);
                break;

            case "ICCBased":
                CheckIccBased(array, where, used);
                break;
        }
    }

    /// <summary>Sets the profiles of the page the content under check paints on.</summary>
    /// <param name="intent">The profile of the output intent in force, or <see langword="null"/>.</param>
    /// <param name="blending">The profile of the transparency blending space in force, or <see langword="null"/>.</param>
    /// <remarks>
    /// Part 4's 6.2.4.2-3 forbids an ICCBased CMYK colour space whose profile is identical to the one the
    /// output intent or the blending space states: the page is meant to paint in the intent's space, not in a
    /// copy of it. Part 4 lets a page state its own output intent where the catalog states none, which the
    /// corpus carries (6-2-4-2-t03-fail-e).
    /// </remarks>
    public void SetScope(byte[]? intent, byte[]? blending)
    {
        intentProfile = intent;
        blendingProfile = blending;
    }

    /// <summary>Checks the profile an <c>ICCBased</c> colour space states against the component count it declares.</summary>
    /// <param name="array">The colour space array.</param>
    /// <param name="where">The description of what states the space, used in the report.</param>
    /// <param name="used">Whether the content paints in the space.</param>
    /// <remarks>
    /// ISO 19005-1 6.2.3.2-2: the <c>/N</c> entry of the profile stream states how many components the profile
    /// has, and has to agree with the data colour space of the profile itself. The corpus carries a profile
    /// whose colour space is <c>YYY </c>, which agrees with no count at all.
    /// </remarks>
    private void CheckIccBased(PdfArray array, string where, bool used)
    {
        if (array.Items.Count < 2 || reader.Resolve(array.Items[1]) is not PdfStream stream)
        {
            return;
        }

        byte[] bytes;

        try
        {
            bytes = PdfFilters.Decode(stream, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
        }
        catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException or NotSupportedException or ArgumentException)
        {
            return;
        }

        if (IccProfileHeader.Read(bytes) is not { } header)
        {
            return;
        }

        var declared = (int)(stream.Dictionary.GetInteger("N") ?? 0);

        if (header.Components is not { } components || components != declared)
        {
            unsatisfied.Add(
                $"{where} states /N {declared} for an ICC profile whose data colour space is '{header.ColourSpace}', which {PdfAProfileRules.Name(profile)} requires to agree.");
        }

        // Part 4's 6.2.4.2-3: a space that is a copy of the intent's or the blending space's profile is not used.
        if (used
            && profile == PdfAProfile.PdfA4
            && declared == 4
            && (SameProfile(bytes, intentProfile) || SameProfile(bytes, blendingProfile)))
        {
            unsatisfied.Add(
                $"{where} paints in an ICCBased CMYK colour space whose profile is identical to the one the output intent or the blending space states, which PDF/A-4 forbids.");
        }
    }

    /// <summary>Determines whether two profiles are the same profile.</summary>
    /// <param name="profile">The profile of the colour space.</param>
    /// <param name="other">The profile of the intent or the blending space, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when both are present and state the same profile.</returns>
    /// <remarks>
    /// A profile states an identifier at offset 84, which a producer leaves zero or fills with a digest of the
    /// rest. Two profiles that differ only there are one profile when either identifier is zero — the corpus
    /// carries that as 6-2-4-2-t03-fail-e, the same profile once with the identifier blank and once with it
    /// calculated — and two profiles when both identifiers are stated, which -pass-d carries as a single
    /// differing byte.
    /// </remarks>
    private static bool SameProfile(byte[] profile, byte[]? other)
    {
        const int IdentifierOffset = 84;
        const int IdentifierLength = 16;

        if (other is null || profile.Length != other.Length)
        {
            return false;
        }

        if (profile.AsSpan().SequenceEqual(other))
        {
            return true;
        }

        if (profile.Length < IdentifierOffset + IdentifierLength
            || (!AllZero(profile, IdentifierOffset) && !AllZero(other, IdentifierOffset)))
        {
            return false;
        }

        return profile.AsSpan(0, IdentifierOffset).SequenceEqual(other.AsSpan(0, IdentifierOffset))
            && profile.AsSpan(IdentifierOffset + IdentifierLength).SequenceEqual(other.AsSpan(IdentifierOffset + IdentifierLength));
    }

    /// <summary>Determines whether the profile identifier of a profile is zero.</summary>
    /// <param name="profile">The profile.</param>
    /// <param name="offset">Where its identifier starts.</param>
    /// <returns><see langword="true"/> when every byte of the identifier is zero.</returns>
    private static bool AllZero(byte[] profile, int offset) =>
        profile.AsSpan(offset, 16).IndexOfAnyExcept((byte)0) < 0;

    private void CheckSeparation(PdfArray array, PdfDictionary? resources, string where, bool used)
    {
        if (array.Items.Count < 4)
        {
            unsatisfied.Add(
                $"{where} states a Separation colour space with fewer than four elements, which {PdfAProfileRules.Name(profile)} does not allow.");
            return;
        }

        // A Separation is painted through its alternate whenever the colorant is unavailable, so the
        // alternate is a space the content paints in: part 4's 6.2.4.2-3 reads it (6-2-4-4-t01-fail-i,
        // whose ICCBased CMYK alternate is the page's blending profile).
        Check(array.Items[2], resources, where, used);

        if (reader.Resolve(array.Items[1]) is not PdfName colorant)
        {
            return;
        }

        CheckColorantName(colorant, where);

        if (separations.TryGetValue(colorant.Value, out var earlier))
        {
            if (!Equivalent(earlier.Alternate, array.Items[2]) || !Equivalent(earlier.Tint, array.Items[3]))
            {
                unsatisfied.Add(
                    $"{where} defines the Separation colorant '{colorant.Value}' with a different tint transform or alternate space than {earlier.Where}, which {PdfAProfileRules.Name(profile)} forbids.");
            }
        }
        else
        {
            separations[colorant.Value] = (array.Items[2], array.Items[3], where);
        }
    }

    /// <summary>Checks that the name of a colorant is a valid UTF-8 sequence (6.1.13-9's neighbour, 6.1.8-1).</summary>
    /// <param name="colorant">The colorant name.</param>
    /// <param name="where">The description of what states the space, used in the report.</param>
    private void CheckColorantName(PdfName colorant, string where)
    {
        if (!PdfARequirements.IsValidNameText(colorant.Value))
        {
            unsatisfied.Add(
                $"{where} names the colorant '{colorant.Value}', which is not a valid UTF-8 character sequence, and {PdfAProfileRules.Name(profile)} requires every colorant name to be one.");
        }
    }

    private void CheckDeviceN(PdfArray array, PdfDictionary? resources, string where, bool used)
    {
        if (array.Items.Count < 4)
        {
            unsatisfied.Add(
                $"{where} states a DeviceN colour space with fewer than four elements, which {PdfAProfileRules.Name(profile)} does not allow.");
            return;
        }

        Check(array.Items[2], resources, where, used);

        if (reader.Resolve(array.Items[1]) is not PdfArray names)
        {
            return;
        }

        // Part 1's 6.1.12-9 fixes the limit at eight colorants; part 2's 6.1.13-9 at thirty-two.
        var limit = profile == PdfAProfile.PdfA1B ? 8 : 32;

        if (names.Items.Count > limit)
        {
            unsatisfied.Add(
                $"{where} states a DeviceN colour space with {names.Items.Count} colorants; {PdfAProfileRules.Name(profile)} allows at most {limit}.");
        }

        var colorants = array.Items.Count > 4
            ? reader.ResolveDictionary(reader.ResolveDictionary(array.Items[4])?.Get("Colorants"))
            : null;

        foreach (var item in names.Items)
        {
            if (reader.Resolve(item) is not PdfName colorant)
            {
                continue;
            }

            CheckColorantName(colorant, where);

            if (ProcessColorants.Contains(colorant.Value))
            {
                continue;
            }

            if (colorants?.ContainsKey(colorant.Value) != true)
            {
                unsatisfied.Add(
                    $"{where} uses the spot colorant '{colorant.Value}' in a DeviceN space without an entry of that name in its Colorants dictionary, which {PdfAProfileRules.Name(profile)} requires.");
            }
            else
            {
                Check(colorants.Get(colorant.Value), resources, where);
            }
        }
    }

    private bool Equivalent(PdfObject first, PdfObject second)
    {
        var left = reader.Resolve(first);
        var right = reader.Resolve(second);

        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left.GetType() != right.GetType())
        {
            return false;
        }

        return (left, right) switch
        {
            (PdfName a, PdfName b) => string.Equals(a.Value, b.Value, StringComparison.Ordinal),
            (PdfString a, PdfString b) => a.Bytes.AsSpan().SequenceEqual(b.Bytes),
            (PdfInteger a, PdfInteger b) => a.Value == b.Value,
            (PdfReal a, PdfReal b) => BitConverter.DoubleToInt64Bits(a.Value) == BitConverter.DoubleToInt64Bits(b.Value),
            (PdfBoolean a, PdfBoolean b) => a.Value == b.Value,
            (PdfArray a, PdfArray b) => a.Items.Count == b.Items.Count
                && a.Items.Zip(b.Items).All(pair => Equivalent(pair.First, pair.Second)),
            (PdfDictionary a, PdfDictionary b) => EquivalentDictionaries(a, b),
            (PdfStream a, PdfStream b) => EquivalentStreams(a, b),
            _ => false,
        };
    }

    private bool EquivalentDictionaries(PdfDictionary first, PdfDictionary second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        foreach (var entry in first.Entries)
        {
            if (second.Get(entry.Key) is not { } other || !Equivalent(entry.Value, other))
            {
                return false;
            }
        }

        return true;
    }

    private bool EquivalentStreams(PdfStream first, PdfStream second)
    {
        byte[]? left = null;
        byte[]? right = null;

        try
        {
            left = PdfFilters.Decode(first, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
            right = PdfFilters.Decode(second, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
        }
        catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException)
        {
            // A function stream that cannot be inflated still compares by its dictionary below.
        }

        return (left is not null && right is not null && left.AsSpan().SequenceEqual(right))
            || (left is null && right is null && EquivalentDictionaries(first.Dictionary, second.Dictionary));
    }
}