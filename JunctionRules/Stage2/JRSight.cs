using Colossal.Collections;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// JR-T-022d (owner ruling 2, 19 Nov 2026: "building = blocked"; "the building is a box and higher than the car"; "just
    /// calculate the straight-line geometry"), JR-T-040 (1.6.0, owner ruling 4, 22 Nov 2026: buildings hide exactly as blocking
    /// vehicles do, one occlusion path at read time): job side of the look-past's building test. No precomputed cuts, no eye
    /// heights, no stored data: when the look-past room scan reads a vehicle past the box (ScanLane, with the driver's position
    /// known), the 2D segment from the driver (RoomScan.SetEye) to the vehicle's rear (Core VehicleBox) is tested against the
    /// footprints of the buildings near it: the game's static object search tree (the navigation job's own
    /// m_StaticObjectSearchTree, whose reader dependency the stock system already handles: GetStaticSearchTree(readOnly)
    /// before scheduling, AddStaticSearchTreeReader after), only tree cells meeting the segment's bounding box, only entities
    /// with a Building component; footprint = the prefab's ObjectGeometryData bounds (x / z) placed by the building's
    /// Transform: the LOT box for ordinary buildings, the mesh bounds for standing ones (BuildingInitializeSystem). A footprint
    /// that contains the eye does not block (JR-T-022e, review F2: a car leaving its own building or in a car park lot stands
    /// inside its lot box); Core SightLine.SightBlocked. Tree cells and items are pruned by the segment itself, not only its
    /// bounding box (SightLine.SegmentHitsAabb, review F5). A vehicle hidden by a building is NOT READ (RoomScan.AddLook); the
    /// end of the room relied on is never tested (1.3.0 rule 2). With the driver's position known this test replaces the
    /// next-junction cut, which lives in FurtherBoxes (kept only without the eye). Fields live in JRWholeJunction.cs; set by
    /// block S2-26 (SetSight). Burst-safe: pointers to the job's fields (as m_BoxEdges: no copy per car), struct iterators, no
    /// allocations. Cost: one tree query per vehicle read past the box within the sight radius not already hidden by a vehicle.
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>
        /// JR-T-022d (block S2-26, only with the box rule): the navigation job's static object search tree, Transform and
        /// Building lookups, by reference (pointers to the job's own fields: valid while its Execute runs).
        /// </summary>
        public unsafe void SetSight(ref NativeQuadTree<Entity, QuadTreeBoundsXZ> staticTree, ref ComponentLookup<Transform> transforms,
            ref ComponentLookup<Game.Buildings.Building> buildings)
        {
            if (!m_BoxLookPast) return;
            m_SightTree = (NativeQuadTree<Entity, QuadTreeBoundsXZ>*)UnsafeUtility.AddressOf(ref staticTree);
            m_SightTransforms = (ComponentLookup<Transform>*)UnsafeUtility.AddressOf(ref transforms);
            m_SightBuildings = (ComponentLookup<Game.Buildings.Building>*)UnsafeUtility.AddressOf(ref buildings);
            m_SightLookups = true;
        }

        /// <summary>
        /// JR-T-040: the look-past's view of the world for one room scan: the transforms (vehicle footprints, Core VehicleBox)
        /// and, with SetSight, the building test (Core ISightTest: the straight line from the eye crosses no building
        /// footprint). Pointers null = not known (vehicles then placed on their lane curve; no building test).
        /// </summary>
        private unsafe struct BuildingSight : ISightTest
        {
            public NativeQuadTree<Entity, QuadTreeBoundsXZ>* Tree;
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<Game.Buildings.Building>* Buildings;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;
            public int Queries;

            public bool HasBuildings => Tree != null && Transforms != null && Buildings != null && PrefabRefs != null && Geometries != null;

            public bool LineClear(float ax, float az, float bx, float bz)
            {
                if (!HasBuildings) return true;
                Queries++;
                float2 a = new float2(ax, az), b = new float2(bx, bz);
                var it = new BuildingOnLine
                {
                    A = a, B = b,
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
            public ComponentLookup<Transform>* Transforms;
            public ComponentLookup<Game.Buildings.Building>* Buildings;
            public ComponentLookup<PrefabRef>* PrefabRefs;
            public ComponentLookup<ObjectGeometryData>* Geometries;

            /// <summary>JR-T-022e (review F5): float slack on the tree bounds before the segment test (they hold the footprint).</summary>
            public const float Pad = 0.05f;

            public bool Intersect(QuadTreeBoundsXZ bounds) => !Hit && OnLine(bounds);

            public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
            {
                if (Hit || !OnLine(bounds) || !Buildings->HasComponent(item)) return;
                if (!Transforms->TryGetComponent(item, out Transform tr) || !PrefabRefs->TryGetComponent(item, out PrefabRef pr)
                    || !Geometries->TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) return;
                float3 f = math.mul(tr.m_Rotation, new float3(0f, 0f, 1f));
                if (SightLine.SightBlocked(A.x, A.y, B.x, B.y, tr.m_Position.x, tr.m_Position.z, f.x, f.z,
                    g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z)) Hit = true;
            }

            /// <summary>JR-T-022e (review F5): the line's bounding box first (cheap), then the segment itself vs the cell / item box.</summary>
            private bool OnLine(QuadTreeBoundsXZ bounds)
            {
                Bounds3 b = bounds.m_Bounds;
                return MathUtils.Intersect(b.xz, Box)
                    && SightLine.SegmentHitsAabb(A.x, A.y, B.x, B.y, b.min.x - Pad, b.max.x + Pad, b.min.z - Pad, b.max.z + Pad);
            }
        }

        /// <summary>
        /// JR-T-040: the sight of one look-past room scan with the driver's position known: transforms always (when SetSight ran),
        /// the building tree too. Without SetSight: nothing (vehicles placed on their lane curve, no building test).
        /// </summary>
        private unsafe BuildingSight LookSight(ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries)
        {
            BuildingSight s = default;
            if (!m_SightLookups) return s;
            s.Tree = m_SightTree;
            s.Transforms = m_SightTransforms;
            s.Buildings = m_SightBuildings;
            s.PrefabRefs = (ComponentLookup<PrefabRef>*)UnsafeUtility.AddressOf(ref prefabRefs);
            s.Geometries = (ComponentLookup<ObjectGeometryData>*)UnsafeUtility.AddressOf(ref geometries);
            return s;
        }
    }
}
