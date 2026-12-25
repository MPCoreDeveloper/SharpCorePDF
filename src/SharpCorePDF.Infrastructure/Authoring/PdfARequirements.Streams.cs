using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Infrastructure.Authoring;

// The stream and transparency checks: filters, masks, nested resources and transparency groups.
internal static partial class PdfARequirements
{
    /// <summary>Checks one or more streams: their filters, their masks and their resources.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="value">The stream, an array of streams, or a reference to either.</param>
    /// <param name="where">The description of the stream, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="fonts">The fonts found so far, with whether each is embedded.</param>
    /// <param name="filterProblems">The list that receives the filters the profile forbids.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <param name="visited">The objects already inspected.</param>
    /// <param name="depth">The depth of the form XObjects above this one.</param>
    private static void CheckStreams(
        PdfFileReader reader,
        PdfObject? value,
        string where,
        PdfAProfile profile,
        Dictionary<string, bool> fonts,
        HashSet<string> filterProblems,
        List<string> unsatisfied,
        HashSet<long> visited,
        int depth = 0)
    {
        switch (reader.Resolve(value))
        {
            case PdfArray array:
                foreach (var item in array.Items)
                {
                    CheckStreams(reader, item, where, profile, fonts, filterProblems, unsatisfied, visited, depth);
                }

                return;

            case PdfStream stream:
                CheckStream(reader, stream, where, profile, fonts, filterProblems, unsatisfied, visited, depth);
                return;

            default:
                return;
        }
    }

    /// <summary>Checks the dictionary and the resources of one stream.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="stream">The stream.</param>
    /// <param name="where">The description of the stream, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="fonts">The fonts found so far, with whether each is embedded.</param>
    /// <param name="filterProblems">The list that receives the filters the profile forbids.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <param name="visited">The objects already inspected.</param>
    /// <param name="depth">The depth of the form XObjects above this one.</param>
    private static void CheckStream(
        PdfFileReader reader,
        PdfStream stream,
        string where,
        PdfAProfile profile,
        Dictionary<string, bool> fonts,
        HashSet<string> filterProblems,
        List<string> unsatisfied,
        HashSet<long> visited,
        int depth)
    {
        var dictionary = stream.Dictionary;
        var profileName = PdfAProfileRules.Name(profile);
        var subtype = dictionary.GetName("Subtype");

        if (dictionary.Get("Ref") is not null)
        {
            unsatisfied.Add($"'{where}' is a reference XObject, which {profileName} forbids.");
        }

        if (string.Equals(subtype, "PS", StringComparison.Ordinal))
        {
            unsatisfied.Add($"'{where}' is a PostScript XObject, which {profileName} forbids.");
        }

        if (string.Equals(subtype, "Image", StringComparison.Ordinal))
        {
            CheckImageDictionary(dictionary, where, profileName, unsatisfied);
            CheckJpxHeader(reader, stream, where, profile, unsatisfied);
        }

        if (string.Equals(subtype, "Form", StringComparison.Ordinal) && dictionary.Get("OPI") is not null)
        {
            unsatisfied.Add($"'{where}' is a form XObject with an /OPI entry, which {profileName} forbids.");
        }

        // A form XObject that states /Subtype2 /PS or /PS is refused where content paints it, not where a
        // resource dictionary merely lists it: the reference validator's part 1 corpus carries the same form
        // unpainted in a conforming file and painted in the failing one. PdfAContentChecks reads the rule of
        // the Do operator, which is where the painted form is known.
        if (dictionary.Get("F") is not null)
        {
            unsatisfied.Add($"'{where}' takes its bytes from an external file, which {profileName} forbids.");
        }

        if (PdfAProfileRules.ForbidsTransparency(profile))
        {
            foreach (var filter in ReadFilters(reader, dictionary.Get("Filter"))
                .Where(filter => filter is "LZWDecode" or "JPXDecode"))
            {
                filterProblems.Add($"'{where}' uses the {filter} filter, which {profileName} forbids.");
            }

            if (string.Equals(dictionary.GetName("Subtype"), "Image", StringComparison.Ordinal)
                && dictionary.Get("SMask") is not null)
            {
                unsatisfied.Add($"'{where}' carries a soft mask, which {profileName} forbids.");
            }

            CheckTransparencyGroup(reader, dictionary, $"'{where}'", unsatisfied);
        }

        // Part 4's 6.1.6.2-1 states the filters a stream may use as a list, and LZWDecode is not one of them.
        if (profile == PdfAProfile.PdfA4)
        {
            foreach (var filter in ReadFilters(reader, dictionary.Get("Filter"))
                .Where(filter => !Part4Filters.Contains(filter)))
            {
                filterProblems.Add($"'{where}' uses the {filter} filter, which {profileName} does not permit.");
            }
        }

        if (depth <= MaxFormDepth && reader.ResolveDictionary(dictionary.Get("Resources")) is { } nested)
        {
            CheckResources(reader, nested, where, profile, fonts, filterProblems, unsatisfied, visited, depth);
        }
    }

