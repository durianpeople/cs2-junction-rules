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
