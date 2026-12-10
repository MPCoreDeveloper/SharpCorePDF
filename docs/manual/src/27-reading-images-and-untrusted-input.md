# 27. Reading Images and Untrusted Input

> **Availability.** This chapter documents what `1.8.0` added to the read side and what `1.9.0` adds to it:
> the image filters the reader decodes, how a colour space turns samples into a `PixelFormat`, the bounds and
> hardening that keep a file the library did not write from reading as an instruction to allocate, and — new
> in `1.9.0` — the JPEG 2000 framing that turns a `JPXDecode` payload from an unknown filter into a described
> image.

Chapter 8 introduced `IPdfContentReader.ReadImagesAsync` and the `DecodedPixels` a read may carry; this
chapter is the reference for what those pixels are. Chapter 17 is the other half of the picture: the
formats a page can be given. This is what a page can take back.

## Filters that yield pixels

`ReadImagesAsync` reports one entry per distinct image object a page range paints. `Data` carries the
stored payload when it fits the inline budget, `IsDecodable` says whether the reader could decode it, and
`DecodedPixels` carries the samples when it could. `PixelFormat` says how to read them:

| `PixelFormat` | Bytes per pixel | What they are |
| --- | --- | --- |
| `Gray8` | 1 | one grey sample per pixel |
| `Rgb24` | 3 | red, green and blue, in that order |
| `Cmyk32` | 4 | four device samples left as CMYK, with no ink conversion and no ICC transform |

Which filters reach pixels:

| Filter | What it decodes | Pixels |
| --- | --- | --- |
| none, `FlateDecode`, `LZWDecode`, `ASCIIHexDecode`, `ASCII85Decode` | the samples themselves | as the colour space states |
| `RunLengthDecode` | PackBits runs, stopping at the end-of-data byte or the end of the stream | as the samples state |
| `CCITTFaxDecode` | Group 3 (one- and two-dimensional) and Group 4 bilevel fax; `K`, `Columns`, `Rows`, `BlackIs1`, `EncodedByteAlign` and `EndOfLine` are honoured | `Gray8` |
| `DCTDecode` | baseline and extended sequential, and progressive JPEG; a subsampled component is upsampled with libjpeg's 3:1 fancy filter | `Gray8`, `Rgb24` (YCbCr converted), `Cmyk32` (Adobe YCCK) |
| `JPXDecode`, `JPX` | the JP2 container and the codestream main header — geometry, components, precision, wavelet, component transform — and not the samples | none (see below) |
| `JBIG2Decode` | nothing; the payload is passed through | none |

An image behind a filter the reader does not decode is not an error. `Data` still carries the stored
bytes, `IsDecodable` is false, and the result carries an `ImageFilterUnsupported` warning. A filter name
the library has never seen gets the same answer, which keeps an unsupported filter distinct from damaged
bytes rather than folding the two together.

### What `JPXDecode` answers today

A JPEG 2000 payload is framed before any sample is decoded. The reader walks the JP2 boxes (`jP  `, `ftyp`,
`jp2h`/`ihdr`, `jp2c`), or for a bare codestream reads the main header up to `SOT`, which gives the image and
tile sizes, the component count with each component's precision and subsampling, the progression order, the
layer count and the decomposition levels, whether the wavelet is the reversible 5/3 or the irreversible 9/7,
and whether a component transform is stated.

That changes exactly one answer a caller sees. A codestream that identifies itself as JPEG 2000 and is
well-formed still comes back with `IsDecodable` false and an `ImageFilterUnsupported` warning, because the
samples are the next slice; a codestream that identifies itself and is broken is reported with
`ImageDataUnreadable` — damage rather than an unsupported feature, which is the distinction a caller needs
when deciding whether to ask for the file again. A payload that is not recognisably JPEG 2000 keeps the older,
safer answer.

Decoding the samples — the tier-1 and tier-2 passes, the inverse wavelets and the reversible or irreversible
colour transform — is not claimed by this edition.
[`docs/adr/0005-image-filter-decoders.md`](../../adr/0005-image-filter-decoders.md) records the acceptance
criteria it will be judged by, and `docs/parity.md` row 14 states where the row stands.

## Colour spaces, and when a sample becomes a colour

Samples alone do not make a picture: the colour space decides what a byte means. The reader resolves
`/ColorSpace` through the document. `DeviceGray`, `DeviceRGB` and `DeviceCMYK` are followed directly; an
`[/Indexed base hival lookup]` array is followed to the palette it points at, a stream or a string decoded
through the same filters as any payload; and an `[/ICCBased profile]` array is read for the component count
its `/N` states. A sample narrower than a byte is widened to the scale of its depth, so a four-bit grey
image yields one byte per pixel rather than a row read as a continuous bit stream.

Four shapes stay payloads, and the record says which one it is: a `Separation`, `DeviceN` or `Lab` space,
sixteen bits per sample, a palette whose index runs past its own table, and an image that states no extent.
Turning any of them into pixels would be a colour or a scale decision the file has not made.

## The bounds that make an untrusted file safe

Reading a file you did not write is the library's hardest case, and `PdfEngineOptions` carries the limits
that bound it:

| Option | Default | Bounds |
| --- | --- | --- |
| `MaxSourceBytes` | 256 MiB | the input itself |
| `MaxDecodedStreamBytes` | 128 MiB | what one stream may decode to, because Flate reaches about a thousand to one |
| `MaxInlineContentBytes` | 256 KiB | the bytes a read record carries inline; above it `Data` is null and `ByteLength` still tells the truth |
| `MaxNestingDepth` | 100 | how deep the page tree, the form tree, object streams and a stream chain may go |
| `MaxFormPaintsPerPage` | 100,000 | how many times one page may paint a form XObject, across every level of forms inside forms |

A page that reaches `MaxFormPaintsPerPage` is read as far as it got and carries a
`FormPaintLimitExceeded` warning. A stream that would decode past `MaxDecodedStreamBytes` stops there
rather than growing the process. A stream chain followed past `MaxNestingDepth` is found by its
`endstream` keyword instead of recursing. None of the limits is a quality setting: they are the line
between a large document and a hostile one, and raising one is a decision about the files you accept.

## Hardening the read

`1.8.0` closes a set of defects that fuzzing, independent readers and the veraPDF corpus found in the read
path. The signature validator no longer accepts a byte range that leaves a writable gap around the signed
bytes; the decompressors and the object-stream reader no longer size an allocation from a number the file
states before checking it; a deep or looping outline, a form that paints without end and a hybrid-reference
file all read to a bound rather than ending the process. None of it changes the API. Where the bytes
cannot be trusted the reader refuses them, and it reports the refusal through the same `PdfWarningKind`
vocabulary Chapter 9 describes.

## What a caller should do

- Ask for pixels when you need them. `ReadImagesAsync` decodes each distinct image object once, however
  many pages draw it, but a range that paints a hundred photographs still decodes a hundred payloads.
- Treat `DecodedPixels` being null as an answer, not a failure. It means the bytes are there and the
  samples are not being turned into a picture by this reader, which is a different statement from damage.
- Treat the `Kind` of a warning as the contract, never the wording of its message. The set of kinds is
  open, so a `switch` that handles the ones you know and falls through on a `default` keeps working.