using System.Threading;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using UnityEngine.Scripting;

namespace JunctionRules.Systems
{
    /// <summary>
    /// JR-T-059 (JR 1.6.9, performance only): tells <see cref="AccessClearSystem"/> (people and animals) when its static caches
    /// (the static part of each access lane's mouth corridor, the access lanes of each walking lane, B2's access spans of each
    /// pavement lane) may be stale. Runs at ModificationEnd, every frame (also while paused): after the game's net modification
    /// systems (LaneSystem, LaneOverlapSystem in Modification4B) and before the simulation of the same frame (SimulationSystem
    /// runs in LateUpdate, after MainLoop's ModificationSystem; CleanUpSystem removes Updated / Deleted / Created at Cleanup).
    /// Any lane, edge or node that is Updated, Deleted or Created, and any building Created or Deleted (not Temp: tool previews),
    /// bumps <see cref="Generation"/>.
    /// Edges and nodes are watched as well as lanes: LaneOverlapSystem rebuilds the overlap buffers of the edges at an Updated node
    /// without tagging those lanes (see Parking/BoxParkingSystem.cs, review F1). One cheap test per query (no job is waited on).
    /// Coarse on purpose: any net change anywhere drops every cache (rebuilt on next use).
    /// </summary>
    public class AccessLaneWatchSystem : GameSystemBase
    {
        private static int s_Generation;
        private static int s_Alive;

        /// <summary>Bumped on every net change (and on create / load). Read by AccessClearSystem on the main thread.</summary>
        public static uint Generation => unchecked((uint)Volatile.Read(ref s_Generation));

        /// <summary>The watcher runs: the caches may be kept across updates. False (not registered, destroyed): AccessClearSystem reads everything fresh every update (1.6.8).</summary>
        public static bool Alive => Volatile.Read(ref s_Alive) > 0;

        private EntityQuery m_Lanes;
        private EntityQuery m_Edges;
        private EntityQuery m_Nodes;
        private EntityQuery m_Buildings;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Lanes = Changed(ComponentType.ReadOnly<Lane>());
            m_Edges = Changed(ComponentType.ReadOnly<Edge>());
            m_Nodes = Changed(ComponentType.ReadOnly<Node>());
            // a building created or removed (the owner of an access lane's building end; its entity is cached as the hold family)
            m_Buildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>() },
                Any = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Created>() },
                None = new[] { ComponentType.ReadOnly<Temp>() },
            });
            Interlocked.Increment(ref s_Generation);
            Interlocked.Increment(ref s_Alive);
        }

        private EntityQuery Changed(ComponentType type) => GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { type },
            Any = new[] { ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Created>() },
            None = new[] { ComponentType.ReadOnly<Temp>() },
        });

        [Preserve]
        protected override void OnDestroy()
        {
            Interlocked.Decrement(ref s_Alive);
            Interlocked.Increment(ref s_Generation);
            base.OnDestroy();
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (!m_Lanes.IsEmptyIgnoreFilter || !m_Edges.IsEmptyIgnoreFilter || !m_Nodes.IsEmptyIgnoreFilter
                || !m_Buildings.IsEmptyIgnoreFilter)
                Interlocked.Increment(ref s_Generation);
        }

        /// <summary>A loaded game: every entity may be new (a cached key could name a new entity).</summary>
        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            Interlocked.Increment(ref s_Generation);
        }

        [Preserve]
        public AccessLaneWatchSystem() { }
    }
}
