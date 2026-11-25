#!/usr/bin/env python3
"""JR-T-058: live probe of the car route from the road edge into a building's lot (read-only; restores the game speed).

Answers, for one site (a building, or x z + radius), while the game runs at speed 1 in short chunks:
- every car standing episode in the area (from cs2_vehicle_list polls): seconds, where the car stood (position class) and the
  lane it stood on (lane prefab class);
- why each standing car stood (cs2_jr_why, round-robin over the standing cars: one car is tracked at a time, switched after
  its first fresh reading), and for walker reasons (blocker kind person / animal) the walker's position class;
- walkers who ENTERED an occupied car route: a walker who becomes a car's blocker after that car already stood for at least
  `--enter-after` seconds in the same episode (first blocker of an episode = the car stopped for them, not counted);
- the Junction Rules B2 / corridor counter line (cs2_jr_why notes "people at building accesses ...") before / after.

Position classes (geometry from cs2_road_graph allNets + cs2_inspect roadside of the public segments near the site):
- road:  on a public road's carriageway (distance to its centreline <= carriageway half width);
- mouth: on the public road's pavement or within --mouth m past its outer edge, i.e. inside the 1.6.3 access corridor span
         (the pavement crossing of the access and the first metres of the drive);
- lot:   farther in, on or near (--lot-near m) a building-owned net (partOfBuilding: lot roads, aisles, drop-offs), or within
         the site building's footprint;
- other: anywhere else (another public road farther away, a neighbour's drive).
Lane classes (cs2_inspect of the reading's lane: prefab name): drive (Car Drive Lane*), parking (Parking*), garage (Garage*),
connection (Car Connection* / side connection), other (the prefab name kept in the JSON).
The bridge gives a lane's prefab but not its owner entity: "lot lane vs road edge access lane" is judged by position class.

Usage:
  lot_probe.py --building I:V [--radius 40] [--seconds 60] [--chunk 5] [--out lot.json]
  lot_probe.py X Z [--radius 40] [--seconds 60] [--chunk 5] [--out lot.json]
  lot_probe.py X Z --building I:V ...   (centre on X Z, e.g. the gate; the building's footprint counts as lot)
  lot_probe.py --city [X Z] [--radius 5000] [--seconds 90] [--out city.json]
       (every car that stands at an access mouth or inside a lot anywhere in the circle; geometry loaded around them)
  lot_probe.py --scan [--queries School,Hospital,Parking,Clinic] [--radius 35] [--seconds 6]   (rank candidate sites)
  lot_probe.py --summary lot1.json [lot2.json ...]   (site table rows from saved probes, no game)
  lot_probe.py --selftest                            (offline checks of the classifier and the counter parser)
Needs the cs2 bridge client: CS2_MCP_SERVER = the cities-skylines-2-mcp/mcp-server folder (holds cs2.py; default the current
folder). The game is left as found: paused stays paused, a running game gets its speed back.
"""
import argparse, json, math, os, re, sys, time

WALKER_KINDS = ("person", "animal")
# why rules where the car stands for a walker (not on a zebra); zebra rules are reported apart (zebras keep their own rules)
WALKER_RULES = ("stock_pedestrian", "jr_access_person_in_way", "jr_never_push_people", "jr_people_wait_spot")
ZEBRA_RULES = ("jr_soft_zebra", "jr_zebra_section", "jr_people_wait_zebra", "jr_exit_zebra_wait")

def walker_bound(rd):
    return rd.get("kind") in WALKER_KINDS and rd.get("rule") in WALKER_RULES

