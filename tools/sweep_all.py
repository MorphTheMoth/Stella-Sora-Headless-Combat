#!/usr/bin/env python3
"""Exhaustive headless combat sweep across all playable units, potentials, discs, and notes.

Reads live game data via `StellaSoraHeadless.Cli.dll --dump-catalog` (auto-generated if
missing), partitions all playable units into Main (M1/M2) and Support (S1/S2) runs covering
100% of playable potentials, batches all discs (Main + Sub slots) with max sub-notes to
unlock every SecondarySkill, automatically isolates failing paired/batched runs, and audits
every generated log with `tools/audit_log.py`.

All simulation logs are saved under `outputs/saved logs/<YYYYMMDD-HHMMSS>-<label>/`
per AGENTS.md.
"""
import argparse
import collections
import concurrent.futures
import datetime
import json
import math
import os
import re
import shutil
import subprocess
import sys
import threading
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CLI_DLL = os.path.join(ROOT, "src", "Cli", "bin", "Release", "net10.0", "StellaSoraHeadless.Cli.dll")
AUDIT_PY = os.path.join(ROOT, "tools", "audit_log.py")
DEFAULT_CATALOG = os.path.join(ROOT, "outputs", "catalog.json")
SAVED_LOGS_ROOT = os.path.join(ROOT, "outputs", "saved logs")
def _load_en_lang_dir():
    cfg_path = os.path.join(ROOT, "config.json")
    if os.path.exists(cfg_path):
        try:
            return json.load(open(cfg_path, encoding="utf-8")).get("enLangDir") or ""
        except Exception:
            return ""
    return ""


EN_LANG_DIR = _load_en_lang_dir()

BENIGN_UNITY_SUBSTRINGS = ()

LIVE_GAME_QUIRK_PATTERNS = (
    ("13401_no_reload_clip", re.compile(r'13401_Actor\(Clone\)的"弹药重装"动作数据未配置')),
    ("missing_effect_15753201", re.compile(r"\[GameData WARN\] Skipped effect 15753201 for character 157")),
)

EXPECTED_WARNS_BY_PHASE = {
    "main": {
        "record: no discs in record",
        "record: no disc notes in record",
        "emblems: no emblems/gems on any character (Emblems tab will be empty)",
    },
    "support": {
        "record: no discs in record",
        "record: no disc notes in record",
        "emblems: no emblems/gems on any character (Emblems tab will be empty)",
    },
    "discs": {
        "record: no potentials on any character",
        "emblems: no emblems/gems on any character (Emblems tab will be empty)",
    },
}

SUMMARY_RE = re.compile(
    r"^(Completed|Failed|Player defeated|Stopped before time limit) in (\d+) ms \| "
    r"frames=(\d+) sim=([\d.]+)s hits=(\d+) dmg=(\d+) out=(.*)$"
)
APPLIED_RE = re.compile(r"Applied (\d+) of (\d+) Phase 2 effects(?: \(skipped (\d+) absent in Effect\.bin\))?\.")
BUILD_RE = re.compile(r"secSkills=(\d+)")
POS_DIAG_RE = re.compile(r"\[Frame (?:0|100|300|1000|\d+) t=[\d.]+s\].*pos=")
RUNTIME_ERROR_RE = re.compile(
    r"(\[Unity ERROR\]|\[Hydrator WARN\]|\[Handoff WARN\]|Dummy 1 patch warning:|"
    r"\[Hydrator\] (?:Asset miss|SceneAsset miss|Related resource configuration unavailable|Projectile reference unavailable)|"
    r"\[GameData WARN\]|Exception|LockStep frame \d+ threw:|LockStep time stalled|threw:|"
    r"Effect \d+ for character \d+ failed:|Effect \d+ was not applied|"
    r"did not complete|player-loop message failed|子弹资源不存在|射击时子弹预制体为空|"
    r"asset is empty|gameobject is empty|模型资源 配置项为空|"
    r"missingCombatResource|Cannot hand off build|Cannot apply Phase 2 effects|"
    r"\[PlayerLoop\]|Combat timer did not start|was not found\.)",
    re.IGNORECASE,
)

print_lock = threading.Lock()


def log_progress(msg):
    with print_lock:
        print(msg, flush=True)


def load_en_names():
    char_names, disc_names = {}, {}
    cp = os.path.join(EN_LANG_DIR, "Character.json")
    dp = os.path.join(EN_LANG_DIR, "Disc.json")
    if os.path.exists(cp):
        try:
            raw = json.load(open(cp, encoding="utf-8"))
            for k, v in raw.items():
                parts = k.split(".")
                if len(parts) == 3 and parts[0] == "Character" and parts[2] == "1":
                    char_names[int(parts[1])] = v
        except Exception:
            pass
    if os.path.exists(dp):
        try:
            raw = json.load(open(dp, encoding="utf-8"))
            for k, v in raw.items():
                parts = k.split(".")
                if len(parts) == 3 and parts[0] == "Disc" and parts[2] == "1":
                    disc_names[int(parts[1])] = v
        except Exception:
            pass
    return char_names, disc_names


def ensure_catalog(catalog_path):
    if os.path.exists(catalog_path):
        return json.load(open(catalog_path, encoding="utf-8"))
    if not os.path.exists(CLI_DLL):
        raise FileNotFoundError(f"CLI DLL not found at {CLI_DLL}; build Release first.")
    os.makedirs(os.path.dirname(os.path.abspath(catalog_path)), exist_ok=True)
    log_progress(f"Generating catalog: {catalog_path}")
    proc = subprocess.run(
        ["dotnet", "exec", CLI_DLL, "--dump-catalog", "--out", catalog_path],
        cwd=ROOT,
        capture_output=True,
        text=True,
    )
    if proc.returncode != 0:
        raise RuntimeError(f"--dump-catalog failed (rc={proc.returncode}):\n{proc.stdout}\n{proc.stderr}")
    return json.load(open(catalog_path, encoding="utf-8"))


