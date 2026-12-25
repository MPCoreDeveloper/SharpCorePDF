using System.Buffers.Binary;
using System.Text;
using SharpCorePDF.Domain.ReadModels;
using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure;
using SharpCorePDF.Infrastructure.Authoring;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Tests;

/// <summary>
/// Tests of what the archival conversion does about the rules of ISO 19005 that live in annotations, actions,
/// forms and content streams: what it sets right, what it removes, and what it refuses.
/// </summary>
/// <remarks>
/// Each test builds the smallest document that carries one feature and converts it for PDF/A-2b, so what is
/// asserted is the conversion's answer and the bytes it wrote, not what a validator makes of them.
/// <c>docs/validation.md</c> records the measurement against the veraPDF corpus, which is the other half of the
/// evidence: these tests pin each behaviour, and the corpus says how far the behaviours reach.
/// </remarks>
public sealed class PdfAArchivalChecksTests
{
    private static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>An annotation with no flags prints as well as it shows once the profile's Print bit is set.</summary>
    [Fact]
    public async Task Sets_the_print_flag_of_an_annotation_that_states_none()
    {
        var (result, output) = await ConvertAsync(Annotated("/Subtype /Square /Rect [10 10 50 50]"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
        Assert.Equal(4, FlagsOf(output));
        Assert.Contains(result.Warnings, warning => warning.Kind == PdfWarningKind.PdfAFeatureRepaired);
    }

    /// <summary>Flags the source already states are kept and the Print bit is added to them.</summary>
    [Fact]
    public async Task Adds_the_print_bit_to_flags_that_state_other_bits()
    {
        var (result, output) = await ConvertAsync(Annotated("/Subtype /Square /Rect [10 10 50 50] /F 8"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten);
        Assert.Equal(12, FlagsOf(output));
    }

    /// <summary>An annotation that already prints is left exactly as it is, and nothing is reported about it.</summary>
    [Fact]
    public async Task Leaves_the_flags_of_an_annotation_that_already_prints()
    {
        var (result, output) = await ConvertAsync(Annotated("/Subtype /Square /Rect [10 10 50 50] /F 4"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten);
        Assert.Equal(4, FlagsOf(output));
        Assert.DoesNotContain(result.Warnings, warning => warning.Kind == PdfWarningKind.PdfAFeatureRepaired);
    }

    /// <summary>A flag that hides the annotation is refused: clearing it would show what nobody saw.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(32)]
    public async Task Refuses_an_annotation_that_its_flags_hide(int flags)
    {
        var (result, _) = await ConvertAsync(Annotated($"/Subtype /Square /Rect [10 10 50 50] /F {flags + 4}"), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("hidden by its flags", StringComparison.Ordinal));
    }

    /// <summary>A popup is exempt from the flags in parts 2 to 4, and a Link carries none of the appearance a square does.</summary>
    [Fact]
    public async Task Does_not_ask_a_popup_for_flags_in_part_two()
    {
        var (result, output) = await ConvertAsync(Annotated("/Subtype /Popup /Rect [10 10 50 50]"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten);
        Assert.Null(AnnotationOf(output).Get("F"));
    }

    /// <summary>The types the profile does not list â€” here a movie â€” are refused.</summary>
    [Fact]
    public async Task Refuses_an_annotation_of_a_type_the_profile_does_not_permit()
    {
        var (result, _) = await ConvertAsync(Annotated("/Subtype /Movie /Rect [10 10 50 50] /F 4"), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("does not permit", StringComparison.Ordinal));
    }

    /// <summary>The first part lists fewer types than the second: a polygon is permitted by one and not the other.</summary>
    [Fact]
    public void Lists_the_annotation_types_of_each_part_as_the_reference_validator_does()
    {
        Assert.True(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA2B, "Polygon"));
        Assert.False(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA1B, "Polygon"));
        Assert.True(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA2B, "FileAttachment"));
        Assert.False(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA4, "FileAttachment"));
        Assert.False(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA2B, "3D"));
        Assert.False(PdfAAnnotationRules.PermitsType(PdfAProfile.PdfA2B, "NotAType"));
    }

    /// <summary>Part 1 asks a popup for flags too; the later parts do not.</summary>
    [Fact]
    public void Asks_a_popup_for_flags_only_in_part_one()
    {
        Assert.True(PdfAAnnotationRules.RequiresFlags(PdfAProfile.PdfA1B, "Popup"));
        Assert.False(PdfAAnnotationRules.RequiresFlags(PdfAProfile.PdfA2B, "Popup"));
        Assert.True(PdfAAnnotationRules.RequiresFlags(PdfAProfile.PdfA2B, "Square"));
    }

    /// <summary>A widget carries no action in an archival document, and the copy does not.</summary>
    [Fact]
    public async Task Removes_the_action_of_a_widget()
    {
        // A text field's widget, not a button's: a button must state one appearance per state (6.3.3-3), which a
        // single appearance stream is not, and this test is about the action the widget may not carry.
        const string Widget = "/Subtype /Widget /FT /Tx /T (ok) /Rect [10 10 50 50] /F 4 /A << /S /URI /URI (https://example.org) >>";

        var (result, output) = await ConvertAsync(Annotated(Widget, catalogExtra: "/AcroForm << /Fields [5 0 R] >>"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
        Assert.Null(AnnotationOf(output).Get("A"));
        Assert.Contains(result.Warnings, warning => warning.Kind == PdfWarningKind.PdfAFeatureRemoved
            && warning.Message.Contains("widget", StringComparison.Ordinal));
    }

    /// <summary>The XFA form of a document is not carried into the archival copy.</summary>
    [Fact]
    public async Task Drops_the_xfa_form()
    {
        var (result, output) = await ConvertAsync(
            Annotated("/Subtype /Square /Rect [10 10 50 50] /F 4", catalogExtra: "/AcroForm << /Fields [] /XFA [(template) 6 0 R] >>"),
            PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
        Assert.False(Open(output).ResolveDictionary(Open(output).Catalog!.Get("AcroForm"))!.ContainsKey("XFA"));
        Assert.Contains(result.Warnings, warning => warning.Kind == PdfWarningKind.PdfAFeatureRemoved
            && warning.Message.Contains("XFA", StringComparison.Ordinal));
    }

    /// <summary>A forbidden action is as often the second link of a chain as the first; the chain is followed.</summary>
    [Fact]
    public async Task Refuses_a_forbidden_action_that_an_allowed_one_names_in_next()
    {
        const string Link = "/Subtype /Link /Rect [10 10 50 50] /F 4 /A << /S /URI /URI (https://example.org) /Next << /S /Launch /F (x.exe) >> >>";

        var (result, _) = await ConvertAsync(Annotated(Link), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("'Launch'", StringComparison.Ordinal));
    }

    /// <summary>The action of a bookmark is looked at too.</summary>
    [Fact]
    public async Task Refuses_a_forbidden_action_on_a_bookmark()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        builder.AddStream(string.Empty, "0 0 m 1 1 l S"u8.ToArray());
        builder.Add("<< /Type /Outlines /First 6 0 R /Last 6 0 R /Count 1 >>");
        builder.Add("<< /Title (go) /Parent 5 0 R /A << /S /Launch /F (x.exe) >> >>");
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R /Outlines 5 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("a bookmark", StringComparison.Ordinal));
    }

    /// <summary>A named action outside the four the profiles allow is refused, and one of the four is not.</summary>
    [Theory]
    [InlineData("Print", false)]
    [InlineData("NextPage", true)]
    public async Task Refuses_a_named_action_other_than_the_four_standard_ones(string name, bool written)
    {
        var (result, _) = await ConvertAsync(
            Annotated($"/Subtype /Link /Rect [10 10 50 50] /F 4 /A << /S /Named /N /{name} >>"),
            PdfAProfile.PdfA2B);

        Assert.Equal(written, result.IsWritten);
    }

    /// <summary>The submission of a form is permitted by every part, which the analysis used to refuse.</summary>
    [Fact]
    public async Task Writes_a_document_whose_link_submits_a_form()
    {
        var (result, _) = await ConvertAsync(
            Annotated("/Subtype /Link /Rect [10 10 50 50] /F 4 /A << /S /SubmitForm /F (https://example.org/submit) >>"),
            PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
    }

    /// <summary>Content in DeviceCMYK under the writer's RGB output intent is refused: the two contradict.</summary>
    [Fact]
    public async Task Refuses_content_that_paints_in_devicecmyk_under_an_rgb_intent()
    {
        var (result, _) = await ConvertAsync(Plain("0 0 0 1 k 10 10 50 50 re f"), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("DeviceCMYK", StringComparison.Ordinal));
    }

    /// <summary>The same content is written when the caller supplies the CMYK intent it was prepared for.</summary>
    [Fact]
    public async Task Writes_content_in_devicecmyk_under_a_cmyk_intent_the_caller_supplies()
    {
        var options = Options() with { OutputIntent = CmykIntent() };

        var (result, output) = await ConvertAsync(Plain("0 0 0 1 k 10 10 50 50 re f"), PdfAProfile.PdfA2B, options);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
        Assert.Equal(4, IntentComponents(output));
    }

    /// <summary>
    /// The colour space a transparency group states counts as a use of it: a group in DeviceRGB breaks the rule under a
    /// CMYK output intent as a fill in DeviceRGB does, which the reference validator reports against the group.
    /// </summary>
    [Fact]
    public async Task Refuses_a_transparency_group_in_devicergb_under_a_cmyk_intent()
    {
        var options = Options() with { OutputIntent = CmykIntent() };
        var source = Plain("0 0 m 1 1 l S", pageExtra: "/Group << /S /Transparency /CS /DeviceRGB >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B, options);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("transparency group", StringComparison.Ordinal)
            && requirement.Contains("DeviceRGB", StringComparison.Ordinal));
    }

    /// <summary>A page's content may be an array of streams, read as one: the operator in the second one is still seen.</summary>
    [Fact]
    public async Task Reads_a_content_array_as_one_stream_and_finds_what_the_second_part_paints()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents [4 0 R 5 0 R] >>");
        builder.AddStream(string.Empty, "q"u8.ToArray());
        builder.AddStream(string.Empty, "0 0 0 1 k 10 10 50 50 re f Q"u8.ToArray());
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("DeviceCMYK", StringComparison.Ordinal));
    }

