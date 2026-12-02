// JR-T-088 step 3b (owner's carry-on rule, 1 Dec 2026): what the box room scan (RoomScan) reads, handed to CarryOn.Decide.
// Pure, Burst-compatible: fixed slots (no arrays, no managed allocation, no recursion).
namespace JunctionRules.Core
{
    /// <summary>JR-T-088: sixteen fixed slots of a struct (Burst-safe stand-in for a small array).</summary>
    public struct CarryOnSlots<T> where T : struct
    {
        public const int Capacity = 16;
        private T m0, m1, m2, m3, m4, m5, m6, m7, m8, m9, m10, m11, m12, m13, m14, m15;

        public T this[int i]
        {
            readonly get
            {
                switch (i)
                {
                    case 0: return m0; case 1: return m1; case 2: return m2; case 3: return m3;
                    case 4: return m4; case 5: return m5; case 6: return m6; case 7: return m7;
                    case 8: return m8; case 9: return m9; case 10: return m10; case 11: return m11;
                    case 12: return m12; case 13: return m13; case 14: return m14; default: return m15;
                }
            }
            set
            {
                switch (i)
                {
                    case 0: m0 = value; break; case 1: m1 = value; break; case 2: m2 = value; break; case 3: m3 = value; break;
                    case 4: m4 = value; break; case 5: m5 = value; break; case 6: m6 = value; break; case 7: m7 = value; break;
                    case 8: m8 = value; break; case 9: m9 = value; break; case 10: m10 = value; break; case 11: m11 = value; break;
                    case 12: m12 = value; break; case 13: m13 = value; break; case 14: m14 = value; break; default: m15 = value; break;
                }
            }
        }
    }

    /// <summary>JR-T-088: one vehicle the scan read, with its name (entity index / version) for the hold's Blocker.</summary>
    public struct CarryOnFeedCar
    {
        public CarryOnVehicle V;
        public int Index, Version;
        /// <summary>
        /// JR-T-088 step 4: its own path leaves x's path at <see cref="LeaveAt"/> (scan metres): x's items from there on are
        /// not on its path; its own-path items (<see cref="CarryOnFeed.AddOwn"/>) follow instead. False = it follows x's path.
        /// </summary>
        public bool Leaves;
        public float LeaveAt;
        /// <summary>
        /// JR-T-089 item 3a: 0 = it stands / drives on x's path; k > 0 = on the OWN path of read slot k-1 past that vehicle's
        /// leave point (<see cref="CarryOnFeed.AddOwnCar"/>): a Vehicle item in that vehicle's own range only, never in x's.
        /// </summary>
        public int OwnPath;
        /// <summary>
        /// JR-T-089 item 3c: a rejoin past the cap (<see cref="CarryOnFeed.AddRejoin"/>): its own path from <see cref="CutAt"/>
        /// (own scan m) on is not known (F4: a hidden span in its own range).
        /// </summary>
        public bool Cut;
        public float CutAt;
    }

    /// <summary>
    /// JR-T-089 item 3c: a leaving vehicle's path is back on x's path from own scan m <see cref="OwnAt"/> (= x's scan m
    /// <see cref="XAt"/>) until x's scan m <see cref="XLeave"/> (it leaves again there; +inf = to the end of x's scan).
    /// </summary>
    public struct CarryOnRejoin
    {
        public int Slot;
        public float OwnAt, XAt, XLeave;
    }

