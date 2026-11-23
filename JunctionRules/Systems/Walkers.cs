using Game.Creatures;
using Game.Prefabs;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace JunctionRules.Systems
{
    /// <summary>
    /// JR-T-052b (owner rule 19 Nov 2026): the shared "walker on a pedestrian lane" read. Every Junction Rules person-side rule
    /// reads people AND animals through this one helper (Core/Walker.cs has the rule and the stock analysis): who is a walker,
    /// their lane (an animal's AnimalCurrentLane read in HumanCurrentLane's shape), their speeds (an animal's move speed where
    /// people use walk / run speed) and their kind for readouts. Use it wherever a person-side rule asks "is this a person",
    /// "where on the lane is this person" or "how fast does this person walk" (e.g. a waiting-car hold reading who blocks a car).
    ///
    /// Two parts:
    /// - the lookups (<see cref="Create"/>, then <see cref="Kind"/>, <see cref="IsWalker"/>, <see cref="TryLane"/>, <see cref="Data"/>)
    ///   for other entities met on a lane (lane objects, blockers, group leaders / followers);
    /// - the chunk adapters (<see cref="Lanes"/> / <see cref="Navigations"/> and <see cref="WriteBack(NativeArray{AnimalCurrentLane}, NativeArray{HumanCurrentLane})"/>)
    ///   that let one job body written for HumanCurrentLane / HumanNavigation run unchanged on an animal chunk: the animal's
    ///   components are converted in, the job works on the copies, the changes are written back (lossless: every field the
    ///   person shape has is copied, the animal-only fields are kept; an animal swimming or flying is shown with no lane, so
    ///   every rule skips it, and is never written back).
    /// Burst-compatible (blittable, no managed state).
    /// </summary>
    public struct Walkers
    {
        [ReadOnly] public ComponentLookup<Human> m_Human;
        [ReadOnly] public ComponentLookup<Animal> m_Animal;
        // The person systems also write these through their chunk handles; reads here are of other entities (lane objects).
        [ReadOnly] [NativeDisableContainerSafetyRestriction] public ComponentLookup<HumanCurrentLane> m_HumanLane;
        [ReadOnly] [NativeDisableContainerSafetyRestriction] public ComponentLookup<AnimalCurrentLane> m_AnimalLane;
        [ReadOnly] public ComponentLookup<HumanData> m_HumanData;
        [ReadOnly] public ComponentLookup<AnimalData> m_AnimalData;

        /// <summary>The lookups (main thread, in a system's OnUpdate, like any GetComponentLookup).</summary>
        public static Walkers Create(ref SystemState state) => new Walkers
        {
            m_Human = state.GetComponentLookup<Human>(true),
            m_Animal = state.GetComponentLookup<Animal>(true),
            m_HumanLane = state.GetComponentLookup<HumanCurrentLane>(true),
            m_AnimalLane = state.GetComponentLookup<AnimalCurrentLane>(true),
            m_HumanData = state.GetComponentLookup<HumanData>(true),
            m_AnimalData = state.GetComponentLookup<AnimalData>(true),
        };

        /// <summary>An animal's lane flags say it walks (not swimming / flying).</summary>
        public static bool OnFoot(CreatureLaneFlags flags) => (flags & (CreatureLaneFlags.Swimming | CreatureLaneFlags.Flying)) == 0;

        /// <summary>Person, animal on foot, or none.</summary>
        public Walker.Kind Kind(Entity e)
        {
            if (m_Human.HasComponent(e)) return Walker.Kind.Person;
            if (!m_Animal.HasComponent(e)) return Walker.Kind.None;
            bool air = m_AnimalLane.TryGetComponent(e, out AnimalCurrentLane al) && !OnFoot(al.m_Flags);
            return Walker.Classify(false, true, air);
        }

        /// <summary>A person or an animal on foot: everyone the people rules hold, pass, count or wait behind.</summary>
        public bool IsWalker(Entity e) => Walker.IsWalker(Kind(e));

        /// <summary>The walker's lane in HumanCurrentLane's shape (a person's own, an animal's converted). False: not a walker on a lane.</summary>
        public bool TryLane(Entity e, out HumanCurrentLane lane)
        {
            if (m_HumanLane.TryGetComponent(e, out lane)) return m_Human.HasComponent(e);
            if (m_Animal.HasComponent(e) && m_AnimalLane.TryGetComponent(e, out AnimalCurrentLane al) && OnFoot(al.m_Flags))
            {
                lane = ToHuman(al);
                return true;
            }
            lane = default;
            return false;
        }

        /// <summary>The walker has a lane (a person, or an animal on foot).</summary>
        public bool HasLane(Entity e) => TryLane(e, out _);

        /// <summary>
        /// The walker prefab's speeds in HumanData's shape (Core Walker.For): a person's own; an animal walks and runs at its
        /// move speed with its own acceleration. The game's CreatureUtils braking helpers take it unchanged (same formulas for
        /// both kinds, CreatureUtils 712-744). Zeros when the prefab has neither.
        /// </summary>
        public HumanData Data(Entity prefab)
        {
            Walker.Speeds s;
            if (m_HumanData.TryGetComponent(prefab, out HumanData hd)) s = Walker.For(Walker.Kind.Person, hd.m_WalkSpeed, hd.m_RunSpeed, hd.m_Acceleration, 0f, 0f);
            else if (m_AnimalData.TryGetComponent(prefab, out AnimalData ad)) s = Walker.For(Walker.Kind.Animal, 0f, 0f, 0f, ad.m_MoveSpeed, ad.m_Acceleration);
            else s = default;
            return new HumanData { m_WalkSpeed = s.Walk, m_RunSpeed = s.Run, m_Acceleration = s.Acceleration };
        }

        // ---- conversions (field by field; the person shape is a subset of the animal's) ----

        public static HumanCurrentLane ToHuman(AnimalCurrentLane a) => new HumanCurrentLane
        {
            m_Lane = a.m_Lane,
            m_QueueEntity = a.m_QueueEntity,
            m_QueueArea = a.m_QueueArea,
            m_CurvePosition = a.m_CurvePosition,
            m_Flags = a.m_Flags,
            m_LanePosition = a.m_LanePosition,
        };

        public static void Apply(ref AnimalCurrentLane a, HumanCurrentLane h)
        {
            a.m_Lane = h.m_Lane;
            a.m_QueueEntity = h.m_QueueEntity;
            a.m_QueueArea = h.m_QueueArea;
            a.m_CurvePosition = h.m_CurvePosition;
            a.m_Flags = h.m_Flags;
            a.m_LanePosition = h.m_LanePosition;
        }

        public static HumanNavigation ToHuman(AnimalNavigation a) => new HumanNavigation
        {
            m_TargetPosition = a.m_TargetPosition,
            m_TargetDirection = a.m_TargetDirection.xz,
            m_MaxSpeed = a.m_MaxSpeed,
            m_TransformState = a.m_TransformState,
            m_LastActivity = a.m_LastActivity,
            m_TargetActivity = a.m_TargetActivity,
        };

        public static void Apply(ref AnimalNavigation a, HumanNavigation h)
        {
            a.m_TargetPosition = h.m_TargetPosition;
            if (Walker.DirectionCleared(h.m_TargetDirection.x, h.m_TargetDirection.y, a.m_TargetDirection.x, a.m_TargetDirection.z)) a.m_TargetDirection = default;
            a.m_MaxSpeed = h.m_MaxSpeed;
            a.m_TransformState = h.m_TransformState;
            a.m_LastActivity = h.m_LastActivity;
            a.m_TargetActivity = h.m_TargetActivity;
        }

        // ---- chunk adapters ----

        /// <summary>
        /// The chunk's walker lanes as HumanCurrentLane: a person chunk's own array (written in place), or a Temp copy of an
        /// animal chunk's (animals = the animal array; hand both to <see cref="WriteBack(NativeArray{AnimalCurrentLane}, NativeArray{HumanCurrentLane})"/>
        /// after the loop). An animal not on foot gets no lane (every rule skips a lane-less walker).
        /// </summary>
        public static NativeArray<HumanCurrentLane> Lanes(in ArchetypeChunk chunk, ref ComponentTypeHandle<HumanCurrentLane> human,
            ref ComponentTypeHandle<AnimalCurrentLane> animal, out NativeArray<AnimalCurrentLane> animals)
        {
            if (chunk.Has(ref human) || !chunk.Has(ref animal))
            {
                animals = default;
                return chunk.GetNativeArray(ref human);
            }
            animals = chunk.GetNativeArray(ref animal);
            var lanes = new NativeArray<HumanCurrentLane>(animals.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < animals.Length; i++)
            {
                HumanCurrentLane h = ToHuman(animals[i]);
                if (!OnFoot(animals[i].m_Flags)) h.m_Lane = Entity.Null;
                lanes[i] = h;
            }
            return lanes;
        }

        /// <summary>Writes an animal chunk's converted lanes back (on-foot animals only) and frees the copy; no-op for a person chunk.</summary>
        public static void WriteBack(NativeArray<AnimalCurrentLane> animals, NativeArray<HumanCurrentLane> lanes)
        {
            if (!animals.IsCreated) return;
            for (int i = 0; i < animals.Length; i++)
            {
                AnimalCurrentLane a = animals[i];
                if (!OnFoot(a.m_Flags)) continue;
                Apply(ref a, lanes[i]);
                animals[i] = a;
            }
            lanes.Dispose();
        }

        /// <summary>As <see cref="Lanes"/> for the navigation (an animal chunk: Temp copy; animals = the animal array).</summary>
        public static NativeArray<HumanNavigation> Navigations(in ArchetypeChunk chunk, ref ComponentTypeHandle<HumanNavigation> human,
            ref ComponentTypeHandle<AnimalNavigation> animal, out NativeArray<AnimalNavigation> animals)
        {
            if (chunk.Has(ref human) || !chunk.Has(ref animal))
            {
                animals = default;
                return chunk.GetNativeArray(ref human);
            }
            animals = chunk.GetNativeArray(ref animal);
            var navs = new NativeArray<HumanNavigation>(animals.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < animals.Length; i++) navs[i] = ToHuman(animals[i]);
            return navs;
        }

        /// <summary>
        /// Writes an animal chunk's converted navigation back and frees the copy; no-op for a person chunk. lanes = the
        /// converted lanes of the same chunk: an animal not on foot (no lane there) keeps its navigation untouched.
        /// </summary>
        public static void WriteBack(NativeArray<AnimalNavigation> animals, NativeArray<HumanNavigation> navs, NativeArray<AnimalCurrentLane> animalLanes)
        {
            if (!animals.IsCreated) return;
            for (int i = 0; i < animals.Length; i++)
            {
                if (animalLanes.IsCreated && !OnFoot(animalLanes[i].m_Flags)) continue;
                AnimalNavigation a = animals[i];
                Apply(ref a, navs[i]);
                animals[i] = a;
            }
            navs.Dispose();
        }
    }
}