    /// <summary>A DefaultCMYK space the page defines says what DeviceCMYK means, so no matching intent is needed.</summary>
    [Fact]
    public async Task Writes_content_in_devicecmyk_when_the_page_defines_a_default_space()
    {
        var source = Plain(
            "0 0 0 1 k 10 10 50 50 re f",
            pageExtra: "/Resources << /ColorSpace << /DefaultCMYK [/ICCBased 5 0 R] >> >>",
            extra: ("/N 4", Encoding.Latin1.GetBytes("not read")));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
    }

    /// <summary>A Separation space counts through its alternate: it is painted in DeviceCMYK when its colorant is missing.</summary>
    [Fact]
    public async Task Refuses_a_separation_space_built_on_devicecmyk_under_an_rgb_intent()
    {
        var source = Plain(
            "/CS0 cs 1 scn 10 10 50 50 re f",
            pageExtra: "/Resources << /ColorSpace << /CS0 [/Separation /Spot /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 0 0 1] /N 1 >>] >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("DeviceCMYK", StringComparison.Ordinal));
    }

    /// <summary>
    /// A source that already states a usable output intent keeps it. Writing sRGB over a CMYK intent would leave
    /// content painted in CMYK under an intent that contradicts it.
    /// </summary>
    [Fact]
    public async Task Keeps_the_output_intent_a_source_already_states()
    {
        var profile = CmykIntent();
        var source = Plain(
            "0 0 0 1 k 10 10 50 50 re f",
            catalogExtra: "/OutputIntents [<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (CMYK source) /DestOutputProfile 5 0 R >>]",
            extra: ("/N 4", profile.IccProfile.ToArray()));

        var (result, output) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
        Assert.Equal(4, IntentComponents(output));
    }

    /// <summary>An operator ISO 32000 does not define is refused, wherever it stands.</summary>
    [Theory]
    [InlineData("1 2 foo")]
    [InlineData("BX 1 2 foo EX")]
    public async Task Refuses_content_that_uses_an_operator_nothing_defines(string content)
    {
        var (result, _) = await ConvertAsync(Plain(content), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("'foo'", StringComparison.Ordinal));
    }

    /// <summary>The operators of the specification, and the three literals a property list holds, are not refused.</summary>
    [Fact]
    public async Task Writes_content_that_uses_only_defined_operators()
    {
        var (result, _) = await ConvertAsync(
            Plain("q 1 0 0 rg 10 10 50 50 re f Q /Span <</MCID 0>> BDC EMC [1 2] 0 d 1 w 0 0 m 5 5 l S"),
            PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
    }

    /// <summary>The graphics-state keys the profiles forbid are refused, each by name.</summary>
    [Theory]
    [InlineData("/HTP 1 0 R", "halftone phase")]
    [InlineData("/TR 1 0 R", "transfer function")]
    [InlineData("/TR2 /Custom", "transfer function")]
    [InlineData("/BM /Weird", "blend mode")]
    public async Task Refuses_an_extended_graphics_state_the_profile_forbids(string entry, string named)
    {
        var source = Plain(
            "/GS0 gs 10 10 50 50 re f",
            pageExtra: $"/Resources << /ExtGState << /GS0 << /Type /ExtGState {entry} >> >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains(named, StringComparison.Ordinal));
    }

    /// <summary>A blend mode the specification names, in either spelling, is not refused.</summary>
    [Theory]
    [InlineData("/BM /Multiply")]
    [InlineData("/BM [/Multiply /Screen]")]
    public async Task Writes_an_extended_graphics_state_with_a_defined_blend_mode(string entry)
    {
        var source = Plain(
            "/GS0 gs 10 10 50 50 re f",
            pageExtra: $"/Resources << /ExtGState << /GS0 << /Type /ExtGState {entry} >> >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
    }

    /// <summary>A rendering intent the standard does not define is refused in content and in a graphics state.</summary>
    [Fact]
    public async Task Refuses_a_rendering_intent_iso_19005_does_not_allow()
    {
        var (content, _) = await ConvertAsync(Plain("/BogusIntent ri 10 10 50 50 re f"), PdfAProfile.PdfA2B);
        var source = Plain(
            "/GS0 gs 10 10 50 50 re f",
            pageExtra: "/Resources << /ExtGState << /GS0 << /Type /ExtGState /RI /BogusIntent >> >> >>");
        var (state, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(content.IsWritten);
        Assert.Contains(
            content.UnsatisfiedRequirements,
            requirement => requirement.Contains("rendering intent 'BogusIntent'", StringComparison.Ordinal));
        Assert.False(state.IsWritten);
        Assert.Contains(
            state.UnsatisfiedRequirements,
            requirement => requirement.Contains("rendering intent 'BogusIntent'", StringComparison.Ordinal));
    }

    /// <summary>The four rendering intents ISO 19005 allows are written, in content and in a graphics state.</summary>
    [Theory]
    [InlineData("RelativeColorimetric")]
    [InlineData("AbsoluteColorimetric")]
    [InlineData("Perceptual")]
    [InlineData("Saturation")]
    public async Task Writes_a_defined_rendering_intent(string intent)
    {
        var source = Plain(
            $"/{intent} ri /GS0 gs 10 10 50 50 re f",
            pageExtra: $"/Resources << /ExtGState << /GS0 << /Type /ExtGState /RI /{intent} >> >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" ", result.UnsatisfiedRequirements));
    }

    /// <summary>A composite font must state its encoding, one CID descendant, CIDSystemInfo and CIDToGIDMap.</summary>
    [Fact]
    public async Task Refuses_a_composite_font_missing_its_required_entries()
    {
        var source = FontDocument(
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) >> /CIDToGIDMap /NotIdentity >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("omits /Encoding", StringComparison.Ordinal));
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("omits /CIDSystemInfo", StringComparison.Ordinal) || requirement.Contains("/Registry and /Ordering", StringComparison.Ordinal));
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("/CIDToGIDMap that is neither /Identity nor a stream", StringComparison.Ordinal));
    }

    /// <summary>A font descriptor must carry the entries PDF/A requires of it.</summary>
    [Fact]
    public async Task Refuses_a_font_descriptor_missing_required_entries()
    {
        var source = FontDocument(
            "<< /Type /Font /Subtype /Type1 /BaseFont /Test /FirstChar 65 /LastChar 65 /Widths [500] /FontDescriptor 6 0 R >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1 1] >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("omits /ItalicAngle", StringComparison.Ordinal));
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("omits /StemV", StringComparison.Ordinal));
    }

    /// <summary>Builds a one-page document whose font is object 5 and whose extra font-related objects follow it.</summary>
    /// <param name="objects">The font dictionary and any object it names.</param>
    /// <returns>The bytes of the document.</returns>
    private static byte[] FontDocument(params string[] objects)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R "
            + "/Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.Latin1.GetBytes("BT /F1 12 Tf (A) Tj ET"));

        foreach (var entry in objects)
        {
            builder.Add(entry);
        }

        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        return builder.Build(catalog);
    }

    /// <summary>Images with entries ISO 19005 forbids, or a depth outside the permitted set, are refused.</summary>
    /// <param name="entries">The image dictionary entries.</param>
    /// <param name="named">The text the refusal must name.</param>
    [Theory]
    [InlineData("/Alternates []", "/Alternates")]
    [InlineData("/OPI << >>", "/OPI")]
    [InlineData("/Interpolate true", "Interpolate")]
    [InlineData("/BitsPerComponent 3", "BitsPerComponent 3")]
    [InlineData("/ImageMask true", "image mask")]
    public async Task Refuses_an_image_dictionary_the_profile_forbids(string entries, string named)
    {
        var source = Plain(
            "q 1 0 0 1 0 0 cm /Im0 Do Q",
            pageExtra: "/Resources << /XObject << /Im0 5 0 R >> >>",
            extra: (
                "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 "
                + entries,
                [0]));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains(named, StringComparison.Ordinal));
    }

    /// <summary>Form, reference and PostScript XObjects are refused by the entries their dictionaries carry.</summary>
    /// <param name="entries">The stream dictionary entries.</param>
    /// <param name="named">The text the refusal must name.</param>
    [Theory]
    [InlineData("/Subtype /Form /BBox [0 0 10 10] /Resources << >> /OPI << >>", "form XObject with an /OPI")]
    [InlineData("/Subtype /Form /BBox [0 0 10 10] /Resources << >> /Subtype2 /PS", "PostScript form XObject")]
    [InlineData("/Subtype /Form /BBox [0 0 10 10] /Resources << >> /Ref []", "reference XObject")]
    [InlineData("/Subtype /PS /BBox [0 0 10 10]", "PostScript XObject")]
    public async Task Refuses_a_form_reference_or_postscript_xobject(string entries, string named)
    {
        var source = Plain(
            "/Fm0 Do",
            pageExtra: "/Resources << /XObject << /Fm0 5 0 R >> >>",
            extra: (entries, "0 0 m"u8.ToArray()));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains(named, StringComparison.Ordinal));
    }