    /// <summary>
    /// JR-T-088 step 3b: the vehicles (seen or not), fixed red / amber stop lines and no-stop zones a box room scan read, in
    /// scan coordinates (metres past the box's far edge). <see cref="Build"/> turns them into CarryOn items sorted by
    /// position; the vehicles are exposed far to near (index 0 = the furthest read) so the fixed-point passes settle in one
    /// pass on a plain queue. x (the car) reads the shared items (<see cref="SharedCount"/>). Open point (digest): at most
    /// <see cref="MaxCars"/> vehicles and <see cref="MaxLights"/> lights; a further vehicle sets <see cref="Overflow"/> (the
    /// rest of the road counts as hidden).
    /// JR-T-088 step 4a (per-vehicle ranges): the items along x's path are SHARED (one sorted list; a vehicle that follows
    /// x's path reads from the first item ahead of it to the end of the shared list). A vehicle whose own path leaves x's
    /// (<see cref="SetLeave"/>) gets its OWN contiguous range after the shared list: a copy of the shared items ahead of it
    /// before the leave point (clear / hidden spans cut there), its own-path items (<see cref="AddOwn"/>: signals, stop /
    /// give-way lines, zebras, boxes, junctions, hidden spans, positions continuing along its own path) and its seen-clear
    /// front gap, sorted. Fixed slots: <see cref="MaxItems"/> items in all, <see cref="MaxOwn"/> own items; a copy that
    /// does not fit is cut at the leave point (<see cref="OwnDropped"/>: the rest of its path is not known, as a hidden span).
    /// </summary>
    public struct CarryOnFeed : ICarryOnData
    {
        public const int MaxCars = CarryOnSlots<CarryOnFeedCar>.Capacity;
        public const int MaxLights = 4;
        public const int MaxItems = 4 * CarryOnSlots<CarryOnItem>.Capacity;
        /// <summary>JR-T-088 step 4a: own-path items (all vehicles together).</summary>
        public const int MaxOwn = CarryOnSlots<CarryOnItem>.Capacity;
        /// <summary>JR-T-089 item 3c: rejoined stretches (all vehicles together).</summary>
        public const int MaxJoins = CarryOnSlots<CarryOnRejoin>.Capacity;

        private CarryOnSlots<CarryOnFeedCar> m_Cars;   // read order (nearest first)
        private CarryOnSlots<CarryOnAnswer> m_Answers; // exposed order (furthest first)
        private CarryOnSlots<CarryOnItem> m_ItemsA, m_ItemsB, m_ItemsC, m_ItemsD;
        private CarryOnSlots<CarryOnItem> m_Own;       // own-path items; Vehicle = the owner's read slot
        private CarryOnSlots<CarryOnItem> m_Shared;    // extra shared items on x's path (hidden spans, 4c)
        private CarryOnSlots<CarryOnRejoin> m_Joins;   // JR-T-089 3c: rejoined stretches, in feed order per vehicle
        private int m_JoinN;
        private float m_L0, m_L1, m_L2, m_L3;
        private int m_CarN, m_LightN, m_ItemN, m_OwnN, m_SharedExtraN, m_SharedN;
        /// <summary>A vehicle was read with every slot full: the road past the last one kept counts as hidden.</summary>
        public bool Overflow;
        /// <summary>JR-T-088 step 4a (probe): own-path items dropped (pool full) and own ranges cut at the leave point (items full).</summary>
        public int OwnDropped;
        /// <summary>JR-T-088 step 4e (why-note): vehicles read past the <see cref="MaxCars"/> cap (treated as hidden) and red / amber lights past the <see cref="MaxLights"/> cap (not read).</summary>
        public int CarsDropped, LightsDropped;
        /// <summary>JR-T-088 step 4e: the vehicle or light cap was hit in this feed.</summary>
        public readonly bool CapHit => CarsDropped > 0 || LightsDropped > 0;

        public readonly int CarCount => m_CarN;
        public readonly int ItemCount => m_ItemN;
        /// <summary>JR-T-088 step 4a: the shared items (x's path) are 0..SharedCount-1; x reads only these.</summary>
        public readonly int SharedCount => m_SharedN;
        public readonly int OwnCount => m_OwnN;
        /// <summary>JR-T-089 item 3c: rejoined stretches fed.</summary>
        public readonly int JoinCount => m_JoinN;

        /// <summary>JR-T-088 step 4c: a vehicle read so far covers <paramref name="at"/> (scan m, its rear..front): the road there is known (it stands on it).</summary>
        public readonly bool Covers(float at) => CoversOn(0, at);

        /// <summary>JR-T-089 item 3a: a vehicle read on read slot <paramref name="slot"/>'s own path covers <paramref name="at"/> (scan m along that path).</summary>
        public readonly bool CoversOwn(int slot, float at) => slot >= 0 && CoversOn(slot + 1, at);

        private readonly bool CoversOn(int path, float at)
        {
            for (int r = 0; r < m_CarN; r++)
            {
                if (m_Cars[r].OwnPath != path) continue;
                CarryOnVehicle v = m_Cars[r].V;
                if (!(at < v.Rear) && !(at > v.Front)) return true;
            }
            return false;
        }

