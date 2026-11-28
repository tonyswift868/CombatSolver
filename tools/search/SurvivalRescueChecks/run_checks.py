"""Recreate the fixed combat roots and compare Release builds through the native offline harness."""
import argparse
import ctypes
import json
import os
import re
from pathlib import Path
import subprocess
import time

REPO = Path(__file__).resolve().parents[3]
CORPUS = "coverage/corpora/novelty/"
BOSS = CORPUS + "dev-09-necrobinder-boss.json"
BOSS_FORCE = ["SHACKLING_POTION", "CURE_ALL"]
FORCE = {"potionSlotCount": 2, "potions": {"ids": ["POWER_POTION", "COLORLESS_POTION"]}}
BREW = {"potionSlotCount": 3, "potions": {"ids": [*FORCE["potions"]["ids"], "GAMBLERS_BREW"]}}
LOSSLESS_DEFEAT = {"characterId": "IRONCLAD", "encounterId": "FUZZY_WURM_CRAWLER_WEAK",
    "enemyCurrentHp": 30, "initialPlayerHp": 1, "initialPlayerEnergy": 0,
    "clearPlayerHand": True, "clearPlayerPiles": True}
REGRESSIONS = [
    ("02-dev-09-necrobinder-boss", CORPUS + "dev-09-necrobinder-boss.json", {}, "victory"),
    ("14-dev-09-necrobinder-boss-hp56", CORPUS + "dev-09-necrobinder-boss.json", {"playerCurrentHp": 56}, "victory"),
    ("15-holdout-04-necrobinder-hp25", CORPUS + "holdout-04-necrobinder.json", FORCE | {"playerCurrentHp": 25}, "forced-victory"),
    ("15-holdout-04-necrobinder-hp28", CORPUS + "holdout-04-necrobinder.json", FORCE | {"playerCurrentHp": 28}, "rescue"),
    ("lossless-defeat", None, LOSSLESS_DEFEAT, "defeat"),
    ("rust-death-fallback", None, LOSSLESS_DEFEAT, "rust-death"),
]
BOSS_FORCE_CASES = [
    (f"{case[0]}-force-{mode}", BOSS, case[2], "rescue")
    for case in REGRESSIONS[:2] for mode in ("both", "0", "1")
]
REGRESSIONS += BOSS_FORCE_CASES
BUDGET_CASES = {
    "15-holdout-04-necrobinder-hp28-node-budget": {"searchMaxExpandedNodes": 60_000},
    "15-holdout-04-necrobinder-hp28-time-budget": {"maxCombatSolveSeconds": 5},
}
REGRESSIONS += [
    (case_id, CORPUS + "holdout-04-necrobinder.json", FORCE | {"playerCurrentHp": 28}, "rescue")
    for case_id in BUDGET_CASES
]
GAMBLER = {
    "characterId": "IRONCLAD", "encounterId": "FUZZY_WURM_CRAWLER_WEAK",
    "enemyCurrentHp": 30, "initialPlayerHp": 1, "initialPlayerEnergy": 0,
    "clearPlayerHand": True, "clearPlayerPiles": True,
    "cards": [{"cardId": card, "pile": pile} for pile, cards in (
        ("Hand", "STRIKE_IRONCLAD POMMEL_STRIKE TWIN_STRIKE THUNDERCLAP SWORD_BOOMERANG BASH HEADBUTT"),
        ("Draw", "STRIKE_IRONCLAD BASH POMMEL_STRIKE HEADBUTT DEFEND_IRONCLAD TWIN_STRIKE THUNDERCLAP"),
    ) for card in cards.split()],
    "potions": [{"potionId": "GAMBLERS_BREW"}],
}
REGRESSIONS += [
    ("holdout-hp12", CORPUS + "holdout-04-necrobinder.json", FORCE | {"playerCurrentHp": 12}, "stress"),
    ("gambler-6", None, GAMBLER, "gambler"),
    ("explicit-default-cache", BOSS, {}, "cache"),
]
PRESSURE_CASES = {
    "holdout-hp12-pressure": {},
    "holdout-hp12-pressure-pile64": {"searchMaxPileChoiceBranchesPerAction": 64},
}
REGRESSIONS += [
    (name, CORPUS + "holdout-04-necrobinder.json", FORCE | {"playerCurrentHp": 12}, "pressure")
    for name in PRESSURE_CASES
]
PREVIOUS_HP = {
    "02-dev-09-necrobinder-boss": 66,
    "02-dev-09-necrobinder-boss-force-0": 66,
    "14-dev-09-necrobinder-boss-hp56-force-both": 20,
}
CONTROLS = [
    ("00-sentinel-potions", CORPUS + "sentinel-potions.json", {}),
    ("01-GA-IRONCLAD-ELITE-00", "coverage/corpora/strategy/roots/GA-IRONCLAD-ELITE-00-spec.json", {}),
    ("02-dev-01-silent-elite", CORPUS + "dev-01-silent-elite.json", {}),
    ("02-dev-06-silent-boss", CORPUS + "dev-06-silent-boss.json", {}),
    ("02-holdout-04-necrobinder", CORPUS + "holdout-04-necrobinder.json", {}),
    ("11-GA-SILENT-BOSS-00", "coverage/corpora/strategy/roots/GA-SILENT-BOSS-00-spec.json", BREW | {"playerCurrentHp": 7}),
    ("12-generated-09", "tools/search/GeneratedCombatScenarios/specified.json",
        BREW | {"seed": "V769-G09", "playerCurrentHp": 6, "encounterKind": "Monster"}),
    ("15-dev-04-necrobinder-elite-hp11", CORPUS + "dev-04-necrobinder-elite.json", FORCE | {"playerCurrentHp": 11}),
]