def build_potential_buckets(catalog, playable_ids):
    pots_by_id = {p["id"]: p for p in catalog["potentials"]}
    cpots_by_id = {cp["id"]: cp for cp in catalog["charPotentials"]}
    pots_by_char = collections.defaultdict(list)
    for p in catalog["potentials"]:
        pots_by_char[p["charId"]].append(p)

    def level_for(pid):
        p = pots_by_id[pid]
        return 1 if p["branchType"] in (1, 2) else max(1, p["maxLevel"])

    buckets = {}
    fallback_assigned = []
    for cid in playable_ids:
        cp = cpots_by_id.get(cid, {})
        ms = list(cp.get("masterSpecific") or [])
        mn = list(cp.get("masterNormal") or [])
        as_ = list(cp.get("assistSpecific") or [])
        an = list(cp.get("assistNormal") or [])
        cm = list(cp.get("common") or [])
        listed = set(ms) | set(mn) | set(as_) | set(an) | set(cm)
        for p in sorted(pots_by_char[cid], key=lambda x: x["id"]):
            pid = p["id"]
            if pid not in listed:
                mod = pid % 100
                if 1 <= mod <= 19:
                    mn.append(pid)
                    bucket_name = "masterNormal"
                elif 21 <= mod <= 39:
                    an.append(pid)
                    bucket_name = "assistNormal"
                else:
                    cm.append(pid)
                    bucket_name = "common"
                fallback_assigned.append((cid, pid, bucket_name))

        def dedup_sorted(ids):
            return sorted(dict.fromkeys(ids))

        m1 = dedup_sorted([i for i in ms if pots_by_id[i]["build"] != 2] + [i for i in mn if pots_by_id[i]["build"] != 2] + cm)
        m2 = dedup_sorted([i for i in ms if pots_by_id[i]["build"] == 2] + [i for i in mn if pots_by_id[i]["build"] != 1] + cm)
        s1 = dedup_sorted([i for i in as_ if pots_by_id[i]["build"] != 2] + [i for i in an if pots_by_id[i]["build"] != 2] + cm)
        s2 = dedup_sorted([i for i in as_ if pots_by_id[i]["build"] == 2] + [i for i in an if pots_by_id[i]["build"] != 1] + cm)
        buckets[cid] = {
            "M1": [(pid, level_for(pid)) for pid in m1],
            "M2": [(pid, level_for(pid)) for pid in m2],
            "S1": [(pid, level_for(pid)) for pid in s1],
            "S2": [(pid, level_for(pid)) for pid in s2],
        }

    all_playable_pots = {p["id"] for p in catalog["potentials"] if p["charId"] in set(playable_ids)}
    covered_pots = {
        pid
        for cid in playable_ids
        for tag in ("M1", "M2", "S1", "S2")
        for pid, _ in buckets[cid][tag]
    }
    missing = sorted(all_playable_pots - covered_pots)
    if missing:
        raise AssertionError(f"Potential coverage gap: {len(missing)} uncovered potentials: {missing[:20]}")
    return buckets, len(all_playable_pots), fallback_assigned


def compute_max_notes(catalog):
    max_req = {}
    for n in catalog["notes"]:
        max_req[n["id"]] = 0
    for s in catalog["secondarySkills"]:
        raw = s.get("needSubNoteSkills") or ""
        if not raw or raw == "{}":
            continue
        try:
            obj = json.loads(raw)
        except json.JSONDecodeError:
            continue
        for nk, nv in obj.items():
            nid = int(nk)
            max_req[nid] = max(max_req.get(nid, 0), int(nv))
    return {nid: max(1, cnt) for nid, cnt in sorted(max_req.items())}


def make_main_jobs(selected_units, buckets, run_dir, time_limit):
    jobs = []
    for cid in selected_units:
        s1 = 103 if cid == 107 else 107
        s2 = 103 if cid == 108 else 108
        team = [cid, s1, s2]
        for tag in ("M1", "M2"):
            pots = buckets[cid][tag]
            jobs.append({
                "run_id": f"main_{cid}_{tag.lower()}",
                "phase": "main",
                "is_isolation": False,
                "role": tag,
                "team": team,
                "tested_units": [cid],
                "potentials": pots,
                "discs": [],
                "main_discs": [],
                "sub_discs": [],
                "notes": {},
                "expected_sec_skills": None,
                "time_limit": time_limit,
                "log_path": os.path.join(run_dir, f"main_{cid}_{tag.lower()}.txt"),
            })
    return jobs


def make_support_jobs(selected_units, buckets, run_dir, time_limit):
    jobs = []
    units = list(selected_units)
    idx = 0
    while idx < len(units):
        if idx + 1 < len(units):
            ua, ub = units[idx], units[idx + 1]
            idx += 2
            carrier_main = 127 if (103 in (ua, ub)) else 103
            team = [carrier_main, ua, ub]
            for tag in ("S1", "S2"):
                pots = buckets[ua][tag] + buckets[ub][tag]
                jobs.append({
                    "run_id": f"sup_{ua}_{ub}_{tag.lower()}",
                    "phase": "support",
                    "is_isolation": False,
                    "role": tag,
                    "team": team,
                    "tested_units": [ua, ub],
                    "potentials": pots,
                    "discs": [],
                    "main_discs": [],
                    "sub_discs": [],
                    "notes": {},
                    "expected_sec_skills": None,
                    "time_limit": time_limit,
                    "log_path": os.path.join(run_dir, f"sup_{ua}_{ub}_{tag.lower()}.txt"),
                })
        else:
            ux = units[idx]
            idx += 1
            jobs.append(make_support_solo_job(ux, "S1", buckets, run_dir, time_limit, is_isolation=False))
            jobs.append(make_support_solo_job(ux, "S2", buckets, run_dir, time_limit, is_isolation=False))
    return jobs


def make_support_solo_job(ux, tag, buckets, run_dir, time_limit, is_isolation=True):
    carrier_main = 127 if ux == 103 else 103
    filler = 107
    if filler in (carrier_main, ux):
        filler = 108
    if filler in (carrier_main, ux):
        filler = 113
    prefix = "sup_iso" if is_isolation else "sup_solo"
    run_id = f"{prefix}_{ux}_{tag.lower()}"
    return {
        "run_id": run_id,
        "phase": "support",
        "is_isolation": is_isolation,
        "role": tag,
        "team": [carrier_main, ux, filler],
        "tested_units": [ux],
        "potentials": buckets[ux][tag],
        "discs": [],
        "main_discs": [],
        "sub_discs": [],
        "notes": {},
        "expected_sec_skills": None,
        "time_limit": time_limit,
        "log_path": os.path.join(run_dir, f"{run_id}.txt"),
    }


