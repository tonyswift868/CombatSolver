"""Prepare and run the pinned 559F managed native smoke under the shared HostLock."""

import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from threading import Event, Thread
import time
from zipfile import ZipFile

PROBE = Path(__file__).resolve().parent
WORKTREE = Path("D:/Kristina-tools/CombatSolver/.local/worktrees/559f-prototype-1205")
OFFICE = Path("D:/Kristina-office/pkg-9")
SCRATCH = Path("D:/Kristina-scratch/tmp/559F扩宽保底")
BASE = "c98f252e2630cd85f159dbc89f133edb6ea13bcf"
FINAL559 = OFFICE / "_bench/559终合"
BASE_DLL = FINAL559 / "产物/CombatSolver.dll"
BASE_SHA = "78bf0693db49ef0adf7a713e0744fc19222a9db69be425705766e2884b0bfd33"
REPRO565 = OFFICE / "_bench/565号/证据"
INPUT565 = Path("D:/Kristina-office/尖塔教学/求解器毛病/回合上限-543")
PACKAGE565 = Path("D:/Kristina-scratch/v916-zip/v916-linux.zip")
REPRO559E = Path("D:/Kristina-office/pkg-10/_bench/559E拆因/evidence/replay")
SOURCE559E = Path("D:/Kristina-tools/CombatSolver/.local/worktrees/559E-attribution/tools/search/OfflineSearchHarness/Attribution559E.cs")
DOTNET = Path("D:/Kristina-tools/dotnet9/dotnet.exe")
NATIVE_HASHES = {
    "game/sts2.dll": "ddceb87905b6096deb7be975922e24a53992453675df26df545b1c46b1826c5d",
    "host/Sts2Headless.dll": "abf0f5439da7093a8c784e2c2fbf934726dcf2e93d1e008b45891eb1c4f74b58",
    "adapter/OfflineSearchHarness.dll": "21af4d52510b518bf5ba2d16337d166eb20c81a872e06fd18ee603be070ebd14",
}
CORPORA = {"normal": "dev-10-ironclad-monster", "elite": "dev-00-ironclad-elite", "boss": "dev-05-ironclad-boss"}
CASES = (*CORPORA, "CDQAU33UMPJ6-baseline", "CDQAU33UMPJ6-card")
EXPIRY = "normal-expiry"
INCUMBENT = "incumbent-replay"
REVIEW_SETUP = "review-setup"
REVIEW_SETUP_CACHE = "review-setup-cache"
REVIEW_RETRY = "review-retry"
RETRY_ROOT = "dev-11-silent-monster"
SAVED_NATIVE = "B-prime-saved-native"
KNOWN_INCUMBENT = "B-prime-known-incumbent"
KNOWN_INCUMBENT_FILE = REPRO559E / "runs/b-continued-defend/continued.rust-response.json"
KNOWN_INCUMBENT_SHA = "ff438da0f8b5d3f1c7e1aad6be5e8dd267aaf9493a8f7a60943ccd5bf199c36a"
FIELDS = {"A-prime-disabled": ("A", "Disabled"), "A-prime-force": ("A", "Force"),
          "B-prime-restricted": ("B", "Disabled"), "B-prime-expanded": ("B", "Force"),
          SAVED_NATIVE: ("B", "Force"), KNOWN_INCUMBENT: ("B", "Force")}
ARMS = ("baseline", "A", "C")
GIB = 1 << 30


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def checked_hash(path, expected):
    actual = sha(path)
    check(actual == expected.lower(), f"SHA-256 mismatch for {path}: {actual}")
    return actual


def replace_once(source, old, new):
    check(source.count(old) == 1, f"Pinned runner patch site changed: {old}")
    return source.replace(old, new, 1)


def patch(path, replacements):
    source = path.read_text(encoding="utf-8-sig")
    for old, new in replacements:
        source = replace_once(source, old, new)
    path.write_text(source, encoding="utf-8")


