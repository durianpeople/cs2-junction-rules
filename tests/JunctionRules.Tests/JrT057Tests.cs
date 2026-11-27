// JR-T-057 (1.6.7, owner ruling 26 Nov 2026: "benefit of the doubt until there is evidence the exit is blocked; none after"):
// a vehicle the car SEES standing in the box, or in the room it needs past the exit, is remembered as proved blocked for that
// box (Core ProvedBlocked, the deciding car's own record); while it is still in the box or that room it counts where it is
// NOW (no carry-on / stop-point credit, nor for the vehicles packed behind it). Plus review F3 of JR-T-056: credit-mode zebra
// rooms give a vehicle at or below the walking pace no credit. Room margin: RoomScan.DefaultMargin (1 m): a 4.2 m car needs
// 5.2 m past the box. Scan coordinates: metres past the box's far end (the window start).
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>A long[] as the job's atomic word table.</summary>
        private struct T57Words : IAtomicWords
        {
            public long[] W;
            public int Length => W.Length;
            public long Read(int i) => W[i];
            public bool CompareExchange(int i, long value, long comparand)
            {
                if (W[i] != comparand) return false;
                W[i] = value;
                return true;
            }
            public void Write(int i, long value) => W[i] = value;
        }

        /// <summary>A box entry scan of a 4.2 m car (needs 5.2 m) at a box 10 m long (its line at -10), remembering <paramref name="proved"/> (0 = none).</summary>
        private static RoomScan T57Scan(int proved = 0)
        {
            RoomScan r = T55Scan();
            r.BoxStart = -10f;
            r.SetProved(proved, proved != 0 ? 1 : 0);
            return r;
        }

        /// <summary>The sim memory as the job keeps it: the scan's outcome applied (<see cref="ProvedBlocked.Next"/>).</summary>
        private static int T57After(in RoomScan s, int id)
        {
            ProvedBlocked.Next(s.ProvedOutcome, s.EvidenceIndex, ref id, true, 0f);
            return id;
        }

        private static void JrT057RuleTests()
        {
            const int L = 5, B = 6, P = 7;

            // ======== leader standing in the box, then moving off: the follower waits until the room free now >= needed
            RoomScan s1 = T57Scan();
            s1.AddQueuedSeen(4.5f, -3f, 0f, L, 1, false, default);   // stands in the box
            s1.FinishLookPast();
            int mem = T57After(s1, 0);
            Check(!s1.HasRoom && s1.Refusal == (byte)LookPastRefusal.FollowedStops && s1.ProvedOutcome == ProvedBlocked.Set && s1.EvidenceIndex == L && mem == L,
                "leader stands in the box: held (followed_vehicle_stops, 1.6.6) and remembered as proved blocked");
            // it moves off, still in the box, with a car moving 8 m past the exit: 1.6.6 lets the follower in (both carry on);
            // 1.6.7 counts only the room free now: the leader goes first (4.5 + 1 m), the car past the exit where it is: 8 - 5.5 =
            // 2.5 < 5.2: WAIT; at 10.7 m: 5.2: GO (the leader still in the box: the memory stays)
            RoomScan old2 = T57Scan(); old2.AddQueuedSeen(4.5f, -1f, StopPoint.CarriesOn, L, 1, false, default); old2.AddSeen(8f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); old2.FinishLookPast();
            RoomScan s2 = T57Scan(mem); s2.AddQueuedSeen(4.5f, -1f, StopPoint.CarriesOn, L, 1, false, default); s2.AddSeen(8f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); s2.FinishLookPast();
            RoomScan s2b = T57Scan(mem); s2b.AddQueuedSeen(4.5f, -1f, StopPoint.CarriesOn, L, 1, false, default); s2b.AddSeen(10.7f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); s2b.FinishLookPast();
            RoomScan s2c = T57Scan(mem); s2c.AddQueuedSeen(4.5f, -1f, StopPoint.CarriesOn, L, 1, false, default); s2c.FinishLookPast();
            mem = T57After(s2, mem);
            Check(old2.HasRoom && !s2.HasRoom && s2.BlockerIndex == B && s2.Refusal == (byte)LookPastRefusal.ProvedBlocked && s2.ProvedHeld && s2.ProvedFreeNow && mem == L
                && s2b.HasRoom && s2b.ProvedOutcome == ProvedBlocked.Set && s2c.HasRoom,
                "leader moves off, still in the box: 1.6.6 GO; 1.6.7 WAIT until the room free now past the exit (after the leader) >= 5.2 (box_proved_blocked); memory kept");
            // offline split only: the stricter reading (the leader in the box holds the car until it has left the box and the room)
            RoomScan sx = T57Scan(L); sx.ProvedHoldsInBox = true; sx.AddQueuedSeen(4.5f, -1f, StopPoint.CarriesOn, L, 1, false, default); sx.FinishLookPast();
            Check(!sx.HasRoom && sx.BlockerIndex == L && sx.Refusal == (byte)LookPastRefusal.ProvedBlocked, "split 'held until it leaves the box': WAIT while it is in the box");
            // it has left the box: rear 2 m past the exit, moving: free-now room 2 < 5.2: still WAIT
            RoomScan old3 = T57Scan(); old3.AddSeen(2f, 4.5f, 8f, L, 1, StopPoint.CarriesOn, false, default); old3.FinishLookPast();
            RoomScan s3 = T57Scan(mem); s3.AddSeen(2f, 4.5f, 8f, L, 1, StopPoint.CarriesOn, false, default); s3.FinishLookPast();
            mem = T57After(s3, mem);
            Check(old3.HasRoom && !s3.HasRoom && s3.Refusal == (byte)LookPastRefusal.ProvedBlocked && Math.Abs(s3.MinRoomPredicted - 2f) < 1e-4f && mem == L,
                "leader 2 m past the exit, moving: 1.6.6 GO (carry-on credit), 1.6.7 WAIT: it counts where it is (room 2 < 5.2)");
            // 5.1 m: still short; 5.2 m: the room free now is enough: GO, memory cleared (1.6.6 again)
            RoomScan s4 = T57Scan(mem); s4.AddSeen(5.1f, 4.5f, 8f, L, 1, StopPoint.CarriesOn, false, default); s4.FinishLookPast();
            RoomScan s5 = T57Scan(mem); s5.AddSeen(5.2f, 4.5f, 8f, L, 1, StopPoint.CarriesOn, false, default); s5.FinishLookPast();
            int mem5 = T57After(s5, mem);
            Check(!s4.HasRoom && s5.HasRoom && s5.ProvedOutcome == ProvedBlocked.Clear && mem5 == 0 && !s5.ProvedHeld,
                "free-now room 5.1 < 5.2: WAIT; 5.2 >= 5.2: GO and the evidence clears (left the box and the room)");
            // cleared: an ordinary seen vehicle again (it may stop later: judged by the 1.6.6 rules, here braking to a stop at 4 m)
            RoomScan s6 = T57Scan(mem5); s6.AddSeen(3f, 4.5f, 8f, L, 1, 1f, false, default); s6.FinishLookPast();
            Check(!s6.HasRoom && s6.Refusal == 0 && s6.ProvedOutcome == ProvedBlocked.Keep,
                "after clearing it is judged by 1.6.6 again (braking to a stop in the room: held as a blocker, not box_proved_blocked)");

            // ======== leader standing just past the exit, inside the needed room: same
            RoomScan p1 = T57Scan(); p1.AddSeen(3f, 4.5f, 0f, L, 1, 0f, false, default); p1.FinishLookPast();
            int pm = T57After(p1, 0);
            RoomScan p2old = T57Scan(); p2old.AddSeen(3.5f, 4.5f, 2f, L, 1, StopPoint.CarriesOn, false, default); p2old.FinishLookPast();
            RoomScan p2 = T57Scan(pm); p2.AddSeen(3.5f, 4.5f, 2f, L, 1, StopPoint.CarriesOn, false, default); p2.FinishLookPast();
            pm = T57After(p2, pm);
            RoomScan p3 = T57Scan(pm); p3.AddSeen(5.3f, 4.5f, 2f, L, 1, StopPoint.CarriesOn, false, default); p3.FinishLookPast();
            Check(!p1.HasRoom && pm == L && p2old.HasRoom && !p2.HasRoom && p2.Refusal == (byte)LookPastRefusal.ProvedBlocked && p3.HasRoom && p3.ProvedOutcome == ProvedBlocked.Clear,
                "leader standing 3 m past the exit (in the 5.2 m room): evidence; pulling away at 3.5 m: 1.6.6 GO, 1.6.7 WAIT; at 5.3 m: GO, cleared");
            // standing past the needed room is no evidence (its room free now is enough): nothing remembered
            RoomScan far = T57Scan(); far.AddSeen(6f, 4.5f, 0f, L, 1, 0f, false, default); far.FinishLookPast();
            Check(far.HasRoom && far.ProvedOutcome == ProvedBlocked.Keep, "standing 6 m past the exit (outside the 5.2 m room): GO, no evidence");

            // ======== a leader that never stood: the 1.6.6 verdicts exactly (fuzz: no standing vehicle = no memory, same verdict)
            var rnd = new Random(57);
            int flips = 0, sets = 0, cases = 0;
            for (int n = 0; n < 20000; n++)
            {
                RoomScan a = T55Scan(), b = T57Scan();
                int k = 1 + rnd.Next(4);
                float rear = -8f + (float)rnd.NextDouble() * 4f;
                for (int j = 0; j < k; j++)
                {
                    float len = 4f + (float)rnd.NextDouble() * 12f;
                    // moving (carries on) or braking to a stop further on; never standing (stop > 0)
                    float stop = rnd.NextDouble() < 0.5 ? StopPoint.CarriesOn : 0.5f + (float)rnd.NextDouble() * 20f;
                    if (rear < 0f) { a.AddQueuedSeen(len, rear, stop, 10 + j, 1, false, default); b.AddQueuedSeen(len, rear, stop, 10 + j, 1, false, default); }
                    else { a.AddSeen(rear, len, 3f, 10 + j, 1, stop, false, default); b.AddSeen(rear, len, 3f, 10 + j, 1, stop, false, default); }
                    rear += len + 1f + (float)rnd.NextDouble() * 15f;
                }
                a.FinishLookPast(); b.FinishLookPast();
                cases++;
                if (a.HasRoom != b.HasRoom || a.Refusal != b.Refusal || a.BlockerIndex != b.BlockerIndex) flips++;
                if (b.ProvedOutcome != ProvedBlocked.Keep) sets++;
            }
            Check(flips == 0 && sets == 0, $"never stood ({cases} random stretches, moving / braking vehicles only): verdicts equal 1.6.6 ({flips} flips), nothing remembered ({sets})");

            // ======== vehicles packed behind the proved one get no credit while the evidence holds
            RoomScan k1old = T57Scan(), k1 = T57Scan(P);
            k1old.AddSeen(2f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); k1old.AddSeen(9f, 4.5f, 8f, P, 1, StopPoint.CarriesOn, false, default); k1old.FinishLookPast();
            k1.AddSeen(2f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); k1.AddSeen(9f, 4.5f, 8f, P, 1, StopPoint.CarriesOn, false, default); k1.FinishLookPast();
            Check(k1old.HasRoom && !k1.HasRoom && k1.BlockerIndex == P && k1.Refusal == (byte)LookPastRefusal.ProvedBlocked && Math.Abs(k1.MinRoomPredicted - 3.5f) < 1e-4f,
                "B moving at 2 m packed behind the proved P at 9 m: 1.6.6 GO; 1.6.7 WAIT: B's 5.5 m packs behind P where it is (room 3.5 < 5.2)");
            RoomScan k2 = T57Scan(P);
            k2.AddSeen(2f, 4.5f, 8f, B, 1, StopPoint.CarriesOn, false, default); k2.AddSeen(11f, 4.5f, 8f, P, 1, StopPoint.CarriesOn, false, default); k2.FinishLookPast();
            Check(k2.HasRoom && k2.ProvedOutcome == ProvedBlocked.Clear, "P at 11 m: room past B 5.5 >= 5.2: GO, cleared");
            // the proved vehicle moving in the box, a car moving in the box before it, one past the exit: free now 12 - 11 < 5.2
            RoomScan k3old = T57Scan(), k3 = T57Scan(P);
            k3old.AddQueuedSeen(4.5f, -9f, StopPoint.CarriesOn, B, 1, false, default); k3old.AddQueuedSeen(4.5f, -3f, StopPoint.CarriesOn, P, 1, false, default);
            k3old.AddSeen(12f, 4.5f, 8f, 9, 1, StopPoint.CarriesOn, false, default); k3old.FinishLookPast();
            k3.AddQueuedSeen(4.5f, -9f, StopPoint.CarriesOn, B, 1, false, default); k3.AddQueuedSeen(4.5f, -3f, StopPoint.CarriesOn, P, 1, false, default);
            k3.AddSeen(12f, 4.5f, 8f, 9, 1, StopPoint.CarriesOn, false, default); k3.FinishLookPast();
            Check(k3old.HasRoom && !k3.HasRoom && k3.BlockerIndex == 9 && k3.Refusal == (byte)LookPastRefusal.ProvedBlocked,
                "proved vehicle moving in the box: the car past the exit counts where it is (12 - 11 = 1 < 5.2): 1.6.6 GO, 1.6.7 WAIT");

            // ======== the 0.4.10 standing block notes evidence only in the box (not before the line)
            RoomScan q1 = T57Scan(); q1.BlockByQueued(L, 1, -12f, 4.5f);
            RoomScan q2 = T57Scan(); q2.BlockByQueued(L, 1, -16f, 4.5f);
            RoomScan q3 = T57Scan(); q3.BlockByQueued(L, 1, float.NaN, 4.5f);
            Check(!q1.HasRoom && q1.ProvedOutcome == ProvedBlocked.Set && !q2.HasRoom && q2.ProvedOutcome == ProvedBlocked.Keep && q3.ProvedOutcome == ProvedBlocked.Set,
                "0.4.10 standing block: front in the box (rear -12, 4.5 m, line -10) = evidence; wholly before the line = no evidence; position unknown = in the box");
            RoomScan qOff = RoomScan.Begin(4.2f, 1f); qOff.FreeNow = true; qOff.BoxStart = -10f; qOff.BlockByQueued(L, 1, -5f, 4.5f);
            Check(!qOff.HasRoom && qOff.ProvedOutcome == ProvedBlocked.Keep, "look-past off: the 0.4.10 block as before, no memory");

            // ======== an unseen standing vehicle sets nothing (JR-T-054): hidden by a building, beyond sight
            RoomScan h = EyeScan(4.2f); h.BoxStart = -10f;
            VehicleBox hb = OnRoad(3f, 4.5f); hb.BuildingHidden = true;
            h.Add(3f, 4.5f, 0f, L, 1, 0f, false, hb);
            h.FinishLookPast();
            RoomScan bs = T57Scan(); bs.SightLeft = 2f; bs.AddSeen(3f, 4.5f, 0f, L, 1, 0f, false, default); bs.FinishLookPast();
            Check(h.HasRoom && h.ProvedOutcome == ProvedBlocked.Keep && bs.HasRoom && bs.ProvedOutcome == ProvedBlocked.Keep,
                "standing in the room but hidden by a building / beyond sight: not read, GO, nothing remembered");
            // a remembered vehicle hidden this update: no effect this update (1.6.6), the record just ages (Keep)
            RoomScan hp = EyeScan(4.2f); hp.BoxStart = -10f; hp.SetProved(L, 1);
            hp.Add(3f, 4.5f, 0f, L, 1, 9f, false, hb);
            hp.FinishLookPast();
            Check(hp.HasRoom && hp.ProvedOutcome == ProvedBlocked.Keep, "the proved vehicle hidden this update: not read (no hold), memory kept to age");
            // a light's stop line / unnamed obstacle never becomes evidence
            RoomScan lt = T57Scan(); lt.Add(3f, 0f, 0f, -1, 1); lt.FinishLookPast();
            RoomScan un = T57Scan(); un.AddSeen(3f, 4.5f, 0f, 0, 0, 0f, false, default); un.FinishLookPast();
            Check(!lt.HasRoom && lt.ProvedOutcome == ProvedBlocked.Keep && !un.HasRoom && un.ProvedOutcome == ProvedBlocked.Keep, "a red stop line or an unnamed obstacle holds as before and is never remembered");

            // ======== the nearest evidence is kept; a nearer standing vehicle replaces a further proved one
            RoomScan ne = T57Scan(P);
            ne.AddQueuedSeen(4.5f, -4f, 0f, B, 1, false, default);
            ne.FinishLookPast();
            Check(!ne.HasRoom && ne.ProvedOutcome == ProvedBlocked.Set && ne.EvidenceIndex == B, "a nearer vehicle standing in the box becomes the evidence");

            // ======== credit-mode zebra rooms (look-past off): at or below the walking pace = credit 0, above unchanged
            float walk = StopPoint.DefaultWalkingPace;
            Check(StopPoint.ZebraCredit(1.0f, 0.6f, walk) == 0f && StopPoint.ZebraCredit(walk, 0.6f, walk) == 0f && StopPoint.ZebraCredit(2f, 1.3f, walk) == 1.3f
                && StopPoint.ZebraCredit(1.0f, 0.6f, 0f) == 0.6f && StopPoint.ZebraCredit(0f, 0f, walk) == 0f,
                "F3: 3.6 / 5 km/h -> credit 0; 7.2 km/h keeps its credit; walking pace 0 (off) keeps the 1.6.6 credit");
            RoomScan z166 = RoomScan.Begin(4.2f, 1f), z167 = RoomScan.Begin(4.2f, 1f), zFast = RoomScan.Begin(4.2f, 1f);
            z166.Add(4.9f, 4.5f, 0.4f, L, 1);
            z167.ZebraWalkingPace = true; z167.Add(4.9f, 4.5f, StopPoint.ZebraCredit(1.0f, 0.4f, z167.WalkingPace), L, 1);
            zFast.ZebraWalkingPace = true; zFast.Add(4.9f, 4.5f, StopPoint.ZebraCredit(2.0f, 0.9f, zFast.WalkingPace), L, 1);
            Check(z166.HasRoom && !z167.HasRoom && zFast.HasRoom && !z167.LookPastOn,
                "F3 zebra room: a car 4.9 m past the zebra at 1 m/s: 1.6.6 room 4.9 + 0.4 >= 5.2 GO; 1.6.7 credit 0: WAIT; at 2 m/s its credit stands: GO");

            // ======== why slowed
            Check((byte)LookPastRefusal.ProvedBlocked == 11 && WhyRules.RefusalId(LookPastRefusal.ProvedBlocked) == "box_proved_blocked"
                && WhyBook.ExtraText(WhyRule.JrBoxLookPastRefused, 11f) == "look-past refused: box_proved_blocked (box proved blocked: waiting for real room)"
                && WhyBook.ExtraText(WhyRule.JrBoxLookPastRefused, 10f) == "look-past refused: followed_vehicle_stops",
                "why slowed: new id 11 box_proved_blocked, readout 'box proved blocked: waiting for real room'; 10 unchanged");
        }

        private static void JrT057MemoryTests()
        {
            var t = new T57Words { W = new long[ProvedBlocked.Words * 64] };
            uint e = ProvedBlocked.ExpiryFrames;
            long box = ProvedBlocked.BoxKey(1234, 77), box2 = ProvedBlocked.BoxKey(1234, 78);
            Check(e == 600 && ProvedBlocked.ExpirySeconds == 10f && ProvedBlocked.Records * ProvedBlocked.Words * 8 == 512 * 1024, "expiry 10 s = 600 frames; table 512 KiB");
            Check(!ProvedBlocked.Find(ref t, 9, 1, box, 100, e, out _, out _), "empty table: nothing remembered");
            Check(ProvedBlocked.Put(ref t, 9, 1, box, 555, 3, 100, e) && ProvedBlocked.Find(ref t, 9, 1, box, 100, e, out int i1, out int v1) && i1 == 555 && v1 == 3,
                "put / find: the viewer's record for the box");
            Check(!ProvedBlocked.Find(ref t, 9, 1, box2, 100, e, out _, out _) && !ProvedBlocked.Find(ref t, 9, 2, box, 100, e, out _, out _) && !ProvedBlocked.Find(ref t, 10, 1, box, 100, e, out _, out _),
                "another box, a reused viewer index (new version) or another viewer: not found (each viewer reads only its own record)");
            Check(ProvedBlocked.Find(ref t, 9, 1, box, 100 + e, e, out _, out _) && !ProvedBlocked.Find(ref t, 9, 1, box, 101 + e, e, out _, out _),
                "expiry: found 600 frames later, gone after");
            // refresh keeps it alive
            ProvedBlocked.Put(ref t, 9, 1, box, 555, 3, 500, e);
            Check(ProvedBlocked.Find(ref t, 9, 1, box, 1000, e, out _, out _) && !ProvedBlocked.Find(ref t, 9, 1, box, 1101, e, out _, out _), "refresh at 500: alive to 1100");
            // remove (cleared or despawned) frees it
            ProvedBlocked.Remove(ref t, 9, 1, box, 600, e);
            Check(!ProvedBlocked.Find(ref t, 9, 1, box, 600, e, out _, out _), "remove: forgotten (the job removes when cleared or when the vehicle no longer exists)");
            // one record per (viewer, box): a second put replaces the vehicle
            ProvedBlocked.Put(ref t, 9, 1, box, 1, 1, 700, e); ProvedBlocked.Put(ref t, 9, 1, box, 2, 1, 701, e);
            int live = 0; for (int s = 0; s < t.W.Length; s += ProvedBlocked.Words) if (t.W[s] != 0 && 701u - (uint)t.W[s] <= e) live++;
            Check(ProvedBlocked.Find(ref t, 9, 1, box, 701, e, out int i2, out _) && i2 == 2 && live == 1, "one record per viewer and box (replaced, not added)");
            // bounded: a full probe range stores nothing; a stale slot is reclaimed
            var full = new T57Words { W = new long[ProvedBlocked.Words * ProvedBlocked.Probes] };
            int stored = 0;
            for (int v = 0; v < ProvedBlocked.Probes + 3; v++) if (ProvedBlocked.Put(ref full, 100 + v, 1, box, 5, 1, 1000, e)) stored++;
            Check(stored == ProvedBlocked.Probes, $"bounded: {ProvedBlocked.Probes} records fit, the rest are refused (that viewer keeps 1.6.6)");
            Check(ProvedBlocked.Put(ref full, 999, 1, box, 5, 1, 1000 + e + 1, e), "an expired slot is taken again");
            // the sim helper (one box at a time)
            int id = 7;
            Check(ProvedBlocked.Next(ProvedBlocked.Keep, 0, ref id, true, 5f) && id == 7, "sim memory: keep");
            id = 7; Check(!ProvedBlocked.Next(ProvedBlocked.Keep, 0, ref id, true, 10.5f) && id == 0, "sim memory: expired after 10 s");
            id = 7; Check(!ProvedBlocked.Next(ProvedBlocked.Keep, 0, ref id, false, 1f) && id == 0, "sim memory: another box");
            id = 7; Check(!ProvedBlocked.Next(ProvedBlocked.Clear, 0, ref id, true, 1f) && id == 0, "sim memory: clear");
            id = 0; Check(ProvedBlocked.Next(ProvedBlocked.Set, 9, ref id, true, float.NaN) && id == 9, "sim memory: set");
        }

        private static void JrT057RepoTests()
        {
            string root = RepoRoot();
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string yb = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRYellowBox.cs"));
            string eg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            string zd = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRZebraDriveUp.cs"));
            string zw = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitZebraWait.cs"));
            string br = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2Bridge.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            int Count(string s, string x) { int n = 0, i = 0; while ((i = s.IndexOf(x, i, StringComparison.Ordinal)) >= 0) { n++; i += x.Length; } return n; }
            // the memory acts only at the three box ENTRY room tests; never at the in-box spot test (cars in the box drive on)
            Check(Count(yb, "proved: holdOn, couldStop: true") == 1 && Count(yb, "proved: holdOnB, couldStop: true") == 1 && Count(yb, "proved: true") == 0 &&   /* JR-T-063: entry tests while the 1.7.0 hold bites (an ease-only test never touches the memory) */ Count(eg, "proved: true") == 1 && Count(wj, "proved: true") == 0 && !zd.Contains("proved:") && !zw.Contains("proved:"),
                "proved-blocked: junction box line + band line (JRYellowBox) and a vehicle leaving into a band (JRExitGiveWay) only");
            int spot = yb.IndexOf("bool room = HasRoomPast(lane, 1f, inverse, length, math.max(0f, m_Stretch.CurveX)", StringComparison.Ordinal);
            Check(spot > 0 && !yb.Substring(spot, yb.IndexOf(';', spot) - spot).Contains("proved"),
                "the in-box spot room test passes no memory (a car in the box drives on)");
            Check(wj.Contains("bool useProved = proved && scan.LookPast && m_HasProvedTable;") && wj.Contains("if (prefabRefs.HasComponent(provedEntity)) scan.SetProved(pIndex, pVersion);")
                && wj.Contains("else ProvedBlocked.Remove(ref words, self.Index, self.Version, provedBox, m_EventFrame, ProvedBlocked.ExpiryFrames);")
                && wj.Contains("scan.BlockByQueued(qw.Index, qw.Version,"),
                "job: memory only with the look-past; a remembered vehicle that no longer exists is removed (despawn); the 0.4.10 block notes evidence");
            Check(wj.Contains("scan.ZebraWalkingPace = (zebraRoom || joinRoom) && !freeNow;") && wj.Contains("if (scan.ZebraWalkingPace) credit = StopPoint.ZebraCredit(v, credit, scan.WalkingPace);")
                && Count(wj, "zebraRoom: true") == 2 && Count(zd, "zebraRoom: true") == 1,
                "F3: the zebra rooms in credit mode (whole-junction zebra, soft zebra, drive-up) apply the walking pace to the credit");
            Check(br.Contains("ProvedBlocked.Records * ProvedBlocked.Words, Allocator.Persistent") && br.Contains("if (s_ProvedBlocked.IsCreated) s_ProvedBlocked.Dispose();")
                && nav.Contains("public NativeArray<long> m_JRProvedBlocked;") && nav.Contains("jobData.m_JRProvedBlocked = JunctionRules.Stage2.JRStage2Bridge.ProvedBlockedTable;")
                && nav.Contains("SetEvents(m_JRSafetyEvents, m_SimulationFrame, m_JRProvedBlocked);"),
                "wiring: a persistent bounded table (created per step if missing, disposed on release), handed to the job with the event table");
            // give-way and physical braking untouched
            string ce = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ExitGiveWay.cs"));
            Check(!ce.Contains("ProvedBlocked") && !ce.Contains("ZebraCredit") && Count(eg, "ProvedBlocked.") == 0,
                "give-way untouched: no proved-blocked memory in the exit / entry give-way logic (the band room test only passes proved: true)");
        }
    }
}
