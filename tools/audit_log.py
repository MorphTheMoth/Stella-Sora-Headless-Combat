#!/usr/bin/env python3
"""Quick post-run audit of an ss_jsonlog.txt, mirroring the Log Viewer tabs.

Usage:
  python3 tools/audit_log.py [LOG] [--section integrity,record,log,effects,emblems] [--top N] [--save]

LOG defaults to outputs/ss_jsonlog.txt. --save also writes outputs/audit.txt.
Exit code: 0 = no FAIL findings, 2 = at least one FAIL.

Sections (viewer tab equivalent):
  integrity  Log-viewer logAudit rules (record/hit/timestamps) + event census
  record     Record tab: team, discs, notes, potentials, skills, base stats
  log        Log tab / Analytics: damage by character, skill, crit, DOT, gaps
  effects    Effect Impact (approximation): presence & damage share per buff/effect
  emblems    Emblems tab: gems per character, affixes, linked effects

Effects is an *exposure* view (how many hits/how much damage occurred while an
effect was live). It is not the Viewer's counterfactual "damage without this
effect" number; use the Log Viewer for exact marginal impact.
"""
import argparse, collections, json, os, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
findings = []  # (level, section, msg)


def flag(level, section, msg):
    findings.append((level, section, msg))


def tsec(v):
    if isinstance(v, (int, float)):
        return float(v)
    if not isinstance(v, str):
        return None
    try:
        t = 0.0
        for p in v.strip().split(":"):
            t = t * 60 + float(p)
        return t
    except ValueError:
        return None


def pct(a, b):
    return f"{100.0 * a / b:.1f}%" if b else "n/a"


def load(path):
    events, bad = [], 0
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line.startswith("{"):
                continue
            try:
                events.append(json.loads(line))
            except json.JSONDecodeError:
                bad += 1
    return events, bad


def record_body(ev):
    if isinstance(ev.get("Record"), dict):
        return ev["Record"]
    return {k: v for k, v in ev.items() if k not in ("Type", "Time")}


def table(rows, headers):
    rows = [[str(c) for c in r] for r in rows]
    w = [max(len(h), *(len(r[i]) for r in rows)) if rows else len(h) for i, h in enumerate(headers)]
    out = ["  " + "  ".join(h.ljust(w[i]) for i, h in enumerate(headers))]
    out += ["  " + "  ".join(c.ljust(w[i]) for i, c in enumerate(r)) for r in rows]
    return "\n".join(out)


def sec_integrity(ev, bad, a, out):
    types = collections.Counter(e.get("Type", "?") for e in ev)
    out.append("event counts: " + ", ".join(f"{k}={v}" for k, v in types.most_common()))
    if bad:
        flag("FAIL", "integrity", f"{bad} unparseable JSON line(s)")
    recs = [e for e in ev if e.get("Type") in ("Record", "Origin")]
    hits = [e for e in ev if e.get("Type") == "Hit"]
    if not recs:
        flag("FAIL", "integrity", "no Record event")
    elif len({json.dumps(record_body(r), sort_keys=True) for r in recs}) > 1:
        flag("FAIL", "integrity", "Record events differ from each other")
    if not hits:
        flag("FAIL", "integrity", "no Hit events")
    if types.get("Reset", 0) != 1:
        flag("WARN", "integrity", f"expected exactly 1 Reset, found {types.get('Reset', 0)}")
    prev, back, missing = None, 0, 0
    for h in hits:
        t = tsec(h.get("Time"))
        if t is None:
            missing += 1
            continue
        if prev is not None and t < prev - 0.1:
            back += 1
        prev = t if prev is None else max(prev, t)
    if missing:
        flag("FAIL", "integrity", f"{missing} hit(s) with missing/invalid Time")
    if back:
        flag("FAIL", "integrity", f"{back} hit(s) go backwards in time (>0.1s)")
    for h in hits:
        for k in ("HitConfig", "DamageParams", "AttackerStats", "DefenderStats", "AttackerEffects", "DefenderEffects"):
            if k not in h:
                flag("FAIL", "integrity", f"Hit missing {k} (Viewer recalcs need it); first at {h.get('Time')}")
                break
        else:
            continue
        break
    times = [tsec(h.get("Time")) for h in hits if tsec(h.get("Time")) is not None]
    if times:
        out.append(f"hits: {len(hits)} from {min(times):.2f}s to {max(times):.2f}s (span {max(times)-min(times):.2f}s)")
    ts = [e for e in ev if e.get("Type") == "Timer Start"]
    if ts:
        out.append(f"timer: TimeLeft={ts[0].get('TimeLeft')} PreFight={ts[0].get('PreFight')}")
    else:
        flag("WARN", "integrity", "no Timer Start event")


