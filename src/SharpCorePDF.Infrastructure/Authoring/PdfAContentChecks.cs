using System.Text;
using SharpCorePDF.Domain.Exceptions;
using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Infrastructure.Authoring;

/// <summary>
/// The rules of ISO 19005 that can only be seen in what a content stream says: the colour spaces it paints
/// in, and the operators it uses.
/// </summary>
/// <remarks>
/// <para>
/// A device colour space has no meaning of its own, so the standard allows one only where the document says
/// what it stands for: a matching output intent, or a <c>Default</c> space the resources define. This writer
/// states one output intent, sRGB unless the caller supplies another, so content that paints in DeviceCMYK is
/// refused instead of being written under an intent that contradicts it — the one rule four clauses of the
/// archival corpus reached.
/// </para>
/// <para>
/// A stream counts as painting in a space when it names it: an operator that selects it, a colour space entry
/// its operators select, an image or shading that states it, or an inline image. An image in the resources that no
/// operator paints is counted too, which can refuse a document whose unused resource would never have been seen;
/// refusing too much is the safe side of a check whose answer is "may this be archived".
/// </para>
/// </remarks>
internal static partial class PdfAContentChecks
{
    private const int MaxDepth = 8;

    private static readonly HashSet<string> Operators = new(StringComparer.Ordinal)
    {
        "b", "B", "b*", "B*", "BDC", "BI", "BMC", "BT", "BX", "c", "cm", "CS", "cs", "d", "d0", "d1", "Do", "DP",
        "EI", "EMC", "ET", "EX", "f", "F", "f*", "G", "g", "gs", "h", "i", "ID", "j", "J", "K", "k", "l", "m", "M",
        "MP", "n", "q", "Q", "re", "RG", "rg", "ri", "s", "S", "SC", "sc", "SCN", "scn", "sh", "T*", "Tc", "Td",
        "TD", "Tf", "Tj", "TJ", "TL", "Tm", "Tr", "Ts", "Tw", "Tz", "v", "w", "W", "W*", "y", "'", "\"",
    };

    private static readonly HashSet<string> Literals = new(StringComparer.Ordinal) { "true", "false", "null" };

    private static readonly HashSet<string> RenderingIntents = new(StringComparer.Ordinal)
    {
        "RelativeColorimetric", "AbsoluteColorimetric", "Perceptual", "Saturation",
    };

    /// <summary>The device colour spaces a stream painted in.</summary>
    [Flags]
    private enum Families
    {
        None = 0,
        Rgb = 1,
        Cmyk = 2,
    }

    /// <summary>Checks the content of every page, form, pattern and annotation appearance of a document.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="intentComponents">The number of colour components of the output intent the result will state.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    public static void Check(PdfFileReader reader, PdfAProfile profile, int intentComponents, List<string> unsatisfied)
    {
        var visited = new HashSet<long>();
        var colourChecks = new PdfAColorSpaceChecks(reader, profile, unsatisfied);

        for (var index = 0; index < reader.Pages.Count; index++)
        {
            var page = reader.Pages[index];
            var where = $"page {index + 1}";
            var resources = reader.ResolveDictionary(page.Dictionary.Get("Resources"))
                ?? reader.ResolveDictionary(page.Inherited.Get("Resources"));
            var pageIntent = EffectiveIntentComponents(reader, page, profile, intentComponents);

            colourChecks.SetScope(
                ProfileOfOutputIntent(reader, page),
                ProfileOfBlendingSpace(reader, page.Dictionary.Get("Group")));

            CheckContent(reader, page.Dictionary.Get("Contents"), resources, $"the content of {where}", profile, pageIntent, unsatisfied, colourChecks);
            CheckResources(reader, resources, where, profile, pageIntent, unsatisfied, visited, depth: 0, colourChecks);
            CheckGroup(reader, page.Dictionary, resources, $"the transparency group of {where}", profile, pageIntent, unsatisfied, colourChecks);

            foreach (var annotation in reader.ResolveArray(page.Dictionary.Get("Annots"))?.Items ?? [])
            {
                CheckAppearance(reader, annotation, where, profile, pageIntent, unsatisfied, visited, colourChecks);
            }
        }
    }

