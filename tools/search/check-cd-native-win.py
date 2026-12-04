"""Assert that both CD replay arms execute a complete win in the native host."""

import argparse
import json
from pathlib import Path
import re


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("batch", type=Path, help="565 probe batch with both CD arms")
    parser.add_argument("--dop", required=True, type=int)
    args = parser.parse_args()

    all_won = True
    for arm in ("baseline", "card"):
        run = args.batch / f"CDQAU33UMPJ6-{arm}"
        route = json.loads((run / "result.json").read_bytes())
        output = (run / "stdout.log").read_text(encoding="utf-8", errors="replace")
        actions = [
            json.loads(line)
            for line in (run / "native-actions.jsonl").read_text(encoding="utf-8").splitlines()
        ]
        summaries = re.findall(
            r"^NATIVE_PREFIX actions=(\d+) active=(True|False) won=(True|False) hp=(\d+)$",
            output,
            re.MULTILINE,
        )
        if len(summaries) != 1:
            raise ValueError(f"{arm}: expected one native replay summary")
        count, active, won, hp = summaries[0]
        completed = route["count"] == len(actions) == int(count) and active == "False"
        passed = (
            completed
            and route["Dop"] == args.dop
            and route["Complete"]
            and route["Won"]
            and won == "True"
            and int(hp) > 0
        )
        all_won &= passed
        turn = actions[-1]["turn"] if actions else None
        print(
            f"{arm}: DOP={route['Dop']} complete={completed} turn={turn} "
            f"native_won={won} hp={hp} actions={count} result={'PASS' if passed else 'FAIL'}"
        )
    return 0 if all_won else 1


if __name__ == "__main__":
    raise SystemExit(main())