        /// <summary>JR-T-088 step 4a: the read slot (0 = nearest read) of the vehicle named <paramref name="index"/> / <paramref name="version"/>; -1 = not read.</summary>
        public readonly int FindCar(int index, int version)
        {
            if (index == 0 && version == 0) return -1;
            for (int r = 0; r < m_CarN; r++) if (m_Cars[r].Index == index && m_Cars[r].Version == version) return r;
            return -1;
        }

        /// <summary>JR-T-088 step 4a: read slot <paramref name="slot"/>'s own path leaves x's path at <paramref name="at"/> (scan m).</summary>
        public void SetLeave(int slot, float at)
        {
            if (slot < 0 || slot >= m_CarN || m_Cars[slot].OwnPath != 0) return;   // JR-T-089 3a: one level of own paths
            CarryOnFeedCar c = m_Cars[slot];
            c.Leaves = true;
            c.LeaveAt = at;
            m_Cars[slot] = c;
        }

        /// <summary>
        /// JR-T-089 item 3c: read slot <paramref name="slot"/>'s own path (it leaves x's path: <see cref="SetLeave"/>) comes back
        /// onto x's path at own scan m <paramref name="ownAt"/> = x's scan m <paramref name="xAt"/>. From there it reads x's
        /// shared items (shifted by ownAt - xAt) until it leaves again (<see cref="LeaveAgain"/>). Needs the last stretch to be
        /// its own (not already rejoined) and ownAt past its leave point / last leave-again. False = a bad call, or the store
        /// is full (F4: counted in <see cref="OwnDropped"/>; its path from ownAt on counts as hidden).
        /// </summary>
        public bool AddRejoin(int slot, float ownAt, float xAt)
        {
            if (slot < 0 || slot >= m_CarN || !m_Cars[slot].Leaves || m_Cars[slot].OwnPath != 0 || m_Cars[slot].Cut) return false;
            float after = m_Cars[slot].LeaveAt;
            for (int j = 0; j < m_JoinN; j++)
            {
                if (m_Joins[j].Slot != slot) continue;
                if (float.IsPositiveInfinity(m_Joins[j].XLeave)) return false;          // still on x's path
                after = m_Joins[j].OwnAt + (m_Joins[j].XLeave - m_Joins[j].XAt);
            }
            if (!(ownAt >= after) || float.IsNaN(xAt)) return false;   // equal: a zero-length lane between
            if (m_JoinN >= MaxJoins)
            {
                OwnDropped++;
                CarryOnFeedCar c = m_Cars[slot];
                c.Cut = true;
                c.CutAt = ownAt;
                m_Cars[slot] = c;
                return false;
            }
            m_Joins[m_JoinN++] = new CarryOnRejoin { Slot = slot, OwnAt = ownAt, XAt = xAt, XLeave = float.PositiveInfinity };
            return true;
        }

        /// <summary>
        /// JR-T-089 item 3c: read slot <paramref name="slot"/>, back on x's path (<see cref="AddRejoin"/>), leaves it again at
        /// own scan m <paramref name="ownAt"/>; own items past it follow (<see cref="AddOwn"/>). False = not rejoined / bad.
        /// </summary>
        public bool LeaveAgain(int slot, float ownAt)
        {
            for (int j = m_JoinN - 1; j >= 0; j--)
            {
                if (m_Joins[j].Slot != slot) continue;
                CarryOnRejoin r = m_Joins[j];
                if (!float.IsPositiveInfinity(r.XLeave) || !(ownAt >= r.OwnAt)) return false;
                r.XLeave = r.XAt + (ownAt - r.OwnAt);
                m_Joins[j] = r;
                return true;
            }
            return false;
        }

