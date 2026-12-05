"""Read allowlisted input fixtures and archived results. Never starts a game/host."""

from __future__ import annotations

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
import re
from statistics import median
from zipfile import ZipFile


OFFICE = Path("D:/Kristina-office")
PACKAGE = Path("D:/Kristina-scratch/v916-zip/v916-linux.zip")
FINAL = OFFICE / "pkg-9/_bench/559终合"
STUDY_565 = OFFICE / "pkg-9/_bench/565号/证据"
LAGA = OFFICE / "_next/求解器带药多掉血-1205"
MJ = OFFICE / "尖塔教学/求解器毛病/MJ2CS1U2PWTN-F48-加药反而更差"
CLOUD_HASH = "313e31f71629ce1cfcaa127d12f5dc8131609c139593fe5511880271f03215b2"
FINAL_HASH = "78bf0693db49ef0adf7a713e0744fc19222a9db69be425705766e2884b0bfd33"

CASES_565 = (
    "37M68DCFNV5C-baseline", "4095RBD3741N-baseline", "CDQAU33UMPJ6-baseline",
    "CDQAU33UMPJ6-card", "JBMLVTAPZFS1-card", "ND84NKRHNXFU-card",
    "ZL6YT78K2Z3L-baseline", "ZL6YT78K2Z3L-card",
)
CASES_566 = (
    "860EKGCEE2TS-baseline", "8ZUQTC3DKBKG-baseline", "AAHHJAN6GGRA-baseline",
    "AAHHJAN6GGRA-card", "BA8821XC9KLT-baseline", "HDZTQCAJU778-card", "Z7JWB97Z043C-baseline",
)
FRAME_LINE = re.compile(r"MAIN_THREAD_FRAMES ([^\r\n\"\\]+)")
GENERATION_LINE = re.compile(r"SEARCH_REQUEST generation=(\d+) ")
BATTLE_KINDS = ("normal", "elite", "boss")


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_lines(path: Path):
    return path.read_text(encoding="utf-8-sig").splitlines()