    /// <summary>Reads the number of colour components of the output intent that governs a page.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="page">The page.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="fallback">The number of components of the intent the result states for the document.</param>
    /// <returns>The number of components a device space on the page may paint in.</returns>
    /// <remarks>
    /// Part 4 lets a page state an output intent of its own in place of the catalog's, and the reference
    /// validator judges the page's content by that one: the corpus carries 6-2-4-3-t04-fail-n, whose page
    /// states a CMYK intent while the document states none, and whose DeviceRGB would conform if the
    /// document's own intent counted. Parts 1 to 3 state one intent for the whole document.
    /// </remarks>
    private static int EffectiveIntentComponents(PdfFileReader reader, SourcePage page, PdfAProfile profile, int fallback)
    {
        if (profile != PdfAProfile.PdfA4)
        {
            return fallback;
        }

        foreach (var item in reader.ResolveArray(page.Dictionary.Get("OutputIntents"))?.Items ?? [])
        {
            if (reader.ResolveDictionary(item) is { } intent
                && TryRead(reader, intent.Get("DestOutputProfile"), out var bytes)
                && IccProfileHeader.Read(bytes)?.Components is { } components)
            {
                return components;
            }
        }

        return fallback;
    }

    /// <summary>Reads the profile of the output intent in force for a page.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="page">The page.</param>
    /// <returns>The profile bytes, or <see langword="null"/> when neither the page nor the catalog states one.</returns>
    /// <remarks>
    /// Part 4 lets a page state its own output intent where the catalog states none; the corpus carries the
    /// shape as 6-2-4-2-t03-fail-e, whose only intent is the page's.
    /// </remarks>
    private static byte[]? ProfileOfOutputIntent(PdfFileReader reader, SourcePage page)
    {
        PdfObject?[] sources = [page.Dictionary.Get("OutputIntents"), reader.Catalog?.Get("OutputIntents")];

        foreach (var source in sources)
        {
            foreach (var item in reader.ResolveArray(source)?.Items ?? [])
            {
                if (reader.ResolveDictionary(item) is { } intent
                    && TryRead(reader, intent.Get("DestOutputProfile"), out var bytes))
                {
                    return bytes;
                }
            }
        }

        return null;
    }

    /// <summary>Reads the profile of a transparency blending space, when it states an ICCBased one.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="group">The transparency group dictionary, or <see langword="null"/>.</param>
    /// <returns>The profile bytes, or <see langword="null"/> when the group states none.</returns>
    private static byte[]? ProfileOfBlendingSpace(PdfFileReader reader, PdfObject? group) =>
        reader.ResolveDictionary(group)?.Get("CS") is { } space
        && reader.Resolve(space) is PdfArray array
        && array.Items.Count > 1
        && reader.Resolve(array.Items[0]) is PdfName { Value: "ICCBased" }
        && TryRead(reader, array.Items[1], out var bytes)
            ? bytes
            : null;

    private static void CheckAppearance(
        PdfFileReader reader,
        PdfObject annotation,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        HashSet<long> visited,
        PdfAColorSpaceChecks colourChecks)
    {
        if (reader.ResolveDictionary(reader.ResolveDictionary(annotation)?.Get("AP"))?.Get("N") is not { } normal)
        {
            return;
        }

        // The normal appearance is a stream, or a dictionary of streams, one per state.
        var streams = reader.Resolve(normal) is PdfDictionary states
            ? states.Entries.Select(entry => entry.Value)
            : [normal];

        foreach (var stream in streams)
        {
            CheckForm(reader, stream, $"an annotation of {where}", profile, intentComponents, unsatisfied, visited, depth: 1, colourChecks);
        }
    }

    private static void CheckResources(
        PdfFileReader reader,
        PdfDictionary? resources,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        HashSet<long> visited,
        int depth,
        PdfAColorSpaceChecks colourChecks)
    {
        if (resources is null || depth > MaxDepth)
        {
            return;
        }

        foreach (var entry in reader.ResolveDictionary(resources.Get("ColorSpace"))?.Entries ?? [])
        {
            colourChecks.Check(entry.Value, resources, $"the colour space '{entry.Key}' of {where}");
        }

        foreach (var entry in reader.ResolveDictionary(resources.Get("XObject"))?.Entries ?? [])
        {
            CheckForm(reader, entry.Value, $"the object '{entry.Key}' of {where}", profile, intentComponents, unsatisfied, visited, depth + 1, colourChecks, resources);
        }

        foreach (var entry in reader.ResolveDictionary(resources.Get("Pattern"))?.Entries ?? [])
        {
            CheckForm(reader, entry.Value, $"the pattern '{entry.Key}' of {where}", profile, intentComponents, unsatisfied, visited, depth + 1, colourChecks, resources);
        }

        foreach (var entry in reader.ResolveDictionary(resources.Get("Shading"))?.Entries ?? [])
        {
            var shadingSpace = reader.ResolveDictionary(entry.Value)?.Get("ColorSpace");
            colourChecks.Check(shadingSpace, resources, $"the shading '{entry.Key}' of {where}");
            Report(
                FamiliesOf(reader, shadingSpace, resources),
                resources,
                $"the shading '{entry.Key}' of {where}",
                profile,
                intentComponents,
                unsatisfied,
                reader);
        }

        CheckType3GlyphProcedures(reader, resources, where, profile, intentComponents, unsatisfied);
    }

