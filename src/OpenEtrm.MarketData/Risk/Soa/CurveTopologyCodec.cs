using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenEtrm.MarketData.Risk.Soa;

/// <summary>
/// Curve-grid DAG node operation code for <c>ftr_topology_v1</c>.
/// </summary>
public enum CurveDagOpCode : byte
{
    /// <summary>Outright/root curve point read directly from the slab (<c>P = q</c>); requires <c>ParentNodeIndex == -1</c>.</summary>
    DirectQuote = 0,

    /// <summary>Additive spread over parent curve (<c>P = P_parent + q</c>); requires <c>ParentNodeIndex in [0, NodeCount)</c>.</summary>
    AddSpread = 1,

    /// <summary>Fixed-scale linear transform plus spread over parent curve (<c>P = scale * P_parent + q</c>); requires non-zero <c>ScaleI64E6</c>.</summary>
    MultiplyScale = 2
}

/// <summary>
/// Immutable node definition within an <c>ftr_topology_v1</c> curve-grid DAG topology.
/// </summary>
public sealed record CurveTopologyNode(
    string Code,
    int ParentNodeIndex,
    CurveDagOpCode OpCode,
    long? ScaleI64E6 = null);

/// <summary>
/// Immutable half-open delivery tenor window <c>[StartDate, EndDate)</c> within an <c>ftr_topology_v1</c> topology.
/// </summary>
public sealed record CurveTopologyTenor(
    DateOnly StartDate,
    DateOnly EndDate);

/// <summary>
/// Encoded <c>ftr_topology_v1</c> payload paired with its exact 32-byte <c>LayoutSha256</c>.
/// </summary>
public sealed record EncodedCurveTopology(
    ImmutableArray<byte> Payload,
    ImmutableArray<byte> LayoutSha256);

/// <summary>
/// Immutable, validated curve-grid DAG topology decoded from or encoded into <c>ftr_topology_v1</c>.
/// </summary>
public sealed class CurveGridTopology
{
    private readonly Dictionary<string, int> codeToIndex;

    internal CurveGridTopology(
        uint version,
        uint flags,
        ImmutableArray<CurveTopologyNode> nodes,
        ImmutableArray<CurveTopologyTenor> tenors,
        ImmutableArray<int> nodeTopologicalOrder,
        ImmutableArray<byte> payload,
        ImmutableArray<byte> layoutSha256,
        Dictionary<string, int> codeToIndex)
    {
        Version = version;
        Flags = flags;
        Nodes = nodes;
        Tenors = tenors;
        NodeTopologicalOrder = nodeTopologicalOrder;
        Payload = payload;
        LayoutSha256 = layoutSha256;
        this.codeToIndex = codeToIndex;
    }

    public uint Version { get; }
    public uint Flags { get; }
    public int NodeCount => Nodes.Length;
    public int TenorCount => Tenors.Length;
    public int PointCount => NodeCount * TenorCount;
    public ImmutableArray<CurveTopologyNode> Nodes { get; }
    public ImmutableArray<CurveTopologyTenor> Tenors { get; }
    public ImmutableArray<int> NodeTopologicalOrder { get; }
    public ImmutableArray<byte> Payload { get; }
    public ImmutableArray<byte> LayoutSha256 { get; }

    public int PointIndex(int nodeIndex, int tenorIndex)
    {
        if ((uint)nodeIndex >= (uint)NodeCount)
            throw new ArgumentOutOfRangeException(nameof(nodeIndex), nodeIndex, $"Node index must be in [0, {NodeCount}).");
        if ((uint)tenorIndex >= (uint)TenorCount)
            throw new ArgumentOutOfRangeException(nameof(tenorIndex), tenorIndex, $"Tenor index must be in [0, {TenorCount}).");
        return nodeIndex * TenorCount + tenorIndex;
    }

    public bool TryGetNodeIndex(string code, out int nodeIndex)
    {
        if (code is null)
        {
            nodeIndex = -1;
            return false;
        }
        return codeToIndex.TryGetValue(code, out nodeIndex);
    }

