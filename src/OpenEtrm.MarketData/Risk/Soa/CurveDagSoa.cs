using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace OpenEtrm.MarketData.Risk.Soa;

/// <summary>
/// Incremental price delta propagated to a curve grid point under a single-factor shock.
/// </summary>
public readonly record struct AffectedPointDelta(int PointIndex, double Delta);

/// <summary>
/// Reusable per-worker scratch buffer for zero-allocation sparse DAG shock propagation.
/// Not thread-safe: allocate one instance per parallel worker thread.
/// </summary>
public sealed class CurveDagShockScratch
{
    internal AffectedPointDelta[] Affected;

    public CurveDagShockScratch(int initialCapacity = 64)
    {
        if (initialCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(initialCapacity), "Initial scratch capacity must be positive.");
        Affected = new AffectedPointDelta[initialCapacity];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureCapacity(int required)
    {
        if (required <= Affected.Length) return;
        int next = Affected.Length;
        while (next < required)
            next = checked(next * 2);
        Array.Resize(ref Affected, next);
    }
}

/// <summary>
/// Immutable flat Structure-of-Arrays (SoA) Curve DAG over <c>PointCount = NodeCount * TenorCount</c>.
/// Supports zero-allocation forward evaluation from a <see cref="CurveGridSlab"/> and zero-allocation
/// sparse incremental shock propagation via reverse-child CSR adjacency.
/// </summary>
public sealed class CurveDagSoa
{
    private const long MaxExactDoubleInt64 = 9_007_199_254_740_992L; // 2^53

    private readonly int[] parentPointIndex;
    private readonly CurveDagOpCode[] opCodes;
    private readonly double[] scaleFactors;
    private readonly int[] topoOrder;
    private readonly int[] pointTopoRank;
    private readonly int[] revChildOffsets;
    private readonly int[] revChildren;

    // Compact node-level views for hoisting invariant metadata out of tenor loops in EvaluateForward.
    private readonly int[] nodeTopoOrder;
    private readonly int[] nodeParents;
    private readonly CurveDagOpCode[] nodeOpCodes;
    private readonly double[] nodeScaleFactors;

    private CurveDagSoa(
        CurveGridTopology topology,
        int[] parentPointIndex,
        CurveDagOpCode[] opCodes,
        double[] scaleFactors,
        int[] topoOrder,
        int[] pointTopoRank,
        int[] revChildOffsets,
        int[] revChildren,
        int[] nodeTopoOrder,
        int[] nodeParents,
        CurveDagOpCode[] nodeOpCodes,
        double[] nodeScaleFactors)
    {
        Topology = topology;
        this.parentPointIndex = parentPointIndex;
        this.opCodes = opCodes;
        this.scaleFactors = scaleFactors;
        this.topoOrder = topoOrder;
        this.pointTopoRank = pointTopoRank;
        this.revChildOffsets = revChildOffsets;
        this.revChildren = revChildren;
        this.nodeTopoOrder = nodeTopoOrder;
        this.nodeParents = nodeParents;
        this.nodeOpCodes = nodeOpCodes;
        this.nodeScaleFactors = nodeScaleFactors;
    }

    public CurveGridTopology Topology { get; }
    public int NodeCount => Topology.NodeCount;
    public int TenorCount => Topology.TenorCount;
    public int PointCount => Topology.PointCount;
    public ImmutableArray<byte> LayoutSha256 => Topology.LayoutSha256;

    public ReadOnlySpan<int> ParentPointIndex => parentPointIndex;
    public ReadOnlySpan<CurveDagOpCode> OpCode => opCodes;
    public ReadOnlySpan<double> ScaleFactor => scaleFactors;
    public ReadOnlySpan<int> TopoOrder => topoOrder;
    public ReadOnlySpan<int> PointTopoRank => pointTopoRank;
    public ReadOnlySpan<int> RevChildOffsets => revChildOffsets;
    public ReadOnlySpan<int> RevChildren => revChildren;

