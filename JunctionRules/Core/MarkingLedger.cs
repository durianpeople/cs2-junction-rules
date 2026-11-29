using System;
using System.Collections.Generic;

namespace JunctionRules.Core
{
    /// <summary>
    /// The entity side of the marking hide (Paint/MarkingHider.cs implements it on the EntityManager; the tests on a fake).
    /// Lanes carry our cut list (Game.Net.CutRange buffer), objects our hide tag (Game.Tools.Hidden); a re-render is the
    /// BatchesUpdated tag.
    /// </summary>
    internal interface IMarkingWorld<T>
    {
        /// <summary>The entity exists (deleted or not).</summary>
        bool Exists(T e);
        /// <summary>The entity exists and is not being deleted.</summary>
        bool Alive(T e);
        bool IsTemp(T e);
        bool HasCut(T lane);
        /// <summary>Adds or overwrites the cut list and queues a re-render.</summary>
        void WriteCut(T lane, IList<MarkingMask.Range> ranges);
        /// <summary>Takes the cut list off (structural change). No re-render.</summary>
        void RemoveCut(T lane);
        /// <summary>Empties the cut list in place (no structural change; an empty list cuts nothing). No re-render.</summary>
        void EmptyCut(T lane);
        bool HasHidden(T o);
        /// <summary>Adds the hide tag and queues a re-render.</summary>
        void AddHidden(T o);
        /// <summary>Takes the hide tag off. No re-render.</summary>
        void RemoveHidden(T o);
        /// <summary>Queues a re-render of the entity.</summary>
        void Rerender(T e);
    }

    /// <summary>JR-T-080: who asked for a marking cut / hide (one ledger, several owners; the entities carry the union).</summary>
    internal static class MarkingOwner
    {
        /// <summary>Road markings under the yellow boxes (0.4.4, JR-T-011 B).</summary>
        public const int Box = 0;
        /// <summary>The lane line between the merging lanes of a zipper merge (JR-T-080).</summary>
        public const int Zipper = 1;

        public static string Name(int owner) => owner == Zipper ? "zipper merges" : "yellow boxes";
    }

    /// <summary>Outcome of <see cref="MarkingLedger{T}.StripForSave"/>.</summary>
    internal struct MarkingStripResult
    {
        /// <summary>Nothing to strip (nothing hidden, or already stripped for this save).</summary>
        public bool Skipped;
        public int Lanes;
        public int Objects;
        /// <summary>Entities whose first take-off failed and were tried again.</summary>
        public int Retried;
        /// <summary>Lanes whose buffer could not be taken off but was emptied in place (saved empty = nothing cut).</summary>
        public int Emptied;
        /// <summary>Lanes that may still carry our cuts in the save (all three ways failed).</summary>
        public int StillCut;
        /// <summary>Objects whose Hidden could not be taken off (Hidden is not a saved type).</summary>
        public int HiddenLeft;
        public Exception First;

        public bool Clean => StillCut == 0 && HiddenLeft == 0;
    }