    public int GetNodeIndex(string code)
    {
        if (code is null || !codeToIndex.TryGetValue(code, out var index))
            throw new MarketDataException("curve_topology_node", $"Curve topology node '{code ?? string.Empty}' does not exist.");
        return index;
    }
}

/// <summary>
/// Binary codec for Proposal P48B/P48D curve-grid DAG topologies (<c>ftr_topology_v1</c>, magic <c>OETRMT01</c>).
/// Produces payloads whose <see cref="CurveGridTopology.LayoutSha256"/> matches
/// <see cref="CurveGridSlabCodec.ComputeGridLayoutHash(ReadOnlySpan{byte})"/> byte-for-byte.
/// </summary>
public static class CurveTopologyCodec
{
    public const string TopologyFormat = CurveGridSlabCodec.TopologyFormat;
    public const uint CurrentVersion = 1u;
    public const int HeaderLength = 24;
    public const int MaxNodeCodeUtf8Bytes = 256;

    private static ReadOnlySpan<byte> Magic => "OETRMT01"u8;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly int MinDayNumber = DateOnly.MinValue.DayNumber;
    private static readonly int MaxDayNumber = DateOnly.MaxValue.DayNumber;

    public static byte[] Encode(
        IReadOnlyList<CurveTopologyNode> nodes,
        IReadOnlyList<CurveTopologyTenor> tenors,
        uint flags = 0u)
    {
        var validated = ValidateAndEncode(nodes, tenors, flags);
        return validated.PayloadBytes;
    }

    public static EncodedCurveTopology EncodeWithDigest(
        IReadOnlyList<CurveTopologyNode> nodes,
        IReadOnlyList<CurveTopologyTenor> tenors,
        uint flags = 0u)
    {
        var validated = ValidateAndEncode(nodes, tenors, flags);
        var sha = CurveGridSlabCodec.ComputeGridLayoutHash(validated.PayloadBytes);
        return new EncodedCurveTopology(
            ImmutableCollectionsMarshal.AsImmutableArray(validated.PayloadBytes),
            ImmutableCollectionsMarshal.AsImmutableArray(sha));
    }

    public static CurveGridTopology Build(
        IReadOnlyList<CurveTopologyNode> nodes,
        IReadOnlyList<CurveTopologyTenor> tenors,
        uint flags = 0u)
    {
        var validated = ValidateAndEncode(nodes, tenors, flags);
        var sha = CurveGridSlabCodec.ComputeGridLayoutHash(validated.PayloadBytes);
        return new CurveGridTopology(
            CurrentVersion,
            flags,
            ImmutableCollectionsMarshal.AsImmutableArray(validated.Nodes),
            ImmutableCollectionsMarshal.AsImmutableArray(validated.Tenors),
            ImmutableCollectionsMarshal.AsImmutableArray(validated.TopoOrder),
            ImmutableCollectionsMarshal.AsImmutableArray(validated.PayloadBytes),
            ImmutableCollectionsMarshal.AsImmutableArray(sha),
            validated.CodeToIndex);
    }

    public static CurveGridTopology Decode(ReadOnlySpan<byte> payload) =>
        DecodeCore(payload, checkHash: false, default);

    public static CurveGridTopology Decode(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> expectedLayoutSha256) =>
        DecodeCore(payload, checkHash: true, expectedLayoutSha256);

    private readonly record struct ValidatedTopology(
        CurveTopologyNode[] Nodes,
        CurveTopologyTenor[] Tenors,
        int[] TopoOrder,
        Dictionary<string, int> CodeToIndex,
        byte[] PayloadBytes);