DOC_CHAR_KEYS = ("charId", "level", "advance", "base", "disc", "build", "pots", "skills")
DOC_REC_KEYS = ("team", "discs", "secondarySkills", "notes", "discStats")


def sec_record(ev, bad, a, out):
    recs = [record_body(e) for e in ev if e.get("Type") in ("Record", "Origin")]
    if not recs:
        out.append("(no Record)")
        return
    r = recs[0]
    out.append(f"record events: {len(recs)}; keys: {sorted(r.keys())}")
    missing = [k for k in DOC_REC_KEYS if k not in r]
    if missing:
        flag("WARN", "record", f"Record lacks keys the Viewer's full record has: {missing} "
             "(quick --team runs emit a reduced record; use --build/--nebula for full audits)")
    team = r.get("team") or [c.get("charId", c.get("id")) for c in r.get("chars", [])]
    out.append(f"team: {team}   discs: {r.get('discs')}   secondarySkills: {len(r.get('secondarySkills') or [])}")
    out.append(f"notes: {r.get('notes')}   mode={r.get('mode')} score={r.get('score')} rankId={r.get('rankId')}")
    if not r.get("discs"):
        flag("WARN", "record", "no discs in record")
    if not r.get("notes"):
        flag("WARN", "record", "no disc notes in record")
    rows = []
    for c in r.get("chars", []):
        cid = c.get("charId", c.get("id"))
        pots = c.get("pots", [])
        if not isinstance(pots, list):
            pots = []
        rows.append([cid, c.get("level", c.get("lv")), c.get("advance"),
                     json.dumps(c.get("skills")), len(pots),
                     json.dumps(c.get("base")) if c.get("base") else "-",
                     len(c.get("gems", []) or [])])
        miss = [k for k in DOC_CHAR_KEYS if k not in c and not (k == "charId" and "id" in c)
                and not (k == "level" and "lv" in c)]
        if miss and "base" in r.get("chars", [{}])[0]:
            flag("WARN", "record", f"char {cid} missing {miss}")
        if c.get("base") is not None and not c["base"]:
            flag("FAIL", "record", f"char {cid} has empty base stats")
    out.append(table(rows, ["char", "lv", "adv", "skills", "pots", "base", "gems"]))
    if not r.get("potentials") and not any(c.get("pots") for c in r.get("chars", [])):
        flag("WARN", "record", "no potentials on any character")
    hitters = {h.get("Attacker") for h in ev if h.get("Type") == "Hit"}
    for cid in team:
        if f"p:{cid}" not in hitters:
            flag("WARN", "record", f"team member {cid} never landed a hit (check rotation/auto mode)")