# ---------------------------------------------------------------- counters
def parse_counters(note):
    """The B2 / corridor counter note -> {key: int}. Keys after 'corridor:' get a 'corridor ' prefix; '(updates N)' and
    '(stop waiters N)' / '(searches N, skipped N)' attach to the key before them (no collisions)."""
    out = {}
    if not note: return out
    body = note.split(":", 1)[1] if note.startswith("people at building accesses") else note
    m = re.search(r"scanned (\d+)/(\d+)", body)
    if m: out["scanned"], out["overlap reads"] = int(m.group(1)), int(m.group(2))
    body = re.sub(r"scanned \d+/\d+", "", body)
    pre, _, cor = body.partition("corridor:")
    for part, prefix in ((pre, ""), (cor, "corridor ")):
        last, depth = None, 0
        for tok in re.finditer(r"(\()|(\))|([a-z][a-z \-]*?) (\d+)", part):
            if tok.group(1): depth += 1; continue
            if tok.group(2): depth = max(0, depth - 1); continue
            name = tok.group(3).strip()
            if depth and last: out[last + " / " + name] = int(tok.group(4))
            elif not depth: last = prefix + name; out[last] = int(tok.group(4))
    return out

def counters(c):
    r = c.call("cs2_jr_why", {})
    for n in r.get("notes", []):
        if n.startswith("people at building accesses"): return parse_counters(n)
    return {}

# ---------------------------------------------------------------- geometry
def seg_dist(px, pz, a, b):
    dx, dz = b[0] - a[0], b[1] - a[1]
    l2 = dx * dx + dz * dz
    t = 0.0 if l2 < 1e-8 else max(0.0, min(1.0, ((px - a[0]) * dx + (pz - a[1]) * dz) / l2))
    return math.hypot(a[0] + dx * t - px, a[1] + dz * t - pz)

def in_footprint(px, pz, fp):
    """fp = {x, z, w, d, facing}: an oriented rectangle (facing = degrees the front points, 0 = +z)."""
    if not fp: return False
    h = math.radians(fp["facing"]); fx, fz = math.sin(h), math.cos(h)
    dx, dz = px - fp["x"], pz - fp["z"]
    along, side = dx * fx + dz * fz, dx * fz - dz * fx
    return abs(along) <= fp["d"] / 2 + 0.5 and abs(side) <= fp["w"] / 2 + 0.5

def _far(px, pz, s, m):
    return (px < min(s["a"][0], s["b"][0]) - m or px > max(s["a"][0], s["b"][0]) + m
            or pz < min(s["a"][1], s["b"][1]) - m or pz > max(s["a"][1], s["b"][1]) + m)

def host(px, pz, geo):
    """'pedestrian street' when the nearest public road is a Pedestrian Street, else 'road' (None when no public road near)."""
    best = None
    for s in geo["public"]:
        if _far(px, pz, s, 60.0): continue
        e = seg_dist(px, pz, s["a"], s["b"]) - s["outer"]
        if best is None or e < best[0]: best = (e, s.get("prefab") or "")
    return None if best is None else ("pedestrian street" if "Pedestrian" in best[1] else "road")

def classify(px, pz, geo, mouth=6.0, lot_near=6.0):
    """Position class (road / mouth / lot / other) and the distance past the nearest public road's outer edge (m; < 0 = on it)."""
    best = None
    for s in geo["public"]:
        if _far(px, pz, s, 60.0): continue
        d = seg_dist(px, pz, s["a"], s["b"])
        e = d - s["outer"]
        if best is None or e < best[0]: best = (e, d, s)
    edge = best[0] if best else math.inf
    if best and best[1] <= best[2]["carriage"]: return "road", round(edge, 2)
    lot_d = min((seg_dist(px, pz, s["a"], s["b"]) for s in geo["lot"] if not _far(px, pz, s, lot_near + 1)), default=math.inf)
    if edge <= mouth: return "mouth", round(edge, 2)
    if lot_d <= lot_near or in_footprint(px, pz, geo.get("footprint")): return "lot", round(edge, 2)
    return "other", round(edge, 2)

def lane_class(prefab):
    """Class of the lane a why limit was set on (the car's lane, or the walker's lane for walker rules)."""
    p = (prefab or "").lower()
    if "crosswalk" in p: return "crosswalk"
    if "pedestrian" in p or "sidewalk" in p or "pavement" in p or "path" in p and "car" not in p: return "pedestrian"
    if "bay" in p: return "parking"
    if "parking" in p: return "parking"
    if "garage" in p: return "garage"
    if "connection" in p or "side" in p: return "connection"
    if "drive" in p or "car" in p or "road" in p: return "drive"
    return "other"

