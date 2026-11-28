using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-074 (yellow box add / remove CPU spikes): a box's solve inputs as a plain snapshot (no game types), its
    /// fingerprint, a shape cache keyed by that fingerprint, a worker queue that solves off the main thread, the
    /// stale-result check and the incremental rebuild set. The solver itself (CarriagewayOutline / EntranceBox /
    /// StraightBox) is unchanged: Solve() calls it with exactly the arguments Boxes/BoxShapes.cs passed in 1.11.0 and
    /// builds the same notes, so a shape is identical whether solved inline, on a worker or taken from the cache.
    /// </summary>
    public readonly struct ShapeKey : IEquatable<ShapeKey>
    {
        public readonly ulong A, B;
        public ShapeKey(ulong a, ulong b) { A = a; B = b; }
        public bool Equals(ShapeKey o) => A == o.A && B == o.B;
        public override bool Equals(object obj) => obj is ShapeKey k && Equals(k);
        public override int GetHashCode() => (int)(A ^ (A >> 32) ^ (B * 31));
        public static bool operator ==(ShapeKey x, ShapeKey y) => x.Equals(y);
        public static bool operator !=(ShapeKey x, ShapeKey y) => !x.Equals(y);
        public override string ToString() => A.ToString("x16") + B.ToString("x16");
    }

    /// <summary>
    /// 128-bit fingerprint (two FNV-1a 64 lanes with different seeds) over the exact bits of every solve input. Doubles
    /// are hashed by their bit pattern (no rounding: any change that could change the solve changes the key).
    /// </summary>
    public sealed class ShapeFingerprint
    {
        private const ulong Prime = 1099511628211UL;
        private ulong m_A = 14695981039346656037UL;
        private ulong m_B = 0x9E3779B97F4A7C15UL;

        public ShapeKey Key => new ShapeKey(m_A, m_B);

        private void Byte(byte v)
        {
            m_A = (m_A ^ v) * Prime;
            m_B = (m_B ^ (byte)(v + 0x5B)) * Prime;
        }

        public ShapeFingerprint Add(ulong v) { for (int i = 0; i < 8; i++) Byte((byte)(v >> (8 * i))); return this; }
        public ShapeFingerprint Add(long v) => Add((ulong)v);
        public ShapeFingerprint Add(int v) => Add((ulong)(uint)v);
        public ShapeFingerprint Add(bool v) { Byte(v ? (byte)1 : (byte)0); return this; }
        public ShapeFingerprint Add(double v) => Add((ulong)BitConverter.DoubleToInt64Bits(v));
        public ShapeFingerprint Add(V2 v) => Add(v.X).Add(v.Z);
        public ShapeFingerprint Add(V3 v) => Add(v.X).Add(v.Y).Add(v.Z);

        public ShapeFingerprint Add(string s)
        {
            if (s == null) return Add(-1);
            Add(s.Length);
            foreach (char c in s) { Byte((byte)c); Byte((byte)(c >> 8)); }
            return this;
        }

        public ShapeFingerprint Add(V2? v) => v.HasValue ? Add(true).Add(v.Value) : Add(false);

        public ShapeFingerprint Add(IList<V2> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            for (int i = 0; i < l.Count; i++) Add(l[i]);
            return this;
        }

        public ShapeFingerprint Add(IList<V3> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            for (int i = 0; i < l.Count; i++) Add(l[i]);
            return this;
        }

        public ShapeFingerprint Add(IList<double> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            for (int i = 0; i < l.Count; i++) Add(l[i]);
            return this;
        }

        public ShapeFingerprint Add(IList<string> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            for (int i = 0; i < l.Count; i++) Add(l[i]);
            return this;
        }

        public ShapeFingerprint Add(CrosswalkStrip m) => Add(m.A).Add(m.B).Add(m.Width).Add(m.StopLine).Add(m.Median);

        public ShapeFingerprint Add(IList<CrosswalkStrip> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            for (int i = 0; i < l.Count; i++) Add(l[i]);
            return this;
        }

        public ShapeFingerprint Add(KerbRemap r)
        {
            if (r == null) return Add(-1);
            Add(1);
            Add((IList<V3>)r.Outer).Add((IList<V3>)r.Inner).Add((IList<double>)r.Offsets).Add((IList<double>)r.Targets);
            return Add(r.Half).Add(r.OuterIsLeft);
        }

        public ShapeFingerprint Add(ArmInput a)
        {
            if (a == null) return Add(-1);
            Add(a.OuterA).Add(a.OuterB).Add(a.InsetA).Add(a.InsetB).Add(a.InnerA).Add(a.InnerB).Add(a.HalfA).Add(a.HalfB).Add(a.Yielding);
            return Add(a.RemapA).Add(a.RemapB);
        }

        public ShapeFingerprint Add(KerbKeep k) => Add(k.Clearance).Add(k.Spill);

        /// <summary>
        /// Car paths: points exactly; the lane-end keys (game PathNode keys holding entity indices, which may differ after a
        /// reload) only as their equality pattern (StraightBox.ConflictPoints compares them for equality only), so the key
        /// survives a load while any change of which paths share a start or end changes it.
        /// </summary>
        public ShapeFingerprint Add(IList<LanePath> l)
        {
            if (l == null) return Add(-1);
            Add(l.Count);
            var ord = new Dictionary<long, int>();
            int Ord(long k) { if (!ord.TryGetValue(k, out int o)) { o = ord.Count; ord[k] = o; } return o; }
            for (int i = 0; i < l.Count; i++)
            {
                Add(l[i].Points);
                Add(Ord(l[i].From)).Add(Ord(l[i].To));
            }
            return this;
        }
    }

    /// <summary>What one solve gives the caller: the outline (null = no box), the failure, the notes the solve tail adds
    /// (in 1.11.0 order) and, for a junction, the shape summary line.</summary>
    public sealed class SolveResult
    {
        public List<V3> Outline;
        public string Failure;
        public List<string> Notes = new List<string>();
        public string Summary;

        /// <summary>A deep copy (the cache never hands out its own lists).</summary>
        public SolveResult Copy() => new SolveResult
        {
            Outline = Outline != null ? new List<V3>(Outline) : null,
            Failure = Failure,
            Notes = new List<string>(Notes),
            Summary = Summary,
        };
    }

    /// <summary>A solve job that can run on any thread: inputs are its own snapshot, nothing else is read.</summary>
    public interface IBoxSolveInput
    {
        ShapeKey Fingerprint();
        SolveResult Solve();
    }

    public static class BoxSolve
    {
        /// <summary>
        /// Bumped whenever the solver (CarriagewayOutline, EntranceBox, StraightBox) or a Solve() note changes, so a
        /// cached shape from an older solver is never reused.
        /// </summary>
        public const int SolverVersion = 1;
    }

    /// <summary>
    /// The junction box solve of one node (Boxes/BoxShapes.Junction after its ECS reads): CarriagewayOutline.BuildStraight
    /// plus the 1.11.0 note lines.
    /// </summary>
    public sealed class JunctionSolveInput : IBoxSolveInput
    {
        public List<ArmInput> Arms = new List<ArmInput>();
        public V2 Centre;
        public List<CrosswalkStrip> Markings = new List<CrosswalkStrip>();
        public double Margin;
        public List<LanePath> Paths = new List<LanePath>();
        /// <summary>Tests only: conflict points given directly (scan fixtures); null = StraightBox.ConflictPoints(Paths).</summary>
        public List<V2> Conflicts;
        public bool Signals;
        public KerbKeep Keep;
        // note-only inputs (the notes are part of the cached result)
        public List<string> KerbNotes = new List<string>();
        public double KerbInset;
        public int Zebras, StopLines, Unmarked;
        /// <summary>Per arm ArmLaneCounts.Describe().</summary>
        public List<string> CountText = new List<string>();

        public ShapeKey Fingerprint() => Fingerprint(BoxSolve.SolverVersion);

        public ShapeKey Fingerprint(int solverVersion)
        {
            var f = new ShapeFingerprint();
            f.Add("junction").Add(solverVersion);
            f.Add(Arms == null ? -1 : Arms.Count);
            if (Arms != null) foreach (ArmInput a in Arms) f.Add(a);
            f.Add(Centre).Add(Markings).Add(Margin).Add(Paths).Add(Conflicts).Add(Signals).Add(Keep);
            f.Add(KerbNotes).Add(KerbInset).Add(Zebras).Add(StopLines).Add(Unmarked).Add(CountText);
            return f.Key;
        }

        public SolveResult Solve()
        {
            var r = new SolveResult();
            List<V2> conflicts = Conflicts ?? StraightBox.ConflictPoints(Paths);
            CarriagewayResult cw = CarriagewayOutline.BuildStraight(Arms, Centre, Markings, Margin, conflicts, Signals, Keep);
            r.Notes.Add("footways (m) per arm " + string.Join(", ", KerbNotes) + (KerbInset != 0 ? $" +{KerbInset} m kerbInset" : ""));
            var stops = new List<string>();
            if (cw.StopDistance != null) foreach (double d in cw.StopDistance) stops.Add(d.ToString("0.0"));
            r.Notes.Add($"{Zebras} zebra(s), {StopLines} stop / give-way line(s), {Unmarked} unmarked crossing(s); margin {Margin:0.0} m; box starts per arm at +[{string.Join(", ", stops)}] m from the mouth");
            var yields = new List<string>();
            for (int k = 0; k < Arms.Count; k++) yields.Add((Arms[k].Yielding ? "yield" : "priority") + " (" + (k < CountText.Count ? CountText[k] : "") + ")");
            r.Notes.Add($"arms {string.Join(", ", yields)}{(Signals ? ", signals" : "")}; {conflicts.Count} conflict point(s)");
            if (cw.Straight != null && cw.Straight.Shift != null)
            {
                var sh = new List<string>();
                foreach (double d in cw.Straight.Shift) sh.Add(d.ToString("0.00"));
                r.Notes.Add($"shape rule {cw.Straight.RuleText}; mouth shift per arm [{string.Join(", ", sh)}] m");
            }
            r.Notes.AddRange(cw.Notes);
            string shape = cw.ShapeSummary();
            if (shape != null) r.Notes.Add(shape);
            r.Summary = shape;
            r.Outline = cw.Outline;
            r.Failure = cw.Failure;
            return r;
        }
    }

    /// <summary>
    /// The exit / entrance box solve (Boxes/BoxShapes.Entrance after its ECS reads and window): EntranceBox.BuildStraight
    /// plus the 1.11.0 note lines.
    /// </summary>
    public sealed class EntranceSolveInput : IBoxSolveInput
    {
        public List<V3> Centre = new List<V3>();
        public double Half, FootLeft, FootRight;
        public List<CrosswalkStrip> Markings = new List<CrosswalkStrip>();
        public double Margin;
        public V2? Hold;
        public KerbKeep Keep;
        // note-only inputs
        public double AlongM, MinM, MaxM, From, To, Length;
        public int SpanCount;
        public bool Known;
        public double NoteFootL, NoteFootR;
        public string Src;
        public double KerbInset;

        public ShapeKey Fingerprint() => Fingerprint(BoxSolve.SolverVersion);

        public ShapeKey Fingerprint(int solverVersion)
        {
            var f = new ShapeFingerprint();
            f.Add("entrance").Add(solverVersion);
            f.Add(Centre).Add(Half).Add(FootLeft).Add(FootRight).Add(Markings).Add(Margin).Add(Hold).Add(Keep);
            f.Add(AlongM).Add(MinM).Add(MaxM).Add(From).Add(To).Add(Length).Add(SpanCount).Add(Known).Add(NoteFootL).Add(NoteFootR).Add(Src).Add(KerbInset);
            return f.Key;
        }

        public SolveResult Solve()
        {
            var res = new SolveResult();
            StraightBoxResult r = EntranceBox.BuildStraight(Centre, Half, FootLeft, FootRight, Markings, Margin, Hold, Keep);
            res.Notes.Add($"exit {AlongM:0.0} m along, edge part {MinM:0.0}..{MaxM:0.0} m, window {From:0.0}..{To:0.0} m (exit box length {Length:0.0} m, margin {Margin:0.0} m, {SpanCount} marking(s) on the road)");
            res.Notes.Add($"footways {(Known ? $"{NoteFootL:0.00}|{NoteFootR:0.00}{Src}" : "unknown")}{(KerbInset != 0 ? $" +{KerbInset} m kerbInset" : "")}");
            if (r.Shift != null) res.Notes.Add($"shape rule {r.RuleText}; road mouth shifts [{r.Shift[0]:0.00}, {r.Shift[1]:0.00}] m");
            res.Notes.AddRange(r.Notes);
            res.Outline = r.Outline;
            res.Failure = r.Failure;
            return res;
        }
    }

    /// <summary>
    /// Solved shapes by fingerprint (main thread only). Survives city loads and net updates elsewhere: a key holds every
    /// solve input, so an unchanged box hits and a road edit (new geometry / markings / lanes) misses. Bounded, oldest
    /// out first. Lists are copied in and out.
    /// </summary>
    public sealed class ShapeCache
    {
        public const int DefaultCapacity = 4096;
        private readonly int m_Capacity;
        private readonly Dictionary<ShapeKey, SolveResult> m_Map = new Dictionary<ShapeKey, SolveResult>();
        private readonly Queue<ShapeKey> m_Order = new Queue<ShapeKey>();

        public ShapeCache(int capacity = DefaultCapacity) { m_Capacity = Math.Max(1, capacity); }

        public int Count => m_Map.Count;

        public bool TryGet(ShapeKey key, out SolveResult result)
        {
            if (m_Map.TryGetValue(key, out SolveResult r)) { result = r.Copy(); return true; }
            result = null;
            return false;
        }

        public void Put(ShapeKey key, SolveResult result)
        {
            if (result == null) return;
            if (!m_Map.ContainsKey(key))
            {
                m_Order.Enqueue(key);
                while (m_Order.Count > m_Capacity) m_Map.Remove(m_Order.Dequeue());
            }
            m_Map[key] = result.Copy();
        }

        public void Clear() { m_Map.Clear(); m_Order.Clear(); }
    }

    /// <summary>
    /// Solves box shapes on managed worker threads (the solver is managed C#, not Burst-compatible). The main thread
    /// submits snapshot inputs and drains finished results once per frame; workers touch nothing but the job's own
    /// input. Cancel() (city load, paint off, system destroyed) bumps the epoch: queued jobs are dropped, a job already
    /// running finishes and its result is discarded at Drain. At most MaxWorkers thread-pool items run at a time and
    /// none stays alive once the queue is empty, so nothing leaks.
    /// </summary>
    public sealed class BoxSolveQueue
    {
        public const int DefaultMaxWorkers = 2;

        public sealed class Done
        {
            public ShapeKey Key;
            public int Epoch;
            public SolveResult Result;
            public double Ms;
            /// <summary>The solve threw (Result carries the failure): not cached.</summary>
            public bool Crashed;
        }

        private sealed class Job
        {
            public ShapeKey Key;
            public IBoxSolveInput Input;
            public int Epoch;
            public CultureInfo Culture, UiCulture;
        }

        private readonly object m_Lock = new object();
        private readonly Queue<Job> m_Waiting = new Queue<Job>();
        private readonly ConcurrentQueue<Done> m_Done = new ConcurrentQueue<Done>();
        private readonly HashSet<ShapeKey> m_InFlight = new HashSet<ShapeKey>();
        private readonly int m_MaxWorkers;
        private int m_Running;
        private int m_Epoch;
        private int m_Outstanding;   // submitted in this epoch and not yet drained / dropped

        public BoxSolveQueue(int maxWorkers = DefaultMaxWorkers) { m_MaxWorkers = Math.Max(1, maxWorkers); }

        public int Epoch { get { lock (m_Lock) return m_Epoch; } }

        /// <summary>Jobs of the current epoch submitted and not yet drained.</summary>
        public int Pending { get { lock (m_Lock) return m_Outstanding; } }

        /// <summary>A job for this key is already queued or running (current epoch): no second one is needed.</summary>
        public bool InFlight(ShapeKey key) { lock (m_Lock) return m_InFlight.Contains(key); }

        /// <summary>Queues a solve (main thread). False when the same key is already in flight.</summary>
        public bool Submit(ShapeKey key, IBoxSolveInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            bool start;
            lock (m_Lock)
            {
                if (!m_InFlight.Add(key)) return false;
                m_Waiting.Enqueue(new Job { Key = key, Input = input, Epoch = m_Epoch, Culture = CultureInfo.CurrentCulture, UiCulture = CultureInfo.CurrentUICulture });
                m_Outstanding++;
                start = m_Running < m_MaxWorkers;
                if (start) m_Running++;
            }
            if (start)
            {
                try { ThreadPool.QueueUserWorkItem(_ => Work()); }
                catch { lock (m_Lock) m_Running--; throw; }
            }
            return true;
        }

        private void Work()
        {
            while (true)
            {
                Job job;
                lock (m_Lock)
                {
                    if (m_Waiting.Count == 0) { m_Running--; return; }
                    job = m_Waiting.Dequeue();
                }
                Thread t = Thread.CurrentThread;
                CultureInfo oldC = t.CurrentCulture, oldU = t.CurrentUICulture;
                var done = new Done { Key = job.Key, Epoch = job.Epoch };
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    t.CurrentCulture = job.Culture;
                    t.CurrentUICulture = job.UiCulture;
                    done.Result = job.Input.Solve();
                }
                catch (Exception e)
                {
                    done.Result = new SolveResult { Failure = "solve failed on the worker: " + e.GetType().Name + ": " + e.Message };
                    done.Crashed = true;
                }
                finally
                {
                    try { t.CurrentCulture = oldC; t.CurrentUICulture = oldU; } catch { }
                }
                done.Ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                m_Done.Enqueue(done);
            }
        }

        /// <summary>
        /// Main thread, once per frame: hands every finished result of the current epoch to 'apply' (results of an
        /// epoch before the last Cancel are dropped). Returns how many were handed over.
        /// </summary>
        public int Drain(Action<Done> apply)
        {
            int n = 0;
            while (m_Done.TryDequeue(out Done d))
            {
                lock (m_Lock)
                {
                    if (d.Epoch != m_Epoch) continue;
                    m_InFlight.Remove(d.Key);
                    m_Outstanding--;
                }
                n++;
                apply(d);
            }
            return n;
        }

        /// <summary>Drops every queued job and every result still to come from jobs already running.</summary>
        public void Cancel()
        {
            lock (m_Lock)
            {
                m_Epoch++;
                m_Waiting.Clear();
                m_InFlight.Clear();
                m_Outstanding = 0;
            }
        }

        /// <summary>Tests: waits until no worker runs (true) or the timeout passes (false).</summary>
        public bool WaitIdle(int timeoutMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                lock (m_Lock) if (m_Running == 0 && m_Waiting.Count == 0) return true;
                Thread.Sleep(2);
            }
            return false;
        }
    }

    /// <summary>
    /// The stale-result check: per box (token), the fingerprint of the inputs its last gather saw. A worker result is
    /// applied to a box only when that box still expects exactly that key; a re-gather with other inputs (a road edit
    /// meanwhile), a box removed (Forget) or a Clear (city load) makes the older result stale for it.
    /// </summary>
    public sealed class PendingSolves<T> where T : class
    {
        private readonly Dictionary<T, ShapeKey> m_Expect = new Dictionary<T, ShapeKey>();

        public int Count => m_Expect.Count;

        public void Expect(T token, ShapeKey key) => m_Expect[token] = key;

        public void Forget(T token) => m_Expect.Remove(token);

        public bool IsWaiting(T token) => m_Expect.ContainsKey(token);

        public bool IsCurrent(T token, ShapeKey key) => m_Expect.TryGetValue(token, out ShapeKey k) && k == key;

        /// <summary>The boxes still waiting for this key; they stop waiting (the caller applies the result to each).</summary>
        public List<T> Accept(ShapeKey key)
        {
            var r = new List<T>();
            foreach (var kv in m_Expect) if (kv.Value == key) r.Add(kv.Key);
            foreach (T t in r) m_Expect.Remove(t);
            return r;
        }

        public void Clear() => m_Expect.Clear();
    }

    /// <summary>
    /// JR-T-074 fix 1: which boxes one add / remove rebuilds. A box's own shape does not depend on other boxes (merging is
    /// draw-time, Core/BoxMerge), so: every added box, plus the surviving members of each removed box's drawn group
    /// (BoxMerge group or joint exit-box chain) so that group is redrawn from fresh shapes. Never more than the changed
    /// boxes' groups.
    /// </summary>
    public static class IncrementalRebuild
    {
        /// <param name="oldIds">boxes before the change</param>
        /// <param name="newIds">boxes after the change</param>
        /// <param name="groupOf">old box -> its drawn group id (boxes not in it count as their own group)</param>
        public static List<TId> Plan<TId>(IEnumerable<TId> oldIds, IEnumerable<TId> newIds, IDictionary<TId, int> groupOf)
        {
            var oldSet = new HashSet<TId>(oldIds);
            var newList = new List<TId>(newIds);
            var newSet = new HashSet<TId>(newList);
            var touched = new HashSet<int>();
            foreach (TId o in oldSet)
                if (!newSet.Contains(o) && groupOf != null && groupOf.TryGetValue(o, out int g)) touched.Add(g);
            var r = new List<TId>();
            var seen = new HashSet<TId>();
            foreach (TId n in newList)
            {
                bool added = !oldSet.Contains(n);
                bool mate = !added && groupOf != null && groupOf.TryGetValue(n, out int g) && touched.Contains(g);
                if ((added || mate) && seen.Add(n)) r.Add(n);
            }
            return r;
        }
    }
}