        /// <summary>
        /// JR-T-089 item 3c: shared item <paramref name="it"/> as read on rejoined stretch <paramref name="j"/> (own scan m),
        /// false = not on it. Spans and zones are clipped to the stretch; a vehicle on it (not <paramref name="self"/>) keeps
        /// its own position in B (the evaluator follows its stop shifted by A - B); point items lie in [XAt, XLeave).
        /// </summary>
        private readonly bool OnJoin(in CarryOnRejoin j, int self, ref CarryOnItem it)
        {
            float off = j.OwnAt - j.XAt;
            switch (it.Kind)
            {
                case CarryOnItemKind.Vehicle:
                    if (it.Vehicle == self || !(it.A < j.XLeave) || !(GetVehicle(it.Vehicle).Front > j.XAt)) return false;
                    it.A += off;                         // B stays its rear on x's path
                    return true;
                case CarryOnItemKind.ClearTo:
                case CarryOnItemKind.Hidden:
                case CarryOnItemKind.Box:
                case CarryOnItemKind.Zebra:
                    if (!(it.A < j.XLeave) || !(it.B > j.XAt)) return false;
                    if (it.A < j.XAt) it.A = j.XAt;
                    if (it.B > j.XLeave) it.B = j.XLeave;
                    it.A += off; it.B += off;
                    return true;
                default:
                    if (it.A < j.XAt || !(it.A < j.XLeave)) return false;
                    it.A += off; it.B += off;
                    return true;
            }
        }

        /// <summary>
        /// JR-T-088 step 4a: an item on read slot <paramref name="slot"/>'s own path past its leave point (any kind but Vehicle;
        /// position continuing along its own path in scan m). False = pool full (<see cref="OwnDropped"/>) or a bad slot / kind.
        /// </summary>
        public bool AddOwn(int slot, CarryOnItem it)
        {
            if (slot < 0 || slot >= m_CarN || it.Kind == CarryOnItemKind.Vehicle) return false;
            if (m_OwnN >= MaxOwn) { OwnDropped++; return false; }
            it.Vehicle = slot;
            m_Own[m_OwnN++] = it;
            return true;
        }

        /// <summary>
        /// JR-T-088 step 4a/4c: an extra item on x's path every vehicle following it reads (a hidden span, a control). At most
        /// <see cref="MaxOwn"/>; false = full (the caller treats the rest as not read).
        /// </summary>
        public bool AddShared(CarryOnItem it)
        {
            if (it.Kind == CarryOnItemKind.Vehicle || m_SharedExtraN >= MaxOwn) return false;
            m_Shared[m_SharedExtraN++] = it;
            return true;
        }

        /// <summary>A vehicle read at <paramref name="rear"/> (m). False = no slot left (<see cref="Overflow"/>).</summary>
        public bool AddCar(float rear, float length, float credit, float speed, bool seen, int index, int version)
        {
            if (m_CarN >= MaxCars) { Overflow = true; CarsDropped++; return false; }
            float len = length > 0f ? length : 0f;
            m_Cars[m_CarN++] = new CarryOnFeedCar
            {
                V = new CarryOnVehicle
                {
                    Speed = speed, Speed1 = float.NaN, Speed2 = float.NaN, Length = len, Rear = rear, Front = rear + len,
                    BrakingCredit = credit > 0f ? credit : 0f, Seen = seen,
                },
                Index = index, Version = version,
            };
            return true;
        }

        /// <summary>
        /// JR-T-089 item 3a: a vehicle read on read slot <paramref name="slot"/>'s OWN path past its leave point (that slot must
        /// leave x's path: <see cref="SetLeave"/>; <paramref name="rear"/> continues along its own path in scan m). Same cap as
        /// <see cref="AddCar"/> (F4: a vehicle past the cap sets <see cref="Overflow"/>, counted in <see cref="CarsDropped"/>).
        /// It reads its own items from that vehicle's own range; only that vehicle reads it. False = cap full, bad slot, or
        /// already read.
        /// </summary>
        public bool AddOwnCar(int slot, float rear, float length, float credit, float speed, bool seen, int index, int version)
        {
            if (slot < 0 || slot >= m_CarN || !m_Cars[slot].Leaves || m_Cars[slot].OwnPath != 0 || FindCar(index, version) >= 0) return false;
            if (!AddCar(rear, length, credit, speed, seen, index, version)) return false;
            CarryOnFeedCar c = m_Cars[m_CarN - 1];
            c.OwnPath = slot + 1;
            m_Cars[m_CarN - 1] = c;
            return true;
        }

        /// <summary>JR-T-089 item 3a: read slot <paramref name="slot"/> (0 = nearest read; not the exposed far-to-near index): its name, vehicle and path.</summary>
        public readonly CarryOnFeedCar CarAt(int slot) => m_Cars[slot];