def sec_log(ev, bad, a, out):
    hits = [e for e in ev if e.get("Type") == "Hit"]
    if not hits:
        out.append("(no hits)")
        return
    dmg = lambda h: (h.get("DamageParams") or {}).get("finalDamage", 0) or 0
    player = [h for h in hits if (h.get("HitConfig") or {}).get("sourceType") == 1 or str(h.get("Attacker", "")).startswith("p:")]
    total = sum(dmg(h) for h in hits)
    out.append(f"total hits={len(hits)} (player-attacker={len(player)}) total damage={total:,}")
    times = [tsec(h.get("Time")) for h in hits if tsec(h.get("Time")) is not None]
    span = (max(times) - min(times)) if times else 0
    if span:
        out.append(f"DPS over hit span {span:.1f}s: {total/span:,.0f}")
    by = collections.defaultdict(lambda: [0, 0, 0, 0])
    for h in hits:
        b = by[h.get("Attacker")]
        b[0] += 1
        b[1] += dmg(h)
        b[2] += bool((h.get("DamageParams") or {}).get("isCrit"))
        b[3] += bool((h.get("DamageParams") or {}).get("isDot"))
    out.append("by attacker:")
    out.append(table([[k, v[0], f"{v[1]:,}", pct(v[1], total), pct(v[2], v[0]), v[3]]
                      for k, v in sorted(by.items(), key=lambda kv: -kv[1][1])],
                     ["attacker", "hits", "damage", "share", "crit%", "dots"]))
    sk = collections.defaultdict(lambda: [0, 0])
    for h in hits:
        c = h.get("HitConfig") or {}
        s = sk[(h.get("Attacker"), c.get("skillId"), c.get("skillSlotType"))]
        s[0] += 1
        s[1] += dmg(h)
    out.append(f"top skills by damage (top {a.top}):")
    out.append(table([[k[0], k[1], k[2], v[0], f"{v[1]:,}", pct(v[1], total)]
                      for k, v in sorted(sk.items(), key=lambda kv: -kv[1][1])[:a.top]],
                     ["attacker", "skillId", "slot", "hits", "damage", "share"]))
    casts = collections.Counter(e.get("SkillId") for e in ev if e.get("Type") == "Skill Cast")
    out.append(f"skill casts: {sum(casts.values())} total, {len(casts)} distinct; top: {casts.most_common(5)}")
    zero = sum(1 for h in hits if dmg(h) == 0)
    if zero:
        flag("WARN", "log", f"{zero} hit(s) with finalDamage 0")
    neg = sum(1 for h in hits if dmg(h) < 0)
    if neg:
        flag("FAIL", "log", f"{neg} hit(s) with negative damage")
    if not any((h.get("DamageParams") or {}).get("isCrit") for h in hits):
        flag("WARN", "log", "no crits in whole run")
    defenders = collections.Counter(h.get("Defender") for h in hits)
    out.append(f"defenders: {dict(defenders)}")
    ts = sorted(times)
    gaps = [(b - a_, a_) for a_, b in zip(ts, ts[1:]) if b - a_ > 5]
    if gaps:
        g = max(gaps)
        flag("WARN", "log", f"{len(gaps)} gap(s) >5s between hits; longest {g[0]:.1f}s after {g[1]:.1f}s")
    if span and span < 170 and any(e.get("Type") == "Timer Start" and e.get("TimeLeft") == 180 for e in ev):
        flag("WARN", "log", f"hits span only {span:.0f}s of a 180s fight (early end / player defeated?)")
    en = [h.get("Energy") for h in hits if h.get("Energy")]
    if en:
        reasons = collections.Counter(e.get("reason") for e in en)
        out.append(f"energy reasons: {dict(reasons)}")


def sec_effects(ev, bad, a, out):
    hits = [e for e in ev if e.get("Type") == "Hit"]
    if not hits:
        out.append("(no hits)")
        return
    total = sum((h.get("DamageParams") or {}).get("finalDamage", 0) or 0 for h in hits)
    stat = collections.defaultdict(lambda: {"hits": 0, "dmg": 0, "owners": set(), "kind": set(), "stacks": 0})
    for h in hits:
        d = (h.get("DamageParams") or {}).get("finalDamage", 0) or 0
        seen = set()
        for side, tag in (("AttackerEffects", "A-effect"), ("DefenderEffects", "D-effect")):
            for e in (h.get(side) or {}).get("effects", []) or []:
                key = (tag, e.get("configId"))
                if key in seen:
                    continue
                seen.add(key)
                s = stat[key]
                s["hits"] += 1; s["dmg"] += d; s["owners"].add(e.get("owner")); s["kind"].add(e.get("sourceType"))
        for side, tag in (("AttackerBuffs", "A-buff"), ("DefenderBuffs", "D-buff")):
            for b in (h.get(side) or {}).get("buffs", []) or []:
                key = (tag, b.get("configId"))
                if key in seen:
                    continue
                seen.add(key)
                s = stat[key]
                s["hits"] += 1; s["dmg"] += d; s["stacks"] = max(s["stacks"], b.get("stacks") or 0)
    out.append(f"{len(stat)} distinct effect/buff ids seen on hits (exposure, NOT counterfactual impact)")
    rows = [[k[0], k[1], v["hits"], pct(v["hits"], len(hits)), pct(v["dmg"], total),
             ",".join(sorted(str(o) for o in v["owners"] if o)) or "-",
             v["stacks"] or "-"]
            for k, v in sorted(stat.items(), key=lambda kv: -kv[1]["dmg"])[:a.top]]
    out.append(table(rows, ["side", "configId", "hits", "hit%", "dmg%", "owner", "maxStk"]))
    always = [k for k, v in stat.items() if v["hits"] == len(hits)]
    out.append(f"present on 100% of hits: {len(always)} ids")
    b = collections.Counter((e.get("Action"), e.get("SubType")) for e in ev if e.get("Type") == "Buff")
    out.append(f"Buff events: {dict(b)}")
    added = collections.Counter(e.get("ConfigId") for e in ev if e.get("Type") == "Buff" and e.get("Action") == "Add")
    removed = collections.Counter(e.get("ConfigId") for e in ev if e.get("Type") == "Buff" and e.get("Action") == "Remove")
    orphan = [c for c in removed if c not in added]
    if orphan:
        flag("WARN", "effects", f"Remove without Add for {len(orphan)} config(s): {orphan[:8]}")
    if not stat:
        flag("WARN", "effects", "no effects/buffs found on any hit")