def cd_assets(case):
    directory = INPUT565 / case
    (opening,) = directory.glob("opening-*.json")
    settings = directory / "combat_solver_settings.json"
    files = {f.name: sha(f) for f in (opening, settings, directory / "failure.raw.json")}
    for name, digest in files.items():
        for manifest in ("local-sha.txt", "cloud-sha-and-logs.txt"):
            lines = (directory / manifest).read_text(encoding="utf-8-sig").splitlines()
            check(any(line.lower().startswith(digest + " ") and line.endswith(name) for line in lines),
                  f"565 input mismatch: {case}/{name} versus {manifest}")
    return opening, settings, files


def prepare(trial):
    trial.mkdir()
    checked_hash(BASE_DLL, BASE_SHA)
    with (trial / "source.zip").open("xb") as stream:
        subprocess.run(["git", "-C", WORKTREE, "archive", "--format=zip", BASE,
                        "tools/search/OfflineSearchHarness", "coverage/corpora"], stdout=stream, check=True)
    with ZipFile(trial / "source.zip") as source:
        source.extractall(trial / "baseline-source")
    frozen = trial / "baseline-source"
    corpus = frozen / "tools/search/OfflineSearchHarness"
    checks = {}
    for line in (FINAL559 / "证据/logs/inputs.txt").read_text(encoding="utf-8-sig").splitlines():
        digest, path = line.split(maxsplit=1)
        checks[path] = checked_hash(frozen / path, digest)
    for case in CASES[len(CORPORA):]:
        checks[case] = cd_assets(case)[2]
    cd = trial / "cd-source"
    shutil.copytree(REPRO565 / "复现/diagnostic", cd)
    with ZipFile(PACKAGE565) as package:
        for name in package.namelist():
            if name.startswith(("build/game/", "build/host/", "build/adapter/", "build/ritsu/")) \
                    or name == "base/engine/game_version.txt":
                package.extract(name, trial / "package")
    for name, digest in NATIVE_HASHES.items():
        checks[name] = checked_hash(trial / "package/build" / name, digest)

    patch(corpus / "QualityBenchRunner.cs", [
        ("        Stopwatch totalSw = Stopwatch.StartNew();",
         "        SmokeSearch.Install(typeof(HotSearchCoordinator).Assembly);\n        Stopwatch totalSw = Stopwatch.StartNew();"),
        ('        string evidenceRoot = Path.Combine(repoRoot, ".local", "offline-harness", "bench-evidence");',
         '        string outputRoot = Environment.GetEnvironmentVariable("SMOKE559F_DIR")!;\n'
         '        string evidenceRoot = Path.Combine(outputRoot, "bench-evidence");'),
        ('            WorkspaceDirectory = Path.Combine(repoRoot, ".local", "offline-harness"),',
         '            WorkspaceDirectory = Path.Combine(outputRoot, "workspace"),'),
        ('            OutputDirectory = Path.Combine(repoRoot, ".local", "offline-harness", "bench-logs"),',
         '            OutputDirectory = Path.Combine(outputRoot, "bench-logs"),'),
        ("            CombatRootSnapshot root = CombatRootSnapshot.Capture(combat);",
         "            CombatRootSnapshot root = CombatRootSnapshot.Capture(combat, predictPotionReward: true);"),
        ("            SolverSettingsSnapshot settings = SolverSettings.Capture();",
         "            SolverSettingsSnapshot settings = SolverSettings.Capture() with { PredictPotionReward = true };"),
        ("            return BenchmarkOutcomeHelper.FromSolverResult(",
         "            SmokeCorpora.VerifyIncumbent(root, names, damage, policy, solved);\n"
         "            SmokeCorpora.Deploy(loop, combat, solved);\n\n"
         "            return BenchmarkOutcomeHelper.FromSolverResult("),
        ('        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.."));',
         '        => Environment.GetEnvironmentVariable("SMOKE559F_CORPUS")!;'),
    ])
    patch(cd / "Program.cs", [
        ('            var coordinator = solver.GetType(', '            SmokeSearch.Install(solver);\n            var coordinator = solver.GetType('),
        ('                ReplayActions(run, decision, combat, training, instance, result.Actions);',
         '''            {
                var finalDecision = ReplayActions(run, decision, combat, training, instance, result.Actions);
                bool complete = !CombatManager.Instance.IsInProgress;
                if (finalDecision is null || run.IsVictory != result.Won || complete != result.Complete)
                    throw new InvalidOperationException("Native action replay diverged from the solve outcome.");
            }'''),
        ('            Console.WriteLine($"NATIVE_PREFIX actions={actions.Length}',
         '''            SmokeSearch.Write("native_end", new { won = run.IsVictory, complete = !manager.IsInProgress,
                actions = actions.Length, hp = player.Creature.CurrentHp, damage = SmokeSearch.NativeDamage(solver, combat) });
            Console.WriteLine($"NATIVE_PREFIX actions={actions.Length}'''),
        ('                var state = JsonDocument.Parse(StateProbe.Json(run, decision)).RootElement;',
         '''                SmokeSearch.NativeDamage(solver, combat);
                var state = JsonDocument.Parse(StateProbe.Json(run, decision)).RootElement;'''),
    ])
    for directory in (corpus, cd):
        shutil.copyfile(PROBE / "SmokeSearch.cs", directory / "SmokeSearch.cs")
    shutil.copyfile(PROBE / "SmokeCorpora.cs", corpus / "SmokeCorpora.cs")
    (trial / "prepared.json").write_text(json.dumps({"corpora_source": BASE, "baseline_solver": BASE_SHA,
        "source_zip": sha(trial / "source.zip"), "cd_original_runner": sha(REPRO565 / "复现/diagnostic/Program.cs"),
        "smoke_sources": {str(path.relative_to(trial)): sha(path) for path in (
            corpus / "QualityBenchRunner.cs", corpus / "SmokeCorpora.cs", corpus / "SmokeSearch.cs", cd / "Program.cs",
        )}, "assets": checks}, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def jsonl(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()] if path.is_file() else []


def prepare_field(trial, source):
    check((trial / "prepared.json").is_file(), "Run prepare before prepare-field.")
    (trial / "field-source").mkdir()
    asset_root = trial / "field-inputs"
    asset_root.mkdir()
    hashes = {}
    manifest = REPRO559E / "roots/SHA256SUMS.txt"
    for line in manifest.read_text(encoding="utf-8-sig").splitlines():
        digest, name = line.split(maxsplit=1)
        relative = Path(name)
        check(relative.parts[:2] in (("roots", "A"), ("roots", "B")) and len(relative.parts) == 3, f"Unexpected 559E asset {name}")
        if relative == Path("roots/B/settings-b-25.json"):
            continue
        hashes[name] = checked_hash(REPRO559E / relative, digest)
        target = asset_root / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(REPRO559E / relative, target)
        checked_hash(target, digest)
    check(len(hashes) == 8, "559E manifest must pin two routes, settings and a comparison stamp for each root.")
    shutil.copyfile(manifest, asset_root / manifest.name)
    checked_hash(KNOWN_INCUMBENT_FILE, KNOWN_INCUMBENT_SHA)
    shutil.copyfile(KNOWN_INCUMBENT_FILE, asset_root / "B-known-incumbent.json")
    with ZipFile(trial / "source.zip") as archive:
        prefix = "tools/search/OfflineSearchHarness/"
        for member in archive.namelist():
            name = member.removeprefix(prefix)
            if member.startswith(prefix) and name and not name.endswith("/"):
                target = trial / "field-source" / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.read(member))
    original = trial / "Attribution559E.input.cs.txt"
    stashed = trial / "field-source/Attribution559E.cs"
    shutil.copyfile(source, original)
    original_text = original.read_text(encoding="utf-8-sig")
    original_text = replace_once(original_text, 'args[4] != "audit-cs"', 'args[4] is not ("audit-cs" or "known-incumbent")')
    # Keep the native root reconstruction from 559E and replace its experiment dispatch.
    first = original_text.index('        if (args[4] == "candidate")')
    last = original_text.index("        ModRuntime.FlushDiagnostics();", first)
    stashed.write_text(original_text[:first] + '''        var policy = CapturePolicy(Enum.Parse<SolverPotionDirective>(args[6])) with { MaxDegreeOfParallelism = 4 };
        SmokeSearch.Install(typeof(HotSearchCoordinator).Assembly);
        SolverResult? archived = isB && args[6] == "Force"
            ? SolvedRouteCache.DeserializeRoute(File.ReadAllBytes(args[0]), root.Forecast) : null;
        if (args[4] == "known-incumbent")
            archived = SmokeCorpora.ReadKnownIncumbent(args[7], root, names, damage, CapturePolicy(SolverPotionDirective.Disabled));
        if (args[4] == "saved-native")
        {
            if (archived?.ProjectedBattleHpLost != 15)
                throw new InvalidDataException("Expected saved MJ 15 damage route.");
            try
            {
                SmokeCorpora.Deploy(loop, combat, archived);
            }
            catch (Exception failure)
            {
                SmokeSearch.Write("saved_native_failure", new { failure = failure.GetBaseException().Message });
                throw;
            }
        }
        else
        {
            SolverResult result = SmokeCorpora.SolveField(root, names, damage, policy, archived);
            SmokeCorpora.VerifyIncumbent(root, names, damage, policy, result);
            SmokeCorpora.Deploy(loop, combat, result);
        }
''' + original_text[last:], encoding="utf-8")
    for name in ("SmokeCorpora.cs", "SmokeSearch.cs"):
        shutil.copyfile(PROBE / name, trial / "field-source" / name)
    data = {"source_559E": str(source), "source_sha256": sha(original), "runner_sha256": sha(stashed),
            "manifest_sha256": sha(manifest), "asset_sha256": hashes, "known_incumbent_sha256": KNOWN_INCUMBENT_SHA}
    (trial / "field-prepared.json").write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def row(folder):
    journal = jsonl(folder / "run.jsonl")
    outcome = next((item for item in journal if "exit" in item), {})
    admission = next((item for item in journal if "pid" in item), {})
    expected = journal[0] if journal else {}
    arm = folder.name
    case = folder.parent.name
    common = {"case": case, "arm": arm, "pending_admission": bool(journal) and not admission,
              "source": expected.get("source"), "solver_sha256": expected.get("solver_sha256"),
              "job_peak_bytes": outcome.get("job", {}).get("peak_job_bytes"), "memory_events": outcome.get("memory_events"),
              "exit": outcome.get("exit"), "lock_released": journal[-1].get("lock_released") if journal else None}
    completed = common["exit"] == 0 and common["lock_released"] is True and (common["job_peak_bytes"] or 0) > 0
    if case == INCUMBENT:
        proof = (folder / "stdout.log").read_text(encoding="utf-8", errors="replace").splitlines()
        matches = {line.split()[3] for line in proof if line.startswith("PASS incumbent replay ")}
        provenance = [line.split() for line in proof if line.startswith("INCUMBENT_SOLVER ")]
        valid = completed and len(provenance) == 1 and provenance[0][1].lower() == expected.get("solver_sha256") \
            and provenance[0][2].endswith("+" + expected.get("source", "missing")) and matches == {
                "force-original-slots", "disabled-original-step", "force-kills-prior-target", "generated-slot-does-not-satisfy-force",
            }
        return {**common, "valid": valid, "passed_checks": sorted(matches)}
    if case in (REVIEW_SETUP, REVIEW_SETUP_CACHE):
        proof = (folder / "stdout.log").read_text(encoding="utf-8", errors="replace")
        setup = next((line for line in proof.splitlines() if line.startswith("REVIEW_SETUP pending=True")), "")
        terminal = next((line for line in proof.splitlines() if "choice-14-turnsetup-toolbox" in line and "won=Y" in line), "")
        valid = completed and "policy=SearchWideningOptions" in setup and "ok(T1,hpLoss=0)" in terminal and "chErr=0" in terminal
        if case == REVIEW_SETUP_CACHE:
            valid = valid and "REVIEW_SETUP_CACHE same_root=True separate_exact_v3=True incumbent_replayed=True expanded=0" in proof
        return {**common, "valid": valid, "setup": setup, "terminal": terminal}

    events = jsonl(folder / "events.jsonl")
    installed = next((item["data"] for item in events if item["kind"] == "installed"), {})
    start = next((item["data"] for item in events if item["kind"] == "solve_start"), {})
    end_event = next((item for item in events if item["kind"] == "solve_end"), {})
    end = end_event.get("data", {})
    native = next((item["data"] for item in events if item["kind"] == "native_end"), {})
    canonical = None
    if case in FIELDS:
        observed = folder / "observed-root.txt"
        pinned = expected.get("inputs", {}).get("ComparisonRootState.txt")
        canonical = {"expected": pinned, "observed": sha(observed) if observed.is_file() else None}
        canonical["matches"] = bool(pinned) and pinned == canonical["observed"]
    widths = [item["data"]["width"] for item in events if item["kind"] == "pass_start"]
    passes = [item["data"] for item in events if item["kind"] == "pass_end"]
    diagnostics = [{"elapsed_ms": item["elapsed_ms"], "message": item["data"]["message"]}
                   for item in events if item["kind"] == "diagnostic"]
    rescue = [item for item in diagnostics if item["message"].startswith(("ANYTIME_SURVIVAL_", "SURVIVAL_RESCUE", "SURVIVAL_STOP"))]
    mismatch = not installed.get("version", "").endswith("+" + expected.get("source", "missing")) \
        or installed.get("sha256", "").lower() != expected.get("solver_sha256")
    if case == SAVED_NATIVE:
        failure = next((item["data"] for item in events if item["kind"] == "saved_native_failure"), None)
        return {**common, "valid": completed and not mismatch and canonical["matches"] and native.get("won") is True
                and native.get("damage") == 15, "canonical": canonical, "native": native, "native_failure": failure}
    main_stops = [item for item in diagnostics if item["message"].startswith("ANYTIME_MAIN_STOP")]
    typed_deadline_ms = 30000 if case == "boss" or case.startswith("A-prime-") else 5000
    deadline_ms = min(typed_deadline_ms, (start.get("max_seconds") or 30) * 1000,
                      start.get("budget_ms") or typed_deadline_ms)
    arm_confirmed = bool(widths) and len(main_stops) == (0 if arm == "baseline" else 1) \
        and (arm == "baseline" or f"deadline_ms={deadline_ms}" in main_stops[0]["message"].split()) \
        and (arm != "C" or widths[0] == 640)
    work_confirmed = end.get("expanded", 0) > 0 and arm_confirmed
    if case == "normal" and arm == "A":
        rounds = [item["message"].split() for item in diagnostics if item["message"].startswith("ANYTIME_ROUND ")]
        pass_limits = [item["data"]["node_limit"] for item in events if item["kind"] == "pass_start"]
        # This fixture has one pass per widening round. An equal-width restart must buy more nodes.
        widening_limits = pass_limits[-len(rounds):] if rounds else []
        retry_pairs = [(previous_limit, limit) for previous, current, previous_limit, limit in
                       zip(rounds, rounds[1:], widening_limits, widening_limits[1:]) if previous[1] == current[1]]
        work_confirmed = work_confirmed and native.get("won") is True and native.get("damage") == 4 \
            and all(limit > previous for previous, limit in retry_pairs)
    if case == REVIEW_RETRY:
        rounds = [dict(field.split("=", 1) for field in item["message"].split()[1:] if "=" in field)
                  for item in diagnostics if item["message"].startswith("ANYTIME_ROUND ")]
        work_confirmed = work_confirmed and native.get("won") is True and end.get("damage") == native.get("damage") and any(
            before["width"] == after["width"] and int(after["available_nodes"]) > int(before["available_nodes"])
            and after["round_improved"] == "True" for before, after in zip(rounds, rounds[1:]))
    if case == EXPIRY:
        if arm == "baseline":
            work_confirmed = end.get("boundary") == "TimeLimit" and not rescue
        else:
            starts = [item["elapsed_ms"] for item in rescue if item["message"].startswith("ANYTIME_SURVIVAL_START")]
            ends = [item["elapsed_ms"] for item in rescue if item["message"].startswith("ANYTIME_SURVIVAL_END")]
            work_confirmed = work_confirmed and "reason=deadline" in main_stops[0]["message"].split() \
                and len(starts) == 1 and len(ends) == 1 and main_stops[0]["elapsed_ms"] <= starts[0] <= ends[0]
    saved_candidate = next((item["data"] for item in events if item["kind"] == "saved_candidate"), None)
    if case == KNOWN_INCUMBENT:
        work_confirmed = work_confirmed and arm == "A" and bool(saved_candidate) and saved_candidate["accepted"] \
            and saved_candidate["verified_damage"] == 26 and native.get("won") is True and native.get("damage") == 26
    valid = completed and bool(native) and not mismatch and end.get("passes") == len(passes) and work_confirmed \
        and (canonical is None or canonical["matches"])
    return {**common, "valid": valid,
            "root_sha256": start.get("root_sha256"), "effective_policy": start,
            "elapsed_ms": end_event.get("elapsed_ms"), "expanded": end.get("expanded"),
            "damage": end.get("damage"), "native_damage": native.get("damage"), "native_hp": native.get("hp"),
            "won": native.get("won"), "survival": "win" if native.get("won") else (
                "defeat" if native.get("complete") else "unresolved" if native else None),
            "boundary": end.get("boundary"), "pass_widths": widths, "pass_stop_counts": dict(Counter(p["boundary"] for p in passes)),
            "rescue_events": rescue, "main_stop_events": main_stops, "canonical": canonical,
            "saved_candidate": saved_candidate}


def run_cell(trial, case, arm, args):
    sys.path.insert(0, str(OFFICE))
    from tools.sts2_network_replay._host_job import memory
    from tools.sts2_network_replay._replay_launch import _monitor
    from tools.sts2_network_replay.host_lock import HostLock

    solver, source, solver_hash = (BASE_DLL, BASE, BASE_SHA) if arm == "baseline" else (
        args.candidate.resolve(strict=True), args.candidate_source, args.candidate_sha256)
    checked_hash(solver, solver_hash)
    folder = trial / "cells" / case / arm
    folder.mkdir(parents=True)
    build = trial / "package/build"
    for name, digest in NATIVE_HASHES.items():
        checked_hash(build / name, digest)
    game, ritsu = build / "game", build / "ritsu"
    size = args.limit_gib * GIB
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith(("OFFLINE_HARNESS_", "SMOKE559F_", "COMBATSOLVER_"))}
    for name, keys in {"temp": ("TEMP", "TMP"), "user": ("STS2_USER_DIR",), "roaming": ("APPDATA", "XDG_CONFIG_HOME"),
                       "local": ("LOCALAPPDATA", "XDG_DATA_HOME"), "cache": ("XDG_CACHE_HOME",)}.items():
        path = folder / name
        path.mkdir()
        env.update(dict.fromkeys(keys, str(path)))
    env.update(DOTNET_ROOT=str(DOTNET.parent), DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false", DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_PROCESSOR_COUNT="4", SENTRY_DSN="", DOTNET_CLI_HOME=str(trial / "build-env"),
               DOTNET_GCHeapHardLimit=hex(3 * size // 4), DOTNET_GCTotalPhysicalMemory=hex(3 * size // 4),
               STS2_GAME_DIR=str(game), STS2_SOLVER_ADAPTER=str(build / "adapter/OfflineSearchHarness.dll"),
               OFFLINE_HARNESS_COMBATSOLVER_DLL=str(solver), OFFLINE_HARNESS_STS2_DATA_DIR=str(game),
               OFFLINE_HARNESS_RITSU_COMPAT_DIR=str(ritsu / "compat/0.114.0"), OFFLINE_HARNESS_RITSU_LIB_DIR=str(ritsu / "compat/0.114.0"),
               OFFLINE_HARNESS_RITSU_SHARED_DIR=str(ritsu / "shared"), SMOKE559F_DIR=str(folder), SMOKE559F_ARM=arm,
               SMOKE559F_CORPUS=str(trial / "baseline-source"))
    if case == INCUMBENT:
        artifact = args.incumbent_harness.resolve(strict=True)
        command_args = ["--verify-incumbent-replay", folder]
        files = {}
    elif case in (REVIEW_SETUP, REVIEW_SETUP_CACHE):
        artifact = args.incumbent_harness.resolve(strict=True)
        command_args = ["--bench-choices", "--filter", "choice-14-turnsetup-toolbox", "--profile", "Medium", "--dop", 4,
                        "--budget-ms", 30000, "--strict", "--out", folder / "choice.json", "--dump-outcomes", folder / "outcomes.json"]
        if case == REVIEW_SETUP_CACHE:
            command_args.append("--verify-pending-cache")
        files = {}
    elif case in FIELDS:
        root_name, mode = FIELDS[case]
        root = trial / f"field-inputs/roots/{root_name}"
        manifest = json.loads((trial / "field-prepared.json").read_text(encoding="utf-8"))["asset_sha256"]
        first, second = ("A992", "3331") if root_name == "A" else ("CA749", "CB984")
        (route1,) = root.glob(f"{first}*.json")
        (route2,) = root.glob(f"{second}*.json")
        settings = root / "settings.json"
        files = {path.name: checked_hash(path, manifest[str(path.relative_to(trial / "field-inputs"))])
                 for path in (route1, route2, settings, root / "ComparisonRootState.txt")}
        artifact = trial / "field-bin/OfflineSearchHarness.dll"
        command_args = [route1, route2, settings, folder, "saved-native" if case == SAVED_NATIVE else "cs", "ProgressionFirst", mode]
        if case == KNOWN_INCUMBENT:
            check(arm == "A", "The original incumbent has a candidate-only positive control.")
            route = trial / "field-inputs/B-known-incumbent.json"
            files[route.name] = checked_hash(route, KNOWN_INCUMBENT_SHA)
            command_args[4] = "known-incumbent"
            command_args.append(route)
    elif case in CORPORA or case in (EXPIRY, REVIEW_RETRY):
        case_id = RETRY_ROOT if case == REVIEW_RETRY else CORPORA["normal" if case == EXPIRY else case]
        if case == EXPIRY:
            env["SMOKE559F_EXPIRY"] = "1"
        artifact = trial / "corpora-bin/OfflineSearchHarness.dll"
        files = {case_id: sha(trial / f"baseline-source/coverage/corpora/novelty/{case_id}.json")}
        command_args = ["--bench-corpora", "--tier", "dev", "--filter", case_id, "--profile", "Medium", "--dop", 4,
                        "--search-mode", "Coordinator", "--potion-policy", "Smart", "--budget-ms", 30000,
                        "--stop-at-zero-loss", "--dump-outcomes", folder / "outcomes.json"]
        if case == REVIEW_RETRY:
            env["SMOKE559F_RETRY"] = "1"
            command_args.extend(["--nodes", "1000"])
    else:
        artifact = trial / "cd-bin/Probe.dll"
        opening, settings, files = cd_assets(case)
        shutil.copyfile(settings, folder / "user/combat_solver_settings.json")
        command_args = [opening, case.split("-")[0], "compare", folder]
    command = [str(DOTNET), str(artifact), *map(str, command_args)]
    print(f"{case}/{arm} waiting in HostLock for >{args.limit_gib + 3} GiB physical and commit", flush=True)
    with (folder / "run.jsonl").open("x", encoding="utf-8", buffering=1) as journal, (folder / "admission.jsonl").open(
        "x", encoding="utf-8", buffering=1
    ) as waiting, (folder / "stdout.log").open("xb", buffering=0) as stdout, (folder / "stderr.log").open("xb", buffering=0) as stderr:
        def record(**values):
            journal.write(json.dumps({"utc": time.time(), **values}, ensure_ascii=False) + "\n")

        done = Event()

        def sample_wait():
            while not done.is_set():
                waiting.write(json.dumps(memory()) + "\n")
                done.wait(10)

        sampler = Thread(target=sample_wait, daemon=True)
        record(command=command, inputs=files, solver=str(solver), solver_sha256=solver_hash.lower(), source=source,
               harness_sha256=sha(artifact), runtime_sha256=NATIVE_HASHES, host_lock_module=HostLock.__module__,
               job_limit=size, minimum_available=size + 3 * GIB, gc_limit=3 * size // 4)
        sampler.start()
        try:
            with HostLock(ticket="559F扩宽保底-smoke").start(command, memory_limit=size, minimum_available=size + 3 * GIB,
                    cwd=folder, env=env, stdin=subprocess.DEVNULL, stdout=stdout, stderr=stderr) as process:
                done.set()
                record(pid=process.pid, admission=process.admission, lock_wait_polls=process.lock_wait_polls,
                       lock_acquired=process.lock_acquired_at, job=process.job_usage())
                with _monitor(process, sys.executable, folder, stderr, None, env):
                    code = process.wait()
                record(exit=code, job=process.job_usage(), memory_events=process.memory_events())
            record(lock_released=process.lock_released)
        finally:
            done.set()
            sampler.join()
    result = row(folder)
    print(json.dumps(result, ensure_ascii=False), flush=True)
    return result


def summarize(trial, output):
    rows = [row(path.parent) for path in sorted(trial.glob("cells/*/*/run.jsonl"))]
    main = [item for item in rows if item["case"] in CASES]
    diagnostics = [item for item in rows if item["case"] not in CASES]
    roots = {case: sorted({item["root_sha256"] for item in rows if item["case"] == case and item["root_sha256"]})
             for case in CASES}
    main_stops = Counter((item["arm"], stop["message"].split()[1].removeprefix("reason="))
                         for item in main if item["valid"] for stop in item["main_stop_events"])
    summary = {"rows": main, "diagnostic_rows": diagnostics, "scheduled_cells": len(CASES) * len(ARMS),
               "valid_cells": sum(item["valid"] for item in main),
               "main_stop_counts": [{"arm": arm, "reason": reason, "count": count} for (arm, reason), count in sorted(main_stops.items())],
               "root_fingerprints": roots, "root_mismatches": [case for case, hashes in roots.items() if len(hashes) > 1]}
    with output.open("x", encoding="utf-8") as stream:
        json.dump(summary, stream, indent=2, ensure_ascii=False)
        stream.write("\n")
    return bool(summary["root_mismatches"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("prepare", "prepare-field", "run", "summarize"))
    parser.add_argument("trial", type=Path)
    parser.add_argument("--case", action="append", choices=(*CASES, EXPIRY, INCUMBENT, REVIEW_SETUP, REVIEW_SETUP_CACHE, REVIEW_RETRY, *FIELDS))
    parser.add_argument("--arm", action="append", choices=ARMS)
    parser.add_argument("--candidate", type=Path)
    parser.add_argument("--candidate-source")
    parser.add_argument("--candidate-sha256")
    parser.add_argument("--limit-gib", type=int, choices=(1, 2, 4), default=2)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--incumbent-harness", type=Path)
    parser.add_argument("--field-source", type=Path, default=SOURCE559E)
    parser.add_argument("--resume", action="store_true", help="Run unscheduled cells and return any preserved failed cells as failures.")
    args = parser.parse_args()
    trial = args.trial.resolve()
    if args.mode == "summarize":
        return int(summarize(trial, args.out or trial / "summary.json"))
    check(SCRATCH.resolve() in trial.parents, f"Trial must live under {SCRATCH}")
    if args.mode == "prepare":
        prepare(trial)
        return 0
    if args.mode == "prepare-field":
        prepare_field(trial, args.field_source)
        return 0
    cases, arms = args.case or CASES, args.arm or ARMS
    if EXPIRY in cases:
        check(set(arms) <= {"baseline", "A"}, "Expiry diagnostic supports baseline and A only.")
    if any(case in (INCUMBENT, REVIEW_SETUP, REVIEW_SETUP_CACHE) for case in cases):
        check(arms == ["A"] and args.incumbent_harness, "Native checks require --arm A and --incumbent-harness.")
    if set(arms) - {"baseline"}:
        check(args.candidate and re.fullmatch(r"[a-f0-9]{40}", args.candidate_source or "")
              and re.fullmatch(r"[a-fA-F0-9]{64}", args.candidate_sha256 or ""),
              "Candidate arms require --candidate, --candidate-source (assembly commit) and --candidate-sha256.")
    failures = 0
    for index, case in enumerate(cases):
        offset = index % len(arms)
        for arm in (*arms[offset:], *arms[:offset]):
            folder = trial / "cells" / case / arm
            if args.resume and folder.is_dir():
                previous = row(folder)
                expected_sha = BASE_SHA if arm == "baseline" else args.candidate_sha256.lower()
                check(previous["solver_sha256"] == expected_sha, f"Resume has a different solver for {case}/{arm}")
                failures += not previous["valid"]
                continue
            failures += not run_cell(trial, case, arm, args)["valid"]
    return int(bool(failures))


if __name__ == "__main__":
    raise SystemExit(main())
