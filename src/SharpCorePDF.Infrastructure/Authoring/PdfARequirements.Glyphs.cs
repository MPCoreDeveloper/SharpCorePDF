using SharpCorePDF.Domain.Exceptions;
using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Infrastructure.Authoring;

// The font-program rules: the glyphs a document paints, judged against the embedded program.
internal static partial class PdfARequirements
{
    /// <summary>The codes one font dictionary is asked to paint, and which of them are visible.</summary>
    private sealed class FontUse
    {
        /// <summary>Gets the codes any text-showing operator states for the font.</summary>
        public HashSet<int> Any { get; } = [];

        /// <summary>Gets the codes a text-showing operator states outside rendering mode 3.</summary>
        public HashSet<int> Rendered { get; } = [];

        /// <summary>Gets or sets the reader's model of the font, which carries the widths and the encoding.</summary>
        public PdfFont? Font { get; set; }
    }

    /// <summary>Checks the glyphs a document paints through an embedded program against that program.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <remarks>
    /// Three clauses share one walk of the text-showing operators. Part 2's 6.2.11.5-1 asks the widths the font
    /// dictionary states and the widths of the embedded program to agree within one thousandth of an em;
    /// 6.2.11.8-1 forbids a text-showing operator to reach <c>.notdef</c>; and 6.2.11.4.1-2 asks the program to
    /// carry every glyph that is painted. A glyph painted in text rendering mode 3 is invisible, and the two
    /// clauses about the glyph itself exempt it — the <c>.notdef</c> clause does not. Parts 1 and 4 state the
    /// same three rules as 6.3.6-1, 6.2.10.5-1 and 6.2.10.4.1-2.
    /// </remarks>
    public static void CheckGlyphs(PdfFileReader reader, PdfAProfile profile, List<string> unsatisfied)
    {
        var used = new Dictionary<PdfDictionary, FontUse>(ReferenceEqualityComparer.Instance);
        var pages = reader.Pages;

        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            var resources = reader.ResolveDictionary(page.Dictionary.Get("Resources"))
                ?? reader.ResolveDictionary(page.Inherited.Get("Resources"));

            CollectGlyphs(reader, page.Dictionary.Get("Contents"), resources, used, depth: 0, visited: []);
        }