def road_widths(rs):
    """(outer edge, kerb) in m from the centreline, from cs2_inspect roadside: outer = the farthest sidewalk / pedestrian lane
    edge; kerb = the nearest edge of a side pedestrian lane (parking strips and drive lanes lie inside it). A pedestrian lane
    centred on the road (Pedestrian Street) makes the whole width road. No data = 4 m / 3 m."""
    sw, pl = rs.get("sidewalks", []), rs.get("pedestrianLanes", [])
    edges = [abs(q["offset"]) + q["width"] / 2 for q in sw + pl]
    outer = max(edges, default=4.0)
    side = [abs(q["offset"]) - q["width"] / 2 for q in pl if abs(q["offset"]) > q["width"] / 2]
    if any(abs(q["offset"]) <= q["width"] / 2 for q in pl): kerb = outer
    elif side: kerb = min(side)
    else: kerb = min((abs(q["offset"]) + q["width"] / 2 - q.get("clearWidth", q["width"]) for q in sw), default=3.0)
    return round(outer, 2), round(max(1.5, kerb), 2)

class Geo:
    """Public road edges + building-owned nets (+ the site footprint), loaded from cs2_road_graph around points (cached cells)."""
    CELL = 60.0

    def __init__(self, c):
        self.c, self.geo, self.seen, self.cells, self.widths = c, {"public": [], "lot": [], "footprint": None}, set(), set(), {}

    def load(self, x, z, radius):
        rg = self.c.call("cs2_road_graph", {"x": x, "z": z, "radius": radius, "allNets": True, "limit": 3000})
        for r in rg.get("roads", []):
            rid = "%d:%d" % (r["road"]["index"], r["road"]["version"])
            if rid in self.seen: continue
            self.seen.add(rid)
            a, b = (r["start"]["x"], r["start"]["z"]), (r["end"]["x"], r["end"]["z"])
            if r.get("partOfBuilding"):
                self.geo["lot"].append({"a": a, "b": b, "prefab": r["prefab"]}); continue
            p = r["prefab"]
            if not any(k in p for k in ("Road", "Highway", "Avenue", "Street", "Alley")) and not p.startswith("r"): continue
            if p.startswith("Invisible") or "Path" in p and "Road" not in p: continue
            if p not in self.widths:
                ins = self.c.call("cs2_inspect", {"index": r["road"]["index"], "version": r["road"]["version"]})
                self.widths[p] = road_widths(ins.get("roadside", {}))
            self.geo["public"].append({"a": a, "b": b, "prefab": p, "outer": self.widths[p][0], "carriage": self.widths[p][1]})

    def ensure(self, x, z):
        k = (round(x / self.CELL), round(z / self.CELL))
        if k not in self.cells:
            self.cells.add(k); self.load(k[0] * self.CELL, k[1] * self.CELL, self.CELL * 1.2)

    def footprint(self, building, x, z):
        bp = self.c.call("cs2_inspect", {"index": building[0], "version": building[1]}).get("position") or {"x": x, "z": z}
        bn = self.c.call("cs2_buildings_near", {"x": bp["x"], "z": bp["z"], "radius": 5, "limit": 5})
        for b in bn.get("buildings", []):
            if b["entity"]["index"] == building[0]:
                self.geo["footprint"] = {"x": b["position"]["x"], "z": b["position"]["z"], "w": b["lotMeters"]["width"],
                                         "d": b["lotMeters"]["depth"], "facing": b.get("facingDegrees", 0), "prefab": b["prefab"]}