    /// <summary>Checks a stream a resource or an appearance names: an image states a space, a form has content of its own.</summary>
    private static void CheckForm(
        PdfFileReader reader,
        PdfObject? value,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        HashSet<long> visited,
        int depth,
        PdfAColorSpaceChecks colourChecks,
        PdfDictionary? inheritedResources = null)
    {
        if (depth > MaxDepth || reader.Resolve(value) is not PdfStream stream)
        {
            return;
        }

        if (value is PdfReference reference && !visited.Add(reference.ObjectNumber))
        {
            return;
        }

        var dictionary = stream.Dictionary;

        // A form XObject or an image states no /Resources of its own; ISO 32000-1 makes the resources of the
        // page that paints it the ones that apply, and the colour-keyed defaults among them (/DefaultCMYK and
        // friends) are what a device space is allowed by. The corpus carries the case: an image in DeviceCMYK
        // under an RGB output intent with /DefaultCMYK in the page's resources, which conforms.
        var ownResources = reader.ResolveDictionary(dictionary.Get("Resources"));
        var resources = ownResources ?? inheritedResources;

        if (string.Equals(dictionary.GetName("Subtype"), "Image", StringComparison.Ordinal))
        {
            var space = dictionary.Get("ColorSpace");
            colourChecks.Check(space, resources, where, used: true);
            Report(FamiliesOf(reader, space, resources), resources, where, profile, intentComponents, unsatisfied, reader);
            return;
        }

        CheckContent(
            reader,
            value,
            resources,
            $"the content of {where}",
            profile,
            intentComponents,
            unsatisfied,
            colourChecks,
            ownResources: ownResources is not null);
        CheckResources(reader, resources, where, profile, intentComponents, unsatisfied, visited, depth, colourChecks);
        CheckGroup(reader, dictionary, resources, $"the transparency group of {where}", profile, intentComponents, unsatisfied, colourChecks);
    }

    /// <summary>
    /// Checks the colour space a page or a form states for its transparency group, which the reference validator
    /// counts as a use of that space: a group in DeviceRGB under a CMYK output intent breaks the same rule as a fill.
    /// </summary>
    private static void CheckGroup(
        PdfFileReader reader,
        PdfDictionary owner,
        PdfDictionary? resources,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        PdfAColorSpaceChecks colourChecks)
    {
        if (reader.ResolveDictionary(owner.Get("Group")) is { } group)
        {
            // A group's /CS states the blending space rather than painting in an ICCBased colour space, so it
            // is checked as a declared space: part 4's 6.2.4.2-3 judges what a content stream paints in.
            var space = group.Get("CS");
            colourChecks.Check(space, resources, where);
            Report(FamiliesOf(reader, space, resources), resources, where, profile, intentComponents, unsatisfied, reader);
        }
    }

    /// <summary>The resource category each operator's name operand is looked up in.</summary>
    private static readonly Dictionary<string, string> NamedResources = new(StringComparer.Ordinal)
    {
        ["Tf"] = "Font",
        ["cs"] = "ColorSpace",
        ["CS"] = "ColorSpace",
        ["gs"] = "ExtGState",
        ["Do"] = "XObject",
        ["sh"] = "Shading",
        ["scn"] = "Pattern",
        ["SCN"] = "Pattern",
    };

    /// <summary>The colour spaces an operator may name without an entry of its own in the resources.</summary>
    private static readonly HashSet<string> DeviceSpaces = new(StringComparer.Ordinal)
    {
        "DeviceGray", "DeviceRGB", "DeviceCMYK", "G", "RGB", "CMYK", "Pattern",
    };