    private static ValidatedTopology ValidateAndEncode(
        IReadOnlyList<CurveTopologyNode> nodes,
        IReadOnlyList<CurveTopologyTenor> tenors,
        uint flags)
    {
        if (nodes is null)
            throw new MarketDataException("curve_topology_node", "Curve topology nodes list cannot be null.");
        if (tenors is null)
            throw new MarketDataException("curve_topology_tenor", "Curve topology tenors list cannot be null.");
        if (flags != 0u)
            throw new MarketDataException("curve_topology_header", $"Unsupported curve topology flags 0x{flags:X8}; expected 0.");

        int nodeCount = nodes.Count;
        int tenorCount = tenors.Count;
        ValidateBounds(nodeCount, tenorCount);

        var tenorArr = new CurveTopologyTenor[tenorCount];
        for (int t = 0; t < tenorCount; t++)
        {
            var tenor = tenors[t] ?? throw new MarketDataException("curve_topology_tenor", $"Tenor at index {t} cannot be null.");
            if (tenor.StartDate >= tenor.EndDate)
                throw new MarketDataException("curve_topology_tenor",
                    $"Tenor {t} start date ({tenor.StartDate:yyyy-MM-dd}) must strictly precede end date ({tenor.EndDate:yyyy-MM-dd}).");
            if (t > 0 && tenor.StartDate < tenorArr[t - 1].EndDate)
                throw new MarketDataException("curve_topology_tenor",
                    $"Tenor {t} ({tenor.StartDate:yyyy-MM-dd}) overlaps or precedes previous tenor end ({tenorArr[t - 1].EndDate:yyyy-MM-dd}).");
            tenorArr[t] = tenor;
        }

        var nodeArr = new CurveTopologyNode[nodeCount];
        var codeToIndex = new Dictionary<string, int>(nodeCount, StringComparer.Ordinal);
        var encodedCodes = new byte[nodeCount][];
        long totalPayloadLen = HeaderLength + (long)tenorCount * 8L;

        for (int n = 0; n < nodeCount; n++)
        {
            var node = nodes[n] ?? throw new MarketDataException("curve_topology_node", $"Node at index {n} cannot be null.");
            ValidateNodeCode(node.Code, n);
            if (!codeToIndex.TryAdd(node.Code, n))
                throw new MarketDataException("curve_topology_duplicate_node", $"Duplicate curve topology node code '{node.Code}'.");

            byte[] codeBytes;
            try
            {
                codeBytes = StrictUtf8.GetBytes(node.Code);
            }
            catch (EncoderFallbackException)
            {
                throw new MarketDataException("curve_topology_node", $"Node {n} code contains invalid UTF-16 surrogate characters.");
            }
            if (codeBytes.Length == 0 || codeBytes.Length > MaxNodeCodeUtf8Bytes)
                throw new MarketDataException("curve_topology_node",
                    $"Node '{node.Code}' UTF-8 length ({codeBytes.Length}) must be between 1 and {MaxNodeCodeUtf8Bytes} bytes.");

            ValidateNodeEdgesAndScale(n, node.ParentNodeIndex, node.OpCode, node.ScaleI64E6, nodeCount);

            nodeArr[n] = node;
            encodedCodes[n] = codeBytes;
            // Per-node binary size: u16 codeLen + codeBytes + i32 parent + u8 op + u8 hasScale + u16 reserved + i64 scale
            totalPayloadLen += 2 + codeBytes.Length + 4 + 1 + 1 + 2 + 8;
        }

        var topoOrder = ComputeTopologicalOrderOrThrow(nodeArr);

        if (totalPayloadLen > int.MaxValue)
            throw new MarketDataException("curve_topology_length", "Encoded curve topology exceeds maximum supported byte size.");

        var payload = new byte[(int)totalPayloadLen];
        var span = payload.AsSpan();
        Magic.CopyTo(span[..8]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), CurrentVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), (uint)nodeCount);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), (uint)tenorCount);

        int offset = HeaderLength;
        for (int t = 0; t < tenorCount; t++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), tenorArr[t].StartDate.DayNumber);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 4, 4), tenorArr[t].EndDate.DayNumber);
            offset += 8;
        }

        for (int n = 0; n < nodeCount; n++)
        {
            var codeBytes = encodedCodes[n];
            var node = nodeArr[n];
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)codeBytes.Length);
            offset += 2;
            codeBytes.CopyTo(span.Slice(offset, codeBytes.Length));
            offset += codeBytes.Length;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), node.ParentNodeIndex);
            offset += 4;
            span[offset++] = (byte)node.OpCode;
            bool hasScale = node.ScaleI64E6.HasValue;
            span[offset++] = hasScale ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), 0);
            offset += 2;
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), hasScale ? node.ScaleI64E6!.Value : 0L);
            offset += 8;
        }

        return new ValidatedTopology(nodeArr, tenorArr, topoOrder, codeToIndex, payload);
    }

    private static CurveGridTopology DecodeCore(
        ReadOnlySpan<byte> payload,
        bool checkHash,
        ReadOnlySpan<byte> expectedLayoutSha256)
    {
        if (checkHash && expectedLayoutSha256.Length != 32)
            throw new MarketDataException("curve_topology_digest", "Expected topology layout SHA-256 must be exactly 32 bytes.");
        if (payload.Length < HeaderLength)
            throw new MarketDataException("curve_topology_length", $"Curve topology payload must be at least {HeaderLength} bytes.");

        var actualSha = CurveGridSlabCodec.ComputeGridLayoutHash(payload);
        if (checkHash && !CryptographicOperations.FixedTimeEquals(actualSha, expectedLayoutSha256))
            throw new MarketDataException("curve_topology_digest", "Curve topology payload failed SHA-256 integrity verification.");

        if (!payload[..8].SequenceEqual(Magic))
            throw new MarketDataException("curve_topology_magic", "Curve topology header does not begin with OETRMT01.");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4));
        if (version != CurrentVersion)
            throw new MarketDataException("curve_topology_header", $"Unsupported curve topology version {version}; expected {CurrentVersion}.");

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(12, 4));
        if (flags != 0u)
            throw new MarketDataException("curve_topology_header", $"Unsupported curve topology flags 0x{flags:X8}; expected 0.");

        var rawNodes = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(16, 4));
        var rawTenors = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(20, 4));
        if (rawNodes == 0u || rawNodes > (uint)CurveGridSlabCodec.MaxNodeCount ||
            rawTenors == 0u || rawTenors > (uint)CurveGridSlabCodec.MaxTenorCount ||
            (long)rawNodes * rawTenors > CurveGridSlabCodec.MaxPointCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Curve topology dimensions ({rawNodes} x {rawTenors}) exceed supported bounds.");

        int nodeCount = (int)rawNodes;
        int tenorCount = (int)rawTenors;

        int offset = HeaderLength;
        long tenorBytes = (long)tenorCount * 8L;
        if (payload.Length - offset < tenorBytes)
            throw new MarketDataException("curve_topology_length", "Curve topology payload is truncated within tenor bounds.");

        var tenors = new CurveTopologyTenor[tenorCount];
        for (int t = 0; t < tenorCount; t++)
        {
            int startDay = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            int endDay = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 4, 4));
            offset += 8;

            if (startDay < MinDayNumber || startDay > MaxDayNumber || endDay < MinDayNumber || endDay > MaxDayNumber)
                throw new MarketDataException("curve_topology_tenor", $"Tenor {t} contains an out-of-range DateOnly day number.");

            var startDate = DateOnly.FromDayNumber(startDay);
            var endDate = DateOnly.FromDayNumber(endDay);
            if (startDate >= endDate)
                throw new MarketDataException("curve_topology_tenor",
                    $"Tenor {t} start date ({startDate:yyyy-MM-dd}) must strictly precede end date ({endDate:yyyy-MM-dd}).");
            if (t > 0 && startDate < tenors[t - 1].EndDate)
                throw new MarketDataException("curve_topology_tenor",
                    $"Tenor {t} ({startDate:yyyy-MM-dd}) overlaps or precedes previous tenor end ({tenors[t - 1].EndDate:yyyy-MM-dd}).");

            tenors[t] = new CurveTopologyTenor(startDate, endDate);
        }

        // Minimum encoded bytes per node: 2 (codeLen) + 1 (min UTF-8 code) + 4 (parent) + 1 (op) + 1 (hasScale) + 2 (reserved) + 8 (scale) = 19 bytes.
        const long MinNodeBytes = 19L;
        if (payload.Length - offset < (long)nodeCount * MinNodeBytes)
            throw new MarketDataException("curve_topology_length",
                $"Curve topology payload is truncated: need at least {(long)nodeCount * MinNodeBytes} node bytes for {nodeCount} node(s), only {payload.Length - offset} remain.");

        var nodes = new CurveTopologyNode[nodeCount];
        var codeToIndex = new Dictionary<string, int>(nodeCount, StringComparer.Ordinal);
        for (int n = 0; n < nodeCount; n++)
        {
            if (payload.Length - offset < 2)
                throw new MarketDataException("curve_topology_length", $"Curve topology payload is truncated at node {n} code length.");

            int codeLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            offset += 2;
            if (codeLen == 0 || codeLen > MaxNodeCodeUtf8Bytes)
                throw new MarketDataException("curve_topology_node", $"Node {n} UTF-8 code length ({codeLen}) must be between 1 and {MaxNodeCodeUtf8Bytes} bytes.");

            // Remaining fixed fields after code: 4 (parent) + 1 (op) + 1 (hasScale) + 2 (reserved) + 8 (scale) = 16 bytes
            if (payload.Length - offset < codeLen + 16)
                throw new MarketDataException("curve_topology_length", $"Curve topology payload is truncated at node {n}.");

            string code;
            try
            {
                code = StrictUtf8.GetString(payload.Slice(offset, codeLen));
            }
            catch (DecoderFallbackException)
            {
                throw new MarketDataException("curve_topology_node", $"Node {n} code contains invalid UTF-8 bytes.");
            }
            offset += codeLen;

            ValidateNodeCode(code, n);
            if (!codeToIndex.TryAdd(code, n))
                throw new MarketDataException("curve_topology_duplicate_node", $"Duplicate curve topology node code '{code}'.");

            int parent = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset, 4));
            offset += 4;
            byte rawOp = payload[offset++];
            if (rawOp > (byte)CurveDagOpCode.MultiplyScale)
                throw new MarketDataException("curve_topology_opcode", $"Unknown curve DAG opcode {rawOp} at node {n}.");
            var op = (CurveDagOpCode)rawOp;

            byte hasScaleByte = payload[offset++];
            if (hasScaleByte > 1)
                throw new MarketDataException("curve_topology_scale", $"Invalid hasScale flag {hasScaleByte} at node {n}.");
            ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            if (reserved != 0)
                throw new MarketDataException("curve_topology_header", $"Node {n} reserved bytes must be zero.");
            offset += 2;

            long rawScale = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(offset, 8));
            offset += 8;

            if (hasScaleByte == 0 && rawScale != 0L)
                throw new MarketDataException("curve_topology_scale", $"Node {n} without fixed scale must store canonical zero.");
            long? scale = hasScaleByte == 1 ? rawScale : null;

            ValidateNodeEdgesAndScale(n, parent, op, scale, nodeCount);
            nodes[n] = new CurveTopologyNode(code, parent, op, scale);
        }

        if (offset != payload.Length)
            throw new MarketDataException("curve_topology_length",
                $"Curve topology payload contains {payload.Length - offset} trailing byte(s).");

        var topoOrder = ComputeTopologicalOrderOrThrow(nodes);
        var payloadCopy = payload.ToArray();
        return new CurveGridTopology(
            version,
            flags,
            ImmutableCollectionsMarshal.AsImmutableArray(nodes),
            ImmutableCollectionsMarshal.AsImmutableArray(tenors),
            ImmutableCollectionsMarshal.AsImmutableArray(topoOrder),
            ImmutableCollectionsMarshal.AsImmutableArray(payloadCopy),
            ImmutableCollectionsMarshal.AsImmutableArray(actualSha),
            codeToIndex);
    }

    private static void ValidateBounds(int nodeCount, int tenorCount)
    {
        if (nodeCount < 1 || nodeCount > CurveGridSlabCodec.MaxNodeCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Node count {nodeCount} must be between 1 and {CurveGridSlabCodec.MaxNodeCount}.");
        if (tenorCount < 1 || tenorCount > CurveGridSlabCodec.MaxTenorCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Tenor count {tenorCount} must be between 1 and {CurveGridSlabCodec.MaxTenorCount}.");
        long total = (long)nodeCount * tenorCount;
        if (total > CurveGridSlabCodec.MaxPointCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Point count {total} exceeds maximum {CurveGridSlabCodec.MaxPointCount}.");
    }

    private static void ValidateNodeCode(string code, int index)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new MarketDataException("curve_topology_node", $"Node {index} code cannot be null, empty or whitespace.");
        if (code.Contains('\0'))
            throw new MarketDataException("curve_topology_node", $"Node {index} code cannot contain NUL characters.");
    }

    private static void ValidateNodeEdgesAndScale(int nodeIndex, int parentIndex, CurveDagOpCode opCode, long? scaleI64E6, int nodeCount)
    {
        if (!Enum.IsDefined(opCode))
            throw new MarketDataException("curve_topology_opcode", $"Unsupported curve DAG opcode {(byte)opCode} at node {nodeIndex}.");

        if (opCode == CurveDagOpCode.DirectQuote)
        {
            if (parentIndex != -1)
                throw new MarketDataException("curve_topology_parent",
                    $"DirectQuote node {nodeIndex} must have ParentNodeIndex == -1, got {parentIndex}.");
            if (scaleI64E6.HasValue)
                throw new MarketDataException("curve_topology_scale",
                    $"DirectQuote node {nodeIndex} must not carry a fixed scale.");
            return;
        }

        if (parentIndex < 0 || parentIndex >= nodeCount || parentIndex == nodeIndex)
            throw new MarketDataException("curve_topology_parent",
                $"{opCode} node {nodeIndex} requires a valid parent index in [0, {nodeCount}) distinct from itself, got {parentIndex}.");

        if (opCode == CurveDagOpCode.AddSpread)
        {
            if (scaleI64E6.HasValue)
                throw new MarketDataException("curve_topology_scale",
                    $"AddSpread node {nodeIndex} must not carry a fixed scale.");
            return;
        }

        // MultiplyScale
        if (!scaleI64E6.HasValue || scaleI64E6.Value == 0L)
            throw new MarketDataException("curve_topology_scale",
                $"MultiplyScale node {nodeIndex} requires an explicit non-zero ScaleI64E6.");
    }

    // Iterative O(N) Kahn's topological sort over the single-parent DAG (forest).
    // Visits every node iff acyclic; any directed cycle leaves cycle nodes and their descendants unvisited.
    private static int[] ComputeTopologicalOrderOrThrow(CurveTopologyNode[] nodes)
    {
        int n = nodes.Length;
        var childCounts = new int[n];
        int edgeCount = 0;
        for (int i = 0; i < n; i++)
        {
            int p = nodes[i].ParentNodeIndex;
            if (p >= 0)
            {
                childCounts[p]++;
                edgeCount++;
            }
        }

        var childOffsets = new int[n + 1];
        for (int i = 0; i < n; i++)
            childOffsets[i + 1] = checked(childOffsets[i] + childCounts[i]);

        var children = new int[edgeCount];
        var cursor = new int[n];
        Array.Copy(childOffsets, cursor, n);
        for (int i = 0; i < n; i++)
        {
            int p = nodes[i].ParentNodeIndex;
            if (p >= 0)
                children[cursor[p]++] = i;
        }

        var order = new int[n];
        int head = 0;
        int tail = 0;
        for (int i = 0; i < n; i++)
        {
            if (nodes[i].ParentNodeIndex == -1)
                order[tail++] = i;
        }

        while (head < tail)
        {
            int u = order[head++];
            int start = childOffsets[u];
            int end = childOffsets[u + 1];
            for (int e = start; e < end; e++)
                order[tail++] = children[e];
        }

        if (tail != n)
            throw new MarketDataException("curve_topology_cycle",
                $"Curve grid topology contains a directed cycle ({n - tail} node(s) unreachable from DirectQuote roots).");

        return order;
    }
}
