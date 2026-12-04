using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>How the merge arrow material gets its texture.</summary>
    public enum ArrowTextureMode
    {
        /// <summary>The stock way: the decal's virtual-texture stacks bound to the material and streamed on request.</summary>
        VirtualTexture,
        /// <summary>No virtual-texture info for the arrow (or no streaming system): the material as loaded, VT off.</summary>
        Plain,
    }

    /// <summary>
    /// JR-T-072 (1.11.1): game-independent parts of the merge arrow draw, so they can be tested offline. The game side
    /// (Zipper/ZipperArrowSystem.cs) feeds these from the arrow prefab, the texture streaming system and the cameras.
    /// - which virtual-texture stacks to bind (as the game: stack 0 and 1, only where indexInStack >= 0),
    /// - the texture mode (VT when at least one stack is bindable and the streaming system is there, else plain),
    /// - the LOD the distance fade uses (the prefab's MeshData.m_MinLod when known, else the size estimate) and the
    ///   game's distance factor for it (2 ^ ((128 - lod) / 6)),
    /// - the on-screen pixel size of an arrow for the texture request (as the game's prefab renderer),
    /// - a log-once latch per message key.
    /// </summary>
    public static class MergeArrowRender
    {
        /// <summary>The game binds at most two stacks per material (stack config 0 and 1).</summary>
        public const int kStacks = 2;

        /// <summary>The game requests a texture region only above this many pixels (VTTextureRequester).</summary>
        public const float kMinRequestPixels = 4f;

        /// <summary>Stack config indices to bind, from each atlassing info's indexInStack (null or empty = none).</summary>
        public static List<int> BindableStacks(int[] indexInStack)
        {
            var list = new List<int>(kStacks);
            if (indexInStack == null) return list;
            for (int j = 0; j < kStacks && j < indexInStack.Length; j++)
                if (indexInStack[j] >= 0) list.Add(j);
            return list;
        }

        /// <summary>VT when the streaming system exists and some material has a bindable stack; plain otherwise.</summary>
        public static ArrowTextureMode ChooseMode(bool hasStreamingSystem, IEnumerable<int[]> materialIndexInStack)
        {
            if (!hasStreamingSystem || materialIndexInStack == null) return ArrowTextureMode.Plain;
            foreach (int[] m in materialIndexInStack)
                if (BindableStacks(m).Count > 0) return ArrowTextureMode.VirtualTexture;
            return ArrowTextureMode.Plain;
        }

        /// <summary>The LOD for the distance fade: the prefab's own MeshData.m_MinLod when read, else the estimate.</summary>
        public static int ChooseMinLod(bool hasMeshData, int meshDataMinLod, int estimatedMinLod)
        {
            int lod = hasMeshData ? meshDataMinLod : estimatedMinLod;
            return Math.Max(0, Math.Min(255, lod));
        }

        /// <summary>The game's distance factor for a LOD (RenderingUtils.CalculateDistanceFactor): 2 ^ ((128 - lod) / 6).</summary>
        public static float DistanceFactor(int lod) => (float)Math.Pow(2.0, (128 - lod) * (1.0 / 6.0));

        /// <summary>
        /// Arrow size on screen in pixels (the game's prefab renderer GetPixelSize): radius / distance * 360 / pi *
        /// pixelHeight / fieldOfView (degrees). Zero for a bad camera; distance clamped to 1 cm.
        /// </summary>
        public static float PixelSize(float radius, float distance, float pixelHeight, float fieldOfViewDeg)
        {
            if (!(radius > 0f) || !(pixelHeight > 0f) || !(fieldOfViewDeg > 0f) || float.IsNaN(distance)) return 0f;
            float d = Math.Max(0.01f, distance);
            return (float)(radius / d * 360.0 / Math.PI * pixelHeight / fieldOfViewDeg);
        }

        /// <summary>Bounding radius of the arrow (half the diagonal of its size), as the game's prefab renderer.</summary>
        public static float Radius(float sx, float sy, float sz) => 0.5f * (float)Math.Sqrt(sx * sx + sy * sy + sz * sz);
    }

    /// <summary>
    /// JR-T-075 (1.14.3): notices when the game re-initialises virtual texturing under the merge arrows. A texture
    /// setting change mid-session runs ManagedBatchSystem.ResetVT / ReloadVT, which calls
    /// TextureStreamingSystem.Initialize: that destroys the VT database and builds a new one (and may change the mip
    /// bias), so the stacks bound to the arrow material copies and the requester's registered textures point at the
    /// old database. The watch keeps the database object and mip bias the arrows were bound against; a different
    /// database object (or none) or a different mip bias = stale, the caller disposes the requester and binds again.
    /// Game-independent (the database is just an object reference), so it is tested offline.
    /// </summary>
    public sealed class VtEpochWatch
    {
        private object m_Database;
        private int m_MipBias;
        private bool m_Bound;

        /// <summary>True while the arrows hold VT bindings made against a database.</summary>
        public bool Bound => m_Bound;

        /// <summary>How many re-initialisations were noticed (status / log).</summary>
        public int Resets { get; private set; }

        /// <summary>Records the database and mip bias the arrow materials and requests were just bound against.</summary>
        public void Bind(object database, int mipBias)
        {
            m_Database = database;
            m_MipBias = mipBias;
            m_Bound = database != null;
        }

        /// <summary>No VT bindings held (plain arrows, or assets dropped): nothing can go stale.</summary>
        public void Forget()
        {
            m_Database = null;
            m_Bound = false;
        }

        /// <summary>True when bindings are held and the game's current database or mip bias differs from them.</summary>
        public bool Stale(object currentDatabase, int currentMipBias)
            => m_Bound && (!ReferenceEquals(currentDatabase, m_Database) || currentMipBias != m_MipBias);

        /// <summary>Stale: counts the reset and forgets the old bindings (the caller rebinds and calls Bind again).</summary>
        public bool CheckAndForget(object currentDatabase, int currentMipBias)
        {
            if (!Stale(currentDatabase, currentMipBias)) return false;
            Resets++;
            Forget();
            return true;
        }
    }

    /// <summary>Logs a message once per key (missing texture, plain fallback, ...); counts the repeats it swallowed.</summary>
    public sealed class OnceLog
    {
        private readonly HashSet<string> m_Seen = new HashSet<string>();
        public int Suppressed { get; private set; }

        /// <summary>True the first time a key is seen (the caller logs then), false afterwards.</summary>
        public bool First(string key)
        {
            if (m_Seen.Add(key ?? "")) return true;
            Suppressed++;
            return false;
        }

        public bool Seen(string key) => m_Seen.Contains(key ?? "");
    }
}