        foreach (var entry in used)
        {
            CheckUsedFont(reader, entry.Key, entry.Value, profile, unsatisfied);
        }
    }

    /// <summary>Walks one content stream and the forms it paints, collecting the codes each font is asked for.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="contents">The content stream, or the array of streams.</param>
    /// <param name="resources">The resources that apply to that content.</param>
    /// <param name="used">The codes collected so far, by font dictionary.</param>
    /// <param name="depth">How deep the walk is into form XObjects.</param>
    /// <param name="visited">The form XObjects already walked.</param>
    private static void CollectGlyphs(
        PdfFileReader reader,
        PdfObject? contents,
        PdfDictionary? resources,
        Dictionary<PdfDictionary, FontUse> used,
        int depth,
        HashSet<long> visited)
    {
        if (depth > MaxFormDepth || !TryReadContent(reader, contents, out var data))
        {
            return;
        }

        var fonts = PdfFontDecoder.Load(reader, resources);
        var dictionaries = reader.ResolveDictionary(resources?.Get("Font"));
        var currentFont = (PdfFont?)null;
        var currentDictionary = (PdfDictionary?)null;
        var renderMode = 0;
        var saved = new Stack<(PdfFont? Font, PdfDictionary? Dictionary, int Mode)>();

        foreach (var operation in PdfTextScanner.Scan(data))
        {
            switch (operation.Operator)
            {
                case "q":
                    saved.Push((currentFont, currentDictionary, renderMode));
                    break;

                case "Q" when saved.Count > 0:
                    (currentFont, currentDictionary, renderMode) = saved.Pop();
                    break;

                case "Tf" when operation.Names.Count > 0:
                    currentFont = fonts.GetValueOrDefault(operation.Names[0]);
                    currentDictionary = reader.ResolveDictionary(dictionaries?.Get(operation.Names[0]));
                    break;

                case "Tr" when operation.Numbers.Count > 0:
                    renderMode = (int)Math.Round(operation.Numbers[0]);
                    break;

                case "Tj" or "'" or "\"" when operation.Strings.Count > 0:
                    AddUsed(used, currentFont, currentDictionary, operation.Strings[0], renderMode);
                    break;

                case "TJ" when operation.Items is not null:
                    foreach (var item in operation.Items.Where(item => item.Kind == TjItemKind.String))
                    {
                        AddUsed(used, currentFont, currentDictionary, item.Bytes, renderMode);
                    }

                    break;

                case "Do" when operation.Names.Count > 0:
                    CollectForm(reader, resources, operation.Names[0], used, depth, visited);
                    break;
            }
        }
    }

    /// <summary>Walks a form XObject a content stream paints.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="resources">The resources of the content that paints it.</param>
    /// <param name="name">The name the content paints.</param>
    /// <param name="used">The codes collected so far.</param>
    /// <param name="depth">How deep the walk is.</param>
    /// <param name="visited">The form XObjects already walked.</param>
    private static void CollectForm(
        PdfFileReader reader,
        PdfDictionary? resources,
        string name,
        Dictionary<PdfDictionary, FontUse> used,
        int depth,
        HashSet<long> visited)
    {
        if (reader.ResolveDictionary(resources?.Get("XObject"))?.Get(name) is not { } value
            || reader.Resolve(value) is not PdfStream form
            || !string.Equals(form.Dictionary.GetName("Subtype"), "Form", StringComparison.Ordinal)
            || (value is PdfReference reference && !visited.Add(reference.ObjectNumber)))
        {
            return;
        }

        CollectGlyphs(
            reader,
            form,
            reader.ResolveDictionary(form.Dictionary.Get("Resources")) ?? resources,
            used,
            depth + 1,
            visited);
    }

    /// <summary>Records the codes one shown string states for the font in force.</summary>
    /// <param name="used">The codes collected so far.</param>
    /// <param name="font">The reader's model of the font, or <see langword="null"/> when the name resolved to none.</param>
    /// <param name="dictionary">The font dictionary, or <see langword="null"/>.</param>
    /// <param name="bytes">The string operand.</param>
    /// <param name="renderMode">The text rendering mode in force.</param>
    private static void AddUsed(
        Dictionary<PdfDictionary, FontUse> used,
        PdfFont? font,
        PdfDictionary? dictionary,
        ReadOnlyMemory<byte> bytes,
        int renderMode)
    {
        if (font is null || dictionary is null)
        {
            return;
        }

        if (!used.TryGetValue(dictionary, out var use))
        {
            use = new FontUse();
            used[dictionary] = use;
        }

        use.Font ??= font;

        var span = bytes.Span;
        var offset = 0;

        while (offset < span.Length)
        {
            font.TryDecodeGlyph(span, offset, out _, out var consumed, out _);

            if (consumed <= 0)
            {
                return;
            }

            var code = 0;

            for (var index = 0; index < consumed; index++)
            {
                code = (code << 8) | span[offset + index];
            }

            use.Any.Add(code);

            if (renderMode != 3)
            {
                use.Rendered.Add(code);
            }

            offset += consumed;
        }
    }

    /// <summary>Judges the codes one font dictionary is asked to paint against its embedded program.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The font dictionary.</param>
    /// <param name="use">The codes collected for it.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    private static void CheckUsedFont(
        PdfFileReader reader,
        PdfDictionary font,
        FontUse use,
        PdfAProfile profile,
        List<string> unsatisfied)
    {
        var name = font.GetName("BaseFont") ?? "(unnamed)";
        var profileName = PdfAProfileRules.Name(profile);
        var composite = string.Equals(font.GetName("Subtype"), "Type0", StringComparison.Ordinal);

        if (!composite && !string.Equals(font.GetName("Subtype"), "TrueType", StringComparison.Ordinal))
        {
            return;
        }

        var notdef = new SortedSet<int>();
        var missing = new SortedSet<int>();
        var widths = new SortedSet<int>();

        // 6.2.11.8-1 states its clause over the glyph name, which a simple font's encoding states without
        // the program: a code the encoding names ".notdef" is the reference the clause forbids whatever the
        // program's character map would have made of the name.
        if (!composite && GlyphNames(reader, font) is { } glyphNames)
        {
            foreach (var code in use.Any.Where(code => code >= 0 && code < glyphNames.Length
                && string.Equals(glyphNames[code], ".notdef", StringComparison.Ordinal)))
            {
                notdef.Add(code);
            }
        }

        if (Program(reader, font) is { } program)
        {
            foreach (var code in use.Any)
            {
                if (GlyphOf(reader, font, use, program, code, composite, out var any) && any == 0)
                {
                    notdef.Add(code);
                }
            }

            foreach (var code in use.Rendered)
            {
                if (!GlyphOf(reader, font, use, program, code, composite, out var glyph) || glyph == 0)
                {
                    continue;
                }

                if (glyph >= program.GlyphCount)
                {
                    missing.Add(code);
                    continue;
                }

                if (DictionaryWidth(reader, font, code, composite) is { } stated
                    && Math.Abs(WidthOf(program, glyph) - stated) > 1d)
                {
                    widths.Add(code);
                }
            }
        }

        Report(unsatisfied, notdef, "a text-showing operator reaches the .notdef glyph", name, profileName);
        Report(unsatisfied, missing, "states a code the embedded program carries no glyph for", name, profileName);
        Report(unsatisfied, widths, "states a glyph width the embedded program does not agree with", name, profileName);
    }

    /// <summary>Reports the first offending code of one kind, and how many follow it.</summary>
    /// <param name="unsatisfied">The list that receives the requirement.</param>
    /// <param name="codes">The offending codes.</param>
    /// <param name="condition">The clause, as a phrase.</param>
    /// <param name="name">The name of the font.</param>
    /// <param name="profileName">The profile, as its name is written.</param>
    private static void Report(List<string> unsatisfied, SortedSet<int> codes, string condition, string name, string profileName)
    {
        if (codes.Count > 0)
        {
            unsatisfied.Add(
                $"the font '{name}' {condition} at code {codes.Min} ({codes.Count} code(s) in all), which {profileName} forbids.");
        }
    }

    /// <summary>Reads the glyph names a simple font's encoding gives its codes, <c>/Differences</c> included.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The font dictionary.</param>
    /// <returns>The table of names, or <see langword="null"/> when the encoding is not one this library reads.</returns>
    /// <remarks>
    /// The reader's own model of a font keeps the character each code writes, which is what text placement
    /// needs and what the <c>.notdef</c> clause cannot be asked of: the name is the thing the clause names.
    /// </remarks>
    private static string?[]? GlyphNames(PdfFileReader reader, PdfDictionary font)
    {
        switch (reader.Resolve(font.Get("Encoding")))
        {
            case null:
                return PdfGlyphEncodings.TryGetBaseEncoding(null, out var fallback) ? fallback : null;

            case PdfName name:
                return PdfGlyphEncodings.TryGetBaseEncoding(name.Value, out var stated) ? stated : null;

            case PdfDictionary dictionary:
                if (!PdfGlyphEncodings.TryGetBaseEncoding(dictionary.GetName("BaseEncoding"), out var baseTable))
                {
                    return null;
                }

                var table = baseTable.ToArray();
                ApplyGlyphNames(reader, reader.ResolveArray(dictionary.Get("Differences")), table);
                return table;

            default:
                return null;
        }
    }

    /// <summary>Applies a <c>/Differences</c> array to a table of glyph names.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="differences">The array, which alternates code numbers and glyph names.</param>
    /// <param name="table">The table the names replace entries in.</param>
    private static void ApplyGlyphNames(PdfFileReader reader, PdfArray? differences, string?[] table)
    {
        if (differences is null)
        {
            return;
        }

        var code = 0;

        foreach (var item in differences.Items)
        {
            switch (reader.Resolve(item))
            {
                case PdfInteger number:
                    code = (int)number.Value;
                    break;

                case PdfName name:
                    if (code >= 0 && code < table.Length)
                    {
                        table[code] = name.Value;
                    }

                    code++;
                    break;
            }
        }
    }

    /// <summary>Reads the TrueType program a font embeds, or <see langword="null"/> when it embeds none this library reads.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The font dictionary.</param>
    /// <returns>The program, or <see langword="null"/>.</returns>
    private static TrueTypeFont? Program(PdfFileReader reader, PdfDictionary font)
    {
        if (PdfFontDescriptorLookup.Find(reader, font) is not { } descriptor
            || reader.Resolve(descriptor.Get("FontFile2")) is not PdfStream stream)
        {
            return null;
        }

        try
        {
            return TrueTypeFont.Parse(PdfFilters.Decode(stream, reader.SourceName, reader.Options.MaxDecodedStreamBytes));
        }
        catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Finds the glyph one code paints, or <see langword="false"/> when the code cannot be mapped.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The font dictionary.</param>
    /// <param name="use">The codes collected for the font, which carry the encoding table.</param>
    /// <param name="program">The embedded program.</param>
    /// <param name="code">The code.</param>
    /// <param name="composite">Whether the font is a composite one.</param>
    /// <param name="glyph">The glyph the code maps to.</param>
    /// <returns><see langword="true"/> when a glyph was found.</returns>
    private static bool GlyphOf(
        PdfFileReader reader,
        PdfDictionary font,
        FontUse use,
        TrueTypeFont program,
        int code,
        bool composite,
        out ushort glyph)
    {
        glyph = 0;

        if (composite)
        {
            return CompositeGlyph(reader, font, code, out glyph);
        }

        // A simple font's code names a glyph through its encoding; the name is what the program's character
        // map is asked for. A code the encoding leaves unmapped is one the rule cannot judge.
        if (use.Font?.Encoding is not { } encoding || code < 0 || code >= encoding.Length)
        {
            return false;
        }

        if (encoding[code] is not { } name)
        {
            return false;
        }

        return PdfGlyphEncodings.FromGlyphName(name) is { } character
            && program.TryGetMappedGlyph(character, out glyph);
    }

    /// <summary>Finds the glyph a composite font's code paints.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The Type0 font dictionary.</param>
    /// <param name="code">The code, which is a CID under the identity encodings this reads.</param>
    /// <param name="glyph">The glyph.</param>
    /// <returns><see langword="true"/> when a glyph was found.</returns>
    private static bool CompositeGlyph(PdfFileReader reader, PdfDictionary font, int code, out ushort glyph)
    {
        glyph = 0;

        // The map is absent (identity by default), the name Identity, or a stream of two-byte glyph numbers.
        // Only the identity encodings are read: under any other CMap a code is not a CID, and guessing one
        // would judge a code the font never meant.
        if (code > ushort.MaxValue
            || reader.Resolve(font.Get("Encoding")) is not PdfName { Value: "Identity-H" or "Identity-V" }
            || reader.ResolveArray(font.Get("DescendantFonts"))?.Items is not [var descendant, ..]
            || reader.ResolveDictionary(descendant) is not { } cidFont)
        {
            return false;
        }

        switch (cidFont.Get("CIDToGIDMap") is { } map ? reader.Resolve(map) : null)
        {
            case null or PdfName { Value: "Identity" }:
                glyph = (ushort)code;
                return true;

            case PdfStream stream:
                byte[] data;

                try
                {
                    data = PdfFilters.Decode(stream, reader.SourceName, reader.Options.MaxDecodedStreamBytes);
                }
                catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException or NotSupportedException or ArgumentException)
                {
                    return false;
                }

                if ((code * 2) + 2 > data.Length)
                {
                    return false;
                }

                glyph = (ushort)((data[code * 2] << 8) | data[(code * 2) + 1]);
                return true;

            default:
                return false;
        }
    }

    /// <summary>Reads the width the font dictionary states for one code, in thousandths of an em.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="font">The font dictionary.</param>
    /// <param name="code">The code.</param>
    /// <param name="composite">Whether the font is a composite one.</param>
    /// <returns>The width, or <see langword="null"/> when the dictionary states none for that code.</returns>
    private static double? DictionaryWidth(PdfFileReader reader, PdfDictionary font, int code, bool composite)
    {
        if (!composite)
        {
            return font.GetInteger("FirstChar") is { } first && reader.ResolveArray(font.Get("Widths")) is { } widths
                && code - first is >= 0 and var offset && offset < widths.Items.Count
                ? ReadNumber(reader.Resolve(widths.Items[(int)offset]))
                : null;
        }

        if (reader.ResolveArray(font.Get("DescendantFonts"))?.Items is not [var descendant, ..]
            || reader.ResolveDictionary(descendant) is not { } cidFont
            || reader.ResolveArray(cidFont.Get("W")) is not { } entries)
        {
            return null;
        }

        for (var index = 0; index + 1 < entries.Items.Count;)
        {
            if (ReadNumber(reader.Resolve(entries.Items[index])) is not { } first)
            {
                return null;
            }

            if (reader.Resolve(entries.Items[index + 1]) is PdfArray list)
            {
                var offset = code - (int)first;

                if (offset >= 0 && offset < list.Items.Count)
                {
                    return ReadNumber(reader.Resolve(list.Items[offset]));
                }

                index += 2;
                continue;
            }

            if (index + 2 < entries.Items.Count
                && ReadNumber(reader.Resolve(entries.Items[index + 1])) is { } last
                && code >= (int)first && code <= (int)last)
            {
                return ReadNumber(reader.Resolve(entries.Items[index + 2]));
            }

            index += 3;
        }

        return null;
    }

    /// <summary>Reads one glyph's advance from the program in thousandths of an em.</summary>
    /// <param name="program">The embedded program.</param>
    /// <param name="glyph">The glyph.</param>
    /// <returns>The advance.</returns>
    private static double WidthOf(TrueTypeFont program, ushort glyph) =>
        program.UnitsPerEm <= 0 ? 0d : program.GetAdvanceWidth(glyph) * 1000d / program.UnitsPerEm;

    /// <summary>Reads the bytes of a content stream, or of an array of them joined.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="contents">The content stream, or the array of streams.</param>
    /// <param name="data">The bytes.</param>
    /// <returns><see langword="true"/> when bytes were read.</returns>
    private static bool TryReadContent(PdfFileReader reader, PdfObject? contents, out byte[] data)
    {
        data = [];

        try
        {
            switch (reader.Resolve(contents))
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
                                joined.WriteByte((byte)' ');
                            }
                        }

                        data = joined.ToArray();
                        return data.Length > 0;
                    }

                default:
                    return false;
            }
        }
        catch (Exception exception) when (exception is PdfSourceFormatException or PdfUnsupportedFeatureException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}