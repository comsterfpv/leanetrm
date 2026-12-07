using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using OpenEtrm.MarketData.Options;

namespace OpenEtrm.MarketData.Risk.Soa;

/// <summary>
/// Immutable Structure-of-Arrays market view bridging a P48B <see cref="CurveGridSlab"/>,
/// a compiled <see cref="CurveDagSoa"/>, explicit tenor discount factors, and optional
/// per-option-parameter arrays (Bachelier normal spread and/or Kirk lognormal spread parameters).
/// Never silently defaults missing marks, discount factors, or option parameters.
/// </summary>
public sealed class MarketSlabView
{
    private readonly double[] discountFactors;
    private readonly double[] evaluatedPrices;
    private readonly byte[] evaluatedValidMask;
    private readonly double[] spreadVols;
    private readonly double[] taus;
    private readonly double[] strikes;
    private readonly OptionRight[] optionRights;
    private readonly double[] kirkLongVols;
    private readonly double[] kirkShortVols;
    private readonly double[] kirkCorrelations;

    private MarketSlabView(
        CurveGridSlab slab,
        CurveDagSoa dag,
        double[] discountFactors,
        double[] evaluatedPrices,
        byte[] evaluatedValidMask,
        double[] spreadVols,
        double[] taus,
        double[] strikes,
        OptionRight[] optionRights,
        double[] kirkLongVols,
        double[] kirkShortVols,
        double[] kirkCorrelations)
    {
        Slab = slab;
        Dag = dag;
        this.discountFactors = discountFactors;
        this.evaluatedPrices = evaluatedPrices;
        this.evaluatedValidMask = evaluatedValidMask;
        this.spreadVols = spreadVols;
        this.taus = taus;
        this.strikes = strikes;
        this.optionRights = optionRights;
        this.kirkLongVols = kirkLongVols;
        this.kirkShortVols = kirkShortVols;
        this.kirkCorrelations = kirkCorrelations;
    }

    public CurveGridSlab Slab { get; }
    public CurveDagSoa Dag { get; }
    public int NodeCount => Dag.NodeCount;
    public int TenorCount => Dag.TenorCount;
    public int PointCount => Dag.PointCount;
    public int OptionParamCount => strikes.Length;
    public bool HasBachelierParameters => spreadVols.Length > 0;
    public bool HasKirkParameters => kirkLongVols.Length > 0;

    public ReadOnlySpan<double> DiscountFactors => discountFactors;
    public ReadOnlySpan<double> EvaluatedPrices => evaluatedPrices;
    public ReadOnlySpan<byte> EvaluatedValidMask => evaluatedValidMask;
    public ReadOnlySpan<double> SpreadVols => spreadVols;
    public ReadOnlySpan<double> Taus => taus;
    public ReadOnlySpan<double> Strikes => strikes;
    public ReadOnlySpan<OptionRight> OptionRights => optionRights;
    public ReadOnlySpan<double> KirkLongVols => kirkLongVols;
    public ReadOnlySpan<double> KirkShortVols => kirkShortVols;
    public ReadOnlySpan<double> KirkCorrelations => kirkCorrelations;

    internal double[] DiscountFactorsArray => discountFactors;
    internal double[] EvaluatedPricesArray => evaluatedPrices;
    internal byte[] EvaluatedValidMaskArray => evaluatedValidMask;
    internal double[] SpreadVolsArray => spreadVols;
    internal double[] TausArray => taus;
    internal double[] StrikesArray => strikes;
    internal OptionRight[] OptionRightsArray => optionRights;
    internal double[] KirkLongVolsArray => kirkLongVols;
    internal double[] KirkShortVolsArray => kirkShortVols;
    internal double[] KirkCorrelationsArray => kirkCorrelations;