    /// <summary>Judges the header boxes of a JPEG 2000 image the way ISO 19005-2 6.2.8.3 does.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="stream">The image stream.</param>
    /// <param name="where">The description of the object, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <remarks>
    /// The clause reads the boxes rather than the codestream: the channel count of <c>ihdr</c>, the depth of
    /// <c>ihdr</c> or <c>bpcc</c>, the method of every <c>colr</c> box, how many of them claim the best
    /// approximation where a file states more than one, and whether the enumerated space is CIEJab.
    /// </remarks>
    private static void CheckJpxHeader(
        PdfFileReader reader,
        PdfStream stream,
        string where,
        PdfAProfile profile,
        List<string> unsatisfied)
    {
        if (!ReadFilters(reader, stream.Dictionary.Get("Filter")).Contains("JPXDecode")
            || Jp2Header.Read(stream.Raw.ToArray()) is not { } header)
        {
            return;
        }

        var profileName = PdfAProfileRules.Name(profile);

        if (header.Channels is not (1 or 3 or 4))
        {
            unsatisfied.Add(
                $"'{where}' is a JPEG 2000 image of {header.Channels} colour channels, and {profileName} allows one, three or four.");
        }

        if (header.BitsPerComponent is < 1 or > 38 || header.DepthsDiffer)
        {
            unsatisfied.Add(
                $"'{where}' is a JPEG 2000 image whose bit depth is {header.BitsPerComponent}, or whose channels disagree, and {profileName} requires one depth between 1 and 38 for every channel.");
        }

        foreach (var colour in header.Colours.Where(colour => colour.Method is not (1 or 2 or 3)))
        {
            unsatisfied.Add(
                $"'{where}' is a JPEG 2000 image with a colour space specification whose /METH is {colour.Method}, and {profileName} allows 1, 2 or 3.");
        }

        if (header.Colours.Count > 1 && header.Colours.Count(colour => colour.Approximation == 1) != 1)
        {
            unsatisfied.Add(
                $"'{where}' is a JPEG 2000 image with {header.Colours.Count} colour space specifications and {header.Colours.Count(colour => colour.Approximation == 1)} of them at the best approximation, and {profileName} requires exactly one.");
        }

        foreach (var colour in header.Colours.Where(colour => colour.EnumColourSpace == 19))
        {
            unsatisfied.Add(
                $"'{where}' is a JPEG 2000 image that states the enumerated colour space 19 (CIEJab), which {profileName} forbids.");
        }
    }

    /// <summary>Checks whether a dictionary states a transparency group.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="dictionary">The page or form XObject dictionary.</param>
    /// <param name="where">The description of the object, used in the report.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    private static void CheckTransparencyGroup(
        PdfFileReader reader,
        PdfDictionary dictionary,
        string where,
        List<string> unsatisfied)
    {
        if (string.Equals(
            reader.ResolveDictionary(dictionary.Get("Group"))?.GetName("S"),
            "Transparency",
            StringComparison.Ordinal))
        {
            unsatisfied.Add($"{where} paints a transparency group, which PDF/A-1b forbids.");
        }
    }

    private static void CheckImageDictionary(
        PdfDictionary dictionary,
        string where,
        string profileName,
        List<string> unsatisfied)
    {
        if (dictionary.Get("Alternates") is not null)
        {
            unsatisfied.Add($"'{where}' is an image with an /Alternates entry, which {profileName} forbids.");
        }

        if (dictionary.Get("OPI") is not null)
        {
            unsatisfied.Add($"'{where}' is an image with an /OPI entry, which {profileName} forbids.");
        }

        if (dictionary.Get("Interpolate") is { } interpolate && interpolate is not PdfBoolean { Value: false })
        {
            unsatisfied.Add($"'{where}' sets /Interpolate to a value other than false, which {profileName} forbids.");
        }

        PdfAContentChecks.CheckImageIntent(dictionary, $"'{where}'", profileName, unsatisfied);

        var bits = dictionary.GetInteger("BitsPerComponent");

        if (bits is { } count && count is not (1 or 2 or 4 or 8 or 16))
        {
            unsatisfied.Add($"'{where}' states /BitsPerComponent {count}, which {profileName} does not allow.");
        }

        if (dictionary.Get("ImageMask") == PdfBoolean.True && bits is { } maskBits && maskBits != 1)
        {
            unsatisfied.Add($"'{where}' is an image mask with /BitsPerComponent {maskBits}, which {profileName} requires to be 1.");
        }
    }

}
