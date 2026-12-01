// JR-T-088 step 3a: the divergence test (Core PathFollow). Keys: 1x = road edges, 9 = the box node.
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal struct T088Keys : IOwnerPath
    {
        public long[] K;
        public int Count => K == null ? 0 : K.Length;
        public long Get(int i) => K[i];
        public static T088Keys Of(params long[] k) => new T088Keys { K = k };
    }

    internal static partial class Program
    {
        private static PathFollowKind T088Follow(long[] x, int exit, long[] o)
        {
            var a = T088Keys.Of(x);
            var b = T088Keys.Of(o);
            return PathFollow.Compare(ref a, exit, ref b);
        }

        private static void JrT088PathFollowTests()
        {
            // x: approach 10, box 9, exit 11, then 12
            long[] x = { 10, 9, 11, 12 };
            Check(T088Follow(x, 2, new long[] { 10, 9, 11, 12 }) == PathFollowKind.Follows, "3a: same path follows");
            Check(T088Follow(x, 2, new long[] { 10, 9, 11, 13 }) == PathFollowKind.Follows, "3a: turns off after the exit = follows (takes the room)");
            Check(T088Follow(x, 2, new long[] { 10, 9, 14 }) == PathFollowKind.Leaves, "3a: other exit from the box leaves");
            Check(T088Follow(x, 2, new long[] { 9, 14 }) == PathFollowKind.Leaves, "3a: in the box, other exit leaves");
            Check(T088Follow(x, 2, new long[] { 10, 15 }) == PathFollowKind.Leaves, "3a: turns off before the box leaves");
            Check(T088Follow(x, 2, new long[] { 9, 11 }) == PathFollowKind.Follows, "3a: in the box, same exit follows");
            Check(T088Follow(x, 2, new long[] { 11, 12 }) == PathFollowKind.Follows, "3a: already at the exit follows");
            Check(T088Follow(x, 2, new long[] { 10, 9 }) == PathFollowKind.Unknown, "3a: path ends in the box = unknown");
            Check(T088Follow(x, 2, new long[] { 10 }) == PathFollowKind.Unknown, "3a: no path = unknown");
            Check(T088Follow(x, 2, new long[] { 20, 9, 14 }) == PathFollowKind.Unknown, "3a: not on the car's path = unknown");
            Check(T088Follow(x, 2, new long[0]) == PathFollowKind.Unknown, "3a: empty = unknown");
            // master lanes / several lanes of one owner count once
            Check(T088Follow(x, 2, new long[] { 10, 10, 9, 9, 11 }) == PathFollowKind.Follows, "3a: repeated owners count once");
            Check(T088Follow(new long[] { 10, 10, 9, 9, 11 }, 4, new long[] { 10, 9, 14 }) == PathFollowKind.Leaves, "3a: repeated x owners, leaves");
            Check(T088Follow(x, 2, new long[] { 0, 9, 11 }) == PathFollowKind.Unknown, "3a: key 0 = unknown");
            // exit index
            var xs = T088Keys.Of(10, 9, 9, 11, 12);
            Check(PathFollow.ExitIndex(ref xs, 1, 9) == 3, "3a: exit = first owner past the box node");
            Check(PathFollow.ExitIndex(ref xs, 0, 9) == 3, "3a: band joined to the junction box: exit past the node");
            Check(PathFollow.ExitIndex(ref xs, 0, 0) == 0, "3a: band on an edge lane: exit = its own lane");
            var xe = T088Keys.Of(10, 9);
            Check(PathFollow.ExitIndex(ref xe, 1, 9) == -1, "3a: path ends in the box: exit unknown");
            Check(T088Follow(x, -1, new long[] { 10, 15 }) == PathFollowKind.Unknown, "3a: unknown exit = unknown");
            // band (exit = the lane itself): anyone on the lane follows; anyone behind who turns off before leaves
            Check(T088Follow(new long[] { 10, 11 }, 0, new long[] { 10, 15 }) == PathFollowKind.Follows, "3a: band: on the lane = follows");
            Check(T088Follow(new long[] { 30, 10, 11 }, 1, new long[] { 30, 31 }) == PathFollowKind.Leaves, "3a: band: turns off before the lane = leaves");
        }
    }
}