        /// <summary>A further element of the last vehicle read (an artic's tractor): stretches its front to <paramref name="front"/>.</summary>
        public void ExtendLast(int index, int version, float front)
        {
            if (m_CarN <= 0) return;
            CarryOnFeedCar c = m_Cars[m_CarN - 1];
            if (c.Index != index || c.Version != version || (index == 0 && version == 0) || !(front > c.V.Front)) return;
            c.V.Front = front;
            c.V.Length = front - c.V.Rear;
            m_Cars[m_CarN - 1] = c;
        }

        /// <summary>A red / amber stop line at <paramref name="at"/> (m).</summary>
        public void AddLight(float at)
        {
            switch (m_LightN)
            {
                case 0: m_L0 = at; break;
                case 1: m_L1 = at; break;
                case 2: m_L2 = at; break;
                case 3: m_L3 = at; break;
                default: LightsDropped++; return;   // JR-T-088 4e: counted for the why-note
            }
            m_LightN++;
        }

        private readonly float Light(int i) => i == 0 ? m_L0 : i == 1 ? m_L1 : i == 2 ? m_L2 : m_L3;

        /// <summary>The name of exposed vehicle <paramref name="i"/> (far to near).</summary>
        public readonly void Name(int i, out int index, out int version)
        {
            CarryOnFeedCar c = m_Cars[m_CarN - 1 - i];
            index = c.Index; version = c.Version;
        }

        private void PutItem(CarryOnItem it)
        {
            if (m_ItemN >= MaxItems) return;
            SetItem(m_ItemN++, it);
        }

        private void SetItem(int k, CarryOnItem it)
        {
            const int C = CarryOnSlots<CarryOnItem>.Capacity;
            if (k < C) m_ItemsA[k] = it;
            else if (k < 2 * C) m_ItemsB[k - C] = it;
            else if (k < 3 * C) m_ItemsC[k - 2 * C] = it;
            else m_ItemsD[k - 3 * C] = it;
        }

        /// <summary>Stable insertion sort of items lo..hi-1 by position (nearest first).</summary>
        private void SortItems(int lo, int hi)
        {
            for (int k = lo + 1; k < hi; k++)
            {
                CarryOnItem it = GetItem(k);
                int j = k - 1;
                while (j >= lo && GetItem(j).A > it.A) { SetItem(j + 1, GetItem(j)); j--; }
                SetItem(j + 1, it);
            }
        }

        /// <summary>The first item of lo..hi-1 ahead of vehicle <paramref name="self"/> (a vehicle past its rear, a span reaching past its front, anything else at / past its front); hi = none.</summary>
        private readonly int FirstAhead(int lo, int hi, int self, in CarryOnVehicle v)
        {
            for (int k = lo; k < hi; k++)
            {
                CarryOnItem it = GetItem(k);
                if (it.Kind == CarryOnItemKind.Vehicle) { if (it.Vehicle != self && it.A > v.Rear) return k; }
                else if (it.Kind == CarryOnItemKind.Hidden ? it.B > v.Front : !(it.A < v.Front)) return k;
            }
            return hi;
        }

        /// <summary>
        /// The end of the seen-clear stretch in front of vehicle <paramref name="self"/> over items lo..hi-1 (the nearest thing
        /// ahead, else <paramref name="end"/>), skipping item <paramref name="skip"/> (the tail span).
        /// </summary>
        private readonly float ClearEnd(int lo, int hi, int skip, int self, in CarryOnVehicle v, float end)
        {
            float next = end;
            for (int k = lo; k < hi; k++)
            {
                if (k == skip) continue;
                CarryOnItem it = GetItem(k);
                if (it.Kind == CarryOnItemKind.ClearTo) continue;
                bool ahead = it.Kind == CarryOnItemKind.Vehicle ? it.Vehicle != self && it.A > v.Rear : it.B > v.Front;
                if (ahead && it.A < next) next = it.A;
            }
            return next;
        }

