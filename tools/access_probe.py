#!/usr/bin/env python3
"""JR-T-053: live probe of one building access (read-only; game speed 1 in short runs, always re-paused).

Samples the cars at an access with the cs2 bridge (cs2_vehicle_list, cs2_jr_why) and writes one JSON summary:
- per car wait episode at the access: standing seconds, the distinct walkers that bound it (why blocker = person / animal),
  and how many of them ENTERED while the car was already standing there (the "walkers entering an occupied corridor"
  number: every new blocker after the first in one standing episode);
- every blocker reading (car id, frame, rule, car position, blocker id / kind / position) for offline classification;
- the Junction Rules B2 counters (why API notes) before and after (city-wide deltas).
Corridor test for a reading: the walker lies within half the car width + margin of the car's heading line, ahead of the car
up to `--reach` metres (straight-out approximation; the mod's own corridor follows the car's lanes).

JR-T-053b: the CORE / MARGIN readout. The car tracks (every poll's car positions, kept in the JSON as "tracks") give the
car's real path through the access; the probe widens it as Core AccessCorridor does (core = car half width + off-tracking of
the outer front corner, sqrt(R^2 + 3^2) - R capped 1 m, window 1 vertex; corridor = core + margin) and places every walker
that stopped a car (why blocker = person / animal) against it: inside the core (the car's body path), in the margin only, or
outside. Without a track for the car (it never moved in the probe), its straight heading line from its position is used.

Usage: access_probe.py X Z [--radius 12] [--seconds 30] [--chunk 3] [--out probe.json]
       access_probe.py --analyse probe1.json [probe2.json ...]   (core / margin readout of saved probes, no game)
Needs the cs2 bridge client: set CS2_MCP_SERVER to the cities-skylines-2-mcp/mcp-server folder (holds cs2.py).
The game is left as it was found: paused stays paused, a running game gets its speed back.
"""
import argparse, json, math, os, re, sys, time

def counters(c):
    r = c.call("cs2_jr_why", {})
    for n in r.get("notes", []):
        if n.startswith("people at building accesses"):
            out = {}
            for k, v in re.findall(r"([a-z][a-z \-]+?) (\d+)", n):
                out[k.strip()] = int(v)
            m = re.search(r"scanned (\d+)/(\d+)", n)
            if m: out["scanned"], out["overlap reads"] = int(m.group(1)), int(m.group(2))
            return out
    return {}

# ---- core / margin (mirror of Core/AccessCorridor.cs: Margin, FrontOverhang, MaxOffTrack, TurnWindow) ----
MARGIN, OVERHANG, MAX_OFF, WINDOW = 0.5, 3.0, 1.0, 1

def off_track(r):
    if not (r > 0) or math.isinf(r): return 0.0
    return max(0.0, min(MAX_OFF, math.sqrt(r * r + OVERHANG * OVERHANG) - r))

def radius_at(pts, i):
    if i <= 0 or i >= len(pts) - 1: return math.inf
    ax, az = pts[i][0] - pts[i - 1][0], pts[i][1] - pts[i - 1][1]
    bx, bz = pts[i + 1][0] - pts[i][0], pts[i + 1][1] - pts[i][1]
    la, lb = math.hypot(ax, az), math.hypot(bx, bz)
    if la < 1e-4 or lb < 1e-4: return math.inf
    ang = math.acos(max(-1.0, min(1.0, (ax * bx + az * bz) / (la * lb))))
    return math.inf if ang < 1e-3 else 0.5 * (la + lb) / ang

def core_half(pts, car_half):
    return [car_half + max(off_track(radius_at(pts, k)) for k in range(i - WINDOW, i + WINDOW + 1)) for i in range(len(pts))]

def clearance(pts, half, x, z):
    """Distance to the path minus the half width there (m; <= 0 = inside), as Core AccessCorridor.Clearance."""
    best = math.inf
    for i in range(len(pts) - 1):
        ax, az = pts[i]; dx, dz = pts[i + 1][0] - ax, pts[i + 1][1] - az
        l2 = dx * dx + dz * dz
        t = 0.0 if l2 < 1e-8 else max(0.0, min(1.0, ((x - ax) * dx + (z - az) * dz) / l2))
        best = min(best, math.hypot(ax + dx * t - x, az + dz * t - z) - (half[i] + (half[i + 1] - half[i]) * t))
    return best

