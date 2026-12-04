using Colossal.Collections;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// JR-T-045 (1.6.0-gap, owner rulings 23 Nov 2026): the job side of the ONE sight module (Core SightView). The yellow box
    /// look-past (HasRoomPast / ScanLane) and every give-way read of another vehicle (S2-10 conflicting-lane cars,
    /// S2-12 FeedingLaneYield, the building exit / entry scan VehiclesBlock) ask Core SightView whether a target is seen; this
    /// file supplies what the module needs from the game, and nothing decides here:
    /// - the eye: the deciding vehicle's FRONT TIP (owner ruling 23 Nov: Transform position + rotated forward x the front bound
    ///   of its ObjectGeometryData, the box Core VehicleBox builds; <see cref="FrontTipEye"/>). 1.6.0-cap's eye was the car's
    ///   LaneObject m_CurvePosition.x on its current lane (its reference point on the lane, where stock keeps its Transform),
    ///   not its nose.
    /// - buildings (<see cref="BuildingSight"/>, JR-T-022d): the navigation job's static object search tree, Building entities
    ///   only, footprint = the prefab's ObjectGeometryData bounds at the Transform (the LOT box for growables, -0.4 m; the
    ///   mesh bounds for standing ones: BuildingInitializeSystem.InitializeLotSize); a footprint holding the eye never blocks.
    /// - every blocking vehicle around (<see cref="MovingSight"/>, ruling 4, "gap"): a walk of the job's own moving-object search
    ///   tree (m_MovingObjectSearchTree, read-only, the reader dependency stock already registers) along the sight line: cars
    ///   (PrefabRef -> CarData) of the blocking class (A3: SizeClass Large, or every car), named by their controller (an artic's
    ///   elements are one vehicle; the eye's own and the target's own never block), footprint = bounds at the Transform. Trams
    ///   and trains have no CarData: no shadow (as 1.6.0). Bounded: at most <see cref="MovingItemBudget"/> vehicles of the blocking
    ///   class tested per car-update (JR-T-049: items the class filter drops do not count) and at most
    ///   <see cref="MovingVisitCeiling"/> tree items visited in all (the cost bound). A walk cut short without a hit is reported
    ///   to the module, which errs to the cautious side (JR-T-049, review F1): a target's line reads clear (the car waits as
    ///   before; JR-T-054: the box cap and its road points are gone, so this is the only cautious reading left). The cuts are counted (m_SightBudgetHits: the timing
    ///   log's Stage2Counters.SightBudgetHits and the why-slowed "sightBudgetHits").
    /// Pointers to the job's fields (valid while its Execute runs; the job struct does not move), struct iterators, no
    /// allocations: Burst-safe. Set by block S2-26 for every car the copy drives (SetSight).
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>
        /// JR-T-045: most moving-tree items tested per car-update (cells pruned along the line first; profile in the digest).
        /// JR-T-049 (review F1): only vehicles of the blocking class (A3) count.
        /// </summary>
        public const int MovingItemBudget = 2048;
        /// <summary>JR-T-049: most moving-tree items visited per car-update of any class (the cost bound once the class filter no longer counts).</summary>
        public const int MovingVisitCeiling = 8 * MovingItemBudget;

        private unsafe NativeQuadTree<Entity, QuadTreeBoundsXZ>* m_SightMovingTree;
        private unsafe ComponentLookup<PrefabRef>* m_SightPrefabRefs;
        private unsafe ComponentLookup<ObjectGeometryData>* m_SightGeometries;
        private unsafe ComponentLookup<CarData>* m_SightCars;
        private unsafe ComponentLookup<Controller>* m_SightControllers;
        /// <summary>JR-T-061s: the instance bicycle flag (Game.Vehicles.Bicycle, the navigation code's isBicycle) and each vehicle's parts (LayoutElement); null = not known.</summary>
        private unsafe ComponentLookup<Bicycle>* m_SightBicycles;
        private unsafe BufferLookup<LayoutElement>* m_SightLayouts;
        /// <summary>JR-T-055: the vehicles' frame rings (Game.Objects.TransformFrame: velocity + brake lights per update), read-only; null = not known.</summary>
        private unsafe BufferLookup<TransformFrame>* m_SightFrames;
        /// <summary>
        /// JR-T-045 / JR-T-049: blocking-class items tested this car-update (the budget), every item visited (the ceiling), and
        /// the lines whose walk was cut short without a hit (review F1: surfaced in the timing log and why slowed).
        /// </summary>
        private int m_SightItems, m_SightVisits, m_SightBudgetHits;
        /// <summary>JR-T-049 (review F1): lines of this car-update whose moving-vehicle walk ran out of budget (timing log, why slowed).</summary>
        public int SightBudgetHits => m_SightBudgetHits;

        /// <summary>
        /// JR-T-022d / JR-T-045 (block S2-26, every car the copy drives): the navigation job's static and moving object search
        /// trees and the lookups the sight module reads, by reference (pointers to the job's own fields).
        /// </summary>
        public unsafe void SetSight(ref NativeQuadTree<Entity, QuadTreeBoundsXZ> staticTree, ref NativeQuadTree<Entity, QuadTreeBoundsXZ> movingTree,
            ref ComponentLookup<Transform> transforms, ref ComponentLookup<Game.Buildings.Building> buildings, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars, ref ComponentLookup<Controller> controllers,
            ref BufferLookup<TransformFrame> frames, ref ComponentLookup<Bicycle> bicycles, ref BufferLookup<LayoutElement> layouts)
        {
            m_SightBicycles = (ComponentLookup<Bicycle>*)UnsafeUtility.AddressOf(ref bicycles);   // JR-T-061s: size tiers
            m_SightLayouts = (BufferLookup<LayoutElement>*)UnsafeUtility.AddressOf(ref layouts);
            m_SightFrames = (BufferLookup<TransformFrame>*)UnsafeUtility.AddressOf(ref frames);   // JR-T-055: brake lights
            m_SightTree = (NativeQuadTree<Entity, QuadTreeBoundsXZ>*)UnsafeUtility.AddressOf(ref staticTree);
            m_SightMovingTree = (NativeQuadTree<Entity, QuadTreeBoundsXZ>*)UnsafeUtility.AddressOf(ref movingTree);
            m_SightTransforms = (ComponentLookup<Transform>*)UnsafeUtility.AddressOf(ref transforms);
            m_SightBuildings = (ComponentLookup<Game.Buildings.Building>*)UnsafeUtility.AddressOf(ref buildings);
            m_SightPrefabRefs = (ComponentLookup<PrefabRef>*)UnsafeUtility.AddressOf(ref prefabRefs);
            m_SightGeometries = (ComponentLookup<ObjectGeometryData>*)UnsafeUtility.AddressOf(ref geometries);
            m_SightCars = (ComponentLookup<CarData>*)UnsafeUtility.AddressOf(ref prefabCars);
            m_SightControllers = (ComponentLookup<Controller>*)UnsafeUtility.AddressOf(ref controllers);
            m_SightLookups = true;
        }

        /// <summary>
        /// JR-T-040 / JR-T-045: what the sight module reads in the game for one view: the transforms (vehicle footprints, Core
        /// VehicleBox), the building test (Core ISightTest) and the moving-vehicle test (Core IMovingSight). Pointers null = not
        /// known (vehicles then placed on their lane curve; no building / moving test).
        /// </summary>
        private unsafe struct SightWorld
        {
            public ComponentLookup<Transform>* Transforms;
            public BuildingSight Buildings;
            public MovingSight Moving;
            /// <summary>JR-T-061s: each vehicle's parts (a target's tier is its whole vehicle's).</summary>
            public BufferLookup<LayoutElement>* Layouts;
        }

        /// <summary>JR-T-022d: buildings on the sight line (the static search tree).</summary>
        private unsafe struct BuildingSight : ISightTest
        {
            public NativeQuadTree<Entity, QuadTreeBoundsXZ>* Tree;
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<Game.Buildings.Building>* Buildings;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;
            public int Queries;

            public bool HasBuildings => Tree != null && Transforms != null && Buildings != null && PrefabRefs != null && Geometries != null;

            public bool LineClear(float ax, float az, float bx, float bz, float inset)
            {
                if (!HasBuildings) return true;
                Queries++;
                float2 a = new float2(ax, az), b = new float2(bx, bz);
                var it = new BuildingOnLine
                {
                    A = a, B = b, Inset = inset,
                    Box = new Bounds2(math.min(a, b), math.max(a, b)),
                    Transforms = Transforms, Buildings = Buildings, PrefabRefs = PrefabRefs, Geometries = Geometries,
                };
                Tree->Iterate(ref it);
                return !it.Hit;
            }
        }

        /// <summary>JR-T-022d: the search tree walk for one sight line: stops at the first building whose footprint it crosses.</summary>
        private unsafe struct BuildingOnLine : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>, IUnsafeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float2 A, B;
            public Bounds2 Box;
            public bool Hit;
            /// <summary>JR-T-049: the building shadow inset (m, every side; Core SightView.BuildingShadow).</summary>
            public float Inset;
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<Game.Buildings.Building>* Buildings;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;

            /// <summary>JR-T-022e (review F5): float slack on the tree bounds before the segment test (they hold the footprint).</summary>
            public const float Pad = 0.05f;

            public bool Intersect(QuadTreeBoundsXZ bounds) => !Hit && SightOnLine(bounds, A, B, Box);

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Hit || !SightOnLine(bounds, A, B, Box) || !Buildings->HasComponent(item)) return;
                if (!Transforms->TryGetComponent(item, out Transform tr) || !PrefabRefs->TryGetComponent(item, out PrefabRef pr)
                    || !Geometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return;
                float3 f = math.mul(tr.m_Rotation, new float3(0f, 0f, 1f));
                if (SightView.BuildingShadow(A.x, A.y, B.x, B.y, tr.m_Position.x, tr.m_Position.z, f.x, f.z,
                    g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z, Inset)) Hit = true;   // JR-T-049: the module's inset rule
            }
        }

        /// <summary>JR-T-022e (review F5): the line's bounding box first (cheap), then the segment itself vs the cell / item box.</summary>
        private static bool SightOnLine(QuadTreeBoundsXZ bounds, float2 a, float2 b, Bounds2 box)
        {
            Bounds3 c = bounds.m_Bounds;
            const float pad = BuildingOnLine.Pad;
            return MathUtils.Intersect(c.xz, box)
                && SightLine.SegmentHitsAabb(a.x, a.y, b.x, b.y, c.min.x - pad, c.max.x + pad, c.min.z - pad, c.max.z + pad);
        }

        /// <summary>
        /// JR-T-045 (ruling 4): every blocking vehicle around on the sight line (the moving search tree). Items visited count
        /// against the car-update's budget (<see cref="MovingItemBudget"/>, shared through <see cref="Items"/>).
        /// </summary>
        private unsafe struct MovingSight : IMovingSight
        {
            public NativeQuadTree<Entity, QuadTreeBoundsXZ>* Tree;
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;
            public ComponentLookup<CarData>* Cars;
            public ComponentLookup<Controller>* Controllers;
            /// <summary>JR-T-061s: the bicycle flag (null = not known: the width rule alone).</summary>
            public ComponentLookup<Bicycle>* Bicycles;
            /// <summary>The car-update's counters (pointers to the JR struct's fields): class items tested, items visited, cut lines.</summary>
            public int* Items, Visits, BudgetHits;

            public bool Valid => Tree != null && Transforms != null && PrefabRefs != null && Geometries != null && Cars != null && Controllers != null
                && Items != null && Visits != null && BudgetHits != null;

            /// <summary>JR-T-049: the car-update's budget is spent (class items or the visit ceiling).</summary>
            public bool Spent => *Items >= MovingItemBudget || *Visits >= MovingVisitCeiling;

            public bool LineHit(float ax, float az, float bx, float bz, int selfIndex, int selfVersion, int targetIndex, int targetVersion, int minTier,
                out int occluderIndex, out int occluderVersion, out bool cut)
            {
                occluderIndex = 0; occluderVersion = 0; cut = false;
                if (!Valid) return false;
                if (Spent) { (*BudgetHits)++; cut = true; return false; }
                float2 a = new float2(ax, az), b = new float2(bx, bz);
                var it = new MovingOnLine
                {
                    A = a, B = b, Box = new Bounds2(math.min(a, b), math.max(a, b)),
                    SelfIndex = selfIndex, SelfVersion = selfVersion, TargetIndex = targetIndex, TargetVersion = targetVersion, MinTier = minTier,
                    Transforms = Transforms, PrefabRefs = PrefabRefs, Geometries = Geometries, Cars = Cars, Controllers = Controllers, Bicycles = Bicycles, Items = Items, Visits = Visits,
                };
                Tree->Iterate(ref it);
                // JR-T-049 (review F1): the walk stopped by the budget without a hit = not known to be clear (the module decides the side)
                if (!it.Hit && Spent) { (*BudgetHits)++; cut = true; }
                occluderIndex = it.OccIndex; occluderVersion = it.OccVersion;
                return it.Hit;
            }
        }

        /// <summary>JR-T-045: the moving search tree walk for one sight line: stops at the first blocking vehicle it crosses.</summary>
        private unsafe struct MovingOnLine : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>, IUnsafeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            public float2 A, B;
            public Bounds2 Box;
            public bool Hit;
            /// <summary>JR-T-061s: the least size tier that hides this target from this viewer (Core VehicleTier.MinHider).</summary>
            public int MinTier;
            public int SelfIndex, SelfVersion, TargetIndex, TargetVersion, OccIndex, OccVersion;
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;
            public ComponentLookup<CarData>* Cars;
            public ComponentLookup<Controller>* Controllers;
            public ComponentLookup<Bicycle>* Bicycles;
            public int* Items, Visits;

            private bool Spent => *Items >= MovingItemBudget || *Visits >= MovingVisitCeiling;

            public bool Intersect(QuadTreeBoundsXZ bounds) => !Hit && !Spent && SightOnLine(bounds, A, B, Box);

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Hit || Spent || !SightOnLine(bounds, A, B, Box)) return;
                (*Visits)++;
                if (!PrefabRefs->TryGetComponent(item, out PrefabRef pr) || !Cars->TryGetComponent(pr.m_Prefab, out CarData cd)) return;   // people, trams, trains: no shadow
                if (!Geometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return;
                // JR-T-061s: this part's own size tier (tier 0 never hides; the rule's least tier for this viewer and target)
                if (PartTier(cd, g, Bicycles != null && Bicycles->HasComponent(item)) < MinTier) return;
                (*Items)++;   // JR-T-049 (review F1): only a vehicle of a hiding tier counts against the budget
                Entity who = Controllers->TryGetComponent(item, out Controller c) && c.m_Controller != Entity.Null ? c.m_Controller : item;
                if (SightView.SameVehicle(who.Index, who.Version, SelfIndex, SelfVersion) || SightView.SameVehicle(who.Index, who.Version, TargetIndex, TargetVersion)) return;
                if (!Transforms->TryGetComponent(item, out Transform tr)) return;
                float3 f = math.forward(tr.m_Rotation);
                if (SightLine.SightBlocked(A.x, A.y, B.x, B.y, tr.m_Position.x, tr.m_Position.z, f.x, f.z,
                    g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z))
                {
                    Hit = true; OccIndex = who.Index; OccVersion = who.Version;
                }
            }
        }

        /// <summary>
        /// JR-T-040 / JR-T-045: the sight sources of one view (box scan or give-way) with SetSight; without it: nothing (vehicles
        /// placed on their lane curve, no building / moving test). <paramref name="world"/> must outlive every use (a local of
        /// the caller): the moving test writes the car-update's item budget through pointers to this struct's fields.
        /// </summary>
        private unsafe void LookSight(ref SightWorld world)
        {
            world = default;
            if (!m_SightLookups) return;
            world.Transforms = m_SightTransforms;
            world.Buildings.Tree = m_SightTree;
            world.Buildings.Transforms = m_SightTransforms;
            world.Buildings.Buildings = m_SightBuildings;
            world.Buildings.PrefabRefs = m_SightPrefabRefs;
            world.Buildings.Geometries = m_SightGeometries;
            world.Moving.Tree = m_SightMovingTree;
            world.Moving.Transforms = m_SightTransforms;
            world.Moving.PrefabRefs = m_SightPrefabRefs;
            world.Moving.Geometries = m_SightGeometries;
            world.Moving.Cars = m_SightCars;
            world.Moving.Controllers = m_SightControllers;
            world.Moving.Bicycles = m_SightBicycles;
            world.Layouts = m_SightLayouts;
            world.Moving.Items = (int*)UnsafeUtility.AddressOf(ref m_SightItems);
            world.Moving.Visits = (int*)UnsafeUtility.AddressOf(ref m_SightVisits);
            world.Moving.BudgetHits = (int*)UnsafeUtility.AddressOf(ref m_SightBudgetHits);
        }

        /// <summary>
        /// JR-T-045 (owner ruling 23 Nov 2026): the eye = the front tip of <paramref name="self"/>'s own footprint (Transform +
        /// ObjectGeometryData bounds, Core VehicleBox.Front). False = not known (no SetSight, no Transform or geometry).
        /// </summary>
        private unsafe bool FrontTipEye(Entity self, out float2 eye)
        {
            eye = default;
            if (!m_SightLookups || !m_SightTransforms->TryGetComponent(self, out Transform tr) || !m_SightPrefabRefs->TryGetComponent(self, out PrefabRef pr)
                || !m_SightGeometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return false;
            float3 f = math.forward(tr.m_Rotation);
            VehicleBox own = VehicleBox.At(tr.m_Position.x, tr.m_Position.z, f.x, f.z, g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z);
            if (!SightView.FrontTip(own, out float x, out float z)) return false;
            eye = new float2(x, z);
            return true;
        }

        /// <summary>A vehicle's footprint at its Transform (the sight lookups); default = not known.</summary>
        private unsafe VehicleBox TransformBox(Entity e)
        {
            if (!m_SightLookups || !m_SightTransforms->TryGetComponent(e, out Transform tr) || !m_SightPrefabRefs->TryGetComponent(e, out PrefabRef pr)
                || !m_SightGeometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return default;
            float3 f = math.forward(tr.m_Rotation);
            return VehicleBox.At(tr.m_Position.x, tr.m_Position.z, f.x, f.z, g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z);
        }

        // ---- JR-T-061s: size tiers (Core VehicleTier), from the game's data: component reads only, no prefab scans ----
        /// <summary>
        /// JR-T-061s: one part's size tier from its prefab's CarData (SizeClass), ObjectGeometryData m_Size (the game's own size:
        /// x = width, y = height above the ground, ObjectUtils.GetSize; the same numbers the tier table was read from) and the
        /// bicycle flag (Core VehicleTier.Of).
        /// </summary>
        private static byte PartTier(in CarData cd, in ObjectGeometryData g, bool bicycle)
            => VehicleTier.Of((int)cd.m_SizeClass, bicycle, g.m_Size.x, g.m_Size.y);

        /// <summary>JR-T-061s: one part's size tier (<see cref="PartTier"/>); no CarData / geometry / sight lookups = Core VehicleTier.None.</summary>
        private unsafe byte PartTierOf(Entity e)
        {
            if (!m_SightLookups) return VehicleTier.None;
            return PartTierOf(e, m_SightPrefabRefs, m_SightCars, m_SightGeometries, m_SightBicycles);
        }

        private static unsafe byte PartTierOf(Entity e, ComponentLookup<PrefabRef>* prefabRefs, ComponentLookup<CarData>* cars,
            ComponentLookup<ObjectGeometryData>* geometries, ComponentLookup<Bicycle>* bicycles)
        {
            if (prefabRefs == null || cars == null || geometries == null || !prefabRefs->TryGetComponent(e, out PrefabRef pr)
                || !cars->TryGetComponent(pr.m_Prefab, out CarData cd) || !geometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return VehicleTier.None;
            return PartTier(cd, g, bicycles != null && bicycles->HasComponent(e));
        }

        /// <summary>
        /// JR-T-061s (addendum 4): a vehicle's size tier as a TARGET: the highest tier of its parts (the controller's LayoutElement
        /// buffer: tractor and trailers; a car towing a caravan is judged as a tier 2 vehicle). Bounded by the layout (at most 8 parts read).
        /// </summary>
        private unsafe byte VehicleTierOf(Entity controller)
        {
            if (!m_SightLookups) return VehicleTier.None;
            return VehicleTierOf(controller, m_SightPrefabRefs, m_SightCars, m_SightGeometries, m_SightBicycles, m_SightLayouts);
        }

        private static unsafe byte VehicleTierOf(Entity controller, ComponentLookup<PrefabRef>* prefabRefs, ComponentLookup<CarData>* cars,
            ComponentLookup<ObjectGeometryData>* geometries, ComponentLookup<Bicycle>* bicycles, BufferLookup<LayoutElement>* layouts)
        {
            byte t = PartTierOf(controller, prefabRefs, cars, geometries, bicycles);
            if (layouts == null || !layouts->TryGetBuffer(controller, out DynamicBuffer<LayoutElement> layout)) return t;
            int n = layout.Length < 8 ? layout.Length : 8;
            for (int k = 0; k < n; k++)
            {
                Entity part = layout[k].m_Vehicle;
                if (part != controller) t = VehicleTier.Max(t, PartTierOf(part, prefabRefs, cars, geometries, bicycles));
            }
            return t;
        }

        /// <summary>
        /// JR-T-061s: the tiers a scan passes for one lane object <paramref name="e"/> of the vehicle <paramref name="who"/> (its
        /// controller): its own part's (what it hides) and its whole vehicle's (what may hide it; Core VehicleTier.Pack).
        /// Without the sight sources: the part's tier from the scan's own prefab reads (width rule only), for both.
        /// </summary>
        private static unsafe int SightTiers(Entity e, Entity who, Entity prefab, in ObjectGeometryData g, ref ComponentLookup<CarData> prefabCars, SightWorld* sight)
        {
            ComponentLookup<Bicycle>* bicycles = sight != null ? sight->Moving.Bicycles : null;
            byte part = prefabCars.TryGetComponent(prefab, out CarData cd) ? PartTier(cd, g, bicycles != null && bicycles->HasComponent(e)) : VehicleTier.None;
            byte whole = part;
            if (sight != null)
                whole = VehicleTier.Max(VehicleTierOf(who, sight->Moving.PrefabRefs, sight->Moving.Cars, sight->Moving.Geometries, bicycles, sight->Layouts), part);
            return VehicleTier.Pack(part, whole);
        }

        /// <summary>JR-T-061s: the instance carries the game's Bicycle flag (false = not known).</summary>
        private unsafe bool BicycleFlag(Entity e) => m_SightLookups && m_SightBicycles != null && m_SightBicycles->HasComponent(e);

        /// <summary>
        /// JR-T-061s: the deciding vehicle's size tier for its view (its own part: a car towing a caravan keeps a car's eye),
        /// from the scan's prefab reads (box) or the sight lookups. Unknown = a car (Core SightView.SetViewerTier).
        /// </summary>
        private byte ViewerTier(Entity self, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars)
        {
            if (!prefabRefs.TryGetComponent(self, out PrefabRef pr) || !prefabCars.TryGetComponent(pr.m_Prefab, out CarData cd)
                || !geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return VehicleTier.None;
            return PartTier(cd, g, BicycleFlag(self));
        }

        // ---- JR-T-045: give-way reads (rulings 2 / 3): a conflicting car is read only when the deciding driver sees it ----
        /// <summary>JR-T-045: the give-way view of this car-update (made on the first question; one eye for every give-way).</summary>
        private SightView m_GwSight;
        private bool m_GwSightMade;
        /// <summary>JR-T-045 (why slowed, tracked car only): give-way targets not read (hidden by a vehicle / a building / beyond sight).</summary>
        public int WhyGiveWayHiddenVehicles => m_GwSight.HiddenVehicleCount;
        public int WhyGiveWayHiddenBuildings => m_GwSight.HiddenBuildingCount;
        public int WhyGiveWayBeyond => m_GwSight.BeyondCount;
        public long WhyGiveWayOccluder => JunctionWatch.Key(m_GwSight.FirstOccluderIndex, m_GwSight.FirstOccluderVersion);

        /// <summary>
        /// JR-T-045 (rulings 2 / 3, ruling item 8): does the deciding car <paramref name="self"/> SEE the give-way target (the lane
        /// object <paramref name="element"/>, named by its controller <paramref name="target"/>, or by the lane object itself: resolved to its controller here)? Asked only for a target that
        /// counts because of where it is PROJECTED to be (never for one physically at / in the conflict). True = read it (stock).
        /// The module is signal-blind; callers ask after their existing signal skips. No eye / no sight lookups: true.
        /// JR-T-049 (main ruling F4): <paramref name="frontGap"/> = metres from the target's front to the conflict; within the
        /// module's near band (Core GiveWaySight.NearMetres, 10 m) it is always read, never asked (Core GiveWaySight.Reads).
        /// </summary>
        public unsafe bool GiveWaySees(Entity self, Entity element, Entity target, float frontGap)
        {
            if (!m_SightLookups) { DbgSightNote(GwSight.NoView); return true; }
            if (GiveWaySight.Near(frontGap)) { DbgSightNote(GwSight.Near); return true; }
            if (!m_GwSightMade)
            {
                m_GwSightMade = true;
                m_GwSight = SightView.Begin(m_Tuning);   // JR-T-049: radius, class and building shadow inset from the tuning
                m_GwSight.SetSelf(self.Index, self.Version);
                m_GwSight.SetViewerTier(PartTierOf(self));   // JR-T-061s: the viewer's size tier (JR-T-055 addendum = tier 3)
                if (FrontTipEye(self, out float2 eye)) m_GwSight.SetEye(eye.x, eye.y);
            }
            if (!m_GwSight.HasEye) { DbgSightNote(GwSight.NoView); return true; }
            VehicleBox box = TransformBox(element);
            if (!box.Valid) { DbgSightNote(GwSight.NoView); return true; }
            SightWorld world = default;
            LookSight(ref world);
            // JR-T-061m (review F2): callers may name the target by its lane object (feeding / exit give-way pass a trailer itself);
            // resolve its controller here so a trailer is judged at its whole vehicle's tier and its own tractor never hides it
            if (m_SightControllers != null && m_SightControllers->TryGetComponent(target, out Controller tc) && tc.m_Controller != Entity.Null) target = tc.m_Controller;
            int targetTier = VehicleTier.Max(VehicleTierOf(target), PartTierOf(element));   // JR-T-061s: the target's whole vehicle
            if (m_Dbg == null) return GiveWaySight.Reads(ref m_GwSight, ref world.Buildings, ref world.Moving, box, target.Index, target.Version, targetTier, frontGap);
            // JR-T-091 (debug ring on, tracked car only): the same read, plus why (the view's counters before / after it)
            int hv = m_GwSight.HiddenVehicleCount, hb = m_GwSight.HiddenBuildingCount, by = m_GwSight.BeyondCount;
            bool reads = GiveWaySight.Reads(ref m_GwSight, ref world.Buildings, ref world.Moving, box, target.Index, target.Version, targetTier, frontGap);
            DbgSightNote(reads ? GwSight.Seen : m_GwSight.HiddenVehicleCount > hv ? GwSight.HiddenByVehicle : m_GwSight.HiddenBuildingCount > hb ? GwSight.HiddenByBuilding
                : m_GwSight.BeyondCount > by ? GwSight.Beyond : GwSight.Unseen);
            return reads;
        }

        /// <summary>JR-T-049 (F4): a vehicle's front bound (ObjectGeometryData max z; 0 = not known) for the give-way front gap.</summary>
        public unsafe float FrontBound(Entity element)
        {
            if (!m_SightLookups || !m_SightPrefabRefs->TryGetComponent(element, out PrefabRef pr) || !m_SightGeometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return 0f;
            return g.m_Bounds.max.z;
        }

        /// <summary>JR-T-045: the why-slowed give-way note for the tracked car (totals of this car-update; idempotent).</summary>
        public void WhyGiveWay(ref WhyTrack t)
        {
            if (!m_WhyOn) return;
            t.SightBudgetHits = m_SightBudgetHits;   // JR-T-049 (review F1): box and give-way lines cut short by the budget
            if (!m_GwSightMade) return;
            t.NoteGiveWay(m_GwSight.HiddenVehicleCount, m_GwSight.HiddenBuildingCount, m_GwSight.BeyondCount, WhyGiveWayOccluder);
        }
    }
}