    public static MarketSlabView Create(
        CurveGridSlab slab,
        CurveDagSoa dag,
        ReadOnlySpan<double> discountFactors,
        ReadOnlySpan<double> spreadVols = default,
        ReadOnlySpan<double> taus = default,
        ReadOnlySpan<double> strikes = default,
        ReadOnlySpan<OptionRight> optionRights = default,
        ReadOnlySpan<double> kirkLongVols = default,
        ReadOnlySpan<double> kirkShortVols = default,
        ReadOnlySpan<double> kirkCorrelations = default)
    {
        if (slab is null)
            throw new MarketDataException("curve_grid_slab", "Supply a valid CurveGridSlab.");
        if (dag is null)
            throw new MarketDataException("curve_topology", "Supply a valid CurveDagSoa.");
        if (slab.NodeCount != dag.NodeCount || slab.TenorCount != dag.TenorCount)
            throw new MarketDataException("curve_grid_slab_bounds",
                $"Slab dimensions ({slab.NodeCount} x {slab.TenorCount}) do not match DAG ({dag.NodeCount} x {dag.TenorCount}).");
        if (!CryptographicOperations.FixedTimeEquals(slab.GridHash.AsSpan(), dag.LayoutSha256.AsSpan()))
            throw new MarketDataException("curve_grid_slab_grid_hash",
                "CurveGridSlab GridHash does not match the pinned CurveDagSoa topology hash.");

        if (discountFactors.Length != dag.TenorCount)
            throw new MarketDataException("discount_factors",
                $"Expected exactly {dag.TenorCount} explicit discount factors, received {discountFactors.Length}.");

        var dfCopy = new double[dag.TenorCount];
        for (int t = 0; t < dag.TenorCount; t++)
        {
            double df = DeterministicBinary64.RequireFinite(discountFactors[t], $"discountFactors[{t}]");
            if (df <= 0.0)
                throw new MarketDataException("discount_factors",
                    $"Discount factor at tenor {t} must be strictly positive, got {df:R}.");
            dfCopy[t] = df;
        }

        // Validate option parameter arrays without silently defaulting any omitted array.
        int optCount = strikes.Length;
        bool anyOptionProvided = optCount > 0 || !taus.IsEmpty || !optionRights.IsEmpty || !spreadVols.IsEmpty ||
            !kirkLongVols.IsEmpty || !kirkShortVols.IsEmpty || !kirkCorrelations.IsEmpty;

        double[] spreadVolCopy = [];
        double[] tauCopy = [];
        double[] strikeCopy = [];
        OptionRight[] rightCopy = [];
        double[] kirkLongCopy = [];
        double[] kirkShortCopy = [];
        double[] kirkCorrCopy = [];

        if (anyOptionProvided)
        {
            if (optCount == 0 || taus.Length != optCount || optionRights.Length != optCount)
                throw new MarketDataException("option_inputs",
                    "Option parameters require matching non-empty Strikes, Taus, and OptionRights arrays.");

            bool hasBachelier = !spreadVols.IsEmpty;
            bool anyKirk = !kirkLongVols.IsEmpty || !kirkShortVols.IsEmpty || !kirkCorrelations.IsEmpty;
            if (!hasBachelier && !anyKirk)
                throw new MarketDataException("option_inputs",
                    "Option parameters require explicit SpreadVols (Bachelier) and/or Kirk volatility/correlation arrays.");

            if (hasBachelier && spreadVols.Length != optCount)
                throw new MarketDataException("option_inputs",
                    $"SpreadVols length ({spreadVols.Length}) must match Strikes length ({optCount}).");

            if (anyKirk && (kirkLongVols.Length != optCount || kirkShortVols.Length != optCount || kirkCorrelations.Length != optCount))
                throw new MarketDataException("spread_option_inputs",
                    "Kirk option parameters require matching KirkLongVols, KirkShortVols, and KirkCorrelations arrays.");

            strikeCopy = new double[optCount];
            tauCopy = new double[optCount];
            rightCopy = new OptionRight[optCount];
            for (int i = 0; i < optCount; i++)
            {
                strikeCopy[i] = DeterministicBinary64.RequireFinite(strikes[i], $"strikes[{i}]");
                double tau = DeterministicBinary64.RequireFinite(taus[i], $"taus[{i}]");
                if (tau < 0.0)
                    throw new MarketDataException("option_inputs", $"Time to expiry taus[{i}] must be nonnegative.");
                tauCopy[i] = tau;
                if (!Enum.IsDefined(optionRights[i]))
                    throw new MarketDataException("option_inputs", $"Supply an explicit Call or Put OptionRight at index {i}.");
                rightCopy[i] = optionRights[i];
            }

            if (hasBachelier)
            {
                spreadVolCopy = new double[optCount];
                for (int i = 0; i < optCount; i++)
                {
                    double v = DeterministicBinary64.RequireFinite(spreadVols[i], $"spreadVols[{i}]");
                    if (v < 0.0)
                        throw new MarketDataException("option_inputs", $"Normal spread volatility spreadVols[{i}] must be nonnegative.");
                    spreadVolCopy[i] = v;
                }
            }

            if (anyKirk)
            {
                kirkLongCopy = new double[optCount];
                kirkShortCopy = new double[optCount];
                kirkCorrCopy = new double[optCount];
                for (int i = 0; i < optCount; i++)
                {
                    double lv = DeterministicBinary64.RequireFinite(kirkLongVols[i], $"kirkLongVols[{i}]");
                    double sv = DeterministicBinary64.RequireFinite(kirkShortVols[i], $"kirkShortVols[{i}]");
                    double corr = DeterministicBinary64.RequireFinite(kirkCorrelations[i], $"kirkCorrelations[{i}]");
                    if (lv < 0.0 || sv < 0.0 || corr < -1.0 || corr > 1.0)
                        throw new MarketDataException("spread_option_inputs",
                            $"Kirk parameters at index {i} require nonnegative volatilities and correlation in [-1, 1].");
                    kirkLongCopy[i] = lv;
                    kirkShortCopy[i] = sv;
                    kirkCorrCopy[i] = corr;
                }
            }
        }

        var evaluatedPrices = new double[dag.PointCount];
        var evaluatedValidMask = new byte[(dag.PointCount + 7) / 8];
        dag.EvaluateForward(slab, evaluatedPrices, evaluatedValidMask);

        return new MarketSlabView(
            slab,
            dag,
            dfCopy,
            evaluatedPrices,
            evaluatedValidMask,
            spreadVolCopy,
            tauCopy,
            strikeCopy,
            rightCopy,
            kirkLongCopy,
            kirkShortCopy,
            kirkCorrCopy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPointValid(int pointIndex)
    {
        if ((uint)pointIndex >= (uint)evaluatedPrices.Length)
            throw new ArgumentOutOfRangeException(nameof(pointIndex), pointIndex, $"Point index must be in [0, {evaluatedPrices.Length}).");
        return (evaluatedValidMask[pointIndex >> 3] & (1 << (pointIndex & 7))) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RequirePointValid(int pointIndex)
    {
        if ((uint)pointIndex >= (uint)evaluatedPrices.Length)
            throw new MarketDataException("curve_dag_point_bounds", $"Point index {pointIndex} is outside [0, {evaluatedPrices.Length}).");
        if ((evaluatedValidMask[pointIndex >> 3] & (1 << (pointIndex & 7))) == 0)
        {
            int node = pointIndex / TenorCount;
            int tenor = pointIndex % TenorCount;
            throw new MarketDataException("missing_grid_mark",
                $"Evaluated curve grid point {pointIndex} (node {node} '{Dag.Topology.Nodes[node].Code}', tenor {tenor}) is absent or depends on an absent ancestor mark.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetPrice(int pointIndex)
    {
        RequirePointValid(pointIndex);
        return evaluatedPrices[pointIndex];
    }
}