# ---------------------------------------------------------------- episodes
def build_episodes(polls, readings, enter_after=1.0, gap_frames=120):
    """Standing episodes per car from polls; walker blockers per episode from readings (frames at 60 / s)."""
    eps = {}
    for p in polls:
        for cid, x, z, sp, st in p["cars"]:
            e = eps.setdefault(cid, [])
            if st:
                if e and e[-1]["open"] and p["frame"] - e[-1]["last"] <= gap_frames: e[-1]["last"] = p["frame"]
                else:
                    if e: e[-1]["open"] = False
                    e.append({"car": cid, "first": p["frame"], "last": p["frame"], "open": True, "pos": [round(x, 1), round(z, 1)],
                              "reasons": {}, "walkers": [], "entered": []})
            elif e: e[-1]["open"] = False
    for rd in readings:
        for e in eps.get(rd["car"], []):
            if rd["frame"] is None or not (e["first"] - 8 <= rd["frame"] <= e["last"] + 8): continue
            e["reasons"][rd["rule"]] = e["reasons"].get(rd["rule"], 0) + 1
            if walker_bound(rd):
                w = {"id": rd["blocker"], "kind": rd["kind"], "cls": rd.get("bcls"), "edge": rd.get("bedge"), "rule": rd["rule"],
                     "frame": rd["frame"]}
                if all(x["id"] != w["id"] for x in e["walkers"]):
                    e["walkers"].append(w)
                    if (rd["frame"] - e["first"]) / 60.0 >= enter_after and len(e["walkers"]) > 1: e["entered"].append(w)
            e.setdefault("lanes", {})
            if rd.get("lcls"): e["lanes"][rd["lcls"]] = e["lanes"].get(rd["lcls"], 0) + 1
            if walker_bound(rd) and rd.get("lcls"):
                k = rd.get("lprefab") or rd["lcls"]
                e.setdefault("walkerLanes", {}); e["walkerLanes"][k] = e["walkerLanes"].get(k, 0) + 1
            e.setdefault("cls", rd.get("cls")); e.setdefault("edge", rd.get("edge"))
    out = []
    for es in eps.values():
        for e in es:
            e.pop("open", None)
            e["seconds"] = round((e["last"] - e["first"]) / 60.0, 1)
            e["walkerBound"] = bool(e["walkers"])
            out.append(e)
    return out

def rebuild(d):
    """Episodes again from the saved tracks + readings (so --summary follows the current rules / params)."""
    frames = {}
    for cid, tr in d.get("tracks", {}).items():
        for x, z, f, st in tr: frames.setdefault(f, []).append((cid, x, z, 0.0, st))
    polls = [{"frame": f, "cars": cars} for f, cars in sorted(frames.items())]
    pr = d.get("params", {})
    eps = build_episodes(polls, d["readings"], pr.get("enterAfter", 1.0))
    for e in eps:
        e["pcls"], e["pedge"] = classify(e["pos"][0], e["pos"][1], d["geometry"], pr.get("mouth", 6.0), pr.get("lotNear", 6.0))
        e["host"] = host(e["pos"][0], e["pos"][1], d["geometry"])
    d["episodes"] = eps
    return d

def summarise(d):
    eps = [e for e in d["episodes"] if e["walkerBound"]]
    by = lambda cls: [e for e in eps if (e.get("cls") or e.get("pcls")) == cls]
    ent = [w for e in d["episodes"] for w in e["entered"]]
    allw = [w for e in d["episodes"] for w in e["walkers"]]
    rules, zebra, other = {}, {}, {}
    for rd in d["readings"]:
        if walker_bound(rd): rules[rd["rule"]] = rules.get(rd["rule"], 0) + 1
        elif rd.get("rule") in ZEBRA_RULES: zebra[rd["rule"]] = zebra.get(rd["rule"], 0) + 1
        elif rd.get("kind") in WALKER_KINDS: other[rd["rule"]] = other.get(rd["rule"], 0) + 1
    secs = [e["seconds"] for e in eps]
    return {"site": d.get("name"), "xz": d["area"][:2], "gameSeconds": round((d["frames"][1] - d["frames"][0]) / 60.0, 1),
            "standingEpisodes": len(d["episodes"]), "readCars": len({r["car"] for r in d["readings"]}),
            "episodesRead": sum(1 for e in d["episodes"] if e["reasons"]), "episodesRead>=2s": sum(1 for e in d["episodes"] if e["reasons"] and e["seconds"] >= 2),
            "episodes>=2s": sum(1 for e in d["episodes"] if e["seconds"] >= 2),
            "byClass>=2s": {c: sum(1 for e in d["episodes"] if e["seconds"] >= 2 and (e.get("cls") or e.get("pcls")) == c) for c in ("mouth", "lot", "road", "other")},
            "topReasonsByClass": _reasons(d["episodes"]),
            "stoppedByWalkers": {c: len(by(c)) for c in ("mouth", "lot", "road", "other")},
            "walkerStandingSeconds": round(sum(secs), 1), "longest": max(secs, default=0),
            "walkerReadingsByRule": rules, "zebraReadings": zebra, "otherRulesWithWalkerBlocker": other,
            "walkersEnteredOccupied": {c: sum(1 for w in ent if w["cls"] == c) for c in ("mouth", "lot", "road", "other")},
            "walkerBlockers": {c: sum(1 for w in allw if w["cls"] == c) for c in ("mouth", "lot", "road", "other")},
            "pets": sum(1 for w in allw if w["kind"] == "animal"),
            "stoppedByWalkersOnPedestrianStreets": {c: sum(1 for e in by(c) if e.get("host") == "pedestrian street") for c in ("mouth", "lot", "road", "other")},
            "walkerLimitLanes": _walker_lanes(eps),
            "countersDelta": {k: v for k, v in d.get("countersDelta", {}).items() if k.startswith("corridor") or k in (
                "car-steps held by a person", "give-way holds", "max-wait releases", "held for a waiting car")}}