def make_disc_jobs(catalog, selected_discs, passed_units, run_dir, time_limit):
    chars_by_id = {c["id"]: c for c in catalog["characters"]}
    discs_by_id = {d["id"]: d for d in catalog["discs"]}
    ms_levels = collections.defaultdict(list)
    for r in catalog["mainSkills"]:
        ms_levels[r["groupId"]].append(r["level"])

    def max_star(did):
        mg = discs_by_id[did]["mainSkillGroupId"]
        lvs = ms_levels.get(mg, [])
        return min(5, max(lvs) - 1) if lvs else 0

    def expected_sec(dids):
        tot = 0
        for did in dids:
            d = discs_by_id[did]
            if d["secondarySkillGroupId1"] > 0:
                tot += 1
            if d["secondarySkillGroupId2"] > 0:
                tot += 1
        return tot

    # Build 3-char carrier team per EET strictly from passed_units where possible.
    fallback_team = [103, 107, 108]
    passed_sorted = sorted(passed_units)
    carrier_by_eet = {}
    for eet in range(1, 8):
        if eet == 7:
            team = [u for u in fallback_team if u in passed_units]
        else:
            team = [u for u in passed_sorted if chars_by_id.get(u, {}).get("eet") == eet][:3]
        for fb in fallback_team + passed_sorted:
            if len(team) >= 3:
                break
            if fb not in team:
                team.append(fb)
        if len(team) < 3:
            team = list(fallback_team)
        carrier_by_eet[eet] = team

    max_notes = compute_max_notes(catalog)

    by_eet = collections.defaultdict(list)
    for did in sorted(selected_discs):
        by_eet[discs_by_id[did]["eet"]].append(did)

    batches = []
    for eet in sorted(by_eet.keys()):
        dids = by_eet[eet]
        for i in range(0, len(dids), 3):
            batches.append((eet, dids[i:i + 3]))

    all_selected_sorted = sorted(selected_discs)
    jobs = []
    for bi, (eet, raw_main_dids) in enumerate(batches):
        main_dids = list(raw_main_dids)
        # Pad short main batches to 3 distinct discs so sub_discs always land in slots 3..5.
        if len(batches) > 1 and len(main_dids) < 3:
            for cand in by_eet[eet] + all_selected_sorted:
                if len(main_dids) >= 3:
                    break
                if cand not in main_dids:
                    main_dids.append(cand)
        sub_dids = []
        if len(batches) > 1:
            offset = 1
            while len(sub_dids) < 3 and offset < len(batches):
                _, cand_dids = batches[(bi + offset) % len(batches)]
                for cd in cand_dids:
                    if cd not in main_dids and cd not in sub_dids and len(sub_dids) < 3:
                        sub_dids.append(cd)
                offset += 1
        all_dids = main_dids + sub_dids
        disc_specs = [(did, max_star(did)) for did in all_dids]
        run_id = f"disc_eet{eet}_b{bi:02d}_{'_'.join(str(x) for x in raw_main_dids)}"
        jobs.append({
            "run_id": run_id,
            "phase": "discs",
            "is_isolation": False,
            "role": f"EET{eet}",
            "team": carrier_by_eet.get(eet, fallback_team),
            "tested_units": [],
            "potentials": [],
            "discs": disc_specs,
            "main_discs": main_dids,
            "tested_main_discs": raw_main_dids,
            "sub_discs": sub_dids,
            "notes": max_notes,
            "expected_sec_skills": expected_sec(main_dids[:3]),
            "time_limit": time_limit,
            "log_path": os.path.join(run_dir, f"{run_id}.txt"),
        })
    return jobs, carrier_by_eet, max_notes


def make_disc_solo_job(did, eet, team, max_notes, catalog, run_dir, time_limit, slot_tag="main"):
    discs_by_id = {d["id"]: d for d in catalog["discs"]}
    ms_levels = collections.defaultdict(list)
    for r in catalog["mainSkills"]:
        ms_levels[r["groupId"]].append(r["level"])
    d = discs_by_id[did]
    lvs = ms_levels.get(d["mainSkillGroupId"], [])
    star = min(5, max(lvs) - 1) if lvs else 0
    exp_sec = (1 if d["secondarySkillGroupId1"] > 0 else 0) + (1 if d["secondarySkillGroupId2"] > 0 else 0)
    run_id = f"disc_iso_{slot_tag}_{did}"
    return {
        "run_id": run_id,
        "phase": "discs",
        "is_isolation": True,
        "role": f"ISO_{slot_tag.upper()}_EET{eet}",
        "team": team,
        "tested_units": [],
        "potentials": [],
        "discs": [(did, star)],
        "main_discs": [did],
        "sub_discs": [],
        "notes": max_notes,
        "expected_sec_skills": exp_sec,
        "time_limit": time_limit,
        "log_path": os.path.join(run_dir, f"{run_id}.txt"),
    }


def is_benign_line(line):
    return any(s in line for s in BENIGN_UNITY_SUBSTRINGS)


def parse_time_sec(ts):
    if not isinstance(ts, str):
        return None
    try:
        total = 0.0
        for part in ts.strip().split(":"):
            total = total * 60.0 + float(part)
        return total
    except ValueError:
        return None


