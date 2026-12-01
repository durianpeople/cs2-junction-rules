# Junction Rules

A Cities: Skylines II mod that makes traffic behave more like real (UK-style) traffic at junctions, crossings and
building driveways, and adds painted **yellow box junctions** that drivers actually obey.

Status: 1.14.0, pending install and pending publish (the version on [Paradox Mods](https://mods.paradoxplaza.com/mods/168032/Windows) is 1.13.0), tested on a left-hand-traffic city. Expect rough edges.

**Getting started:** Options → Junction Rules → set **Car driving** to **Junction Rules** (it starts on the game's own
driving, so nothing changes until you switch); for the whole-junction gap rule also set **Junction gap rule** to
**Whole junction**.

## How it works

The game's car-driving system is switched off and replaced by a Burst-compiled copy of it with Junction Rules'
changes inside. The copy is checked against the game's own code at load: if the game updates and the code no longer
matches, the mod falls back to the game's driving. Turning **Car driving** back to the game's own in the settings
restores stock behaviour at any time.

## Junction rules

**Whole-junction gap.** A car that has to give way stops at one spot, just before the first place its path crosses
another lane, and decides once for the whole junction: it goes only when every conflict on its path is clear for the
time it needs to get through, judged on the speed and distance of approaching vehicles. It never creeps into a
junction and stops halfway across another lane to give way. Vehicles stopped at a red light don't count as
approaching.

**Drivers wait only for what they can see.** When a driver gives way (at a junction, from a feeding lane, leaving or
entering a building) or looks past a yellow box, an approaching vehicle counts only if the driver can see it: within
the driver's sight distance (200 m by default) of the front of its vehicle, on a straight line to the other vehicle's
front or rear that passes no building and no vehicle that blocks the view. Vehicles come in four sizes (bicycles and
motorbikes; cars; vans and small trucks; buses and big trucks), and a vehicle hides another only if it is at least as big
as both the driver's vehicle and the vehicle behind it: by default only buses and big trucks hide anything, wherever
they drive; bicycles and motorbikes never hide anything; every trailer hides with its own size, and a vehicle's own
trailer never hides anything from its driver. A vehicle on the conflict or within 10 m of it always counts, seen or not.
A building hides only its plot made smaller by the building shadow inset (2 m by default) on every side, so front
gardens and forecourts near the road are seen across; a plot no wider or deeper than twice the inset hides nothing.

**Turning across oncoming traffic gives way.** Straight-ahead traffic has priority over vehicles turning across it
(right turns in left-hand traffic, left turns in right-hand traffic).

**Roundabout entries give way and need room (1.13.0).** A car entering a roundabout waits at its entry line for cars
already on the ring that are coming up to its merge (the whole-junction gap), and pulls out only when the ring just past
its merge has room for its whole length, so entering cars do not fill the ring and lock it. Cars on the ring and cars
leaving it are not changed, emergency vehicles on duty are exempt, and a car that has waited 60 seconds at one entry goes
as before. Setting: Roundabout entries give way and need room (Car driving, on by default).

**Pedestrians and zebras.**
- At a zebra, people have priority: cars never push through people on the crossing.
- If a car does end up blocking a crossing, people walk past it after a short wait (2 s by default), so nobody is
  trapped.
- Cars don't stop on a zebra unless there's room past it for the whole vehicle.
- With the Whole junction rule, when the only reason to wait is people on a zebra further along the junction, the car
  drives up and waits right before that zebra instead of back at the junction entry, unless its exit is blocked,
  traffic before the zebra is not clear, or it is a yellow box. Someone standing still on that zebra counts as a
  blocked exit (as at a yellow box): the car waits at the junction entry; only people walking across make it drive up.
- At unmarked crossings, people give way to cars instead of cars giving way to people.
- Cars only wait for people actually crossing, not for someone standing at the kerb.

**Leaving and entering buildings.**
- A vehicle leaving any building stops before the pavement and pulls out only when the lanes it crosses and the
  lane it joins are clear, with room for its whole length (a vehicle on that lane at walking pace or slower counts as
  standing; so does one past a zebra the car checks room beyond, whatever the look-past setting).
- At a building access the pavement is not a zebra: cars going in or out have the right of way. They still stop for
  anyone actually in their way, but not for people standing beside it. A marked zebra across an access stays a zebra.
- A vehicle turning into a building across oncoming traffic gives way to that traffic.
- People keep building accesses clear (on by default): people on the pavement wait before a drive, car park
  entrance or depot gate (its whole width) while a car could reach it or a car stands at it waiting for them, and don't stop on it;
  from 1.6.3 they also keep out of the whole path the car will drive through (the full width of the car, including the
  swing of its turn, on the pavement and on footpaths and gate paths beside it), and anyone already in it keeps walking;
  from 1.6.8 the whole way the car drives from the road to its parking space, drop-off or entrance (car park aisles
  and the turn into the bay included, and back out again) is car space too; at a pedestrian street the street itself
  stays the walkers', only the way into the building is car space; a person who would wait on it, such as
  someone in a queue at a bus stop, waits just beside it instead; everyone else waits where the game puts them;
  from 1.7.0 people on a road pavement also wait for a car still coming along the road or the car park lanes to that
  access, early enough for it to stop (a faster car is seen from further back, up to 100 m; a car driving straight past
  is ignored), keep waiting while a car pulling out or in still spans the pavement, wait at the near edge of a drive
  rather than on its other lane, and ignore cars on another floor of a car park. Cars still always stop for anyone in
  their way.
- Pets and other animals on pavements and crossings now follow every people rule: they pass a standing car after the people-pass wait, give way at unmarked crossings and keep building accesses clear, at their own speed. The why readout names them 'animal'.

**Unboxed junctions** behave like normal junctions: a turning vehicle may enter and wait inside for space in its
exit, as long as it isn't standing across moving traffic. Holding cars back for lack of space past the junction is
the job of a yellow box.

## Yellow boxes

A yellow box marks an area drivers must not stop in.

**Placing boxes.**
- Open the tool with **Ctrl+Y** or the toolbar button.
- Hover a junction or a building to see an outline: white means it will be added, orange means it will be removed.
- Click to add or remove. Boxes are saved with your city.
- Each real car access of a building (exit, entrance or two-way) is boxed on its own: hover the access you want and
  click; an arrow shows which access a box belongs to.
- An access lights up with the cursor anywhere on its box area on the road, or on the pavement, driveway or verge
  between the road and the building's access; where two overlap, the nearer one wins.
- Junctions and exits on bridges, elevated roads and in tunnels take boxes too; for a tunnel, switch the tool to the
  underground view (the game's underground button or elevation keys).
- Highway junctions and exits take boxes too (1.12.1).
- If a spot can't take a box (roundabouts, level crossings and so on), the tool says why.

**How boxes are drawn.**
- Straight sides, kerb to kerb.
- Never over zebras, give-way or stop lines, keeping a 0.5 m gap.
- Never over a median.
- Boxes close together, nearer than a car length, merge into one larger box.
- Other road markings under a box can optionally be hidden.
- No parking inside a box.

**How drivers obey them.**
- A vehicle enters a box only if there is room past it for its whole length (trailers included): free right now, or, with the setting Look past the car in front at a box (on by default), free by the time it gets there, with every vehicle ahead expected to stop where it actually will: a standing vehicle, or one at walking pace or slower (5 km/h by default), where it stands; a vehicle visibly braking (brake lights on over its last two moves, so a short ease-off does not count) after its own stopping distance, from how fast it is slowing (never faster than that vehicle can brake: buses and lorries brake less hard than cars); any other vehicle keeps going and stops only behind a queue or vehicle it can see standing, or at a red light (within the driver's sight distance, 200 m by default; nothing stopped in sight means it goes). A vehicle that keeps going does so whether or not the road past it is in view (road the driver cannot see counts as free); a vehicle the car follows through the box that stands or brakes to a stop where the car would have no room keeps the car at the line. The vehicles ahead are packed nose to tail, never in another yellow box, on a zebra (except a signal zebra whose people have red) or in another junction.
  The only speed threshold is the walking pace setting (a queue creeping on faster than that without braking keeps
  going). Lorries, buses and articulated vehicles are judged like cars.
- From 1.8.0, with the look-past setting on, a vehicle ahead that is moving with no visible reason to stop (nothing standing,
  braking or red in sight ahead of it, or the road beyond it hidden) could still stop at any moment: it counts only its
  own stopping distance. If that leaves too little room, the car eases off early (about 3.4 m/s², a comfortable stop at
  the box line), its brake lights warn the car behind, and it speeds up again as soon as the room opens. A car already
  too close or too fast to stop gently carries on as before (never a hard stop). The why readout says 'eases off'.
- Once the driver has seen a vehicle standing (walking pace or slower) in the box or in the room it needs past the exit, the box has proved blocked: until that vehicle has left the box and that room (or 10 s pass without the driver reading it there), the driver counts only the room that is free right now, for that vehicle and the ones packed behind it, even after it starts to move off. A vehicle that never stood is judged as before.
- The driver sees a vehicle only along a clear straight line: buildings and view-blocking vehicles (buses and big trucks
  only by default, or every vehicle; in both cases only a vehicle at least as big as the driver's own and as the one
  behind it; never a bicycle or motorbike) hide what lies behind them, and a hidden vehicle is not counted at all. A red light ahead
  is always seen. The room the car relies on past the box does not itself need to be in view.
- If it can't clear the box, it stops with its front bumper at the line, not in the box.
- Once its exit has room it drives in as at any junction: up to just before its first crossing with live traffic
  (lanes held by a red light don't count) and waits there, turning or going straight; if its exit fills while it
  waits there, it stays there until there is room again.
- Several boxes close together are judged per vehicle: a gap between boxes only counts if that vehicle fits in it.
- **Same-exit-lane exception:** a vehicle from a give-way approach may enter even when its exit is full, if where it
  would wait only blocks traffic heading for that same full lane. Building exits count as give-way approaches.
- Vehicles turning into a building wait before the box until the driveway has room.

The mod never adds a starvation timeout: a vehicle that can't go legally waits. Turn the individual rules on or off
in the settings to suit your city.

## For other mods and tools

Junction Rules exposes a small public API, `JunctionRules.Api.JunctionRulesApi` (v1: List / Preview / Add / Remove,
JSON in and out), so other mods can list, preview, add and remove yellow boxes through exactly the same rules as the
Ctrl+Y tool. Find it by reflection (no compile-time reference needed) and check `ApiVersion` before calling.
Zippers go through the same class: `ZipperList`, `ZipperPreview`, `ZipperAdd`, `ZipperRemove` and (since 1.12.0,
`ZipperApiVersion` 2) `ZipperSet`, which sets a zipper's own look-up distance and arrow interval (JSON in and out,
the same rules as the Ctrl+M zipper tool and its panel); check `ZipperApiVersion` and that the methods exist before calling.

**Why is this car slowing?** Select a car to see why it slows. While a car is selected (and Junction Rules drives the
cars), every change of reason goes to `Logs/JunctionRules.Mod.log` as a `why slowed:` line (at most 2 a second): the
rule that set its speed limit (the game's own, e.g. a light, a STOP sign, the car ahead, giving way, or a Junction
Rules rule, e.g. the whole-junction gap, a yellow box or a zebra), the limit, the blocker and how far away the car is.
A limit no rule can be named for is shown as "stock/other", never as a Junction Rules rule. Tools can read the same
through `JunctionRulesApi.WhySlowed(argsJson)`: the current reason plus the last 20 changes of the tracked car;
`{"car":"index:version"}` tracks a car while nothing is selected (a selected vehicle always wins), `{"clear":true}` stops
that, `{"history":"index:version"}` reads a recently tracked car's changes.

## Settings

Options → Junction Rules. The main groups:
- **Car driving:** the game's own or Junction Rules; the junction gap rule; turning across oncoming traffic; crossing
  and zebra rules; building exits give way; people give way at unmarked crossings; people keep building accesses
  clear (default on); roundabout entries give way and need room (default on); the driver's sight distance (default 200 m), the building shadow inset (default 2 m) and what
  blocks the view (buses and big trucks only, or all vehicles; only a vehicle at least as big as the driver's own and as
  the one behind it hides it; bicycles and motorbikes never hide anything),
  used when giving way and at boxes.
- **Yellow boxes:** the tool shortcut; cars obey yellow boxes; the turning-across exception; no parking in boxes;
  hiding markings under boxes; the gap to road markings; look past the car in front at a box; walking pace (default
  5 km/h, 0 = off): a vehicle seen ahead this slow or slower counts as standing.
- **Give-way look-ahead time** (Car driving, default 2 s, the game's own): how far ahead a car pictures the other cars
  when it judges a gap under the Whole junction rule and when a vehicle leaving a building gives way.
- **Developer options** (hidden; shown only when the game is started with the `-developerMode` launch option): timing
  log, exit trace, "watch the junction at camera centre" (all write to `Logs/JunctionRules.Mod.log`), skip code hash
  check, and the old yellow box paint test. All off by default.

## Compatibility

- Saves stay loadable without the mod: boxes are stored as small components that the game skips when the mod is
  missing.
- Works alongside Traffic (lane connections, priorities) and RoadBuilder roads.
- Built against game version 1.6.4. After a game update the mod checks its copy of the driving code and falls back to
  the game's own driving if they no longer match.

## Building

.NET SDK with the Cities: Skylines II modding toolchain:
`dotnet build -c Release -p:Burst=true`. Tests: `dotnet test tests/JunctionRules.Tests`. The copied game code is
checked with `python3 tools/vanilla_copy.py check`.

Development notes, probe logs and design history are in `docs/` and the `PROBE-*.md` files.

## Publishing to Paradox Mods

The official mod template's files: `JunctionRules/Properties/PublishConfiguration.xml` (texts, images, version) and the
three profiles in `JunctionRules/Properties/PublishProfiles/`. Run from the `JunctionRules/` folder with the game closed
(the Burst build and ModPublisher both use the game's Proton prefix); each profile builds with Burst first and uploads
`bin/PublishContent/JunctionRules`. ModPublisher signs in with the Paradox account the game last signed in with; without
one, add `-p:ModPublisherExtraArgs="--noAutoLogin -l /absolute/path/login.txt"` (email on line 1, password on line 2;
keep that file outside the repo).

- First upload: `dotnet publish -c Release -p:PublishProfile=PublishNewMod`, then put the printed
  `Mod published with Id=NNNNN` into `<ModId Value="NNNNN" />` and commit it.
- A new version: bump `<Version>`/`<InformationalVersion>` in the csproj and `<ModVersion>` (tests keep them equal),
  write `<ChangeLog>`, then `dotnet publish -c Release -p:PublishProfile=PublishNewVersion`.
- Texts or images only: `dotnet publish -c Release -p:PublishProfile=UpdatePublishedConfiguration`.
- Add `-p:PublishDryRun=true` to any of them to have ModPublisher check the configuration fields and stop before signing in
  (add `-p:Burst=false` too for a quick check without the Burst build; image files are checked by the tests, not by
  ModPublisher, which silently uses its own thumbnail when the file is missing).

## License

MIT for Junction Rules' own code. `JunctionRules/Vanilla/` is adapted from decompiled Cities: Skylines II code and
remains the property of Colossal Order / Paradox Interactive. See `LICENSE`.