    private static void CheckContent(
        PdfFileReader reader,
        PdfObject? contents,
        PdfDictionary? resources,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        PdfAColorSpaceChecks colourChecks,
        bool ownResources = true)
    {
        if (!TryRead(reader, contents, out var data))
        {
            return;
        }

        var used = Families.None;
        var undefined = new SortedSet<string>(StringComparer.Ordinal);
        var unnamed = new SortedSet<string>(StringComparer.Ordinal);
        var unassociated = new SortedSet<string>(StringComparer.Ordinal);
        var colourSpaces = reader.ResolveDictionary(resources?.Get("ColorSpace"));
        var nesting = 0;
        var tooDeep = false;
        var outOfBounds = false;
        var longestString = 0;
        var malformedHex = false;
        var overprint = new Stack<OverprintState>();
        overprint.Push(new OverprintState());

        foreach (var operation in PdfContentScanner.Scan(data, reader.SourceName))
        {
            var name = operation.Operator;

            if (!Operators.Contains(name) && !Literals.Contains(name))
            {
                undefined.Add(name);
                continue;
            }

            // Every operand of a defined operator is a number the stream states, and the bounds apply to it
            // however the stream is stored: content inside a compressed stream never reaches a scan of the
            // file's bytes.
            outOfBounds |= operation.Numbers.Any(number => PdfASyntaxChecks.IsOutsideNumberBounds(number, profile))
                || operation.Reals.Any(number => PdfASyntaxChecks.IsOutsideRealBounds(number, profile));
            longestString = Math.Max(longestString, operation.LongestString);
            malformedHex |= operation.HasMalformedHexString;

            if (NamedResources.TryGetValue(name, out var category) && operation.Names.Count > 0)
            {
                var named = operation.Names[^1];

                if (!IsFormatDefined(category, named))
                {
                    if (!ownResources)
                    {
                        unassociated.Add($"{named} ({category})");
                    }
                    else if (!IsDefinedIn(reader, resources, category, named))
                    {
                        unnamed.Add($"{named} ({category})");
                    }
                }
            }

            TrackOverprint(reader, resources, operation, where, profile, unsatisfied, overprint);

            switch (name)
            {
                case "q":
                    nesting++;

                    if (nesting > 28 && profile is PdfAProfile.PdfA1B or PdfAProfile.PdfA2B or PdfAProfile.PdfA2U or PdfAProfile.PdfA3B)
                    {
                        tooDeep = true;
                    }

                    break;

                case "Q":
                    if (nesting > 0)
                    {
                        nesting--;
                    }

                    break;

                case "rg" or "RG":
                    used |= Families.Rgb;
                    break;

                case "k" or "K":
                    used |= Families.Cmyk;
                    break;

                case "cs" or "CS" when operation.Names.Count > 0:
                    var spaceName = operation.Names[0];
                    var spaceValue = colourSpaces?.Get(spaceName) ?? new PdfName(spaceName);
                    colourChecks.Check(spaceValue, resources, $"{where} colour space '{spaceName}'", used: true);
                    used |= FamiliesOfName(reader, spaceName, colourSpaces);
                    break;

                case "BI" when operation.InlineImage is { } image:
                    var inlineSpace = image.Get("ColorSpace") ?? image.Get("CS");
                    colourChecks.Check(inlineSpace, resources, $"{where}'s inline image", used: true);
                    CheckInlineImage(image, where, profile, unsatisfied);
                    used |= FamiliesOf(reader, inlineSpace, resources);
                    break;

                case "BDC" or "DP":
                    CheckActualText(reader, resources, operation, where, profile, unsatisfied);
                    break;

                case "Do" when operation.Names.Count > 0:
                    CheckPaintedObject(reader, resources, operation.Names[0], where, profile, unsatisfied);
                    break;

                case "ri" when operation.Names.Count > 0 && !RenderingIntents.Contains(operation.Names[^1]):
                    unsatisfied.Add(
                        $"{where} selects the rendering intent '{operation.Names[^1]}', which ISO 19005 does not allow; it allows RelativeColorimetric, AbsoluteColorimetric, Perceptual and Saturation.");
                    break;
            }
        }

        if (tooDeep)
        {
            unsatisfied.Add(
                $"{where} nests q/Q pairs deeper than 28 levels, which ISO 19005-2 6.1.13 forbids.");
        }

        if (outOfBounds)
        {
            unsatisfied.Add($"{where} {PdfASyntaxChecks.ContentNumberMessage(profile)}.");
        }

        if (longestString > PdfASyntaxChecks.MaxStringBytes(profile))
        {
            unsatisfied.Add(
                $"{where} states a string of {longestString} bytes, and {PdfAProfileRules.Name(profile)} limits a string to {PdfASyntaxChecks.MaxStringBytes(profile)} bytes.");
        }

        if (malformedHex)
        {
            unsatisfied.Add(
                $"{where} states a hexadecimal string with an odd number of digits or with a character outside the hexadecimal range, which {PdfAProfileRules.Name(profile)} forbids.");
        }

        foreach (var undefinedOperator in undefined)
        {
            unsatisfied.Add(
                $"{where} uses the operator '{undefinedOperator}', which ISO 32000 does not define; {PdfAProfileRules.Name(profile)} forbids it even between BX and EX.");
        }

        foreach (var missing in unnamed)
        {
            unsatisfied.Add(
                $"{where} names the resource '{missing}', which the resources that apply to it do not define, and {PdfAProfileRules.Name(profile)} requires every name a content stream uses to be described there.");
        }

        foreach (var missing in unassociated)
        {
            unsatisfied.Add(
                $"{where} names the resource '{missing}' and states no /Resources dictionary of its own, which {PdfAProfileRules.Name(profile)} requires of a content stream that references other objects.");
        }

        Report(used, resources, where, profile, intentComponents, unsatisfied, reader);
    }