def parse_ndjson_log(log_path):
    hit_counts = collections.Counter()
    hit_dmg = collections.Counter()
    casts_nonzero = collections.Counter()
    last_cast_s = {}
    hit_slots = collections.defaultdict(collections.Counter)
    summon_hits = collections.Counter()
    summon_dmg = collections.Counter()
    if not os.path.exists(log_path):
        return hit_counts, hit_dmg, casts_nonzero, last_cast_s, hit_slots, summon_hits, summon_dmg
    with open(log_path, encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line.startswith("{"):
                continue
            try:
                ev = json.loads(line)
            except json.JSONDecodeError:
                continue
            t = ev.get("Type")
            if t == "Hit":
                att = ev.get("Attacker") or ""
                dmg = (ev.get("DamageParams") or {}).get("finalDamage", 0) or 0
                slot = (ev.get("HitConfig") or {}).get("skillSlotType")
                hit_counts[att] += 1
                hit_dmg[att] += dmg
                if slot is not None:
                    hit_slots[att][slot] += 1
                if att.startswith("e:") and len(att) >= 5 and att[2:5].isdigit():
                    prefix = att[2:5]
                    summon_hits[prefix] += 1
                    summon_dmg[prefix] += dmg
            elif t == "Skill Cast":
                ts = ev.get("Time")
                if ts != "00:00.000":
                    sid = ev.get("SkillId")
                    if sid is not None:
                        casts_nonzero[sid] += 1
                        sec = parse_time_sec(ts)
                        if sec is not None and sec > last_cast_s.get(sid, -1.0):
                            last_cast_s[sid] = sec
    return hit_counts, hit_dmg, casts_nonzero, last_cast_s, hit_slots, summon_hits, summon_dmg


def run_audit(log_path, phase):
    if not os.path.exists(log_path) or os.path.getsize(log_path) == 0:
        return -1, ["integrity: log file missing or empty"], [], []
    proc = subprocess.run(
        [sys.executable, AUDIT_PY, log_path],
        capture_output=True,
        text=True,
    )
    audit_fails, expected_warns, unexpected_warns = [], [], []
    in_findings = False
    exp_set = EXPECTED_WARNS_BY_PHASE.get(phase, set())
    for line in proc.stdout.splitlines():
        if line.strip() == "== FINDINGS ==":
            in_findings = True
            continue
        if not in_findings:
            continue
        if line.startswith("[FAIL] "):
            audit_fails.append(line[7:].strip())
        elif line.startswith("[WARN] "):
            msg = line[7:].strip()
            if msg in exp_set:
                expected_warns.append(msg)
            else:
                unexpected_warns.append(msg)
    return proc.returncode, audit_fails, expected_warns, unexpected_warns


def execute_job(job, chars_by_id, ult_ids_by_char, skill_ids_by_char, timeout_s):
    cmd = [
        "dotnet", "exec", CLI_DLL,
        "--team", ",".join(str(x) for x in job["team"]),
        "--time-limit", str(job["time_limit"]),
        "--out", job["log_path"],
    ]
    if job["potentials"]:
        cmd += ["--potentials", ",".join(f"{pid}:{lv}" for pid, lv in job["potentials"])]
    if job["discs"]:
        cmd += ["--disc", ",".join(f"{did}:90:8:{star}" for did, star in job["discs"])]
    if job["notes"]:
        cmd += ["--notes", ",".join(f"{nid}:{cnt}" for nid, cnt in sorted(job["notes"].items()))]

    t0 = time.monotonic()
    timed_out = False
    rc = None
    stdout, stderr = "", ""
    try:
        proc = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, timeout=timeout_s)
        rc = proc.returncode
        stdout = proc.stdout or ""
        stderr = proc.stderr or ""
    except subprocess.TimeoutExpired as ex:
        timed_out = True
        stdout = (ex.stdout or "") if isinstance(ex.stdout, str) else (ex.stdout or b"").decode("utf-8", errors="replace")
        stderr = (ex.stderr or "") if isinstance(ex.stderr, str) else (ex.stderr or b"").decode("utf-8", errors="replace")
    wall_ms = int((time.monotonic() - t0) * 1000)

    combined_lines = (stdout + "\n" + stderr).splitlines()
    summary_status = None
    elapsed_ms = wall_ms
    frames = 0
    sim_s = 0.0
    total_hits = 0
    total_dmg = 0
    phase2_applied = None
    phase2_total = None
    phase2_skipped_missing = 0
    sec_skills = None
    runtime_errors = []
    info_flags = []
    pos_diag = []
    capture_stack = 0

    for raw_line in combined_lines:
        line = raw_line.rstrip()
        if not line:
            continue
        m = SUMMARY_RE.match(line.strip())
        if m:
            summary_status = m.group(1)
            elapsed_ms = int(m.group(2))
            frames = int(m.group(3))
            sim_s = float(m.group(4))
            total_hits = int(m.group(5))
            total_dmg = int(m.group(6))
            continue
        m2 = APPLIED_RE.search(line)
        if m2:
            phase2_applied = int(m2.group(1))
            phase2_total = int(m2.group(2))
            phase2_skipped_missing = int(m2.group(3)) if m2.group(3) else 0
        m3 = BUILD_RE.search(line)
        if m3:
            sec_skills = int(m3.group(1))
        if POS_DIAG_RE.search(line):
            pos_diag.append(line.strip())

        matched_quirk = None
        for qname, qre in LIVE_GAME_QUIRK_PATTERNS:
            if qre.search(line):
                matched_quirk = qname
                break
        if matched_quirk:
            tag = f"live_game_quirk:{matched_quirk}"
            if tag not in info_flags:
                info_flags.append(tag)
            capture_stack = 0
            continue

        if is_benign_line(line):
            capture_stack = 0
            continue
        if RUNTIME_ERROR_RE.search(line):
            runtime_errors.append(line.strip())
            capture_stack = 6 if ("Exception" in line or "threw:" in line) else 0
        elif capture_stack > 0 and (line.startswith("   at ") or line.startswith("  at ") or line.startswith("--->") or line.lstrip().startswith("System.")):
            runtime_errors.append(line.strip())
            capture_stack -= 1
        else:
            capture_stack = 0

    if timed_out:
        runtime_errors.append(f"Process timed out after {timeout_s}s")

    hit_counts, hit_dmg, casts_nonzero, last_cast_s, hit_slots, summon_hits, summon_dmg = parse_ndjson_log(job["log_path"])
    audit_rc, audit_fails, expected_warns, unexpected_warns = run_audit(job["log_path"], job["phase"])

    # Kit liveness & per-unit metrics
    unit_metrics = {}
    kit_fails = []
    kit_warns = []
    for cid in job["tested_units"]:
        ch = chars_by_id[cid]
        att = f"p:{cid}"
        h = hit_counts.get(att, 0)
        d = hit_dmg.get(att, 0)
        sh = summon_hits.get(str(cid), 0)
        sd = summon_dmg.get(str(cid), 0)
        n_id = ch["normalAtkId"]
        s_id = ch["skillId"]
        a_id = ch["assistSkillId"]
        u_id = ch["ultimateId"]
        ult_ids = ult_ids_by_char.get(cid, {u_id} if u_id else set())
        skill_ids = skill_ids_by_char.get(cid, {s_id} if s_id else set())
        n_casts = casts_nonzero.get(n_id, 0) if n_id else 0
        s_casts = sum(casts_nonzero.get(sid, 0) for sid in skill_ids)
        a_casts = casts_nonzero.get(a_id, 0) if a_id else 0
        u_casts = sum(casts_nonzero.get(uid, 0) for uid in ult_ids)
        ult_hits = hit_slots.get(att, {}).get(4, 0)
        last_skill_candidates = [last_cast_s[sid] for sid in skill_ids if sid in last_cast_s]
        last_skill_s = max(last_skill_candidates) if last_skill_candidates else None
        normal_hits = hit_slots.get(att, {}).get(5, 0) + hit_slots.get(att, {}).get(1, 0)
        unit_metrics[str(cid)] = {
            "hits": h,
            "damage": d,
            "summonHits": sh,
            "summonDamage": sd,
            "normalCasts": n_casts,
            "normalHits": normal_hits,
            "skillCasts": s_casts,
            "lastSkillCastS": last_skill_s,
            "assistCasts": a_casts,
            "ultCasts": u_casts,
            "ultHits": ult_hits,
        }
        if job["phase"] == "main":
            if (h + sh) == 0 or (d + sd) == 0:
                kit_fails.append(f"main {cid}: hits={h}+{sh} dmg={d}+{sd}")
            if n_id and n_casts == 0 and normal_hits == 0:
                kit_warns.append(f"main {cid}: NormalAtk {n_id} never cast or hit")
            if s_id and s_casts == 0:
                kit_warns.append(f"main {cid}: Skill {s_id} never cast")
            elif s_id and s_casts < 4:
                kit_warns.append(f"main {cid}: Skill {s_id} low casts={s_casts}")
            elif s_id and sim_s >= 150 and last_skill_s is not None and last_skill_s < 90:
                kit_warns.append(f"main {cid}: Skill {s_id} stopped early at {last_skill_s:.1f}s (casts={s_casts})")
            if u_id and u_casts == 0 and ult_hits == 0:
                kit_warns.append(f"main {cid}: Ultimate {sorted(ult_ids)} never cast")
        elif job["phase"] == "support":
            if a_id and a_casts == 0:
                kit_warns.append(f"support {cid}: AssistSkill {a_id} never cast")
            elif a_id and a_casts < 6:
                kit_warns.append(f"support {cid}: AssistSkill {a_id} low casts={a_casts}")
            if u_id and u_casts == 0 and ult_hits == 0:
                kit_warns.append(f"support {cid}: Ultimate {sorted(ult_ids)} never cast")
            if h == 0 and sh == 0:
                info_flags.append(f"zero_support_hits:{cid}")

    # Check Phase 2 effects & secSkills (allow only explicitly flagged absent-in-Effect.bin quirk skips).
    known_missing_skips = 1 if "live_game_quirk:missing_effect_15753201" in info_flags else 0
    p2_fail = (
        phase2_applied is not None
        and phase2_total is not None
        and (phase2_applied + min(phase2_skipped_missing, known_missing_skips)) < phase2_total
    )
    sec_fail = (
        job["phase"] == "discs"
        and job["expected_sec_skills"] is not None
        and sec_skills != job["expected_sec_skills"]
    )
    if sec_fail:
        runtime_errors.append(f"SecondarySkills mismatch: got {sec_skills}, expected {job['expected_sec_skills']}")
    if p2_fail:
        runtime_errors.append(f"Phase 2 effects incomplete: applied {phase2_applied} of {phase2_total} (skipped {phase2_skipped_missing})")

    # Also treat non-empty audit WARN "team member X never landed a hit" specially when X is a tested support
    # that cast its AssistSkill (keep it visible in unexpected_warns, but flag whether isolation is needed).
    non_pure_support_warns = []
    for w in unexpected_warns:
        m_nh = re.match(r"record: team member (\d+) never landed a hit", w)
        if job["phase"] == "support" and m_nh:
            nh_cid = int(m_nh.group(1))
            if nh_cid in job["tested_units"] and unit_metrics.get(str(nh_cid), {}).get("assistCasts", 0) > 0:
                continue
        non_pure_support_warns.append(w)

    has_fail = (
        timed_out
        or rc != 0
        or summary_status != "Completed"
        or p2_fail
        or sec_fail
        or bool(runtime_errors)
        or bool(audit_fails)
        or audit_rc == 2
        or bool(kit_fails)
    )
    has_warn = (not has_fail) and (bool(unexpected_warns) or bool(kit_warns))
    status = "FAIL" if has_fail else ("WARN" if has_warn else "PASS")
    needs_isolation = has_fail or bool(non_pure_support_warns) or bool(kit_warns)

    result = {
        "run_id": job["run_id"],
        "phase": job["phase"],
        "is_isolation": job["is_isolation"],
        "role": job["role"],
        "team": job["team"],
        "tested_units": job["tested_units"],
        "potential_count": len(job["potentials"]),
        "main_discs": job["main_discs"],
        "sub_discs": job["sub_discs"],
        "expected_sec_skills": job["expected_sec_skills"],
        "sec_skills": sec_skills,
        "status": status,
        "needs_isolation": needs_isolation,
        "returncode": rc,
        "timed_out": timed_out,
        "summary_status": summary_status,
        "wall_ms": wall_ms,
        "elapsed_ms": elapsed_ms,
        "frames": frames,
        "sim_s": sim_s,
        "total_hits": total_hits,
        "total_dmg": total_dmg,
        "phase2_applied": phase2_applied,
        "phase2_total": phase2_total,
        "phase2_skipped_missing": phase2_skipped_missing,
        "audit_rc": audit_rc,
        "audit_fails": audit_fails,
        "expected_warns": expected_warns,
        "unexpected_warns": unexpected_warns,
        "kit_fails": kit_fails,
        "kit_warns": kit_warns,
        "info_flags": info_flags,
        "runtime_errors": runtime_errors[:40],
        "pos_diag": pos_diag if (has_fail or kit_warns) else [],
        "unit_metrics": unit_metrics,
        "log_path": os.path.relpath(job["log_path"], ROOT),
    }
    return result