def _reasons(eps, top=6):
    """Per position class: the why rules read on standing cars (readings), most frequent first."""
    out = {}
    for e in eps:
        c = e.get("cls") or e.get("pcls")
        for k, v in e["reasons"].items(): out.setdefault(c, {}); out[c][k] = out[c].get(k, 0) + v
    return {c: dict(sorted(m.items(), key=lambda kv: -kv[1])[:top]) for c, m in out.items()}

def _walker_lanes(eps):
    m = {}
    for e in eps:
        for k, v in e.get("walkerLanes", {}).items(): m[k] = m.get(k, 0) + v
    return m

def _lane_mix(eps):
    m = {}
    for e in eps:
        for k, v in e.get("lanes", {}).items(): m[k] = m.get(k, 0) + v
    return m

# ---------------------------------------------------------------- live
def connect():
    sys.path.insert(0, os.environ.get("CS2_MCP_SERVER", "."))
    from cs2 import CS2
    return CS2()

def restore(c, sim0):
    if sim0["paused"]: c.call("cs2_set_simulation", {"paused": True})
    else: c.call("cs2_set_simulation", {"paused": False, "speed": sim0.get("selectedSpeed") or 1})

def probe(a):
    with connect() as c:
        building = None
        if a.building:
            i, v = (int(s) for s in a.building.split(":"))
            ins = c.call("cs2_inspect", {"index": i, "version": v})
            pos = ins.get("position") or {}
            if a.x is None or a.z is None: a.x, a.z = pos["x"], pos["z"]   # X Z given = centre on the gate; building = footprint
            building = (i, v)
        G = Geo(c)
        if not a.city:
            G.load(a.x, a.z, a.radius + 30)
            if building: G.footprint(building, a.x, a.z)
        geo = G.geo
        keep = set()   # city mode: cars ever standing at a mouth / in a lot (only these are tracked and read)
        sim0 = c.call("cs2_game_state")["simulation"]
        before = counters(c)
        polls, readings, lanes = [], [], {}
        tracked, since, last_read, stood_since = None, None, {}, {}
        spent = 0.0
        try:
            while spent < a.seconds:
                c.call("cs2_set_simulation", {"paused": False, "speed": 1})
                t0 = time.time()
                while time.time() - t0 < a.chunk:
                    vl = c.call("cs2_vehicle_list", {"x": a.x, "z": a.z, "radius": a.radius, "fields": "x,z,speed,stopped"})
                    frame = vl.get("frameIndex")
                    cars = vl["vehicles"]
                    if a.city:
                        for v in cars:
                            if v["stopped"] and v["id"] not in keep:
                                G.ensure(v["x"], v["z"])
                                if classify(v["x"], v["z"], geo, a.mouth, a.lot_near)[0] in ("mouth", "lot"): keep.add(v["id"])
                        cars = [v for v in cars if v["id"] in keep]
                    polls.append({"frame": frame, "cars": [(v["id"], v["x"], v["z"], v["speed"], v["stopped"]) for v in cars]})
                    stopped = [v["id"] for v in cars if v["stopped"]]
                    fresh = False
                    if tracked:
                        r = c.call("cs2_jr_why", {})
                        cur = r.get("current") or {}
                        if r.get("tracking", {}).get("car") == tracked and cur.get("frame") and cur["frame"] > since:
                            fresh = True
                            b = cur.get("blocker") or {}
                            pos = cur.get("position") or {}
                            rd = {"car": tracked, "frame": cur["frame"], "rule": cur.get("rule"), "speed": cur.get("speed"),
                                  "pos": pos, "lane": cur.get("lane"), "blocker": b.get("id"), "kind": b.get("kind"),
                                  "bpos": b.get("position"), "gbt": cur.get("gameBlockerType")}
                            if pos: rd["cls"], rd["edge"] = classify(pos["x"], pos["z"], geo, a.mouth, a.lot_near)
                            if rd["bpos"] and a.city: G.ensure(rd["bpos"]["x"], rd["bpos"]["z"])
                            if rd["bpos"]: rd["bcls"], rd["bedge"] = classify(rd["bpos"]["x"], rd["bpos"]["z"], geo, a.mouth, a.lot_near)
                            ln = rd["lane"]
                            if ln and ln not in lanes:
                                li, lv = (int(s) for s in ln.split(":"))
                                lanes[ln] = c.call("cs2_inspect", {"index": li, "version": lv}).get("prefab")
                            rd["lprefab"] = lanes.get(ln); rd["lcls"] = lane_class(lanes.get(ln))
                            readings.append(rd)
                    if fresh: last_read[tracked] = frame
                    for v in cars:
                        if v["stopped"]: stood_since.setdefault(v["id"], frame)
                        else: stood_since.pop(v["id"], None)
                    if not tracked or fresh or (frame - since) > 90:
                        # next: the standing car read least recently (never read first), then the one standing longest
                        nxt = min(stopped, key=lambda s: (last_read.get(s, -1) >= stood_since.get(s, 0), last_read.get(s, -1),
                                                          stood_since.get(s, frame)), default=None)
                        if nxt and nxt != tracked:
                            c.call("cs2_jr_why", {"car": nxt})
                        tracked, since = nxt, frame
                    time.sleep(a.poll)
                c.call("cs2_set_simulation", {"paused": True})
                spent += time.time() - t0
        finally:
            restore(c, sim0)
            try: c.call("cs2_jr_why", {"clear": True})
            except Exception: pass
        after = counters(c)
        sim1 = c.call("cs2_game_state")["simulation"]
    eps = build_episodes(polls, readings, a.enter_after)
    for e in eps:
        e["pcls"], e["pedge"] = classify(e["pos"][0], e["pos"][1], geo, a.mouth, a.lot_near)
        e["host"] = host(e["pos"][0], e["pos"][1], geo)
    tracks = {}
    for p in polls:
        for cid, x, z, sp, st in p["cars"]: tracks.setdefault(cid, []).append((round(x, 2), round(z, 2), p["frame"], st))
    out = {"name": a.name, "area": [a.x, a.z, a.radius], "building": a.building, "frames": [sim0.get("frameIndex"), sim1.get("frameIndex")],
           "gameTime": [sim0.get("gameDateTime"), sim1.get("gameDateTime")], "pausedBefore": sim0["paused"], "pausedAfter": sim1["paused"],
           "speedBefore": sim0.get("selectedSpeed"), "speedAfter": sim1.get("selectedSpeed"), "params": {"mouth": a.mouth, "lotNear": a.lot_near,
           "enterAfter": a.enter_after}, "geometry": geo, "lanePrefabs": lanes, "episodes": eps, "readings": readings, "tracks": tracks,
           "countersBefore": before, "countersAfter": after, "countersDelta": {k: after.get(k, 0) - before.get(k, 0) for k in after}}
    json.dump(out, open(a.out, "w"), indent=1)
    print(json.dumps(summarise(out)))

