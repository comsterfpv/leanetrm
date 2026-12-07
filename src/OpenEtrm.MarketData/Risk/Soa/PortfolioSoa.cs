using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace OpenEtrm.MarketData.Risk.Soa;

/// <summary>
/// Pricing leg kind within <see cref="PortfolioSoa"/>.
/// </summary>
public enum FtrLegKind : byte
{
    /// <summary>Linear obligation paying <c>Sign * (P_sink - P_src) * Scale * DF</c> (or <c>Sign * P_sink * Scale * DF</c> when <c>SourcePoint == -1</c>).</summary>
    LinearObligation = 0,

    /// <summary>Normal spread option priced via <see cref="DeterministicBinary64.BachelierOptionPrice"/> on <c>Sign * (P_sink - P_src)</c>.</summary>
    BachelierSpreadOption = 1,

    /// <summary>Lognormal spread call priced via <see cref="DeterministicBinary64.KirkSpreadCallPrice"/> on <c>(P_long, P_short)</c>.</summary>
    KirkSpreadOption = 2
}

/// <summary>
/// Input specification for one leg compiled into <see cref="PortfolioSoa"/>.
/// </summary>
public readonly record struct FtrLegSpec(
    Guid LegId,
    Guid BookId,
    int SinkPoint,
    int SourcePoint,
    double Scale,
    sbyte Sign,
    FtrLegKind Kind,
    int OptionParamIndex = -1);

/// <summary>
/// Immutable flat Structure-of-Arrays (SoA) FTR portfolio layout with canonical <c>(BookId, LegId)</c> ordering
/// and deduplicated inverted CSR <c>curvePoint -> legs</c> index (matching Proposal P48D §5).
/// Any permutation of input legs with the same <see cref="FtrLegSpec.LegId"/> compiles to the exact same arrays.
/// </summary>
public sealed class PortfolioSoa
{
    private readonly Guid[] legIds;
    private readonly int[] legSinkPoint;
    private readonly int[] legSourcePoint;
    private readonly int[] legTenorIndex;
    private readonly int[] legBookIndex;
    private readonly double[] legScale;
    private readonly sbyte[] legSign;
    private readonly FtrLegKind[] legKind;
    private readonly int[] legOptionParamIndex;
    private readonly int[] bookLegOffsets;
    private readonly int[] pointLegOffsets;
    private readonly int[] pointLegs;
    private readonly int[] optionPointLegOffsets;
    private readonly int[] optionPointLegs;
    private readonly Dictionary<Guid, int> bookToIndex;

    private PortfolioSoa(
        int nodeCount,
        int tenorCount,
        int linearLegCount,
        int optionLegCount,
        long baseSideEvalCount,
        ImmutableArray<Guid> bookIds,
        Dictionary<Guid, int> bookToIndex,
        Guid[] legIds,
        int[] legSinkPoint,
        int[] legSourcePoint,
        int[] legTenorIndex,
        int[] legBookIndex,
        double[] legScale,
        sbyte[] legSign,
        FtrLegKind[] legKind,
        int[] legOptionParamIndex,
        int[] bookLegOffsets,
        int[] pointLegOffsets,
        int[] pointLegs,
        int[] optionPointLegOffsets,
        int[] optionPointLegs)
    {
        NodeCount = nodeCount;
        TenorCount = tenorCount;
        LinearLegCount = linearLegCount;
        OptionLegCount = optionLegCount;
        BaseSideEvalCount = baseSideEvalCount;
        BookIds = bookIds;
        this.bookToIndex = bookToIndex;
        this.legIds = legIds;
        this.legSinkPoint = legSinkPoint;
        this.legSourcePoint = legSourcePoint;
        this.legTenorIndex = legTenorIndex;
        this.legBookIndex = legBookIndex;
        this.legScale = legScale;
        this.legSign = legSign;
        this.legKind = legKind;
        this.legOptionParamIndex = legOptionParamIndex;
        this.bookLegOffsets = bookLegOffsets;
        this.pointLegOffsets = pointLegOffsets;
        this.pointLegs = pointLegs;
        this.optionPointLegOffsets = optionPointLegOffsets;
        this.optionPointLegs = optionPointLegs;
    }

