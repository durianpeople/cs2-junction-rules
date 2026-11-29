// JR-T-080 (part of 1.11.4): no dashed lane line inside a zipper merge taper. The marking hide of the yellow boxes
// (Core/MarkingLedger.cs, Paint/MarkingHider.cs) gets a second owner (zipper merges); the lines to hide are picked by
// geometry (Zipper/Core/ZipDivider.cs).
using System;
using System.Collections.Generic;
using JunctionRules.Core;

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

            // Forget drops every owner
            {
                var w = new FakeMarkWorld(1);
                var l = new MarkingLedger<int>();
                l.Sync(w, MarkingOwner.Zipper, Lanes((1, Rs(0.0, 1.0))), new List<int>());
                l.Forget();
                Check(!l.HasOwner(MarkingOwner.Zipper) && l.IsEmpty, "Forget drops the owners");
            }
        }
    }
}