    /// <summary>
    /// JR-T-013e (G2): the bookkeeping of the marking hide, game-free so the strip / restore / clear order is tested
    /// (tests/JunctionRules.Tests/MarkingLedgerTests.cs). Tracks which lanes carry OUR cut list (with its ranges) and which
    /// objects carry OUR hide tag. Rules:
    /// - A lane / object is tracked BEFORE its write, so a failure half way still leaves it in Clear / StripForSave's reach.
    /// - StripForSave takes ours off without a re-render (no flicker during a save); the next Restore (Sync / Tick) puts
    ///   them back with a re-render. A lane that someone else cut meanwhile is dropped ("theirs now").
    /// - StripForSave never leaves a cut silently: failed lanes are retried, then emptied in place; the result counts what
    ///   is left so the caller logs it.
    /// - Clear always queues a re-render of every tracked entity; while stripped it only takes off what is still ours
    ///   (emptied buffers) and drops the pending restore, so the render never stays cut.
    /// JR-T-080: several owners (<see cref="MarkingOwner"/>: yellow boxes, zipper merges) share one ledger. Each owner
    /// states its own wanted cuts / hides; the entities carry the UNION (lane ranges merged, MarkingMask.Union). Changing
    /// or clearing one owner never un-hides what another owner still wants (a lane both cut keeps the other's ranges).
    /// </summary>
    internal sealed class MarkingLedger<T>
    {
        /// <summary>JR-T-080: each owner's wanted lane ranges / objects (the entities carry the union).</summary>
        private readonly Dictionary<int, Dictionary<T, List<MarkingMask.Range>>> m_OwnerLanes = new Dictionary<int, Dictionary<T, List<MarkingMask.Range>>>();
        private readonly Dictionary<int, HashSet<T>> m_OwnerObjects = new Dictionary<int, HashSet<T>>();
        private readonly Dictionary<T, List<MarkingMask.Range>> m_Lanes = new Dictionary<T, List<MarkingMask.Range>>();
        private readonly HashSet<T> m_Objects = new HashSet<T>();
        /// <summary>Lanes whose cut list was emptied in place by a failed strip (the buffer left on is still ours).</summary>
        private readonly HashSet<T> m_Emptied = new HashSet<T>();
        private bool m_Stripped;

        public int LaneCount => m_Lanes.Count;
        public int ObjectCount => m_Objects.Count;
        public bool IsEmpty => m_Lanes.Count == 0 && m_Objects.Count == 0;
        public bool Stripped => m_Stripped;
        public bool TracksLane(T lane) => m_Lanes.ContainsKey(lane);
        public bool TracksObject(T o) => m_Objects.Contains(o);
        public IEnumerable<T> Lanes => m_Lanes.Keys;
        public IEnumerable<T> Objects => m_Objects;

        /// <summary>True when the owner has wanted cuts / hides recorded.</summary>
        public bool HasOwner(int owner) => m_OwnerLanes.ContainsKey(owner);

        /// <summary>The yellow-box owner's <see cref="Sync(IMarkingWorld{T}, int, IDictionary{T, List{MarkingMask.Range}}, ICollection{T})"/>.</summary>
        public void Sync(IMarkingWorld<T> w, IDictionary<T, List<MarkingMask.Range>> wantLanes, ICollection<T> wantObjects)
            => Sync(w, MarkingOwner.Box, wantLanes, wantObjects);

        /// <summary>
        /// JR-T-080: records the owner's wanted cuts / hides (replacing its earlier ones) and makes the entities carry the
        /// union of every owner's (puts a stripped state back first). Throws on a write failure.
        /// </summary>
        public void Sync(IMarkingWorld<T> w, int owner, IDictionary<T, List<MarkingMask.Range>> wantLanes, ICollection<T> wantObjects)
        {
            m_OwnerLanes[owner] = new Dictionary<T, List<MarkingMask.Range>>(wantLanes);
            m_OwnerObjects[owner] = new HashSet<T>(wantObjects);
            SyncUnion(w);
        }

        /// <summary>
        /// JR-T-080: forgets one owner's cuts / hides; what other owners still want stays (lanes keep the other owners'
        /// ranges). The last owner going = <see cref="Clear"/>. Never throws; returns the failures.
        /// </summary>
        public int ClearOwner(IMarkingWorld<T> w, int owner, out Exception first)
        {
            first = null;
            m_OwnerLanes.Remove(owner);
            m_OwnerObjects.Remove(owner);
            if (m_OwnerLanes.Count == 0) return Clear(w, out first);
            try { SyncUnion(w); return 0; }
            catch (Exception e) { first = e; return 1; }
        }