    public int NodeCount { get; }
    public int TenorCount { get; }
    public int PointCount => NodeCount * TenorCount;
    public int LegCount => legSinkPoint.Length;
    public int BookCount => BookIds.Length;
    public int LinearLegCount { get; }
    public int OptionLegCount { get; }
    public long BaseSideEvalCount { get; }
    public ImmutableArray<Guid> BookIds { get; }

    public ReadOnlySpan<Guid> LegIds => legIds;
    public ReadOnlySpan<int> LegSinkPoint => legSinkPoint;
    public ReadOnlySpan<int> LegSourcePoint => legSourcePoint;
    public ReadOnlySpan<int> LegTenorIndex => legTenorIndex;
    public ReadOnlySpan<int> LegBookIndex => legBookIndex;
    public ReadOnlySpan<double> LegScale => legScale;
    public ReadOnlySpan<sbyte> LegSign => legSign;
    public ReadOnlySpan<FtrLegKind> LegKind => legKind;
    public ReadOnlySpan<int> LegOptionParamIndex => legOptionParamIndex;
    public ReadOnlySpan<int> BookLegOffsets => bookLegOffsets;
    public ReadOnlySpan<int> PointLegOffsets => pointLegOffsets;
    public ReadOnlySpan<int> PointLegs => pointLegs;
    public ReadOnlySpan<int> OptionPointLegOffsets => optionPointLegOffsets;
    public ReadOnlySpan<int> OptionPointLegs => optionPointLegs;

    internal int[] LegSinkPointArray => legSinkPoint;
    internal int[] LegSourcePointArray => legSourcePoint;
    internal int[] LegTenorIndexArray => legTenorIndex;
    internal int[] LegBookIndexArray => legBookIndex;
    internal double[] LegScaleArray => legScale;
    internal sbyte[] LegSignArray => legSign;
    internal FtrLegKind[] LegKindArray => legKind;
    internal int[] LegOptionParamIndexArray => legOptionParamIndex;
    internal int[] BookLegOffsetsArray => bookLegOffsets;
    internal int[] PointLegOffsetsArray => pointLegOffsets;
    internal int[] PointLegsArray => pointLegs;
    internal int[] OptionPointLegOffsetsArray => optionPointLegOffsets;
    internal int[] OptionPointLegsArray => optionPointLegs;

    public int GetBookIndex(Guid bookId)
    {
        if (!bookToIndex.TryGetValue(bookId, out var index))
            throw new MarketDataException("portfolio_book_id", $"Book '{bookId}' does not exist in PortfolioSoa.");
        return index;
    }