def car_paths(tracks, x, z, near=3.0):
    """Per car: its polyline (points >= 1 m apart) when its track passes within `near` m of the access point and runs >= 4 m."""
    out = {}
    for cid, tr in tracks.items():
        pts = []
        for p in tr:
            if not pts or math.hypot(p[0] - pts[-1][0], p[1] - pts[-1][1]) >= 1.0: pts.append((p[0], p[1]))
        if len(pts) < 3 or min(math.hypot(px - x, pz - z) for px, pz in pts) > near: continue
        if sum(math.hypot(pts[i + 1][0] - pts[i][0], pts[i + 1][1] - pts[i][1]) for i in range(len(pts) - 1)) < 4.0: continue
        out[cid] = pts
    return out

def core_margin(files, car_half=0.95):
    """Core / margin readout of saved probes: where the walkers who stopped a car stood against its path."""
    readings, tracks, area = [], {}, None
    for f in files:
        d = json.load(open(f))
        area = area or d["area"]
        readings += d.get("readings", [])
        for cid, tr in d.get("tracks", {}).items(): tracks.setdefault(cid, []).extend(tr)
    paths = car_paths(tracks, area[0], area[1])
    rows = []
    for rd in readings:
        if rd.get("kind") not in ("person", "animal") or not rd.get("bpos") or not rd.get("pos"): continue
        pts = paths.get(rd["car"])
        src = "track"
        if pts is None:
            h = math.radians(rd["heading"]); hx, hz = math.sin(h), math.cos(h)
            pts = [(rd["pos"]["x"] + hx * s, rd["pos"]["z"] + hz * s) for s in range(-3, 9)]
            src = "heading"
        half = core_half(pts, car_half)
        c = clearance(pts, half, rd["bpos"]["x"], rd["bpos"]["z"])
        rows.append((rd["rule"], src, c))
    def q(v, f): return round(sorted(v)[int(f * (len(v) - 1))], 2) if v else None
    out = {"carPaths": len(paths), "carHalf": car_half, "margin": MARGIN,
           "pathHalfMax": round(max((max(core_half(p, car_half)) for p in paths.values()), default=car_half), 2), "rules": {}}
    for rule in sorted(set(r[0] for r in rows)):
        v = [r[2] for r in rows if r[0] == rule]
        out["rules"][rule] = {"walkers": len(v), "fromTracks": sum(1 for r in rows if r[0] == rule and r[1] == "track"),
                              "inCore": sum(1 for c in v if c <= 0), "inMarginOnly": sum(1 for c in v if 0 < c <= MARGIN),
                              "outside": sum(1 for c in v if c > MARGIN),
                              "coreClearance q05/q50/q95/max": [q(v, .05), q(v, .5), q(v, .95), round(max(v), 2)]}
    return out