def scan(a):
    qs = [q.strip() for q in a.queries.split(",") if q.strip()]
    with connect() as c:
        sites = []
        for q in qs:
            for b in c.call("cs2_list_buildings", {"query": q, "limit": 200}).get("buildings", []):
                p = b.get("position") or {}
                sites.append({"prefab": b.get("prefab") or b.get("name"), "id": b.get("entity") or b.get("id"), "x": p.get("x"), "z": p.get("z"),
                              "stoppedSamples": 0, "carSamples": 0})
        sim0 = c.call("cs2_game_state")["simulation"]
        try:
            c.call("cs2_set_simulation", {"paused": False, "speed": 1})
            t0, n = time.time(), 0
            while time.time() - t0 < a.seconds:
                for s in sites:
                    vl = c.call("cs2_vehicle_list", {"x": s["x"], "z": s["z"], "radius": a.radius, "type": "car", "fields": "stopped"})
                    s["carSamples"] += len(vl["vehicles"]); s["stoppedSamples"] += sum(1 for v in vl["vehicles"] if v["stopped"])
                n += 1
        finally:
            restore(c, sim0)
    for s in sites: s["cars/sample"] = round(s["carSamples"] / max(1, n), 1); s["stopped/sample"] = round(s["stoppedSamples"] / max(1, n), 1)
    sites.sort(key=lambda s: -s["stoppedSamples"])
    for s in sites[:a.top]:
        print(json.dumps({k: s[k] for k in ("prefab", "id", "x", "z", "cars/sample", "stopped/sample")}))