class MemoryStatus(ctypes.Structure):
    _fields_ = [("size", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
        (name, ctypes.c_uint64) for name in
        ("total_phys", "avail_phys", "total_commit", "avail_commit", "total_virtual", "avail_virtual", "extended")
    ]

class ProcessMemory(ctypes.Structure):
    _fields_ = [("size", ctypes.c_ulong), ("faults", ctypes.c_ulong)] + [
        (name, ctypes.c_size_t) for name in
        ("peak_ws", "ws", "peak_paged", "paged", "peak_nonpaged", "nonpaged", "commit", "peak_commit")
    ]


def current_memory():
    status = MemoryStatus()
    status.size = ctypes.sizeof(status)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
        raise ctypes.WinError()
    return status.avail_phys // 2**20, status.avail_commit // 2**20


def memory_available():
    while True:
        physical, commit = current_memory()
        if min(physical, commit) >= 2048:
            return {"physicalMiB": physical, "commitMiB": commit}
        time.sleep(20)


def measure_child(command, env, dest):
    samples = []
    output_path = dest / "run.log"
    counters = ProcessMemory()
    counters.size = ctypes.sizeof(counters)
    sample_process = ctypes.windll.psapi.GetProcessMemoryInfo
    sample_process.argtypes = (ctypes.c_void_p, ctypes.POINTER(ProcessMemory), ctypes.c_ulong)
    with output_path.open("wb") as output, subprocess.Popen(
            command, env=env, cwd=REPO, stdout=output, stderr=subprocess.STDOUT,
            creationflags=subprocess.CREATE_NO_WINDOW | subprocess.BELOW_NORMAL_PRIORITY_CLASS) as child:
        deadline = time.monotonic() + 180
        while child.poll() is None:
            now = time.time_ns() // 1_000_000
            physical, commit = current_memory()
            working_set = 0
            if sample_process(int(child._handle), ctypes.byref(counters), counters.size):
                working_set = counters.ws
            samples.append((now, physical, commit, working_set))
            if min(physical, commit) < 2048 or time.monotonic() >= deadline:
                child.terminate()
                child.wait(timeout=5)
                write(dest / "memory-stop.json", {"samples": samples, "rounds": measure_rounds(output_path, samples)})
                raise SystemExit(f"Stopped {dest}: host physical/commit {physical}/{commit} MiB, or child timeout.")
            time.sleep(0.05)
        return child.returncode, samples


def measure_rounds(path, samples):
    log = path.read_text(encoding="utf-8", errors="replace")
    marks = list(re.finditer(r"^RESCUE_TICK (\d+) SURVIVAL_RESCUE width=(\d+) mode=(\w+) expanded=(\d+)", log, re.M))
    end = re.search(r"^RESCUE_END (\d+)", log, re.M)
    rows = []
    for index, match in enumerate(marks):
        start, width, mode, expanded = match.groups()
        cutoff = int(marks[index + 1][1]) if index + 1 < len(marks) else int(end[1]) if end else float("inf")
        points = [sample for sample in samples if int(start) <= sample[0] < cutoff]
        rows.append({"width": int(width), "mode": mode, "startingNodes": int(expanded),
                     "samples": len(points),
                     "peakWorkingSetBytes": max((point[3] for point in points), default=None),
                     "minHostPhysicalMiB": min((point[1] for point in points), default=None),
                     "minHostCommitMiB": min((point[2] for point in points), default=None)})
    return rows

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def write(path, payload):
    path.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")

def run_case(args, case, side, dll):
    case_id, source, overrides, expectation = case
    dest = args.output / case_id / side
    dest.mkdir(parents=True)
    request = {"scenarioId": case_id, "schemaVersion": 1, "cards": []}
    if source:
        spec = dest / "spec.json"
        write(spec, read(REPO / source) | overrides)
        request["generatedScenarioPath"] = str(spec)
    else:
        request.update(overrides)
    request_path = dest / "request.json"
    write(request_path, request)
    settings_path = args.settings
    expected_force = None
    if case in BOSS_FORCE_CASES:
        mode = case_id.rsplit("-", 1)[1]
        settings = read(settings_path)
        settings["potionDirectives"] = [
            {"slot": slot, "potionId": potion, "directive": "Force"}
            for slot, potion in enumerate(BOSS_FORCE) if mode in ("both", str(slot))
        ]
        settings_path = dest / "settings.json"
        write(settings_path, settings)
        expected_force = {f"{item['slot']}:{item['potionId']}" for item in settings["potionDirectives"]}
    elif expectation == "rescue":
        expected_force = {"0:POWER_POTION", "1:COLORLESS_POTION"}
    if expectation == "cache":
        settings = read(args.settings) | {
            "potionDirectives": [{"slot": 0, "potionId": BOSS_FORCE[0], "directive": "Force"}],
        }
        write(dest / "unbounded.json", settings)
        settings_path = dest / "settings.json"
        write(settings_path, settings | {
            "searchMaxExpandedNodes": 150_000, "searchBeamWidth": 96, "searchTimeLimitSeconds": 88,
        })
    if case_id in BUDGET_CASES or case_id in PRESSURE_CASES:
        settings_path = dest / "settings.json"
        write(settings_path, read(args.settings) | (BUDGET_CASES | PRESSURE_CASES)[case_id])
    memory = memory_available()
    env = os.environ | {"OFFLINE_HARNESS_COMBATSOLVER_DLL": str(dll)}
    if expectation in ("stress", "pressure"):
        env["DOTNET_gcServer"] = "1"
    if expectation == "pressure":
        env["DOTNET_GCHighMemPercent"] = "20"
        expected_force = {"0:POWER_POTION", "1:COLORLESS_POTION"}
    command = [str(Path(env["DOTNET_ROOT"]) / "dotnet.exe"), str(args.harness),
               str(request_path), str(settings_path), str(dest), expectation]
    code, samples = measure_child(command, env, dest)
    result_path = dest / "result.json"
    if expectation in ("cache", "rust-death"):
        print(case_id, f"exit={code}", (dest / "run.log").read_text(encoding="utf-8", errors="replace")
              .splitlines()[-1], flush=True)
        return {"case": case_id, "side": side, "exit": code}
    if expectation == "gambler" and code == 1 and not result_path.exists():
        log = (dest / "run.log").read_text(encoding="utf-8", errors="replace")
        if "gambler: widened beam despite no beam truncation" in log:
            print(case_id, "red: widened beam despite no beam truncation", flush=True)
            return {"case": case_id, "side": side, "exit": 1}
    if not result_path.exists():
        raise RuntimeError(f"No result from {case_id}/{side}. Read {dest / 'run.log'}")
    row = read(result_path) | {
        "case": case_id, "side": side, "exit": code, "memory": memory,
        "roundMemory": measure_rounds(dest / "run.log", samples),
        "minHostPhysicalMiB": min((point[1] for point in samples), default=None),
        "minHostCommitMiB": min((point[2] for point in samples), default=None),
    }
    if expectation == "stress":
        log = (dest / "run.log").read_text(encoding="utf-8", errors="replace")
        decision = re.search(r"SURVIVAL_STOP reason=memory projectedGrowth=(\d+) headroom=(-?\d+)", log)
        if row["BudgetMs"] != 88_000 or row["Dop"] != 16 or not row["ServerGC"]:
            row["exit"] = 1
        if decision and int(decision[1]) <= int(decision[2]):
            row["exit"] = 1
        if row["minHostPhysicalMiB"] < 2048 or row["minHostCommitMiB"] < 2048:
            row["exit"] = 1
    if expectation == "pressure":
        log = (dest / "run.log").read_text(encoding="utf-8", errors="replace")
        stop = re.search(r"SURVIVAL_STOP reason=memory projectedGrowth=(\d+) headroom=-?\d+ load=(\d+) threshold=(\d+)", log)
        rounds = {(item["width"], item["mode"]) for item in row["roundMemory"]}
        ordinary_pile_cap = not PRESSURE_CASES[case_id]
        expected_setup = not ordinary_pile_cap
        row["simulatedPressureVerified"] = bool(stop and int(stop[2]) > int(stop[3]) > 0)
        row["baselineRoundRan"] = (640, "Balanced") in rounds
        row["oversizeRoundRan"] = any(width > 640 for width, _ in rounds)
        row["setupRoundRan"] = (640, "SetupAndSurvival") in rounds
        if not (row["simulatedPressureVerified"] and row["baselineRoundRan"]
                and not row["oversizeRoundRan"] and row["setupRoundRan"] == expected_setup
                and (int(stop[1]) > 0) == expected_setup):
            row["exit"] = 1
    if case_id in PREVIOUS_HP:
        row["previousHpTarget"] = PREVIOUS_HP[case_id]
        row["previousHpMet"] = row["won"] and row["nativeHp"] >= row["previousHpTarget"]
        print(f"{case_id}: native HP {row['nativeHp']}, previous HP target {row['previousHpTarget']}", flush=True)
        if args.require_previous_hp and not row["previousHpMet"]:
            row["exit"] = 1
    if expected_force is not None and set(row["forced"]) != expected_force:
        print(f"{case_id} activated {row['forced']}, expected {sorted(expected_force)}", flush=True)
        row["exit"] = 1
    write(dest / "measurement.json", row)
    print(case_id, side, f"exit={row['exit']} win={row['won']} onlyDeath={row['OnlyDeathRoutesFound']}",
          f"boundary={row['Boundary']} HP={row['PlayerHp']} native={row['nativeOutcome']}:{row['nativeHp']}",
          f"firstMs={row['FirstWinMs']}", flush=True)
    return row

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("harness", "settings", "output", "candidate", "baseline"):
        parser.add_argument(f"--{option}", type=lambda path: Path(path).resolve(), required=option != "baseline")
    parser.add_argument("--case", action="append")
    parser.add_argument("--require-previous-hp", action="store_true",
                        help="Also fail when a win has less HP than the measured pre-refactor route.")
    args = parser.parse_args()
    rows = []
    snapshots = ("Root", "RouteSha", "TotalExpandedNodes", "TotalTransitionCount", "PlayerHp")
    discrepancies = []
    for case in REGRESSIONS:
        if not args.case or case[0] in args.case:
            rows.append(run_case(args, case, "candidate", args.candidate))
    if args.baseline:
        for index, control in enumerate(CONTROLS):
            if args.case and control[0] not in args.case:
                continue
            arms = [("baseline", args.baseline), ("candidate", args.candidate)]
            if index % 2:
                arms.reverse()
            left, right = [run_case(args, (*control, "control"), side, dll) for side, dll in arms]
            rows.extend((left, right))
            different = [key for key in snapshots if left[key] != right[key]]
            if different:
                discrepancies.append({"case": control[0], "different": different})
    if not rows:
        parser.error("No case selected")
    write(args.output / "summary.json", {"runs": rows, "discrepancies": discrepancies})
    return int(bool(discrepancies) or any(row["exit"] for row in rows))

if __name__ == "__main__":
    raise SystemExit(main())