    /// <summary>A halftone transfer function is refused for primary colorants and required for custom ones.</summary>
    /// <param name="halftone">The halftone dictionary.</param>
    /// <param name="named">The text the refusal must name.</param>
    [Theory]
    [InlineData("/HalftoneType 1 /TransferFunction << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>", "TransferFunction")]
    [InlineData("/HalftoneType 1 /ColorantName /Spot", "without the /TransferFunction")]
    public async Task Refuses_a_halftone_transfer_function_the_standard_does_not_allow(string halftone, string named)
    {
        var source = Plain(
            "/GS0 gs",
            pageExtra: $"/Resources << /ExtGState << /GS0 << /Type /ExtGState /HT << {halftone} >> >> >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains(named, StringComparison.Ordinal));
    }

    /// <summary>A DeviceN spot colorant must be declared in the Colorants dictionary.</summary>
    [Fact]
    public async Task Refuses_a_devicen_spot_colorant_missing_from_colorants()
    {
        var source = Plain(
            "/CS0 cs 0 scn",
            pageExtra: "/Resources << /ColorSpace << /CS0 [/DeviceN [/Spot] /DeviceGray << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>] >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("spot colorant 'Spot'", StringComparison.Ordinal));
    }

    /// <summary>Two Separation arrays with the same name must state the same alternate space and tint transform.</summary>
    [Fact]
    public async Task Refuses_two_separations_of_one_name_with_different_definitions()
    {
        var source = Plain(
            "/CS0 cs 0 scn",
            pageExtra: "/Resources << /ColorSpace << "
                + "/CS0 [/Separation /Spot /DeviceGray << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>] "
                + "/CS1 [/Separation /Spot /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [0 0 0] /C1 [1 1 1] /N 1 >>] "
                + ">> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("different tint transform", StringComparison.Ordinal));
    }

    /// <summary>A DeviceN colour space cannot name more than 32 colorants.</summary>
    [Fact]
    public async Task Refuses_a_devicen_space_with_more_than_32_colorants()
    {
        var names = string.Join(" ", Enumerable.Range(1, 33).Select(index => $"/Spot{index}"));
        var source = Plain(
            "/CS0 cs 0 scn",
            pageExtra: $"/Resources << /ColorSpace << /CS0 [/DeviceN [{names}] /DeviceGray << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>] >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("at most 32", StringComparison.Ordinal));
    }

    /// <summary>Part 1 fixes the DeviceN colorant limit at eight, where part 2 allows thirty-two (6.1.12-9).</summary>
    [Fact]
    public async Task Refuses_a_part_one_devicen_space_with_more_than_eight_colorants()
    {
        var names = string.Join(" ", Enumerable.Range(1, 9).Select(index => $"/Spot{index}"));
        var source = Plain(
            "/CS0 cs 0 scn",
            pageExtra: $"/Resources << /ColorSpace << /CS0 [/DeviceN [{names}] /DeviceGray << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>] >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA1B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("at most 8", StringComparison.Ordinal));
    }

    /// <summary>Part 1 requires an appearance on a form field's widget (6.9-2), where other annotations need none.</summary>
    [Fact]
    public async Task Refuses_a_part_one_widget_that_states_no_appearance()
    {
        var source = Annotated(
            "/Subtype /Widget /FT /Tx /T (field) /Rect [10 10 50 50] /F 4",
            catalogExtra: "/AcroForm << /Fields [5 0 R] >>",
            appearanceDictionary: null);

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA1B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("appearance stream", StringComparison.Ordinal));
    }

    /// <summary>An inline image states a filter from ISO 32000-1's table; LZW is not one of them (6.1.10-1).</summary>
    [Fact]
    public async Task Refuses_an_inline_image_whose_filter_is_lzw()
    {
        var source = Plain("q 10 0 0 10 0 0 cm BI /W 1 /H 1 /BPC 8 /CS /G /F /LZWDecode ID \u0001 EI Q");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("inline image", StringComparison.Ordinal));
    }

    /// <summary>A glyph width the dictionary states must agree with the one the program carries (6.2.11.5-1).</summary>
    [Fact]
    public async Task Refuses_a_glyph_width_the_font_dictionary_and_the_program_disagree_on()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (A) Tj ET"));
        builder.Add("<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 65 /Widths [999] /FontDescriptor 6 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("glyph width", StringComparison.Ordinal));
    }

    /// <summary>A code its encoding names .notdef is the reference 6.2.11.8-1 forbids.</summary>
    [Fact]
    public async Task Refuses_a_text_operator_that_names_the_notdef_glyph()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (A) Tj ET"));
        builder.Add("<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding << /Type /Encoding /Differences [65 /.notdef] >> /FirstChar 65 /LastChar 65 /Widths [500] /FontDescriptor 6 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains(".notdef", StringComparison.Ordinal));
    }

    /// <summary>A composite font may not paint a CID the embedded program carries no glyph for (6.2.11.4.1-2).</summary>
    [Fact]
    public async Task Refuses_a_composite_font_code_beyond_the_glyphs_the_program_carries()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf <EA60> Tj ET"));
        builder.Add("<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [6 0 R] >>");
        builder.Add("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /CIDToGIDMap /Identity /FontDescriptor 7 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 8 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("carries no glyph", StringComparison.Ordinal));
    }

    /// <summary>A Type 1C font's widths are judged against the advances its charstrings state (6.2.11.5-1).</summary>
    [Fact]
    public async Task Refuses_a_type1c_font_whose_widths_disagree_with_the_program()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf (AB) Tj ET",
            "/Subtype /Type1C",
            Cff(cidKeyed: false, (34, 600), (35, 500)),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 66 "
            + "/Widths [600 999] /FontDescriptor 6 0 R >>",
            Type1Descriptor(string.Empty));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("glyph width", StringComparison.Ordinal));
    }