    private static void CheckInlineImage(
        PdfDictionary image,
        string where,
        PdfAProfile profile,
        List<string> unsatisfied)
    {
        var profileName = PdfAProfileRules.Name(profile);

        if (image.Get("Interpolate") is { } interpolate && interpolate is not PdfBoolean { Value: false })
        {
            unsatisfied.Add(
                $"an inline image of {where} sets /Interpolate to a value other than false, which {profileName} forbids.");
        }

        var bits = image.GetInteger("BitsPerComponent");

        if (bits is { } count && count is not (1 or 2 or 4 or 8 or 16))
        {
            unsatisfied.Add(
                $"an inline image of {where} states /BitsPerComponent {count}, which {profileName} does not allow.");
        }

        if (image.Get("ImageMask") == PdfBoolean.True && bits is { } maskBits && maskBits != 1)
        {
            unsatisfied.Add(
                $"the image mask of {where} states /BitsPerComponent {maskBits}, which {profileName} requires to be 1.");
        }

        // 6.1.10-1: the filter of an inline image comes from a closed list — the six encodings ISO 32000-1
        // Table 6 names, under their long or their abbreviated name. LZW, Crypt, JPX and JBIG2 are outside it.
        foreach (var filter in InlineFiltersOf(image.Get("F") ?? image.Get("Filter"))
            .Where(filter => !InlineFilters.Contains(filter)))
        {
            unsatisfied.Add(
                $"an inline image of {where} states the filter '{filter}', which {profileName} does not permit in an inline image.");
        }

        CheckImageIntent(image, $"an inline image of {where}", profileName, unsatisfied);
    }

    /// <summary>Checks the /ActualText a marked-content sequence states for Unicode private-use code points.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="resources">The resources that may hold the property list.</param>
    /// <param name="operation">The BDC or DP operator.</param>
    /// <param name="where">The description of the content, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <remarks>
    /// ISO 19005-4 6.2.10.8-1: the ActualText entry shall not contain any Private Use Area code point, so a
    /// replacement text cannot stand for a glyph that no character maps to. The corpus carries the pair
    /// 6-2-10-8-t01-fail-b, whose value is <c>FEFF 0041 E034 0043</c>, and -pass-b, whose value is <c>ABC</c>.
    /// </remarks>
    private static void CheckActualText(
        PdfFileReader reader,
        PdfDictionary? resources,
        PdfContentOperation operation,
        string where,
        PdfAProfile profile,
        List<string> unsatisfied)
    {
        if (profile != PdfAProfile.PdfA4)
        {
            return;
        }

        var properties = InlineProperties(operation)
            ?? (operation.Names.Count > 1
                ? reader.ResolveDictionary(reader.ResolveDictionary(resources?.Get("Properties"))?.Get(operation.Names[^1]))
                : null);

        if (properties?.Get("ActualText") is { } entry
            && reader.Resolve(entry) is PdfString text
            && HasPrivateUse(text.ToText()))
        {
            unsatisfied.Add(
                $"the marked content of {where} states an /ActualText value with a Unicode Private Use Area code point, which {PdfAProfileRules.Name(profile)} forbids.");
        }
    }

    /// <summary>Parses the property list a marked-content operator writes into the stream.</summary>
    /// <param name="operation">The operator, with the dictionaries the scan kept.</param>
    /// <returns>The dictionary, or <see langword="null"/> when the operator states none or it does not parse.</returns>
    private static PdfDictionary? InlineProperties(PdfContentOperation operation)
    {
        if (operation.Dictionaries.Count == 0)
        {
            return null;
        }

        try
        {
            return new PdfObjectParser(operation.Dictionaries[^1].ToArray(), string.Empty).ParseObject() as PdfDictionary;
        }
        catch (PdfSourceFormatException)
        {
            return null;
        }
    }

    /// <summary>Determines whether text states a code point of the Unicode Private Use Area.</summary>
    /// <param name="text">The text of an ActualText entry.</param>
    /// <returns><see langword="true"/> when one of its code points is in a Private Use Area.</returns>
    private static bool HasPrivateUse(string text) => text.EnumerateRunes().Any(rune => IsPrivateUse(rune.Value));