def run_batch(label, jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, workers, timeout_s):
    if not jobs:
        return []
    log_progress(f"\n=== Running {label}: {len(jobs)} job(s) with {workers} worker(s) ===")
    results = []
    done = 0
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as ex:
        fut_map = {ex.submit(execute_job, j, chars_by_id, ult_ids_by_char, skill_ids_by_char, timeout_s): j for j in jobs}
        for fut in concurrent.futures.as_completed(fut_map):
            res = fut.result()
            results.append(res)
            done += 1
            extra = ""
            if res["runtime_errors"]:
                extra = f" | err={res['runtime_errors'][0][:90]}"
            elif res["kit_fails"]:
                extra = f" | kit={res['kit_fails'][0]}"
            elif res["audit_fails"]:
                extra = f" | audit={res['audit_fails'][0]}"
            elif res["kit_warns"]:
                extra = f" | kwarn={res['kit_warns'][0]}"
            elif res["unexpected_warns"]:
                extra = f" | warn={res['unexpected_warns'][0]}"
            log_progress(
                f"  [{done:3d}/{len(jobs):3d}] {res['status']:4s} {res['run_id']:36s} "
                f"f={res['frames']:4d} h={res['total_hits']:4d} dmg={res['total_dmg']:>10,d} "
                f"p2={res['phase2_applied']}/{res['phase2_total']} {res['wall_ms']/1000:.1f}s{extra}"
            )
    results.sort(key=lambda r: r["run_id"])
    return results


