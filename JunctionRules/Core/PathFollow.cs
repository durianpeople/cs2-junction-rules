// JR-T-088 step 3a (owner's carry-on rule): does another vehicle follow the car's path through the box to its exit room?
// Pure, Burst-compatible: compares two sequences of lane OWNER keys (a road edge or a junction node; the game's
// navigation buffers may hold master lanes, so lanes are compared by owner). Consecutive equal keys count once.
namespace JunctionRules.Core
{
    /// <summary>JR-T-088: what another vehicle's own path says about the car's exit room.</summary>
    public enum PathFollowKind : byte
    {
        /// <summary>Its path is not known far enough (or it is not on the car's path): counts as following.</summary>
        Unknown = 0,
        /// <summary>It drives the car's path up to and including the car's exit (or is already there).</summary>
        Follows = 1,
        /// <summary>It leaves the car's path before or at the box, before the car's exit room: it takes none of that room.</summary>
        Leaves = 2,
    }

    /// <summary>A sequence of lane owner keys along a path, nearest first (job: a FixedList; tests: an array).</summary>
    public interface IOwnerPath
    {
        int Count { get; }
        long Get(int i);
    }

    /// <summary>JR-T-088 step 3a: the divergence test (owner, 1 Dec 2026: a diverging vehicle takes none of the car's exit room).</summary>
    public static class PathFollow
    {
        /// <summary>
        /// Compares <paramref name="other"/>'s path (its current lane's owner first) with the car's path <paramref name="x"/>.
        /// <paramref name="exitIndex"/> = the index in <paramref name="x"/> of the car's exit (the first owner past the box; the
        /// room lies there). Follows: the other's path matches the car's from where it is up to and including the exit, or it
        /// already is at / past the exit on the car's path. Leaves: it turns off the car's path before reaching the exit.
        /// Unknown: no common start, a key of 0, or its path ends first (counts as following).
        /// </summary>
        public static PathFollowKind Compare<TX, TO>(ref TX x, int exitIndex, ref TO other)
            where TX : struct, IOwnerPath where TO : struct, IOwnerPath
        {
            int xn = x.Count, on = other.Count;
            if (on <= 0 || xn <= 0 || exitIndex < 0 || exitIndex >= xn) return PathFollowKind.Unknown;
            long o0 = other.Get(0);
            if (o0 == 0L) return PathFollowKind.Unknown;
            int p = -1;
            for (int i = 0; i < xn; i++) if (x.Get(i) == o0) { p = i; break; }
            if (p < 0) return PathFollowKind.Unknown;
            if (p >= exitIndex) return PathFollowKind.Follows;
            int oi = 0;
            long ok = o0;
            while (p < exitIndex)
            {
                long xk = x.Get(p);
                // the car's next distinct key
                int np = p + 1;
                while (np < xn && x.Get(np) == xk) np++;
                if (np >= xn) return PathFollowKind.Unknown;
                long want = x.Get(np);
                // the other's next distinct key
                int no = oi + 1;
                while (no < on && other.Get(no) == ok) no++;
                if (no >= on) return PathFollowKind.Unknown;
                long got = other.Get(no);
                if (got == 0L) return PathFollowKind.Unknown;
                if (got != want) return PathFollowKind.Leaves;
                p = np; oi = no; ok = got;
            }
            return PathFollowKind.Follows;
        }

        /// <summary>The index of the car's exit in <paramref name="x"/>: the first key after <paramref name="laneIndex"/> (the box
        /// lane, or the joined box further on) that is not <paramref name="boxKey"/>; boxKey 0 (a band on an edge lane) = the lane's own key. -1 = not known.</summary>
        public static int ExitIndex<TX>(ref TX x, int laneIndex, long boxKey) where TX : struct, IOwnerPath
        {
            int n = x.Count;
            if (laneIndex < 0 || laneIndex >= n) return -1;
            if (boxKey == 0L) return laneIndex;
            int b = laneIndex;
            while (b < n && x.Get(b) != boxKey) b++;   // a band joined to the junction box: the box starts further on
            for (int i = b; i < n; i++) if (x.Get(i) != boxKey) return i;
            return -1;
        }
    }
}