    /// <summary>Determines whether a code point is in one of the three Private Use Areas.</summary>
    /// <param name="codePoint">The code point.</param>
    /// <returns><see langword="true"/> for U+E000..U+F8FF, U+F0000..U+FFFFD or U+100000..U+10FFFD.</returns>
    private static bool IsPrivateUse(int codePoint) =>
        codePoint is (>= 0xE000 and <= 0xF8FF) or (>= 0xF0000 and <= 0xFFFFD) or (>= 0x100000 and <= 0x10FFFD);

    /// <summary>Determines whether the format itself defines a name an operator uses, with no resource entry.</summary>
    /// <param name="category">The resource category, such as <c>ColorSpace</c>.</param>
    /// <param name="name">The name the operator states.</param>
    /// <returns><see langword="true"/> when the name needs no entry in a resource dictionary.</returns>
    private static bool IsFormatDefined(string category, string name) =>
        category == "ColorSpace" && DeviceSpaces.Contains(name);

    /// <summary>Determines whether the resources that apply to a content stream define a name.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="resources">The resources that apply to the content.</param>
    /// <param name="category">The resource category, such as <c>Font</c> or <c>XObject</c>.</param>
    /// <param name="name">The name the operator states.</param>
    /// <returns><see langword="true"/> when the name is defined.</returns>
    /// <remarks>
    /// A pattern colour space selected by <c>cs</c> or <c>CS</c> is described in the pattern dictionary
    /// rather than in the colour space one.
    /// </remarks>
    private static bool IsDefinedIn(PdfFileReader reader, PdfDictionary? resources, string category, string name) =>
        reader.ResolveDictionary(resources?.Get(category))?.Get(name) is not null
        || (category == "ColorSpace" && reader.ResolveDictionary(resources?.Get("Pattern"))?.Get(name) is not null);

