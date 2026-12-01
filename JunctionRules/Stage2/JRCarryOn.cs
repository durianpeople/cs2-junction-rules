using Game.Common;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// JR-T-088 step 3 (owner's carry-on rule, 1 Dec 2026), the job side: each vehicle's OWN path (its CarCurrentLane plus its
    /// CarNavigationLane buffer, read-only) decides whether it takes any of the car's exit room (Core PathFollow), and the
    /// vehicles the box room scan reads are handed to Core CarryOn. Pointers to the job's fields (valid while its Execute runs),
    /// fixed lists, no allocations: Burst-safe.
    /// Open point (digest): another worker may update a read car's lanes in the same job (torn read). The buffer keeps 12
    /// elements inline (InternalBufferCapacity 12) and at most <see cref="OtherLanes"/> are read; a torn read can only give a
    /// wrong Follows / Leaves for one update.
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>JR-T-088: the most lanes of another vehicle's own path read (its current lane + this many navigation lanes).</summary>
        public const int OtherLanes = 10;
        /// <summary>JR-T-088: the most owner keys of the car's own path kept (current lane + path).</summary>
        public const int OwnKeys = 48;

        private unsafe ComponentLookup<CarCurrentLane>* m_FollowCurrent;
        private unsafe BufferLookup<CarNavigationLane>* m_FollowNav;
        private bool m_FollowLookups;
        /// <summary>JR-T-088 (why slowed / probe): queued vehicles left out of the last box room test because their own path leaves the car's before its exit room.</summary>
        private int m_BoxDiverged;

        /// <summary>JR-T-088 (block S2-26, every car the copy drives): the other vehicles' current lanes and navigation lanes, read-only.</summary>
        public unsafe void SetFollow(ref ComponentLookup<CarCurrentLane> currentLanes, ref BufferLookup<CarNavigationLane> navigationLanes)
        {
            m_FollowCurrent = (ComponentLookup<CarCurrentLane>*)UnsafeUtility.AddressOf(ref currentLanes);
            m_FollowNav = (BufferLookup<CarNavigationLane>*)UnsafeUtility.AddressOf(ref navigationLanes);
            m_FollowLookups = true;
        }

        /// <summary>A lane owner as one key (0 = none).</summary>
        private static long OwnerKey(Entity owner) => owner == Entity.Null ? 0L : ((long)owner.Index << 32) | (uint)owner.Version;

        private struct FixedKeys : IOwnerPath
        {
            public FixedList512Bytes<long> K;
            public int Count => K.Length;
            public long Get(int i) => K[i];
            public void Push(long k)
            {
                if (K.Length > 0 && K[K.Length - 1] == k) return;
                if (K.Length < K.Capacity) K.Add(k);
            }
        }

        /// <summary>
        /// JR-T-088 step 3a: the divergence gate of one box room test: the car's own path as owner keys and its exit index.
        /// <see cref="Leaves"/> = the queued vehicle's own path leaves the car's before its exit room (it takes none of it).
        /// </summary>
        private unsafe struct PathGate
        {
            public FixedKeys X;
            public int Exit;
            public ComponentLookup<CarCurrentLane>* Current;
            public BufferLookup<CarNavigationLane>* Nav;
            public ComponentLookup<Owner>* Owners;
            public int Diverged;

            public bool Leaves(Entity vehicle)
            {
                if (Exit < 0 || !Current->TryGetComponent(vehicle, out CarCurrentLane cl)) return false;
                FixedKeys o = default;
                o.Push(Key(cl.m_Lane));
                if (Nav->TryGetBuffer(vehicle, out DynamicBuffer<CarNavigationLane> nav))
                {
                    int n = nav.Length < OtherLanes ? nav.Length : OtherLanes;
                    for (int i = 0; i < n; i++) o.Push(Key(nav[i].m_Lane));
                }
                if (PathFollow.Compare(ref X, Exit, ref o) != PathFollowKind.Leaves) return false;
                Diverged++;
                return true;
            }

            private long Key(Entity lane) => Owners->TryGetComponent(lane, out Owner ow) ? OwnerKey(ow.m_Owner) : 0L;
        }

        /// <summary>
        /// JR-T-088 step 3a: the gate for a box room test of <paramref name="lane"/> (box <paramref name="boxNode"/>; Entity.Null =
        /// a band on an edge lane, its exit room on the same lane). False = not known (no lookups / path, or the lane is not on
        /// the car's own path): every queued vehicle counts, as before.
        /// </summary>
        private unsafe bool MakeGate(Entity lane, Entity boxNode, out PathGate gate)
        {
            gate = default;
            gate.Exit = -1;
            if (!m_FollowLookups || !m_HasPath) return false;
            gate.Current = m_FollowCurrent;
            gate.Nav = m_FollowNav;
            gate.Owners = (ComponentLookup<Owner>*)UnsafeUtility.AddressOf(ref m_OwnerData);
            int laneIndex = -1;
            if (m_CurrentLane != Entity.Null)
            {
                gate.X.Push(gate.Owners->TryGetComponent(m_CurrentLane, out Owner co) ? OwnerKey(co.m_Owner) : 0L);
                if (m_CurrentLane == lane) laneIndex = gate.X.Count - 1;
            }
            for (int i = 0; i < m_Path.Length && gate.X.Count < OwnKeys; i++)
            {
                Entity l = m_Path[i].m_Lane;
                gate.X.Push(gate.Owners->TryGetComponent(l, out Owner po) ? OwnerKey(po.m_Owner) : 0L);
                if (laneIndex < 0 && l == lane) laneIndex = gate.X.Count - 1;
            }
            if (laneIndex < 0) return false;
            gate.Exit = PathFollow.ExitIndex(ref gate.X, laneIndex, OwnerKey(boxNode));
            return gate.Exit >= 0;
        }
    }
}
