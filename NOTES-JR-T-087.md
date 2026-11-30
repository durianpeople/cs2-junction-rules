# JR-T-087 step 1 notes: roundabout entrants lock the ring (diagnosis only)

Base: 3cc0863 (1.12.1). No mod code edits in this job.

## Live evidence from main (2033-01-04)
- Node roundabout 642966:1 Dean St x Sunset St (-1140.9, 683.9) r17: closed loop of stock holds
  (stock_conflict_vehicle / stock_car_ahead), cars side by side on ring. Detector: 0 deadlocks.

## Findings

### F1 code trace (before live polling)
- Vanilla/JRCarLaneSpeedIterator.cs: isRoundabout set only for lanes WITHOUT Approach and WITH Roundabout flag (161-164, 295-299, 434).
- :1350 stock clamp `if (isRoundabout && PriorityDelta>0 && Road && @float.x >= curveOffset.x) x = (@float.x = min(x,@float.x))` -> all ring priority overlaps of a roundabout lane start at the first one still ahead.
- jrStart (~1366) is taken AFTER the clamp -> every ring priority overlap has u = W (first conflict start).
- Stage2/JRWholeJunction.cs BeginLane (~600): no roundabout exclusion (only NodeLane / boxed way-in). Roundabout exclusions exist only in Core/StockRoomSkip.cs:32, Core/SameExitException.cs:61, Core/BoxSelection.cs:103.
- Core/StretchRule.cs: Classify -> point the front is past = Crossing; ForPrediction Crossing -> Suppress; ForSpaceRequest Safety/Crossing -> Suppress; UndoProjection(Crossing && !objectPastStart) removes stock 2 s look-ahead.
- Hypothesis H1: once front passes W, ALL ring conflicts become Crossing (same u) -> reservation give-way (S2-06 Yield / S2-07 SpaceYield) suppressed and S2-10 undoes look-ahead; only physical-collision braking remains. Stock re-clamps to next start still ahead (curveOffset moves) and keeps yielding.
- docs/STAGE2-ANALYSIS.md:11-12,145 ruling: one decision per roundabout node lane, no ring look-ahead; line 145 claims "no stage 2 block touches the roundabout code" -- true for the clamp itself, but jrStart inherits the clamp.
- bridge cs2_junction_lanes 642966:1: entries 12-20 m, ring pieces 1.5-11.8 m, exits 11-18 m; each connection = entry + ring pieces + exit sublanes, all signed "yield".

## F2 (30 Nov, ~21:45 wall, game 2033-01-04 16:04-17:01, speed 1 not changed): stock committed skip + live Dean readings
- Code: JRCarLaneSpeedIterator.cs ~1366: when the clamped start @float.x <= origMinOffset (curveOffset.y) on a roundabout lane,
  stock adds the ring lane to m_TempBuffer and from then on skips the reservation give-way for it (goto IL_051f, lane objects only).
  So VANILLA also stops yielding to the ring once committed; H1 (JR suppresses where stock yields) is weakened.
- Live Dean x Sunset 642966:1, poller /tmp/claude-1000/cs2-scripts/jr087_poll.py -> jr087_dean.jsonl, 27 entrant histories:
  every binding rule is stock_*; ZERO jr_* bindings. Typical entrant (north arm, Dean St):
  stock_car_ahead -> stock_give_way_slow (11-20 m, ease-off only) -> free -> stock_conflict_vehicle (ring car 9-16 m) -> free, enters at 12-14 m/s.
  e.g. 231625:1 stock_conflict_vehicle blocker 234231:1 lane 222206:1 dist 8.87 limit 11.5; then stock_give_way lane 222240:1 dist 14.14 (priority delta 1) -> free.
  Only 2/27 ever bound stock_give_way (the reservation give-way); none stopped at the line. No lock in this window (light traffic, ring emptied by 16:44).
- A/B GapRule=Stock NOT done (no bridge tool for settings; Dean emptied). No setting changed. Nothing saved.

## F3: live lock caught at North Gate Rd x Lapwing Way roundabout 642967:1 (-1742.2, 807.2, r15.5), 21:47 wall, 28/28 vehicles stopped
- Chain (cs2_jr_why per car): 233899:1 (circulating, lane 222471:1) stock_conflict_vehicle dist -0.91 blocker 232419:1 (Crossing)
  <- 232419:1 (ENTRANT from north arm, now on 222471:1 in front of the circulating car) stock_car_ahead 233359:1
  <- 233359:1 / 233034:1 (lane 222568:1) <- 233154:1 / 170316:1 / 233655:1 (lane 221605:1) <- 233937:1 <- 233786:1 (west exit 821137:1)
  <- 234264:1 <- 232977:1 jr_box_room (jr=true, dist -0.17, lane 1137851:1, box beyond the exit, downstream full)
  <- queue 234323:1 .. 170368:1 on 821506:1/821538:1 westward to x=-1851 (all stock_car_ahead).
- 233826:1 (ring, lane 222568:1) stock_conflict_vehicle extra 1 blocker 233034:1. Bus 1046520:1 behind 233899:1.
- Reading: the west exit spills back onto the ring; ring cars for OTHER exits are stuck behind cars queued for the west exit;
  entrants (232419:1) still merge into the ring in front of circulating cars although there is no room past the merge -> ring locked.
  The only JR rule in the chain is jr_box_room DOWNSTREAM (correct: no room past the box). No jr_* hold on any ring or entry car.

