"""Check the guard output from the frozen native assembly and a model source tree."""

import argparse
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("--missing-model-lookup", action="store_true")
    args = parser.parse_args()

    rows = [
        json.loads(line)
        for line in (args.run / "run.jsonl").read_bytes().splitlines()
    ]
    exit_code, = (row["exit"] for row in rows if "exit" in row)
    output = (args.run / "stdout.log").read_text(encoding="utf-8")
    errors = (args.run / "stderr.log").read_text(encoding="utf-8")
    earring_discovered = any(
        line.startswith("native Models.Relics.PaelsEye::AnyCardsPlayedThisTurn ")
        and line.endswith(".WhisperingEarring")
        for line in output.splitlines()
    )
    if not earring_discovered:
        raise SystemExit("Native lookup through Player.Relics.Any was missed")
    if args.missing_model_lookup:
        if exit_code != 1 or "C# direct relic lookups:" not in errors or "Matched " in output:
            raise SystemExit("Guard accepted a model missing the native relic lookup")
    elif exit_code != 0 or "native combat relic lookups in both models." not in output:
        raise SystemExit("Guard rejected the model containing the native relic lookup")
    print("Native relic lookup and model comparison verified.")


if __name__ == "__main__":
    main()