def write_markdown_report(report, md_path):
    lines = [
        f"# StellaSoraHeadless Exhaustive Sweep Report",
        "",
        f"- **Generated:** {report['generated_at']}",
        f"- **Run dir:** `{report['run_dir']}`",
        f"- **Time limit:** {report['time_limit']}s | **Workers:** {report['workers']} | **Wall time:** {report['wall_seconds']:.1f}s",
        f"- **Playable units:** {report['coverage']['playable_units']} (non-playable excluded: {report['coverage']['non_playable_units']})",
        f"- **Potentials covered:** {report['coverage']['potentials_covered']} / {report['coverage']['potentials_total']}",
        f"- **Discs covered:** {report['coverage']['discs_covered']} / {report['coverage']['discs_total']} | **Notes:** {len(report['coverage']['notes'])}",
        "",
        "## Summary Counts",
        "",
        "| Phase | Runs | PASS | WARN | FAIL |",
        "|---|---:|---:|---:|---:|",
    ]
    for phase_key in ("main", "support", "support_iso", "discs", "discs_iso"):
        rs = [r for r in report["results"] if (
            (phase_key == "main" and r["phase"] == "main")
            or (phase_key == "support" and r["phase"] == "support" and not r["is_isolation"])
            or (phase_key == "support_iso" and r["phase"] == "support" and r["is_isolation"])
            or (phase_key == "discs" and r["phase"] == "discs" and not r["is_isolation"])
            or (phase_key == "discs_iso" and r["phase"] == "discs" and r["is_isolation"])
        )]
        if not rs:
            continue
        cnt = collections.Counter(r["status"] for r in rs)
        lines.append(f"| {phase_key} | {len(rs)} | {cnt['PASS']} | {cnt['WARN']} | {cnt['FAIL']} |")

    if report["coverage"].get("fallback_potentials"):
        lines += [
            "",
            "### Fallback-Assigned Potentials (missing from CharPotential.bin)",
            "",
            ", ".join(f"char {c} pot {p} -> {b}" for c, p, b in report["coverage"]["fallback_potentials"]),
        ]

    # Failures grouped by signature
    fails = [r for r in report["results"] if r["status"] == "FAIL"]
    lines += ["", f"## Failures ({len(fails)} run(s))", ""]
    if not fails:
        lines.append("None.")
    else:
        grouped = collections.defaultdict(list)
        for r in fails:
            sig = (
                r["runtime_errors"][0] if r["runtime_errors"]
                else (r["kit_fails"][0] if r["kit_fails"]
                else (r["audit_fails"][0] if r["audit_fails"]
                else f"rc={r['returncode']} summary={r['summary_status']}"))
            )
            grouped[sig].append(r)
        for sig, rs in sorted(grouped.items(), key=lambda kv: -len(kv[1])):
            lines.append(f"### `{sig[:160]}` ({len(rs)} run(s))")
            lines.append("")
            for r in rs:
                lines.append(f"- `{r['run_id']}` (team={r['team']}, main_discs={r['main_discs']}, p2={r['phase2_applied']}/{r['phase2_total']}, f={r['frames']}, h={r['total_hits']}, dmg={r['total_dmg']:,}) — `{r['log_path']}`")
                for e in r["runtime_errors"][:6]:
                    lines.append(f"  - `{e[:220]}`")
                for e in r["audit_fails"][:4]:
                    lines.append(f"  - `[audit FAIL] {e}`")
                for e in r["kit_fails"][:4]:
                    lines.append(f"  - `[kit FAIL] {e}`")
            lines.append("")

    # Warnings
    warns = [r for r in report["results"] if r["status"] == "WARN"]
    lines += ["", f"## Unexpected Warnings ({len(warns)} run(s))", ""]
    if not warns:
        lines.append("None.")
    else:
        for r in warns:
            all_w = r["kit_warns"] + r["unexpected_warns"] + [f for f in r["info_flags"] if f.startswith("live_game_quirk:")]
            lines.append(f"- `{r['run_id']}`: " + "; ".join(all_w))
            for pd in r.get("pos_diag", [])[-2:]:
                lines.append(f"  - `{pd[:200]}`")

    quirk_runs = [r for r in report["results"] if any(f.startswith("live_game_quirk:") for f in r.get("info_flags", []))]
    if quirk_runs:
        lines += ["", f"## Transparent Live-Game Data Quirks ({len(quirk_runs)} run(s))", ""]
        for r in quirk_runs:
            qs = [f for f in r["info_flags"] if f.startswith("live_game_quirk:")]
            lines.append(f"- `{r['run_id']}`: " + ", ".join(qs))

    # Per-unit matrix
    char_names = report.get("char_names", {})
    by_main = {}
    by_sup = collections.defaultdict(list)
    for r in report["results"]:
        if r["phase"] == "main" and r["tested_units"]:
            by_main[(r["tested_units"][0], r["role"])] = r
        elif r["phase"] == "support":
            for u in r["tested_units"]:
                by_sup[(u, r["role"])].append(r)

    def fmt_main(r):
        if not r:
            return "-"
        um = r["unit_metrics"].get(str(r["tested_units"][0]), {})
        return f"{r['status']} ({um.get('hits',0)}h/{um.get('damage',0):,}d S:{um.get('skillCasts',0)} U:{um.get('ultCasts',0)})"

    def fmt_sup(rs, cid):
        if not rs:
            return "-"
        iso = [x for x in rs if x["is_isolation"]]
        pick = iso[0] if iso else rs[0]
        um = pick["unit_metrics"].get(str(cid), {})
        tag = "iso " if iso else ""
        return f"{tag}{pick['status']} ({um.get('hits',0)}h A:{um.get('assistCasts',0)} U:{um.get('ultCasts',0)})"

    lines += [
        "",
        "## Per-Unit Matrix (44 playable units)",
        "",
        "| Unit | Name | M1 | M2 | S1 | S2 |",
        "|---:|---|---|---|---|---|",
    ]
    for cid in report["coverage"]["playable_units"]:
        nm = char_names.get(str(cid), str(cid))
        lines.append(
            f"| {cid} | {nm} | {fmt_main(by_main.get((cid, 'M1')))} | {fmt_main(by_main.get((cid, 'M2')))} "
            f"| {fmt_sup(by_sup.get((cid, 'S1')), cid)} | {fmt_sup(by_sup.get((cid, 'S2')), cid)} |"
        )

    # Disc summary
    disc_runs = [r for r in report["results"] if r["phase"] == "discs"]
    if disc_runs:
        lines += [
            "",
            "## Disc Runs",
            "",
            "| Run | Status | Main Discs | Sub Discs | Carrier | SecSkills | Frames | Hits | Dmg | P2 |",
            "|---|---|---|---|---|---|---:|---:|---:|---|",
        ]
        for r in disc_runs:
            lines.append(
                f"| `{r['run_id']}` | {r['status']} | {r['main_discs']} | {r['sub_discs']} | {r['team']} "
                f"| {r['sec_skills']}/{r['expected_sec_skills']} | {r['frames']} | {r['total_hits']} | {r['total_dmg']:,} | {r['phase2_applied']}/{r['phase2_total']} |"
            )

    with open(md_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--catalog", default=DEFAULT_CATALOG)
    ap.add_argument("--workers", type=int, default=8)
    ap.add_argument("--time-limit", type=int, default=180)
    ap.add_argument("--timeout", type=int, default=150)
    ap.add_argument("--phases", default="main,support,discs")
    ap.add_argument("--only-units", default="")
    ap.add_argument("--only-discs", default="")
    ap.add_argument("--label", default="full-sweep")
    args = ap.parse_args()

    t_start = time.monotonic()
    phases = {p.strip().lower() for p in args.phases.split(",") if p.strip()}
    catalog = ensure_catalog(args.catalog)
    char_names, disc_names = load_en_names()

    chars_by_id = {c["id"]: c for c in catalog["characters"]}
    all_playable_units = sorted(c["id"] for c in catalog["characters"] if c["visible"] and c["available"])
    non_playable_units = sorted(c["id"] for c in catalog["characters"] if not (c["visible"] and c["available"]))
    all_playable_discs = sorted(d["id"] for d in catalog["discs"] if d["visible"] and d["available"])

    only_units = [int(x) for x in args.only_units.split(",") if x.strip()] if args.only_units else None
    only_discs = [int(x) for x in args.only_discs.split(",") if x.strip()] if args.only_discs else None
    selected_units = [u for u in all_playable_units if (only_units is None or u in only_units)]
    selected_discs = [d for d in all_playable_discs if (only_discs is None or d in only_discs)]

    buckets, pots_total, fallback_pots = build_potential_buckets(catalog, all_playable_units)
    log_progress(
        f"Catalog ready: {len(all_playable_units)} playable units (excluded {non_playable_units}), "
        f"{pots_total} playable potentials (100% bucketed; {len(fallback_pots)} fallback), "
        f"{len(all_playable_discs)} discs, {len(catalog['notes'])} notes."
    )

    ts = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
    run_dir_name = f"{ts}-{args.label}"
    run_dir = os.path.join(SAVED_LOGS_ROOT, run_dir_name)
    os.makedirs(run_dir, exist_ok=True)
    log_progress(f"Saving logs to: {run_dir}")

    all_results = []
    passed_units = set(all_playable_units)
    carrier_by_eet = {}
    max_notes = compute_max_notes(catalog)

    # Build alternate ultimate (Type == 5) and main skill (Type == 3) ID lookups per playable unit from catalog skills
    ult_ids_by_char = {}
    skill_ids_by_char = {}
    playable_set = set(all_playable_units)
    for cid in all_playable_units:
        u = chars_by_id[cid].get("ultimateId")
        ult_ids_by_char[cid] = {u} if u else set()
        sk_main = chars_by_id[cid].get("skillId")
        skill_ids_by_char[cid] = {sk_main} if sk_main else set()
    for sk in catalog.get("skills", []):
        sk_type = sk.get("type")
        if sk_type in (3, 5):
            sid_s = str(sk["id"])
            if len(sid_s) == 8 and sid_s[:3].isdigit():
                cid = int(sid_s[:3])
                if cid in playable_set:
                    if sk_type == 5:
                        ult_ids_by_char[cid].add(sk["id"])
                    else:
                        skill_ids_by_char[cid].add(sk["id"])

    if "main" in phases:
        main_jobs = make_main_jobs(selected_units, buckets, run_dir, args.time_limit)
        main_res = run_batch("Phase 1: Main Units + Main/Common Potentials", main_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
        all_results.extend(main_res)
        failed_main = {u for r in main_res if r["status"] == "FAIL" for u in r["tested_units"]}
        passed_units -= failed_main

    if "support" in phases:
        sup_jobs = make_support_jobs(selected_units, buckets, run_dir, args.time_limit)
        sup_res = run_batch("Phase 2: Support Units (paired) + Support/Common Potentials", sup_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
        all_results.extend(sup_res)

        iso_jobs = []
        seen_iso = set()
        for r in sup_res:
            if r["needs_isolation"] and len(r["tested_units"]) > 1:
                for ux in r["tested_units"]:
                    key = (ux, r["role"])
                    if key not in seen_iso:
                        seen_iso.add(key)
                        iso_jobs.append(make_support_solo_job(ux, r["role"], buckets, run_dir, args.time_limit, is_isolation=True))
        if iso_jobs:
            sup_iso_res = run_batch("Phase 2b: Support Solo Isolation", iso_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
            all_results.extend(sup_iso_res)
            failed_sup = {u for r in sup_iso_res if r["status"] == "FAIL" for u in r["tested_units"]}
            passed_units -= failed_sup
        else:
            failed_sup = {u for r in sup_res if r["status"] == "FAIL" for u in r["tested_units"]}
            passed_units -= failed_sup

    if "discs" in phases:
        disc_jobs, carrier_by_eet, max_notes = make_disc_jobs(catalog, selected_discs, passed_units, run_dir, args.time_limit)
        disc_res = run_batch("Phase 3: Discs (Main+Sub batched) + All Max Notes", disc_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
        all_results.extend(disc_res)

        discs_by_id = {d["id"]: d for d in catalog["discs"]}
        iso_jobs = []
        seen_disc_iso = set()
        for r in disc_res:
            if r["needs_isolation"] and len(r["main_discs"]) > 1:
                for did in r["main_discs"]:
                    if did not in seen_disc_iso:
                        seen_disc_iso.add(did)
                        eet = discs_by_id[did]["eet"]
                        iso_jobs.append(make_disc_solo_job(did, eet, r["team"], max_notes, catalog, run_dir, args.time_limit, slot_tag="main"))
        if iso_jobs:
            disc_iso_res = run_batch("Phase 3b: Disc Main Solo Isolation", iso_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
            all_results.extend(disc_iso_res)
            # If a batch failed and all its main discs passed solo, also isolate its sub discs!
            solo_status = {r["main_discs"][0]: r["status"] for r in disc_iso_res if len(r["main_discs"]) == 1}
            sub_iso_jobs = []
            for r in disc_res:
                if r["needs_isolation"] and len(r["main_discs"]) > 1 and all(solo_status.get(d) == "PASS" for d in r["main_discs"]):
                    for sd in r["sub_discs"]:
                        if sd not in seen_disc_iso:
                            seen_disc_iso.add(sd)
                            eet = discs_by_id[sd]["eet"]
                            sub_iso_jobs.append(make_disc_solo_job(sd, eet, r["team"], max_notes, catalog, run_dir, args.time_limit, slot_tag="sub"))
            if sub_iso_jobs:
                sub_iso_res = run_batch("Phase 3c: Disc Sub Solo Isolation", sub_iso_jobs, chars_by_id, ult_ids_by_char, skill_ids_by_char, args.workers, args.timeout)
                all_results.extend(sub_iso_res)

    # Copy up to 30 failing logs to top-level saved logs/ so they show directly in ./view_logs.sh
    copied_fails = []
    for r in all_results:
        if r["status"] == "FAIL" and len(copied_fails) < 30:
            src = os.path.join(ROOT, r["log_path"])
            if os.path.exists(src) and os.path.getsize(src) > 0:
                dst_name = f"{ts}-fail-{r['run_id']}.txt"
                dst = os.path.join(SAVED_LOGS_ROOT, dst_name)
                shutil.copy2(src, dst)
                copied_fails.append(os.path.relpath(dst, ROOT))

    # Refresh outputs/audit.txt via audit_log.py --save on first failing log (or first run)
    audit_target = next((r for r in all_results if r["status"] == "FAIL"), all_results[0] if all_results else None)
    if audit_target:
        target_path = os.path.join(ROOT, audit_target["log_path"])
        if os.path.exists(target_path) and os.path.getsize(target_path) > 0:
            subprocess.run([sys.executable, AUDIT_PY, target_path, "--save"], capture_output=True, text=True)

    wall_seconds = time.monotonic() - t_start
    report = {
        "generated_at": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "run_dir": os.path.relpath(run_dir, ROOT),
        "time_limit": args.time_limit,
        "workers": args.workers,
        "wall_seconds": wall_seconds,
        "phases": sorted(phases),
        "char_names": {str(k): v for k, v in char_names.items()},
        "disc_names": {str(k): v for k, v in disc_names.items()},
        "carrier_by_eet": {str(k): v for k, v in carrier_by_eet.items()},
        "copied_fail_logs": copied_fails,
        "coverage": {
            "playable_units": selected_units,
            "non_playable_units": non_playable_units,
            "potentials_covered": pots_total,
            "potentials_total": pots_total,
            "fallback_potentials": fallback_pots,
            "discs_covered": len(selected_discs) if "discs" in phases else 0,
            "discs_total": len(all_playable_discs),
            "notes": max_notes,
        },
        "results": all_results,
    }

    json_path = os.path.join(ROOT, "outputs", "sweep-report.json")
    md_path = os.path.join(ROOT, "outputs", "sweep-report.md")
    with open(json_path, "w", encoding="utf-8") as f:
        json.dump(report, f, indent=2)
    write_markdown_report(report, md_path)

    cnt = collections.Counter(r["status"] for r in all_results)
    log_progress(
        f"\nDONE in {wall_seconds:.1f}s | runs={len(all_results)} "
        f"PASS={cnt['PASS']} WARN={cnt['WARN']} FAIL={cnt['FAIL']} | "
        f"report={os.path.relpath(md_path, ROOT)}"
    )
    if copied_fails:
        log_progress(f"Copied {len(copied_fails)} failing log(s) to outputs/saved logs/ for ./view_logs.sh.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
