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
    }

    /// <summary>
    /// JR-T-088 step 3b: the vehicles (seen or not), fixed red / amber stop lines and no-stop zones a box room scan read, in
    /// scan coordinates (metres past the box's far edge). <see cref="Build"/> turns them into CarryOn items sorted by
    /// position; the vehicles are exposed far to near (index 0 = the furthest read) so the fixed-point passes settle in one
    /// pass on a plain queue. x (the car) reads every item. Open point (digest): at most <see cref="MaxCars"/> vehicles and
    /// <see cref="MaxLights"/> lights; a further vehicle sets <see cref="Overflow"/> (the rest of the road counts as hidden).
    /// </summary>
    public struct CarryOnFeed : ICarryOnData
    {
        public const int MaxCars = CarryOnSlots<CarryOnFeedCar>.Capacity;
        public const int MaxLights = 4;
        public const int MaxItems = 2 * CarryOnSlots<CarryOnItem>.Capacity;

        private CarryOnSlots<CarryOnFeedCar> m_Cars;   // read order (nearest first)
        private CarryOnSlots<CarryOnAnswer> m_Answers; // exposed order (furthest first)
        private CarryOnSlots<CarryOnItem> m_ItemsA, m_ItemsB;
        private float m_L0, m_L1, m_L2, m_L3;
        private int m_CarN, m_LightN, m_ItemN;
        /// <summary>A vehicle was read with every slot full: the road past the last one kept counts as hidden.</summary>
        public bool Overflow;

        public readonly int CarCount => m_CarN;
        public readonly int ItemCount => m_ItemN;

        /// <summary>A vehicle read at <paramref name="rear"/> (m). False = no slot left (<see cref="Overflow"/>).</summary>
        public bool AddCar(float rear, float length, float credit, float speed, bool seen, int index, int version)
        {
            if (m_CarN >= MaxCars) { Overflow = true; return false; }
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
                default: return;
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
            if (k < CarryOnSlots<CarryOnItem>.Capacity) m_ItemsA[k] = it;
            else m_ItemsB[k - CarryOnSlots<CarryOnItem>.Capacity] = it;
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
            float end = sightEnd > far ? sightEnd : far;
            PutItem(Overflow ? CarryOnItem.HiddenSpan(far, end) : CarryOnItem.Clear(far, end));
            // Owner ruling 1 Dec (clear-road branch): the stretch directly in front of a SEEN vehicle up to the next thing read
            // (or the sight end) is seen clear road: a ClearTo item there. The scan feeds every vehicle on the path within sight
            // (hidden ones too), so nothing stands in that gap. Put last: with every item slot full a gap is the one dropped.
            int fixedN = m_ItemN;
            for (int r = 0; r < n; r++)
            {
                CarryOnVehicle v = m_Cars[r].V;
                if (!v.Seen || !(v.Front < end)) continue;
                float next = end;
                int self = n - 1 - r;
                for (int k = 0; k < fixedN - 1; k++)   // the last fixed item is the tail span (from far)
                {
                    CarryOnItem it = GetItem(k);
                    bool ahead = it.Kind == CarryOnItemKind.Vehicle ? it.Vehicle != self && it.A > v.Rear : it.B > v.Front;
                    if (ahead && it.A < next) next = it.A;
                }
                if (next > v.Front && next < end + 0.001f && !(far <= v.Front)) PutItem(CarryOnItem.Clear(v.Front, next));
            }
            // stable insertion sort by position (nearest first)
            for (int k = 1; k < m_ItemN; k++)
            {
                CarryOnItem it = GetItem(k);
                int j = k - 1;
                while (j >= 0 && GetItem(j).A > it.A) { SetItem(j + 1, GetItem(j)); j--; }
                SetItem(j + 1, it);
            }
            for (int r = 0; r < n; r++)
            {
                CarryOnFeedCar c = m_Cars[r];
                int self = n - 1 - r;
                int start = m_ItemN;
                for (int k = 0; k < m_ItemN; k++)
                {
                    CarryOnItem it = GetItem(k);
                    if (it.Kind == CarryOnItemKind.Vehicle) { if (it.Vehicle != self && it.A > c.V.Rear) { start = k; break; } }
                    else if (!(it.A < c.V.Front)) { start = k; break; }
                }
                c.V.ItemStart = start;
                c.V.ItemCount = m_ItemN - start;
                m_Cars[r] = c;
            }
        }

        // ---- ICarryOnData (vehicles far to near) ----
        public readonly int VehicleCount => m_CarN;
        public readonly CarryOnVehicle GetVehicle(int i) => m_Cars[m_CarN - 1 - i].V;
        public readonly CarryOnItem GetItem(int k)
            => k < CarryOnSlots<CarryOnItem>.Capacity ? m_ItemsA[k] : m_ItemsB[k - CarryOnSlots<CarryOnItem>.Capacity];
        public readonly CarryOnAnswer GetAnswer(int i) => m_Answers[i];
        public void SetAnswer(int i, CarryOnAnswer a) => m_Answers[i] = a;
    }
}
