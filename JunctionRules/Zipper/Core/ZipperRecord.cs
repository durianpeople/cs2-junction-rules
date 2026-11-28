namespace JunctionRules.Zipper
{
    // One saved zipper link (Zipper/ZipperLink.cs), game-independent so the round trip and the forward-compatible skip
    // are unit-tested (tests/JunctionRules.Tests ZipperTests). TE is the entity type (Unity Entity in the game,
    // int in tests); entities are written / remapped by the game's own IWriter / IReader.
    //
    // A zipper connection = all links on one node with the same target lane end. One link = one source lane end.
    //
    // Layout of one buffer element inside the game's size-prefixed block for the buffer type:
    //   byte    version   (2 = this layout; 1 = 0.1.0)
    //   Entity  edge      (the target edge)
    //   byte    length    (number of payload bytes that follow, 0..255)
    //   byte[]  payload   v1: [0] target lane index, [1] target segment, [2] flags
    //                     v2: v1 + [3] has source (0/1), [4] source lane index, [5] source segment
    //   -- version >= 2 only --
    //   byte    entities  (number of Entities that follow)
    //   Entity  ...       [0] source edge
    // A newer build may append payload bytes and/or entities and raise the counts: this reader reads what it knows and
    // skips the rest. Version 1 (target only, the Zipper Merge mod's 0.1.0) is still decoded byte-correctly but never
    // migrated: Junction Rules writes only version 2 and shows a link without a source as broken. Never zero bytes (the game rejects an ISerializable buffer that
    // writes nothing, Colossal.Serialization.Entities/BufferElementDataSerializer.cs "Nothing serialized").

    public interface IRecordReader<TE>
    {
        byte ReadByte();
        TE ReadEntity();
    }

    public interface IRecordWriter<TE>
    {
        void WriteByte(byte b);
        void WriteEntity(TE e);
    }

    public struct ZipperRecord
    {
        public const byte CurrentVersion = 2;
        public const byte V1PayloadLength = 3;
        public const byte V2PayloadLength = 6;

        /// <summary>Version the record was read with (CurrentVersion for new records).</summary>
        public byte Version;
        /// <summary>Composition lane index of the target lane (the low byte of its node-side PathNode).</summary>
        public byte LaneIndex;
        /// <summary>Segment byte of the target lane's node-side PathNode.</summary>
        public byte Segment;
        /// <summary>Reserved for later steps (merge arrows, taper line); 0 now.</summary>
        public byte Flags;
        /// <summary>False only for a version 1 record (target only, sources not filled in yet).</summary>
        public bool HasSource;
        public byte SourceLaneIndex;
        public byte SourceSegment;

        public static ZipperRecord Link(byte laneIndex, byte segment, byte sourceLaneIndex, byte sourceSegment, byte flags = 0) =>
            new ZipperRecord
            {
                Version = CurrentVersion, LaneIndex = laneIndex, Segment = segment, Flags = flags,
                HasSource = true, SourceLaneIndex = sourceLaneIndex, SourceSegment = sourceSegment,
            };

        public static ZipperRecord TargetOnly(byte laneIndex, byte segment, byte flags = 0) =>
            new ZipperRecord { Version = 1, LaneIndex = laneIndex, Segment = segment, Flags = flags };

        public bool SameTarget(ZipperRecord o) => LaneIndex == o.LaneIndex && Segment == o.Segment;

        /// <summary>Writes the whole element, always in the current version.</summary>
        public static void Write<TE, TW>(ref TW w, ZipperRecord r, TE target, TE source) where TW : struct, IRecordWriter<TE>
        {
            w.WriteByte(CurrentVersion);
            w.WriteEntity(target);
            w.WriteByte(V2PayloadLength);
            w.WriteByte(r.LaneIndex);
            w.WriteByte(r.Segment);
            w.WriteByte(r.Flags);
            w.WriteByte(r.HasSource ? (byte)1 : (byte)0);
            w.WriteByte(r.SourceLaneIndex);
            w.WriteByte(r.SourceSegment);
            if (r.HasSource)
            {
                w.WriteByte(1);
                w.WriteEntity(source);
            }
            else w.WriteByte(0);
        }

        /// <summary>Reads one element of any version; consumes exactly what was written, known or not.</summary>
        public static ZipperRecord Read<TE, TR>(ref TR rd, out TE target, out TE source) where TR : struct, IRecordReader<TE>
        {
            var r = new ZipperRecord();
            r.Version = rd.ReadByte();
            target = rd.ReadEntity();
            source = default;
            int length = rd.ReadByte();
            bool hasSourceFlag = false;
            for (int i = 0; i < length; i++)
            {
                byte b = rd.ReadByte();
                switch (i)
                {
                    case 0: r.LaneIndex = b; break;
                    case 1: r.Segment = b; break;
                    case 2: r.Flags = b; break;
                    case 3: hasSourceFlag = b != 0; break;
                    case 4: r.SourceLaneIndex = b; break;
                    case 5: r.SourceSegment = b; break;
                }
            }
            if (r.Version >= 2)
            {
                int entities = rd.ReadByte();
                for (int i = 0; i < entities; i++)
                {
                    TE e = rd.ReadEntity();
                    if (i == 0) source = e;
                }
                r.HasSource = hasSourceFlag && entities >= 1;
            }
            if (!r.HasSource) { r.SourceLaneIndex = 0; r.SourceSegment = 0; source = default; }
            return r;
        }
    }
}
