using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace JunctionRules.Tests.ZipSim
{
    /// <summary>One trajectory sample: time (s), car, source lane (-1 = unknown), distance to the merge point (m), lateral
    /// offset (m, NaN = none), speed (m/s).</summary>
    public struct TrajSample
    {
        public double T;
        public string Car;
        public int Lane;
        public float D, Lat, V;
    }

    /// <summary>Summary statistics compared between a live recording and a simulator run.</summary>
    public sealed class TrajStats
    {
        public int Samples, Cars;
        public double FreeSpeed;        // median speed of cars 60-150 m before the merge (m/s)
        public double AccelP95, DecelP95;   // per-car speed change per second between consecutive samples (m/s^2)
        public double SpacingMedian;    // same-lane front-to-front spacing at one moment, cars within 150 m (m)
        public double FlowPerMin;       // cars past d = 5 m per minute

        public string Row() => string.Format(CultureInfo.InvariantCulture,
            "samples {0}, cars {1}, free speed {2:0.0} m/s, accel p95 {3:0.0}, decel p95 {4:0.0} m/s2, spacing median {5:0.0} m, flow {6:0.0}/min",
            Samples, Cars, FreeSpeed, AccelP95, DecelP95, SpacingMedian, FlowPerMin);
    }

    /// <summary>
    /// JR-T-079 calibration hook. Reads trajectories in either format:
    ///   recorder CSV: frame,car,dist,lat,lane,speed (zrec.py; 60 frames/s; lane is re-derived from lat because the
    ///                 recorder's split is unreliable);
    ///   simulator CSV: t,id,lane,type,d,v,cap,kind (this harness, JR_ZIPSIM_CSV).
    /// and compares them with <see cref="Compare"/> (largest relative error over the summary statistics).
    /// </summary>
    public static class ZipSimCalibration
    {
        public static List<TrajSample> Load(string path) => Parse(File.ReadAllLines(path));

        public static List<TrajSample> Parse(IList<string> lines)
        {
            var list = new List<TrajSample>();
            if (lines.Count == 0) return list;
            string[] h = lines[0].Trim().Split(',');
            int Col(string n) => Array.IndexOf(h, n);
            bool rec = Col("frame") >= 0;
            int cT = rec ? Col("frame") : Col("t"), cCar = rec ? Col("car") : Col("id"), cD = rec ? Col("dist") : Col("d");
            int cV = rec ? Col("speed") : Col("v"), cLat = Col("lat"), cLane = Col("lane");
            CultureInfo ci = CultureInfo.InvariantCulture;
            for (int i = 1; i < lines.Count; i++)
            {
                string[] f = lines[i].Split(',');
                if (f.Length < h.Length) continue;
                var s = new TrajSample
                {
                    T = double.Parse(f[cT], ci) / (rec ? 60.0 : 1.0),
                    Car = f[cCar],
                    D = float.Parse(f[cD], ci),
                    V = float.Parse(f[cV], ci),
                    Lat = cLat >= 0 ? float.Parse(f[cLat], ci) : float.NaN,
                    Lane = -1,
                };
                if (!rec && cLane >= 0) s.Lane = int.Parse(f[cLane], ci);
                list.Add(s);
            }
            if (rec) AssignLanesFromLat(list);
            return list;
        }

        /// <summary>Two lanes from the lateral offset: each car's median lat, split at the widest gap between car medians.</summary>
        public static void AssignLanesFromLat(List<TrajSample> list)
        {
            var lats = new Dictionary<string, List<float>>();
            foreach (TrajSample s in list)
            {
                if (float.IsNaN(s.Lat)) continue;
                if (!lats.TryGetValue(s.Car, out var l)) lats[s.Car] = l = new List<float>();
                l.Add(s.Lat);
            }
            var med = new Dictionary<string, float>();
            foreach (var kv in lats) { kv.Value.Sort(); med[kv.Key] = kv.Value[kv.Value.Count / 2]; }
            var all = new List<float>(med.Values);
            all.Sort();
            float split = 0f, best = -1f;
            for (int i = 1; i < all.Count; i++)
                if (all[i] - all[i - 1] > best && (all.Count < 20 || (i > all.Count / 10 && i < all.Count * 9 / 10))) { best = all[i] - all[i - 1]; split = 0.5f * (all[i] + all[i - 1]); }
            for (int i = 0; i < list.Count; i++)
            {
                TrajSample s = list[i];
                if (med.TryGetValue(s.Car, out float m)) s.Lane = m < split ? 0 : 1;
                list[i] = s;
            }
        }

        /// <summary>JR-T-077d (main 29 Nov): speed by distance to the merge point in <paramref name="band"/> m bands up to
        /// <paramref name="max"/> m: per band "lo-hi mean/p10 (n)" (m/s), nearest band first.</summary>
        public static string Profile(List<TrajSample> samples, float band = 10f, float max = 150f)
        {
            int nb = (int)Math.Ceiling(max / band);
            var bins = new List<float>[nb];
            for (int i = 0; i < nb; i++) bins[i] = new List<float>();
            foreach (TrajSample x in samples)
                if (x.D >= 0f && x.D < max) bins[Math.Min(nb - 1, (int)(x.D / band))].Add(x.V);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < nb; i++)
            {
                List<float> b = bins[i];
                b.Sort();
                double mean = 0; foreach (float v in b) mean += v;
                mean = b.Count > 0 ? mean / b.Count : double.NaN;
                float p10 = b.Count > 0 ? b[Math.Min(b.Count - 1, (int)(0.1 * b.Count))] : float.NaN;
                sb.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}{1:0}-{2:0} {3:0.0}/{4:0.0} (n{5})",
                    i == 0 ? "" : " | ", i * band, (i + 1) * band, mean, p10, b.Count));
            }
            return sb.ToString();
        }

        /// <summary>Only the cars that reach the merge point (d &lt;= 5 m): the cars of the zipper group, as the planner sees them.</summary>
        public static List<TrajSample> GroupCars(List<TrajSample> samples)
        {
            var last = new Dictionary<string, TrajSample>();
            var pass = new HashSet<string>();
            foreach (TrajSample s in samples)
            {
                if (s.D <= PassAt) pass.Add(s.Car);
                if (!last.TryGetValue(s.Car, out TrajSample l) || s.T > l.T) last[s.Car] = s;
            }
            foreach (TrajSample l in last.Values) if (LeavesPastMerge(l)) pass.Add(l.Car);
            return samples.FindAll(s => pass.Contains(s.Car) && s.Lane >= 0);
        }

        /// <summary>The merge point the group and flow are measured at (m).</summary>
        public const float PassAt = 5f;
        /// <summary>The longest sampling step (s): the recorder writes every 16-18 frames.</summary>
        public const double MaxStep = 18.0 / 60.0;

        /// <summary>
        /// A car whose last sample is short of the merge point but whose next step would cross it: at 27 m/s a car moves about
        /// 8 m per 17-frame sample, so it can leave the recorded area (d >= 0) without a sample inside d &lt;= 5.
        /// </summary>
        private static bool LeavesPastMerge(TrajSample last) => last.D > PassAt && last.D - last.V * MaxStep <= PassAt;

        /// <summary>
        /// The recorded arrivals per lane (calibration replay): each group car's first sample as (time since the recording's
        /// first frame + offset, d, v). laneCount lanes; cars on unknown lanes are skipped.
        /// </summary>
        public static List<(float T, float D, float V)>[] Arrivals(List<TrajSample> group, int laneCount, double t0, float offset)
        {
            var first = new Dictionary<string, TrajSample>();
            foreach (TrajSample s in group) if (!first.TryGetValue(s.Car, out TrajSample f) || s.T < f.T) first[s.Car] = s;
            var arr = new List<(float, float, float)>[laneCount];
            for (int i = 0; i < laneCount; i++) arr[i] = new List<(float, float, float)>();
            foreach (TrajSample f in first.Values)
                if (f.Lane >= 0 && f.Lane < laneCount) arr[f.Lane].Add(((float)(f.T - t0) + offset, f.D, f.V));
            return arr;
        }

        public static TrajStats Stats(List<TrajSample> samples)
        {
            var st = new TrajStats { Samples = samples.Count };
            var byCar = new Dictionary<string, List<TrajSample>>();
            var byT = new SortedDictionary<double, List<TrajSample>>();
            foreach (TrajSample s in samples)
            {
                if (!byCar.TryGetValue(s.Car, out var l)) byCar[s.Car] = l = new List<TrajSample>();
                l.Add(s);
                if (!byT.TryGetValue(s.T, out var m)) byT[s.T] = m = new List<TrajSample>();
                m.Add(s);
            }
            st.Cars = byCar.Count;
            var free = new List<double>();
            var acc = new List<double>();
            var dec = new List<double>();
            int passed = 0;
            foreach (var l in byCar.Values)
            {
                l.Sort((a, b) => a.T.CompareTo(b.T));
                for (int i = 0; i < l.Count; i++)
                {
                    if (l[i].D >= 60f && l[i].D <= 150f) free.Add(l[i].V);
                    if (i == 0) continue;
                    double dt = l[i].T - l[i - 1].T;
                    if (dt <= 0 || dt > 1.0) continue;
                    double a = (l[i].V - l[i - 1].V) / dt;
                    if (a > 0) acc.Add(a); else if (a < 0) dec.Add(-a);
                    if (l[i - 1].D > PassAt && l[i].D <= PassAt) passed++;
                }
                if (l.Count > 1 && l[0].D > PassAt && LeavesPastMerge(l[l.Count - 1])) passed++;
            }
            var spacing = new List<double>();
            foreach (var m in byT.Values)
            {
                for (int lane = 0; lane < 3; lane++)
                {
                    var ds = new List<float>();
                    foreach (TrajSample s in m) if (s.Lane == lane && s.D > 0f && s.D <= 150f) ds.Add(s.D);
                    ds.Sort();
                    for (int i = 1; i < ds.Count; i++) spacing.Add(ds[i] - ds[i - 1]);
                }
            }
            st.FreeSpeed = Pct(free, 0.5);
            st.AccelP95 = Pct(acc, 0.95);
            st.DecelP95 = Pct(dec, 0.95);
            st.SpacingMedian = Pct(spacing, 0.5);
            double minutes = byT.Count > 1 ? (Last(byT.Keys) - First(byT.Keys)) / 60.0 : 0;
            st.FlowPerMin = minutes > 0 ? passed / minutes : 0;
            return st;
        }

        /// <summary>Largest relative error of the simulator's statistics against the recording's (0 = identical).</summary>
        public static double Compare(TrajStats rec, TrajStats sim, out string detail)
        {
            double worst = 0;
            var parts = new List<string>();
            void One(string n, double r, double s)
            {
                double e = r == 0 && s == 0 ? 0 : Math.Abs(s - r) / Math.Max(1e-6, Math.Abs(r));
                worst = Math.Max(worst, e);
                parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} rec {1:0.0} sim {2:0.0} ({3:0%})", n, r, s, e));
            }
            One("free speed", rec.FreeSpeed, sim.FreeSpeed);
            One("decel p95", rec.DecelP95, sim.DecelP95);
            One("accel p95", rec.AccelP95, sim.AccelP95);
            One("spacing", rec.SpacingMedian, sim.SpacingMedian);
            One("flow", rec.FlowPerMin, sim.FlowPerMin);
            detail = string.Join("; ", parts);
            return worst;
        }

        private static double Pct(List<double> v, double q)
        {
            if (v.Count == 0) return 0;
            v.Sort();
            return v[(int)Math.Round(q * (v.Count - 1))];
        }

        private static double First(IEnumerable<double> k) { foreach (double x in k) return x; return 0; }
        private static double Last(IEnumerable<double> k) { double r = 0; foreach (double x in k) r = x; return r; }
    }
}