    /// <summary>A Type 1C font may not paint a glyph its program carries no charstring for (6.2.11.4.1-2).</summary>
    [Fact]
    public async Task Refuses_a_type1c_font_whose_encoding_names_a_glyph_the_program_lacks()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf (AB) Tj ET",
            "/Subtype /Type1C",
            Cff(cidKeyed: false, (34, 600), (35, 500)),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Test /Encoding << /Type /Encoding /Differences [65 /A /Gone] >> "
            + "/FirstChar 65 /LastChar 66 /Widths [600 500] /FontDescriptor 6 0 R >>",
            Type1Descriptor(string.Empty));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("carries no glyph", StringComparison.Ordinal));
    }

    /// <summary>A CID-keyed program answers a CID through its charset (6.2.11.4.1-2).</summary>
    [Fact]
    public async Task Refuses_a_cid_keyed_program_asked_for_a_cid_its_charset_does_not_state()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf <0009> Tj ET",
            "/Subtype /CIDFontType0C",
            Cff(cidKeyed: true, (41, 764)),
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Test "
            + "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 7 0 R >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 "
            + "/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile3 8 0 R >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("carries no glyph", StringComparison.Ordinal));
    }

    /// <summary>A Type 3 glyph's width is the one its procedure states, and the two must agree (6.2.11.5-1).</summary>
    [Fact]
    public async Task Refuses_a_type3_font_whose_width_disagrees_with_its_glyph_procedure()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (A) Tj ET"));
        builder.Add(
            "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] "
            + "/CharProcs << /A 6 0 R >> /Encoding << /Type /Encoding /Differences [65 /A] >> "
            + "/FirstChar 65 /LastChar 65 /Widths [900] /Resources << >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("1000 0 0 0 1000 1000 d1 0 0 m 1000 0 l 1000 1000 l f"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("glyph procedure", StringComparison.Ordinal));
    }

    /// <summary>A Type 1C font whose names and advances agree with its program passes the glyph clauses.</summary>
    [Fact]
    public void Accepts_a_type1c_font_whose_program_agrees_with_the_dictionary()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf (AB) Tj ET",
            "/Subtype /Type1C",
            Cff(cidKeyed: false, (34, 600), (35, 500)),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 66 "
            + "/Widths [600 500] /FontDescriptor 6 0 R >>",
            Type1Descriptor("/CharSet (/A/B)"));

        var unsatisfied = new List<string>();
        PdfARequirements.CheckGlyphs(Open(source), PdfAProfile.PdfA2B, unsatisfied);

        Assert.Empty(unsatisfied);
    }

    /// <summary>Builds a one-page document whose font is object 5 and whose font program follows the objects.</summary>
    /// <param name="content">The content stream.</param>
    /// <param name="programEntries">The dictionary entries of the font program stream.</param>
    /// <param name="program">The bytes of the font program.</param>
    /// <param name="objects">The objects after the page: the font dictionary, any descendant, the descriptor.</param>
    /// <returns>The bytes of the document.</returns>
    private static byte[] ProgramDocument(string content, string programEntries, byte[] program, params string[] objects)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R "
            + "/Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes(content));

        foreach (var entry in objects)
        {
            builder.Add(entry);
        }

        builder.AddStream(programEntries, program);
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        return builder.Build(catalog);
    }

    /// <summary>The font descriptor of a Type 1 font, which names its program as object 7.</summary>
    /// <param name="entries">The entries the test adds, such as a <c>/CharSet</c>.</param>
    /// <returns>The dictionary.</returns>
    private static string Type1Descriptor(string entries) =>
        "<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 "
        + "/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 " + entries + " /FontFile3 7 0 R >>";

    /// <summary>Builds a CFF program whose glyphs state the advances a test asks for.</summary>
    /// <param name="cidKeyed">Whether the program is CID-keyed, which a CIDFontType0 embeds.</param>
    /// <param name="glyphs">The glyphs after <c>.notdef</c>: the string id or CID of each, and its advance.</param>
    /// <returns>The bytes of the program.</returns>
    private static byte[] Cff(bool cidKeyed, params (int Id, int Advance)[] glyphs)
    {
        List<byte[]> charStrings = [[14]];

        foreach (var glyph in glyphs)
        {
            // hmoveto takes one argument, so a second one is the advance the glyph states.
            charStrings.Add([.. CharStringNumber(glyph.Advance), 139, 22]);
        }

        var charset = new List<byte> { 0 };

        foreach (var glyph in glyphs)
        {
            charset.Add((byte)(glyph.Id >> 8));
            charset.Add((byte)(glyph.Id & 0xFF));
        }

        var topLength = cidKeyed ? 42 : 23;
        var charsetOffset = 4 + 9 + 5 + topLength + 4;
        var charStringsOffset = charsetOffset + charset.Count;
        var data = 1;

        foreach (var item in charStrings)
        {
            data += item.Length;
        }

        var charStringsLength = 2 + 1 + ((charStrings.Count + 1) * 4) + data - 1;
        var privateOffset = charStringsOffset + charStringsLength;
        var program = new List<byte> { 1, 0, 4, 4 };

        program.AddRange([0, 1, 1, 1, 5, (byte)'T', (byte)'e', (byte)'s', (byte)'t']);

        var top = new List<byte>();
        top.AddRange(DictNumber(charsetOffset));
        top.Add(15);
        top.AddRange(DictNumber(charStringsOffset));
        top.Add(17);
        top.AddRange(DictNumber(4));
        top.AddRange(DictNumber(privateOffset));
        top.Add(18);

        if (cidKeyed)
        {
            // The registry and ordering are string ids this test never reads, and one dictionary serves every glyph.
            top.AddRange([139, 139, 139, 12, 30]);
            top.AddRange(DictNumber(privateOffset + 4));
            top.AddRange([12, 36]);
            top.AddRange(DictNumber(privateOffset + 20));
            top.AddRange([12, 37]);
        }

        program.AddRange([0, 1, 1, 1, (byte)(top.Count + 1)]);
        program.AddRange(top);
        program.AddRange([0, 0, 0, 0]);
        program.AddRange(charset);
        program.AddRange([(byte)(charStrings.Count >> 8), (byte)(charStrings.Count & 0xFF), 4]);

        var offset = 1;
        program.AddRange(Offset(offset));

        foreach (var item in charStrings)
        {
            offset += item.Length;
            program.AddRange(Offset(offset));
        }

        foreach (var item in charStrings)
        {
            program.AddRange(item);
        }

        program.AddRange([139, 20, 139, 21]);

        if (!cidKeyed)
        {
            return [.. program];
        }

        var fontDictionary = new List<byte>();
        fontDictionary.AddRange(DictNumber(4));
        fontDictionary.AddRange(DictNumber(privateOffset));
        fontDictionary.Add(18);
        program.AddRange([0, 1, 1, 1, (byte)(fontDictionary.Count + 1)]);
        program.AddRange(fontDictionary);
        program.Add(0);

        for (var glyph = 1; glyph < charStrings.Count; glyph++)
        {
            program.Add(0);
        }

        return [.. program];
    }

    /// <summary>Encodes one number of a charstring, in the shortest form the format states it in.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The bytes.</returns>
    private static byte[] CharStringNumber(int value) => value switch
    {
        >= -107 and <= 107 => [(byte)(value + 139)],
        >= 108 and <= 1131 => [(byte)(247 + ((value - 108) / 256)), (byte)((value - 108) % 256)],
        _ => [28, (byte)(value >> 8), (byte)(value & 0xFF)],
    };

    /// <summary>Encodes one number of a DICT, in the five-byte form that keeps a dictionary's length fixed.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The bytes.</returns>
    private static byte[] DictNumber(int value) =>
        [29, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>Encodes one four-byte offset of an INDEX.</summary>
    /// <param name="value">The offset.</param>
    /// <returns>The bytes.</returns>
    private static byte[] Offset(int value) =>
        [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>A simple font's width array must cover FirstChar..LastChar exactly.</summary>
    [Fact]
    public async Task Refuses_a_simple_font_with_a_widths_array_of_the_wrong_length()
    {
        var source = FontDocument(
            "<< /Type /Font /Subtype /Type1 /BaseFont /Test /FirstChar 65 /LastChar 66 /Widths [500] >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("states 1 widths", StringComparison.Ordinal));
    }

    /// <summary>The font dictionary itself must state Type, a known subtype and, except Type3, BaseFont.</summary>
    [Fact]
    public async Task Refuses_a_font_missing_its_type_or_base_font()
    {
        var noType = FontDocument("<< /Subtype /Type1 /BaseFont /Test /FirstChar 65 /LastChar 65 /Widths [500] >>");
        var noBase = FontDocument("<< /Type /Font /Subtype /Type1 /FirstChar 65 /LastChar 65 /Widths [500] >>");

        var (withoutType, _) = await ConvertAsync(noType, PdfAProfile.PdfA2B);
        var (withoutBase, _) = await ConvertAsync(noBase, PdfAProfile.PdfA2B);

        Assert.False(withoutType.IsWritten);
        Assert.Contains(withoutType.UnsatisfiedRequirements, requirement => requirement.Contains("does not state /Type /Font", StringComparison.Ordinal));
        Assert.False(withoutBase.IsWritten);
        Assert.Contains(withoutBase.UnsatisfiedRequirements, requirement => requirement.Contains("omits /BaseFont", StringComparison.Ordinal));
    }

    /// <summary>A non-predefined CMap name must be embedded, and a symbolic TrueType font must not state encoding.</summary>
    [Fact]
    public async Task Refuses_a_composite_font_with_a_non_predefined_cmap_and_a_symbolic_truetype_encoding()
    {
        var composite = FontDocument(
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /NotPredefinedCMap /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> >>");
        var symbolic = FontDocument(
            "<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 65 /Widths [500] /FontDescriptor 6 0 R >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1 1] /ItalicAngle 0 /Ascent 1 /Descent 0 /CapHeight 1 /StemV 1 >>");

        var (cmapResult, _) = await ConvertAsync(composite, PdfAProfile.PdfA2B);
        var (symbolicResult, _) = await ConvertAsync(symbolic, PdfAProfile.PdfA2B);

        Assert.False(cmapResult.IsWritten);
        Assert.Contains(cmapResult.UnsatisfiedRequirements, requirement => requirement.Contains("neither predefined nor embedded", StringComparison.Ordinal));
        Assert.False(symbolicResult.IsWritten);
        Assert.Contains(symbolicResult.UnsatisfiedRequirements, requirement => requirement.Contains("symbolic TrueType font", StringComparison.Ordinal));
    }

    /// <summary>A Type3 glyph procedure with an undefined operator is refused.</summary>
    [Fact]
    public async Task Refuses_an_undefined_operator_inside_a_type3_glyph_procedure()
    {
        var source = Plain(
            "BT /F1 12 Tf (A) Tj ET",
            pageExtra: "/Resources << /Font << /F1 << /Type /Font /Subtype /Type3 /FontBBox [0 0 1 1] "
                + "/FontMatrix [1 0 0 1 0 0] /CharProcs << /A 5 0 R >> /Encoding << /Type /Encoding /Differences [65 /A] >> "
                + "/FirstChar 65 /LastChar 65 /Widths [500] /Resources << >> >> >> >>",
            extra: (string.Empty, Encoding.ASCII.GetBytes("0 0 1 1 re f bogus")));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("Type3 glyph procedure 'A'", StringComparison.Ordinal)
                && requirement.Contains("'bogus'", StringComparison.Ordinal));
    }

    /// <summary>An embedded CMap must not use a non-predefined UseCMap or disagree with its own WMode.</summary>
    [Fact]
    public async Task Refuses_an_embedded_cmap_with_a_bad_use_cmap_or_wmode()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (A) Tj ET"));
        builder.Add("<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding 7 0 R /DescendantFonts [6 0 R] >>");
        builder.Add("<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> >>");
        builder.AddStream(
            "/Type /CMap /CMapName /Test /WMode 0 /UseCMap /Bogus /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 1 >>",
            Encoding.ASCII.GetBytes("/WMode 1 def"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("non-predefined CMap 'Bogus'", StringComparison.Ordinal));
        Assert.Contains(result.UnsatisfiedRequirements, requirement => requirement.Contains("WMode 0", StringComparison.Ordinal));
    }

    /// <summary>Syntax bounds of 6.1.6 and 6.1.13 refuse an odd hex string, a wide integer and a narrow page box.</summary>
    [Fact]
    public async Task Refuses_pdf_syntax_beyond_the_iso_19005_bounds()
    {
        var hex = Plain("0 0 m", catalogExtra: "/Zz <414>");
        var integer = Plain("0 0 m", catalogExtra: "/Zz 2147483648");
        var nesting = Plain(string.Concat(Enumerable.Repeat("q ", 29)) + "0 0 m " + string.Concat(Enumerable.Repeat("Q ", 29)));

        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 2 2] /Contents 4 0 R >>");
        builder.AddStream(string.Empty, "0 0 m"u8.ToArray());
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        var narrow = builder.Build(catalog);

        var (hexResult, _) = await ConvertAsync(hex, PdfAProfile.PdfA2B);
        var (integerResult, _) = await ConvertAsync(integer, PdfAProfile.PdfA2B);
        var (nestingResult, _) = await ConvertAsync(nesting, PdfAProfile.PdfA2B);
        var (boxResult, _) = await ConvertAsync(narrow, PdfAProfile.PdfA2B);

        Assert.Contains(hexResult.UnsatisfiedRequirements, requirement => requirement.Contains("odd number of digits", StringComparison.Ordinal));
        Assert.Contains(integerResult.UnsatisfiedRequirements, requirement => requirement.Contains("32-bit range", StringComparison.Ordinal));
        Assert.Contains(nestingResult.UnsatisfiedRequirements, requirement => requirement.Contains("deeper than 28", StringComparison.Ordinal));
        Assert.Contains(boxResult.UnsatisfiedRequirements, requirement => requirement.Contains("page boundary", StringComparison.Ordinal));
    }

    /// <summary>
    /// A number outside the bounds 6.1.13 sets is refused wherever the stream that states it keeps it: a scan
    /// of the file's bytes skips every stream, so a page whose content is compressed hides the number from it.
    /// </summary>
    [Fact]
    public async Task Refuses_a_content_stream_that_states_a_number_outside_the_bounds()
    {
        var (result, _) = await ConvertAsync(
            Plain("5000000000 0 0 5000000000 0 0 cm 10 10 50 50 re f"),
            PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("6.1.13", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same bound reaches the objects inside an object stream: what it holds is PDF syntax behind a filter,
    /// and the writer flattens it into ordinary objects, so the number would reach the result unchecked.
    /// </summary>
    [Fact]
    public async Task Refuses_a_number_outside_the_bounds_inside_an_object_stream()
    {
        var (result, _) = await ConvertAsync(ObjectStreamPage("/UserUnit 5000000000"), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("signed 32-bit range", StringComparison.Ordinal));
    }

    /// <summary>
    /// A page that lives in an object stream with numbers inside the bounds is converted, so the refusal above
    /// is about the number and not about where the page is stored.
    /// </summary>
    [Fact]
    public async Task Converts_a_page_inside_an_object_stream_whose_numbers_are_inside_the_bounds()
    {
        var (result, _) = await ConvertAsync(ObjectStreamPage("/Rotate 0"), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten);
        Assert.Empty(result.UnsatisfiedRequirements);
    }

    /// <summary>
    /// A zero-size annotation is exempt from the appearance requirement (6.3.3-1): the corpus carries the shape
    /// on a signature widget, which is a signature field with no visible rectangle and no appearance of its own.
    /// </summary>
    [Fact]
    public async Task Converts_an_annotation_of_zero_size_that_states_no_appearance()
    {
        var (result, output) = await ConvertAsync(
            Annotated("/Subtype /Square /Rect [0 0 0 0] /F 4", appearanceDictionary: null),
            PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));
        Assert.NotEmpty(output);
    }

    /// <summary>
    /// Part 1 states no rule that an annotation carries an appearance â€” ISO 19005-1 6.5.3 asks what a stated one
    /// looks like â€” so a 1b document is not refused for the appearance it never had.
    /// </summary>
    [Fact]
    public async Task Converts_a_part_one_annotation_that_states_no_appearance()
    {
        var (result, output) = await ConvertAsync(
            Annotated("/Subtype /Square /Rect [10 10 50 50] /F 4", appearanceDictionary: null),
            PdfAProfile.PdfA1B);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));
        Assert.NotEmpty(output);
    }

    /// <summary>An annotation that draws and states no appearance is still refused by the parts that require one.</summary>
    [Fact]
    public async Task Refuses_an_annotation_that_draws_without_an_appearance_for_part_two()
    {
        var (result, _) = await ConvertAsync(
            Annotated("/Subtype /Square /Rect [10 10 50 50] /F 4", appearanceDictionary: null),
            PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("appearance stream", StringComparison.Ordinal));
    }

    /// <summary>An appearance dictionary that holds an entry other than the normal appearance is refused (6.3.3-2).</summary>
    [Fact]
    public async Task Refuses_an_appearance_dictionary_that_holds_an_entry_other_than_the_normal_one()
    {
        var source = Annotated(
            "/Subtype /Square /Rect [10 10 50 50] /F 4",
            appearanceDictionary: "/AP << /N 6 0 R /D 6 0 R >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("other than /N", StringComparison.Ordinal));
    }

    /// <summary>A button's normal appearance is one entry per state, so a single stream is refused (6.3.3-3).</summary>
    [Fact]
    public async Task Refuses_a_button_whose_normal_appearance_is_one_stream()
    {
        var source = Annotated(
            "/Subtype /Widget /FT /Btn /T (ok) /Rect [10 10 50 50] /F 4",
            catalogExtra: "/AcroForm << /Fields [5 0 R] >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("one appearance per state", StringComparison.Ordinal));
    }

    /// <summary>
    /// A form XObject with <c>/Subtype2 /PS</c> is refused where content paints it (part 1's 6.2.5-1 and
    /// part 2's 6.2.9.1-1), and the same form in a resource dictionary that nothing paints is not.
    /// </summary>
    [Fact]
    public async Task Refuses_a_postscript_form_the_content_paints()
    {
        var source = Plain(
            "/Fm0 Do",
            pageExtra: "/Resources << /XObject << /Fm0 5 0 R >> >>",
            extra: ("/Subtype /Form /BBox [0 0 10 10] /Resources << >> /Subtype2 /PS", "0 0 m"u8.ToArray()));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA1B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("PostScript form XObject", StringComparison.Ordinal));
    }

    /// <summary>The reference validator's part 1 corpus carries the same form unpainted in a conforming file.</summary>
    [Fact]
    public async Task Converts_a_part_one_form_that_states_the_postscript_subtype_while_nothing_paints_it()
    {
        var source = Plain(
            "0 0 m 1 1 l S",
            pageExtra: "/Resources << /XObject << /Fm0 5 0 R >> >>",
            extra: ("/Subtype /Form /BBox [0 0 10 10] /Resources << >> /Subtype2 /PS", "0 0 m"u8.ToArray()));

        var (result, output) = await ConvertAsync(source, PdfAProfile.PdfA1B);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));
        Assert.NotEmpty(output);
    }

    /// <summary>A name a content stream uses has to be described in the resources that apply to it (6.2.2-2/-3).</summary>
    [Fact]
    public async Task Refuses_a_content_stream_that_names_a_resource_the_resources_do_not_define()
    {
        var source = Plain("/CS0 cs 0 0 0 scn 0 0 m 1 1 l S");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("names the resource 'CS0", StringComparison.Ordinal));
    }

    /// <summary>A page of part 4 may not carry a presentation step list (6.11-2).</summary>
    [Fact]
    public async Task Refuses_a_part_four_page_with_a_presentation_step_list()
    {
        var source = Plain("0 0 m 1 1 l S", pageExtra: "/PresSteps << >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA4);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("/PresSteps", StringComparison.Ordinal));
    }

    /// <summary>An output intent's profile is a printer or monitor profile in a device space (6.2.3-1).</summary>
    [Fact]
    public async Task Refuses_an_output_intent_whose_profile_is_not_one_expressed_in_a_device_space()
    {
        var profile = CmykIntent().IccProfile.ToArray();
        Encoding.ASCII.GetBytes("scnr").CopyTo(profile, 12);

        var source = Plain(
            "0 0 m 1 1 l S",
            catalogExtra: "/OutputIntents [<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (test) /DestOutputProfile 5 0 R >>]",
            extra: ("/N 4", profile));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("device class 'scnr'", StringComparison.Ordinal));
    }

    /// <summary>Overprint mode one may not paint in an ICCBased CMYK space (6.2.4.2-2).</summary>
    [Fact]
    public async Task Refuses_overprint_mode_one_a_page_paints_an_iccbased_cmyk_space_in()
    {
        var source = Plain(
            "q /GS0 gs /CS0 cs 0 0 0 1 scn 10 10 50 50 re f Q",
            pageExtra: "/Resources << /ExtGState << /GS0 << /op true /OPM 1 >> >> /ColorSpace << /CS0 [/ICCBased 5 0 R] >> >>",
            extra: ("/N 4", CmykIntent().IccProfile.ToArray()));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("overprint mode", StringComparison.Ordinal));
    }

    /// <summary>A ToUnicode map may not name the Unicode value zero (6.2.11.7.2-2).</summary>
    [Fact]
    public async Task Refuses_a_tounicode_map_that_names_the_unicode_value_zero()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();
        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf <01> Tj ET"));
        builder.Add("<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 65 /Widths [500] /FontDescriptor 6 0 R /ToUnicode 8 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <00> <ff> endcodespacerange 1 beginbfchar <01> <0000> endbfchar endcmap currentdict /CMap defineresource pop end end"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2U);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("byte order mark", StringComparison.Ordinal));
    }

    /// <summary>A JPEG 2000 image of five channels is refused (6.2.8.3-1).</summary>
    [Fact]
    public async Task Refuses_a_jpeg2000_image_with_five_colour_channels()
    {
        var source = Plain(
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            pageExtra: "/Resources << /XObject << /Im0 5 0 R >> >>",
            extra: ("/Type /XObject /Subtype /Image /Width 100 /Height 100 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode", Jp2(channels: 5)));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("5 colour channels", StringComparison.Ordinal));
    }

    /// <summary>Part 4 allows an additional-actions dictionary, and only the keys its clause lists (6.6.3-1).</summary>
    [Theory]
    [InlineData("/AA << /E << /S /GoTo /D [3 0 R /Fit] >> >>", true)]
    [InlineData("/AA << /PV << /S /GoTo /D [3 0 R /Fit] >> >>", false)]
    public async Task Holds_a_part_four_annotation_to_the_keys_an_additional_actions_dictionary_may_state(string actions, bool written)
    {
        var source = Annotated($"/Subtype /Square /Rect [10 10 50 50] /F 4 {actions}");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA4);

        Assert.Equal(written, result.IsWritten);
    }

    /// <summary>
    /// An action whose type the profile's clause does not list is refused, which is the shape the reference
    /// validator tests: a whitelist, not the blacklist the clause text suggests.
    /// </summary>
    [Fact]
    public async Task Refuses_an_action_the_profile_does_not_list()
    {
        var source = Plain("0 0 m 1 1 l S", catalogExtra: "/OpenAction << /S /NOP >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("does not permit", StringComparison.Ordinal));
    }

    /// <summary>
    /// An additional-actions dictionary is refused on the page whatever actions it holds (ISO 19005-2 6.5.2-2).
    /// </summary>
    [Fact]
    public async Task Refuses_a_page_that_carries_an_additional_actions_dictionary()
    {
        var source = Plain(
            "0 0 m 1 1 l S",
            pageExtra: "/AA << /O << /S /GoTo /D [3 0 R /Fit] >> >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("additional-actions dictionary", StringComparison.Ordinal));
    }

    /// <summary>
    /// A document that carries a signature is refused for a part whose digest must cover the whole file: a
    /// rewrite changes the bytes the signature was made over, so the signature would no longer verify.
    /// </summary>
    [Fact]
    public async Task Refuses_a_signed_document_for_a_part_whose_digest_must_cover_the_file()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        builder.AddStream(string.Empty, "0 0 m 1 1 l S"u8.ToArray());
        builder.Add("<< /FT /Sig /T (Signature1) /Rect [0 0 0 0] /V << /Type /Sig /ByteRange [0 0 0 0] /Contents <00> >> >>");
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("digital signature", StringComparison.Ordinal));
    }

    /// <summary>
    /// A graphics state whose alpha is one to within a part in a million is opaque, which is the tolerance the
    /// reference validator applies to part 1's 6.4-5 and 6.4-6; the corpus carries a passing file that states
    /// 0.9999999.
    /// </summary>
    [Fact]
    public async Task Converts_a_graphics_state_whose_alpha_is_one_to_the_millionth()
    {
        var source = Plain(
            "/GS0 gs 10 10 50 50 re f",
            pageExtra: "/Resources << /ExtGState << /GS0 << /Type /ExtGState /ca 0.9999999 /CA 0.9999999 >> >> >>");

        var (result, output) = await ConvertAsync(source, PdfAProfile.PdfA1B);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));
        Assert.NotEmpty(output);
    }

    /// <summary>
    /// A Type 3 glyph procedure uses the resources of its font and inherits none from the page (6.2.2-2/-3):
    /// the page may define the /CS0 the procedure names while the font states no resources at all.
    /// </summary>
    [Theory]
    [InlineData("/Resources << /ColorSpace << /CS0 /DeviceGray >> >>", true)]
    [InlineData("", false)]
    public async Task Holds_a_type_three_glyph_procedure_to_the_resources_of_its_font(string fontResources, bool written)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /ColorSpace << /CS0 /DeviceGray >> /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (a) Tj ET"));
        builder.Add($"<< /Type /Font /Subtype /Type3 /FontBBox [0 0 100 100] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /square 6 0 R >> /Encoding << /Type /Encoding /Differences [97 /square] >> /FirstChar 97 /LastChar 97 /Widths [600] {fontResources} >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("/CS0 cs 0.5 sc 0 0 100 100 re f"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.Equal(written, result.IsWritten);

        if (!written)
        {
            Assert.Contains(
                result.UnsatisfiedRequirements,
                requirement => requirement.Contains("names the resource 'CS0", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A page of part 4 may state an output intent of its own, and that is the one its content is judged by
    /// (6.2.4.3-2): DeviceRGB in a form conforms under an RGB intent and not under the CMYK one the page states.
    /// </summary>
    [Fact]
    public async Task Judges_device_rgb_on_a_part_four_page_by_the_output_intent_that_page_states()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /OutputIntents [5 0 R] /Resources << /XObject << /X0 7 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("q /X0 Do Q"));
        builder.Add("<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (test) /DestOutputProfile 6 0 R >>");
        builder.AddStream("/N 4", CmykIntent().IccProfile.ToArray());
        builder.AddStream("/Type /XObject /Subtype /Form /BBox [0 0 100 100]", Encoding.ASCII.GetBytes("0.5 0.5 0.5 rg 0 0 50 50 re f"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA4);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("DeviceRGB", StringComparison.Ordinal));
    }

    /// <summary>
    /// Part 4 forbids an ICCBased CMYK space whose profile copies the output intent's or the current blending
    /// space's (6.2.4.2-3), and a Separation paints through its alternate: the corpus carries that shape as
    /// 6-2-4-4-t01-fail-i.
    /// </summary>
    [Fact]
    public async Task Refuses_an_iccbased_cmyk_alternate_that_copies_the_blending_space_profile()
    {
        var profile = CmykIntent().IccProfile.ToArray();
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Group << /S /Transparency /CS [/ICCBased 5 0 R] >> /Resources << /ColorSpace << /CS0 [/Separation /Custom [/ICCBased 6 0 R] 7 0 R] >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("q /CS0 cs 0.2 scn 10 10 50 50 re f Q"));
        builder.AddStream("/N 4", profile);
        builder.AddStream("/N 4", profile);
        builder.AddStream("/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1 0 1]", Encoding.ASCII.GetBytes("{0 exch 0 exch 0}"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA4);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("identical to the one the output intent or the blending space states", StringComparison.Ordinal));
    }

    /// <summary>A marked-content sequence's /ActualText may not name a Private Use Area code point (6.2.10.8-1).</summary>
    [Theory]
    [InlineData("<FEFF004100420043>", true)]
    [InlineData("<FEFF0041E0340043>", false)]
    public async Task Holds_the_actual_text_of_a_marked_content_sequence_off_the_private_use_area(string actualText, bool written)
    {
        var source = Plain($"/Span << /ActualText {actualText} >> BDC 0 0 m 1 1 l S EMC");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA4);

        Assert.Equal(written, result.IsWritten);
    }

    /// <summary>
    /// Part 4 requires an embedded file to conform to ISO 19005 itself (6.9-3): a text file conforms to no part,
    /// and neither does a PDF whose header states no binary comment. The corpus carries both as 6-9-t03-fail-a
    /// and -fail-b.
    /// </summary>
    [Theory]
    [InlineData("text/plain", "text")]
    [InlineData("application/pdf", "header")]
    public async Task Refuses_an_embedded_file_that_is_no_document_of_an_archival_part(string mime, string kind)
    {
        byte[] inner;

        if (kind == "text")
        {
            inner = Encoding.Latin1.GetBytes("Test\r\n");
        }
        else
        {
            inner = (await ConvertAsync(Plain("0 0 m 1 1 l S"), PdfAProfile.PdfA4)).Output;

            // The binary comment of the header states four letters rather than four bytes above 127 (6.1.2-2).
            for (var index = 9; index < 14; index++)
            {
                inner[index] = (byte)'q';
            }
        }

        var (result, _) = await ConvertAsync(Embedded(mime, inner), PdfAProfile.PdfA4);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("is not itself a document", StringComparison.Ordinal));
    }

    /// <summary>Part 4 converts a document whose embedded file is a document of one of the parts (6.9-3).</summary>
    [Fact]
    public async Task Converts_a_part_four_document_that_embeds_a_document_of_the_part()
    {
        var inner = (await ConvertAsync(Plain("0 0 m 1 1 l S"), PdfAProfile.PdfA4)).Output;

        var (result, _) = await ConvertAsync(Embedded("application/pdf", inner), PdfAProfile.PdfA4);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));
    }

    /// <summary>
    /// A code a simple TrueType font's encoding leaves unmapped reaches the .notdef glyph (6.2.11.8-1, part 4's
    /// 6.2.10.9-1): the corpus carries WinAnsi fonts whose page paints the code 0.
    /// </summary>
    [Fact]
    public async Task Refuses_a_true_type_code_its_encoding_leaves_unmapped()
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf <00> Tj ET"));
        builder.Add("<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding /WinAnsiEncoding /FirstChar 0 /LastChar 0 /Widths [500] /FontDescriptor 6 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("reaches the .notdef glyph", StringComparison.Ordinal));
    }

    /// <summary>Builds a one page document that carries one embedded file.</summary>
    /// <param name="mime">The MIME type the embedded stream states.</param>
    /// <param name="bytes">The bytes of the embedded file.</param>
    /// <returns>The bytes of the document.</returns>
    private static byte[] Embedded(string mime, byte[] bytes)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        builder.AddStream(string.Empty, "0 0 m 1 1 l S"u8.ToArray());
        builder.Add("<< /Type /Filespec /F (File) /UF (File) /AFRelationship /Unspecified /EF << /F 6 0 R >> >>");
        builder.AddStream($"/Type /EmbeddedFile /Subtype /{mime.Replace("/", "#2F", StringComparison.Ordinal)}", bytes);
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [(File) 5 0 R] >> >> >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        return builder.Build(catalog);
    }

    /// <summary>
    /// A Type 1 subset's /CharSet lists the glyphs its page paints (part 1's 6.3.5-2, part 2's 6.2.11.4.2-1): the
    /// reference validator reads the glyphs the content uses, not every glyph of the program.
    /// </summary>
    [Theory]
    [InlineData("/CharSet (/A/B)", true)]
    [InlineData("/CharSet (/A)", false)]
    public async Task Holds_a_type_one_subset_to_the_char_set_its_page_paints(string charSet, bool written)
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf (AB) Tj ET",
            "/Subtype /Type1C",
            Cff(cidKeyed: false, (34, 600), (35, 500)),
            "<< /Type /Font /Subtype /Type1 /BaseFont /AAAAAA+Test /Encoding /WinAnsiEncoding /FirstChar 65 /LastChar 66 "
            + "/Widths [600 500] /FontDescriptor 6 0 R >>",
            Type1Descriptor(charSet));

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.Equal(written, result.IsWritten);

        if (!written)
        {
            Assert.Contains(
                result.UnsatisfiedRequirements,
                requirement => requirement.Contains("omits the glyph", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A non-symbolic TrueType font may name in /Differences only glyphs the Adobe Glyph List holds
    /// (6.2.11.6-2, part 4's 6.2.10.6-2): the corpus carries a font whose single entry is <c>/grav</c>.
    /// </summary>
    [Theory]
    [InlineData("[65 /A]", true)]
    [InlineData("[65 /A /grav]", false)]
    public async Task Holds_a_true_type_differences_array_to_the_adobe_glyph_list(string differences, bool written)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (A) Tj ET"));
        builder.Add(
            "<< /Type /Font /Subtype /TrueType /BaseFont /Test /Encoding << /Type /Encoding /BaseEncoding /WinAnsiEncoding "
            + $"/Differences {differences} >> /FirstChar 65 /LastChar 65 /Widths [700] /FontDescriptor 6 0 R >>");
        builder.Add("<< /Type /FontDescriptor /FontName /Test /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>");
        builder.AddStream(string.Empty, File.ReadAllBytes(TestAssets.EmbeddedFont));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var unsatisfied = new List<string>();
        PdfARequirements.CheckGlyphs(Open(builder.Build(catalog)), PdfAProfile.PdfA2B, unsatisfied);

        Assert.Equal(
            written,
            !unsatisfied.Any(requirement => requirement.Contains("Adobe Glyph List", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A font without a /ToUnicode map reaches Unicode through its glyph names (6.2.11.7.2-1): a Level U
    /// document whose Type 3 font names glyphs the Adobe Glyph List does not hold is refused.
    /// </summary>
    [Theory]
    [InlineData("/alpha /beta", true)]
    [InlineData("/square /triangle", false)]
    public async Task Maps_the_codes_of_a_font_without_a_tounicode_map_through_its_glyph_names(string glyphs, bool written)
    {
        var first = glyphs.Split(' ')[0][1..];
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("BT /F1 12 Tf (ab) Tj ET"));
        builder.Add(
            "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] "
            + $"/CharProcs << {first} 6 0 R >> /Encoding << /Type /Encoding /Differences [97 {glyphs}] >> "
            + "/FirstChar 97 /LastChar 98 /Widths [600 500] /Resources << >> >>");
        builder.AddStream(string.Empty, Encoding.ASCII.GetBytes("500 0 0 0 500 600 d1 0 0 m 500 0 l 500 600 l f"));
        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, _) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2U);

        Assert.Equal(written, result.IsWritten);

        if (!written)
        {
            Assert.Contains(
                result.UnsatisfiedRequirements,
                requirement => requirement.Contains("no mechanism maps to a Unicode value", StringComparison.Ordinal));
        }
    }

    /// <summary>An Identity-H font without a /ToUnicode map states no Unicode value at all (6.2.11.7.2-1).</summary>
    [Fact]
    public async Task Refuses_an_identity_cmap_font_without_a_tounicode_map_in_a_level_u_document()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf <0009> Tj ET",
            "/Subtype /CIDFontType0C",
            Cff(cidKeyed: true, (41, 764)),
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Test "
            + "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 7 0 R >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 "
            + "/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile3 8 0 R >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2U);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("no mechanism maps to a Unicode value", StringComparison.Ordinal));
    }

    /// <summary>
    /// A string that stops inside a two-byte code reads as the reference validator reads it: the byte the
    /// string does not state is 0xFF, so <c>&lt;09&gt;</c> under Identity-H is the CID 2559 (6.2.11.4.1-2).
    /// </summary>
    [Fact]
    public async Task Reads_a_code_a_string_does_not_complete_as_the_bytes_it_leaves_unstated()
    {
        var source = ProgramDocument(
            "BT /F1 12 Tf <09> Tj ET",
            "/Subtype /CIDFontType0C",
            Cff(cidKeyed: true, (41, 764)),
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Test "
            + "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 7 0 R >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 "
            + "/Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile3 8 0 R >>");

        var (result, _) = await ConvertAsync(source, PdfAProfile.PdfA2B);

        Assert.False(result.IsWritten);
        Assert.Contains(
            result.UnsatisfiedRequirements,
            requirement => requirement.Contains("at code 2559", StringComparison.Ordinal));
    }

    /// <summary>
    /// An extension schema declaration survives the packet a profile writes only when a kept packet states a
    /// property of it (6.6.2.3.1-1): a page's own metadata may state one, while a document whose custom
    /// metadata lives in the packet the profile replaces needs no declaration — the corpus carries
    /// 6-6-2-3-2-t01-pass-b/-d beside 6-6-2-3-3-t01..t04-fail-*, whose malformed schemas nothing else uses.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Carries_an_extension_schema_only_when_a_kept_packet_states_a_property_of_it(bool used, bool carried)
    {
        var declaration = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:pdfaExtension=\"http://www.aiim.org/pdfa/ns/extension/\" "
            + "xmlns:pdfaSchema=\"http://www.aiim.org/pdfa/ns/schema#\" xmlns:pdfaProperty=\"http://www.aiim.org/pdfa/ns/property#\">"
            + "<pdfaExtension:schemas><rdf:Bag><rdf:li rdf:parseType=\"Resource\">"
            + "<pdfaSchema:schema>Custom schema</pdfaSchema:schema>"
            + "<pdfaSchema:namespaceURI>http://www.custom.com/ns/machines/2/</pdfaSchema:namespaceURI>"
            + "<pdfaSchema:prefix>cs</pdfaSchema:prefix>"
            + "<pdfaSchema:property><rdf:Seq><rdf:li rdf:parseType=\"Resource\">"
            + "<pdfaProperty:name>CustomNumber</pdfaProperty:name><pdfaProperty:valueType>Text</pdfaProperty:valueType>"
            + "<pdfaProperty:category>external</pdfaProperty:category><pdfaProperty:description>d</pdfaProperty:description>"
            + "</rdf:li></rdf:Seq></pdfaSchema:property>"
            + "</rdf:li></rdf:Bag></pdfaExtension:schemas></rdf:Description></rdf:RDF></x:xmpmeta>");

        var usage = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description rdf:about=\"\" xmlns:cs=\"http://www.custom.com/ns/machines/2/\">"
            + "<cs:CustomNumber>M17</cs:CustomNumber></rdf:Description></rdf:RDF></x:xmpmeta>");

        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R "
            + (used ? "/Metadata 6 0 R " : string.Empty) + ">>");
        builder.AddStream(string.Empty, "0 0 m 1 1 l S"u8.ToArray());
        builder.AddStream("/Type /Metadata /Subtype /XML", declaration);

        if (used)
        {
            builder.AddStream("/Type /Metadata /Subtype /XML", usage);
        }

        builder.Set(catalog, "<< /Type /Catalog /Pages 2 0 R /Metadata 5 0 R >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        var (result, output) = await ConvertAsync(builder.Build(catalog), PdfAProfile.PdfA2B);

        Assert.True(result.IsWritten, string.Join(" | ", result.UnsatisfiedRequirements));

        var reader = Open(output);
        var metadata = Assert.IsType<PdfStream>(reader.Resolve(reader.Catalog!.Get("Metadata")));
        var packet = Encoding.UTF8.GetString(PdfFilters.Decode(metadata, reader.SourceName));

        Assert.Equal(carried, packet.Contains("pdfaExtension:schemas", StringComparison.Ordinal));
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", packet, StringComparison.Ordinal);

        if (carried)
        {
            Assert.Contains("Custom schema", packet, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Builds a PDF 1.5 file whose page lives inside an object stream behind a cross-reference stream, so every
    /// number the page states is behind a filter and invisible to a scan of the file's bytes.
    /// </summary>
    /// <param name="pageEntries">The entries of the page dictionary.</param>
    /// <returns>The bytes of the document.</returns>
    private static byte[] ObjectStreamPage(string pageEntries)
    {
        var inner = Encoding.Latin1.GetBytes(
            $"3 0 << /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 6 0 R {pageEntries} >>");
        var packed = PdfBuilder.Compress(inner);
        var output = new MemoryStream();
        var offsets = new Dictionary<int, long>();
        var table = new byte[7 * 6];

        void Write(string value) => output.Write(Encoding.Latin1.GetBytes(value));

        void Object(int number, string dictionary, byte[]? stream = null)
        {
            offsets[number] = output.Position;
            Write($"{number} 0 obj\n{dictionary}\n");

            if (stream is not null)
            {
                Write("stream\n");
                output.Write(stream);
                Write("\nendstream\n");
            }

            Write("endobj\n");
        }

        void Row(int number, byte type, long field)
        {
            table[number * 6] = type;
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan((number * 6) + 1, 4), (uint)field);
        }

        Write("%PDF-1.5\n");
        Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Object(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Object(4, $"<</Type /ObjStm /N 1 /First 4 /Filter /FlateDecode /Length {packed.Length} >>", packed);
        Object(6, "<< /Length 3 >>", "q Q"u8.ToArray());

        // One row per object, /W [1 4 1]: a type byte, a 32-bit field and a byte. Entry 0 is free; 1, 2, 4 and 6
        // are in use; 3 lives in object stream 4; 5 is this stream itself.
        table[5] = 0xFF;
        Row(1, 0x01, offsets[1]);
        Row(2, 0x01, offsets[2]);
        Row(3, 0x02, 4);
        Row(4, 0x01, offsets[4]);
        Row(5, 0x01, output.Position);
        Row(6, 0x01, offsets[6]);

        Object(5, $"<</Type /XRef /Size 7 /W [1 4 1] /Root 1 0 R /Length {table.Length} >>", table);
        Write($"startxref\n{offsets[5]}\n%%EOF\n");

        return output.ToArray();
    }

    private static PdfAConversionOptions Options() => new()
    {
        ModificationDate = Moment,
        DocumentId = "00112233445566778899AABBCCDDEEFF",
    };

    /// <summary>Builds the smallest JP2 file a test needs: a signature and a header that states the channel count.</summary>
    /// <param name="channels">How many colour channels the <c>ihdr</c> box states.</param>
    /// <returns>The bytes of the file.</returns>
    private static byte[] Jp2(int channels)
    {
        List<byte> header = [0, 0, 0, 0x16, .. "ihdr"u8, 0, 0, 0, 100, 0, 0, 0, 100, (byte)(channels >> 8), (byte)channels, 7, 7, 0, 0, 0];
        List<byte> program = [0, 0, 0, 0x0C, .. "jP  "u8, 0x0D, 0x0A, 0x87, 0x0A, 0, 0, 0, 30, .. "jp2h"u8];

        program.AddRange(header);
        return [.. program];
    }

    private static PdfOutputIntent CmykIntent()
    {
        var bytes = new byte[132];

        bytes[3] = 132;
        bytes[8] = 4;
        Encoding.ASCII.GetBytes("prtr").CopyTo(bytes, 12);
        Encoding.ASCII.GetBytes("CMYK").CopyTo(bytes, 16);
        Encoding.ASCII.GetBytes("acsp").CopyTo(bytes, 36);

        return new PdfOutputIntent
        {
            IccProfile = bytes,
            NumberOfComponents = 4,
            OutputConditionIdentifier = "test CMYK",
        };
    }

    private static async Task<(PdfAConversionResult Result, byte[] Output)> ConvertAsync(
        byte[] source,
        PdfAProfile profile,
        PdfAConversionOptions? options = null)
    {
        using var destination = new MemoryStream();

        var result = await new PdfAWriter().ConvertAsync(
            "source.pdf",
            new MemoryStream(source),
            destination,
            profile,
            options ?? Options(),
            password: null,
            Token);

        return (result, destination.ToArray());
    }

    private static PdfFileReader Open(byte[] bytes) => new(bytes, "converted.pdf", PdfEngineOptions.Default);

    private static PdfDictionary AnnotationOf(byte[] output)
    {
        var reader = Open(output);

        return reader.ResolveDictionary(reader.ResolveArray(reader.Pages[0].Dictionary.Get("Annots"))!.Items[0])!;
    }

    private static long FlagsOf(byte[] output) => AnnotationOf(output).GetInteger("F") ?? -1;

    private static long IntentComponents(byte[] output)
    {
        var reader = Open(output);
        var intent = reader.ResolveDictionary(reader.ResolveArray(reader.Catalog!.Get("OutputIntents"))!.Items[0])!;

        return ((PdfStream)reader.Resolve(intent.Get("DestOutputProfile"))!).Dictionary.GetInteger("N") ?? -1;
    }

    /// <summary>
    /// Builds a one page document whose first annotation is object 5, with its form appearance as object 6 when
    /// it has one. Parts 2 to 4 require that appearance of every annotation that draws (6.3.3-1), with the
    /// exceptions the clause states; part 1 states no such requirement.
    /// </summary>
    /// <param name="annotation">The entries of the annotation dictionary.</param>
    /// <param name="catalogExtra">Extra entries for the catalog, such as a form.</param>
    /// <param name="appearanceDictionary">The <c>/AP</c> entries of the annotation, or <see langword="null"/> for none.</param>
    private static byte[] Annotated(
        string annotation,
        string catalogExtra = "",
        string? appearanceDictionary = "/AP << /N 6 0 R >>")
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Annots [5 0 R] >>");
        builder.AddStream(string.Empty, "0 0 m 1 1 l S"u8.ToArray());
        builder.Add(
            appearanceDictionary is null
                ? $"<< /Type /Annot {annotation} >>"
                : $"<< /Type /Annot {annotation} {appearanceDictionary} >>");

        builder.AddStream("/Type /XObject /Subtype /Form /BBox [0 0 40 40] /Resources << >>", "0 0 m 1 1 l S"u8.ToArray());

        builder.Set(catalog, $"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        return builder.Build(catalog);
    }

    /// <summary>
    /// Builds a one page document that draws <paramref name="content"/>. The optional stream is object 5, which a
    /// resource or an output intent can name.
    /// </summary>
    private static byte[] Plain(
        string content,
        string pageExtra = "",
        string catalogExtra = "",
        (string Entries, byte[] Data)? extra = null)
    {
        var builder = new PdfBuilder();
        var catalog = builder.Reserve();
        var pages = builder.Reserve();

        builder.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R {pageExtra} >>");
        builder.AddStream(string.Empty, Encoding.Latin1.GetBytes(content));

        if (extra is { } stream)
        {
            builder.AddStream(stream.Entries, stream.Data);
        }

        builder.Set(catalog, $"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>");
        builder.Set(pages, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");

        return builder.Build(catalog);
    }
}
