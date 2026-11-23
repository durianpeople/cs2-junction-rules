// Generated from live read-only cs2 CLI reads on 23 Nov 2026 (game running 1.5.0; node 117806:1 this session):
// cs2_road_outline at the node (slice curves m_Left.m_Left / m_Left.m_Right / m_Right.m_Right / m_Right.m_Left control points
// a-d, a = the mouth; node composition sync offsets and node-end sync targets per half) and cs2_junction_lanes curves:true
// (the non-unsafe car connection curves, for the conflict point). Footways per arm, yield flags and box starts as the
// mod's 1.5.0 "saved junction box" log line gives them (1|1 yielding, 3.5|3.5, 5|5; one stop line on arm 1, box start
// +0.5 m). The live 1.5.0 box was a 23.3 m2 sliver (5 points).
// Arm order = the log's (ConnectedEdge order): 1 Bellwood Lane (Alley 8 m), 2 Fernbrook Street SE, 3 Fernbrook Street NW.
namespace JunctionRules.Tests
{
    internal static class LiveFixturesJrT046
    {
        public static readonly double[] BellwoodCentre = { 1050.82, 642.72 };
        /// <summary>The live 1.5.0 box (cs2_yellow_boxes outline, x z), 23.29 m2.</summary>
        public static readonly double[] BellwoodLiveBox = { 1042.28, 638.88, 1042.78, 638.53, 1047.83, 640.37, 1054.97, 645.98, 1053.68, 647.1 };
        public static readonly G5LiveArm[] BellwoodArms = new[]
        {
            new G5LiveArm("Bellwood Lane (Alley)",
                new double[] { 1040.11, 613.14, 642.33, 1040.62, 613.17, 642.52, 1041.13, 613.23, 642.78, 1041.36, 613.29, 643.27 },
                new double[] { 1041.5, 613.14, 638.58, 1044.3, 613.3, 639.61, 1047.09, 613.31, 641.15, 1048.29, 613.3, 643.89 },
                new double[] { 1042.88, 613.14, 634.83, 1044.41, 613.23, 635.39, 1045.91, 613.21, 636.08, 1047.53, 613.18, 636.33 },
                new double[] { 1041.5, 613.14, 638.58, 1044.78, 613.32, 639.79, 1048, 613.27, 641.27, 1051.46, 613.22, 641.79 },
                1.0, 1.0, true,
                new double[] { 0, 0.15, 0.25, 1 }, new double[] { 0, 0.4647, 0.5277, 1 }, new double[] { 0, 0.75, 0.85, 1 }, new double[] { 0.1433, 0.6067, 0.6685, 1 }, null),
            new G5LiveArm("Fernbrook Street SE",
                new double[] { 1049.56, 613.16, 635.9, 1049.11, 613.16, 636.48, 1048.25, 613.17, 636.44, 1047.53, 613.18, 636.33 },
                new double[] { 1055.85, 613.16, 640.84, 1054.87, 613.16, 642.09, 1053.03, 613.2, 642.03, 1051.46, 613.22, 641.79 },
                new double[] { 1062.14, 613.16, 645.79, 1060.92, 613.16, 647.35, 1059.4, 613.18, 648.64, 1057.9, 613.22, 649.94 },
                new double[] { 1055.85, 613.16, 640.84, 1054.63, 613.16, 642.4, 1053.12, 613.18, 643.68, 1051.63, 613.22, 644.97 },
                3.5, 3.5, false,
                new double[] { 0, 0.3875, 0.4375, 0.8125 }, new double[] { 0, 0.3315, 0.3933, 0.8567 }, new double[] { 0.1875, 0.5625, 0.6125, 1 }, new double[] { 0.0937, 0.4687, 0.5187, 1 }, null),
            new G5LiveArm("Fernbrook Street NW",
                new double[] { 1053.75, 613.36, 654.15, 1054.92, 613.31, 652.55, 1056.41, 613.26, 651.23, 1057.9, 613.22, 649.94 },
                new double[] { 1047.49, 613.36, 649.16, 1048.66, 613.31, 647.57, 1050.14, 613.26, 646.26, 1051.63, 613.22, 644.97 },
                new double[] { 1041.23, 613.36, 644.17, 1041.42, 613.35, 643.91, 1041.49, 613.32, 643.57, 1041.36, 613.29, 643.27 },
                new double[] { 1047.49, 613.36, 649.16, 1048.62, 613.31, 647.62, 1049.06, 613.3, 645.63, 1048.29, 613.3, 643.89 },
                5.0, 5.0, false,
                new double[] { 0, 0.575, 0.625, 1 }, new double[] { 0, 0.4813, 0.5313, 0.9063 }, new double[] { 0, 0.375, 0.425, 1 }, new double[] { 0, 0.4723, 0.5353, 1 }, null),
        };
        public static readonly LivePath[] BellwoodPaths = new[]
        {
            new LivePath("139690:1/5", "237000:1/6", new double[] { 1040.98, 612.94, 639.99, 1045.87, 613.21, 641.79, 1052.76, 612.95, 644.78, 1055.85, 612.96, 640.84 }),
            new LivePath("236994:1/5", "237000:1/6", new double[] { 1048.67, 613.16, 650.09, 1050.97, 613.06, 646.95, 1053.44, 612.95, 643.91, 1055.85, 612.96, 640.84 }),
            new LivePath("236994:1/5", "237000:1/7", new double[] { 1048.67, 613.16, 650.09, 1051.05, 613.05, 646.85, 1055.72, 612.95, 645.86, 1058.21, 612.96, 642.7 }),
            new LivePath("237000:1/5", "236994:1/6", new double[] { 1053.49, 612.96, 638.99, 1051.08, 612.95, 642.05, 1048.63, 613.06, 645.08, 1046.32, 613.16, 648.22 }),
            new LivePath("236994:1/5", "236994:1/6", new double[] { 1048.67, 613.16, 650.09, 1049.85, 613.11, 648.48, 1047.5, 613.11, 646.61, 1046.32, 613.16, 648.22 }),
            new LivePath("139690:1/5", "236994:1/6", new double[] { 1040.98, 612.94, 639.99, 1045.2, 613.17, 641.54, 1048.98, 613.04, 644.6, 1046.32, 613.16, 648.22 }),
            new LivePath("237000:1/5", "139690:1/6", new double[] { 1053.49, 612.96, 638.99, 1051.74, 612.95, 641.22, 1045.7, 613.15, 638.53, 1042.02, 612.94, 637.17 }),
        };
    }
}