def main():
    if len(sys.argv) > 1 and sys.argv[1] == "--analyse":
        print(json.dumps(core_margin(sys.argv[2:]), indent=1))
        return
    ap = argparse.ArgumentParser()
    ap.add_argument("x", type=float); ap.add_argument("z", type=float)
    ap.add_argument("--radius", type=float, default=12.0)
    ap.add_argument("--seconds", type=float, default=30.0, help="wall seconds of running game in total")
    ap.add_argument("--chunk", type=float, default=3.0, help="wall seconds per run before re-pausing")
    ap.add_argument("--reach", type=float, default=6.0, help="corridor length ahead of the car front (m)")
    ap.add_argument("--half", type=float, default=1.45, help="corridor half width (car half width + margin, m)")
    ap.add_argument("--out", default="access_probe.json")
    a = ap.parse_args()
    sys.path.insert(0, os.environ.get("CS2_MCP_SERVER", "."))
    from cs2 import CS2
    readings, polls = [], []
    with CS2() as c:
        sim0 = c.call("cs2_game_state")["simulation"]
        before = counters(c)
        tracked = None
        spent = 0.0
        try:
            while spent < a.seconds:
                c.call("cs2_set_simulation", {"paused": False, "speed": 1})
                t0 = time.time()
                while time.time() - t0 < a.chunk:
                    vl = c.call("cs2_vehicle_list", {"x": a.x, "z": a.z, "radius": a.radius, "fields": "x,z,speed,stopped,heading"})
                    frame = vl.get("frameIndex")
                    cars = vl["vehicles"]
                    polls.append({"frame": frame, "cars": [(v["id"], v["x"], v["z"], v["heading"], v["speed"], v["stopped"]) for v in cars]})
                    stopped = [v for v in cars if v["stopped"]]
                    if stopped:
                        # the car nearest the access point binds the access; track it
                        head = min(stopped, key=lambda v: math.hypot(v["x"] - a.x, v["z"] - a.z))
                        if head["id"] != tracked:
                            c.call("cs2_jr_why", {"car": head["id"]}); tracked = head["id"]
                        r = c.call("cs2_jr_why", {})
                        cur = r.get("current") or {}
                        b = cur.get("blocker") or {}
                        readings.append({"car": r["tracking"]["car"], "frame": cur.get("frame"), "rule": cur.get("rule"), "speed": cur.get("speed"),
                                         "pos": cur.get("position"), "heading": head["heading"], "lane": cur.get("lane"),
                                         "blocker": b.get("id"), "kind": b.get("kind"), "bpos": b.get("position"), "gbt": cur.get("gameBlockerType")})
                    time.sleep(0.05)
                c.call("cs2_set_simulation", {"paused": True})
                spent += time.time() - t0
        finally:
            # leave the game as found: paused stays paused; a running game gets its own speed back (review F8)
            if sim0["paused"]: c.call("cs2_set_simulation", {"paused": True})
            else: c.call("cs2_set_simulation", {"paused": False, "speed": sim0.get("selectedSpeed") or 1})
        after = counters(c)
        sim1 = c.call("cs2_game_state")["simulation"]
    # standing episodes per car from the polls (frames), blockers per episode from the readings
    eps = {}
    for p in polls:
        for cid, x, z, h, sp, st in p["cars"]:
            e = eps.setdefault(cid, [])
            if st:
                if e and e[-1]["open"] and p["frame"] - e[-1]["last"] <= 120: e[-1]["last"] = p["frame"]
                else:
                    if e: e[-1]["open"] = False
                    e.append({"first": p["frame"], "last": p["frame"], "open": True, "pos": (x, z), "blockers": [], "inCorr": 0})
            elif e: e[-1]["open"] = False
    def corridor(rd):
        if not rd["bpos"] or not rd["pos"]: return False
        hx, hz = math.sin(math.radians(rd["heading"])), math.cos(math.radians(rd["heading"]))
        dx, dz = rd["bpos"]["x"] - rd["pos"]["x"], rd["bpos"]["z"] - rd["pos"]["z"]
        along, side = dx * hx + dz * hz, abs(-dx * hz + dz * hx)
        return side <= a.half and 0.0 <= along <= a.reach + 2.5
    for rd in readings:
        rd["inCorridor"] = corridor(rd)
        for e in eps.get(rd["car"], []):
            if rd["frame"] and e["first"] - 32 <= rd["frame"] <= e["last"] + 32 and rd["kind"] in ("person", "animal"):
                if rd["blocker"] not in e["blockers"]: e["blockers"].append(rd["blocker"])
                if rd["inCorridor"]: e["inCorr"] += 1
    episodes = []
    for cid, es in eps.items():
        for e in es:
            episodes.append({"car": cid, "seconds": round((e["last"] - e["first"]) / 60.0, 1), "pos": e["pos"], "walkers": len(e["blockers"]),
                             "entered": max(0, len(e["blockers"]) - 1), "blockers": e["blockers"]})
    delta = {k: after.get(k, 0) - before.get(k, 0) for k in after}
    tracks = {}
    for p in polls:
        for cid, x, z, h, sp, st in p["cars"]: tracks.setdefault(cid, []).append((x, z, p["frame"]))
    out = {"area": [a.x, a.z, a.radius], "frames": [sim0.get("frameIndex"), sim1.get("frameIndex")], "pausedAfter": sim1.get("paused"),
           "speedBefore": sim0.get("selectedSpeed"), "speedAfter": sim1.get("selectedSpeed"),
           "episodes": episodes, "readings": readings, "tracks": tracks, "countersBefore": before, "countersAfter": after, "countersDelta": delta}
    json.dump(out, open(a.out, "w"), indent=1)
    out["coreMargin"] = core_margin([a.out])
    secs = [e["seconds"] for e in episodes]
    print(json.dumps({"frames": out["frames"], "paused": sim1.get("paused"), "episodes": len(episodes),
                      "carWait mean/max": [round(sum(secs) / len(secs), 1) if secs else 0, max(secs) if secs else 0],
                      "walkersEnteredOccupied": sum(e["entered"] for e in episodes), "readings": len(readings), "delta": delta,
                      "coreMargin": out["coreMargin"]}))

if __name__ == "__main__":
    main()
