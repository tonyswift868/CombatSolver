import json
from pathlib import Path
import sys

sys.stdout.reconfigure(encoding="utf-8")
runs = Path(sys.argv[1])
fight = "dev-04-necrobinder-elite"

def outcomes(run):
    return json.loads((runs / run / "outcomes.json").read_text(encoding="utf-8"))["outcomes"]

def result(run):
    return next(r for r in outcomes(run) if r["fight_id"] == fight)

def potions(run):
    plan = json.loads((runs / run / f"{fight}.plan.json").read_text(encoding="utf-8"))
    return [(action["turn"], action["potionSlot"], action["potionId"]) for action in plan if action["kind"] == 1]

a, b, r = map(result, ("baseline-cs-18", "experiment-cs-18", "experiment-rust-18"))
for arm, row in (("baseline-cs-18", a), ("experiment-cs-18", b), ("experiment-rust-18", r)):
    print(arm, "won", row["won"], "HP", row["end_hp"], "T", row["turns"],
          "potions", potions(arm), "V", row["economic_value_centi"],
          "growth", row["growth_hp_credit"], "death_saves", row["death_save_use_count"],
          "boundary", row["boundary"])
assert a["won"] and b["won"] and a["turns"] == b["turns"], "Expected same-turn wins"
assert potions("baseline-cs-18") == potions("experiment-cs-18"), "Expected same potion spend"
for variant, matrix in (("before", a), ("after", b)):
    replay_name = f"dev04-replay-{variant}"
    if (runs / replay_name / "outcomes.json").is_file():
        replay = result(replay_name)
        print(replay_name, "native HP", replay["end_hp"], "T", replay["turns"], "won", replay["won"])
        assert replay["won"] and replay["end_hp"] == matrix["end_hp"] and replay["turns"] == matrix["turns"]
assert b["economic_value_centi"] >= a["economic_value_centi"], (
    f"new C#={b['economic_value_centi']} < baseline C#={a['economic_value_centi']} centi-HP "
    f"with the same potion use and victory turn")
