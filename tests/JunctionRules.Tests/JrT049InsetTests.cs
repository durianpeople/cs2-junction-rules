using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-049 (owner ruling 23 Nov 2026): setting "Building shadow inset" (m, default 2, 0-5 step 0.5). Every building
    /// footprint used for sight is inset by it on every side, in the module (Core SightView.BuildingShadow), for the box and
    /// every give-way alike; a footprint no larger than twice the inset casts no shadow; 0 = the full lot (1.6.0-gap).
    /// </summary>
    internal static partial class Program
    {
        private static void JrT049InsetTests()
        {
            // ======== the rule: a 10 x 10 lot centred at (0, 0) (x -5..5, z -5..5), facing north
            bool Shadow(float ax, float az, float bx, float bz, float inset, float fx = 0f, float fz = 1f)
                => SightView.BuildingShadow(ax, az, bx, bz, 0f, 0f, fx, fz, -5f, 5f, -5f, 5f, inset);
            // a line 1.5 m in from each side (between the lot edge and the 2 m inset box) and one 2.5 m in (inside the inset box)
            bool eachSide = true;
            foreach (int side in new[] { 0, 1, 2, 3 })
            {
                float o = 3.5f, i = 2.5f;   // |offset| from the centre: 3.5 = 1.5 m in from the edge; 2.5 = 0.5 m inside the inset box
                bool lotHit, insetOuter, insetInner;
                if (side < 2)   // east / west side: north-south lines at x = +-o
                {
                    float s = side == 0 ? 1f : -1f;
                    lotHit = Shadow(s * o, -20f, s * o, 20f, 0f); insetOuter = Shadow(s * o, -20f, s * o, 20f, 2f); insetInner = Shadow(s * i, -20f, s * i, 20f, 2f);
                }
                else            // north / south side: east-west lines at z = +-o
                {
                    float s = side == 2 ? 1f : -1f;
                    lotHit = Shadow(-20f, s * o, 20f, s * o, 0f); insetOuter = Shadow(-20f, s * o, 20f, s * o, 2f); insetInner = Shadow(-20f, s * i, 20f, s * i, 2f);
                }
                eachSide &= lotHit && !insetOuter && insetInner;
            }
            Check(eachSide, "inset: applied on each side (a line 1.5 m inside the lot edge is blocked by the lot, clear with 2 m; 0.5 m inside the inset box still blocked)");
            // turned with the building (30 degrees): the same in the building's own frame
            float c30 = (float)Math.Cos(Math.PI / 6), s30 = (float)Math.Sin(Math.PI / 6);
            // local x = 3.5 line, local z -20..20 -> world (x cos + z sin, -x sin + z cos) for forward (sin, cos)
            float Wx(float lx, float lz) => lx * c30 + lz * s30;
            float Wz(float lx, float lz) => -lx * s30 + lz * c30;
            Check(Shadow(Wx(3.5f, -20f), Wz(3.5f, -20f), Wx(3.5f, 20f), Wz(3.5f, 20f), 0f, s30, c30) && !Shadow(Wx(3.5f, -20f), Wz(3.5f, -20f), Wx(3.5f, 20f), Wz(3.5f, 20f), 2f, s30, c30),
                "inset: in the building's own frame (a turned building)");

            // ======== zero size: a footprint no larger than twice the inset casts no shadow (never below a zero-size box)
            bool Small(float w, float d, float inset) => SightView.BuildingShadow(0f, -20f, 0f, 20f, 0f, 0f, 0f, 1f, -0.5f * w, 0.5f * w, -0.5f * d, 0.5f * d, inset);
            Check(!Small(4f, 10f, 2f) && !Small(10f, 4f, 2f) && !Small(3f, 10f, 2f) && !Small(1f, 1f, 0.5f) && Small(4.2f, 10f, 2f) && Small(4f, 10f, 0f) && Small(1f, 1f, 0f),
                "inset: a footprint exactly or less than twice the inset wide or deep casts no shadow; just larger still does; inset 0 keeps every lot");

            // ======== 0 = the lot as before (SightLine.SightBlocked, the 1.6.0-gap building test), random lines and boxes
            var r = new Random(4901);
            int diff = 0;
            for (int k = 0; k < 20000; k++)
            {
                float ax = (float)r.NextDouble() * 60f - 30f, az = (float)r.NextDouble() * 60f - 30f, bx = (float)r.NextDouble() * 60f - 30f, bz = (float)r.NextDouble() * 60f - 30f;
                float ang = (float)(r.NextDouble() * Math.PI * 2), hw = 0.2f + (float)r.NextDouble() * 12f, hd = 0.2f + (float)r.NextDouble() * 12f;
                float cx = (float)r.NextDouble() * 20f - 10f, cz = (float)r.NextDouble() * 20f - 10f, fx = (float)Math.Sin(ang), fz = (float)Math.Cos(ang);
                if (SightView.BuildingShadow(ax, az, bx, bz, cx, cz, fx, fz, -hw, hw, -hd, hd, 0f) != SightLine.SightBlocked(ax, az, bx, bz, cx, cz, fx, fz, -hw, hw, -hd, hd)) diff++;
            }
            Check(diff == 0, $"inset 0 = the full lot exactly as before (20000 random lines and boxes, {diff} differ)");

            // ======== the tuning: default 2 m packs to 0; every slider position round-trips; the view takes it
            bool rt = true;
            for (int h = 0; h <= 10; h++) rt &= LookTuning.BuildingInset(LookTuning.Pack(100f, 18, 2f, false, h * 0.5f)) == h * 0.5f;
            Check(LookTuning.Pack(100f, 18, 2f, false, 2f) == 0 && LookTuning.BuildingInset(0) == 2f && rt
                && LookTuning.BuildingInset(LookTuning.Pack(100f, 18, 2f, false, 9f)) == 5f && LookTuning.BuildingInset(LookTuning.Pack(100f, 18, 2f, false, -1f)) == 0f
                && LookTuning.SightMetres(LookTuning.Pack(150f, 18, 2f, true, 0f)) == 150f && LookTuning.AllVehiclesBlock(LookTuning.Pack(150f, 18, 2f, true, 0f)),
                "tuning: inset default 2 m = 0 bits; 0..5 m in 0.5 m steps round-trip; clamps; other fields untouched");
            SightView tv = SightView.Begin(0), t0 = SightView.Begin(LookTuning.Pack(100f, 18, 2f, false, 0f));
            Check(tv.BuildingInset == 2f && tv.Radius == 100f && !tv.AllBlock && t0.BuildingInset == 0f, "the module's view takes the inset from the tuning (default 2 m)");

            // ======== give-way uses it: the F4 corner lot (x -40..-3, z -30..2), a car 15 m before the conflict
            var lot = new BoxLines { Boxes = Lot(-40f, -3f, -30f, 2f) };
            var noM = new ListMoving();
            SightView g0 = EyeAt(0f, 0f), g2 = EyeAt(0f, 0f);
            g2.BuildingInset = 2f;
            VehicleBox car15 = Veh(-17f - 2.1f, 3.5f, 1f, 0f, 4.2f);
            Check(!GiveWaySight.Reads(ref g0, ref lot, ref noM, car15, 9, 1, 15f) && GiveWaySight.Reads(ref g2, ref lot, ref noM, car15, 9, 1, 15f) && g2.HiddenBuildingCount == 0,
                "give-way: the corner lot hides the car 15 m out with the full lot (not waited for); with the 2 m inset the line passes the front garden: seen, waited for");

            // ======== the box uses it: a small shed (1.3 x 1.0 m) beside the road past a lorry on a bend hides the road at inset
            // 0 (the lorry is held at its front); with the 2 m inset it casts no shadow: the road past the lorry is seen free
            void East(float s, out float x, out float z) { x = 16f + (s - 13f); z = 20f; }
            RoomScan Bend(float inset)
            {
                RoomScan rs = EyeScan(16.5f);
                rs.Sight.BuildingInset = inset;
                rs.Add(1f, 12f, 10f, 3, 1, 10f, true, VehicleBox.At(10f, 21f, 1f, 0f, -1.25f, 1.25f, -6f, 6f));
                var shed = new BoxLines { Boxes = new[] { 16.15f, 17f, 0f, 1f, -0.65f, 0.65f, -0.5f, 0.5f } };
                for (float s = 14f; ; s += RoomScan.CapSampleStep)
                {
                    float t = s > 100f ? 100f : s;
                    East(t, out float px, out float pz);
                    rs.PathPoint(ref shed, t, px, pz);
                    if (t >= 100f || !rs.CapsPending) break;
                }
                rs.FinishLookPast();
                return rs;
            }
            RoomScan b0 = Bend(0f), b2 = Bend(2f);
            Check(!b0.HasRoom && b0.BlockerIndex == 3 && b2.HasRoom && b2.CapsJudged == 0,
                "box: the shed hides the road past the lorry with the full lot (held); with the 2 m inset it casts no shadow (X goes)");

            // ======== wiring: one module, both sites, the job's building walk, settings
            string root = RepoRoot();
            string js = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string set = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string core = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Core", "Sight.cs"));
            Check(wj.Contains("scan.Sight = SightView.Begin(m_Tuning);") && js.Contains("m_GwSight = SightView.Begin(m_Tuning);")
                && js.Contains("if (SightView.BuildingShadow(A.x, A.y, B.x, B.y, tr.m_Position.x, tr.m_Position.z, f.x, f.z,") && js.Contains("g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z, Inset)) Hit = true;")
                && core.Contains("if (!buildings.LineClear(m_EyeX, m_EyeZ, tx, tz, BuildingInset)) return HiddenByBuilding;"),
                "wiring: box and give-way views both from SightView.Begin(tuning); the job's building walk applies the module's inset rule");
            Check(set.Contains("public float BuildingShadowInset { get; set; }") && set.Contains("[SettingsUISlider(min = LookTuning.InsetMin, max = LookTuning.InsetMax, step = LookTuning.InsetStep, unit = \"floatSingleFraction\")]")
                && set.Contains("BuildingShadowInset = LookTuning.DefaultInset;") && set.Contains("BoxViewBlockers == BoxViewBlockers.AllVehicles, BuildingShadowInset)")
                && set.Contains("GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BuildingShadowInset)), \"Building shadow inset (m)\"")
                && set.Contains("GetOptionDescLocaleID(nameof(JunctionRulesSettings.BuildingShadowInset))")
                && LookTuning.InsetMin == 0f && LookTuning.InsetMax == 5f && LookTuning.InsetStep == 0.5f && LookTuning.DefaultInset == 2f,
                "settings: \"Building shadow inset (m)\" 0-5 m step 0.5, default 2, label + description, packed into the tuning (next step)");
        }
    }
}
