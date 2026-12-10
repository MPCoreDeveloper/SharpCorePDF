# Quickstart: verifying `006-jpx-decode`

**Feature**: `006-jpx-decode` | **Plan**: [plan.md](./plan.md)

This increment is Phase A — JPEG 2000 **framing and recognition**. Phase B (pixels) is open; see
[tasks.md](./tasks.md). Everything below is runnable on a clean checkout.

## 1. Build, both legs, zero warnings

```powershell
dotnet build .\SharpCorePDF.slnx -c Release
```

Expected: `0 Warning(s) 0 Error(s)`. A warning is a regression; fix it, do not suppress it.

## 2. The new tests

```powershell
dotnet test .\tests\SharpCorePDF.Tests\SharpCorePDF.Tests.csproj -p:TargetFramework=net11.0 --filter "FullyQualifiedName~PdfJpxFilterTests"
dotnet test .\tests\SharpCorePDF.Tests\SharpCorePDF.Tests.csproj -p:TargetFramework=net10.0 -r win-x64 --filter "FullyQualifiedName~PdfJpxFilterTests"
```

What they prove, and what fails if T001/T002 is reverted:

- A hand-built raw codestream (`SOC`+`SIZ`+`COD`+`SOT`) parses to its stated width, height, component count,
  precision and wavelet.
- A JP2 container (`jP  `+`ftyp`+`jp2h`+`jp2c`) around the same codestream parses to the same values.
- Five fixtures OpenJPEG wrote through Pillow 13.0.0 — grayscale reversible, RGB reversible, RGB lossy, a
  tiled 16 × 16 image in 8 × 8 tiles, and a bare J2K codestream — under `Assets/jpx` parse to their stated
  geometry, component count, precision and wavelet. Regenerate them with
  `uv run --with pillow python docs/tools/make_jpx_fixtures.py`; each carries the pixels Pillow decodes from it
  beside it for Phase B.
- A truncated stream, a bad signature and a zero-size `SIZ` each return `false` and never throw.
- Through `PdfImageFilters.Decode`, a well-formed `JPXDecode` stream keeps `IsDecodable = false` and
  `Failed = false` (undecoded, stored bytes), while a broken one is `Failed = true` (damage). The `JPX`
  abbreviation is recognised.

## 3. The behaviour a caller sees

```csharp
var images = await reader.ReadImagesAsync(source);
foreach (var image in images.Items)
{
    // A well-formed JPEG 2000 image: the filter is named, the bytes are returned, no pixels yet.
    // A broken one: the read still completes, with ImageDataUnreadable in the warnings.
    Console.WriteLine($"{image.Id}: {image.Filter} decodable={image.IsDecodable}");
}
```

## 4. What this increment does not do

It does not produce `DecodedPixels` for a `JPXDecode` image. That is Phase B (T010–T019), which needs
committed fixtures and an `opj_decompress` reading and is deliberately left open rather than claimed. A
reviewer should read `docs/parity.md` row 14 and the manual's filter table and find that sentence, not a
pixel claim this tree cannot evidence.
