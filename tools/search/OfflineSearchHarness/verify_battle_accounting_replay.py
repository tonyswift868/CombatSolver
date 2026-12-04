"""Prepare BattleAccounting replay cases or check their HostLock run journals."""
import argparse
import json
from pathlib import Path


def prepare(fixtures, inputs):
    inputs.mkdir(parents=True, exist_ok=True)
    opening = json.loads((fixtures / "conch-elite.json").read_text(encoding="utf-8"))
    opening["Scenario"]["BattleAccounting"] = True
    empty = json.loads((fixtures / "death-save-tail.json").read_text(encoding="utf-8"))
    empty["Scenario"]["BattleAccounting"] = True
    empty["Steps"] = []
    for name, case in (("accounting-turn-setup", opening), ("accounting-empty", empty)):
        (inputs / f"{name}.json").write_text(json.dumps(case, indent=2) + "\n", encoding="utf-8")


def result(runs, name):
    case = runs / name
    journal = (case / "run.jsonl").read_text(encoding="utf-8-sig").splitlines()
    exit_code, = (row["exit"] for row in map(json.loads, journal) if "exit" in row)
    return exit_code, (case / "stdout.log").read_text(encoding="utf-8").splitlines()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="Output inputs directory or existing per-case run directory")
    parser.add_argument("--prepare", type=Path, metavar="LOCKSTEP_FIXTURES")
    args = parser.parse_args()
    if args.prepare:
        prepare(args.prepare, args.directory)
        return

    exit_code, lines = result(args.directory, "accounting-turn-setup")
    if (exit_code != 0 or "[PASS] First-turn setup matches native." not in lines
            or not any(line.startswith("[ACCOUNTING] step 0 SetupPlayerTurn ") for line in lines)):
        raise SystemExit("TurnSetup must pass and compare the native, C# and Rust battle accounting.")
    exit_code, lines = result(args.directory, "accounting-empty")
    if (exit_code != 1 or "[REPRODUCED] The declared BattleAccounting assertion did not run." not in lines
            or any(line.startswith(("[PASS]", "[ACCOUNTING]")) for line in lines)):
        raise SystemExit("An empty replay must refuse an unchecked BattleAccounting assertion.")
    print("Battle accounting replay expectations passed.")


if __name__ == "__main__":
    main()
