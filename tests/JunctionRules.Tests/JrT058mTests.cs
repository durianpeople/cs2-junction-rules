// JR-T-058m (1.6.8, main 26 Nov 2026, review F3 of JR-T-057: one rule, uniform): the building exit JOIN rooms
// (JRExitGiveWay: a vehicle leaving from a drive lane into the lane it joins, and from a lot / area lane onto the road at
// the join point) run in credit mode like the zebra rooms. A seen vehicle at or below the walking pace there now gets no
// braking-distance credit (StopPoint.ZebraCredit, the same StopPoint.Stands test as the zebra rooms); above it the credit
// is unchanged; walking pace 0 (off) = the 1.6.6 credit. Room margin: RoomScan.DefaultMargin (1 m). Scan coordinates:
// metres past the join point.
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>
        /// The join-room scan as HasRoomPast builds it (credit mode: freeNow false, so no look-past): one vehicle ahead on the
        /// join lane at <paramref name="rear"/> m past the join point, moving at <paramref name="speed"/> m/s with braking
        /// credit <paramref name="credit"/>. <paramref name="joinRoom"/> false = 1.6.6 / 1.6.7 (full credit).
        /// </summary>
        private static RoomScan T58mJoin(float ownLength, bool joinRoom, float walkingPace, float rear, float length, float speed, float credit)
        {
            RoomScan r = RoomScan.Begin(ownLength, RoomScan.DefaultMargin);
            r.WalkingPace = walkingPace;
            r.ZebraWalkingPace = joinRoom;   // the job: (zebraRoom || joinRoom) && !freeNow; the join rooms never pass freeNow
            float c = r.ZebraWalkingPace ? StopPoint.ZebraCredit(speed, credit, r.WalkingPace) : credit;
            r.Add(rear, length, c, 7, 1);
            return r;
        }

        private static void JrT058mJoinRoomTests()
        {
            float walk = StopPoint.DefaultWalkingPace;   // 5 km/h
            Check(Math.Abs(walk - 5f / 3.6f) < 1e-4f && RoomScan.DefaultMargin == 1f, "walking pace 5 km/h by default; room margin 1 m");

            // ======== site 1: drive-lane exit (JRExitGiveWay ~:230): a 4.2 m car (needs 5.2 m) joins behind a car 4.9 m past the join
            // crawling at 1 m/s (3.6 km/h, braking credit 0.4 m): 1.6.6 room 4.9 + 0.4 = 5.3 >= 5.2 GO; 1.6.8 credit 0: 4.9 < 5.2 WAIT
            RoomScan a166 = T58mJoin(4.2f, false, walk, 4.9f, 4.5f, 1.0f, 0.4f);
            RoomScan a168 = T58mJoin(4.2f, true, walk, 4.9f, 4.5f, 1.0f, 0.4f);
            Check(a166.HasRoom && !a168.HasRoom && !a168.LookPastOn,
                "drive-lane exit join room: a car 4.9 m past the join at 1 m/s: 1.6.6 GO (credit 0.4); 1.6.8 no credit: WAIT");
            // exactly at the walking pace: no credit either (Stands: at or below)
            RoomScan aAt = T58mJoin(4.2f, true, walk, 4.9f, 4.5f, walk, 0.5f);
            Check(!aAt.HasRoom, "drive-lane exit join room: a vehicle exactly at the walking pace gets no credit: WAIT");
            // above the walking pace (2 m/s = 7.2 km/h, credit 0.9 m): unchanged, GO in both versions
            RoomScan aFast166 = T58mJoin(4.2f, false, walk, 4.9f, 4.5f, 2.0f, 0.9f);
            RoomScan aFast168 = T58mJoin(4.2f, true, walk, 4.9f, 4.5f, 2.0f, 0.9f);
            Check(aFast166.HasRoom && aFast168.HasRoom, "drive-lane exit join room: above the walking pace the credit is unchanged: GO");
            // walking pace 0 (off): the 1.6.6 credit, GO
            RoomScan aOff = T58mJoin(4.2f, true, 0f, 4.9f, 4.5f, 1.0f, 0.4f);
            Check(aOff.HasRoom, "drive-lane exit join room: walking pace 0 (off) keeps the 1.6.6 credit: GO");
            // a standing vehicle has no credit in any version (unchanged)
            RoomScan aStand166 = T58mJoin(4.2f, false, walk, 4.9f, 4.5f, 0f, 0f), aStand168 = T58mJoin(4.2f, true, walk, 4.9f, 4.5f, 0f, 0f);
            Check(!aStand166.HasRoom && !aStand168.HasRoom, "drive-lane exit join room: a standing vehicle: WAIT in both versions (unchanged)");

            // ======== site 2: lot / area lane onto the road at the join point (JRExitGiveWay ~:1393): an 8 m van (needs 9 m) joins
            // behind a car 8.6 m past the join crawling at 1.2 m/s (4.3 km/h, credit 0.6 m): 1.6.6 8.6 + 0.6 = 9.2 GO; 1.6.8 WAIT
            RoomScan b166 = T58mJoin(8f, false, walk, 8.6f, 4.5f, 1.2f, 0.6f);
            RoomScan b168 = T58mJoin(8f, true, walk, 8.6f, 4.5f, 1.2f, 0.6f);
            Check(b166.HasRoom && !b168.HasRoom,
                "road join room: an 8 m van, a car 8.6 m past the join at 1.2 m/s: 1.6.6 GO (credit 0.6); 1.6.8 no credit: WAIT");
            RoomScan bFast = T58mJoin(8f, true, walk, 8.6f, 4.5f, 1.6f, 0.6f);   // 5.8 km/h: above the pace
            Check(bFast.HasRoom, "road join room: 1.6 m/s (above the walking pace): credit unchanged: GO");
            RoomScan bOff = T58mJoin(8f, true, 0f, 8.6f, 4.5f, 1.2f, 0.6f);
            Check(bOff.HasRoom, "road join room: walking pace 0 (off) keeps the 1.6.6 credit: GO");
            // a raised walking pace setting (10 km/h) widens the no-credit band: 2 m/s (7.2 km/h) now gets none
            RoomScan b10 = T58mJoin(8f, true, 10f / 3.6f, 8.6f, 4.5f, 2.0f, 0.8f);
            RoomScan b10Off = T58mJoin(8f, false, 10f / 3.6f, 8.6f, 4.5f, 2.0f, 0.8f);
            Check(!b10.HasRoom && b10Off.HasRoom, "road join room: walking pace 10 km/h: 7.2 km/h gets no credit (WAIT); 1.6.6 GO");
            // plenty of room: never changed (the credit only matters at the margin)
            RoomScan bFar = T58mJoin(8f, true, walk, 20f, 4.5f, 1.0f, 0.4f);
            Check(bFar.HasRoom, "road join room: a crawling car 20 m past the join: GO (room without credit)");
        }

        private static void JrT058mRepoTests()
        {
            string root = RepoRoot();
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string eg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            int Count(string s, string x) { int n = 0, i = 0; while ((i = s.IndexOf(x, i, StringComparison.Ordinal)) >= 0) { n++; i += x.Length; } return n; }
            Check(wj.Contains("bool zebraRoom = false, bool joinRoom = false, bool couldStop = false,") && wj.Contains("scan.ZebraWalkingPace = (zebraRoom || joinRoom) && !freeNow;"),
                "HasRoomPast: joinRoom applies the walking-pace credit rule in credit mode (as zebraRoom)");
            Check(Count(eg, "joinRoom: true") == 2 && Count(wj, "joinRoom: true") == 0, "the two exit join rooms (drive lane, road join) pass joinRoom: true; nothing else");
            int j1 = eg.IndexOf("roomJoin = HasRoomPast(lane, 1f, inverse, length, -1f, Entity.Null,", StringComparison.Ordinal);
            int j2 = eg.IndexOf("roomJoin = HasRoomPast(road, t, false, roadCurve.m_Length, -1f, Entity.Null,", StringComparison.Ordinal);
            Check(j1 > 0 && j2 > 0 && eg.Substring(j1, eg.IndexOf(';', j1) - j1).Contains("joinRoom: true") && eg.Substring(j2, eg.IndexOf(';', j2) - j2).Contains("joinRoom: true"),
                "joinRoom: true sits on the drive-lane join room (~:230) and the road join room (~:1393)");
            // the band room test (proved, free-now) is not a credit-mode room: no joinRoom there
            int band = eg.IndexOf("bool room = HasRoomPast(road, b1, false, length, t, joined,", StringComparison.Ordinal);
            Check(band > 0 && !eg.Substring(band, eg.IndexOf(';', band) - band).Contains("joinRoom"), "the band room test (free-now, proved) passes no joinRoom");
        }
    }
}
