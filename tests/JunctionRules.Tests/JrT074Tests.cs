using System;
using System.Collections.Generic;
using System.Linq;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;
using CW = JunctionRules.Core.CarriagewayOutline;

namespace JunctionRules.Tests
{
    // JR-T-074: yellow box add/remove CPU spikes. Incremental rebuild (Core/IncrementalRebuild), shape cache by fingerprint
    // (Core/ShapeCache + the solve inputs' Fingerprint), off-thread solves (Core/BoxSolveQueue + PendingSolves).
    internal static partial class Program
    {
        private static void JrT074Tests()
        {
            var keep = KerbKeep.At(0.4);

            // ---- fix 1: an add or remove rebuilds no more boxes than its drawn group
            {
                var groupOf = new Dictionary<string, int>();
                var all = new List<string>();
                for (int i = 0; i < 60; i++) { string id = "b" + i; all.Add(id); groupOf[id] = i < 3 ? 0 : (i < 5 ? 1 : i); }   // group 0 = b0..b2, group 1 = b3,b4, rest alone
                int GroupSize(string id) => groupOf.Values.Count(g => g == groupOf[id]);

                var lessB1 = all.Where(x => x != "b1").ToList();
                var p = IncrementalRebuild.Plan(all, lessB1, groupOf);
                Check(p.Count <= GroupSize("b1") - 1 && p.Contains("b0") && p.Contains("b2"), $"JR-T-074 remove from a merged group of 3: only its 2 mates rebuilt ({string.Join(",", p)})");
                var lessB40 = all.Where(x => x != "b40").ToList();
                p = IncrementalRebuild.Plan(all, lessB40, groupOf);
                Check(p.Count == 0, $"JR-T-074 remove a lone box: nothing rebuilt of 59 ({p.Count})");
                var plusNew = new List<string>(all) { "n1" };
                p = IncrementalRebuild.Plan(all, plusNew, groupOf);
                Check(p.Count == 1 && p[0] == "n1", $"JR-T-074 add one box: only it is rebuilt ({string.Join(",", p)})");
                var swap = all.Where(x => x != "b3").ToList(); swap.Add("n2");
                p = IncrementalRebuild.Plan(all, swap, groupOf);
                Check(p.Count == 2 && p.Contains("n2") && p.Contains("b4"), $"JR-T-074 add + remove in one change: the new box and the removed box's mate ({string.Join(",", p)})");
                p = IncrementalRebuild.Plan(all, all, groupOf);
                Check(p.Count == 0, "JR-T-074 no change: nothing rebuilt");
                p = IncrementalRebuild.Plan(all, lessB1, null);
                Check(p.Count == 0, "JR-T-074 no group map yet (first frame): a removal rebuilds nothing");
            }

            // ---- fix 2: fingerprint hit, and a miss on each kind of edit
            {
                var n = JrT064Load();
                JunctionSolveInput Make(Action<JunctionSolveInput> tweak = null)
                {
                    var i = new JunctionSolveInput
                    {
                        Arms = n.Arms, Centre = n.Centre, Markings = new List<CrosswalkStrip>(n.Marks), Margin = n.Margin,
                        Conflicts = n.Conflicts, Signals = n.Signals, Keep = keep, KerbInset = 0,
                    };
                    tweak?.Invoke(i);
                    return i;
                }
                ShapeKey k0 = Make().Fingerprint();
                Check(Make().Fingerprint() == k0, "JR-T-074 fingerprint: the same inputs gathered again hit");
                var reloaded = JrT064Load();
                Check(Make(i => i.Arms = reloaded.Arms).Fingerprint() == k0, "JR-T-074 fingerprint: a fresh read of the same geometry (city reload) hits");
                Check(Make(i =>
                {
                    var moved = JrT064Load().Arms;
                    var o = moved[0].OuterA; o[o.Count - 1] = new V3(o[o.Count - 1].X + 0.01, o[o.Count - 1].Y, o[o.Count - 1].Z);
                    i.Arms = moved;
                }).Fingerprint() != k0, "JR-T-074 fingerprint: a kerb point moved 1 cm (road edit) misses");
                Check(Make(i =>
                {
                    var w = JrT064Load().Arms;
                    w[1].HalfA += 0.5;
                    i.Arms = w;
                }).Fingerprint() != k0, "JR-T-074 fingerprint: a wider arm (road upgrade) misses");
                Check(n.Marks.Count > 0, "JR-T-074 fixture has markings");
                Check(Make(i => i.Markings.RemoveAt(0)).Fingerprint() != k0, "JR-T-074 fingerprint: a zebra removed misses");
                Check(Make(i => { var m = i.Markings[0]; m.StopLine = !m.StopLine; i.Markings[0] = m; }).Fingerprint() != k0, "JR-T-074 fingerprint: a zebra turned into a stop line misses");
                Check(Make(i => i.Markings.Add(new CrosswalkStrip(new V2(1, 1), new V2(4, 1), 0.3, true))).Fingerprint() != k0, "JR-T-074 fingerprint: a stop line added misses");
                Check(Make(i => i.Margin += 0.1).Fingerprint() != k0, "JR-T-074 fingerprint: marking margin changed misses");
                Check(Make(i => i.Keep = KerbKeep.At(0.5)).Fingerprint() != k0, "JR-T-074 fingerprint: kerb clearance changed misses");
                Check(Make(i => i.KerbInset = 0.2).Fingerprint() != k0, "JR-T-074 fingerprint: kerb inset changed misses");
                Check(Make(i => i.Signals = !i.Signals).Fingerprint() != k0, "JR-T-074 fingerprint: signals added / removed misses");
                Check(Make().Fingerprint(BoxSolve.SolverVersion + 1) != k0, "JR-T-074 fingerprint: a new solver version misses");

                var straight = new List<V3> { new V3(-10, 0, 0), new V3(-5, 0, 0), new V3(0, 0, 0), new V3(5, 0, 0), new V3(10, 0, 0) };
                EntranceSolveInput E(Action<EntranceSolveInput> t = null)
                {
                    var e = new EntranceSolveInput { Centre = new List<V3>(straight), Half = 8, FootLeft = 3, FootRight = 3, Margin = 0.5, Hold = new V2(1, 2), Keep = keep };
                    t?.Invoke(e);
                    return e;
                }
                ShapeKey e0 = E().Fingerprint();
                Check(E().Fingerprint() == e0, "JR-T-074 exit fingerprint: same inputs hit");
                Check(E(e => e.Half = 7.5).Fingerprint() != e0, "JR-T-074 exit fingerprint: road width misses");
                Check(E(e => e.Markings.Add(new CrosswalkStrip(new V2(3, -8), new V2(3, 8), 3))).Fingerprint() != e0, "JR-T-074 exit fingerprint: a zebra on the road misses");
                Check(E(e => e.Margin = 0.7).Fingerprint() != e0, "JR-T-074 exit fingerprint: margin misses");
                Check(E(e => e.Keep = KerbKeep.At(0.6)).Fingerprint() != e0, "JR-T-074 exit fingerprint: kerb clearance misses");
                Check(E().Fingerprint(BoxSolve.SolverVersion + 1) != e0, "JR-T-074 exit fingerprint: solver version misses");
                Check(E().Fingerprint() != Make().Fingerprint(), "JR-T-074 fingerprint: exit and junction keys never collide");

                // the cache: a hit returns an equal copy (callers may change it), a miss returns nothing
                var cache = new ShapeCache(2);
                var r = Make().Solve();
                cache.Put(k0, r);
                Check(cache.TryGet(k0, out SolveResult got) && got.Outline != null && got.Outline.SequenceEqual(r.Outline) && !ReferenceEquals(got.Outline, r.Outline), "JR-T-074 cache: hit returns a copy of the solved outline");
                got.Outline.Clear();
                Check(cache.TryGet(k0, out SolveResult again) && again.Outline.Count == r.Outline.Count, "JR-T-074 cache: changing a returned copy does not change the cache");
                Check(!cache.TryGet(Make(i => i.Margin += 0.1).Fingerprint(), out _), "JR-T-074 cache: an edited input misses");
                cache.Put(new ShapeKey(1, 1), r); cache.Put(new ShapeKey(2, 2), r);
                Check(cache.Count == 2 && !cache.TryGet(k0, out _), "JR-T-074 cache: bounded, oldest out first");
            }

            // ---- fix 3: an off-thread result is applied only while its inputs are still current
            {
                var n = JrT064Load();
                var input = new JunctionSolveInput { Arms = n.Arms, Centre = n.Centre, Markings = n.Marks, Margin = n.Margin, Conflicts = n.Conflicts, Signals = n.Signals, Keep = keep };
                var edited = new JunctionSolveInput { Arms = n.Arms, Centre = n.Centre, Markings = n.Marks, Margin = n.Margin + 0.2, Conflicts = n.Conflicts, Signals = n.Signals, Keep = keep };
                ShapeKey k1 = input.Fingerprint(), k2 = edited.Fingerprint();
                var q = new BoxSolveQueue();
                var pending = new PendingSolves<object>();
                object boxA = new object(), boxB = new object(), boxC = new object(), boxGone = new object();
                var applied = new List<(object Box, ShapeKey Key)>();
                void Drain() => q.Drain(d => { foreach (object b in pending.Accept(d.Key)) applied.Add((b, d.Key)); });

                Check(q.Submit(k1, input), "JR-T-074 queue: first submit starts a solve");
                Check(!q.Submit(k1, input), "JR-T-074 queue: the same inputs in flight are not solved twice");
                pending.Expect(boxA, k1);
                pending.Expect(boxB, k1);      // same inputs: one solve serves both
                pending.Expect(boxC, k1);
                pending.Expect(boxGone, k1);
                pending.Expect(boxB, k2);      // boxB re-gathered after an edit: now waits for k2
                pending.Forget(boxGone);       // boxGone removed by the tool
                Check(q.WaitIdle(30000), "JR-T-074 queue: worker finishes");
                Drain();
                Check(applied.Count == 2 && applied.Any(a => a.Box == boxA) && applied.Any(a => a.Box == boxC), $"JR-T-074 stale: only boxes still waiting for those inputs get the result ({applied.Count})");
                Check(!applied.Any(a => a.Box == boxB) && !applied.Any(a => a.Box == boxGone), "JR-T-074 stale: an edited box and a removed box are not touched");
                Check(pending.IsWaiting(boxB) && pending.IsCurrent(boxB, k2) && !pending.IsCurrent(boxB, k1), "JR-T-074 stale: the edited box still waits for its new inputs");

                // reload / exit: results of jobs submitted before Cancel are dropped
                applied.Clear();
                Check(q.Submit(k2, edited), "JR-T-074 cancel: submit before a reload");
                q.Cancel();
                pending.Clear();
                pending.Expect(boxB, k2);      // even a box expecting the same key after the reload
                Check(q.WaitIdle(30000), "JR-T-074 cancel: running worker ends");
                Check(q.Drain(_ => { }) == 0 && q.Pending == 0, "JR-T-074 cancel: a pre-cancel result is dropped, nothing outstanding");
                Check(q.Submit(k2, edited), "JR-T-074 cancel: the same inputs can be submitted again after the cancel");
                Check(q.WaitIdle(30000), "JR-T-074 cancel: resubmitted solve finishes");
                Drain();
                Check(applied.Count == 1 && applied[0].Box == boxB && q.Pending == 0, "JR-T-074 cancel: the post-cancel result is applied");

                // a solve that throws comes back as a failure flagged Crashed (never cached by the paint system)
                var bad = new JunctionSolveInput { Arms = null, Centre = n.Centre, Keep = keep };
                ShapeKey kb = bad.Fingerprint();
                q.Submit(kb, bad);
                q.WaitIdle(30000);
                BoxSolveQueue.Done crash = null;
                q.Drain(d => crash = d);
                Check(crash != null && crash.Crashed && crash.Result.Outline == null && crash.Result.Failure.Contains("solve failed on the worker"), $"JR-T-074 queue: a throwing solve comes back as a crash failure ({crash?.Result.Failure})");
            }

            // ---- no shape change: the worker solve equals the 1.11.0 direct solve on the scan fixtures
            {
                var nodes = new List<(string Name, List<ArmInput> Arms, V2 Centre, List<CrosswalkStrip> Marks, double Margin, List<V2> Conflicts, bool Signals)>();
                var a = JrT064Load(); nodes.Add(("jrt064 node 226000", a.Arms, a.Centre, a.Marks, a.Margin, a.Conflicts, a.Signals));
                var b = JrT066Load(); nodes.Add(("jrt066 Fernbrook T", b.Arms, b.Centre, b.Marks, b.Margin, b.Conflicts, b.Signals));
                var c = JrT066bLoad(); nodes.Add(("jrt066b node 1172491", c.Arms, c.Centre, c.Marks, c.Margin, c.Conflicts, c.Signals));
                var d = JrT066bLoad(0, 0, "jrt066c_node226015.json"); nodes.Add(("jrt066c node 226015", d.Arms, d.Centre, d.Marks, d.Margin, d.Conflicts, d.Signals));
                var q = new BoxSolveQueue();
                var cache = new ShapeCache();
                foreach (var nd in nodes)
                {
                    var direct = CW.BuildStraight(nd.Arms, nd.Centre, nd.Marks, nd.Margin, nd.Conflicts, nd.Signals, keep);
                    var input = new JunctionSolveInput { Arms = nd.Arms, Centre = nd.Centre, Markings = nd.Marks, Margin = nd.Margin, Conflicts = nd.Conflicts, Signals = nd.Signals, Keep = keep };
                    ShapeKey k = input.Fingerprint();
                    q.Submit(k, input);
                    q.WaitIdle(60000);
                    SolveResult worker = null;
                    q.Drain(x => worker = x.Result);
                    bool same = worker != null && SameOutline(direct.Outline, worker.Outline) && direct.Failure == worker.Failure;
                    double aD = direct.Outline == null ? 0 : G.SignedArea(direct.Outline), aW = worker?.Outline == null ? 0 : G.SignedArea(worker.Outline);
                    Check(same && aD == aW, $"JR-T-074 no shape change, {nd.Name}: worker outline = direct 1.11.0 solve ({direct.Outline?.Count} pts, {aD:0.000} vs {aW:0.000} m2)");
                    cache.Put(k, worker);
                    Check(cache.TryGet(input.Fingerprint(), out SolveResult hit) && SameOutline(direct.Outline, hit.Outline), $"JR-T-074 no shape change, {nd.Name}: cached shape = direct solve");
                }
                var straight = new List<V3> { new V3(-10, 0, 0), new V3(-5, 0, 0), new V3(0, 0, 0), new V3(5, 0, 0), new V3(10, 0, 0) };
                var ed = EntranceBox.BuildStraight(straight, 8, 3, 3, null, 0.5, new V2(1, 2), keep);
                var ei = new EntranceSolveInput { Centre = straight, Half = 8, FootLeft = 3, FootRight = 3, Markings = null, Margin = 0.5, Hold = new V2(1, 2), Keep = keep };
                q.Submit(ei.Fingerprint(), ei);
                q.WaitIdle(60000);
                SolveResult ew = null;
                q.Drain(x => ew = x.Result);
                Check(ew != null && ed.Outline != null && SameOutline(ed.Outline, ew.Outline), "JR-T-074 no shape change: exit box worker outline = direct EntranceBox.BuildStraight");
            }

            // ---- the paint cost line keeps its fields and adds the two counters
            {
                var m = new PaintCostMeter();
                m.AddRebuild(2000);
                string line = m.Line(1e6, 30, 2, 400);
                Check(line.Contains("rebuilds 1, 2.000 ms avg") && line.EndsWith(", cache hits 0, solved off-thread 0"), "JR-T-074 cost line, empty counters: " + line);
                m.AddCacheHit(); m.AddCacheHit(); m.AddOffThread();
                line = m.Line(1e6, 30, 2, 400);
                Check(line.EndsWith(", cache hits 2, solved off-thread 1"), "JR-T-074 cost line counts: " + line);
                m.Reset();
                Check(m.Line(1e6, 30, 2, 400).EndsWith(", cache hits 0, solved off-thread 0"), "JR-T-074 cost line: reset zeroes the counters");
            }
        }

        private static bool SameOutline(List<V3> x, List<V3> y)
        {
            if (x == null || y == null) return x == null && y == null;
            if (x.Count != y.Count) return false;
            for (int i = 0; i < x.Count; i++) if (x[i].X != y[i].X || x[i].Y != y[i].Y || x[i].Z != y[i].Z) return false;
            return true;
        }
    }
}
