using Colossal.Serialization.Entities;
using Unity.Entities;

namespace JunctionRules.Zipper
{
    // A saved zipper link = one element of this buffer on the junction's Game.Net.Node: one source lane end -> one target
    // lane end. All links of a node with the same target form one zipper connection. Saved with the city by the game's
    // component serializer (mod types join it at load: TypeManager.InitializeAdditionalTypes + SerializerSystem SetDirty,
    // the same path Junction Rules' yellow boxes use). Byte layout and versioning: Core/ZipperRecord.cs.
    //
    // Lane end key: (edge, PathNode lane index + segment) of the edge lane's node-side anchor (masked PathNode, curve
    // position ignored). The node's sub-lanes are rebuilt as new entities whenever the junction is edited (or Traffic
    // regenerates them); the edges and their composition lane indices survive that, so the link is found again on the
    // real node lanes (Systems/ZipperConnections.cs). A link whose real node lane is gone is kept and shown broken; it is
    // never deleted automatically.
    //
    // Loading a save WITHOUT the mod (decompile of Colossal.Core 1.x in the game's Managed folder,
    // Colossal.Serialization.Entities, checked 28 Nov 2026):
    // - ComponentSerializer.DeserializeType (ComponentSerializer.cs 43-74): Type.GetType of the saved name fails and the
    //   type table has no entry -> "Not serializable type" warning, returns false.
    // - EntityDeserializer.cs 339-374: such a type gets the ObsoleteComponentSerializer and a null ComponentType (both for
    //   component and buffer serializer types); 495-512: null types are left out of the archetype, so the node loads
    //   without the buffer.
    // - ObsoleteComponentSerializer.DeserializeObsoleteComponentJob (ObsoleteComponentSerializer.cs 21-31, 56-66): the
    //   whole size-prefixed block is skipped (Begin reads the size, End jumps past it) for every non-empty serializer
    //   type, and BufferElementDataSerializer writes one Begin/End block per type (BufferElementDataSerializer.cs 34, 96),
    //   so every later component reads from the right place.
    // - The game's LaneOverlap buffer is IEmptySerializable (Game.Net/LaneOverlap.cs) and LaneOverlapSystem rebuilds all
    //   of it after a load (m_Loaded -> m_UpdateAll, Game.Net/LaneOverlapSystem.cs 1899-1954). The zipper never writes
    //   LaneOverlap at all (turn-taking is decided inside Junction Rules' own car driving copy,
    //   Vanilla/JRCarLaneSpeedIterator.cs S2-61), so without the mod the junction is stock again.
    // JR-T-067 (1.10.0): a new type name in Junction Rules (JunctionRules.Zipper.ZipperLink). It deliberately does NOT
    // read the Zipper Merge mod's saved buffer (no FormerlySerializedAs, no 0.1.0 migration): zippers are drawn again
    // with the Junction Rules tool.

    /// <summary>One zipper link at this node: source lane end -> target lane end.</summary>
    [InternalBufferCapacity(0)]
    public struct ZipperLink : IBufferElementData, ISerializable
    {
        /// <summary>The edge the target lane belongs to (connected to this node).</summary>
        public Entity m_Edge;
        public byte m_LaneIndex;
        public byte m_Segment;
        public byte m_Flags;
        /// <summary>1 for every link the tool writes; 0 only in a malformed record (shown broken, never used).</summary>
        public byte m_HasSource;
        /// <summary>The edge the source lane belongs to (connected to this node).</summary>
        public Entity m_SourceEdge;
        public byte m_SourceLane;
        public byte m_SourceSegment;
        /// <summary>JR-T-084 (1.12.0): the connection's look-up distance (decimetres; 0 = not set: a link saved before 1.12.0,
        /// which uses the hidden global "Plan the zip from" value). Every link of a connection carries the same value.</summary>
        public ushort m_LookAheadDm;
        /// <summary>JR-T-084: the connection's merge-arrow interval (decimetres; 0 = not set: 25 m as before 1.12.0).</summary>
        public ushort m_ArrowIntervalDm;

        public bool HasSource => m_HasSource != 0;

        public bool SameTarget(Entity edge, byte lane, byte segment) => m_Edge == edge && m_LaneIndex == lane && m_Segment == segment;

        public bool SameSource(Entity edge, byte lane, byte segment) =>
            m_HasSource != 0 && m_SourceEdge == edge && m_SourceLane == lane && m_SourceSegment == segment;

        public ZipperRecord Record => new ZipperRecord
        {
            Version = ZipperRecord.CurrentVersion, LaneIndex = m_LaneIndex, Segment = m_Segment, Flags = m_Flags,
            HasSource = m_HasSource != 0, SourceLaneIndex = m_SourceLane, SourceSegment = m_SourceSegment,
            LookAheadDm = m_LookAheadDm, ArrowIntervalDm = m_ArrowIntervalDm,
        };

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var w = new RecordWriter<TWriter> { m_Writer = writer };
            ZipperRecord.Write<Entity, RecordWriter<TWriter>>(ref w, Record, m_Edge, m_SourceEdge);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            var rd = new RecordReader<TReader> { m_Reader = reader };
            ZipperRecord r = ZipperRecord.Read<Entity, RecordReader<TReader>>(ref rd, out m_Edge, out m_SourceEdge);
            m_LaneIndex = r.LaneIndex;
            m_Segment = r.Segment;
            m_Flags = r.Flags;
            m_HasSource = r.HasSource ? (byte)1 : (byte)0;
            m_SourceLane = r.SourceLaneIndex;
            m_SourceSegment = r.SourceSegment;
            m_LookAheadDm = r.LookAheadDm;
            m_ArrowIntervalDm = r.ArrowIntervalDm;
        }
    }

    /// <summary>IWriter as a record writer (the game's writers keep their buffer in native containers, so a copy writes on).</summary>
    internal struct RecordWriter<TWriter> : IRecordWriter<Entity> where TWriter : IWriter
    {
        public TWriter m_Writer;
        public void WriteByte(byte b) => m_Writer.Write(b);
        public void WriteEntity(Entity e) => m_Writer.Write(e);
    }

    /// <summary>IReader as a record reader (BinaryReader keeps its position in a NativeReference, so a copy reads on).</summary>
    internal struct RecordReader<TReader> : IRecordReader<Entity> where TReader : IReader
    {
        public TReader m_Reader;
        public byte ReadByte() { m_Reader.Read(out byte b); return b; }
        public Entity ReadEntity() { m_Reader.Read(out Entity e); return e; }
    }
}