## Conclusion (step 1)
- Cause: entry to the ring has no "room past the merge" test and only a weak give-way. Stock (and JR, which does not touch roundabout
  code per the 14 Nov ruling) (1) clamps all ring overlaps to the first start ahead (:1350), (2) once committed drops ring reservation
  give-way (:1366 TempBuffer skip), (3) brakes for ring cars only as physical conflicts (stock_conflict_vehicle / ease-off
  stock_give_way_slow, which only applies if maxBrakingSpeed >= 0.5*limit). Entrants therefore merge in front of / alongside
  circulating cars and onto a ring segment with no room; with exit spillback the ring closes into a loop of stock holds.
- JR deviation: none found binding (0 jr_* among 27 Dean entrant histories and the 12-car North Gate chain). Stock driving would
  behave the same on these lanes from code; GapRule=Stock A/B still open (owner UI setting; not done).

## Fix options (sketch; refinements ADD to owner rules)
A. Entry room rule (recommended first): an entrant at its waiting spot on a roundabout entry node lane does not pass the spot unless
   there is room for its whole length on the ring lane just past its merge (same test as jr_box_room / StockRoomSkip, applied to the
   merge target). Needs only a one-piece look-ahead (the ring piece after the merge), not whole-ring look-ahead; it adds a hold
   at the existing single decision point, so it layers on the 14 Nov ruling but touches roundabout code -> owner OK needed.
B. Proper give-way at entry: before commit, judge ring cars (approaching the merge within a time gap) at the waiting spot with the
   JR whole-junction gap (Deciding phase) instead of the stock ease-off; keep the stock :1366 committed skip after the spot.
   No ring look-ahead beyond the node lanes; one decision per node lane at the waiting spot -> within the ruling's wording, but it
   ends "no block touches the roundabout code" -> owner OK needed.
C. Circulating priority at the merge: a ring car never yields to an entrant that has not yet passed the merge start
   (no stock_conflict_vehicle hold on an entrant behind the merge point). Smallest change, stops the "entrant in front of circulating
   car" holds; no look-ahead; does not by itself prevent spillback fill.
Recommendation: A + B together (A stops the lock, B gives UK yield behaviour); C only if A/B prove insufficient.

## Step 2 (approved fix A + B; C NOT approved)
Design (owner fix request 30 Nov 2026; refinements ADD to owner rules; entry lanes only):
- Entry lane = roundabout NODE lane (CarLaneFlags.Roundabout, no Approach) whose start node is NOT the roundabout node
  (it starts on the incoming edge). Ring and exit pieces start on the node and are never touched.
- Iterator S2-64 (after S2-29, before the overlap loop): `m_JR.RbEntryHold(...)`; one decision at the waiting spot
  (= first ring priority overlap start ahead, PriorityDelta > 0 + Road). Past the spot (CanHold false) nothing changes:
  the stock committed TempBuffer skip stands.
  - B give-way (jr_rb_entry_giveway): ring cars approaching the merge judged with ConflictBusy (JR whole-junction gap,
    Deciding phase, m_EntryScan) per ring overlap (cap MaxConflictLanes).
  - A room (jr_rb_entry_room): only when no gap problem, HasRoomPast(lane, end) with joinRoom = the ring piece(s) just past
    the merge must hold the whole length (StockRoomSkip test; no whole-ring look-ahead).
  - Release: Core RoundaboutEntry.Clock in the proved table (key bit 62): after 60 s of continuous waiting the lane is
    released (no hold, stock behaviour) until the record ages out (10 s without waiting).
  - Exempt: on-duty emergency (ExitGiveWay.IsEmergency); no proved table -> no hold (no release possible).
- Iterator S2-65: at the stock ease-off (give-way slow) for a lane JR judged this step, the stock ease-off is skipped
  (JR's gap judgement replaces it). Stock ease-off stays for unjudged lanes (far back, released, setting off).
- Setting "Roundabout entry rule" (Driving group), default ON; LookTuning bit 25 = off.

## Step 4: live test 1.13.0 (main, 30 Nov ~23:30, save "Bevy Valley - 2026-11-30", not saved)
- Installed JR 1.13.0 from 7b7a0ed (review F1 fixed: StockRoomSkip needs m_ExitRule && m_ExitLookups; suite 7959/0; vanilla_copy OK; Burst build OK) + bridge 0.18.53.
- The save already had locked rings at Bluejay x Crescent, North Gate x Lapwing and Dean x Sunset; cleared with cs2_delete_vehicles (19 / 15 / 12).
- Watch 14:48-18:44 game time: Dean flowed throughout (no lock). North Gate re-filled from 15:10, Bluejay from 16:44 and stayed full.
- Chains are LINEAR exit spillback, not entry loops: North Gate ring cars queue to the west exit (head at (-1760.7,805.6) westward);
  Bluejay ring queue runs out of the north exit (z 451 -> 506+). Entry rule seen binding: jr_rb_entry_giveway (Dean).
- Reading: entry give-way/room works; remaining ring fills come from backed-up exit roads (network capacity), which
  approved option A/B does not (and should not) address. Next: structural look at Lapwing Way west / Bluejay-Crescent north.