        /// <summary>The union of every owner's wanted state, applied (tracked before written).</summary>
        private void SyncUnion(IMarkingWorld<T> w)
        {
            RestoreIfStripped(w);
            // review fix (JR-T-080): an owner's recorded wants outlive its lanes (a road edit re-creates the marking lanes
            // before the owner re-syncs); another owner's sync must not write a cut onto a dead entity (throws) -> forget them
            foreach (var ol in m_OwnerLanes.Values)
            {
                List<T> dead = null;
                foreach (T k in ol.Keys) if (!w.Alive(k)) (dead ??= new List<T>()).Add(k);
                if (dead != null) foreach (T k in dead) ol.Remove(k);
            }
            var wantLanes = new Dictionary<T, List<MarkingMask.Range>>();
            var wantObjects = new HashSet<T>();
            if (m_OwnerLanes.Count == 1)
            {
                foreach (var l in m_OwnerLanes.Values) foreach (var kv in l) wantLanes[kv.Key] = kv.Value;
            }
            else
            {
                var perLane = new Dictionary<T, List<IList<MarkingMask.Range>>>();
                foreach (var l in m_OwnerLanes.Values)
                    foreach (var kv in l)
                    {
                        if (!perLane.TryGetValue(kv.Key, out var lists)) perLane[kv.Key] = lists = new List<IList<MarkingMask.Range>>();
                        lists.Add(kv.Value);
                    }
                foreach (var kv in perLane) wantLanes[kv.Key] = kv.Value.Count == 1 ? new List<MarkingMask.Range>(kv.Value[0]) : MarkingMask.Union(kv.Value);
            }
            foreach (var o in m_OwnerObjects.Values) wantObjects.UnionWith(o);
            foreach (T lane in new List<T>(m_Lanes.Keys))
            {
                if (!wantLanes.ContainsKey(lane)) { UncutLane(w, lane); m_Lanes.Remove(lane); }
            }
            foreach (var kv in wantLanes)
            {
                if (m_Lanes.TryGetValue(kv.Key, out var have) && MarkingMask.SameRanges(have, kv.Value) && w.HasCut(kv.Key)) continue;
                m_Lanes[kv.Key] = kv.Value;   // tracked BEFORE the write
                w.WriteCut(kv.Key, kv.Value);
            }
            foreach (T o in new List<T>(m_Objects))
            {
                if (!wantObjects.Contains(o)) { Unhide(w, o); m_Objects.Remove(o); }
            }
            foreach (T o in wantObjects)
            {
                m_Objects.Add(o);   // tracked BEFORE the write
                if (!w.HasHidden(o)) w.AddHidden(o);
            }
        }

        /// <summary>Once per frame: puts a stripped state back; re-hides an object a tool un-hid; forgets gone objects.</summary>
        public void Tick(IMarkingWorld<T> w)
        {
            RestoreIfStripped(w);
            if (m_Objects.Count == 0) return;
            List<T> gone = null;
            foreach (T o in m_Objects)
            {
                if (!w.Alive(o)) { (gone ??= new List<T>()).Add(o); continue; }
                if (!w.HasHidden(o) && !w.IsTemp(o)) w.AddHidden(o);
            }
            if (gone != null) foreach (T o in gone) m_Objects.Remove(o);
        }

        /// <summary>
        /// Removes everything of ours and queues a re-render of every tracked entity (also while stripped: the save took the
        /// buffers off without one, so the render is still cut). Drops a pending restore. Never throws; returns the failures.
        /// </summary>
        public int Clear(IMarkingWorld<T> w, out Exception first)
        {
            first = null;
            int failed = 0;
            foreach (T lane in m_Lanes.Keys)
            {
                try
                {
                    if (!w.Alive(lane)) continue;
                    // stripped: the buffer still on is ours only if we emptied it; otherwise it is someone else's
                    if (w.HasCut(lane) && (!m_Stripped || m_Emptied.Contains(lane))) w.RemoveCut(lane);
                    w.Rerender(lane);
                }
                catch (Exception e) { failed++; first = first ?? e; }
            }
            foreach (T o in m_Objects)
            {
                try
                {
                    if (!w.Alive(o)) continue;
                    if (!m_Stripped && w.HasHidden(o)) w.RemoveHidden(o);
                    w.Rerender(o);
                }
                catch (Exception e) { failed++; first = first ?? e; }
            }
            Forget();
            return failed;
        }

