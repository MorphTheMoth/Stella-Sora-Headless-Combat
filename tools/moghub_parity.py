#!/usr/bin/env python3
"""Deep parity comparison between a live MogHub .sslog.gz and a simulated log.

Checks:
  - Record / team / builds (chars, discs, notes, potentials, gems)
  - Skill Cast counts, ordering, timing per SkillId
  - Hit counts, per-skill / per-attacker damage, ordered hit alignment,
    per-hit DamageParams / HitConfig / stats / effects / buffs / attrDict / energy
  - Buff & Effect Add/Remove counts and active uptimes per config/owner
"""
import argparse
import collections
import difflib
import json
import math
import os
import sys
from concurrent.futures import ProcessPoolExecutor

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from sslog_decode import load_events  # noqa: E402


def tsec(v):
    if isinstance(v, (int, float)):
        return float(v)
    if not isinstance(v, str):
        return None
    try:
        t = 0.0
        for p in v.strip().split(":"):
            t = t * 60.0 + float(p)
        return t
    except ValueError:
        return None


def fmt_t(t):
    if t is None:
        return "?"
    return f"{int(t // 60):02d}:{t % 60:06.3f}"


def approx_eq(a, b, eps=1e-6):
    if isinstance(a, bool) or isinstance(b, bool):
        return bool(a) == bool(b)
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        if math.isnan(a) and math.isnan(b):
            return True
        return abs(a - b) <= eps * max(1.0, abs(a), abs(b))
    if isinstance(a, (list, tuple)) and isinstance(b, (list, tuple)):
        return len(a) == len(b) and all(approx_eq(x, y, eps) for x, y in zip(a, b))
    if isinstance(a, dict) and isinstance(b, dict):
        if set(a) != set(b):
            return False
        return all(approx_eq(a[k], b[k], eps) for k in a)
    return a == b


def record_body(ev):
    rec = ev.get("Record")
    return rec if isinstance(rec, dict) else {k: v for k, v in ev.items() if k not in ("Type", "Time")}


def get_records(events):
    return [record_body(e) for e in events if e.get("Type") in ("Record", "Origin")]


