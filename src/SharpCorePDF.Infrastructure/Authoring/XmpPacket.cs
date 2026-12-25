using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SharpCorePDF.Domain.ValueObjects;

namespace SharpCorePDF.Infrastructure.Authoring;

/// <summary>
/// Builds the XMP packet a PDF/A document carries: the identification of the profile, and the document
/// information mirrored into the properties ISO 19005 requires.
/// </summary>
/// <remarks>
/// <para>
/// The packet is written as UTF-8 and is never compressed, which PDF/A-1 requires and the later parts
/// allow. Every value of the document information dictionary is mirrored here, because a profile
/// requires the two to agree; the caller therefore writes the dictionary from the same values this
/// packet states, rather than converting one into the other afterwards.
/// </para>
/// <para>
/// Only the standard document information keys have a home in the packet. A source's extension schema
/// declarations do: a page's own packet may state a property of a schema the document's packet declares,
/// and replacing the packet without those declarations leaves that property undefined, which the
/// reference validator refuses (6.6.2.3.1-1). The declarations are carried over as the source wrote them.
/// </para>
/// </remarks>
internal static class XmpPacket
{
    /// <summary>The packet identifier every XMP reader recognises.</summary>
    private const string PacketId = "W5M0MpCehiHzreSzNTczkc9d";

    /// <summary>The namespaces the extension schema declarations are written in.</summary>
    /// <remarks>
    /// An XML namespace name is an identifier, not an address: nothing here is requested over the network,
    /// which is why the analyser's rule about the <c>http</c> scheme is switched off for the six names.
    /// </remarks>
#pragma warning disable S5332
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    private static readonly XNamespace Extension = "http://www.aiim.org/pdfa/ns/extension/";

    private static readonly XNamespace Schema = "http://www.aiim.org/pdfa/ns/schema#";

    private static readonly XNamespace Property = "http://www.aiim.org/pdfa/ns/property#";

    private static readonly XNamespace Type = "http://www.aiim.org/pdfa/ns/type#";

    private static readonly XNamespace Field = "http://www.aiim.org/pdfa/ns/field#";
#pragma warning restore S5332

    /// <summary>Builds the XMP packet of a PDF/A document.</summary>
    /// <param name="profile">The profile the document is written for.</param>
    /// <param name="metadata">The document information that is also written as the information dictionary.</param>
    /// <param name="extensionSchemas">The extension schema declarations of the source's packet, or <see langword="null"/>.</param>
    /// <returns>The bytes of the packet, into which the file is embedded.</returns>
    public static byte[] Build(PdfAProfile profile, PdfMetadata metadata, string? extensionSchemas = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        var xml = new StringBuilder(1024);

        xml.Append("<?xpacket begin=\"\uFEFF\" id=\"").Append(PacketId).Append("\"?>\n");
        xml.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"SharpCorePDF\">\n");
        xml.Append(" <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");

        WriteIdentification(xml, profile);
        WriteDublinCore(xml, metadata);
        WriteDocumentProperties(xml, metadata);

        if (!string.IsNullOrEmpty(extensionSchemas))
        {
            xml.Append("  ").Append(extensionSchemas).Append('\n');
        }

        xml.Append(" </rdf:RDF>\n");
        xml.Append("</x:xmpmeta>\n");
        xml.Append("<?xpacket end=\"w\"?>");

