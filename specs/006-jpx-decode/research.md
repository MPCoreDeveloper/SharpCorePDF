# Research: JPEG 2000 (`JPXDecode`) decoding

**Feature**: `006-jpx-decode` | **Date**: 2026-11-28 | **ADR**: [`ADR-005`](../../docs/adr/0005-image-filter-decoders.md)

## What a JPEG 2000 codestream contains

A PDF `JPXDecode` payload is one of two framings around the same data:

- **A raw codestream.** Starts with `SOC` (`FF4F`), then the main header: `SIZ` (geometry, tile size, one
  `Ssiz`/`XRsiz`/`YRsiz` triple per component), `COD` (progression order, layers, multiple-component transform,
  decomposition levels, code-block size, the wavelet: `1` = 5/3 reversible, `0` = 9/7 irreversible), `QCD` and
  optional `COC`/`QCC`/`RGN`/`POC`, then one or more tile-parts (`SOT`, `SOD`, entropy data, `EOC`).
- **A JP2 container.** A sequence of ISO base-media boxes: the `jP  ` signature (`0D 0A 87 0A`), `ftyp`,
  `jp2h` (holding `ihdr` and `colr`), and `jp2c`, which carries the raw codestream above.

The `SIZ` marker is authoritative for geometry and component count; `ihdr` repeats part of it. The `COD`
marker's `SPcod` transform byte is what tells a reader whether the samples are reversible (bit-exact) or lossy
(tolerance).

## Phase A: what the main header is enough to know

Before a single sample is decoded, the main header answers every question Phase A needs: width, height,
component count, per-component precision (`Ssiz` low seven bits plus one), tiling, whether the wavelet is
reversible, whether a multiple-component transform is stated, and the decomposition levels. That is enough to
classify a payload as *framing that this library understands but does not yet turn into pixels* versus
*framing that is broken*. It is also exactly the state Phase B needs as its starting point, so the parser is
not throwaway scaffolding.

## Phase B: why the samples are a large, separate effort

Reconstructing samples is not a bolt-on to the header walk. It needs, in order:

1. **Tier-2 packet parsing** — precincts, packet headers, code-block inclusion and tag trees.
2. **Tier-1 entropy decoding** — the MQ arithmetic decoder (ISO/IEC 15444-1 Annex C) with the context labels
   of Annex D, the significance-propagation, magnitude-refinement and cleanup passes, the run-length mode, and
   the vertical-stripe coefficient scan. This is the part that is famously easy to get "almost right": a wrong
   context label or a wrong termination rule still decodes every code-block and leaves a few coefficients one
   or two steps out.
3. **Inverse quantization** and the **inverse 5/3 or 9/7 lifting** across the decomposition levels and tiles.
4. **Inverse RCT/ICT** when `COD` states a multiple-component transform, so the samples are RGB rather than
   Y/Cb/Cr.

Each step has an exact answer only against an independent decoder, which is why ADR-005's acceptance is
"reversible bit-exact, irreversible within two levels **against `opj_decompress`**".

## The decision this increment records

- **Hand-written, no package.** ADR-005 already decided this; a package (`SkiaSharp`, `ImageSharp`,
  `Magick.NET`) breaks ADR-001 and the AOT claim, and shelling out to `opj_decompress` is not a library.
- **Phase A ships now; Phase B is planned.** Phase A is verifiable tonight with hand-built marker bytes and no
  external tool. Phase B cannot be *accepted* here: `opj_compress`/`opj_decompress` are not installed in this
  environment (checked: `dotnet`, `python`, `uv` are present; OpenJPEG is not), so a bit-exact claim would be a
  claim without a measurement — the one thing principle IV and the constitution forbid.
- **Damage versus unsupported is the observable Phase A changes.** Today a `JPXDecode` image is always
  `ImageFilterUnsupported` with `IsDecodable` cleared. After Phase A a structurally broken codestream is
  `ImageDataUnreadable` (it *is* damaged), while a well-formed one stays `ImageFilterUnsupported` until Phase B
  gives it pixels. That mirrors the `1.4.0` fix that stopped an unknown filter name being reported as damage.

## Fixtures for the JPX slice (committed 2026-11-28)

The framing slice starts from real files, not from a description. Five fixtures were written by OpenJPEG
through **Pillow 13.0.0** and committed under `tests/SharpCorePDF.Tests/Assets/jpx`, each with the pixels
Pillow decodes from it beside it (`*.expected.bin`): grayscale reversible, RGB reversible, RGB irreversible,
a tiled 16 × 16 image in 8 × 8 tiles, and a bare J2K codestream with no JP2 container. `PdfJpxFilterTests`
asserts the geometry, components, precision and wavelet of each, so the parser is validated against an
independent encoder.