    /// <summary>Checks a form XObject a content stream paints.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="resources">The resources of the content that paints it.</param>
    /// <param name="name">The name the content paints.</param>
    /// <param name="where">The description of the content, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <remarks>
    /// ISO 19005-2 6.2.9.1-1 and part 1's 6.2.5-1 forbid a form whose dictionary states <c>/Subtype2 /PS</c> or
    /// <c>/PS</c>. The reference validator reads the rule of the XObject the content actually paints: its part 1
    /// corpus carries the same form unpainted in the resources of a conforming file (6-2-5-t02-pass-a) and
    /// painted in the failing one, so the check follows the <c>Do</c> operator rather than the resource
    /// dictionary.
    /// </remarks>
    private static void CheckPaintedObject(
        PdfFileReader reader,
        PdfDictionary? resources,
        string name,
        string where,
        PdfAProfile profile,
        List<string> unsatisfied)
    {
        if (reader.ResolveDictionary(resources?.Get("XObject"))?.Get(name) is not { } value
            || reader.Resolve(value) is not PdfStream stream
            || !string.Equals(stream.Dictionary.GetName("Subtype"), "Form", StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals(stream.Dictionary.GetName("Subtype2"), "PS", StringComparison.Ordinal)
            || stream.Dictionary.Get("PS") is not null)
        {
            unsatisfied.Add(
                $"the form XObject '{name}' painted by {where} is a PostScript form XObject, which {PdfAProfileRules.Name(profile)} forbids.");
        }
    }

    /// <summary>Checks the rendering intent an image or an inline image states.</summary>
    /// <param name="image">The image dictionary.</param>
    /// <param name="where">The description of the image, used in the report.</param>
    /// <param name="profileName">The profile, as its name is written.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <remarks>
    /// ISO 19005-1 6.2.9-1 and ISO 19005-2 6.2.6-1 allow the four intents ISO 32000-1 names and no other; the
    /// corpus states an image whose <c>/Intent</c> is <c>Custom</c>, which is not one of them.
    /// </remarks>
    internal static void CheckImageIntent(PdfDictionary image, string where, string profileName, List<string> unsatisfied)
    {
        if (image.GetName("Intent") is { } intent && !RenderingIntents.Contains(intent))
        {
            unsatisfied.Add(
                $"{where} states the rendering intent '{intent}', which {profileName} does not allow; ISO 19005 allows RelativeColorimetric, AbsoluteColorimetric, Perceptual and Saturation.");
        }
    }

    /// <summary>The filters an inline image may name: ISO 32000-1 Table 6, long and abbreviated.</summary>
    private static readonly HashSet<string> InlineFilters = new(StringComparer.Ordinal)
    {
        "ASCIIHexDecode", "ASCII85Decode", "FlateDecode", "RunLengthDecode", "CCITTFaxDecode", "DCTDecode",
        "AHx", "A85", "Fl", "RL", "CCF", "DCT",
    };

    /// <summary>Reads the filter names of an inline image, which may be one name or an array of them.</summary>
    /// <param name="value">The <c>/F</c> or <c>/Filter</c> entry, or <see langword="null"/>.</param>
    /// <returns>The names, in the order the dictionary states them.</returns>
    private static IEnumerable<string> InlineFiltersOf(PdfObject? value) => value switch
    {
        PdfName name => [name.Value],
        PdfArray array => array.Items.OfType<PdfName>().Select(item => item.Value),
        _ => [],
    };

    private static void CheckType3GlyphProcedures(
        PdfFileReader reader,
        PdfDictionary resources,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied)
    {
        if (reader.ResolveDictionary(resources.Get("Font")) is not { } fonts)
        {
            return;
        }

        foreach (var entry in fonts.Entries)
        {
            if (reader.ResolveDictionary(entry.Value) is not { } font
                || !string.Equals(font.GetName("Subtype"), "Type3", StringComparison.Ordinal)
                || reader.ResolveDictionary(font.Get("CharProcs")) is not { } procedures)
            {
                continue;
            }

            // ISO 32000-1 9.6.5: a Type 3 glyph procedure uses the resources of its font — and the reference
            // validator reads a /Resources the procedure stream itself states — and inherits nothing from the
            // page. The corpus carries the pair: 6-2-2-t02-pass-e states /Resources on the CharProc streams
            // where -fail-a states none, and both pages define the /CS0 the procedure names.
            var fontResources = reader.ResolveDictionary(font.Get("Resources"));

            foreach (var procedure in procedures.Entries)
            {
                if (reader.Resolve(procedure.Value) is not PdfStream stream)
                {
                    continue;
                }

                byte[] data;

                try
                {
                    data = PdfFilters.Decode(stream, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
                }
                catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException)
                {
                    continue;
                }

                var procedureResources = reader.ResolveDictionary(stream.Dictionary.Get("Resources")) ?? fontResources;
                var numbersOutOfBounds = false;
                var usedFamilies = Families.None;

                foreach (var operation in PdfContentScanner.Scan(data, reader.SourceName))
                {
                    if (!Operators.Contains(operation.Operator) && !Literals.Contains(operation.Operator))
                    {
                        unsatisfied.Add(
                            $"the Type3 glyph procedure '{procedure.Key}' of font '{entry.Key}' used by {where} uses the operator '{operation.Operator}', which ISO 32000 does not define; {PdfAProfileRules.Name(profile)} forbids it.");

                        continue;
                    }

                    numbersOutOfBounds |= operation.Numbers.Any(number => PdfASyntaxChecks.IsOutsideNumberBounds(number, profile));

                    usedFamilies |= operation.Operator switch
                    {
                        "rg" or "RG" => Families.Rgb,
                        "k" or "K" => Families.Cmyk,
                        _ => Families.None,
                    };

                    if (NamedResources.TryGetValue(operation.Operator, out var category) && operation.Names.Count > 0)
                    {
                        var named = operation.Names[^1];

                        if (!IsFormatDefined(category, named) && !IsDefinedIn(reader, procedureResources, category, named))
                        {
                            unsatisfied.Add(
                                $"the Type3 glyph procedure '{procedure.Key}' of font '{entry.Key}' used by {where} names the resource '{named}' ({category}), which neither its own /Resources nor the font's define, and {PdfAProfileRules.Name(profile)} requires every named resource to be described there — a Type 3 glyph procedure inherits no resources from the page.");
                        }
                    }
                }

                if (numbersOutOfBounds)
                {
                    unsatisfied.Add(
                        $"the Type3 glyph procedure '{procedure.Key}' of font '{entry.Key}' used by {where} {PdfASyntaxChecks.ContentNumberMessage(profile)}.");
                }

                // The device spaces a glyph procedure paints in are judged as a page's content is: the corpus
                // carries the rule broken inside a CharProc alone (6-2-4-3-t01-fail-h, -t02-fail-g).
                Report(
                    usedFamilies,
                    procedureResources,
                    $"the Type3 glyph procedure '{procedure.Key}' of font '{entry.Key}' used by {where}",
                    profile,
                    intentComponents,
                    unsatisfied,
                    reader);
            }
        }
    }

    /// <summary>Reports the device spaces a stream painted in that the output intent and the resources do not cover.</summary>
    /// <param name="used">The device spaces the stream painted in.</param>
    /// <param name="resources">The resources that apply to the stream.</param>
    /// <param name="where">The description of the stream, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="intentComponents">The number of components of the intent the result would state.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <param name="reader">The source document.</param>
    /// <remarks>
    /// A device space the result's own output intent does not cover is refused, because the file the writer
    /// produces would state an intent that says nothing about the colours the page paints. A device gray is
    /// not judged: the reference validator reads 6.2.4.3-4 as satisfied by any output intent at all, and the
    /// result always states one.
    /// </remarks>
    private static void Report(
        Families used,
        PdfDictionary? resources,
        string where,
        PdfAProfile profile,
        int intentComponents,
        List<string> unsatisfied,
        PdfFileReader reader)
    {
        var defaults = reader.ResolveDictionary(resources?.Get("ColorSpace"));

        if (used.HasFlag(Families.Cmyk) && intentComponents != 4 && defaults?.ContainsKey("DefaultCMYK") != true)
        {
            unsatisfied.Add(
                $"{where} paints in DeviceCMYK, which {PdfAProfileRules.Name(profile)} allows only with a CMYK output intent or a DefaultCMYK colour space; the output intent of the result has {intentComponents} colour components. Supply a CMYK output intent, or convert the colours.");
        }

        if (used.HasFlag(Families.Rgb) && intentComponents != 3 && defaults?.ContainsKey("DefaultRGB") != true)
        {
            unsatisfied.Add(
                $"{where} paints in DeviceRGB, which {PdfAProfileRules.Name(profile)} allows only with an RGB output intent or a DefaultRGB colour space; the output intent of the result has {intentComponents} colour components.");
        }
    }

    private static Families FamiliesOfName(PdfFileReader reader, string name, PdfDictionary? colourSpaces) => name switch
    {
        "DeviceRGB" or "RGB" => Families.Rgb,
        "DeviceCMYK" or "CMYK" => Families.Cmyk,
        "DeviceGray" or "G" or "Pattern" => Families.None,
        _ => colourSpaces?.Get(name) is { } entry ? FamiliesOf(reader, entry, resources: null) : Families.None,
    };

    /// <summary>Names the device spaces a colour space value is, or is built on.</summary>
    private static Families FamiliesOf(PdfFileReader reader, PdfObject? value, PdfDictionary? resources)
    {
        switch (reader.Resolve(value))
        {
            case PdfName name:
                return FamiliesOfName(reader, name.Value, reader.ResolveDictionary(resources?.Get("ColorSpace")));

            case PdfArray { Items.Count: > 1 } array when reader.Resolve(array.Items[0]) is PdfName { Value: "Indexed" or "I" }:
                return FamiliesOf(reader, array.Items[1], resources);

            // A Separation or DeviceN space is painted through its alternate when the colorant is not available,
            // and the reference validator counts the alternate as a use of that device space.
            case PdfArray { Items.Count: > 2 } array when reader.Resolve(array.Items[0]) is PdfName { Value: "Separation" or "DeviceN" }:
                return FamiliesOf(reader, array.Items[2], resources) | ColorantFamilies(reader, array, resources);

            default:
                return Families.None;
        }
    }

    /// <summary>Names the device spaces the Separation colorants of a DeviceN space are built on.</summary>
    private static Families ColorantFamilies(PdfFileReader reader, PdfArray deviceN, PdfDictionary? resources)
    {
        // The attributes dictionary is the fifth element; its /Colorants map each name to a Separation array.
        if (deviceN.Items.Count < 5
            || reader.ResolveDictionary(reader.ResolveDictionary(deviceN.Items[4])?.Get("Colorants")) is not { } colorants)
        {
            return Families.None;
        }

        var families = Families.None;

        foreach (var entry in colorants.Entries)
        {
            families |= FamiliesOf(reader, entry.Value, resources);
        }

        return families;
    }

    private static bool TryRead(PdfFileReader reader, PdfObject? value, out byte[] data)
    {
        data = [];

        try
        {
            switch (reader.Resolve(value))
            {
                case PdfStream stream:
                    data = PdfFilters.Decode(stream, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
                    return true;

                case PdfArray array:
                    using (var joined = new MemoryStream())
                    {
                        foreach (var item in array.Items)
                        {
                            if (reader.Resolve(item) is PdfStream part)
                            {
                                joined.Write(PdfFilters.Decode(part, reader.SourceName, reader.Options.MaxDecodedStreamBytes));
                                joined.WriteByte((byte)'\n');
                            }
                        }

                        data = joined.ToArray();
                    }

                    return true;

                default:
                    return false;
            }
        }
        catch (PdfSourceFormatException)
        {
            return false;
        }
        catch (PdfUnsupportedFeatureException)
        {
            return false;
        }
    }
}
