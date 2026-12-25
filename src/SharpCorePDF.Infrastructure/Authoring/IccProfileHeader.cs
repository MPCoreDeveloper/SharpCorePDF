using System.Text;

namespace SharpCorePDF.Infrastructure.Authoring;

/// <summary>The header of an ICC profile, as far as the archival rules read it.</summary>
/// <remarks>
/// An ICC profile states in its first 128 bytes what it is for: the device class at offset 12, the data
/// colour space at 16, its version at 8, and the <c>acsp</c> signature at 36. The rules that judge an output
/// intent and an <c>ICCBased</c> colour space read exactly those fields, and nothing else of the profile.
/// </remarks>
internal sealed class IccProfileHeader
{
    /// <summary>The offset of the <c>acsp</c> signature.</summary>
    private const int SignatureOffset = 36;

    /// <summary>How long an ICC header is.</summary>
    private const int HeaderLength = 128;

    private IccProfileHeader(string deviceClass, string colourSpace, int majorVersion)
    {
        DeviceClass = deviceClass;
        ColourSpace = colourSpace;
        MajorVersion = majorVersion;
    }

    /// <summary>Gets the device class the profile states, such as <c>prtr</c>, <c>mntr</c> or <c>scnr</c>.</summary>
    public string DeviceClass { get; }

    /// <summary>Gets the data colour space the profile states, such as <c>RGB </c> or <c>CMYK</c>.</summary>
    public string ColourSpace { get; }

    /// <summary>Gets the major version of the profile: 2 and 4 are what PDF/A names, 5 is what it does not.</summary>
    public int MajorVersion { get; }

    /// <summary>Gets the number of components the data colour space has, or <see langword="null"/> for another space.</summary>
    public int? Components => ColourSpace switch
    {
        "GRAY" => 1,
        "RGB " => 3,
        "CMYK" => 4,
        _ => null,
    };

    /// <summary>Gets a value stating whether a PDF/A output intent may state this profile.</summary>
    /// <remarks>
    /// An output intent describes the device the file was prepared for, so the class is a printer or a
    /// monitor and the space is one of the three device spaces. A version 5 profile is one the reference
    /// validator's profile reader does not accept, which the corpus carries as a failing file.
    /// </remarks>
    public bool IsArchival => DeviceClass is "prtr" or "mntr" && Components is not null && MajorVersion is >= 1 and <= 4;

    /// <summary>Reads the header of an ICC profile.</summary>
    /// <param name="profile">The bytes of the profile.</param>
    /// <returns>The header, or <see langword="null"/> when the bytes are not an ICC profile.</returns>
    public static IccProfileHeader? Read(byte[] profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.Length < HeaderLength
            || !string.Equals(Encoding.ASCII.GetString(profile, SignatureOffset, 4), "acsp", StringComparison.Ordinal))
        {
            return null;
        }

        return new IccProfileHeader(
            Encoding.ASCII.GetString(profile, 12, 4),
            Encoding.ASCII.GetString(profile, 16, 4),
            profile[8]);
    }
}