    public static PortfolioSoa Build(int nodeCount, int tenorCount, ReadOnlySpan<FtrLegSpec> legs)
    {
        if (nodeCount < 1 || nodeCount > CurveGridSlabCodec.MaxNodeCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Node count {nodeCount} must be between 1 and {CurveGridSlabCodec.MaxNodeCount}.");
        if (tenorCount < 1 || tenorCount > CurveGridSlabCodec.MaxTenorCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Tenor count {tenorCount} must be between 1 and {CurveGridSlabCodec.MaxTenorCount}.");
        long totalPointsLong = (long)nodeCount * tenorCount;
        if (totalPointsLong > CurveGridSlabCodec.MaxPointCount)
            throw new MarketDataException("curve_topology_bounds",
                $"Point count {totalPointsLong} exceeds maximum {CurveGridSlabCodec.MaxPointCount}.");
        int pointCount = (int)totalPointsLong;

        int legCount = legs.Length;
        if (legCount == 0)
        {
            return new PortfolioSoa(
                nodeCount, tenorCount, 0, 0, 0L,
                ImmutableArray<Guid>.Empty, new Dictionary<Guid, int>(),
                [], [], [], [], [], [], [], [], [],
                [0], new int[pointCount + 1], [], [], []);
        }

        // Validate every leg upfront and collect unique BookIds and LegIds.
        var seenLegIds = new HashSet<Guid>(legCount);
        var uniqueBooks = new HashSet<Guid>();
        for (int i = 0; i < legCount; i++)
        {
            ref readonly var leg = ref legs[i];
            if (leg.LegId == Guid.Empty)
                throw new MarketDataException("portfolio_leg_id", $"Leg at index {i} requires a non-empty LegId.");
            if (!seenLegIds.Add(leg.LegId))
                throw new MarketDataException("duplicate_leg_id", $"Duplicate LegId '{leg.LegId}' in portfolio.");
            if (leg.BookId == Guid.Empty)
                throw new MarketDataException("portfolio_book_id", $"Leg '{leg.LegId}' requires a non-empty BookId.");
            if ((uint)leg.SinkPoint >= (uint)pointCount)
                throw new MarketDataException("portfolio_point_bounds",
                    $"Leg '{leg.LegId}' SinkPoint {leg.SinkPoint} is outside [0, {pointCount}).");
            if (leg.SourcePoint < -1 || leg.SourcePoint >= pointCount)
                throw new MarketDataException("portfolio_point_bounds",
                    $"Leg '{leg.LegId}' SourcePoint {leg.SourcePoint} must be -1 or in [0, {pointCount}).");
            if (leg.SourcePoint >= 0 && (leg.SinkPoint % tenorCount) != (leg.SourcePoint % tenorCount))
                throw new MarketDataException("portfolio_tenor_mismatch",
                    $"Leg '{leg.LegId}' SinkPoint ({leg.SinkPoint}) and SourcePoint ({leg.SourcePoint}) must belong to the same tenor.");
            DeterministicBinary64.RequireFinite(leg.Scale, $"Leg '{leg.LegId}' Scale");
            if (leg.Sign is not (1 or -1))
                throw new MarketDataException("portfolio_leg_sign",
                    $"Leg '{leg.LegId}' Sign must be explicitly +1 or -1, got {leg.Sign}.");
            if (!Enum.IsDefined(leg.Kind))
                throw new MarketDataException("portfolio_leg_kind",
                    $"Leg '{leg.LegId}' Kind {(byte)leg.Kind} is unsupported.");
            if (leg.Kind == FtrLegKind.LinearObligation)
            {
                if (leg.OptionParamIndex != -1)
                    throw new MarketDataException("portfolio_option_param",
                        $"LinearObligation leg '{leg.LegId}' must have OptionParamIndex == -1, got {leg.OptionParamIndex}.");
            }
            else
            {
                if (leg.OptionParamIndex < 0)
                    throw new MarketDataException("portfolio_option_param",
                        $"Option leg '{leg.LegId}' ({leg.Kind}) requires a nonnegative OptionParamIndex.");
                if (leg.Kind == FtrLegKind.KirkSpreadOption && leg.SourcePoint < 0)
                    throw new MarketDataException("spread_option_inputs",
                        $"KirkSpreadOption leg '{leg.LegId}' requires both SinkPoint and SourcePoint.");
            }
            uniqueBooks.Add(leg.BookId);
        }

        // Canonical book ordering (ascending Guid, matching DeterministicBinary64Risk).
        var bookArr = new Guid[uniqueBooks.Count];
        uniqueBooks.CopyTo(bookArr);
        Array.Sort(bookArr);
        var bookToIndex = new Dictionary<Guid, int>(bookArr.Length);
        for (int b = 0; b < bookArr.Length; b++)
            bookToIndex.Add(bookArr[b], b);

        // Canonical leg ordering by (BookId, LegId) ascending -> strict total order, permutation invariant!
        var sortedLegs = legs.ToArray();
        Array.Sort(sortedLegs, static (a, b) =>
        {
            int cmp = a.BookId.CompareTo(b.BookId);
            return cmp != 0 ? cmp : a.LegId.CompareTo(b.LegId);
        });

        var legIds = new Guid[legCount];
        var sinkPts = new int[legCount];
        var srcPts = new int[legCount];
        var tenors = new int[legCount];
        var bookIdxs = new int[legCount];
        var scales = new double[legCount];
        var signs = new sbyte[legCount];
        var kinds = new FtrLegKind[legCount];
        var optIdxs = new int[legCount];
        var bookCounts = new int[bookArr.Length];
        var pointDegrees = new int[pointCount];
        int totalPointRefs = 0;
        int linearCount = 0;
        int optionCount = 0;
        long baseSideEvalCount = 0;

        for (int l = 0; l < legCount; l++)
        {
            ref readonly var leg = ref sortedLegs[l];
            int bIdx = bookToIndex[leg.BookId];
            legIds[l] = leg.LegId;
            sinkPts[l] = leg.SinkPoint;
            srcPts[l] = leg.SourcePoint;
            tenors[l] = leg.SinkPoint % tenorCount;
            bookIdxs[l] = bIdx;
            scales[l] = leg.Scale;
            signs[l] = leg.Sign;
            kinds[l] = leg.Kind;
            optIdxs[l] = leg.OptionParamIndex;
            bookCounts[bIdx]++;

            pointDegrees[leg.SinkPoint]++;
            totalPointRefs = checked(totalPointRefs + 1);
            if (leg.SourcePoint >= 0 && leg.SourcePoint != leg.SinkPoint)
            {
                pointDegrees[leg.SourcePoint]++;
                totalPointRefs = checked(totalPointRefs + 1);
            }

            if (leg.Kind == FtrLegKind.LinearObligation)
            {
                linearCount++;
                baseSideEvalCount += leg.SourcePoint >= 0 ? 2 : 1;
            }
            else
            {
                optionCount++;
                baseSideEvalCount++;
            }
        }

        var bookOffsets = new int[bookArr.Length + 1];
        for (int b = 0; b < bookArr.Length; b++)
            bookOffsets[b + 1] = checked(bookOffsets[b] + bookCounts[b]);

        // Inverted CSR: point -> deduplicated legs in strictly ascending canonical leg index order.
        var ptOffsets = new int[pointCount + 1];
        for (int p = 0; p < pointCount; p++)
            ptOffsets[p + 1] = checked(ptOffsets[p] + pointDegrees[p]);

        var ptLegs = new int[totalPointRefs];
        var cursor = new int[pointCount];
        Array.Copy(ptOffsets, cursor, pointCount);
        for (int l = 0; l < legCount; l++)
        {
            int sink = sinkPts[l];
            int src = srcPts[l];
            ptLegs[cursor[sink]++] = l;
            if (src >= 0 && src != sink)
                ptLegs[cursor[src]++] = l;
        }

        // Optional option-only inverted CSR for accelerated nonlinear dispatch.
        int[] optPtOffsets = [];
        int[] optPtLegs = [];
        if (optionCount > 0)
        {
            var optDegrees = new int[pointCount];
            int optRefs = 0;
            for (int l = 0; l < legCount; l++)
            {
                if (kinds[l] == FtrLegKind.LinearObligation) continue;
                int sink = sinkPts[l];
                int src = srcPts[l];
                optDegrees[sink]++;
                optRefs = checked(optRefs + 1);
                if (src >= 0 && src != sink)
                {
                    optDegrees[src]++;
                    optRefs = checked(optRefs + 1);
                }
            }

            optPtOffsets = new int[pointCount + 1];
            for (int p = 0; p < pointCount; p++)
                optPtOffsets[p + 1] = checked(optPtOffsets[p] + optDegrees[p]);

            optPtLegs = new int[optRefs];
            Array.Copy(optPtOffsets, cursor, pointCount);
            for (int l = 0; l < legCount; l++)
            {
                if (kinds[l] == FtrLegKind.LinearObligation) continue;
                int sink = sinkPts[l];
                int src = srcPts[l];
                optPtLegs[cursor[sink]++] = l;
                if (src >= 0 && src != sink)
                    optPtLegs[cursor[src]++] = l;
            }
        }

        return new PortfolioSoa(
            nodeCount,
            tenorCount,
            linearCount,
            optionCount,
            baseSideEvalCount,
            ImmutableCollectionsMarshal.AsImmutableArray(bookArr),
            bookToIndex,
            legIds,
            sinkPts,
            srcPts,
            tenors,
            bookIdxs,
            scales,
            signs,
            kinds,
            optIdxs,
            bookOffsets,
            ptOffsets,
            ptLegs,
            optPtOffsets,
            optPtLegs);
    }
}