def sha256(path: Path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def battle_kind(encounter):
    if encounter.endswith("_BOSS"):
        return "boss"
    if encounter.endswith("_ELITE"):
        return "elite"
    return "normal"


def nearest_p95(values):
    ordered = sorted(values)
    return ordered[math.ceil(0.95 * len(ordered)) - 1]


def opening_rows():
    rows = []
    for group, folder, cases in (
        ("565", "回合上限-543", CASES_565),
        ("566", "部署漂移-543", CASES_566),
    ):
        for case in cases:
            directory = OFFICE / "尖塔教学/求解器毛病" / folder / case
            opening, = directory.glob("opening-*.json")
            encounter = opening.stem.split("-", 3)[3]
            files = [opening, directory / "combat_solver_settings.json", directory / "failure.raw.json"]
            if group == "566":
                files.append(directory / "trace.jsonl")
            manifests = ("local-sha.txt", "cloud-sha-and-logs.txt" if group == "565" else "cloud-sha.txt")
            hashes = {}
            for file in files:
                digest = sha256(file)
                hashes[file.name] = digest
                for manifest in manifests:
                    assert any(line.lower().startswith(digest) and line.endswith(file.name)
                               for line in read_lines(directory / manifest)), (case, file, manifest)
            rows.append(dict(group=group, case=case, kind=battle_kind(encounter),
                             encounter=encounter, path=str(directory), files=hashes))
    cd = [row for row in rows if row["case"].startswith("CDQAU33UMPJ6-")]
    assert len(cd) == 2
    first, second = (next(digest for name, digest in row["files"].items() if name.startswith("opening-"))
                     for row in cd)
    assert first == second, (first, second)
    return rows


def economic_value(quality):
    persistent = quality.get("NetPersistentHpDeltaCenti")
    potion = quality.get("NetPotionOpportunityCostCenti")
    return persistent - potion if persistent is not None and potion is not None else None


def counterexample_routes():
    rows = []
    for case, directory in (("MJ2CS1U2PWTN-F48", MJ), ("LAGAVULIN_MATRIARCH", LAGA)):
        for path in sorted((directory / "路线文件").glob("*.json")):
            value = read_json(path)
            hours, minutes, seconds = map(float, value["TotalSearchElapsed"].split(":"))
            quality = value["ComparisonQuality"]
            stamp = value.get("ComparisonRootState")
            rows.append(dict(
                source=case, id=path.stem, sha256=sha256(path),
                scope="saved_route_not_serialized_root",
                stamp_sha256=hashlib.sha256(stamp.encode()).hexdigest() if stamp else None, turn=value["StartTurnNumber"],
                elapsed_ms=round(1000 * (3600 * hours + 60 * minutes + seconds), 4),
                stage=value["EscalationStage"], nodes=value["TotalExpandedNodes"],
                lost=value["ProjectedBattleHpLost"], won=quality["Won"], survives=quality.get("Survives"),
                value_centi=economic_value(quality),
                potions=value.get("PlannedPotionIds"), boundary=value["BoundaryReason"],
            ))
    counts = {case: sum(row["source"] == case for row in rows) for case in (rows[0]["source"], rows[-1]["source"])}
    assert set(counts) == {"MJ2CS1U2PWTN-F48", "LAGAVULIN_MATRIARCH"}, counts
    return rows


def frame_rows():
    requests = []
    observations = []
    for lineno, line in enumerate(read_lines(LAGA / "combat-175f4845e92846c3a0d3d1129eebb7ab.jsonl"), 1):
        if request := GENERATION_LINE.search(line):
            requests.append(int(request.group(1)))
        if frame := FRAME_LINE.search(line):
            numbers = dict(field.split("=", 1) for field in frame.group(1).split())
            observations.append({"line": lineno, **{key: float(value) for key, value in numbers.items()}})
    present = {int(row["generation"]) for row in observations}
    assert len(requests) == 5 and len(observations) == 4
    return {"requests_without_frame_line": sorted(set(requests) - present), "rows": observations}


def baseline():
    rows = []
    for backend in ("managed", "rust"):
        folder = FINAL / "证据/runs" / backend
        data = read_json(folder / "outcomes.json")
        journal = [json.loads(line) for line in read_lines(folder / "run.jsonl")]
        with_exit, = (event for event in journal if "exit" in event)
        assert with_exit["exit"] == 0 and not with_exit["memory_events"]
        assert any(event.get("lock_released") for event in journal)
        assert len(data["outcomes"]) == 18 and data["summary"]["hard_errors"] == 0
        for kind in BATTLE_KINDS:
            group = [row for row in data["outcomes"] if battle_kind(row["encounter_id"]) == kind]
            elapsed = [row["elapsed_ms"] for row in group]
            assert all(row["expanded_nodes"] > 0 for row in group)
            rows.append(dict(backend=backend, dop=data["dop"], budget_ms=data["budget_ms"],
                             battle_kind=kind, count=len(group), won=sum(row["won"] for row in group),
                             survived=sum(row["survives"] for row in group), median_ms=median(elapsed),
                             p95_ms=nearest_p95(elapsed), min_ms=min(elapsed), max_ms=max(elapsed),
                             median_gross_loss_wins=median(row["gross_hp_loss"] for row in group if row["won"]),
                             job_peak_bytes_for_whole_process=with_exit["job"]["peak_job_bytes"]))
    return rows


def historical_cd():
    path = STUDY_565 / "results.tsv"
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return [row for row in csv.DictReader(stream, delimiter="\t")
                if row["case"].startswith("CDQAU33UMPJ6-") and row["batch"] in {"author107", "compare559"}]


def frozen_fingerprints():
    with ZipFile(PACKAGE) as package:
        members = {}
        for name in ("build/solvers/author/CombatSolver.dll", "build/game/sts2.dll",
                     "build/host/Sts2Headless.dll", "build/adapter/OfflineSearchHarness.dll"):
            matches = [item for item in package.namelist() if item.endswith(name)]
            member, = matches
            members[name] = hashlib.sha256(package.read(member)).hexdigest()
    assert members["build/solvers/author/CombatSolver.dll"] == CLOUD_HASH
    local = sha256(FINAL / "产物/CombatSolver.dll")
    assert local == FINAL_HASH and local != CLOUD_HASH
    return {"archive": str(PACKAGE), "members": members, "final_delivery_solver": local}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path, help="Fresh JSON output path")
    config = parser.parse_args()
    with config.output.open("x", encoding="utf-8") as stream:
        data = {}
        for name, read in (
            ("frozen_fingerprints", frozen_fingerprints), ("openings", opening_rows),
            ("saved_routes", counterexample_routes), ("old_frames", frame_rows),
            ("historical_c98_other_corpus", baseline), ("historical_cd", historical_cd),
        ):
            data[name] = read()
        json.dump(data, stream, indent=2, ensure_ascii=False)
        stream.write("\n")
    print(f"{len(data['openings'])} original openings, {len(data['saved_routes'])} saved routes, "
          f"{len(data['old_frames']['rows'])} prior MAIN_THREAD_FRAMES lines")


if __name__ == "__main__":
    main()
