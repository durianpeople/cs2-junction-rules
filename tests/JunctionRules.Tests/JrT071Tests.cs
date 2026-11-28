// JR-T-071 (owner-approved 28 Nov 2026, layers on JR-T-063): box anticipation in flowing traffic. A could-stop leader (carries on,
// no visible reason read beyond it) keeps moving while the car drives up to its box line: its could-stop point also gets
// v_leader x T, T = the car's distance to its line / max(its speed, 2 m/s), at most 4 s (Core BoxEase.TravelTime). Reasons
// (standing / walking-pace / braking vehicles, packed queues, red stop lines, obstacles read beyond) get no travel credit.
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>A could-stop box room test (look-past on) with the car <paramref name="dist"/> m from its line at <paramref name="speed"/> m/s.</summary>
        private static RoomScan T71Scan(float dist, float speed, bool couldStop = true)
        {
            RoomScan r = T63Scan(couldStop);
            if (r.CouldStop) r.SetEaseTravel(dist, speed);
            return r;
        }

        private static void JrT071CoreTests()
        {
            // ---- T: named constants, the 2 m/s floor and the 4 s cap
            Check(BoxEase.TravelMinSpeed == 2f && BoxEase.TravelMaxSeconds == 4f, "JR-T-071: travel floor 2 m/s, cap 4 s (named constants)");
            Check(Math.Abs(BoxEase.TravelTime(20f, 10f) - 2f) < 1e-5f && Math.Abs(BoxEase.TravelTime(36f, 20f) - 1.8f) < 1e-5f,
                "T = distance / follower speed (20 m at 10 m/s: 2 s; 36 m at 20 m/s: 1.8 s)");
            Check(Math.Abs(BoxEase.TravelTime(6f, 1f) - 3f) < 1e-5f && Math.Abs(BoxEase.TravelTime(6f, 0f) - 3f) < 1e-5f && Math.Abs(BoxEase.TravelTime(6f, float.NaN) - 3f) < 1e-5f,
                "the 2 m/s floor: a crawling, standing or unknown-speed follower 6 m out gets 3 s, not more");
            Check(BoxEase.TravelTime(20f, 1f) == 4f && BoxEase.TravelTime(200f, 30f) == 4f && BoxEase.TravelTime(1000f, 0f) == 4f,
                "T capped at 4 s (20 m at the floor = 10 s -> 4 s; 200 m at 30 m/s -> 4 s)");
            Check(BoxEase.TravelTime(0f, 10f) == 0f && BoxEase.TravelTime(-3f, 10f) == 0f && BoxEase.TravelTime(float.NaN, 10f) == 0f,
                "at or past the line, or the distance not known: no travel time");
            Check(BoxEase.TravelCredit(10f, 2f) == 20f && BoxEase.TravelCredit(0f, 2f) == 0f && BoxEase.TravelCredit(-1f, 2f) == 0f
                  && BoxEase.TravelCredit(float.NaN, 2f) == 0f && BoxEase.TravelCredit(10f, 0f) == 0f,
                "travel credit = v_leader x T (10 m/s for 2 s: 20 m); standing, reversing, unknown speed or no T: 0");

            // ---- flowing leader 10 m/s, follower 20 m out at 10 m/s (T 2 s, travel 20 m): no ease
            RoomScan fl = T71Scan(20f, 10f), fl110 = T63Scan(true);
            fl.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            fl.FinishLookPast();
            fl110.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);   // no travel time set = 1.10.0
            fl110.FinishLookPast();
            Check(Math.Abs(fl.EaseTravelTime - 2f) < 1e-5f && fl.HasRoom && !fl.EaseShort && fl.EaseCandidates == 1 && Math.Abs(fl.EaseRoom - 23.5f) < 1e-3f
                  && Math.Abs(fl.EaseTravel - 20f) < 1e-3f && fl.EaseCredit == 1.5f,
                $"flowing leader 10 m/s 2 m past the box, credit 1.5 m, follower 20 m out: could stop at 2 + 1.5 + 20 = 23.5 m >= 5.2: no ease (room {fl.EaseRoom:0.0})");
            Check(fl110.EaseShort && Math.Abs(fl110.EaseRoom - 3.5f) < 1e-3f && fl110.EaseTravel == 0f,
                "the same leader without a travel time (1.10.0): 3.5 m < 5.2: eases (the live over-eager case)");
            // the live evidence: credit 20.4-25.2 m leaders now pass easily; a packed queue in front still counts (pred = at - occupied)
            RoomScan two = T71Scan(20f, 10f);
            two.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            two.AddSeen(8f, 4.2f, 1.5f, 8, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            two.FinishLookPast();
            Check(two.EaseCandidates == 2 && !two.EaseShort, "two flowing leaders, both no visible reason: both get the travel credit, no ease");

            // ---- leader braking (a finite stop point): ease / hold exactly as before (never a candidate, no travel credit)
            float bt = StopPoint.Travel(6f - 2f * StopPoint.GameStep * 3f, 6f - StopPoint.GameStep * 3f, 6f, 15f, StopPoint.GameStep, StopPoint.DefaultWalkingPace);
            RoomScan br = T71Scan(20f, 10f), br110 = T63Scan(true);
            br.AddSeen(2f, 4.2f, 1f, 7, 1, bt, VehicleTier.Tiers(false), default, 5f); br.FinishLookPast();
            br110.AddSeen(2f, 4.2f, 1f, 7, 1, bt, VehicleTier.Tiers(false), default, 5f); br110.FinishLookPast();
            Check(bt < StopPoint.CarriesOn && br.HasRoom == br110.HasRoom && br.Blocked == br110.Blocked && br.MinRoomPredicted == br110.MinRoomPredicted
                  && br.EaseShort == br110.EaseShort && br.EaseCandidates == 0 && br.EaseTravel == 0f,
                $"braking leader: judged as 1.10.0 (room {br.MinRoomPredicted:0.0} = {br110.MinRoomPredicted:0.0}, no candidate, no travel credit)");
            // a leader carrying on with a braking vehicle read beyond it: the reason binds, no travel credit (as before)
            RoomScan bq = T71Scan(20f, 10f), bq110 = T63Scan(true);
            bq.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            bq.AddSeen(12f, 4.2f, 1f, 8, 1, bt, VehicleTier.Tiers(false), default, 5f);
            bq.FinishLookPast();
            bq110.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            bq110.AddSeen(12f, 4.2f, 1f, 8, 1, bt, VehicleTier.Tiers(false), default, 5f);
            bq110.FinishLookPast();
            Check(bq.EaseReasoned == 1 && bq.HasRoom == bq110.HasRoom && bq.MinRoomPredicted == bq110.MinRoomPredicted && bq.EaseShort == bq110.EaseShort && !bq.EaseShort,
                "a braking vehicle read beyond the leader: a visible reason, judged as 1.10.0 (no travel credit)");

            // ---- standing queue past the box: hold as before
            RoomScan sq = T71Scan(20f, 10f), sq110 = T63Scan(true);
            sq.AddSeen(1f, 4.2f, 0f, 7, 1, 0f, VehicleTier.Tiers(false), default, 0f); sq.FinishLookPast();
            sq110.AddSeen(1f, 4.2f, 0f, 7, 1, 0f, VehicleTier.Tiers(false), default, 0f); sq110.FinishLookPast();
            Check(!sq.HasRoom && !sq110.HasRoom && sq.Blocked == sq110.Blocked && sq.MinRoomPredicted == sq110.MinRoomPredicted && sq.EaseCandidates == 0 && !sq.EaseShort,
                $"a standing car 1 m past the box: no room, held at the line exactly as before (room {sq.MinRoomPredicted:0.0})");
            // a leader carrying on with a standing queue read beyond it: a reason; held / judged as 1.10.0
            RoomScan sb = T71Scan(20f, 10f), sb110 = T63Scan(true);
            sb.AddSeen(1f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            sb.AddSeen(6f, 4.2f, 0f, 8, 1, 0f, VehicleTier.Tiers(false), default, 0f);
            sb.FinishLookPast();
            sb110.AddSeen(1f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            sb110.AddSeen(6f, 4.2f, 0f, 8, 1, 0f, VehicleTier.Tiers(false), default, 0f);
            sb110.FinishLookPast();
            Check(sb.HasRoom == sb110.HasRoom && sb.Blocked == sb110.Blocked && sb.MinRoomPredicted == sb110.MinRoomPredicted && sb.EaseShort == sb110.EaseShort,
                "a leader with a standing queue just beyond it: judged by the queue as 1.10.0 (no travel credit)");
            // a walking-pace leader is a reason (stands), never a candidate
            RoomScan wp = T71Scan(20f, 10f);
            float walk = StopPoint.Travel(1f, 1f, 1f, 15f, StopPoint.GameStep, StopPoint.DefaultWalkingPace);
            wp.AddSeen(2f, 4.2f, 0.5f, 7, 1, walk, VehicleTier.Tiers(false), default, 1f); wp.FinishLookPast();
            Check(walk < StopPoint.CarriesOn && wp.EaseCandidates == 0 && wp.EaseTravel == 0f, "a walking-pace leader stands: a reason, no travel credit");
            // a red stop line (fixed obstacle, no speed) ahead of the leader: a reason (no ease, no candidate travel used)
            RoomScan red = T71Scan(20f, 10f);
            red.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f);
            red.Add(40f, 0f, 0f, -1, 0);
            red.FinishLookPast();
            Check(red.HasRoom && !red.EaseShort && red.EaseReasoned == 1, "a red stop line beyond the leader: a reason, judged as before");

            // ---- slow leader 2 m/s with a short exit: still eases
            // follower 8 m out at 8 m/s (T 1 s): travel 2 m; leader 0.5 m past the box, credit 1 m: 3.5 m < 5.2
            RoomScan sl = T71Scan(8f, 8f);
            sl.AddSeen(0.5f, 4.2f, 1f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 2f); sl.FinishLookPast();
            Check(2f > StopPoint.DefaultWalkingPace && sl.HasRoom && sl.EaseShort && sl.EaseIndex == 7 && Math.Abs(sl.EaseTravel - 2f) < 1e-4f && Math.Abs(sl.EaseRoom - 3.5f) < 1e-4f,
                $"slow leader 2 m/s on a short exit: 0.5 + 1 + 2 = 3.5 m < 5.2: still eases (travel {sl.EaseTravel:0.0} m)");
            // the 4 s cap bites: a 2 m/s leader with a far, slow follower gets at most 8 m
            RoomScan cap = T71Scan(200f, 1f);
            cap.AddSeen(0.5f, 4.2f, 1f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 2f); cap.FinishLookPast();
            Check(cap.EaseTravelTime == 4f && Math.Abs(cap.EaseTravel - 8f) < 1e-4f && !cap.EaseShort, "T capped at 4 s: a 2 m/s leader gets 8 m at most");
            // the hysteresis need (JR-T-063 rule 3) still applies on top
            RoomScan hy = T63Scan(true, BoxEase.LiftMargin);
            hy.SetEaseTravel(4f, 8f);   // T 0.5 s
            hy.AddSeen(2f, 4.2f, 3f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 4f);   // 2 + 3 + 2 = 7 < 7.2
            hy.FinishLookPast();
            Check(hy.EaseShort && Math.Abs(hy.EaseRoom - 7f) < 1e-4f, "an easing car still needs the lift margin (7.0 < 7.2: keeps easing)");

            // ---- queued (followed through the box) leader: the same credit
            RoomScan fq = T71Scan(20f, 10f);
            fq.AddQueuedSeen(4.2f, -6f, StopPoint.CarriesOn, 5, 1, VehicleTier.Tiers(false), default, 2f, 10f);
            fq.FinishLookPast();
            Check(fq.HasRoom && !fq.EaseShort && Math.Abs(fq.EaseTravel - 20f) < 1e-3f, "a flowing vehicle followed through the box: the travel credit too (no ease)");

            // ---- 1.10.0 identity: no travel time, NaN / no speed, or the rule off
            RoomScan nt = T63Scan(true), ns = T71Scan(20f, 10f), off = T71Scan(20f, 10f, couldStop: false);
            nt.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default); nt.FinishLookPast();
            ns.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default); ns.FinishLookPast();   // old overload: speed NaN
            off.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 10f); off.FinishLookPast();
            Check(nt.EaseShort && ns.EaseShort && Math.Abs(ns.EaseRoom - 3.5f) < 1e-4f && ns.EaseTravel == 0f && !off.EaseShort && off.EaseTravelTime == 0f,
                "no travel time, an unknown speed, or the could-stop rule off: exactly 1.10.0");
            // randomised: travel credit only ever widens the could-stop room and never changes the 1.7.0 verdict
            var rng = new Random(71);
            int same = 0, never = 0, n = 400;
            for (int k = 0; k < n; k++)
            {
                RoomScan a = T63Scan(true), b = T71Scan((float)rng.NextDouble() * 60f, (float)rng.NextDouble() * 25f);
                int cars = 1 + rng.Next(4);
                float rear = (float)rng.NextDouble() * 4f;
                for (int i = 0; i < cars; i++)
                {
                    float v = (float)rng.NextDouble() * 15f;
                    float stop = rng.Next(4) == 0 ? (float)rng.NextDouble() * 6f : StopPoint.CarriesOn;
                    float cr = v * v / 10f;
                    a.AddSeen(rear, 4.2f, cr, 20 + i, 1, stop, VehicleTier.Tiers(false), default, v);
                    b.AddSeen(rear, 4.2f, cr, 20 + i, 1, stop, VehicleTier.Tiers(false), default, v);
                    rear += 4.2f + (float)rng.NextDouble() * 8f;
                }
                a.FinishLookPast(); b.FinishLookPast();
                if (a.HasRoom == b.HasRoom && a.Blocked == b.Blocked && a.MinRoomPredicted == b.MinRoomPredicted && a.Refusal == b.Refusal) same++;
                if (!(b.EaseShort && !a.EaseShort) && !(b.EaseRoom < a.EaseRoom)) never++;
            }
            Check(same == n && never == n, $"randomised {n}: 1.7.0 verdict unchanged ({same}), travel never adds an ease or shrinks the room ({never})");

            // ---- WhySlowed: the eased why shows credit + travel
            float packed = BoxEase.PackCredit(25.2f, 18f);
            BoxEase.UnpackCredit(packed, out float uc, out float ut);
            Check(packed < 0f && Math.Abs(uc - 25.2f) < 1e-4f && Math.Abs(ut - 18f) < 1e-4f, "PackCredit / UnpackCredit round trip (25.2 m + 18.0 m)");
            Check(WhyBook.ExtraText(WhyRule.JrBoxEased, packed).Contains("leader credit 25.2 m + travel 18.0 m"),
                "why extra: \"leader credit 25.2 m + travel 18.0 m\"");
            Check(BoxEase.PackCredit(1.5f, 0f) == 1.5f && WhyBook.ExtraText(WhyRule.JrBoxEased, BoxEase.PackCredit(1.5f, 0f)).Contains("leader braking credit 1.5 m")
                  && float.IsNaN(BoxEase.PackCredit(float.NaN, 5f)),
                "no travel: the 1.10.0 number and text (\"leader braking credit 1.5 m\"); NaN stays NaN");
            // through the why store's fixed-point (milli) at the display limits
            float big = BoxEase.PackCredit(500f, 500f);
            float viaStore = WhySlot.FromFixed(WhySlot.ToFixed(big, WhySlot.MilliScale), WhySlot.MilliScale);
            BoxEase.UnpackCredit(viaStore, out float bc, out float btv);
            Check(WhySlot.ToFixed(big, WhySlot.MilliScale) != WhySlot.NaNFixed && Math.Abs(bc - 107.2f) < 1e-3f && Math.Abs(btv - 199.9f) < 1e-3f
                  && WhyBook.ExtraText(WhyRule.JrBoxEased, BoxEase.PackCredit(0f, 3f)).Contains("leader credit 0.0 m + travel 3.0 m"),
                "display limits survive the why store: credit 107.2 m, travel 199.9 m; zero credit shown");
        }

        private static void JrT071RepoTests()
        {
            string root = RepoRoot();
            string yb = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRYellowBox.cs"));
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string zs = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            Check(yb.Contains("couldStop: true, easeDistance: wait, easeSpeed: currentSpeed);") && yb.Contains("couldStop: true, easeDistance: spotWait, easeSpeed: m_Speed);")
                  && System.Text.RegularExpressions.Regex.Matches(yb, @"couldStop: true, easeDistance:").Count == 3,
                "JR-T-071: the three box room tests pass the car's distance to its line and its speed");
            Check(wj.Contains("if (scan.CouldStop) scan.SetEaseTravel(easeDistance, easeSpeed);") && wj.Contains("m_BoxEaseTravel = scan.EaseTravel;"),
                "HasRoomPast: travel time only for could-stop tests; the binding candidate's travel kept for the why");
            Check(System.Text.RegularExpressions.Regex.Matches(zs, @"BoxEase\.TravelCredit\(").Count == 1 && zs.Contains("float travel = BoxEase.TravelCredit(speed, EaseTravelTime);"),
                "the travel credit is added in one place only (AddCandidate: reasons never get it)");
            Check(System.Text.RegularExpressions.Regex.Matches(yb, @"WhyNote\(WhyRule\.JrBoxEased, \w+, BoxEase\.PackCredit\(m_BoxEaseCredit, m_BoxEaseTravel\)\)").Count == 2,
                "both eased whys carry credit + travel");
        }
    }
}