# ---------------------------------------------------------------- selftest
def selftest():
    note = ("people at building accesses: standing 7559, car-steps held by a person 1300, give-way holds 308, room holds 0, held updates 6558, "
            "max-wait releases 50, spots moved 1673 (stop waiters 506), no waiting place 19, held for a waiting car 113 (updates 5017), "
            "scanned 11632556/15058657, feeder searches 5891587, corridor: holds 2544 (updates 24892), clear-waits 11294, entered occupied 1167, "
            "max-wait releases 3, margin holds 795, stop-span free 5154, built 64234129, judged 223466, near found 2 (searches 92549, skipped 353569) "
            "(keep accesses clear: on) since load")
    k = parse_counters(note)
    assert k["max-wait releases"] == 50 and k["corridor max-wait releases"] == 3, k
    assert k["held for a waiting car / updates"] == 5017 and k["corridor holds / updates"] == 24892, k
    assert k["corridor entered occupied"] == 1167 and k["corridor near found / searches"] == 92549 and k["corridor near found / skipped"] == 353569, k
    assert k["scanned"] == 11632556 and k["overlap reads"] == 15058657 and k["spots moved / stop waiters"] == 506, k
    # a public small road along z (x = 0), outer edge 6 m, carriageway 4 m; a lot road from the edge into +x
    geo = {"public": [{"a": (0, -50), "b": (0, 50), "outer": 6.0, "carriage": 4.0}], "lot": [{"a": (6, 0), "b": (40, 0)}],
           "footprint": {"x": 30, "z": 20, "w": 20, "d": 20, "facing": 270}}
    assert classify(2, 0, geo)[0] == "road"
    assert classify(5, 0, geo)[0] == "mouth"     # pavement
    assert classify(11.5, 0, geo)[0] == "mouth"  # 5.5 m past the edge
    assert classify(20, 1, geo)[0] == "lot"      # lot road
    assert classify(30, 25, geo)[0] == "lot"     # footprint
    assert classify(30, -40, geo)[0] == "other"
    small = {"sidewalks": [{"offset": -5.5, "width": 5, "parkingWidth": 2, "clearWidth": 3}, {"offset": 5.5, "width": 5, "parkingWidth": 2, "clearWidth": 3}],
             "pedestrianLanes": [{"offset": -6.5, "width": 3}, {"offset": 6.5, "width": 3}]}
    assert road_widths(small) == (8.0, 5.0), road_widths(small)
    ped = {"sidewalks": [{"offset": 0, "width": 2, "clearWidth": 2}], "pedestrianLanes": [{"offset": 0, "width": 8}]}
    assert road_widths(ped) == (4.0, 4.0), road_widths(ped)
    assert road_widths({}) == (4.0, 3.0)
    assert lane_class("EU Crosswalk Lane 2") == "crosswalk" and lane_class("Tiled Pedestrian Lane 8") == "pedestrian" and lane_class("Car Bay Lane 3") == "parking"
    assert host(2, 0, {"public": [{"a": (0, -50), "b": (0, 50), "outer": 6.0, "carriage": 4.0, "prefab": "Pedestrian Street"}], "lot": []}) == "pedestrian street"
    assert lane_class("Car Drive Lane 3") == "drive" and lane_class("Parking Lane 90") == "parking" and lane_class("Garage Lane") == "garage"
    polls = [{"frame": f, "cars": [("1:1", 20, 0, 0, True)]} for f in range(0, 600, 30)]
    reads = [{"car": "1:1", "frame": 30, "rule": "stock_pedestrian", "kind": "person", "blocker": "9:1", "bcls": "lot", "cls": "lot", "lcls": "drive"},
             {"car": "1:1", "frame": 300, "rule": "jr_access_person_in_way", "kind": "animal", "blocker": "8:1", "bcls": "lot", "cls": "lot", "lcls": "drive"},
             {"car": "1:1", "frame": 330, "rule": "stock_pedestrian", "kind": "person", "blocker": "9:1", "bcls": "lot", "cls": "lot", "lcls": "drive"}]
    eps = build_episodes(polls, reads)
    assert len(eps) == 1 and eps[0]["seconds"] == 9.5 and len(eps[0]["walkers"]) == 2 and len(eps[0]["entered"]) == 1, eps
    d = {"name": "t", "area": [0, 0, 40], "frames": [0, 600], "episodes": eps, "readings": reads, "countersDelta": {}}
    s = summarise(d)
    assert s["stoppedByWalkers"]["lot"] == 1 and s["pets"] == 1 and s["walkersEnteredOccupied"]["lot"] == 1, s
    print("selftest OK")

