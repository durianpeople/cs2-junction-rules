using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    // JR-T-072 (1.11.1): merge arrows drawn with the stock decal texture (virtual texturing) and the stock distance
    // factor. Pure parts (Zipper/Core/MergeArrowRender.cs) and repo checks on Zipper/ZipperArrowSystem.cs.
    internal static partial class Program
    {
        private static void MergeArrowRenderTests()
        {
            // --- stacks to bind (game: stack 0 and 1, only where indexInStack >= 0)
            Check(MergeArrowRender.BindableStacks(null).Count == 0, "no atlassing info: nothing to bind");
            Check(MergeArrowRender.BindableStacks(new int[0]).Count == 0, "empty atlassing info: nothing to bind");
            var both = MergeArrowRender.BindableStacks(new[] { 3, 7 });
            Check(both.Count == 2 && both[0] == 0 && both[1] == 1, "both stacks reserved: bind stack 0 and 1");
            var second = MergeArrowRender.BindableStacks(new[] { -1, 5 });
            Check(second.Count == 1 && second[0] == 1, "stack 0 not in a stack (-1): only stack 1");
            Check(MergeArrowRender.BindableStacks(new[] { -1, -1 }).Count == 0, "neither stack reserved: nothing to bind");
            Check(MergeArrowRender.BindableStacks(new[] { 0, 1, 2 }).Count == 2, "at most two stacks, as the game");
            Check(MergeArrowRender.BindableStacks(new[] { 0 }).Count == 1, "one info: one stack");

            // --- texture mode (the fallback choice)
            Check(MergeArrowRender.ChooseMode(true, new List<int[]> { new[] { 2, 4 } }) == ArrowTextureMode.VirtualTexture, "VT info + streaming system: virtual texture");
            Check(MergeArrowRender.ChooseMode(false, new List<int[]> { new[] { 2, 4 } }) == ArrowTextureMode.Plain, "no streaming system: plain fallback");
            Check(MergeArrowRender.ChooseMode(true, new List<int[]> { null, new[] { -1, -1 } }) == ArrowTextureMode.Plain, "no bindable stack in any material: plain fallback");
            Check(MergeArrowRender.ChooseMode(true, new List<int[]> { null, new[] { -1, 0 } }) == ArrowTextureMode.VirtualTexture, "one material with a stack is enough for VT");
            Check(MergeArrowRender.ChooseMode(true, null) == ArrowTextureMode.Plain && MergeArrowRender.ChooseMode(true, new List<int[]>()) == ArrowTextureMode.Plain, "no materials: plain fallback");

            // --- min LOD and the distance factor (RenderingUtils.CalculateDistanceFactor)
            Check(MergeArrowRender.ChooseMinLod(true, 90, 120) == 90, "mesh data min LOD wins over the estimate");
            Check(MergeArrowRender.ChooseMinLod(false, 90, 120) == 120, "no mesh data: the size estimate");
            Check(MergeArrowRender.ChooseMinLod(false, 0, -5) == 0 && MergeArrowRender.ChooseMinLod(false, 0, 400) == 255, "min LOD clamped to a byte");
            Check(ANear(MergeArrowRender.DistanceFactor(128), 1f, 1e-5f), "lod 128: factor 1");
            Check(ANear(MergeArrowRender.DistanceFactor(122), 2f, 1e-5f), "lod 122: factor 2 (one step finer than 128 = twice as far)");
            Check(ANear(MergeArrowRender.DistanceFactor(134), 0.5f, 1e-5f), "lod 134: factor 0.5");
            Check(MergeArrowRender.DistanceFactor(60) > MergeArrowRender.DistanceFactor(100), "smaller min LOD = visible from further away");
            Check(MergeArrowRender.DistanceFactor(0) > 0f && !float.IsInfinity(MergeArrowRender.DistanceFactor(0)), "factor finite at lod 0");

            // --- on-screen size (prefab renderer GetPixelSize) and radius
            Check(ANear(MergeArrowRender.Radius(3f, 0f, 4f), 2.5f, 1e-5f), "radius = half the diagonal");
            float px = MergeArrowRender.PixelSize(1f, 100f, 1080f, 60f);
            Check(ANear(px, (float)(1.0 / 100.0 * 360.0 / Math.PI * 1080.0 / 60.0), 1e-3f), "pixel size formula as the game");
            Check(ANear(MergeArrowRender.PixelSize(1f, 200f, 1080f, 60f), px / 2f, 1e-3f), "twice the distance: half the pixels");
            Check(MergeArrowRender.PixelSize(0f, 10f, 1080f, 60f) == 0f && MergeArrowRender.PixelSize(1f, 10f, 0f, 60f) == 0f && MergeArrowRender.PixelSize(1f, 10f, 1080f, 0f) == 0f, "bad radius or camera: 0 px (no request)");
            Check(MergeArrowRender.PixelSize(1f, float.NaN, 1080f, 60f) == 0f, "NaN distance: 0 px");
            Check(!float.IsInfinity(MergeArrowRender.PixelSize(1f, 0f, 1080f, 60f)), "camera on the arrow: finite (distance clamped)");
            float r = MergeArrowRender.Radius(3f, 0.2f, 6f);
            Check(MergeArrowRender.PixelSize(r, 300f, 1080f, 35f) > MergeArrowRender.kMinRequestPixels, "a 3 x 6 m arrow 300 m away still asks for its texture (> 4 px)");

            // --- log-once latch
            var once = new OnceLog();
            Check(once.First("plain LeftMerge") && !once.First("plain LeftMerge") && !once.First("plain LeftMerge"), "same key: logged only the first time");
            Check(once.Suppressed == 2 && once.Seen("plain LeftMerge") && !once.Seen("plain RightMerge"), "repeats counted, other keys untouched");
            Check(once.First("plain RightMerge") && once.First(null) && !once.First(null), "each key once (null treated as empty)");

            // --- JR-T-075: VT re-initialisation watch (TextureStreamingSystem.Initialize builds a new VT database)
            var w = new VtEpochWatch();
            object db1 = new object(), db2 = new object();
            Check(!w.Bound && !w.Stale(db1, 0) && !w.Stale(null, 3), "nothing bound: never stale (plain arrows, nothing loaded)");
            w.Bind(db1, 0);
            Check(w.Bound && !w.Stale(db1, 0), "same database and mip bias: not stale (no rebind every frame)");
            Check(w.Stale(db2, 0), "ReloadVT: new database object, same mip bias: stale");
            Check(w.Stale(db1, 1), "mip bias changed: stale");
            Check(w.Stale(null, 0), "database gone (cleaned up, not re-created yet): stale");
            Check(!w.CheckAndForget(db1, 0) && w.Resets == 0 && w.Bound, "check while fresh: no reset counted, bindings kept");
            Check(w.CheckAndForget(db2, 1) && w.Resets == 1 && !w.Bound, "ResetVT noticed: counted once, old bindings forgotten");
            Check(!w.CheckAndForget(db2, 1) && w.Resets == 1, "after forgetting: no repeat reset until bound again");
            w.Bind(db2, 1);
            Check(w.Bound && !w.Stale(db2, 1) && w.Stale(db1, 1), "rebound against the new database: fresh; the old one now reads stale");
            w.Bind(null, 1);
            Check(!w.Bound && !w.Stale(db1, 1), "bound against no database: treated as nothing bound");
            w.Bind(db1, 0); w.Forget();
            Check(!w.Bound && !w.Stale(db2, 5), "forget (plain arrows or assets dropped): never stale");
        }

        private static void MergeArrowRenderRepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string src = Path.Combine(root, "JunctionRules");
            string sysPath = Path.Combine(src, "Zipper", "ZipperArrowSystem.cs");
            string renPath = Path.Combine(src, "Zipper", "Core", "MergeArrowRender.cs");
            Check(File.Exists(sysPath) && File.Exists(renPath), "arrow system and render core exist");
            if (!File.Exists(sysPath) || !File.Exists(renPath)) return;
            string sys = StripComments(File.ReadAllText(sysPath));
            string ren = StripComments(File.ReadAllText(renPath));

            // texture: stock VT binding
            Check(sys.Contains("rp.ObtainMaterials(a.Mode == ArrowTextureMode.VirtualTexture)") && !sys.Contains("ObtainMaterials(false)"), "materials obtained VT-ready when the arrow has VT info (1.11.0 used false: blank box)");
            Check(sys.Contains("MergeArrowRender.ChooseMode(tss != null, stackIdx)"), "texture mode from the streaming system and the atlassing info");
            Check(sys.Contains("VTAtlassingInfos ?? sa?.PreReservedAtlassingInfos"), "atlassing info as the game (VTAtlassingInfos, else pre-reserved)");
            Check(sys.Contains("tss.BindMaterial(mat, s.stackGlobalIndex, j, tss.GetTextureParamBlock(s))"), "each stack bound to the material copy (stock BindMaterial)");
            Check(Regex.IsMatch(sys, @"if \(vtKey\.isValid\) mat\.EnableKeyword\(in vtKey\);"), "ENABLE_VT on when stacks are bound");
            Check(sys.Contains("m_Requester.RegisterTexture(j, s.stackGlobalIndex, s.indexInStack, area)") && sys.Contains("decal.m_TextureArea.min, decal.m_TextureArea.max"), "texture region registered with the decal's texture area");
            Check(sys.Contains("m_Requester.UpdateMaxPixel(r.x, r.y, px)") && sys.Contains("m_Requester?.UpdateTexturesVTRequests();"), "texture requested each frame from the on-screen size");
            Check(Regex.IsMatch(sys, @"OnDestroy\(\)[\s\S]*?m_Requester\?\.Dispose\(\)[\s\S]*?base\.OnDestroy\(\)"), "requester (native lists) disposed on destroy");

            // distance: stock factor and mesh size
            Check(sys.Contains("mat.SetFloat(s_LodDistanceFactor, MergeArrowRender.DistanceFactor(a.MinLod));") && sys.Contains("\"colossal_LodDistanceFactor\""), "distance factor set from the min LOD (1.11.0 left it unset: arrows faded early)");
            Check(sys.Contains("meshData.m_MinLod") && sys.Contains("EstimateMinLod(a.Size)"), "min LOD from MeshData, else estimated");
            Check(sys.Contains("mat.SetVector(s_MeshSize, new float4(a.Size, center.y));") && !sys.Contains("new float4(a.Size, 0f)"), "mesh size = (size, centre y) as stock");
            Check(sys.Contains("RenderingUtils.SafeBounds(bounds)"), "mesh bounds made safe as stock");

            // log once: plain fallback, missing material, missing decal, missing mesh data
            Check(Regex.IsMatch(sys, @"a\.Mode != ArrowTextureMode\.VirtualTexture && s_Once\.First\(""plain "), "plain fallback logged once");
            Check(sys.Contains("s_Once.First(\"material \" + name)") && sys.Contains("s_Once.First(\"decal \" + name)") && sys.Contains("s_Once.First(\"meshdata \" + name)"), "missing material, decal properties and mesh data each logged once");
            Check(sys.Contains("if (a.Materials[mat] == null) continue;"), "a missing material part is skipped, not drawn null");

            // render-only: the new code writes nothing either
            var writes = new Regex(@"\b(AddComponent|AddComponentData|SetComponentData|SetComponent|RemoveComponent|CreateEntity|DestroyEntity|Instantiate|AddBuffer|SetBuffer<|SetSharedComponent|EntityCommandBuffer|CommandBuffer|CreationDefinition|GetComponentLookup\(false|GetBufferLookup\(false|GetRefRW|ISerializable|IEmptySerializable|Serialize|Deserialize|new GameObject|AddComponent<)\b");
            var offenders = new List<string>();
            foreach (Match m in writes.Matches(ren)) offenders.Add("render core: " + m.Value);
            Check(offenders.Count == 0, "render core writes nothing: " + string.Join("; ", offenders));
            Check(!Regex.IsMatch(ren, @"^\s*using\s+(Unity|UnityEngine|Game|Colossal)\b", RegexOptions.Multiline), "render core has no game or Unity dependency");
            // JR-T-075: VT re-init detected and rebound
            Check(sys.Contains("m_Vt.Bind(tss.VTDatabase, tss.mipBias)") && sys.Contains("m_Vt.Stale(tss.VTDatabase, tss.mipBias)"), "VT binding recorded against the game's VT database and mip bias, compared each frame");
            Check(Regex.IsMatch(sys, @"OnUpdate\(\)[\s\S]*?if \(VtStale\(\)\) RebindVt\(\);[\s\S]*?bool want"), "stale VT checked first thing every update (also while arrows are off)");
            Check(Regex.IsMatch(sys, @"void RebindVt\(\)[\s\S]*?m_Requester\?\.Dispose\(\)[\s\S]*?m_Requester = null;[\s\S]*?ReleaseMaterials\(m_Left\);[\s\S]*?m_Left = null;[\s\S]*?m_Right = null;[\s\S]*?m_Dirty = true;"), "rebind: requester disposed, material copies released, arrows reloaded on the next rebuild");
            Check(Regex.IsMatch(sys, @"OnBeginContextRendering[\s\S]*?if \(VtStale\(\)\) \{ m_Dirty = true; return; \}[\s\S]*?Draw\(cam"), "no draw or texture request with stale VT bindings");
            Check(Regex.IsMatch(sys, @"bool ok = m_Left != null[^;]*;\s*NoteVtBinding\(\);"), "binding noted after every (re)load");
            Check(!Regex.IsMatch(sys, @"BatchManagerSystem|ManagedBatchSystem\s*\.\s*ResetVT|ReloadVT\("), "the game's own VT reset is only observed, never called");
            Check(!Regex.IsMatch(sys, @"GetComponentData<MeshData>\([^)]*\)\s*=") && Regex.IsMatch(sys, @"EntityManager\.GetComponentData<MeshData>\(rpEntity\)"), "mesh data only read");
        }
    }
}
