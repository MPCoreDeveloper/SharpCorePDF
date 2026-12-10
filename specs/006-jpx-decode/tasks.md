# Tasks: JPEG 2000 (`JPXDecode`) Image Decoding

**Feature**: `006-jpx-decode` | **Plan**: [plan.md](./plan.md) | **Spec**: [spec.md](./spec.md)

**Tests**: required. Constitution IV and the spec make a test that fails on revert part of every behaviour
change. Phase A's tests are runnable here; Phase B's tests need the committed fixtures and `opj_decompress`
that are named with them and are **not** runnable in this environment.

**Split**: Phase A (framing and recognition) is delivered by this increment. Phase B (sample reconstruction) is
open and unclaimed — a task is checked only when its evidence exists.

## Phase A — framing and recognition (delivered)

- [x] **T001** `src/SharpCorePDF.Infrastructure/Pdf/JpxCodestream.cs` — new internal parser: JP2 box walk
  (`jP  ` signature, `ftyp`, `jp2h`, `jp2c`) and codestream main header (`SOC`, `SIZ`, `COD` up to `SOT`).
  Returns a small internal value (width, height, components, precision, wavelet, component transform,
  decomposition levels, container-or-raw) or `false`. Bounds-checked span reads; never throws.
- [x] **T002** `src/SharpCorePDF.Infrastructure/Pdf/PdfImageFilters.cs` — `Normalize` maps `JPX` to
  `JPXDecode`; the pass-through branch classifies a `JPXDecode` payload with the parser: broken → `Failed`
  (damaged), well-formed → unchanged (undecoded, stored bytes). No pixel decode yet.
- [x] **T003** `tests/SharpCorePDF.Tests/PdfJpxFilterTests.cs` — hand-built markers: a 16×16 one-component
  8-bit reversible codestream, a three- and four-component variant, a JP2 wrapper around the same `jp2c`, a
  truncated stream, a bad signature, and each parsed field asserted. The class also reads the five
  OpenJPEG-written fixtures under `Assets/jpx` (grayscale, RGB, lossy, tiled, raw codestream) and asserts
  their framing, plus the extended-length, box-to-end and malformed-marker branches.
- [x] **T004** `tests/SharpCorePDF.Tests/PdfJpxFilterTests.cs` — through `PdfImageFilters.Decode`: a
  well-formed `JPXDecode` stream stays `IsDecodable = false`, `Failed = false`; a broken one is
  `Failed = true`; the `JPX` abbreviation is recognised.
- [x] **T005** `docs/manual/src/08-inspection.md` — the filter table says `JPXDecode` is *recognised and framed*
  (geometry, components, precision) but not yet decoded to pixels, and a broken one is damage.
- [x] **T006** `docs/parity.md` row 14 — the evidence cell records Phase A and states plainly that
  `JPXDecode` pixels remain Phase B.
- [x] **T007** `CHANGELOG.md` `[Unreleased] → Added` — the recognition and damage-classification entry.
- [x] **T008** `docs/adr/0005-image-filter-decoders.md` — the status table notes Phase A landed and Phase B is
  the remaining slice.
- [x] **T009** Build and tests: `dotnet build .\SharpCorePDF.slnx -c Release` zero warnings on both legs, and
  the new tests green on both legs.

## Phase B — sample reconstruction (open, not delivered)

- [x] **T010** `tests/SharpCorePDF.Tests/Assets/jpx/` — five fixtures written by OpenJPEG through Pillow
  13.0.0 (grayscale, RGB, lossy, tiled, raw J2K) with the pixels Pillow decodes from each committed beside
  them (`*.expected.bin`). `opj_decompress` is not installed here, so Pillow's OpenJPEG decode is the
  reference; the generator and values are recorded in ADR-005.
- [x] **T011** `src/SharpCorePDF.Infrastructure/Pdf/JpxMqTables.cs` + `JpxMqDecoder.cs` — the MQ arithmetic
  decoder (Annex C; port of OpenJPEG `mqc.c`). The table's first thirteen states are checked against
  OpenJPEG's rows, a two-zero-byte block decodes to a hand-computed first symbol, and a stream decodes past
  its end to the artificial terminator. The definitive fixture comparison lands with T012/T013.
- [x] **T011b** `src/SharpCorePDF.Infrastructure/Pdf/JpxContextLabels.cs` — the Annex D context labels
  (zero coding, sign, magnitude refinement and sign prediction), ported from OpenJPEG's
  `t1_generate_luts.c`/`t1.c` and pinned by `JpxContextLabelsTests` (46 cases). Consumed by the T012 passes.
- [ ] **T012** same file — tier-1 passes (significance propagation, magnitude refinement, cleanup, run-length;
  port `t1.c`), pinned against the same fixture.
- [ ] **T013** same file — tier-2 packet parsing and code-block tag trees (port the header and tag-tree code
  in `t2.c`).
- [ ] **T014** same file — inverse quantization and inverse 5/3 lifting (port `dwt.c`); bit-exact against the
  reference on the reversible fixtures.
- [ ] **T015** same file — inverse 9/7 lifting (port `dwt.c`); within two levels against the reference on the
  irreversible fixtures.
- [ ] **T016** same file — inverse RCT/ICT when `COD` states a component transform.
- [ ] **T017** `src/SharpCorePDF.Infrastructure/Pdf/ImagePixels.cs` — route decoded JPX samples into
  `Gray8`/`Rgb24`/`Cmyk32` under the inline and `MaxDecodedStreamBytes` budgets.
- [ ] **T018** tests — grayscale, RGB, four-component, tiled, truncated-refusal and budget cases, each reading
  the produced document back through `PdfDocumentReader`.
- [ ] **T019** `docs/parity.md` row 14 — move the pixel claim to Evidenced with the test names and the
  `opj_decompress` run; `CHANGELOG.md` entry; scoped Stryker run over `PdfFilters.Jpx.cs` with survivors read.
