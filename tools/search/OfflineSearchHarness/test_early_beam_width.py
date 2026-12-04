"""Compare GA-00's actual W300 paid-potion retention widths from offline host traces.

Run with the C# and Rust evidence directories for the same frozen root.
Each probe logs the width argument at the retention call, not the retained count.
"""

import argparse
import json
from pathlib import Path
import re


ROOT = "GA-IRONCLAD-ELITE-00"
WIDTH = re.compile(
    r"\[EARLY WIDTH\] pass=(\d+) base=(\d+) mode=(\w+) paid=(\w+) "
    r"layer=(\d+) site=([\w-]+) width=(\d+)(?: |$)"
)


def paid_second_stage(run: Path, stream: str) -> dict[tuple[int, str], set[int]]:
    data = json.loads((run / "outcomes.json").read_text(encoding="utf-8-sig"))
    fight, = data["outcomes"]
    if fight["fight_id"] != ROOT or fight["hard_errors"]:
        raise ValueError(f"{run}: expected a completed {ROOT} search with no technical errors")

    widths: dict[tuple[int, str], set[int]] = {}
    passes = set()
    for line in (run / stream).read_bytes().splitlines():
        if not line.startswith(b"[EARLY WIDTH]"):
            continue
        match = WIDTH.match(line.decode("ascii"))
        if match is None:
            raise ValueError(f"{run}: malformed width observation {line!r}")
        ordinal, base, mode, paid, layer, site, width = match.groups()
        if base == "300" and mode == "SetupAndSurvival" and paid.lower() == "true":
            passes.add(ordinal)
            if int(layer) < 3 and site in ("mid", "shortlist", "boundary"):
                widths.setdefault((int(layer), site), set()).add(int(width))
    if len(passes) != 1:
        raise ValueError(f"{run}: expected one W300 SetupAndSurvival paid-potion pass, got {passes}")
    return widths


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("managed_run", type=Path)
    parser.add_argument("rust_run", type=Path)
    args = parser.parse_args()

    stamp = f"{ROOT}.root-stamp.txt"
    opening = (args.managed_run / stamp).read_bytes()
    if not opening or opening != (args.rust_run / stamp).read_bytes():
        raise ValueError("The frozen native opening differs between the two runs")

    managed = paid_second_stage(args.managed_run, "stdout.log")
    rust = paid_second_stage(args.rust_run, "stderr.log")
    failures = []
    for layer in range(3):
        for site, widened_width in (("mid", 375), ("shortlist", 900), ("boundary", 450)):
            key = layer, site
            expected = {widened_width}
            csharp = managed.get(key, set())
            actual = rust.get(key, set())
            detail = f"T{layer + 1} {site}: C# {sorted(csharp)}, Rust {sorted(actual)}"
            print(detail)
            if csharp != expected or actual != csharp:
                failures.append(detail)
    if failures:
        raise AssertionError("W300 paid-potion retention mismatch\n" + "\n".join(failures))


if __name__ == "__main__":
    main()