`opj_compress` and `opj_decompress` are not installed on this workstation; Pillow's JPEG 2000 support *is*
OpenJPEG, so its encoder and decoder stand in for the two commands, which is the same evidence path the JPEG
and CCITT slices used. The fixtures' provenance and values are recorded in
[`ADR-005`](../../docs/adr/0005-image-filter-decoders.md).

The sample decoder (Phase B) is held to the same fixtures: a reversible codestream must match
`*.expected.bin` bit for bit, an irreversible one within two levels. A four-component and a truncated fixture
are still to add when that slice starts.

## Port plan for the entropy decoder (next session)

The sample reconstruction is a **port, not an invention**. The reference is OpenJPEG (the codec Pillow's
JPEG 2000 support already is), so the fixtures and the decoder share one implementation in spirit, and the
fixtures' `*.expected.bin` are the acceptance. The files, in the order the work follows:

| OpenJPEG file | What it carries | Where it goes |
| --- | --- | --- |
| `src/lib/openjp2/mqc.c`, `mqc.h` | the MQ arithmetic decoder (Annex C): the 47-state Qe table, `bytein` and `renorm` | `JpxMqTables.cs` + `JpxMqDecoder.cs` (done, T011) |
| `src/lib/openjp2/t1_generate_luts.c` | the tier-1 context labels (Annex D): zero-coding, sign and magnitude contexts, `lut_spb` | ported as the same generator logic, not a hand-typed table |
| `src/lib/openjp2/t1.c` | the three bit-plane passes and the vertical-stripe scan | the same partial |
| `src/lib/openjp2/t2.c` | packet headers, tag trees, the pass-count VLC and `Lblock` | `JpxPacketReader` |
| `src/lib/openjp2/dwt.c` | the inverse 5/3 and 9/7 lifting | `PdfFilters.Jpx.cs` |
| `src/lib/openjp2/tcd.c` | tile-part assembly and the subband/geometry mapping | `JpxTileReader` |

**Open question that must be resolved first.** A first reading of `t1.c`'s pass macros gives `oneplushalf =
(1<<bpno) | (1<<(bpno-1))` for a newly significant coefficient and `poshalf = 1<<(bpno-1)` for a refinement,
and `tcd.c` then does `sample = clamp(data + 128, -128, 127)`. Worked by hand on a coefficient of magnitude 6
at bit-plane 2, that model reconstructs 7, which does not match the fixture's sample (134). So the port must
begin by pinning `numbps` (from QCD) and the exact reconstruction/level-shift interplay against the fixture —
not by transcribing `t1.c` and hoping. Guessing this is precisely the "a few coefficients one or two levels
out" failure ADR-005 warns about, so T012 stays open rather than half-shipped.

A later read found the shape of the missing piece: `opj_t1_clbl_decode_processor`
(`t1.c`, the `cblk->decoded_data` branch) divides every decoded coefficient by **2** when `qmfbid == 1`
(reversible), and scales by `0.5 * band->stepsize` when it is not. So the tier-1 values are in a **doubled
domain**, and the DC level shift in `tcd.c` follows that division — the coefficients the fixture codes are not
`sample − 128` but a doubled form of it. The port must therefore pin three things together against the fixture:
the doubled tier-1 domain, the `/2` (reversible) or `0.5 × stepsize` (irreversible), and the level shift. That
is where a focused port starts; it is a one-evening piece of work for someone holding all three files open at
once, and it is the wrong thing to guess.

**Why this is a separate, focused effort.** It is roughly two thousand lines of transcoded C, and its
acceptance is bit-exact against `*.expected.bin`. This repository only meets that by running the comparison
and correcting the last coefficient — not by reading the algorithm once. A guessed context table would still
decode every code-block and leave a few samples one or two levels out, which is exactly the failure ADR-005
warns about. So the slice stays open rather than half-shipped. The first milestone is the grayscale reversible
`decomp = 0` fixture (`jpx-gray-reversible.jp2`, `jpx-gray-raw.j2k`), which needs no wavelet, no component
transform and a single code-block — the smallest honest end-to-end target.

## Risks

| # | Risk | Mitigation |
| --- | --- | --- |
| R1 | Phase B's MQ/tier-1 decoder is accepted without an external reading | The tasks require the `opj_decompress` fixture and its recorded output before the row moves off `Partial`. |
| R2 | Phase A's parser over-trusts a marker length and reads out of bounds | Every read is a `ReadOnlySpan<byte>` bounds-checked slice; a short or lying length returns `false`, never throws. |
| R3 | A valid JPX is mis-reported as damaged by the new branch | The tests build a well-formed codestream and assert `Failed` stays `false`; only a broken one flips it. |
| R4 | The new internal value is unused outside tests and draws an analyzer finding | `PdfImageFilters.Decode` reads the parsed geometry/components in its validation, and the build's zero-warning bar catches anything left. |
| R5 | Scope creep into encoding or CSS/JPX colour tuning | The spec and ADR-005 both keep encoding, OPJ and colour management out; a slice that needs them gets its own ADR. |
