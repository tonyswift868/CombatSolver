"""Check C# against the frozen eight-candidate native seven-window replay."""

import argparse
import json
from pathlib import Path


def verify(evidence: Path) -> None:
    def read(run):
        return json.loads((evidence / run / "parsed.json").read_text(encoding="utf-8"))[
            "seven-window"
        ]

    native = read("order-data-native")["native"]
    assert (native["outcome"], native["windows"], native["enemyHp"]) == ("Victory", 7, 0)
    hot = read("order-data-final")
    first_seat = hot["seats"][0]
    assert (hot["screens"][0]["optCount"], first_seat["cap"]) == (8, 160)
    result = hot["results"]["C#"]
    assert result["CombatEndedTurn"] == result["StartTurnNumber"], (
        f"C# missed the native first-turn victory. First admitted prefix: {first_seat}"
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    verify(args.evidence)
    print("choice-screen passed=1 failed=0")