def jsonable_diff(a, b, path="", out=None, limit=200):
    if out is None:
        out = []
    if len(out) >= limit:
        return out
    if isinstance(a, dict) and isinstance(b, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a:
                out.append(f"{path}.{k}: missing live, sim={json.dumps(b[k])[:120]}")
            elif k not in b:
                out.append(f"{path}.{k}: live={json.dumps(a[k])[:120]}, missing sim")
            else:
                jsonable_diff(a[k], b[k], f"{path}.{k}", out, limit)
    elif isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
        for i, (x, y) in enumerate(zip(a, b)):
            jsonable_diff(x, y, f"{path}[{i}]", out, limit)
    elif not approx_eq(a, b):
        out.append(f"{path}: live={json.dumps(a)[:120]} sim={json.dumps(b)[:120]}")
    return out


def stats_map(stats_obj):
    m = {}
    if not isinstance(stats_obj, dict):
        return m
    for r in stats_obj.get("attrs") or []:
        if isinstance(r, dict) and "id" in r:
            m[int(r["id"])] = {k: r[k] for k in r if k not in ("id",)}
        elif isinstance(r, dict) and r:
            # limPct row: keep as special key
            m[("lim", json.dumps(r, sort_keys=True))] = r
        # Empty {} rows are padding from positional sparse encoding; ignore.
    return m


def norm_owner(v):
    if isinstance(v, str) and v.startswith("e:"):
        return "e:entity"
    return v


def effects_sig(effects_obj):
    if not isinstance(effects_obj, dict):
        return collections.Counter(), None
    c = collections.Counter()
    for e in effects_obj.get("effects") or []:
        if isinstance(e, dict):
            c[(e.get("configId"), norm_owner(e.get("owner")), e.get("sourceType"), e.get("valueConfigId"))] += 1
        else:
            c[json.dumps(e, sort_keys=True)] += 1
    return c, effects_obj.get("liveCount")


def buffs_map(buffs_obj):
    m = {}
    if not isinstance(buffs_obj, dict):
        return m
    for b in buffs_obj.get("buffs") or []:
        if isinstance(b, dict):
            m[int(b.get("configId", 0))] = (
                b.get("stacks"),
                b.get("totalTime"),
                b.get("leftTime"),
            )
    return m


def buff_entry_eq(a, b):
    if a is None or b is None:
        return a is b
    if a[0] != b[0]:
        return False
    if not approx_eq(a[1], b[1], 1e-6):
        return False
    total = a[1] if isinstance(a[1], (int, float)) else 0
    # Permanent buffs (totalTime < 0) carry a meaningless monotonic leftTime
    # that differs with log warmup duration; ignore it.
    if isinstance(total, (int, float)) and total < 0:
        return True
    return approx_eq(a[2], b[2], 0.2)


def buffs_eq(lm, sm):
    if set(lm) != set(sm):
        return False
    return all(buff_entry_eq(lm[k], sm[k]) for k in lm)


def attrdict_sig(ad):
    if not isinstance(ad, list):
        return collections.Counter()
    c = collections.Counter()
    for x in ad:
        c[json.dumps(x, sort_keys=True)] += 1
    return c


def hit_key(h):
    hc = h.get("HitConfig") or {}
    dp = h.get("DamageParams") or {}
    att = str(h.get("Attacker") or "")
    # Normalize entity summons? Keep player ids exact; entities collapse to e:summon
    if att.startswith("e:"):
        att_norm = "e:summon"
    else:
        att_norm = att
    return (
        att_norm,
        hc.get("skillId"),
        hc.get("hitDamageId"),
        hc.get("skillSlotType"),
        hc.get("damageType"),
        hc.get("elementType"),
        hc.get("effectType"),
        hc.get("damageBonusType"),
        hc.get("energyCharge"),
        bool(dp.get("isDot")),
    )


def analyze_hits(live_events, sim_events, max_samples=25):
    lh = [e for e in live_events if e.get("Type") == "Hit"]
    sh = [e for e in sim_events if e.get("Type") == "Hit"]
    dmg = lambda h: (h.get("DamageParams") or {}).get("finalDamage", 0) or 0
    rep = {}
    rep["counts"] = {"live": len(lh), "sim": len(sh)}
    rep["total_damage"] = {"live": sum(dmg(h) for h in lh), "sim": sum(dmg(h) for h in sh)}
    rep["span"] = {
        "live": [lh[0].get("Time"), lh[-1].get("Time")] if lh else None,
        "sim": [sh[0].get("Time"), sh[-1].get("Time")] if sh else None,
    }
    rep["defenders"] = {
        "live": dict(collections.Counter(h.get("Defender") for h in lh)),
        "sim": dict(collections.Counter(h.get("Defender") for h in sh)),
    }
    # Aggregate by attacker, by (attacker,skillId,slot), by hit_key
    def agg(hits):
        by_att = collections.defaultdict(lambda: {"hits": 0, "dmg": 0, "crits": 0, "nonzero": 0})
        by_skill = collections.defaultdict(lambda: {"hits": 0, "dmg": 0, "crits": 0, "nonzero": 0})
        by_key = collections.defaultdict(lambda: {"hits": 0, "dmg": 0, "crits": 0, "nonzero": 0})
        for h in hits:
            hc = h.get("HitConfig") or {}
            dp = h.get("DamageParams") or {}
            a = h.get("Attacker")
            sk = (a, hc.get("skillId"), hc.get("skillSlotType"))
            k = hit_key(h)
            d = dmg(h)
            for dct, key in ((by_att, a), (by_skill, sk), (by_key, k)):
                x = dct[key]
                x["hits"] += 1
                x["dmg"] += d
                x["crits"] += 1 if dp.get("isCrit") else 0
                if d:
                    x["nonzero"] += 1
        return by_att, by_skill, by_key

    la, lsk, lk = agg(lh)
    sa, ssk, sk2 = agg(sh)
    rep["by_attacker"] = {}
    for a in sorted(set(la) | set(sa), key=str):
        rep["by_attacker"][str(a)] = {"live": la.get(a), "sim": sa.get(a)}
    rep["by_skill"] = {}
    for k in sorted(set(lsk) | set(ssk), key=str):
        rep["by_skill"][json.dumps(k)] = {"live": lsk.get(k), "sim": ssk.get(k)}
    key_rows = []
    for k in sorted(set(lk) | set(sk2), key=str):
        l = lk.get(k)
        s = sk2.get(k)
        if l != s:
            key_rows.append({"key": list(k), "live": l, "sim": s})
    rep["hit_key_diffs"] = key_rows[:120]

    # Sequence alignment by hit_key
    lkeys = [hit_key(h) for h in lh]
    skeys = [hit_key(h) for h in sh]
    sm = difflib.SequenceMatcher(a=lkeys, b=skeys, autojunk=False)
    opcodes = sm.get_opcodes()
    matched_pairs = []  # (live_idx, sim_idx)
    missing_hits = []  # (live_idx, key)
    extra_hits = []    # (sim_idx, key)
    for tag, i1, i2, j1, j2 in opcodes:
        if tag == "equal":
            for off in range(i2 - i1):
                matched_pairs.append((i1 + off, j1 + off))
        else:
            for i in range(i1, i2):
                missing_hits.append((i, lkeys[i]))
            for j in range(j1, j2):
                extra_hits.append((j, skeys[j]))
    rep["sequence"] = {
        "matched": len(matched_pairs),
        "missing": len(missing_hits),
        "extra": len(extra_hits),
        "missing_sample": [
            {"idx": i, "time": lh[i].get("Time"), "key": list(k), "attacker": lh[i].get("Attacker"), "dmg": dmg(lh[i])}
            for i, k in missing_hits[:max_samples]
        ],
        "extra_sample": [
            {"idx": j, "time": sh[j].get("Time"), "key": list(k), "attacker": sh[j].get("Attacker"), "dmg": dmg(sh[j])}
            for j, k in extra_hits[:max_samples]
        ],
        "missing_by_key": [
            {"key": list(k), "count": c}
            for k, c in collections.Counter(k for _, k in missing_hits).most_common(40)
        ],
        "extra_by_key": [
            {"key": list(k), "count": c}
            for k, c in collections.Counter(k for _, k in extra_hits).most_common(40)
        ],
    }

    # Compare matched pairs deeply.
    counters = collections.Counter()
    samples = collections.defaultdict(list)
    stat_diff_ids = collections.Counter()
    stat_diff_kinds = collections.Counter()
    hp_diff_ids = collections.Counter()
    effect_diff_ids = collections.Counter()
    buff_diff_ids = collections.Counter()
    ad_diff_ids = collections.Counter()
    dmg_ratio_buckets = collections.Counter()
    time_deltas = []
    first_divergence = None

    def add_sample(cat, obj):
        if len(samples[cat]) < max_samples:
            samples[cat].append(obj)

    for li, si in matched_pairs:
        l, s = lh[li], sh[si]
        lt, st = tsec(l.get("Time")), tsec(s.get("Time"))
        if lt is not None and st is not None:
            time_deltas.append(st - lt)
        ldp, sdp = l.get("DamageParams") or {}, s.get("DamageParams") or {}
        hc = l.get("HitConfig") or {}
        lcrit, scrit = bool(ldp.get("isCrit")), bool(sdp.get("isCrit"))
        ld, sd = dmg(l), dmg(s)
        norm_l = ld / (ldp.get("critRatio") or 1.0)
        norm_s = sd / (sdp.get("critRatio") or 1.0)
        # DamageParams non-damage comparison
        dp_diff = {k: (ldp.get(k), sdp.get(k)) for k in set(ldp) | set(sdp)
                   if k not in ("finalDamage", "isCrit") and not approx_eq(ldp.get(k), sdp.get(k))}
        if dp_diff:
            counters["damage_params_diff"] += 1
            add_sample("damage_params_diff", {
                "idx": [li, si], "time": l.get("Time"), "attacker": l.get("Attacker"),
                "skillId": hc.get("skillId"), "hitDamageId": hc.get("hitDamageId"), "diff": dp_diff,
            })
        if lcrit != scrit:
            counters["crit_flag_diff"] += 1
        if ld != sd:
            counters["raw_damage_diff"] += 1
            if lcrit == scrit:
                counters["same_crit_raw_damage_diff"] += 1
        if not approx_eq(norm_l, norm_s, 1e-6):
            counters["normalized_damage_diff"] += 1
            ratio = (sd / ld) if ld else float("inf")
            # bucket ratio rounded 3 decimals
            dmg_ratio_buckets[round(ratio, 3) if math.isfinite(ratio) else "inf"] += 1
            add_sample("normalized_damage_diff", {
                "idx": [li, si], "time": l.get("Time"), "attacker": l.get("Attacker"),
                "skillId": hc.get("skillId"), "hitDamageId": hc.get("hitDamageId"),
                "slot": hc.get("skillSlotType"), "live_dmg": ld, "sim_dmg": sd,
                "live_crit": lcrit, "sim_crit": scrit,
                "ratio_sim_over_live": ratio if math.isfinite(ratio) else None,
                "skillPercentAmend": (ldp.get("skillPercentAmend"), sdp.get("skillPercentAmend")),
                "slotDmgRatio": (ldp.get("slotDmgRatio"), sdp.get("slotDmgRatio")),
            })
        # HitConfig compare
        lhc, shc = l.get("HitConfig") or {}, s.get("HitConfig") or {}
        hc_diff = {k: (lhc.get(k), shc.get(k)) for k in set(lhc) | set(shc) if lhc.get(k) != shc.get(k)}
        if hc_diff:
            counters["hitconfig_diff"] += 1
            add_sample("hitconfig_diff", {"idx": [li, si], "diff": hc_diff})
        # Stats compare
        for label, lfield, sfield, stat_counter in (
            ("attacker", "AttackerStats", "AttackerStats", stat_diff_kinds),
            ("defender", "DefenderStats", "DefenderStats", stat_diff_kinds),
        ):
            lm, sm_ = stats_map(l.get(lfield)), stats_map(s.get(sfield))
            for sid in set(lm) | set(sm_):
                if not approx_eq(lm.get(sid), sm_.get(sid)):
                    stat_diff_ids[(label, sid)] += 1
                    if len(samples["stat_diff"]) < max_samples:
                        samples["stat_diff"].append({
                            "idx": [li, si], "side": label, "attr": sid,
                            "live": lm.get(sid), "sim": sm_.get(sid),
                        })
        # Specials (attacker id4 = energy; defender id1 = current HP, a consequence of damage)
        for label, f in (("attacker", "AttackerSpecial"), ("defender", "DefenderSpecial")):
            def _spec(obj):
                sp = (obj or {}).get("specialAttrs") or []
                return {x.get("id"): x.get("current") for x in sp if isinstance(x, dict)
                        and not (label == "defender" and x.get("id") == 1)}
            la_, sa_ = _spec(l.get(f)), _spec(s.get(f))
            if not approx_eq(la_, sa_, 1e-4):
                counters[f"{label}_special_diff"] += 1
                add_sample(f"{label}_special_diff", {
                    "idx": [li, si], "time": l.get("Time"), "live": la_, "sim": sa_,
                })
        # Effects
        for label, f in (("attacker", "AttackerEffects"), ("defender", "DefenderEffects")):
            lc, llc = effects_sig(l.get(f))
            sc, slc = effects_sig(s.get(f))
            if lc != sc or llc != slc:
                counters[f"{label}_effects_diff"] += 1
                if llc != slc:
                    counters[f"{label}_effects_livecount_diff"] += 1
                diff_l = lc - sc
                diff_s = sc - lc
                for key, cnt in diff_l.items():
                    effect_diff_ids[("missing_sim", label, key[0])] += cnt
                for key, cnt in diff_s.items():
                    effect_diff_ids[("extra_sim", label, key[0])] += cnt
                add_sample(f"{label}_effects_diff", {
                    "idx": [li, si], "time": l.get("Time"),
                    "liveCount": [llc, slc],
                    "missing_in_sim": [[list(k), v] for k, v in diff_l.most_common(12)],
                    "extra_in_sim": [[list(k), v] for k, v in diff_s.most_common(12)],
                })
        # Buffs snapshot
        for label, f in (("attacker", "AttackerBuffs"), ("defender", "DefenderBuffs")):
            lm, sm_ = buffs_map(l.get(f)), buffs_map(s.get(f))
            if not buffs_eq(lm, sm_):
                counters[f"{label}_buffs_diff"] += 1
                for cid in set(lm) | set(sm_):
                    if not buff_entry_eq(lm.get(cid), sm_.get(cid)):
                        buff_diff_ids[(label, cid)] += 1
                add_sample(f"{label}_buffs_diff", {
                    "idx": [li, si], "time": l.get("Time"),
                    "missing_in_sim": {str(k): v for k, v in lm.items() if k not in sm_},
                    "extra_in_sim": {str(k): v for k, v in sm_.items() if k not in lm},
                    "changed": {str(k): [lm[k], sm_[k]] for k in set(lm) & set(sm_) if not buff_entry_eq(lm[k], sm_[k])},
                })
        # AttrDict
        for label, f in (("attacker", "AttackerAttrDict"), ("defender", "DefenderAttrDict")):
            lc, sc = attrdict_sig(l.get(f)), attrdict_sig(s.get(f))
            if lc != sc:
                counters[f"{label}_attrdict_diff"] += 1
                for k, cnt in (lc - sc).items():
                    try:
                        aid = json.loads(k).get("attrId")
                    except Exception:
                        aid = None
                    ad_diff_ids[("missing_sim", label, aid)] += cnt
                for k, cnt in (sc - lc).items():
                    try:
                        aid = json.loads(k).get("attrId")
                    except Exception:
                        aid = None
                    ad_diff_ids[("extra_sim", label, aid)] += cnt
                add_sample(f"{label}_attrdict_diff", {
                    "idx": [li, si], "live": l.get(f), "sim": s.get(f),
                })
        # Energy
        le, se = l.get("Energy"), s.get("Energy")
        if (le is None) != (se is None) or (isinstance(le, dict) and isinstance(se, dict) and (
                le.get("gained") != se.get("gained") or le.get("reason") != se.get("reason"))):
            counters["energy_diff"] += 1
            add_sample("energy_diff", {"idx": [li, si], "live": le, "sim": se})

    rep["matched_comparison"] = {
        "matched_pairs": len(matched_pairs),
        "counters": dict(counters),
        "time_delta_sec": {
            "mean": (sum(time_deltas) / len(time_deltas)) if time_deltas else None,
            "max_abs": max((abs(x) for x in time_deltas), default=None),
        },
        "normalized_damage_ratio_sim_over_live": [
            {"ratio": r, "count": c} for r, c in dmg_ratio_buckets.most_common(20)
        ],
        "stat_diff_ids": [
            {"side": k[0], "attr": k[1], "hits": c}
            for k, c in stat_diff_ids.most_common(40)
        ],
        "effect_diff_ids": [
            {"kind": k[0], "side": k[1], "configId": k[2], "count": c}
            for k, c in effect_diff_ids.most_common(60)
        ],
        "buff_snapshot_diff_ids": [
            {"side": k[0], "configId": k[1], "hits": c}
            for k, c in buff_diff_ids.most_common(60)
        ],
        "attrdict_diff_ids": [
            {"kind": k[0], "side": k[1], "attrId": k[2], "count": c}
            for k, c in ad_diff_ids.most_common(60)
        ],
        "samples": {k: v[:max_samples] for k, v in samples.items()},
    }
    return rep


def analyze_skill_casts(live_events, sim_events, max_samples=25):
    lc = [e for e in live_events if e.get("Type") == "Skill Cast"]
    sc = [e for e in sim_events if e.get("Type") == "Skill Cast"]
    rep = {}
    rep["counts"] = {"live": len(lc), "sim": len(sc)}
    def agg(casts):
        d = collections.defaultdict(lambda: {"count": 0, "first": None, "last": None, "times": []})
        for e in casts:
            sid = e.get("SkillId")
            t = tsec(e.get("Time"))
            x = d[sid]
            x["count"] += 1
            x["times"].append(t)
            if t is not None:
                x["first"] = t if x["first"] is None else min(x["first"], t)
                x["last"] = t if x["last"] is None else max(x["last"], t)
        return d
    la, sa = agg(lc), agg(sc)
    rows = []
    for sid in sorted(set(la) | set(sa)):
        l = la.get(sid)
        s = sa.get(sid)
        if l != s:
            rows.append({
                "skillId": sid,
                "live": {"count": l["count"], "first": l["first"], "last": l["last"]} if l else None,
                "sim": {"count": s["count"], "first": s["first"], "last": s["last"]} if s else None,
            })
    rep["per_skill_diffs"] = rows[:200]
    lseq = [e.get("SkillId") for e in lc]
    sseq = [e.get("SkillId") for e in sc]
    sm = difflib.SequenceMatcher(a=lseq, b=sseq, autojunk=False)
    matched = 0
    missing = []
    extra = []
    deltas = []
    samples = []
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            for off in range(i2 - i1):
                li, si = i1 + off, j1 + off
                matched += 1
                lt, st = tsec(lc[li].get("Time")), tsec(sc[si].get("Time"))
                if lt is not None and st is not None:
                    deltas.append(st - lt)
                    if abs(st - lt) > 0.25 and len(samples) < max_samples:
                        samples.append({
                            "skillId": lseq[li], "live_time": lc[li].get("Time"),
                            "sim_time": sc[si].get("Time"), "delta": st - lt,
                        })
        else:
            for i in range(i1, i2):
                missing.append({"idx": i, "time": lc[i].get("Time"), "skillId": lseq[i]})
            for j in range(j1, j2):
                extra.append({"idx": j, "time": sc[j].get("Time"), "skillId": sseq[j]})
    rep["sequence"] = {
        "matched": matched,
        "missing": len(missing),
        "extra": len(extra),
        "missing_sample": missing[:max_samples],
        "extra_sample": extra[:max_samples],
        "time_delta_sec": {
            "mean": (sum(deltas) / len(deltas)) if deltas else None,
            "max_abs": max((abs(x) for x in deltas), default=None),
            "big_deltas_sample": samples,
        },
    }
    return rep


def analyze_buffs(live_events, sim_events, max_samples=30):
    def collect(events):
        buffs = [e for e in events if e.get("Type") == "Buff"]
        counts = collections.Counter()
        # intervals per key (SubType, ConfigId, Owner, Source)
        active = collections.defaultdict(list)  # key -> stack of add times
        intervals = collections.defaultdict(list)
        events_by_cfg = collections.defaultdict(lambda: {"add": 0, "remove": 0, "sources": set(), "owners": set(),
                                                        "subtypes": set(), "stacks_seen": set(), "reasons": set()})
        for e in buffs:
            action = e.get("Action")
            sub = e.get("SubType")
            cid = e.get("ConfigId")
            owner = e.get("Owner")
            src = e.get("Source")
            t = tsec(e.get("Time"))
            counts[(action, sub)] += 1
            meta = events_by_cfg[cid]
            if action == "Add":
                meta["add"] += 1
                meta["reasons"].add((e.get("Reason"), e.get("ReasonName")))
                if e.get("Stacks") is not None:
                    meta["stacks_seen"].add(e.get("Stacks"))
            elif action == "Remove":
                meta["remove"] += 1
            meta["sources"].add(src)
            meta["owners"].add(owner)
            meta["subtypes"].add(sub)
            key = (sub, cid, owner, src)
            if action == "Add":
                active[key].append(t)
            elif action == "Remove":
                if active[key]:
                    t0 = active[key].pop(0)
                    if t0 is not None and t is not None:
                        intervals[key].append((t0, t))
        # Pair remaining open adds to fight end later; approximate last time
        return {
            "counts": counts,
            "cfg": events_by_cfg,
            "open": active,
            "intervals": intervals,
            "buffs": buffs,
        }

    def summarize_times(events):
        times = [tsec(e.get("Time")) for e in events if e.get("Type") == "Buff"]
        times = [x for x in times if x is not None]
        return max(times) if times else None

    L, S = collect(live_events), collect(sim_events)
    l_end, s_end = summarize_times(live_events), summarize_times(sim_events)
    rep = {}
    rep["event_action_counts"] = {
        "live": {f"{a}:{sub}": c for (a, sub), c in L["counts"].items()},
        "sim": {f"{a}:{sub}": c for (a, sub), c in S["counts"].items()},
    }
    # per config totals and uptime
    def uptime_by_key(D, end_time):
        # Aggregate closed intervals + open ones ending at end_time
        res = collections.defaultdict(lambda: {"adds": 0, "removes": 0, "uptime": 0.0, "intervals": []})
        for key, spans in D["intervals"].items():
            x = res[key]
            x["intervals"].extend(spans)
            x["uptime"] += sum(b - a for a, b in spans)
        for key, opens in D["open"].items():
            x = res[key]
            for a in opens:
                if a is not None and end_time is not None:
                    x["intervals"].append((a, end_time))
                    x["uptime"] += max(0.0, end_time - a)
        return res

    lu = uptime_by_key(L, l_end)
    su = uptime_by_key(S, s_end)
    # Aggregate per (SubType, ConfigId, Owner) and per config
    def agg_owner(U):
        out = collections.defaultdict(lambda: {"adds": 0, "removes": 0, "uptime": 0.0, "count": 0})
        for (sub, cid, owner, src), v in U.items():
            x = out[(sub, cid, owner)]
            x["adds"] += len(v["intervals"])
            x["removes"] += len(v["intervals"])
            x["uptime"] += v["uptime"]
            x["count"] += 1
        return out

    lo, so = agg_owner(lu), agg_owner(su)
    rows = []
    for key in sorted(set(lo) | set(so), key=str):
        l, s = lo.get(key), so.get(key)
        if l is None or s is None or abs(l["uptime"] - s["uptime"]) > 0.05 or l["adds"] != s["adds"]:
            rows.append({
                "key": list(key),
                "live": l,
                "sim": s,
                "uptime_delta": (s["uptime"] - l["uptime"]) if l and s else None,
            })
    rows.sort(key=lambda r: -abs(r.get("uptime_delta") or 0))
    rep["top_uptime_diffs"] = rows[:max_samples]

    # Aggregate per config (all owners)
    def agg_cfg(D):
        out = collections.defaultdict(lambda: {"adds": 0, "removes": 0, "uptime": 0.0, "owners": set(),
                                              "subtypes": set(), "sources": set()})
        for cid, v in D["cfg"].items():
            x = out[cid]
            x["adds"] += v["add"]
            x["removes"] += v["remove"]
            x["owners"].update(x for x in v["owners"] if x)
            x["subtypes"].update(x for x in v["subtypes"] if x)
            x["sources"].update(x for x in v["sources"] if x)
        for (sub, cid, owner, src), v in D["intervals"].items():
            out[cid]["uptime"] += sum(b - a for a, b in v)
        return out

    lc, sc = agg_cfg(L), agg_cfg(S)
    # add open intervals per cfg with approximate end based on appropriate log end
    for D, end_time, out in ((L, l_end, lc), (S, s_end, sc)):
        for (sub, cid, owner, src), opens in D["open"].items():
            for a in opens:
                if a is not None and end_time is not None:
                    out[cid]["uptime"] += max(0.0, end_time - a)
    cfg_rows = []
    for cid in sorted(set(lc) | set(sc), key=str):
        l, s = lc.get(cid), sc.get(cid)
        ld = l and {k: (sorted(v) if isinstance(v, set) else v) for k, v in l.items()}
        sd = s and {k: (sorted(v) if isinstance(v, set) else v) for k, v in s.items()}
        if l is None or s is None or l["adds"] != s["adds"] or l["removes"] != s["removes"] or abs(l["uptime"] - s["uptime"]) > 0.05:
            cfg_rows.append({
                "configId": cid,
                "live": ld,
                "sim": sd,
                "uptime_delta": (s["uptime"] - l["uptime"]) if l and s else None,
            })
    cfg_rows.sort(key=lambda r: (-abs(r.get("uptime_delta") or 0), -(r["live"]["uptime"] if r["live"] else 0)))
    rep["top_config_diffs"] = cfg_rows[:max_samples * 2]
    rep["missing_in_sim_configs"] = sorted(set(lc) - set(sc))[:100]
    rep["extra_in_sim_configs"] = sorted(set(sc) - set(lc))[:100]
    rep["summary"] = {
        "live_distinct_configs": len(lc),
        "sim_distinct_configs": len(sc),
        "live_total_adds": sum(v["add"] for v in L["cfg"].values()),
        "sim_total_adds": sum(v["add"] for v in S["cfg"].values()),
        "live_total_removes": sum(v["remove"] for v in L["cfg"].values()),
        "sim_total_removes": sum(v["remove"] for v in S["cfg"].values()),
    }
    return rep


def analyze_record(live_events, sim_events):
    lrecs, srecs = get_records(live_events), get_records(sim_events)
    rep = {"counts": {"live": len(lrecs), "sim": len(srecs)}}
    if not lrecs or not srecs:
        return rep
    l, s = lrecs[-1], srecs[-1]
    # Compare core keys; ignore logger-added Time/Type/rankId/score if missing on live sustainably.
    keys = ["team", "discs", "notes", "secondarySkills", "discStats", "mode", "ifp", "pct", "chars"]
    diffs = []
    for k in keys:
        if k not in l and k not in s:
            continue
        jsonable_diff(l.get(k), s.get(k), k, diffs, limit=100)
    rep["diffs"] = diffs
    # Extra keys info
    rep["keys"] = {"live": sorted(l.keys()), "sim": sorted(s.keys())}
    return rep


def analyze_energy(live_events, sim_events):
    def collect(events):
        out = collections.defaultdict(lambda: {"hits": 0, "gained": 0.0, "raw": 0.0})
        reasons = collections.Counter()
        for e in events:
            if e.get("Type") != "Hit":
                continue
            en = e.get("Energy")
            if not isinstance(en, dict):
                continue
            a = str(e.get("Attacker"))
            x = out[a]
            x["hits"] += 1
            x["gained"] += float(en.get("gained") or 0)
            x["raw"] += float(en.get("raw") or 0)
            reasons[(a, en.get("reason"))] += 1
        return out, reasons
    l, lr = collect(live_events)
    s, sr = collect(sim_events)
    rows = []
    for a in sorted(set(l) | set(s)):
        if l.get(a) != s.get(a):
            rows.append({"attacker": a, "live": l.get(a), "sim": s.get(a)})
    return {"by_attacker": rows, "reasons": {"live": {f"{k[0]}:{k[1]}": v for k, v in lr.items()},
                                             "sim": {f"{k[0]}:{k[1]}": v for k, v in sr.items()}}}


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--live", required=True)
    ap.add_argument("--sim", required=True)
    ap.add_argument("--out-md")
    ap.add_argument("--out-json")
    ap.add_argument("--max-samples", type=int, default=25)
    args = ap.parse_args()
    live = load_events(args.live)
    sim = load_events(args.sim)
    report = {
        "live_path": args.live,
        "sim_path": args.sim,
        "event_counts": {
            "live": dict(collections.Counter(e.get("Type") for e in live)),
            "sim": dict(collections.Counter(e.get("Type") for e in sim)),
        },
        "record": analyze_record(live, sim),
        "skill_casts": analyze_skill_casts(live, sim, args.max_samples),
        "hits": analyze_hits(live, sim, args.max_samples),
        "buffs": analyze_buffs(live, sim, args.max_samples),
        "energy": analyze_energy(live, sim),
    }
    json_path = args.out_json
    if not json_path:
        base = os.path.splitext(args.sim)[0]
        json_path = base + ".parity.json"
    with open(json_path, "w", encoding="utf-8") as f:
        json.dump(report, f, indent=2, default=str)

    # Build markdown summary
    lines = []
    lines.append(f"# Parity report: {os.path.basename(args.sim)}")
    lines.append("")
    lines.append(f"- Live: `{args.live}`")
    lines.append(f"- Sim: `{args.sim}`")
    lines.append(f"- JSON: `{json_path}`")
    lines.append("")
    lines.append("## Summary")
    lines.append(f"- Events live: `{report['event_counts']['live']}`")
    lines.append(f"- Events sim: `{report['event_counts']['sim']}`")
    hr = report["hits"]
    lines.append(f"- Hits live/sim: **{hr['counts']['live']} / {hr['counts']['sim']}** | "
                 f"Damage live/sim: **{hr['total_damage']['live']:,} / {hr['total_damage']['sim']:,}** "
                 f"({100.0 * hr['total_damage']['sim'] / hr['total_damage']['live'] - 100.0:+.2f}%)"
                 if hr['total_damage']['live'] else "- Hits live/sim: 0/0")
    seq = hr["sequence"]
    lines.append(f"- Hit sequence: matched **{seq['matched']}**, missing-in-sim **{seq['missing']}**, extra-in-sim **{seq['extra']}**")
    mc = hr["matched_comparison"]
    lines.append(f"- Matched-hit diffs: `{mc['counters']}`")
    lines.append(f"- Time delta matched hits: `{mc['time_delta_sec']}`")
    lines.append(f"- Normalized damage ratio (sim/live): `{mc['normalized_damage_ratio_sim_over_live']}`")
    lines.append("")
    lines.append("### Skill Casts")
    sk = report["skill_casts"]
    lines.append(f"- Casts live/sim: **{sk['counts']['live']} / {sk['counts']['sim']}** | "
                 f"matched {sk['sequence']['matched']} missing {sk['sequence']['missing']} extra {sk['sequence']['extra']} | "
                 f"time delta `{sk['sequence']['time_delta_sec']['mean']}` mean / `{sk['sequence']['time_delta_sec']['max_abs']}` max")
    if sk["per_skill_diffs"]:
        lines.append("- Per-skill cast diffs:")
        for r in sk["per_skill_diffs"][:40]:
            lines.append(f"  - `{r['skillId']}` live={r['live']} sim={r['sim']}")
    lines.append("")
    lines.append("### Record diffs")
    if report["record"].get("diffs"):
        for d in report["record"]["diffs"][:80]:
            lines.append(f"- {d}")
    else:
        lines.append("- (none on core keys)")
    lines.append("")
    lines.append("### Hit diffs (matched pairs)")
    for k in ("stat_diff_ids", "effect_diff_ids", "buff_snapshot_diff_ids", "attrdict_diff_ids"):
        if mc.get(k):
            lines.append(f"- {k}:")
            for r in mc[k][:30]:
                lines.append(f"  - `{r}`")
    if mc.get("samples", {}).get("normalized_damage_diff"):
        lines.append("- Sample normalized damage diffs:")
        for r in mc["samples"]["normalized_damage_diff"][:12]:
            lines.append(f"  - `{r}`")
    if mc.get("samples", {}).get("attacker_effects_diff"):
        lines.append("- Sample attacker effect diffs:")
        for r in mc["samples"]["attacker_effects_diff"][:8]:
            lines.append(f"  - `{r}`")
    if mc.get("samples", {}).get("attacker_buffs_diff"):
        lines.append("- Sample attacker buff snapshot diffs:")
        for r in mc["samples"]["attacker_buffs_diff"][:8]:
            lines.append(f"  - `{r}`")
    if hr["hit_key_diffs"]:
        lines.append("- Hit key count/damage diffs (top 40):")
        for r in hr["hit_key_diffs"][:40]:
            lines.append(f"  - `{r}`")
    if seq.get("missing_by_key"):
        lines.append("- Missing hits in sim by key (top 30):")
        for r in seq["missing_by_key"][:30]:
            lines.append(f"  - `{r}`")
    if seq.get("extra_by_key"):
        lines.append("- Extra hits in sim by key (top 30):")
        for r in seq["extra_by_key"][:30]:
            lines.append(f"  - `{r}`")
    lines.append("")
    lines.append("### Buffs / Effects")
    bf = report["buffs"]
    lines.append(f"- Summary: `{bf['summary']}`")
    lines.append(f"- Action counts live: `{bf['event_action_counts']['live']}`")
    lines.append(f"- Action counts sim: `{bf['event_action_counts']['sim']}`")
    if bf["missing_in_sim_configs"]:
        lines.append(f"- Configs only live: `{bf['missing_in_sim_configs'][:40]}`")
    if bf["extra_in_sim_configs"]:
        lines.append(f"- Configs only sim: `{bf['extra_in_sim_configs'][:40]}`")
    lines.append("- Top uptime diffs (owner-level):")
    for r in bf["top_uptime_diffs"][:30]:
        lines.append(f"  - `{r}`")
    lines.append("- Top config diffs:")
    for r in bf["top_config_diffs"][:30]:
        lines.append(f"  - `{r}`")
    lines.append("")
    lines.append("### Energy")
    if report["energy"]["by_attacker"]:
        for r in report["energy"]["by_attacker"]:
            lines.append(f"- `{r}`")
    else:
        lines.append("- (no diffs)")

    md = "\n".join(lines) + "\n"
    if args.out_md:
        with open(args.out_md, "w", encoding="utf-8") as f:
            f.write(md)
        print(f"wrote {args.out_md}")
    else:
        print(md)
    return 0


if __name__ == "__main__":
    sys.exit(main())
