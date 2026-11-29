using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    // JR-T-069 (1.11.0): zipper merge arrow markings. Placement math (Zipper/Core/MergeArrowLayout.cs) and the
    // render-only guarantees of the arrow system (Zipper/ZipperArrowSystem.cs).
    internal static partial class Program
    {
        private static bool ANear(float a, float b, float tol = 0.01f) => Math.Abs(a - b) <= tol;

        private static List<ArrowSpot> Lay(float planFrom, params ArrowSource[] sources)
        {
            var spots = new List<ArrowSpot>();
            MergeArrowLayout.Layout(sources, planFrom, spots);
            return spots;
        }

        private static List<float> At(List<ArrowSpot> spots, int source) => spots.Where(s => s.Source == source).Select(s => s.Distance).OrderBy(d => d).ToList();

        private static float MinCross(List<ArrowSpot> spots, int a, int b)
        {
            float g = float.PositiveInfinity;
            foreach (float x in At(spots, a)) foreach (float y in At(spots, b)) g = Math.Min(g, Math.Abs(x - y));
            return g;
        }

        private static float Mod(float x, float m) => ((x % m) + m) % m;

        private static void MergeArrowTests()
        {
            const float P = MergeArrowLayout.Period;

            // --- constants
            Check(P == 25f && MergeArrowLayout.EndOffset == 10f && MergeArrowLayout.Stagger == 12.5f, "period 25 m, end offset 10 m, stagger half a period");
            Check(MergeArrowLayout.ArrowLength == 6f && MergeArrowLayout.ArrowMargin == 1f && MergeArrowLayout.MinFit == 8f, "arrow 6 m (stock mesh) + 1 m margin each end = 8 m to fit");
            Check(MergeArrowLayout.MinStagger >= 5f && MergeArrowLayout.InLineTolerance == 0.5f, "min stagger >= 5 m; in line below 0.5 m");

            // --- count per stretch
            Check(MergeArrowLayout.CountFor(7.99f) == 0 && MergeArrowLayout.CountFor(8f) == 1 && MergeArrowLayout.CountFor(24.9f) == 1
                && MergeArrowLayout.CountFor(25f) == 1 && MergeArrowLayout.CountFor(50f) == 2 && MergeArrowLayout.CountFor(140f) == 5, "n = 0 below 8 m, else max(1, floor(L / 25))");

            // --- lateral offset: + = right of the direction of travel; mirrored geometry gives the mirrored sign
            var o = new P3(0, 0, 0);
            Check(ANear(MergeArrowLayout.Lateral(new P3(1, 0, 0), o, new P3(0, 0, 1)), 1f), "lateral: +x of a +z target is right (+)");
            Check(ANear(MergeArrowLayout.Lateral(new P3(-1, 0, 0), o, new P3(0, 0, 1)), -1f), "lateral: mirrored point is left (-)");
            Check(ANear(MergeArrowLayout.Lateral(new P3(1, 0, 0), o, new P3(0, 0, -1)), -1f), "lateral: same point, opposite travel direction is left");
            Check(ANear(MergeArrowLayout.Lateral(new P3(1, 7, 5), o, new P3(0, 3, 4)), 1f), "lateral ignores height and distance along");
            // nit 4: side and in-line test at the merge point. A lane that starts 4 m left of the target line on a bend but
            // crosses to 1.75 m right of it before it meets the other sources merges from the right.
            var mTgt = new P3(0, 0, 0); var mDir = new P3(0, 0, 1);
            var swing = new Bez3(new P3(-4, 0, -40), new P3(-4, 0, -25), new P3(1.75f, 0, -15), new P3(1.75f, 0, -10));
            float atA = MergeArrowLayout.Lateral(swing.A, mTgt, mDir), atMerge = MergeArrowLayout.LateralAtMerge(swing, 1f, mTgt, mDir);
            Check(atA < -3.9f && ANear(atMerge, 1.75f), "nit 4: lateral taken at the merge point (+1.75 m), not at bezier.a (-4 m)");
            ArrowCurve[] cm = MergeArrowLayout.Curves(new[] { atMerge, -1.75f });
            Check(cm[0] == ArrowCurve.Left && cm[1] == ArrowCurve.Right, "nit 4: the swinging lane curves left (from its merge-point side)");
            var inl = new Bez3(new P3(-3.5f, 0, -40), new P3(-3.5f, 0, -30), new P3(0.2f, 0, -20), new P3(0.2f, 0, -10));
            ArrowCurve[] ci = MergeArrowLayout.Curves(new[] { MergeArrowLayout.LateralAtMerge(inl, 1f, mTgt, mDir), 3.5f });
            Check(ci[0] == ArrowCurve.Right, "nit 4: in-line test at the merge point (0.2 m there, -3.5 m at bezier.a): toward the other lane");
            Check(ANear(MergeArrowLayout.LateralAtMerge(swing, 2f, mTgt, mDir), atMerge) && ANear(MergeArrowLayout.LateralAtMerge(swing, -1f, mTgt, mDir), atA)
                && ANear(MergeArrowLayout.LateralAtMerge(swing, float.NaN, mTgt, mDir), MergeArrowLayout.Lateral(swing.Point(0.5f), mTgt, mDir)), "nit 4: merge offset clamped 0..1, NaN = middle");

            // --- direction (pure geometry: the same rule for left- and right-hand traffic)
            ArrowCurve[] c = MergeArrowLayout.Curves(new[] { -1.75f, 1.75f });
            Check(c[0] == ArrowCurve.Right && c[1] == ArrowCurve.Left, "left of the target curves right; right of it curves left");
            c = MergeArrowLayout.Curves(new[] { 0.2f, 3.5f });
            Check(c[0] == ArrowCurve.Right && c[1] == ArrowCurve.Left, "in line (0.2 m) with the other lane to the right: curves right");
            c = MergeArrowLayout.Curves(new[] { -3.5f, -0.4f });
            Check(c[0] == ArrowCurve.Right && c[1] == ArrowCurve.Left, "in line (-0.4 m) with the other lane to the left: curves left");
            c = MergeArrowLayout.Curves(new[] { 0.6f, -3f });
            Check(c[0] == ArrowCurve.Left, "0.6 m right is not in line: curves left");
            // mirroring: a left-hand-traffic lane drop is the mirror of a right-hand one, and so are its arrows
            ArrowCurve[] rht = MergeArrowLayout.Curves(new[] { 0f, -3.5f, 2f });
            ArrowCurve[] lht = MergeArrowLayout.Curves(new[] { 0f, 3.5f, -2f });
            bool mirrored = true;
            for (int i = 0; i < 3; i++) mirrored &= rht[i] != lht[i];
            Check(mirrored, "mirrored geometry gives mirrored arrows (left/right-hand traffic)");

            // --- period, stagger, zone bounds (two long lanes)
            var two = Lay(150f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 0f, 200f));
            List<float> a = At(two, 0), b = At(two, 1);
            Check(a.Count == 5 && b.Count == 5, $"140 m usable stretch: 5 arrows per lane (got {a.Count}, {b.Count})");
            bool period = true;
            for (int i = 1; i < a.Count; i++) period &= ANear(a[i] - a[i - 1], P);
            for (int i = 1; i < b.Count; i++) period &= ANear(b[i] - b[i - 1], P);
            Check(period, "arrows every 25 m along each lane");
            Check(ANear(Mod(b[0] - a[0], P), P / 2f), "neighbouring lanes are half a period apart");
            Check(ANear(a[0], MergeArrowLayout.FirstCentre), "the first arrow of the leftmost lane sits right at the zone start (14 m)");
            bool zone = two.All(s => s.Distance - 4f >= 10f - 1e-3f && s.Distance + 4f <= 150f + 1e-3f);
            Check(zone, "every arrow (with its margins) inside [10 m, plan-from]");
            Check(two.Where(s => s.Source == 0).All(s => s.Curve == ArrowCurve.Right) && two.Where(s => s.Source == 1).All(s => s.Curve == ArrowCurve.Left), "each lane's arrows curve toward the other lane");
            var shortZone = Lay(60f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 0f, 200f));
            Check(shortZone.All(s => s.Distance + 4f <= 60f + 1e-3f) && shortZone.Count > 0, "plan-from bounds the zone");

            // --- JR-T-084: a connection's own arrow interval (period) and zone length (look-up distance)
            var two40 = new List<ArrowSpot>();
            var longPair = new[] { new ArrowSource(-1.75f).Add(0, 0f, 300f), new ArrowSource(1.75f).Add(0, 0f, 300f) };
            MergeArrowLayout.Layout(longPair, 150f, 40f, two40);
            List<float> a40 = At(two40, 0), b40 = At(two40, 1);
            bool every40 = a40.Count >= 2 && b40.Count >= 2;
            for (int i = 1; i < a40.Count; i++) every40 &= ANear(a40[i] - a40[i - 1], 40f);
            for (int i = 1; i < b40.Count; i++) every40 &= ANear(b40[i] - b40[i - 1], 40f);
            Check(every40, $"interval 40 m: arrows every 40 m along each lane ({string.Join(", ", a40)} / {string.Join(", ", b40)})");
            Check(ANear(Mod(b40[0] - a40[0], 40f), 20f), "interval 40 m: the lanes' stagger is half of 40 m");
            Check(a40.Count == 3 && b40.Count == 3 && ANear(a40[0], MergeArrowLayout.FirstCentre), $"interval 40 m: 140 m zone -> floor(140 / 40) = 3 arrows per lane (got {a40.Count}, {b40.Count})");
            var two10 = new List<ArrowSpot>();
            MergeArrowLayout.Layout(longPair, 150f, 10f, two10);
            List<float> a10 = At(two10, 0);
            Check(a10.Count == 14 && ANear(a10[1] - a10[0], 10f) && MinCross(two10, 0, 1) >= 5f - 1e-3f, $"interval 10 m: 14 arrows per lane, lanes 5 m apart (got {a10.Count})");
            var three30 = new List<ArrowSpot>();
            MergeArrowLayout.Layout(new[] { new ArrowSource(3.5f).Add(0, 0f, 300f), new ArrowSource(-3.5f).Add(0, 0f, 300f), new ArrowSource(0f).Add(0, 0f, 300f) }, 150f, 30f, three30);
            Check(ANear(Mod(At(three30, 2)[0] - At(three30, 1)[0], 30f), 10f) && ANear(Mod(At(three30, 0)[0] - At(three30, 2)[0], 30f), 10f), "interval 30 m, three lanes: grids 30 / 3 = 10 m apart");
            Check(MergeArrowLayout.CountFor(80f, 40f) == 2 && MergeArrowLayout.CountFor(39f, 40f) == 1 && MergeArrowLayout.CountFor(7f, 40f) == 0 && ANear(MergeArrowLayout.Phase(1, 2, 40f), 20f), "interval 40 m: count and phase use the connection's period");
            var zone250 = new List<ArrowSpot>();
            MergeArrowLayout.Layout(longPair, 250f, 25f, zone250);
            Check(zone250.Max(x => x.Distance) + 4f <= 250f + 1e-3f && zone250.Max(x => x.Distance) > 200f, "look-up 250 m: arrows reach back to (not past) 250 m");
            var dflt = new List<ArrowSpot>();
            MergeArrowLayout.Layout(longPair, 150f, MergeArrowLayout.Period, dflt);
            var old = Lay(150f, longPair);
            Check(dflt.Count == old.Count && dflt.Zip(old, (x, y) => x.Source == y.Source && ANear(x.Distance, y.Distance)).All(t => t), "interval 25 m = the 1.11.x layout exactly");
            var bad = new List<ArrowSpot>();
            MergeArrowLayout.Layout(longPair, 150f, 0f, bad);
            Check(bad.Count == old.Count, "a non-positive interval falls back to 25 m");

            // --- three lanes: phases spread evenly, stagger kept
            var three = Lay(150f, new ArrowSource(3.5f).Add(0, 0f, 200f), new ArrowSource(-3.5f).Add(0, 0f, 200f), new ArrowSource(0f).Add(0, 0f, 200f));
            float s0 = At(three, 1)[0], s1 = At(three, 2)[0], s2 = At(three, 0)[0];   // left to right
            Check(ANear(Mod(s1 - s0, P), P / 3f) && ANear(Mod(s2 - s1, P), P / 3f), "three lanes: grids a third of a period apart, left to right");
            Check(MinCross(three, 0, 1) >= 5f && MinCross(three, 1, 2) >= 5f && MinCross(three, 0, 2) >= 5f, "three lanes: no two arrows of different lanes closer than 5 m");
            int[] ranks = MergeArrowLayout.Ranks(new[] { 3.5f, -3.5f, 0f });
            Check(ranks[0] == 2 && ranks[1] == 0 && ranks[2] == 1, "ranks left to right by lateral offset");
            ranks = MergeArrowLayout.Ranks(new[] { 1f, 1f });
            Check(ranks[0] == 0 && ranks[1] == 1, "rank ties keep input order");
            Check(ANear(MergeArrowLayout.Phase(2, 3), 50f / 3f) && MergeArrowLayout.Phase(0, 4) == 0f, "phase = rank * period / count");

            // --- junction and off-road skip
            var src = new ArrowSource(-1.75f)
                .Add(0, 0f, 20f, SpanKind.Junction)    // the merging node lane up to the merge point
                .Add(1, 20f, 60f)                      // road
                .Add(2, 60f, 80f, SpanKind.Junction)   // the previous junction
                .Add(3, 80f, 200f);                    // road again
            var usable = new List<ArrowSpan>();
            MergeArrowLayout.UsableSpans(src.Spans, 150f, usable);
            Check(usable.Count == 2 && ANear(usable[0].Near, 20f) && ANear(usable[0].Far, 60f) && usable[0].Piece == 1 && ANear(usable[1].Near, 80f) && ANear(usable[1].Far, 150f) && usable[1].Piece == 3,
                "usable stretches: road only, clipped to the zone (" + string.Join(", ", usable) + ")");
            var withJ = Lay(150f, src, new ArrowSource(1.75f).Add(0, 0f, 200f));
            bool noJunction = At(withJ, 0).All(d => (d - 4f >= 20f - 1e-3f && d + 4f <= 60f + 1e-3f) || d - 4f >= 80f - 1e-3f);
            Check(noJunction && At(withJ, 0).Count > 0, "no arrow (or its margin) on a junction piece");
            Check(withJ.Where(s => s.Source == 0).All(s => (s.Distance < 70f ? 1 : 3) == s.Piece), "each arrow names the road piece it is drawn on");
            var off = new ArrowSource(-1.75f).Add(0, 0f, 15f, SpanKind.Junction).Add(1, 15f, 40f).Add(2, 40f, 200f, SpanKind.OffRoad);
            var withOff = Lay(150f, off, new ArrowSource(1.75f).Add(0, 0f, 200f));
            Check(At(withOff, 0).All(d => d + 4f <= 40f + 1e-3f) && At(withOff, 0).Count == 1, "no arrow off the road");
            // a junction piece on another branch at the same distance blocks road there too (conservative)
            var overlap = new ArrowSource(0f).Add(0, 10f, 100f).Add(1, 40f, 70f, SpanKind.Junction);
            MergeArrowLayout.UsableSpans(overlap.Spans, 150f, usable);
            Check(usable.Count == 2 && ANear(usable[0].Far, 40f) && ANear(usable[1].Near, 70f), "a junction piece splits an overlapping road stretch");

            // --- owner addendum: short stretches
            // short lane gives 1 (its grid point does not fit: the lane gets one, mid or offset)
            var shortLane = Lay(150f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 10f, 30f));
            Check(At(shortLane, 1).Count == 1, $"a short lane (20 m) gets exactly 1 arrow (got {At(shortLane, 1).Count})");
            Check(MinCross(shortLane, 0, 1) >= MergeArrowLayout.MinStagger - 1e-3f, "the short lane's arrow is at least 5 m from the other lane's");
            // unequal lengths
            var unequal = Lay(150f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 0f, 60f));
            Check(At(unequal, 0).Count == 5 && At(unequal, 1).Count == 2, $"unequal lengths: 140 m -> 5, 50 m -> 2 (got {At(unequal, 0).Count}, {At(unequal, 1).Count})");
            Check(ANear(Mod(At(unequal, 1)[0] - At(unequal, 0)[0], P), P / 2f), "unequal lengths: the stagger is kept");
            Check(unequal.Where(s => s.Source == 1).All(s => s.Distance + 4f <= 60f + 1e-3f), "unequal lengths: the short lane's arrows stay on it");
            // min offset holds on short stretches: the middle would be 1 m from the other lane's arrow; moved to >= 5 m
            var nudged = Lay(150f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 30f, 50f));
            List<float> nb = At(nudged, 1);
            Check(nb.Count == 1 && nb[0] - 4f >= 30f - 1e-3f && nb[0] + 4f <= 50f + 1e-3f, "short stretch: one arrow, inside its stretch");
            Check(MinCross(nudged, 0, 1) >= MergeArrowLayout.MinStagger - 1e-3f, $"short stretch: >= 5 m from the neighbour's arrows, never level (got {MinCross(nudged, 0, 1):0.##} m)");
            Check(ANear(nb[0], 44f), $"short stretch: moved as little as needed from the middle (40 -> 44 m; got {nb[0]:0.##})");
            // both lanes short
            var bothShort = Lay(150f, new ArrowSource(-1.75f).Add(0, 10f, 40f), new ArrowSource(1.75f).Add(0, 10f, 40f));
            Check(At(bothShort, 0).Count == 1 && At(bothShort, 1).Count == 1 && MinCross(bothShort, 0, 1) >= 5f - 1e-3f, "both lanes short: one each, >= 5 m apart");
            // shorter than the arrow + margins gives 0; just long enough gives 1
            var tooShort = Lay(150f, new ArrowSource(-1.75f).Add(0, 10f, 17.9f), new ArrowSource(1.75f).Add(0, 0f, 200f));
            Check(At(tooShort, 0).Count == 0, "a 7.9 m stretch (shorter than 6 m arrow + 2 x 1 m) gets no arrow");
            var exact = Lay(150f, new ArrowSource(-1.75f).Add(0, 10f, 18f), new ArrowSource(1.75f).Add(0, 0f, 200f));
            Check(At(exact, 0).Count == 1 && ANear(At(exact, 0)[0], 14f), "an 8 m stretch gets exactly 1 arrow, centred");
            var exactRight = Lay(150f, new ArrowSource(-1.75f).Add(0, 0f, 200f), new ArrowSource(1.75f).Add(0, 40f, 48f));
            Check(At(exactRight, 1).Count == 1 && ANear(At(exactRight, 1)[0], 44f), "an 8 m stretch off the lane's grid still gets its 1 arrow");
            var none = Lay(150f);
            Check(none.Count == 0, "no sources: no arrows");

            // --- curved lane: arrows follow the bezier (position on the curve, tangent along it)
            const float R = 50f, K = 0.5522847f;   // quarter circle, centre (0,0,0), from (R,0,0) to (0,0,R)
            var arc = new Bez3(new P3(R, 0, 0), new P3(R, 0, R * K), new P3(R * K, 0, R), new P3(0, 0, R));
            float len = MergeArrowLayout.Length(arc);
            Check(ANear(len, (float)(Math.PI * R / 2), 0.1f), $"curve length = quarter circle ({len:0.##})");
            bool onCircle = true, tangent = true;
            foreach (float d in new[] { 0f, 10f, 30f, 60f, len })
            {
                bool ok = MergeArrowLayout.AtDistanceFromEnd(arc, d, out P3 p, out P3 dir);
                onCircle &= ok && ANear((float)Math.Sqrt(p.X * p.X + p.Z * p.Z), R, 0.05f);
                tangent &= ok && Math.Abs(p.X * dir.X + p.Z * dir.Z) / R < 0.01f && ANear(dir.Length, 1f);
                // arc angle from the end point (0,0,R): distance d along the circle
                float ang = d / R;
                onCircle &= ANear(p.X, R * (float)Math.Sin(ang), 0.15f) && ANear(p.Z, R * (float)Math.Cos(ang), 0.15f);
            }
            Check(onCircle, "curved lane: points at the right arc length on the circle");
            Check(tangent, "curved lane: direction is the curve tangent (perpendicular to the radius)");
            MergeArrowLayout.AtDistanceFromEnd(arc, 5f, out _, out P3 tdir);
            Check(tdir.X < -0.9f && tdir.Z > 0f, "direction points along travel (toward the curve end)");
            Check(!MergeArrowLayout.AtDistanceFromEnd(arc, len + 1f, out _, out _), "past the lane start: no spot (the next piece takes it)");

            // --- OWNER ADDITION A: arrows on decks and in tunnels sit at the lane's own height
            var deck = Bez3.Straight(new P3(0, 22f, 0), new P3(0, 22f, 100f));
            MergeArrowLayout.AtDistanceFromEnd(deck, 37f, out P3 dp, out _);
            Check(ANear(dp.Y, 22f) && ANear(dp.Z, 63f), "elevated lane: the arrow is at the deck height (y 22)");
            var ramp = Bez3.Straight(new P3(0, 0f, 0), new P3(0, 10f, 100f));
            MergeArrowLayout.AtDistanceFromEnd(ramp, 50f * (float)Math.Sqrt(1.01), out P3 rp, out P3 rd);
            Check(ANear(rp.Y, 5f, 0.05f) && rd.Y > 0.09f, "rising lane: the arrow's y follows the lane y and its pitch");
            var tunnel = Bez3.Straight(new P3(0, -15f, 0), new P3(30f, -15f, 0));
            MergeArrowLayout.AtDistanceFromEnd(tunnel, 10f, out P3 tp, out _);
            Check(ANear(tp.Y, -15f), "tunnel lane: the arrow is at the tunnel road height (y -15)");
        }

        private static void MergeArrowRepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string src = Path.Combine(root, "JunctionRules");
            string sysPath = Path.Combine(src, "Zipper", "ZipperArrowSystem.cs");
            string corePath = Path.Combine(src, "Zipper", "Core", "MergeArrowLayout.cs");
            Check(File.Exists(sysPath) && File.Exists(corePath), "arrow system and layout files exist");
            if (!File.Exists(sysPath) || !File.Exists(corePath)) return;
            string sys = StripComments(File.ReadAllText(sysPath));
            string core = StripComments(File.ReadAllText(corePath));
            Check(sys.Contains("MergeArrowLayout.LateralAtMerge(nodeBez, mergeStart, tPos, tDir)") && !sys.Contains("Lateral(ToP3(curve.m_Bezier.a)"), "nit 4: the system takes the lateral at the merge point, not at bezier.a");
            Check(sys.Contains("mat.renderQueue = mat.shader.renderQueue + decal.m_RendererPriority;"), "nit 2: arrow material render queue = shader queue + decal priority (stock)");
            Check(sys.Contains("cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView") && !sys.Contains("cam.cameraType == CameraType.Preview"), "nit 3: arrows drawn only into Game and SceneView cameras (as PaintGpu)");

            // No save entities: the arrows are drawn, never placed. No structural change, no component write, no
            // serialised component, no game object.
            var writes = new Regex(@"\b(AddComponent|AddComponentData|SetComponentData|SetComponent|RemoveComponent|CreateEntity|DestroyEntity|Instantiate|AddBuffer|SetBuffer<|SetSharedComponent|EntityCommandBuffer|CommandBuffer|CreationDefinition|GetComponentLookup\(false|GetBufferLookup\(false|GetRefRW|ISerializable|IEmptySerializable|Serialize|Deserialize|new GameObject|AddComponent<)\b");
            var offenders = new List<string>();
            foreach (Match m in writes.Matches(sys.Replace("SystemUpdatePhase.Serialize", "PHASE"))) offenders.Add("system: " + m.Value);
            foreach (Match m in writes.Matches(core)) offenders.Add("layout: " + m.Value);
            if (Regex.IsMatch(sys, @"GetBuffer<[^>]+>\(\s*[\w.]+\s*\)")) offenders.Add("system: GetBuffer without isReadOnly");
            Check(offenders.Count == 0, "arrow code creates no entities and no saved components (draw only): " + string.Join("; ", offenders));
            Check(!Regex.IsMatch(core, @"^\s*using\s+(Unity|UnityEngine|Game|Colossal)\b", RegexOptions.Multiline), "layout core has no game or Unity dependency");

            // Draw callback in one place, removed in one place; off = not drawn.
            Check(Regex.Matches(sys, @"beginContextRendering \+=").Count == 1 && Regex.Matches(sys, @"beginContextRendering -=").Count == 1, "draw callback subscribed in one place and removed in one place");
            Check(Regex.IsMatch(sys, @"ZipperOptions\.On") && sys.Contains("ZipperShowMergeArrows"), "drawn only while the zipper switch and the arrow setting are on");
            Check(sys.Contains("ZipperStore.Changed +=") && sys.Contains("ZipperStore.Changed -="), "rebuilt when zipper links change (not every frame)");
            Check(Regex.Matches(sys, @"catch \(Exception").Count >= 3, "arrow update, draw and asset load are wrapped");
            Check(sys.Contains("HideAndDontSave"), "the arrow material copy is never saved");

            // Hooks: registration, the setting (default on, Zipper section), locale.
            string reg = StripComments(File.ReadAllText(Path.Combine(src, "Zipper", "ZipperRegistration.cs")));
            Check(reg.Contains("updateSystem.UpdateAt<ZipperArrowSystem>(SystemUpdatePhase.PreCulling);"), "arrow system registered with the zipper module");
            string set = StripComments(File.ReadAllText(Path.Combine(src, "Settings", "JunctionRulesSettings.cs")));
            Check(Regex.IsMatch(set, @"\[SettingsUISection\(kSection, kZipperGroup\)\]\s*public bool ZipperShowMergeArrows \{ get; set; \} = true;"), "\"Show merge arrows\" setting in the Zipper section, default on");
            Check(Regex.IsMatch(set, @"ZipperShowMergeArrows = true;"), "reset to defaults turns the arrows on");
            Check(set.Contains("\"Show merge arrows\""), "plain-words label");
        }
    }
}
