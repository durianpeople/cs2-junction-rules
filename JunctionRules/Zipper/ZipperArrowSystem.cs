using System;
using System.Collections.Generic;
using Colossal.IO.AssetDatabase;
using Colossal.IO.AssetDatabase.VirtualTexturing;
using Colossal.Mathematics;
using Colossal.Rendering;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-069 (1.11.0): paints the game's own curved merge arrow ("EU RoadArrow LeftMerge" / "RightMerge", the stock
    /// road-marking decal, 3 x 6 m) on the source lanes of every active zipper, alternating between the lanes
    /// (Singapore Highway Code §59). Placement: Zipper/Core/MergeArrowLayout.cs.
    /// Render only:
    /// - reads zipper links, lanes and curves (EntityManager Get* / read-only buffers); writes no entity, creates no
    ///   entity, no object, no decal, no component: nothing reaches the save. Its outputs are draw calls of the stock
    ///   arrow mesh with an unsaved copy of its material (HideAndDontSave), and the log.
    /// - drawn in RenderPipelineManager.beginContextRendering (as the yellow box paint), subscribed only while there
    ///   are arrows; off (zipper switch, "Show merge arrows", not in a city) = no callback, nothing drawn. The mod
    ///   absent = nothing drawn.
    /// - rebuilt when zipper links or a connection's look-up distance / arrow interval change (ZipperStore.Changed and
    ///   its Revision in the key, JR-T-084), when the settings change, on load, and on a slow
    ///   recheck (road edits rebuild lanes); never per frame.
    /// - arrows sit at the lane's own 3D bezier point and follow its tangent, so bridges, elevated roads and tunnels
    ///   get them at the deck / tunnel road height (the decal volume is placed around the lane, not on the terrain).
    /// Any failure: logged once, arrows off until the game restarts (PaintFailLatch); the zipper itself is untouched.
    /// JR-T-072 (1.11.1): the arrow material is set up as the game sets up a decal batch (ManagedBatchSystem):
    /// - texture: the decal's virtual-texture stacks are bound to the material copy (TextureStreamingSystem.BindMaterial,
    ///   ENABLE_VT on) and the region is requested each frame from the arrow's on-screen size through our own
    ///   VTTextureRequester (as the game's prefab renderer). 1.11.0 loaded the material without VT and drew a blank box.
    ///   No VT info (or no streaming system): the material as loaded, VT off, logged once (MergeArrowRender.ChooseMode).
    /// - distance: colossal_LodDistanceFactor = the game's distance factor for the prefab's MeshData.m_MinLod, and
    ///   colossal_MeshSize = (size, centre y) of the mesh bounds, as stock. 1.11.0 left the factor unset, so the
    ///   arrows faded out long before the stock markings.
    /// The requester only asks the streaming system for texture tiles; it writes nothing to entities or the save.
    /// JR-T-075 (1.14.3): a texture setting change mid-session makes the game re-initialise virtual texturing
    /// (ManagedBatchSystem.ResetVT / ReloadVT -> TextureStreamingSystem.Initialize: new VT database, maybe a new mip
    /// bias); the game re-registers its own batches (BatchManagerSystem.VirtualTexturingUpdated) but our arrow
    /// bindings went stale. Each frame (OnUpdate, and before any draw or texture request) the database object and mip
    /// bias are compared with the ones the arrows were bound against (VtEpochWatch); on a change the requester is
    /// disposed, the material copies released and the arrows loaded and bound again (Load), logged once per reset.
    /// While stale nothing is drawn or requested (one frame at most).
    /// </summary>
    public partial class ZipperArrowSystem : GameSystemBase
    {
        private const int kRecheckFrames = 120;       // slow recheck: lanes are rebuilt by road edits without a link change
        private const int kRetryFrames = 30;          // a merge start not found yet (overlaps still building)
        private const int kMaxScanLanes = 32;
        private const float kMinLateralDir = 1e-4f;

        private static readonly string[] kLeftNames = { "EU RoadArrow LeftMerge", "NA RoadArrow LeftMerge" };
        private static readonly string[] kRightNames = { "EU RoadArrow RightMerge", "NA RoadArrow RightMerge" };

        private static readonly int s_TextureArea = Shader.PropertyToID("colossal_TextureArea");
        private static readonly int s_MeshSize = Shader.PropertyToID("colossal_MeshSize");
        private static readonly int s_DecalLayerMask = Shader.PropertyToID("colossal_DecalLayerMask");
        private static readonly int s_LodFade = Shader.PropertyToID("colossal_LodFade");
        private static readonly int s_LodDistanceFactor = Shader.PropertyToID("colossal_LodDistanceFactor");
        private static readonly OnceLog s_Once = new OnceLog();

        private static readonly PaintFailLatch s_Latch = new PaintFailLatch();
        private static int s_Arrows;
        private static int s_Groups;

        /// <summary>Arrows drawn now and the zipper groups they belong to (status / tests).</summary>
        public static int Arrows => s_Arrows;
        public static int Groups => s_Groups;

        /// <summary>One loaded stock arrow: its meshes, unsaved material copies and mesh offset in the object.</summary>
        private sealed class ArrowAsset
        {
            public string Name;
            public RenderPrefab Prefab;
            public Mesh[] Meshes;
            public Material[] Materials;
            public int Priority;
            public Matrix4x4 Offset = Matrix4x4.identity;
            public float3 Size;
            public float Radius;
            public int MinLod;
            public ArrowTextureMode Mode;
            /// <summary>Registered VT texture requests: (stack config index, requester index).</summary>
            public readonly List<int2> Requests = new List<int2>();
        }

        private sealed class Batch
        {
            public readonly List<Matrix4x4> Matrices = new List<Matrix4x4>();
            public readonly List<Bounds> Bounds = new List<Bounds>();
        }

        private EntityQuery m_Query;
        private PrefabSystem m_Prefabs;
        private bool m_InCity;
        private bool m_Dirty = true;
        private bool m_Subscribed;
        private int m_Countdown;
        private string m_Key = "";
        private bool m_AssetsTried;
        private ArrowAsset m_Left, m_Right;
        private VTTextureRequester m_Requester;   // render-only: asks the streaming system for the arrow texture tiles
        private TextureStreamingSystem m_Tss;
        private readonly VtEpochWatch m_Vt = new VtEpochWatch();   // JR-T-075: VT database / mip bias the arrows are bound against
        private readonly Batch m_LeftBatch = new Batch(), m_RightBatch = new Batch();

        // scratch (main thread)
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>();
        private readonly List<LaneEnd> m_Ends = new List<LaneEnd>();
        private readonly List<Entity> m_Lanes = new List<Entity>();
        private readonly List<Entity> m_Temp = new List<Entity>();
        private readonly List<MergeGroups.ScanLane> m_Scan = new List<MergeGroups.ScanLane>();
        private readonly List<ArrowSource> m_Sources = new List<ArrowSource>();
        private readonly List<List<Bez3>> m_Pieces = new List<List<Bez3>>();
        private readonly List<ArrowSpot> m_Spots = new List<ArrowSpot>();
        private readonly HashSet<Entity> m_Used = new HashSet<Entity>();

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Query = GetEntityQuery(ComponentType.ReadOnly<ZipperLink>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            ZipperStore.Changed += OnStoreChanged;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            ZipperStore.Changed -= OnStoreChanged;
            try { Clear(); } catch { }
            ReleaseMaterials(m_Left);
            ReleaseMaterials(m_Right);
            try { m_Requester?.Dispose(); } catch { }
            m_Requester = null;
            m_Vt.Forget();
            base.OnDestroy();
        }

        private void OnStoreChanged() => m_Dirty = true;

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_InCity = mode.IsGameOrEditor();
            Clear();   // the old city's arrows go at once
            m_Dirty = true;
        }

        private static bool Wanted(bool inCity) => inCity && !s_Latch.Failed && ZipperOptions.On && Mod.Settings != null && Mod.Settings.ZipperShowMergeArrows;

        [Preserve]
        protected override void OnUpdate()
        {
            try
            {
                if (VtStale()) RebindVt();
                bool want = Wanted(m_InCity);
                // JR-T-084: the global value still matters for links saved before 1.12.0 (their look-up distance); the
                // store revision changes with every link or per-connection value edit, so an edit shows at once
                string key = want ? "on " + ZipperOptions.PlanFrom.ToString("0.#") + " r" + ZipperStore.Revision : "off";
                if (key != m_Key) { m_Key = key; m_Dirty = true; }
                if (!want)
                {
                    if (m_Subscribed || s_Arrows > 0) Clear();
                    return;
                }
                if (!m_Dirty && --m_Countdown > 0) return;
                m_Dirty = false;
                bool settled = Rebuild();
                m_Countdown = settled ? kRecheckFrames : kRetryFrames;
            }
            catch (Exception e)
            {
                Fail("update", e);
            }
        }

        // ------------------------------------------------------------------ build (read only)

        /// <summary>Recomputes every arrow. False while a merge point is not known yet (retry soon).</summary>
        private bool Rebuild()
        {
            EntityManager em = EntityManager;
            m_LeftBatch.Matrices.Clear(); m_LeftBatch.Bounds.Clear();
            m_RightBatch.Matrices.Clear(); m_RightBatch.Bounds.Clear();
            int groups = 0;
            bool settled = true;
            using (NativeArray<Entity> nodes = m_Query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    ZipperConnections.Build(em, node, m_Conns);
                    if (m_Conns.Count == 0) continue;
                    ZipperConnections.FindLaneEnds(em, node, m_Ends);
                    foreach (ZipperConnection conn in m_Conns)
                    {
                        if (!conn.Active) continue;
                        conn.ActiveLanes(m_Lanes);
                        if (m_Lanes.Count < 2) continue;
                        if (!TargetEnd(conn.TargetKey, out LaneEnd target)) continue;
                        // JR-T-084: the connection's own look-up distance (zone length) and arrow interval
                        if (!Group(em, node, target, conn.LookAhead, conn.ArrowInterval, ref settled)) continue;
                        groups++;
                    }
                }
            }
            s_Groups = groups;
            s_Arrows = m_LeftBatch.Matrices.Count + m_RightBatch.Matrices.Count;
            if (s_Arrows > 0) { if (EnsureAssets()) Subscribe(); }
            else Unsubscribe();
            return settled;
        }

        private bool TargetEnd(ulong key, out LaneEnd target)
        {
            for (int i = 0; i < m_Ends.Count; i++)
                if (!m_Ends[i].IsSource && m_Ends[i].Key == key) { target = m_Ends[i]; return true; }
            target = default;
            return false;
        }

        /// <summary>One zipper group: its source lanes as stretches before the merge point, laid out, then placed.</summary>
        private bool Group(EntityManager em, Entity node, LaneEnd target, float planFrom, float interval, ref bool settled)
        {
            m_Sources.Clear();
            m_Pieces.Clear();
            m_Used.Clear();
            var tPos = new P3(target.Position.x, target.Position.y, target.Position.z);
            var tDir = new P3(target.Direction.x, target.Direction.y, target.Direction.z);
            if (tDir.X * tDir.X + tDir.Z * tDir.Z < kMinLateralDir) return false;
            for (int i = 0; i < m_Lanes.Count; i++) m_Used.Add(m_Lanes[i]);
            for (int i = 0; i < m_Lanes.Count; i++)
            {
                Entity lane = m_Lanes[i];
                if (!em.HasComponent<Curve>(lane)) return false;
                Curve curve = em.GetComponentData<Curve>(lane);
                float mergeStart = MergeGroups.MergeStart(em, lane, m_Lanes, out bool found);
                if (!found) settled = false;
                float sed = mergeStart * curve.m_Length;
                Bez3 nodeBez = ToBez(curve.m_Bezier);
                var src = new ArrowSource(MergeArrowLayout.LateralAtMerge(nodeBez, mergeStart, tPos, tDir));   // side + in-line test at the merge point
                var pieces = new List<Bez3> { nodeBez };
                src.Add(0, 0f, sed, SpanKind.Junction);   // the merging node lane up to the merge point
                MergeGroups.WalkBack(em, node, lane, sed, planFrom, kMaxScanLanes, m_Scan, m_Temp);
                foreach (MergeGroups.ScanLane s in m_Scan)
                {
                    if (!m_Used.Add(s.Lane) || !em.HasComponent<Curve>(s.Lane)) continue;   // a lane feeding two sources: the first keeps it
                    pieces.Add(ToBez(em.GetComponentData<Curve>(s.Lane).m_Bezier));
                    src.Add(pieces.Count - 1, s.EndDistance, s.EndDistance + s.Length, KindOf(em, s.Lane));
                }
                m_Sources.Add(src);
                m_Pieces.Add(pieces);
            }
            MergeArrowLayout.Layout(m_Sources, planFrom, interval, m_Spots);
            foreach (ArrowSpot spot in m_Spots)
            {
                ArrowSpan span = default;
                bool hit = false;
                foreach (ArrowSpan sp in m_Sources[spot.Source].Spans)
                    if (sp.Piece == spot.Piece) { span = sp; hit = true; break; }
                if (!hit) continue;
                Bez3 bez = m_Pieces[spot.Source][spot.Piece];
                float len = MergeArrowLayout.Length(bez);
                float fromEnd = math.clamp(spot.Distance - span.Near, 0f, len);
                if (!MergeArrowLayout.AtDistanceFromEnd(bez, fromEnd, out P3 p, out P3 d)) continue;
                Place(spot.Curve, new float3(p.X, p.Y, p.Z), new float3(d.X, d.Y, d.Z));
            }
            return true;
        }

        private static SpanKind KindOf(EntityManager em, Entity lane)
        {
            if (!em.HasComponent<Owner>(lane)) return SpanKind.OffRoad;
            Entity owner = em.GetComponentData<Owner>(lane).m_Owner;
            if (owner == Entity.Null || !em.Exists(owner)) return SpanKind.OffRoad;
            if (em.HasComponent<Game.Net.Edge>(owner)) return SpanKind.Road;
            if (em.HasComponent<Game.Net.Node>(owner)) return SpanKind.Junction;
            return SpanKind.OffRoad;
        }

        /// <summary>Lane point + tangent to the arrow's world matrix (the game's lane objects: LookRotation(tangent, up)).</summary>
        private void Place(ArrowCurve curve, float3 pos, float3 dir)
        {
            Batch batch = curve == ArrowCurve.Left ? m_LeftBatch : m_RightBatch;
            Matrix4x4 m = Matrix4x4.TRS(pos, quaternion.LookRotation(math.normalizesafe(dir, new float3(0, 0, 1)), math.up()), Vector3.one);
            batch.Matrices.Add(m);
            batch.Bounds.Add(new Bounds(pos, new Vector3(8f, 4f, 8f)));
        }

        private static P3 ToP3(float3 v) => new P3(v.x, v.y, v.z);
        private static Bez3 ToBez(Bezier4x3 b) => new Bez3(ToP3(b.a), ToP3(b.b), ToP3(b.c), ToP3(b.d));

        // ------------------------------------------------------------------ stock arrow asset

        private bool EnsureAssets()
        {
            if (m_Left != null && m_Right != null && MeshesAlive(m_Left) && MeshesAlive(m_Right)) return true;
            try
            {
                if (m_Left != null && !MeshesAlive(m_Left)) Reobtain(m_Left);
                if (m_Right != null && !MeshesAlive(m_Right)) Reobtain(m_Right);
                if (m_Left == null) m_Left = Load(kLeftNames);
                if (m_Right == null) m_Right = Load(kRightNames);
                bool ok = m_Left != null && m_Right != null && MeshesAlive(m_Left) && MeshesAlive(m_Right);
                NoteVtBinding();
                if (!m_AssetsTried)
                {
                    m_AssetsTried = true;
                    if (ok) Mod.log.Info($"merge arrows: stock arrows {m_Left.Name} / {m_Right.Name}, size {m_Left.Size.x:0.##} x {m_Left.Size.y:0.##} x {m_Left.Size.z:0.##} m, {m_Left.Meshes.Length} mesh(es), priority {m_Left.Priority}, texture {m_Left.Mode} / {m_Right.Mode} ({m_Left.Requests.Count} / {m_Right.Requests.Count} VT request(s)), min LOD {m_Left.MinLod} (distance factor {MergeArrowRender.DistanceFactor(m_Left.MinLod):0.###})");
                }
                if (!ok && s_Latch.Trip("stock merge arrow not found")) Mod.log.Warn("merge arrows: the stock merge arrow prefab was not found; arrows off");
                return ok;
            }
            catch (Exception e)
            {
                Fail("asset load", e);
                return false;
            }
        }

        private ArrowAsset Load(string[] names)
        {
            foreach (string name in names)
            {
                if (!m_Prefabs.TryGetPrefab(new PrefabID("StaticObjectPrefab", name), out PrefabBase pb)) continue;
                if (!(pb is ObjectGeometryPrefab og) || og.m_Meshes == null || og.m_Meshes.Length == 0) continue;
                ObjectMeshInfo info = og.m_Meshes[0];
                if (!(info.m_Mesh is RenderPrefab rp)) continue;
                // Mesh bounds and min LOD as the game's batch reads them: the render prefab's MeshData when present.
                Bounds3 bounds = rp.bounds;
                bool hasMeshData = m_Prefabs.TryGetEntity(rp, out Entity rpEntity) && EntityManager.HasComponent<MeshData>(rpEntity);
                MeshData meshData = hasMeshData ? EntityManager.GetComponentData<MeshData>(rpEntity) : default;
                if (hasMeshData) bounds = meshData.m_Bounds;
                bounds = RenderingUtils.SafeBounds(bounds);
                var a = new ArrowAsset
                {
                    Name = name,
                    Prefab = rp,
                    Offset = Matrix4x4.TRS(info.m_Position, info.m_Rotation, Vector3.one),
                    Size = MathUtils.Size(bounds),
                };
                float3 center = MathUtils.Center(bounds);
                a.Radius = MergeArrowRender.Radius(a.Size.x, a.Size.y, a.Size.z);
                a.MinLod = MergeArrowRender.ChooseMinLod(hasMeshData, hasMeshData ? meshData.m_MinLod : 0, EstimateMinLod(a.Size));
                if (!hasMeshData && s_Once.First("meshdata " + name)) Mod.log.Warn($"merge arrows: {name}: no mesh data on the render prefab; min LOD estimated from its size ({a.MinLod})");
                DecalProperties decal = rp.GetComponent<DecalProperties>() ?? pb.GetComponent<DecalProperties>();
                if (decal == null && s_Once.First("decal " + name)) Mod.log.Warn($"merge arrows: {name}: no decal properties; texture area and priority left as the material has them");

                // Texture: the decal's virtual-texture stacks (stock), else the material as loaded (logged once).
                TextureStreamingSystem tss = Tss();
                int count = rp.materialCount;
                var vt = new VTAtlassingInfo[count][];
                var stackIdx = new List<int[]>(count);
                for (int i = 0; i < count; i++)
                {
                    SurfaceAsset sa = rp.GetSurfaceAsset(i);
                    VTAtlassingInfo[] inf = sa?.VTAtlassingInfos ?? sa?.PreReservedAtlassingInfos;
                    vt[i] = inf;
                    int[] idx = null;
                    if (inf != null) { idx = new int[inf.Length]; for (int j = 0; j < inf.Length; j++) idx[j] = inf[j].indexInStack; }
                    stackIdx.Add(idx);
                }
                a.Mode = MergeArrowRender.ChooseMode(tss != null, stackIdx);
                if (a.Mode != ArrowTextureMode.VirtualTexture && s_Once.First("plain " + name))
                    Mod.log.Warn($"merge arrows: {name}: no virtual-texture info{(tss == null ? " (no texture streaming system)" : "")}; drawn with the material as loaded, the arrow may show without its texture");

                Material[] shared = rp.ObtainMaterials(a.Mode == ArrowTextureMode.VirtualTexture);
                if (shared == null || shared.Length == 0)
                {
                    if (s_Once.First("material " + name)) Mod.log.Warn($"merge arrows: {name}: the stock arrow has no material; trying the next arrow prefab");
                    continue;
                }
                a.Materials = new Material[shared.Length];
                for (int i = 0; i < shared.Length; i++)
                {
                    if (shared[i] == null) { if (s_Once.First("material " + name + " " + i)) Mod.log.Warn($"merge arrows: {name}: material {i} missing; that part is not drawn"); continue; }
                    var mat = new Material(shared[i]) { name = "Junction Rules merge arrow " + name, hideFlags = HideFlags.HideAndDontSave };
                    mat.SetFloat(s_LodFade, 1f);
                    List<int> stacks = a.Mode == ArrowTextureMode.VirtualTexture && i < count ? MergeArrowRender.BindableStacks(stackIdx[i]) : new List<int>();
                    LocalKeyword vtKey = mat.shader.keywordSpace.FindKeyword("ENABLE_VT");
                    if (stacks.Count > 0)
                    {
                        if (vtKey.isValid) mat.EnableKeyword(in vtKey);
                        foreach (int j in stacks)
                        {
                            VTAtlassingInfo s = vt[i][j];
                            tss.BindMaterial(mat, s.stackGlobalIndex, j, tss.GetTextureParamBlock(s));
                            if (decal != null)
                            {
                                if (m_Requester == null) m_Requester = new VTTextureRequester(tss);
                                Bounds2 area = MathUtils.Bounds(decal.m_TextureArea.min, decal.m_TextureArea.max);
                                a.Requests.Add(new int2(j, m_Requester.RegisterTexture(j, s.stackGlobalIndex, s.indexInStack, area)));
                            }
                        }
                    }
                    else if (vtKey.isValid) mat.DisableKeyword(in vtKey);
                    if (decal != null)
                    {
                        mat.SetVector(s_TextureArea, new float4(decal.m_TextureArea.min, decal.m_TextureArea.max));
                        mat.SetVector(s_MeshSize, new float4(a.Size, center.y));
                        mat.SetFloat(s_LodDistanceFactor, MergeArrowRender.DistanceFactor(a.MinLod));
                        mat.SetFloat(s_DecalLayerMask, math.asfloat((int)decal.m_LayerMask));
                        a.Priority = decal.m_RendererPriority;
                        // as stock (ManagedBatchSystem: template.shader.renderQueue + DecalProperties.m_RendererPriority)
                        mat.renderQueue = mat.shader.renderQueue + decal.m_RendererPriority;
                    }
                    a.Materials[i] = mat;
                }
                Reobtain(a);
                return a;
            }
            return null;
        }

        /// <summary>The game's object min LOD from the mesh size when the prefab has no MeshData (ObjectInitializeSystem).</summary>
        private static int EstimateMinLod(float3 size)
        {
            float3 f = math.min(size, math.max(math.min(size.yzx, size.zxy) * 8f, math.max(size.yzx, size.zxy) * 4f));
            return RenderingUtils.CalculateLodLimit(RenderingUtils.GetRenderingSize(f));
        }

        /// <summary>The meshes are the game's shared copies: obtained, never released by us; obtained again if unloaded.</summary>
        private static void Reobtain(ArrowAsset a) => a.Meshes = a.Prefab.ObtainMeshes();

        private static bool MeshesAlive(ArrowAsset a)
        {
            if (a.Meshes == null || a.Meshes.Length == 0) return false;
            foreach (Mesh m in a.Meshes) if (m == null) return false;
            return true;
        }

        private TextureStreamingSystem Tss() => m_Tss ?? (m_Tss = World.GetExistingSystemManaged<TextureStreamingSystem>());

        private static bool UsesVt(ArrowAsset a) => a != null && a.Mode == ArrowTextureMode.VirtualTexture;

        /// <summary>JR-T-075: records the VT database the loaded arrows are bound against (none bound = nothing to watch).</summary>
        private void NoteVtBinding()
        {
            TextureStreamingSystem tss = Tss();
            if (tss != null && (UsesVt(m_Left) || UsesVt(m_Right))) m_Vt.Bind(tss.VTDatabase, tss.mipBias);
            else m_Vt.Forget();
        }

        /// <summary>JR-T-075: the game re-initialised virtual texturing since the arrows were bound (cheap reference compare).</summary>
        private bool VtStale()
        {
            if (!m_Vt.Bound) return false;
            TextureStreamingSystem tss = Tss();
            return tss == null || m_Vt.Stale(tss.VTDatabase, tss.mipBias);
        }

        /// <summary>
        /// JR-T-075: drops the stale VT state (requester, material copies, loaded arrows) and lets the next rebuild load
        /// and bind the arrows again against the new database (EnsureAssets -> Load). Arrow placement is kept.
        /// </summary>
        private void RebindVt()
        {
            TextureStreamingSystem tss = Tss();
            m_Vt.CheckAndForget(tss?.VTDatabase, tss?.mipBias ?? int.MinValue);
            try { m_Requester?.Dispose(); } catch { }
            m_Requester = null;
            ReleaseMaterials(m_Left);
            ReleaseMaterials(m_Right);
            m_Left = null;
            m_Right = null;
            m_Dirty = true;
            if (s_Once.First("vt reset " + m_Vt.Resets))
                Mod.log.Info($"merge arrows: the game re-initialised virtual texturing (texture setting change, mip bias {(tss != null ? tss.mipBias.ToString() : "?")}); arrow textures bound again (reset {m_Vt.Resets})");
        }

        private static void ReleaseMaterials(ArrowAsset a)
        {
            if (a?.Materials == null) return;
            foreach (Material m in a.Materials) if (m != null) UnityEngine.Object.Destroy(m);
            a.Materials = null;
        }

        // ------------------------------------------------------------------ draw

        private void Subscribe()
        {
            if (m_Subscribed) return;
            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
            m_Subscribed = true;
        }

        private void Unsubscribe()
        {
            if (!m_Subscribed) return;
            RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
            m_Subscribed = false;
        }

        private void Clear()
        {
            Unsubscribe();
            m_LeftBatch.Matrices.Clear(); m_LeftBatch.Bounds.Clear();
            m_RightBatch.Matrices.Clear(); m_RightBatch.Bounds.Clear();
            s_Arrows = 0;
            s_Groups = 0;
        }

        private void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            try
            {
                if (!Wanted(m_InCity) || !MeshesAlive(m_Left) || !MeshesAlive(m_Right)) return;
                if (VtStale()) { m_Dirty = true; return; }   // JR-T-075: stale VT bindings: draw / request nothing until OnUpdate rebinds
                foreach (Camera cam in cameras)
                {
                    if (cam == null || (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView)) continue;   // as PaintGpu
                    Draw(cam, m_Left, m_LeftBatch);
                    Draw(cam, m_Right, m_RightBatch);
                    NoteTextureNeed(cam, m_Left, m_LeftBatch);
                    NoteTextureNeed(cam, m_Right, m_RightBatch);
                }
                m_Requester?.UpdateTexturesVTRequests();   // stock: one request per texture per frame while > 4 px on screen
            }
            catch (Exception e)
            {
                Fail("draw", e);
            }
        }

        private static void Draw(Camera cam, ArrowAsset a, Batch batch)
        {
            for (int k = 0; k < batch.Matrices.Count; k++)
            {
                Matrix4x4 m = batch.Matrices[k] * a.Offset;
                int mat = 0;
                foreach (Mesh mesh in a.Meshes)
                {
                    for (int sub = 0; sub < mesh.subMeshCount && mat < a.Materials.Length; sub++, mat++)
                    {
                        if (a.Materials[mat] == null) continue;
                        var rp = new RenderParams(a.Materials[mat]) { worldBounds = batch.Bounds[k], camera = cam, rendererPriority = a.Priority };
                        Graphics.RenderMesh(in rp, mesh, sub, m);
                    }
                }
            }
        }

        /// <summary>The nearest arrow's size on screen for this camera, fed to the VT requester (game: max over cameras).</summary>
        private void NoteTextureNeed(Camera cam, ArrowAsset a, Batch batch)
        {
            if (m_Requester == null || a.Requests.Count == 0 || batch.Matrices.Count == 0) return;
            Vector3 cp = cam.transform.position;
            float best = float.MaxValue;
            for (int k = 0; k < batch.Matrices.Count; k++)
            {
                Vector3 p = batch.Matrices[k].GetColumn(3);
                best = Mathf.Min(best, Vector3.Distance(p, cp));
            }
            float px = MergeArrowRender.PixelSize(a.Radius, best, cam.pixelHeight, cam.fieldOfView);
            foreach (int2 r in a.Requests) m_Requester.UpdateMaxPixel(r.x, r.y, px);
        }

        private void Fail(string what, Exception e)
        {
            if (s_Latch.Trip("merge arrows " + what)) Mod.log.Error(e, $"merge arrows: {what} failed; arrows off until the game restarts (the zipper keeps working)");
            try { Clear(); } catch { }
        }
    }
}
