#!/usr/bin/env python3
"""Checks the merge budgets of docs/measurements.md against a tools/SharpCorePDF.Measure --json run.

The gates are the restated ones (docs/measurements.md, "The restatement is adopted"): a source costs at most
1 ms of fixed overhead, and the allocations of a large merge stay within 2.5x the input bytes. The harness
already prints both on its gate line; this reads the JSON it writes so a scheduled job can fail on them
instead of a person reading a table.

The allocation gate is asked of the rows whose input is at least --large-input-bytes (50 MB by default). On
the 1 MB rows the ratio is dominated by the per-source floor - 150 sources of 6.7 KB allocate about nine times
their input, which is the fixed cost of planning a document and not waste - so a ratio gate over every row
would be a gate on the wrong quantity. The per-source gate is the one those rows answer.

The numbers are wall-clock on a shared machine. Run it where the machine is quiet, and read a failure as a
number to look at rather than as a verdict: docs/measurements.md records the spread this harness shows.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

LABEL = re.compile(r"^\s*(\d+)\s+sources?\s+x\s+.*?\((?P<kind>[^)]+)\)\s*$")


def read_rows(path: Path) -> list[dict]:
    """Reads the rows of one measure run."""
    document = json.loads(path.read_text(encoding="utf-8"))

    return list(document.get("rows", []))


def parse_label(row: dict) -> tuple[int, str] | None:
    """Reads the source count and the kind of a row from its label."""
    match = LABEL.match(row.get("label", ""))
    if match is None:
        return None

    return int(match.group(1)), match.group("kind")


def check(rows: list[dict], args: argparse.Namespace) -> int:
    """Prints one line per gate and returns 0 when all of them hold."""
    failures = 0

    large = [row for row in rows if row["inputBytes"] >= args.large_input_bytes]
    if not large:
        print("FAIL: the report holds no row at or above the large input size, so nothing was measured")
        return 1

    for row in large:
        held = row["allocatedRatio"] <= args.max_allocations_ratio
        failures += 0 if held else 1
        print(
            f"{'PASS' if held else 'FAIL'} allocations {row['allocatedRatio']:.2f}x of input "
            f"(budget {args.max_allocations_ratio:.2f}x) - {row['label'].strip()}"
        )

    files = {}
    for row in rows:
        parsed = parse_label(row)
        if parsed is not None and parsed[1] == "files":
            files.setdefault(row["inputBytes"], {})[parsed[0]] = row

    if not any(1 in group for group in files.values()):
        print("FAIL: the report holds no one-source row, so the per-source overhead cannot be measured")
        return failures + 1

    for input_bytes, group in sorted(files.items()):
        base = group.get(1)
        if base is None:
            continue

        for count, row in sorted(group.items()):
            if count <= 1:
                continue

            per_source = (row["elapsedMs"] - base["elapsedMs"]) / (count - 1)
            held = per_source <= args.max_per_source_ms
            failures += 0 if held else 1
            print(
                f"{'PASS' if held else 'FAIL'} {per_source:.2f} ms per extra source "
                f"(budget {args.max_per_source_ms:.2f} ms) - {row['label'].strip()}"
            )

    for row in rows:
        if "corpus doc" not in row.get("label", ""):
            continue

        held = row["throughputMBs"] >= args.min_throughput_mbs
        failures += 0 if held else 1
        print(
            f"{'PASS' if held else 'FAIL'} {row['throughputMBs']:.1f} MB/s "
            f"(budget {args.min_throughput_mbs:.1f} MB/s) - {row['label'].strip()}"
        )

    print("perf budget: every gate holds" if failures == 0 else f"perf budget: {failures} gate(s) failed")

    return 0 if failures == 0 else 1


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Checks the merge budgets against one measure run.")
    parser.add_argument("report", type=Path, help="the JSON tools/SharpCorePDF.Measure --json wrote")
    parser.add_argument("--max-allocations-ratio", type=float, default=2.5)
    parser.add_argument("--max-per-source-ms", type=float, default=1.0)
    parser.add_argument("--min-throughput-mbs", type=float, default=15.0)
    parser.add_argument(
        "--large-input-bytes",
        type=int,
        default=50_000_000,
        help="the smallest total input the allocation gate is asked of (default: 50 MB)",
    )
    args = parser.parse_args(argv)

    return check(read_rows(args.report), args)


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