        /// <summary>A new city: the old entities are gone; just forget them.</summary>
        public void Forget()
        {
            m_Lanes.Clear();
            m_Objects.Clear();
            m_Emptied.Clear();
            m_OwnerLanes.Clear();
            m_OwnerObjects.Clear();
            m_Stripped = false;
        }

        /// <summary>
        /// Right before the city is serialized: takes our cut lists / hide tags off (no re-render). One entity at a time,
        /// failures retried once, then (lanes) emptied in place. Never throws.
        /// </summary>
        public MarkingStripResult StripForSave(IMarkingWorld<T> w)
        {
            var r = new MarkingStripResult();
            if (m_Stripped || IsEmpty) { r.Skipped = true; return r; }
            m_Stripped = true;   // set first: whatever happens below, the next Restore puts back what is still ours
            r.Lanes = m_Lanes.Count;
            r.Objects = m_Objects.Count;
            var failedLanes = new List<T>();
            var failedObjects = new List<T>();
            foreach (T lane in m_Lanes.Keys)
            {
                try { if (w.Exists(lane) && w.HasCut(lane)) w.RemoveCut(lane); }
                catch (Exception e) { failedLanes.Add(lane); r.First = r.First ?? e; }
            }
            foreach (T o in m_Objects)
            {
                try { if (w.Exists(o) && w.HasHidden(o)) w.RemoveHidden(o); }
                catch (Exception e) { failedObjects.Add(o); r.First = r.First ?? e; }
            }
            r.Retried = failedLanes.Count + failedObjects.Count;
            foreach (T lane in failedLanes)
            {
                try { if (w.Exists(lane) && w.HasCut(lane)) w.RemoveCut(lane); continue; }
                catch (Exception e) { r.First = r.First ?? e; }
                try { if (!w.Exists(lane)) continue; w.EmptyCut(lane); m_Emptied.Add(lane); r.Emptied++; }
                catch (Exception e) { r.StillCut++; r.First = r.First ?? e; }
            }
            foreach (T o in failedObjects)
            {
                try { if (w.Exists(o) && w.HasHidden(o)) w.RemoveHidden(o); }
                catch (Exception e) { r.HiddenLeft++; r.First = r.First ?? e; }
            }
            return r;
        }

        private void RestoreIfStripped(IMarkingWorld<T> w)
        {
            if (!m_Stripped) return;
            m_Stripped = false;
            foreach (var kv in new List<KeyValuePair<T, List<MarkingMask.Range>>>(m_Lanes))
            {
                if (!w.Alive(kv.Key)) { DropLane(kv.Key); continue; }
                if (w.HasCut(kv.Key) && !m_Emptied.Contains(kv.Key)) { DropLane(kv.Key); continue; }   // someone else's now
                w.WriteCut(kv.Key, kv.Value);   // with a re-render: re-instanced meanwhile (LOD / camera)? rebuild to be sure
            }
            m_Emptied.Clear();
            foreach (T o in new List<T>(m_Objects))
            {
                if (!w.Alive(o)) { m_Objects.Remove(o); continue; }
                if (!w.HasHidden(o)) w.AddHidden(o);
            }
        }

        /// <summary>Forgets a lane that is gone or is someone else's now: no owner may write to it again.</summary>
        private void DropLane(T lane)
        {
            m_Lanes.Remove(lane);
            foreach (var ol in m_OwnerLanes.Values) ol.Remove(lane);
        }

        private static void UncutLane(IMarkingWorld<T> w, T lane)
        {
            if (!w.Alive(lane)) return;
            if (w.HasCut(lane)) w.RemoveCut(lane);
            w.Rerender(lane);
        }

        private static void Unhide(IMarkingWorld<T> w, T o)
        {
            if (!w.Alive(o)) return;
            if (w.HasHidden(o)) w.RemoveHidden(o);
            w.Rerender(o);
        }
    }
}