        /// <summary>
        /// Builds the items: a Vehicle item at each vehicle's rear, a Signal (Stop) at each light, a Zebra / Box per no-stop
        /// zone (<paramref name="zoneS"/>..<paramref name="zoneE"/>, kind <paramref name="zoneK"/>: RoomScan.ZoneZebra = a
        /// zebra without people, ZoneBox / ZoneJunction = a box), and the road past everything read up to
        /// <paramref name="sightEnd"/>: clear, or hidden after an <see cref="Overflow"/>. Each vehicle reads the items from the
        /// first one ahead of it (a vehicle past its rear, or anything at / past its front).
        /// </summary>
        public void Build(in WaitingSpots zoneS, in WaitingSpots zoneE, in WaitingSpots zoneK, float sightEnd)
        {
            m_ItemN = 0;
            int n = m_CarN;
            float far = 0f;
            for (int r = 0; r < n; r++)
            {
                if (m_Cars[r].OwnPath != 0) continue;   // JR-T-089 3a: on another vehicle's own path (its range, below)
                CarryOnVehicle v = m_Cars[r].V;
                PutItem(CarryOnItem.Car(n - 1 - r, v.Rear));
                if (v.Front > far) far = v.Front;
            }
            for (int l = 0; l < m_LightN; l++)
            {
                float at = Light(l);
                PutItem(CarryOnItem.Light(CarryOnSignal.Stop, at));
                if (at > far) far = at;
            }
            for (int z = 0; z < zoneS.Count; z++)
            {
                float a = zoneS[z], b = zoneE[z];
                PutItem(zoneK[z] == RoomScan.ZoneZebra ? CarryOnItem.ZebraAt(a, b, false) : CarryOnItem.BoxAt(a, b));
                if (b > far) far = b;
            }
            for (int s = 0; s < m_SharedExtraN; s++)   // JR-T-088 step 4: hidden spans / controls on x's path
            {
                CarryOnItem it = m_Shared[s];
                PutItem(it);
                if (it.B > far) far = it.B;
            }
            float end = sightEnd > far ? sightEnd : far;
            int tail = m_ItemN;
            PutItem(Overflow ? CarryOnItem.HiddenSpan(far, end) : CarryOnItem.Clear(far, end));
            // Owner ruling 1 Dec (clear-road branch): the stretch directly in front of a SEEN vehicle up to the next thing read
            // (or the sight end) is seen clear road: a ClearTo item there. The scan feeds every vehicle on the path within sight
            // (hidden ones too), so nothing stands in that gap. Put last: with every item slot full a gap is the one dropped.
            // JR-T-088 step 4a: a vehicle that leaves x's path gets its gap in its own range (below).
            int fixedN = m_ItemN;
            for (int r = 0; r < n; r++)
            {
                CarryOnVehicle v = m_Cars[r].V;
                if (m_Cars[r].Leaves || m_Cars[r].OwnPath != 0 || !v.Seen || !(v.Front < end)) continue;
                float next = ClearEnd(0, fixedN, tail, n - 1 - r, in v, end);
                if (next > v.Front && next < end + 0.001f && !(far <= v.Front)) PutItem(CarryOnItem.Clear(v.Front, next));
            }
            SortItems(0, m_ItemN);
            m_SharedN = m_ItemN;
            for (int r = 0; r < n; r++)
            {
                CarryOnFeedCar c = m_Cars[r];
                if (c.OwnPath != 0) { c.V.ItemStart = 0; c.V.ItemCount = 0; m_Cars[r] = c; continue; }   // set by BuildOwn; none = nothing known
                int start = FirstAhead(0, m_SharedN, n - 1 - r, in c.V);
                c.V.ItemStart = start;
                c.V.ItemCount = m_SharedN - start;
                m_Cars[r] = c;
            }
            for (int r = 0; r < n; r++) if (m_Cars[r].Leaves) BuildOwn(r, end);
        }

