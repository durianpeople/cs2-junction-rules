// JR-T-080 (part of 1.11.4): no dashed lane line inside a zipper merge taper. The marking hide of the yellow boxes
// (Core/MarkingLedger.cs, Paint/MarkingHider.cs) gets a second owner (zipper merges); the lines to hide are picked by
// geometry (Zipper/Core/ZipDivider.cs).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Core;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static List<MarkingMask.Range> Rs(params double[] mm)
        {
            var l = new List<MarkingMask.Range>();
            for (int i = 0; i + 1 < mm.Length; i += 2) l.Add(new MarkingMask.Range(mm[i], mm[i + 1]));
            return l;
        }

        private static Dictionary<int, List<MarkingMask.Range>> Lanes(params (int Lane, List<MarkingMask.Range> R)[] l)
        {
            var d = new Dictionary<int, List<MarkingMask.Range>>();
            foreach (var x in l) d[x.Lane] = x.R;
            return d;
        }

        private static void JrT080LedgerTests()
        {
            // union of ranges
            {
                var u = MarkingMask.Union(new List<IList<MarkingMask.Range>> { Rs(0.5, 0.8, 0.0, 0.2), Rs(0.1, 0.3, 0.9, 1.0), Rs(0.8, 0.85) });
                Check(MarkingMask.SameRanges(u, Rs(0.0, 0.3, 0.5, 0.85, 0.9, 1.0)), "union: sorted, overlapping and touching ranges merged: " + string.Join(" ", u));
                Check(MarkingMask.Union(new List<IList<MarkingMask.Range>> { Rs(), null }).Count == 0, "union of nothing is empty");
            }

            // box + zipper on one lane, then remove the box: the zipper's cut stays (and the other way round)
            {
                var w = new FakeMarkWorld(1, 2, 3, 10);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4)), (2, Rs(0.2, 0.6))), new List<int> { 10 });
                l.Sync(w, MarkingOwner.Zipper, Lanes((1, Rs(0.3, 1.0)), (3, Rs(0.0, 1.0))), new List<int>());
                Check(MarkingMask.SameRanges(w.Cuts[1], Rs(0.0, 1.0)) && MarkingMask.SameRanges(w.Cuts[2], Rs(0.2, 0.6)) && MarkingMask.SameRanges(w.Cuts[3], Rs(0.0, 1.0)) && w.Hidden.Contains(10),
                    "box + zipper: the shared lane carries the union, the others their own owner's cut");
                w.Rerenders.Clear();
                int failed = l.ClearOwner(w, MarkingOwner.Box, out Exception first);
                Check(failed == 0 && first == null, "clear box owner: no failure");
                Check(MarkingMask.SameRanges(w.Cuts[1], Rs(0.3, 1.0)) && !w.HasCut(2) && MarkingMask.SameRanges(w.Cuts[3], Rs(0.0, 1.0)) && !w.Hidden.Contains(10),
                    "box removed: the shared lane keeps the zipper's range, the box-only lane / object come back, the zipper-only lane stays cut");
                Check(w.Rerenders.Contains(1) && w.Rerenders.Contains(2) && w.Rerenders.Contains(10) && !w.Rerenders.Contains(3), "box removed: changed entities re-rendered, the untouched zipper lane not");
                Check(!l.HasOwner(MarkingOwner.Box) && l.HasOwner(MarkingOwner.Zipper) && l.LaneCount == 2, "box removed: the zipper owner is kept");

                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                l.ClearOwner(w, MarkingOwner.Zipper, out _);
                Check(MarkingMask.SameRanges(w.Cuts[1], Rs(0.0, 0.4)) && !w.HasCut(3) && l.LaneCount == 1, "zipper removed: the box's cut on the shared lane stays, the zipper-only lane comes back");
                l.ClearOwner(w, MarkingOwner.Box, out _);
                Check(w.Cuts.Count == 0 && w.Hidden.Count == 0 && l.IsEmpty, "last owner removed = everything back (Clear)");
            }

            // a zipper update does not touch the box's lanes; the box's update does not touch the zipper's
            {
                var w = new FakeMarkWorld(1, 2, 3);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                l.Sync(w, MarkingOwner.Zipper, Lanes((2, Rs(0.0, 1.0))), new List<int>());
                w.Rerenders.Clear();
                l.Sync(w, MarkingOwner.Zipper, Lanes((3, Rs(0.0, 1.0))), new List<int>());
                Check(w.HasCut(1) && !w.HasCut(2) && w.HasCut(3) && !w.Rerenders.Contains(1), "zipper moved: box lane untouched");
                l.Sync(w, MarkingOwner.Box, Lanes(), new List<int>());
                Check(!w.HasCut(1) && w.HasCut(3), "box emptied: zipper lane kept");
            }

            // save: both owners stripped and restored; clear owner while stripped puts back only the rest
            {
                var w = new FakeMarkWorld(1, 2);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                l.Sync(w, MarkingOwner.Zipper, Lanes((2, Rs(0.0, 1.0))), new List<int>());
                MarkingStripResult r = l.StripForSave(w);
                Check(r.Clean && r.Lanes == 2 && w.Cuts.Count == 0, "strip for save: both owners' cuts off");
                l.Tick(w);
                Check(w.HasCut(1) && w.HasCut(2), "next frame: both back");
                l.StripForSave(w);
                l.ClearOwner(w, MarkingOwner.Zipper, out _);
                Check(w.HasCut(1) && !w.HasCut(2) && !l.Stripped && w.Rerenders.Contains(2), "zipper cleared during a save: box restored, zipper lane drawn whole and re-rendered");
            }

            // review fix: another owner's sync never writes a cut onto a lane the first owner still lists but that is gone
            {
                var w = new FakeMarkWorld(1, 2, 3);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                l.Sync(w, MarkingOwner.Zipper, Lanes((2, Rs(0.0, 1.0))), new List<int>());
                w.Live.Remove(2); w.Cuts.Remove(2);   // road edit: the zipper's marking lane is destroyed before the zipper re-syncs
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.5)), (3, Rs(0.0, 0.2))), new List<int>());
                Check(!w.Cuts.ContainsKey(2) && MarkingMask.SameRanges(w.Cuts[1], Rs(0.0, 0.5)) && w.HasCut(3), "box sync after the zipper's lane died: nothing written to the dead lane");
                l.Sync(w, MarkingOwner.Zipper, Lanes((3, Rs(0.0, 1.0))), new List<int>());
                Check(MarkingMask.SameRanges(w.Cuts[3], Rs(0.0, 1.0)), "zipper re-syncs afterwards: union on the new lane");
            }

            // review fix: a lane that became someone else's while stripped is not overwritten by the other owner's sync
            {
                var w = new FakeMarkWorld(1, 2);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                l.Sync(w, MarkingOwner.Zipper, Lanes((2, Rs(0.0, 1.0))), new List<int>());
                l.StripForSave(w);
                var foreign = Rs(0.7, 0.9);
                w.Cuts[2] = foreign;   // the game / a tool put its own cut on the lane meanwhile
                l.Sync(w, MarkingOwner.Box, Lanes((1, Rs(0.0, 0.4))), new List<int>());
                Check(MarkingMask.SameRanges(w.Cuts[2], foreign) && MarkingMask.SameRanges(w.Cuts[1], Rs(0.0, 0.4)), "foreign cut on a stripped zipper lane stays untouched by the box's sync");
            }

            // Forget drops every owner
            {
                var w = new FakeMarkWorld(1);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Zipper, Lanes((1, Rs(0.0, 1.0))), new List<int>());
                l.Forget();
                Check(!l.HasOwner(MarkingOwner.Zipper) && l.IsEmpty, "Forget drops the owners");
            }
        }

        /// <summary>A straight plan line as a Bezier (y = 0).</summary>
        private static MarkingMask.Curve DLine(double x0, double z0, double x1, double z1)
        {
            var a = new V3(x0, 0, z0); var d = new V3(x1, 0, z1);
            var b = new V3(x0 + (x1 - x0) / 3, 0, z0 + (z1 - z0) / 3); var c = new V3(x0 + 2 * (x1 - x0) / 3, 0, z0 + 2 * (z1 - z0) / 3);
            return new MarkingMask.Curve(a, b, c, d);
        }

        private static ZipDivider.Lane Src(MarkingMask.Curve c, long g) => new ZipDivider.Lane(c, true, g);
        private static ZipDivider.Lane Other(MarkingMask.Curve c) => new ZipDivider.Lane(c, false, -1);

        private static double Covered(List<MarkingMask.Range> r)
        {
            double s = 0;
            foreach (var x in r) s += x.Max - x.Min;
            return s;
        }

        private static void JrT080DividerTests()
        {
            // 2-lane taper (owner shot): the left lane tapers into the right one over 40 m; the divider runs between them
            {
                var lanes = new List<ZipDivider.Lane> { Src(DLine(0, 1.75, 40, -1.75), 1), Src(DLine(0, -1.75, 40, -1.75), 2) };
                var divider = DLine(0, 0, 40, -1.75);
                var r = ZipDivider.Ranges(divider, lanes);
                Check(r.Count == 1 && r[0].Min == 0 && r[0].Max == 1.0, "2-lane taper: the whole divider between the merging lanes is hidden: " + string.Join(" ", r));
                Check(ZipDivider.Ranges(DLine(0, 3.5, 40, 0), lanes).Count == 0, "2-lane taper: the tapering outer edge line is kept");
                Check(ZipDivider.Ranges(DLine(0, -3.5, 40, -3.5), lanes).Count == 0, "2-lane taper: the straight kerb-side edge line is kept");
            }

            // 3-lane merge into one: both dividers are hidden
            {
                var lanes = new List<ZipDivider.Lane> { Src(DLine(0, 3.5, 60, 0), 1), Src(DLine(0, 0, 60, 0), 2), Src(DLine(0, -3.5, 60, 0), 3) };
                var d1 = ZipDivider.Ranges(DLine(0, 1.75, 60, 0), lanes);
                var d2 = ZipDivider.Ranges(DLine(0, -1.75, 60, 0), lanes);
                Check(Covered(d1) > 0.95 && Covered(d2) > 0.95, $"3-lane merge: both dividers hidden ({Covered(d1):0.00}, {Covered(d2):0.00})");
                Check(ZipDivider.Ranges(DLine(0, 5.25, 60, 1.75), lanes).Count == 0 && ZipDivider.Ranges(DLine(0, -5.25, 60, -1.75), lanes).Count == 0, "3-lane merge: both edge lines kept");
            }

            // a lane that does not take part: the line between it and a zipper source is kept
            {
                var lanes = new List<ZipDivider.Lane>
                {
                    Src(DLine(0, 1.75, 40, 0), 1), Src(DLine(0, -1.75, 40, 0), 2), Other(DLine(0, -5.25, 40, -5.25)),
                };
                Check(Covered(ZipDivider.Ranges(DLine(0, 0, 40, 0), lanes)) > 0.95, "neighbour: the divider between the two sources hidden");
                Check(ZipDivider.Ranges(DLine(0, -3.5, 40, -3.5), lanes).Count == 0, "neighbour: the line between a source and the non-zipper lane kept");
                // a non-zipper lane BETWEEN two sources keeps both lines
                var mid = new List<ZipDivider.Lane> { Src(DLine(0, 3.5, 40, 3.5), 1), Other(DLine(0, 0, 40, 0)), Src(DLine(0, -3.5, 40, -3.5), 2) };
                Check(ZipDivider.Ranges(DLine(0, 1.75, 40, 1.75), mid).Count == 0 && ZipDivider.Ranges(DLine(0, -1.75, 40, -1.75), mid).Count == 0, "a non-zipper lane between two sources: both its lines kept");
            }

            // centre line: an oncoming lane on the other side keeps it
            {
                var lanes = new List<ZipDivider.Lane>
                {
                    Src(DLine(0, -1.75, 40, -1.75), 1), Src(DLine(0, -5.25, 40, -1.75), 2), Other(DLine(40, 1.75, 0, 1.75)),
                };
                Check(ZipDivider.Ranges(DLine(0, 0, 40, 0), lanes).Count == 0, "centre line next to oncoming traffic kept");
                Check(Covered(ZipDivider.Ranges(DLine(0, -3.5, 40, -1.75), lanes)) > 0.95, "...while the divider of the merge is hidden");
            }

            // two node lanes from the SAME source lane end (fan-out) are not a merge between them
            {
                var lanes = new List<ZipDivider.Lane> { Src(DLine(0, 1.75, 40, 1.75), 7), Src(DLine(0, -1.75, 40, -1.75), 7) };
                Check(ZipDivider.Ranges(DLine(0, 0, 40, 0), lanes).Count == 0, "same source lane end on both sides: kept");
            }

            // a crossing lane (a turn across the node) does not break the hide
            {
                var lanes = new List<ZipDivider.Lane>
                {
                    Src(DLine(0, 1.75, 40, 0), 1), Src(DLine(0, -1.75, 40, 0), 2), Other(DLine(20, -10, 20, 10)),
                };
                Check(Covered(ZipDivider.Ranges(DLine(0, 0, 40, 0), lanes)) > 0.95, "a crossing turn lane is not alongside: divider still hidden");
            }

            // only where the merging lanes run alongside: a marking running on past their end keeps that part
            {
                var lanes = new List<ZipDivider.Lane> { Src(DLine(0, 1.75, 40, 1.75), 1), Src(DLine(0, -1.75, 40, -1.75), 2) };
                var r = ZipDivider.Ranges(DLine(0, 0, 80, 0), lanes);
                Check(r.Count == 1 && r[0].Min == 0 && Math.Abs(r[0].Max - 0.5) < 0.02, "marking longer than the lanes: only the part alongside hidden: " + string.Join(" ", r));
            }

            // lanes too far apart (a wide median between): nothing hidden
            {
                var lanes = new List<ZipDivider.Lane> { Src(DLine(0, 5, 40, 5), 1), Src(DLine(0, -5, 40, -5), 2) };
                Check(ZipDivider.Ranges(DLine(0, 0, 40, 0), lanes).Count == 0, "sources more than MaxOffset away: nothing hidden");
            }

            // curved taper (S-bend in plan, as in the owner's shot): still hidden all along
            {
                var a = new MarkingMask.Curve(new V3(0, 0, 1.75), new V3(15, 0, 1.75), new V3(25, 0, -1.75), new V3(40, 0, -1.75));
                var b = DLine(0, -1.75, 40, -1.75);
                var d = new MarkingMask.Curve(new V3(0, 0, 0), new V3(15, 0, 0), new V3(25, 0, -1.75), new V3(40, 0, -1.75));
                var r = ZipDivider.Ranges(d, new List<ZipDivider.Lane> { Src(a, 1), Src(b, 2) });
                Check(Covered(r) > 0.95, "S-curve taper: divider hidden: " + string.Join(" ", r));
            }
        }

        private static void JrT080RepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string src = Path.Combine(root, "JunctionRules");
            string sys = StripComments(File.ReadAllText(Path.Combine(src, "Zipper", "ZipperMarkingSystem.cs")));
            var writes = new Regex(@"\b(AddComponent|RemoveComponent|AddBuffer|SetComponentData|SetBuffer|CreateEntity|DestroyEntity|EntityCommandBuffer|GetBuffer<[^>]+>\([^)]*\bfalse\b)");
            Check(!writes.IsMatch(sys), "zipper marking system writes no entity (the hider writes the render-side cut)");
            Check(sys.Contains("PaintControl.RequestZipperMarkings(") && Regex.IsMatch(sys, @"ZipperOptions\.On && Mod\.Settings != null && Mod\.Settings\.ZipperHideMergeLine"), "goes through the shared hider; only while the zipper switch and the setting are on");
            Check(sys.Contains("ZipperStore.Changed += OnStoreChanged") && sys.Contains("ComponentType.ReadOnly<Updated>()") && sys.Contains("kRecheckFrames"), "updates on link change, zipper node edit and a slow recheck");
            Check(sys.Contains("em.GetBuffer<SubLane>(node, true)") && !sys.Contains("GetBuffer<SubLane>(edge"), "only the zipper node's own lanes (never the road segments)");
            Check(sys.Contains("ZipDivider.Ranges("), "selection by geometry (Zipper/Core/ZipDivider.cs)");
            string reg = StripComments(File.ReadAllText(Path.Combine(src, "Zipper", "ZipperRegistration.cs")));
            Check(reg.Contains("updateSystem.UpdateAt<ZipperMarkingSystem>(SystemUpdatePhase.PreCulling);"), "registered with the zipper module");
            string hider = StripComments(File.ReadAllText(Path.Combine(src, "Paint", "MarkingHider.cs")));
            Check(Regex.IsMatch(hider, @"private void RunZipper[\s\S]*?IsMarkingLane\(em, lane\)[\s\S]*?em\.HasBuffer<CutRange>\(lane\)\) \{ foreignLanes\+\+; continue; \}[\s\S]*?m_Ledger\.Sync\(w, MarkingOwner\.Zipper,"), "zipper owner: same marking-lane filter and foreign rule, own ledger owner");
            string paint = StripComments(File.ReadAllText(Path.Combine(src, "Paint", "YellowBoxPaintSystem.cs")));
            Check(Regex.IsMatch(paint, @"internal static bool RequestZipperMarkings[\s\S]*?s\.m_Hider\.RequestZipperClear\(\)[\s\S]*?s\.m_Hider\.RequestZipper\(lanes\)"), "paint system hands the zipper request to the one hider (one save strip for both owners)");
            string set = StripComments(File.ReadAllText(Path.Combine(src, "Settings", "JunctionRulesSettings.cs")));
            Check(Regex.IsMatch(set, @"\[SettingsUISection\(kSection, kZipperGroup\)\]\s*public bool ZipperHideMergeLine \{ get; set; \} = true;") && set.Contains("ZipperHideMergeLine = true;") && set.Contains("\"Hide the lane line in zipper merges\""),
                "\"Hide the lane line in zipper merges\" in the Zipper section, default on, reset to on");
        }
    }
}