def sec_emblems(ev, bad, a, out):
    recs = [record_body(e) for e in ev if e.get("Type") in ("Record", "Origin")]
    if not recs:
        out.append("(no Record)")
        return
    chars = recs[0].get("chars", [])
    total = 0
    for c in chars:
        cid = c.get("charId", c.get("id"))
        gems = c.get("gems") or []
        total += len(gems)
        out.append(f"char {cid}: {len(gems)} gem(s)")
        for g in gems:
            attrs = g.get("attrs") or []
            eff = g.get("effects") or []
            out.append(f"  slot {g.get('slot')} attrs={len(attrs)} {json.dumps(attrs)[:160]} "
                       f"effects={eff} pots={g.get('pots')} skills={g.get('skills')} order={g.get('affixOrder')}")
            if not attrs:
                flag("WARN", "emblems", f"char {cid} slot {g.get('slot')} gem has no attrs")
            if len(set(map(tuple, attrs)) if attrs and isinstance(attrs[0], list) else attrs) != len(attrs):
                flag("WARN", "emblems", f"char {cid} slot {g.get('slot')} has duplicate attr rows")
    if total == 0:
        flag("WARN", "emblems", "no emblems/gems on any character (Emblems tab will be empty)")
    elif len(recs) and chars and any(not c.get("gems") for c in chars):
        flag("WARN", "emblems", "some characters have no gems: " +
             str([c.get("charId", c.get("id")) for c in chars if not c.get("gems")]))


SECTIONS = [("integrity", sec_integrity), ("record", sec_record), ("log", sec_log),
            ("effects", sec_effects), ("emblems", sec_emblems)]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("log", nargs="?", default=os.path.join(ROOT, "outputs", "ss_jsonlog.txt"))
    ap.add_argument("--section", default="all")
    ap.add_argument("--top", type=int, default=12)
    ap.add_argument("--save", action="store_true", help="also write outputs/audit.txt")
    a = ap.parse_args()
    want = {s.strip() for s in a.section.split(",")}
    if not os.path.exists(a.log):
        print(f"log not found: {a.log}", file=sys.stderr)
        return 1
    ev, bad = load(a.log)
    lines = [f"AUDIT {os.path.relpath(a.log, ROOT)}  ({os.path.getsize(a.log)/1e6:.1f} MB, {len(ev)} events)"]
    for name, fn in SECTIONS:
        if "all" in want or name in want:
            lines.append(f"\n== {name.upper()} ==")
            fn(ev, bad, a, lines)
    lines.append("\n== FINDINGS ==")
    order = {"FAIL": 0, "WARN": 1}
    for lvl, s, m in sorted(findings, key=lambda f: order[f[0]]):
        lines.append(f"[{lvl}] {s}: {m}")
    if not findings:
        lines.append("none")
    text = "\n".join(lines)
    print(text)
    if a.save:
        with open(os.path.join(ROOT, "outputs", "audit.txt"), "w") as f:
            f.write(text + "\n")
    return 2 if any(f[0] == "FAIL" for f in findings) else 0


if __name__ == "__main__":
    sys.exit(main())