def main():
    if len(sys.argv) > 1 and sys.argv[1] == "--selftest": return selftest()
    if len(sys.argv) > 1 and sys.argv[1] == "--summary":
        for f in sys.argv[2:]: print(json.dumps(summarise(rebuild(json.load(open(f))))))
        return
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("x", type=float, nargs="?"); ap.add_argument("z", type=float, nargs="?")
    ap.add_argument("--building", help="index:version of the site building (centre = its position; footprint counts as lot)")
    ap.add_argument("--city", action="store_true", help="city-wide: every car standing at an access mouth or in a lot within --radius of X Z (default 0 0, 5000 m)")
    ap.add_argument("--scan", action="store_true", help="rank candidate buildings by stopped cars nearby")
    ap.add_argument("--queries", default="School,Hospital,Parking,Clinic")  # note: substrings ("Mall" matches "Small")
    ap.add_argument("--top", type=int, default=15)
    ap.add_argument("--radius", type=float, default=40.0)
    ap.add_argument("--seconds", type=float, default=60.0, help="wall seconds of running game in total")
    ap.add_argument("--chunk", type=float, default=5.0, help="wall seconds per run before re-pausing")
    ap.add_argument("--poll", type=float, default=0.05)
    ap.add_argument("--mouth", type=float, default=6.0, help="metres past the public road's outer edge that still count as the access mouth")
    ap.add_argument("--lot-near", type=float, default=6.0, help="metres from a building-owned net that count as lot")
    ap.add_argument("--enter-after", type=float, default=1.0, help="a new walker blocker this long into an episode = entered an occupied route")
    ap.add_argument("--name", default="site")
    ap.add_argument("--out", default="lot_probe.json")
    a = ap.parse_args()
    if a.scan: return scan(a)
    if a.city:
        a.x = 0.0 if a.x is None else a.x; a.z = 0.0 if a.z is None else a.z
        if a.radius == 40.0: a.radius = 5000.0
    if a.building is None and (a.x is None or a.z is None): ap.error("give X Z or --building I:V")
    probe(a)

if __name__ == "__main__":
    main()