        /// <summary>
        /// JR-T-088 step 4a: read slot <paramref name="r"/>'s own range after the shared list: the shared items ahead of it
        /// before its leave point (clear / hidden spans cut there), its own-path items and its seen-clear front gap, sorted.
        /// When the range does not fit, the shared range is cut at the leave point instead (<see cref="OwnDropped"/>).
        /// </summary>
        private void BuildOwn(int r, float end)
        {
            CarryOnFeedCar c = m_Cars[r];
            int self = m_CarN - 1 - r;
            float leave = c.LeaveAt;
            int s0 = c.V.ItemStart, s1 = s0;
            while (s1 < m_SharedN && GetItem(s1).A < leave) s1++;
            int own = 0;
            for (int o = 0; o < m_OwnN; o++) if (m_Own[o].Vehicle == r) own++;
            for (int q = 0; q < m_CarN; q++) if (m_Cars[q].OwnPath == r + 1) own += m_Cars[q].V.Seen ? 2 : 1;   // JR-T-089 3a: item + gap
            for (int j = 0; j < m_JoinN; j++)   // JR-T-089 3c: x's items on its rejoined stretches
            {
                if (m_Joins[j].Slot != r) continue;
                for (int k = 0; k < m_SharedN; k++) { CarryOnItem it = GetItem(k); if (OnJoin(m_Joins[j], self, ref it)) own++; }
            }
            if (c.Cut) own++;
            int need = (s1 - s0) + own + 1;
            if (m_ItemN + need > MaxItems)
            {
                OwnDropped++;
                c.V.ItemCount = s1 - s0;                  // what lies past the leave point is not known
                m_Cars[r] = c;
                return;
            }
            int lo = m_ItemN;
            for (int k = s0; k < s1; k++)
            {
                CarryOnItem it = GetItem(k);
                if ((it.Kind == CarryOnItemKind.ClearTo || it.Kind == CarryOnItemKind.Hidden) && it.B > leave) it.B = leave;
                PutItem(it);
            }
            for (int o = 0; o < m_OwnN; o++)
            {
                CarryOnItem it = m_Own[o];
                if (it.Vehicle != r) continue;
                it.Vehicle = -1;
                PutItem(it);
            }
            for (int j = 0; j < m_JoinN; j++)   // JR-T-089 item 3c: back on x's path: x's shared items there, in own scan m
            {
                if (m_Joins[j].Slot != r) continue;
                for (int k = 0; k < m_SharedN; k++) { CarryOnItem it = GetItem(k); if (OnJoin(m_Joins[j], self, ref it)) PutItem(it); }
            }
            if (c.Cut) PutItem(CarryOnItem.HiddenSpan(c.CutAt, end > c.CutAt ? end : c.CutAt));   // F4: rejoin cap
            for (int q = 0; q < m_CarN; q++)   // JR-T-089 item 3a: the vehicles read on its own path
                if (m_Cars[q].OwnPath == r + 1) PutItem(CarryOnItem.Car(m_CarN - 1 - q, m_Cars[q].V.Rear));
            int hi = m_ItemN;
            if (c.V.Seen && c.V.Front < end)
            {
                float next = ClearEnd(lo, hi, -1, self, in c.V, end);
                if (next > c.V.Front) PutItem(CarryOnItem.Clear(c.V.Front, next));
            }
            for (int q = 0; q < m_CarN; q++)   // JR-T-089 item 3a: a seen one's clear front, as on x's path
            {
                CarryOnVehicle v = m_Cars[q].V;
                if (m_Cars[q].OwnPath != r + 1 || !v.Seen || !(v.Front < end)) continue;
                float next = ClearEnd(lo, hi, -1, m_CarN - 1 - q, in v, end);
                if (next > v.Front) PutItem(CarryOnItem.Clear(v.Front, next));
            }
            SortItems(lo, m_ItemN);
            c.V.ItemStart = lo;
            c.V.ItemCount = m_ItemN - lo;
            m_Cars[r] = c;
            for (int q = 0; q < m_CarN; q++)   // JR-T-089 item 3a: each reads its own range from the first item ahead of it
            {
                CarryOnFeedCar oc = m_Cars[q];
                if (oc.OwnPath != r + 1) continue;
                int start = FirstAhead(lo, m_ItemN, m_CarN - 1 - q, in oc.V);
                oc.V.ItemStart = start;
                oc.V.ItemCount = m_ItemN - start;
                m_Cars[q] = oc;
            }
        }

        // ---- ICarryOnData (vehicles far to near) ----
        public readonly int VehicleCount => m_CarN;
        public readonly CarryOnVehicle GetVehicle(int i) => m_Cars[m_CarN - 1 - i].V;
        public readonly CarryOnItem GetItem(int k)
        {
            const int C = CarryOnSlots<CarryOnItem>.Capacity;
            return k < C ? m_ItemsA[k] : k < 2 * C ? m_ItemsB[k - C] : k < 3 * C ? m_ItemsC[k - 2 * C] : m_ItemsD[k - 3 * C];
        }
        public readonly CarryOnAnswer GetAnswer(int i) => m_Answers[i];
        public void SetAnswer(int i, CarryOnAnswer a) => m_Answers[i] = a;
    }
}