        return Encoding.UTF8.GetBytes(xml.ToString());
    }

    /// <summary>Reads the extension schema declarations an XMP packet states for the namespaces other packets use.</summary>
    /// <param name="packet">The packet that declares the schemas — the document's own, which the profile replaces.</param>
    /// <param name="others">The packets of the same document that are kept as they stand, such as a page's.</param>
    /// <returns>The declaration, as XML, or <see langword="null"/> when the packet declares no schema those packets need.</returns>
    /// <remarks>
    /// <para>
    /// A declaration is carried over only for a namespace a kept packet states a property in. A document whose
    /// custom metadata lives in the packet the profile replaces needs no declaration in the result, and one
    /// whose declarations are malformed would otherwise make the result fail where leaving them out conforms:
    /// the corpus carries the pair 6-6-2-3-2-t01-pass-b/-d, whose page states a property of the schema its
    /// document declares, beside 6-6-2-3-3-t01..t04-fail-*, whose broken schemas nothing else uses.
    /// </para>
    /// <para>
    /// The declaration is written fresh around the schema entries that are kept, so a packet that keeps its
    /// schema inside another description (an Adobe-written packet, 6-1-6-t01-pass-a) yields the same clean
    /// block as one that states it apart.
    /// </para>
    /// </remarks>
    public static string? ExtensionSchemas(byte[] packet, IEnumerable<byte[]> others)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(others);

        try
        {
            if (Load(packet) is not { } document)
            {
                return null;
            }

            var used = UsedNamespaces(others);
            var entries = document
                .Descendants(Extension + "schemas")
                .SelectMany(schemas => schemas.Elements(Rdf + "Bag").Elements(Rdf + "li"))
                .Where(entry => SchemaNamespaceOf(entry) is { } uri && used.Contains(uri))
                .Select(entry => new XElement(entry))
                .ToList();

            return entries.Count == 0 ? null : Declaration(entries).ToString(SaveOptions.DisableFormatting);
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Reads an XMP packet as XML.</summary>
    /// <param name="packet">The bytes of the packet.</param>
    /// <returns>The document, or <see langword="null"/> when the bytes are not XML.</returns>
    /// <remarks>A document type declaration is refused, because a packet is data and not a program.</remarks>
    private static XDocument? Load(byte[] packet)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

        using var stream = new MemoryStream(packet, writable: false);
        using var reader = XmlReader.Create(stream, settings);

        return XDocument.Load(reader, LoadOptions.None);
    }

    /// <summary>Reads the namespace a schema entry declares its properties in.</summary>
    /// <param name="entry">One <c>rdf:li</c> of a <c>pdfaExtension:schemas</c> bag.</param>
    /// <returns>The namespace URI, or <see langword="null"/> when the entry states none.</returns>
    private static string? SchemaNamespaceOf(XElement entry) =>
        entry.Element(Schema + "namespaceURI")?.Value is { Length: > 0 } uri ? uri.Trim() : null;

    /// <summary>Reads the namespaces the properties of some packets are written in.</summary>
    /// <param name="packets">The packets.</param>
    /// <returns>The namespaces, as the packets state them.</returns>
    private static HashSet<string> UsedNamespaces(IEnumerable<byte[]> packets)
    {
        var namespaces = new HashSet<string>(StringComparer.Ordinal);

        foreach (var packet in packets)
        {
            if (LoadOrNull(packet) is not { } document)
            {
                continue;
            }

            namespaces.UnionWith(document
                .Descendants()
                .Select(element => element.Name.NamespaceName)
                .Where(name => name.Length > 0));
        }

        return namespaces;
    }

    /// <summary>Reads an XMP packet, or states that the bytes are not one.</summary>
    /// <param name="packet">The bytes of the packet.</param>
    /// <returns>The document, or <see langword="null"/>.</returns>
    private static XDocument? LoadOrNull(byte[] packet)
    {
        try
        {
            return Load(packet);
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Wraps the schema entries that are kept in the description that declares them.</summary>
    /// <param name="entries">The <c>rdf:li</c> entries.</param>
    /// <returns>The description.</returns>
    private static XElement Declaration(IEnumerable<XElement> entries) =>
        new(Rdf + "Description",
            new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
            new XAttribute(Rdf + "about", string.Empty),
            new XAttribute(XNamespace.Xmlns + "pdfaExtension", Extension.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "pdfaSchema", Schema.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "pdfaProperty", Property.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "pdfaType", Type.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "pdfaField", Field.NamespaceName),
            new XElement(Extension + "schemas", new XElement(Rdf + "Bag", entries)));

    /// <summary>Writes the description that identifies the profile.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="profile">The profile.</param>
    private static void WriteIdentification(StringBuilder xml, PdfAProfile profile)
    {
        xml.Append("  <rdf:Description rdf:about=\"\" xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\">\n");
        xml.Append("   <pdfaid:part>")
            .Append(PdfAProfileRules.Part(profile).ToString(CultureInfo.InvariantCulture))
            .Append("</pdfaid:part>\n");
        if (PdfAProfileRules.Revision(profile) is { } revision)
        {
            xml.Append("   <pdfaid:rev>")
                .Append(revision)
                .Append("</pdfaid:rev>\n");
        }

        if (PdfAProfileRules.Conformance(profile) is { } conformance)
        {
            xml.Append("   <pdfaid:conformance>")
                .Append(conformance)
                .Append("</pdfaid:conformance>\n");
        }
        xml.Append("  </rdf:Description>\n");
    }

    /// <summary>Writes the Dublin Core properties the document information mirrors.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="metadata">The document information.</param>
    private static void WriteDublinCore(StringBuilder xml, PdfMetadata metadata)
    {
        if (metadata.Title is null && metadata.Author is null && metadata.Subject is null)
        {
            return;
        }

        xml.Append("  <rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n");

        WriteLocalised(xml, "dc:title", metadata.Title);
        WriteSequence(xml, "dc:creator", metadata.Author);
        WriteLocalised(xml, "dc:description", metadata.Subject);

        xml.Append("  </rdf:Description>\n");
    }

    /// <summary>Writes the PDF and XMP properties the document information mirrors.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="metadata">The document information.</param>
    private static void WriteDocumentProperties(StringBuilder xml, PdfMetadata metadata)
    {
        xml.Append("  <rdf:Description rdf:about=\"\" xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\"");
        xml.Append(" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\">\n");

        WriteSimple(xml, "pdf:Keywords", metadata.Keywords);
        WriteSimple(xml, "pdf:Producer", metadata.Producer);
        WriteSimple(xml, "xmp:CreatorTool", metadata.Creator);
        WriteDate(xml, "xmp:CreateDate", metadata.CreationDate);
        WriteDate(xml, "xmp:ModifyDate", metadata.ModificationDate);
        WriteDate(xml, "xmp:MetadataDate", metadata.ModificationDate);

        xml.Append("  </rdf:Description>\n");
    }

    /// <summary>Writes a simple property, when it has a value.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="name">The qualified property name.</param>
    /// <param name="value">The value.</param>
    private static void WriteSimple(StringBuilder xml, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        xml.Append("   <").Append(name).Append('>')
            .Append(Escape(value))
            .Append("</").Append(name).Append(">\n");
    }

    /// <summary>Writes a property whose value is a date, when it has one.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="name">The qualified property name.</param>
    /// <param name="value">The date.</param>
    private static void WriteDate(StringBuilder xml, string name, DateTimeOffset? value)
    {
        if (value is not { } moment)
        {
            return;
        }

        var text = moment.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        WriteSimple(xml, name, text);
    }

    /// <summary>Writes a property that carries one localised value in an alternative array.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="name">The qualified property name.</param>
    /// <param name="value">The value.</param>
    private static void WriteLocalised(StringBuilder xml, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        xml.Append("   <").Append(name).Append("><rdf:Alt><rdf:li xml:lang=\"x-default\">")
            .Append(Escape(value))
            .Append("</rdf:li></rdf:Alt></").Append(name).Append(">\n");
    }

    /// <summary>Writes a property that carries an ordered sequence of values.</summary>
    /// <param name="xml">The packet being built.</param>
    /// <param name="name">The qualified property name.</param>
    /// <param name="value">The value.</param>
    private static void WriteSequence(StringBuilder xml, string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        xml.Append("   <").Append(name).Append("><rdf:Seq><rdf:li>")
            .Append(Escape(value))
            .Append("</rdf:li></rdf:Seq></").Append(name).Append(">\n");
    }

    /// <summary>Escapes the characters XML reserves.</summary>
    /// <param name="value">The text to escape.</param>
    /// <returns>The escaped text.</returns>
    private static string Escape(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("'", "&apos;", StringComparison.Ordinal);
}
