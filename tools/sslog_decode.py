#!/usr/bin/env python3
"""Decode a compacted sslog-v1 `.sslog.gz` (or plain `.json`) into the original
NDJSON event stream consumed by the Log Viewer / audit tools.

Mirrors Log Viewer/src/worker/calcWorker.js INGEST_COMPACT_LOG pool expansion.
"""
import argparse
import gzip
import json
import os
import sys

DAMAGE_PARAM_KEYS = [
    "skillLevel", "isCrit", "isDot", "hudColor",
    "skillPercentAmend", "talentGroupPercentAmend",
    "skillAbsAmend", "talentGroupAbsAmend",
    "perkIntensityRatio", "slotDmgRatio",
    "fromEE", "erAmend", "defAmend",
    "rcdSlotDmgRatio", "toEERCD", "skillIntensityRatio",
    "toughnessBrokenDmgRatio", "critRatio", "envAmendRatio",
    "finalDamage",
]


def _decode_stats(rows):
    attrs = []
    for r in rows:
        if isinstance(r, list):
            o = {"id": r[0]}
            if len(r) > 1 and r[1]:
                o["origin"] = r[1]
            if len(r) > 2 and r[2]:
                o["base"] = r[2]
            if len(r) > 3 and r[3]:
                o["pct"] = r[3]
            if len(r) > 4 and r[4]:
                o["abs"] = r[4]
            attrs.append(o)
        else:
            attrs.append(r)
    return {"attrs": attrs}


def load_doc(path):
    if path.endswith(".gz"):
        with gzip.open(path, "rt", encoding="utf-8") as f:
            return json.load(f)
    with open(path, encoding="utf-8") as f:
        text = f.read()
    return json.loads(text)


def decode_events(path):
    doc = load_doc(path)
    if not isinstance(doc, dict) or "events" not in doc:
        raise ValueError(f"{path}: not a compacted or single-document log")
    pools = doc.get("pools") or {}
    hc_pool = pools.get("hc") or []
    st_raw = pools.get("st") or []
    sp_raw = pools.get("sp") or []
    ef_items = pools.get("ef") or []
    ef_l_raw = pools.get("efL") or []
    ad_items = pools.get("ad") or []
    ad_l_raw = pools.get("adL") or []
    bf_raw = pools.get("bf") or []

    st_cache = {}
    sp_cache = {}
    ef_l_cache = {}
    ad_l_cache = {}
    bf_cache = {}

    def get_st(idx):
        if idx not in st_cache:
            st_cache[idx] = _decode_stats(st_raw[idx])
        return st_cache[idx]

    def get_sp(idx):
        if idx not in sp_cache:
            sp_cache[idx] = {"specialAttrs": sp_raw[idx]}
        return sp_cache[idx]

    def get_ef_l(idx):
        if idx not in ef_l_cache:
            entry = ef_l_raw[idx]
            ids = entry[1] if len(entry) > 1 else []
            obj = {
                "liveCount": entry[0] if entry else 0,
                "effects": [ef_items[j] for j in ids],
            }
            if len(entry) > 2 and entry[2]:
                obj["timeTriggerEffects"] = entry[2]
            ef_l_cache[idx] = obj
        return ef_l_cache[idx]

    def get_ad_l(idx):
        if idx not in ad_l_cache:
            ids = ad_l_raw[idx]
            ad_l_cache[idx] = [dict(ad_items[j]) for j in ids]
        return ad_l_cache[idx]

    def get_bf(idx):
        if idx not in bf_cache:
            rows = bf_raw[idx]
            buffs = [
                {"configId": r[0], "stacks": r[1], "totalTime": r[2], "leftTime": r[3]}
                for r in rows
            ]
            bf_cache[idx] = {"buffCount": len(buffs), "buffs": buffs}
        return bf_cache[idx]

    out = []
    for ev in doc["events"]:
        if isinstance(ev, dict) and ev.get("Type") == "Hit":
            if "_hc" in ev:
                ev["HitConfig"] = hc_pool[ev.pop("_hc")]
            if "_as" in ev:
                ev["AttackerStats"] = get_st(ev.pop("_as"))
            if "_ds" in ev:
                ev["DefenderStats"] = get_st(ev.pop("_ds"))
            if "_asp" in ev:
                ev["AttackerSpecial"] = get_sp(ev.pop("_asp"))
            if "_dsp" in ev:
                ev["DefenderSpecial"] = get_sp(ev.pop("_dsp"))
            if "_ae" in ev:
                ev["AttackerEffects"] = get_ef_l(ev.pop("_ae"))
            if "_de" in ev:
                ev["DefenderEffects"] = get_ef_l(ev.pop("_de"))
            if "_aad" in ev:
                ev["AttackerAttrDict"] = get_ad_l(ev.pop("_aad"))
            if "_dad" in ev:
                ev["DefenderAttrDict"] = get_ad_l(ev.pop("_dad"))
            if "_ab" in ev:
                ev["AttackerBuffs"] = get_bf(ev.pop("_ab"))
            if "_db" in ev:
                ev["DefenderBuffs"] = get_bf(ev.pop("_db"))
            if "_dp" in ev:
                d = ev.pop("_dp")
                ev["DamageParams"] = {
                    k: (bool(d[i]) if k in ("isCrit", "isDot") else d[i])
                    for i, k in enumerate(DAMAGE_PARAM_KEYS)
                }
        out.append(ev)
    return out


def load_events(path):
    """Load either compacted `.sslog.gz` / compact JSON or NDJSON text."""
    if path.endswith(".gz"):
        return decode_events(path)
    # Try compact document first.
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            head = f.read(256).lstrip()
        if head.startswith("{") and '"format"' in head and '"events"' in head:
            return decode_events(path)
    except OSError:
        raise
    events = []
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            s = line.strip()
            if not s.startswith("{"):
                continue
            try:
                ev = json.loads(s)
            except json.JSONDecodeError:
                continue
            # Some saved JSON-doc logs might be one-line compact docs.
            if isinstance(ev, dict) and "events" in ev and "format" in ev:
                return decode_events(path)
            events.append(ev)
    return events


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("input")
    ap.add_argument("output", nargs="?", help="Output NDJSON path (default stdout)")
    args = ap.parse_args()
    events = load_events(args.input)
    if args.output:
        with open(args.output, "w", encoding="utf-8") as f:
            for ev in events:
                f.write(json.dumps(ev, separators=(",", ":"), ensure_ascii=False) + "\n")
    else:
        for ev in events:
            sys.stdout.write(json.dumps(ev, separators=(",", ":"), ensure_ascii=False) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
