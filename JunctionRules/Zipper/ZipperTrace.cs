using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-083: the zipper planner's live trace (developer tool, off by default). Switched on only before the game starts,
    /// without the options UI:
    /// <list type="bullet">
    /// <item>environment variable <c>JR_ZIP_TRACE=&lt;file&gt;</c> (Steam launch options prefix, e.g.
    ///   <c>JR_ZIP_TRACE=/home/me/zt.csv CS2MCP_TOKEN=... bash -c '...' -- %command%</c>; a Unix path is mapped to Wine's Z: drive), or</item>
    /// <item>the hidden setting <c>"ZipperTraceFile": "&lt;file&gt;"</c> in JunctionRules.coc (edit with the game closed).</item>
    /// </list>
    /// Optional: <c>JR_ZIP_TRACE_NODE=&lt;node index&gt;[,...]</c> traces only those zipper nodes; <c>JR_ZIP_TRACE_MAXLPS=&lt;n&gt;</c> caps
    /// the lines per real second (default 4000; a pass over the budget is not written, a G row marks it and the replay
    /// resets that group's state there). One CSV file, format in Core/ZipTrace.cs (ZipTraceWriter); opened when a city
    /// loads, appended to, flushed about once a second and on unload.
    /// Off: <see cref="On"/> is false; the planner tests it once per pass and per car where it records (no allocation).
    /// </summary>
    internal static class ZipperTrace
    {
        public const int DefaultMaxLinesPerSecond = 4000;

        /// <summary>True while the trace file is open.</summary>
        public static bool On;

        private static bool s_Tried;
        private static StreamWriter s_File;
        private static ZipTraceWriter s_W;
        private static HashSet<int> s_Nodes;
        private static int s_MaxLps = DefaultMaxLinesPerSecond;
        private static readonly Stopwatch s_Clock = new Stopwatch();
        private static long s_Second = -1;
        private static int s_LinesThisSecond;
        private static long s_LastFlushMs;
        public static long Lines, Skipped;

        public static ZipTraceWriter W => s_W;

        /// <summary>A Unix path ("/home/...") as Wine sees it (Z:\home\...); anything else unchanged.</summary>
        public static string WinePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            path = path.Trim().Trim('"');
            return path.StartsWith("/", StringComparison.Ordinal) ? "Z:" + path.Replace('/', '\\') : path;
        }

        /// <summary>Opens the trace once (env JR_ZIP_TRACE first, then the hidden setting); never throws.</summary>
        public static void Init()
        {
            if (s_Tried) return;
            s_Tried = true;
            try
            {
                string path = Environment.GetEnvironmentVariable("JR_ZIP_TRACE");
                if (string.IsNullOrWhiteSpace(path)) path = Mod.Settings?.ZipperTraceFile;
                if (string.IsNullOrWhiteSpace(path)) return;
                path = WinePath(path);
                string nodes = Environment.GetEnvironmentVariable("JR_ZIP_TRACE_NODE");
                if (!string.IsNullOrWhiteSpace(nodes))
                {
                    s_Nodes = new HashSet<int>();
                    foreach (string part in nodes.Split(',', ';', ' '))
                        if (int.TryParse(part.Trim(), out int ni)) s_Nodes.Add(ni);
                }
                if (int.TryParse(Environment.GetEnvironmentVariable("JR_ZIP_TRACE_MAXLPS"), out int lps) && lps > 0) s_MaxLps = lps;
                bool fresh = !File.Exists(path) || new FileInfo(path).Length == 0;
                s_File = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false), 1 << 16);
                s_W = new ZipTraceWriter(s_File, fresh);
                s_Clock.Start();
                On = true;
                ZipperBridge.TraceOn = true;
                Mod.log.Info($"zipper trace ON: {path} (nodes {(s_Nodes == null ? "all" : string.Join(",", s_Nodes))}, at most {s_MaxLps} lines/s)");
            }
            catch (Exception e)
            {
                On = false;
                ZipperBridge.TraceOn = false;
                try { Mod.log.Error(e, "zipper trace: could not open the trace file (trace off)"); } catch { }
            }
        }

        /// <summary>True when node <paramref name="nodeIndex"/> is traced.</summary>
        public static bool Traces(int nodeIndex) => On && (s_Nodes == null || s_Nodes.Contains(nodeIndex));

        /// <summary>Reserves <paramref name="lines"/> lines of this second's budget (false: over budget, counted as skipped).</summary>
        public static bool Budget(int lines)
        {
            long sec = s_Clock.ElapsedMilliseconds / 1000;
            if (sec != s_Second) { s_Second = sec; s_LinesThisSecond = 0; }
            if (s_LinesThisSecond + lines > s_MaxLps) { Skipped += lines; return false; }
            s_LinesThisSecond += lines;
            Lines += lines;
            return true;
        }

        /// <summary>An R row (the group's planner state was reset); never throws.</summary>
        public static void Reset(uint frame, string group, string why)
        {
            if (!On) return;
            try { s_W.Reset(frame, group, why); } catch (Exception e) { Fail(e); }
        }

        /// <summary>Flushes about once a second (end of a planner pass).</summary>
        public static void MaybeFlush()
        {
            if (!On) return;
            long ms = s_Clock.ElapsedMilliseconds;
            if (ms - s_LastFlushMs < 1000) return;
            s_LastFlushMs = ms;
            try { s_File.Flush(); } catch (Exception e) { Fail(e); }
        }

        public static void Flush()
        {
            if (!On) return;
            try { s_File.Flush(); } catch (Exception e) { Fail(e); }
        }

        public static void Fail(Exception e)
        {
            On = false;
            ZipperBridge.TraceOn = false;
            try { s_File?.Dispose(); } catch { }
            s_File = null;
            s_W = null;
            try { Mod.log.Error(e, "zipper trace failed (trace off)"); } catch { }
        }

        public static void Close()
        {
            if (!On) return;
            On = false;
            ZipperBridge.TraceOn = false;
            try { s_File.Flush(); s_File.Dispose(); } catch { }
            s_File = null;
            s_W = null;
        }
    }
}
