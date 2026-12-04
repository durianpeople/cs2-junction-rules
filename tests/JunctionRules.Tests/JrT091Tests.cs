using System.IO;
using System.Text.RegularExpressions;

namespace JunctionRules.Tests
{
    // JR-T-091 (1.14.3): step 2 perf (the room scan's stretch map is only set up for carry-on cars) as repo checks.
    internal static partial class Program
    {
        private static void JrT091RepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string wj = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs")));
            string co = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRCarryOn.cs")));

            // --- step 2: no 4 KB zero-fill of the stretch map for cars not in carry-on mode
            Check(!wj.Contains("XMap xmap = default"), "the stretch map is no longer zero-filled for every room scan");
            Check(Regex.IsMatch(wj, @"\[Unity\.Burst\.CompilerServices\.SkipLocalsInit\]\s*private unsafe bool HasRoomPast\("), "Burst skips the room scan's local zero-fill (SkipLocalsInit on HasRoomPast)");
            Check(wj.Contains("XMap* xmap = scan.CarryOnDecides ? XMapBegin(&xmapStore) : null;"), "the map is set up only when CarryOn decides");
            Check(Regex.IsMatch(co, @"XMapBegin\(XMap\* m\)\s*\{\s*m->S\.Clear\(\);\s*return m;\s*\}"), "set-up writes only the list header (Clear), no full zero-fill");
            // every use of the map stays behind CarryOnDecides (null otherwise)
            Check(Regex.Matches(wj, @"AddXStretch\(ref \*xmap").Count == 2 && Regex.Matches(wj, @"scan\.CarryOnDecides\) AddXStretch\(ref \*xmap").Count == 2, "both stretch adds guarded by CarryOnDecides");
            Check(Regex.IsMatch(wj, @"if \(scan\.CarryOnDecides && !scan\.Blocked\) OwnPathControls\([\s\S]*?ref \*xmap\);"), "the map is read (OwnPathControls) only when CarryOn decides");
            // the other address-taken locals of HasRoomPast are still set explicitly (SkipLocalsInit leaves nothing implicit)
            Check(wj.Contains("SightWorld look = default;") && wj.Contains("StopFrames stopFrames = default;") && wj.Contains("PathGate gateData = default;"), "address-taken locals explicitly defaulted");
        }
    }
}