    internal int[] ParentPointIndexArray => parentPointIndex;
    internal CurveDagOpCode[] OpCodeArray => opCodes;
    internal double[] ScaleFactorArray => scaleFactors;
    internal int[] PointTopoRankArray => pointTopoRank;
    internal int[] RevChildOffsetsArray => revChildOffsets;
    internal int[] RevChildrenArray => revChildren;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasChildren(int pointIndex)
    {
        if ((uint)pointIndex >= (uint)parentPointIndex.Length)
            throw new ArgumentOutOfRangeException(nameof(pointIndex));
        return revChildOffsets[pointIndex] != revChildOffsets[pointIndex + 1];
    }

    public static CurveDagSoa FromTopology(CurveGridTopology topology)
    {
        if (topology is null)
            throw new MarketDataException("curve_topology", "Supply a valid CurveGridTopology.");

        int nodeCount = topology.NodeCount;
        int tenorCount = topology.TenorCount;
        int pointCount = topology.PointCount;

        var nodes = topology.Nodes;
        var nodeParents = new int[nodeCount];
        var nodeOps = new CurveDagOpCode[nodeCount];
        var nodeScales = new double[nodeCount];

        var parentPt = new int[pointCount];
        var ptOps = new CurveDagOpCode[pointCount];
        var ptScales = new double[pointCount];
        var childDegrees = new int[pointCount];
        int edgeCount = 0;

        for (int n = 0; n < nodeCount; n++)
        {
            var node = nodes[n];
            int pNode = node.ParentNodeIndex;
            var op = node.OpCode;
            double scale = op == CurveDagOpCode.MultiplyScale
                ? ScaledI64E6ToDouble(node.ScaleI64E6!.Value)
                : 1.0;

            nodeParents[n] = pNode;
            nodeOps[n] = op;
            nodeScales[n] = scale;

            int rowOffset = n * tenorCount;
            if (pNode < 0)
            {
                for (int t = 0; t < tenorCount; t++)
                {
                    int p = rowOffset + t;
                    parentPt[p] = -1;
                    ptOps[p] = op;
                    ptScales[p] = scale;
                }
            }
            else
            {
                int parentRowOffset = pNode * tenorCount;
                for (int t = 0; t < tenorCount; t++)
                {
                    int p = rowOffset + t;
                    int u = parentRowOffset + t;
                    parentPt[p] = u;
                    ptOps[p] = op;
                    ptScales[p] = scale;
                    childDegrees[u]++;
                    edgeCount++;
                }
            }
        }

        // Expand node topological order across row-major tenors [n * T + t].
        var nodeTopo = topology.NodeTopologicalOrder.ToArray();
        var ptTopo = new int[pointCount];
        var ptRank = new int[pointCount];
        int k = 0;
        for (int i = 0; i < nodeCount; i++)
        {
            int rowOffset = nodeTopo[i] * tenorCount;
            for (int t = 0; t < tenorCount; t++)
            {
                int p = rowOffset + t;
                ptTopo[k] = p;
                ptRank[p] = k;
                k++;
            }
        }

        // Build reverse-child CSR in strictly ascending point index order per parent.
        var revOffsets = new int[pointCount + 1];
        for (int p = 0; p < pointCount; p++)
            revOffsets[p + 1] = checked(revOffsets[p] + childDegrees[p]);

        var revKids = new int[edgeCount];
        var cursor = new int[pointCount];
        Array.Copy(revOffsets, cursor, pointCount);
        for (int p = 0; p < pointCount; p++)
        {
            int u = parentPt[p];
            if (u >= 0)
                revKids[cursor[u]++] = p;
        }

        return new CurveDagSoa(
            topology,
            parentPt,
            ptOps,
            ptScales,
            ptTopo,
            ptRank,
            revOffsets,
            revKids,
            nodeTopo,
            nodeParents,
            nodeOps,
            nodeScales);
    }

