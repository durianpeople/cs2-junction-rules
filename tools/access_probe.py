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

Usage: access_probe.py X Z [--radius 12] [--seconds 30] [--chunk 3] [--out probe.json]
Needs the cs2 bridge client: set CS2_MCP_SERVER to the cities-skylines-2-mcp/mcp-server folder (holds cs2.py).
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

def main():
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
            c.call("cs2_set_simulation", {"paused": sim0["paused"]} if sim0["paused"] else {"paused": False})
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
    out = {"area": [a.x, a.z, a.radius], "frames": [sim0.get("frameIndex"), sim1.get("frameIndex")], "pausedAfter": sim1.get("paused"),
           "episodes": episodes, "readings": readings, "countersBefore": before, "countersAfter": after, "countersDelta": delta}
    json.dump(out, open(a.out, "w"), indent=1)
    secs = [e["seconds"] for e in episodes]
    print(json.dumps({"frames": out["frames"], "paused": sim1.get("paused"), "episodes": len(episodes),
                      "carWait mean/max": [round(sum(secs) / len(secs), 1) if secs else 0, max(secs) if secs else 0],
                      "walkersEnteredOccupied": sum(e["entered"] for e in episodes), "readings": len(readings), "delta": delta}))

if __name__ == "__main__":
    main()