    /// <summary>
    /// Zero-allocation forward evaluation from a <see cref="CurveGridSlab"/> into caller-provided
    /// <paramref name="evaluatedPrices"/> and <paramref name="evaluatedValidMask"/> buffers.
    /// Any unquoted point (or point with an unquoted ancestor) stays cleared in <paramref name="evaluatedValidMask"/>
    /// and stores <see cref="double.NaN"/> so absent marks can never silently default to zero.
    /// </summary>
    public void EvaluateForward(CurveGridSlab slab, Span<double> evaluatedPrices, Span<byte> evaluatedValidMask)
    {
        if (slab is null)
            throw new MarketDataException("curve_grid_slab", "Supply a valid CurveGridSlab.");
        if (slab.NodeCount != NodeCount || slab.TenorCount != TenorCount)
            throw new MarketDataException("curve_grid_slab_bounds",
                $"Slab dimensions ({slab.NodeCount} x {slab.TenorCount}) do not match topology ({NodeCount} x {TenorCount}).");
        if (!CryptographicOperations.FixedTimeEquals(slab.GridHash.AsSpan(), LayoutSha256.AsSpan()))
            throw new MarketDataException("curve_grid_slab_grid_hash",
                "CurveGridSlab GridHash does not match CurveDagSoa LayoutSha256.");

        int pointCount = PointCount;
        int maskLength = (pointCount + 7) / 8;
        if (evaluatedPrices.Length != pointCount)
            throw new MarketDataException("curve_dag_buffer",
                $"Evaluated prices buffer must have length {pointCount}, got {evaluatedPrices.Length}.");
        if (evaluatedValidMask.Length != maskLength)
            throw new MarketDataException("curve_dag_buffer",
                $"Evaluated validity mask buffer must have length {maskLength}, got {evaluatedValidMask.Length}.");

        evaluatedValidMask.Clear();

        var slabMask = slab.ValidityMask;
        var rawValues = slab.RawValuesI64E6;
        int tenorCount = TenorCount;

        for (int i = 0; i < nodeTopoOrder.Length; i++)
        {
            int n = nodeTopoOrder[i];
            int rowOffset = n * tenorCount;
            var op = nodeOpCodes[n];

            if (op == CurveDagOpCode.DirectQuote)
            {
                for (int t = 0; t < tenorCount; t++)
                {
                    int p = rowOffset + t;
                    int byteIdx = p >> 3;
                    byte bitMask = (byte)(1 << (p & 7));
                    if ((slabMask[byteIdx] & bitMask) != 0)
                    {
                        evaluatedPrices[p] = ScaledI64E6ToDouble(rawValues[p]);
                        evaluatedValidMask[byteIdx] |= bitMask;
                    }
                    else
                    {
                        evaluatedPrices[p] = double.NaN;
                    }
                }
            }
            else if (op == CurveDagOpCode.AddSpread)
            {
                int parentRowOffset = nodeParents[n] * tenorCount;
                for (int t = 0; t < tenorCount; t++)
                {
                    int p = rowOffset + t;
                    int u = parentRowOffset + t;
                    int pByte = p >> 3;
                    byte pBit = (byte)(1 << (p & 7));
                    if ((slabMask[pByte] & pBit) != 0 && (evaluatedValidMask[u >> 3] & (1 << (u & 7))) != 0)
                    {
                        double val = evaluatedPrices[u] + ScaledI64E6ToDouble(rawValues[p]);
                        evaluatedPrices[p] = DeterministicBinary64.RequireFinite(val, "curve DAG AddSpread price");
                        evaluatedValidMask[pByte] |= pBit;
                    }
                    else
                    {
                        evaluatedPrices[p] = double.NaN;
                    }
                }
            }
            else // MultiplyScale: P_p = scale * P_parent + q_p
            {
                int parentRowOffset = nodeParents[n] * tenorCount;
                double scale = nodeScaleFactors[n];
                for (int t = 0; t < tenorCount; t++)
                {
                    int p = rowOffset + t;
                    int u = parentRowOffset + t;
                    int pByte = p >> 3;
                    byte pBit = (byte)(1 << (p & 7));
                    if ((slabMask[pByte] & pBit) != 0 && (evaluatedValidMask[u >> 3] & (1 << (u & 7))) != 0)
                    {
                        double val = scale * evaluatedPrices[u] + ScaledI64E6ToDouble(rawValues[p]);
                        evaluatedPrices[p] = DeterministicBinary64.RequireFinite(val, "curve DAG MultiplyScale price");
                        evaluatedValidMask[pByte] |= pBit;
                    }
                    else
                    {
                        evaluatedPrices[p] = double.NaN;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Sparse incremental shock propagation starting at <paramref name="shockedPoint"/>.
    /// Walks <see cref="RevChildren"/> CSR in BFS topological order with zero heap allocation per bump
    /// when reusing <paramref name="scratch"/>.
    /// </summary>
    public ReadOnlySpan<AffectedPointDelta> CollectAffectedPoints(
        int shockedPoint,
        double shockSize,
        CurveDagShockScratch scratch)
    {
        if ((uint)shockedPoint >= (uint)parentPointIndex.Length)
            throw new MarketDataException("curve_dag_point_bounds",
                $"Shocked curve point {shockedPoint} is outside [0, {parentPointIndex.Length}).");
        DeterministicBinary64.RequireFinite(shockSize, "shockSize");
        if (scratch is null)
            throw new ArgumentNullException(nameof(scratch));

        if (shockSize == 0.0)
            return ReadOnlySpan<AffectedPointDelta>.Empty;

        // Fast path for leaf nodes (e.g. ~97.5% of points in Hub -> Zone -> PNode grids).
        if (revChildOffsets[shockedPoint] == revChildOffsets[shockedPoint + 1])
        {
            scratch.EnsureCapacity(1);
            scratch.Affected[0] = new AffectedPointDelta(shockedPoint, shockSize);
            return scratch.Affected.AsSpan(0, 1);
        }

        scratch.EnsureCapacity(1);
        scratch.Affected[0] = new AffectedPointDelta(shockedPoint, shockSize);
        int head = 0;
        int tail = 1;

        while (head < tail)
        {
            var current = scratch.Affected[head++];
            int u = current.PointIndex;
            double dU = current.Delta;
            int start = revChildOffsets[u];
            int end = revChildOffsets[u + 1];
            int childCount = end - start;
            if (childCount == 0) continue;

            scratch.EnsureCapacity(tail + childCount);
            var dest = scratch.Affected;
            for (int e = start; e < end; e++)
            {
                int child = revChildren[e];
                double dChild = opCodes[child] == CurveDagOpCode.MultiplyScale
                    ? DeterministicBinary64.RequireFinite(scaleFactors[child] * dU, "propagated MultiplyScale shock")
                    : dU;
                dest[tail++] = new AffectedPointDelta(child, dChild);
            }
        }

        return scratch.Affected.AsSpan(0, tail);
    }

    // Exact 0.5-ULP conversion from int64 scaled by 10^-6 to IEEE-754 binary64.
    // For |scaled| <= 2^53 (covering +/- 9.007 trillion currency/MWh), both integer and 1_000_000.0
    // are exact in binary64, so a single IEEE-754 division is exact to 0.5 ULP with zero allocations.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double ScaledI64E6ToDouble(long scaled)
    {
        if (scaled == 0L) return 0.0;
        if (scaled >= -MaxExactDoubleInt64 && scaled <= MaxExactDoubleInt64)
            return (double)scaled / 1_000_000.0;
        return DeterministicBinary64.FromExact(
            ExactDecimal.FromScaled((BigInteger)scaled * CurveGridSlabCodec.ExactDecimalSubScale));
    }
}
