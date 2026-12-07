using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using OpenEtrm.MarketData.Options;

namespace OpenEtrm.MarketData.Risk;

public enum LowRankDriftPolicy
{
    Zero = 0,
    Explicit = 1
}

public enum LowRankOptionModel
{
    Bachelier = 1,
    Kirk = 2
}

public sealed record LowRankFactorMcPolicy(
    string NumericalPolicy,
    ulong Seed,
    int Paths,
    double Confidence,
    int MaxDegreeOfParallelism = 1,
    bool RetainPathPnls = false);

public sealed record LowRankLinearObligation(
    int BookIndex,
    int SinkPointIndex,
    int SourcePointIndex,
    double DiscountedQuantity);

public sealed record LowRankFtrOption(
    int BookIndex,
    int SinkPointIndex,
    int SourcePointIndex,
    double Sign,
    double Quantity,
    LowRankOptionModel Model,
    OptionRight Right,
    double BaseSinkPrice,
    double BaseSourcePrice,
    double Strike,
    double Volatility,
    double ShortVolatility,
    double Correlation,
    double YearsToExpiry,
    double DiscountFactor)
{
    public static LowRankFtrOption Bachelier(
        int bookIndex,
        int sinkPointIndex,
        int sourcePointIndex,
        double sign,
        double quantity,
        OptionRight right,
        double baseSinkPrice,
        double baseSourcePrice,
        double strike,
        double normalVolatility,
        double yearsToExpiry,
        double discountFactor) =>
        new(bookIndex, sinkPointIndex, sourcePointIndex, sign, quantity, LowRankOptionModel.Bachelier, right,
            baseSinkPrice, baseSourcePrice, strike, normalVolatility, 0.0, 0.0, yearsToExpiry, discountFactor);

    public static LowRankFtrOption Kirk(
        int bookIndex,
        int sinkPointIndex,
        int sourcePointIndex,
        double quantity,
        double baseSinkPrice,
        double baseSourcePrice,
        double strike,
        double longVolatility,
        double shortVolatility,
        double correlation,
        double yearsToExpiry,
        double discountFactor) =>
        new(bookIndex, sinkPointIndex, sourcePointIndex, 1.0, quantity, LowRankOptionModel.Kirk, OptionRight.Call,
            baseSinkPrice, baseSourcePrice, strike, longVolatility, shortVolatility, correlation, yearsToExpiry, discountFactor);
}

public sealed class LowRankFactorModel
{
    private readonly double[] loadings;
    private readonly double[] idiosyncraticVols;
    private readonly double[]? drifts;

    public int CurvePointCount { get; }
    public int FactorCount { get; }
    public LowRankDriftPolicy DriftPolicy { get; }
    public ReadOnlyMemory<double> Loadings => loadings;
    public ReadOnlyMemory<double> IdiosyncraticVols => idiosyncraticVols;
    public ReadOnlyMemory<double> Drifts => drifts is null ? ReadOnlyMemory<double>.Empty : drifts;

    internal double[] LoadingsBuffer => loadings;
    internal double[] IdiosyncraticVolsBuffer => idiosyncraticVols;
    internal double[]? DriftsBuffer => drifts;

    public LowRankFactorModel(
        int curvePointCount,
        int factorCount,
        double[] loadings,
        double[] idiosyncraticVols,
        LowRankDriftPolicy driftPolicy,
        double[]? drifts = null)
    {
        if (curvePointCount < 1 || curvePointCount > LowRankFactorMonteCarlo.MaxCurvePointCount)
            throw new MarketDataException("risk_monte_carlo_model",
                $"Curve point count must be in [1, {LowRankFactorMonteCarlo.MaxCurvePointCount}].");
        if (factorCount < 1 || factorCount > LowRankFactorMonteCarlo.MaxFactorCount)
            throw new MarketDataException("risk_monte_carlo_model",
                $"Low-rank factor count K must be in [1, {LowRankFactorMonteCarlo.MaxFactorCount}].");
        if (!Enum.IsDefined(driftPolicy))
            throw new MarketDataException("risk_monte_carlo_model", "Select an explicit low-rank drift policy.");
        if (loadings is null || (long)loadings.Length != (long)curvePointCount * factorCount)
            throw new MarketDataException("risk_monte_carlo_model",
                "Factor loading matrix B must have length CurvePointCount * FactorCount in row-major order.");
        if (idiosyncraticVols is null || idiosyncraticVols.Length != curvePointCount)
            throw new MarketDataException("risk_monte_carlo_model",
                "Idiosyncratic volatility vector must have length CurvePointCount.");

        var copiedLoadings = new double[loadings.Length];
        for (var i = 0; i < loadings.Length; i++)
            copiedLoadings[i] = DeterministicBinary64.RequireFinite(loadings[i], "factor loading B");

        var copiedIdio = new double[curvePointCount];
        for (var i = 0; i < curvePointCount; i++)
        {
            var v = DeterministicBinary64.RequireFinite(idiosyncraticVols[i], "idiosyncratic volatility");
            if (v < 0.0)
                throw new MarketDataException("risk_monte_carlo_model",
                    "Idiosyncratic volatilities must be nonnegative.");
            copiedIdio[i] = v;
        }

        double[]? copiedDrifts = null;
        if (driftPolicy == LowRankDriftPolicy.Zero)
        {
            if (drifts is not null && drifts.Length != 0)
                throw new MarketDataException("risk_monte_carlo_model",
                    "DriftPolicy.Zero requires an empty or null drift vector; select DriftPolicy.Explicit to supply drifts.");
        }
        else
        {
            if (drifts is null || drifts.Length != curvePointCount)
                throw new MarketDataException("risk_monte_carlo_model",
                    "DriftPolicy.Explicit requires a complete drift vector of length CurvePointCount.");
            copiedDrifts = new double[curvePointCount];
            for (var i = 0; i < curvePointCount; i++)
                copiedDrifts[i] = DeterministicBinary64.RequireFinite(drifts[i], "curve drift");
        }

        CurvePointCount = curvePointCount;
        FactorCount = factorCount;
        DriftPolicy = driftPolicy;
        this.loadings = copiedLoadings;
        this.idiosyncraticVols = copiedIdio;
        this.drifts = copiedDrifts;
    }
}

public sealed record LowRankMcPortfolio(
    ImmutableArray<Guid> BookIds,
    ImmutableArray<LowRankLinearObligation> LinearObligations,
    ImmutableArray<LowRankFtrOption> Options);

public sealed record LowRankMcReceipt(
    string NumericalPolicy,
    string GeneratorPolicy,
    string ReductionPolicy,
    string TranscendentalPolicy,
    ulong Seed,
    int Paths,
    int CurvePoints,
    int Factors,
    double Confidence,
    int MaxDegreeOfParallelism,
    LowRankDriftPolicy DriftPolicy,
    string SimdKernel);

public sealed record LowRankMcWork(
    int CurvePoints,
    int Factors,
    int Paths,
    int BookCount,
    int LinearObligationCount,
    int ActiveLinearPoints,
    int OptionCount,
    int BachelierOptionCount,
    int KirkOptionCount,
    int ActiveOptionIdioNodes,
    long OptionPathEvaluations,
    double PrecomputeMs,
    double SimulationMs,
    double ReductionMs);

public sealed record LowRankBookMcResult(
    Guid BookId,
    double BaseOptionPv,
    double MeanPnL,
    double StdDevPnL,
    double ValueAtRisk,
    double ExpectedShortfall,
    double ComponentValueAtRisk,
    double ComponentExpectedShortfall,
    double MinPnL,
    double MaxPnL,
    ImmutableArray<double> PathPnls);

public sealed record LowRankMcRunResult(
    LowRankMcReceipt Receipt,
    LowRankMcWork Work,
    LowRankBookMcResult Portfolio,
    ImmutableArray<LowRankBookMcResult> Books);

// Explicit opt-in Low-Rank Factor + Idiosyncratic Monte Carlo engine (Proposal P48C §4.3).
// Lifts the 128-factor dense covariance ceiling to F = 480,000+ curve points with K in [1, 100]
// systematic factors plus exact multi-book idiosyncratic covariance (B x B Cholesky on
// C_{a,b} = sum_p w_{a,p} w_{b,p} sigma_p^2 for residual linear nodes, and shared exact nodal
// idiosyncratic draws on option-touched nodes). Evaluates nonlinear Bachelier and Kirk FTR
// options in 8-path SIMD FMA blocks with canonical reduction ordering so 1T == 2T == 4T == 8T
// is bit-for-bit identical.
public static class LowRankFactorMonteCarlo
{
    public const string PolicyId = "low_rank_factor_mc_binary64_v1";
    public const int MaxFactorCount = 100;
    public const int MaxCurvePointCount = 4_000_000;
    public const int MaxPathCount = 1_000_000;
    public const int MaxBookCount = 256;

    private const uint FactorStream = 0u;
    private const uint LinearIdioStream = 1u;
    private const uint OptionIdioStream = 2u;
    private const int PathBlockSize = 8;
    private const int PrecomputeBlockSize = 1024;
    private const double MachineEpsilon = 2.2204460492503131e-16;

    public static string ActiveSimdKernel =>
        Avx512F.IsSupported ? "avx512f_8x_fma_v1" :
        Fma.IsSupported && Avx2.IsSupported ? "avx2_fma_2x4_v1" :
        AdvSimd.Arm64.IsSupported ? "arm64_advsimd_4x2_fma_v1" :
        "scalar_fma_v1";

    public static LowRankMcRunResult Run(
        LowRankFactorModel model,
        LowRankMcPortfolio portfolio,
        LowRankFactorMcPolicy policy,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateInputs(model, portfolio, policy);

        var F = model.CurvePointCount;
        var K = model.FactorCount;
        var P = policy.Paths;
        var B = portfolio.BookIds.Length;
        var maxDeg = policy.MaxDegreeOfParallelism;
        var loadings = model.LoadingsBuffer;
        var idioVols = model.IdiosyncraticVolsBuffer;
        var drifts = model.DriftsBuffer;

        // -------------------------------------------------------------------------
        // Phase 1: Deterministic precomputation
        // -------------------------------------------------------------------------
        var preSw = Stopwatch.StartNew();

        // 1a. Validate options, collect option-touched idiosyncratic nodes (sorted ascending),
        //     and compile per-book contiguous option tables preserving canonical option order.
        var compiledOptions = CompileOptions(model, portfolio, B,
            out var bookOptOffsets, out var bachelierCount, out var kirkCount,
            out var optIdioNodes, out var nodeToOptIdioSlot,
            out var bachelierLoadings, out var kirkSinkLoadings, out var kirkSrcLoadings,
            out var bookBaseOptionPv, out var portfolioBaseOptionPv, cancellation);

        // 1b. Aggregate linear obligations into canonical ascending sparse curve-point weights
        //     and split out option-touched idio nodes (which share exact nodal draws with options).
        var (activePointCount, linearFactorLoadings, linearDrifts, residualCov, bookOptNodeLinearIdio) =
            CompileLinearProjections(model, portfolio, B, nodeToOptIdioSlot, maxDeg, cancellation);

        // 1c. Complete-pivoted B x B PSD Cholesky on residual multi-book idiosyncratic covariance C_rem.
        var (idioCholesky, idioRank) = ComputeBookIdiosyncraticCholesky(residualCov, B);

        preSw.Stop();

        // -------------------------------------------------------------------------
        // Phase 2: Counter-based 8-path SIMD FMA simulation (bit-identical across threads)
        // -------------------------------------------------------------------------
        var simSw = Stopwatch.StartNew();

        var bookPathPnls = new double[B][];
        for (var b = 0; b < B; b++) bookPathPnls[b] = new double[P];
        var portfolioPathPnls = new double[P];

        var blockCount = (P + PathBlockSize - 1) / PathBlockSize;
        var seed = policy.Seed;
        var optIdioCount = optIdioNodes.Length;

        DeterministicBinary64.RunParallelDeterministic(
            blockCount,
            maxDeg,
            cancellation,
            localInit: () => new SimulationWorkerScratch(idioRank, optIdioCount),
            body: (blockIdx, workerScratch) =>
            {
                SimulatePathBlock(
                    blockIdx, P, K, B, seed,
                    linearFactorLoadings, linearDrifts, idioCholesky, idioRank,
                    optIdioNodes, bookOptNodeLinearIdio,
                    compiledOptions, bookOptOffsets,
                    bachelierLoadings, kirkSinkLoadings, kirkSrcLoadings,
                    bookPathPnls, portfolioPathPnls, workerScratch, cancellation);
            });

        simSw.Stop();

        // -------------------------------------------------------------------------
        // Phase 3: Canonical VaR / ES & Euler component reduction
        // -------------------------------------------------------------------------
        var redSw = Stopwatch.StartNew();

        var (portResult, varWeights, esWeights) = ReducePortfolioSeries(
            Guid.Empty, portfolioBaseOptionPv, portfolioPathPnls, policy.Confidence, maxDeg, policy.RetainPathPnls, cancellation);

        var bookResults = ImmutableArray.CreateBuilder<LowRankBookMcResult>(B);
        for (var b = 0; b < B; b++)
        {
            cancellation.ThrowIfCancellationRequested();
            bookResults.Add(ReduceBookSeries(
                portfolio.BookIds[b], bookBaseOptionPv[b], bookPathPnls[b],
                policy.Confidence, varWeights, esWeights, maxDeg, policy.RetainPathPnls, cancellation));
        }

        redSw.Stop();

        var receipt = new LowRankMcReceipt(
            PolicyId,
            DeterministicCounterRng.GeneratorPolicyId,
            DeterministicBinary64.ReductionPolicyId,
            DeterministicBinary64.TranscendentalPolicyId,
            seed, P, F, K, policy.Confidence, maxDeg, model.DriftPolicy, ActiveSimdKernel);

        var work = new LowRankMcWork(
            F, K, P, B,
            portfolio.LinearObligations.Length,
            activePointCount,
            compiledOptions.Length,
            bachelierCount,
            kirkCount,
            optIdioCount,
            (long)compiledOptions.Length * P,
            preSw.Elapsed.TotalMilliseconds,
            simSw.Elapsed.TotalMilliseconds,
            redSw.Elapsed.TotalMilliseconds);

        return new(receipt, work, portResult, bookResults.MoveToImmutable());
    }

    private static void ValidateInputs(LowRankFactorModel model, LowRankMcPortfolio portfolio, LowRankFactorMcPolicy policy)
    {
        if (policy is null)
            throw new MarketDataException("risk_monte_carlo_policy", "Supply an explicit low-rank Monte Carlo policy.");
        if (policy.NumericalPolicy != PolicyId)
            throw new MarketDataException("unsupported_numerical_policy",
                $"Unsupported numerical policy '{policy.NumericalPolicy}'. Specify '{PolicyId}' explicitly for low-rank factor Monte Carlo.");
        if (policy.MaxDegreeOfParallelism < 1)
            throw new MarketDataException("risk_policy", "Parallelism degree must be at least 1.");
        if (policy.Paths < 2 || policy.Paths > MaxPathCount)
            throw new MarketDataException("risk_monte_carlo_policy",
                $"Low-rank Monte Carlo path count must be in [2, {MaxPathCount}].");
        if (!double.IsFinite(policy.Confidence) || policy.Confidence <= 0.5 || policy.Confidence >= 1.0)
            throw new MarketDataException("risk_monte_carlo_policy",
                "Low-rank Monte Carlo confidence level must be finite and strictly inside (0.5, 1.0).");
        if (model is null)
            throw new MarketDataException("risk_monte_carlo_model", "Supply an explicit low-rank factor model.");
        if (portfolio is null || portfolio.BookIds.IsDefaultOrEmpty || portfolio.BookIds.Length > MaxBookCount)
            throw new MarketDataException("risk_monte_carlo_portfolio",
                $"Supply a nonempty portfolio with 1..{MaxBookCount} books.");
        if (portfolio.LinearObligations.IsDefault || portfolio.Options.IsDefault ||
            (portfolio.LinearObligations.IsEmpty && portfolio.Options.IsEmpty))
            throw new MarketDataException("risk_monte_carlo_portfolio",
                "Low-rank Monte Carlo requires at least one linear obligation or FTR option.");
        var seenBooks = new HashSet<Guid>(portfolio.BookIds.Length);
        foreach (var id in portfolio.BookIds)
            if (id == Guid.Empty || !seenBooks.Add(id))
                throw new MarketDataException("risk_monte_carlo_portfolio",
                    "Portfolio books must have distinct, non-empty identities.");
    }

    private readonly record struct CompiledOption(
        LowRankOptionModel Model,
        OptionRight Right,
        double Sign,
        double Quantity,
        double BasePrice,
        double BaseSinkOrSpread,
        double BaseSource,
        double Strike,
        double VolOrStdDev,
        double ShortVol,
        double Correlation,
        double Years,
        double Discount,
        int LoadingRowOffset,
        int SinkIdioSlot,
        int SrcIdioSlot,
        double SinkIdioVol,
        double SrcIdioVol);

    private readonly record struct BookOptIdioWeight(int OptIdioSlot, double WeightedVol);

    private static CompiledOption[] CompileOptions(
        LowRankFactorModel model,
        LowRankMcPortfolio portfolio,
        int bookCount,
        out int[] bookOptOffsets,
        out int bachelierCount,
        out int kirkCount,
        out int[] optIdioNodes,
        out Dictionary<int, int> nodeToOptIdioSlot,
        out double[] bachelierLoadings,
        out double[] kirkSinkLoadings,
        out double[] kirkSrcLoadings,
        out double[] bookBaseOptionPv,
        out double portfolioBaseOptionPv,
        CancellationToken ct)
    {
        var F = model.CurvePointCount;
        var K = model.FactorCount;
        var loadings = model.LoadingsBuffer;
        var idioVols = model.IdiosyncraticVolsBuffer;
        var drifts = model.DriftsBuffer;
        var opts = portfolio.Options;

        bachelierCount = 0;
        kirkCount = 0;
        var perBookCounts = new int[bookCount];
        var touchedIdioSet = new HashSet<int>();

        for (var j = 0; j < opts.Length; j++)
        {
            ct.ThrowIfCancellationRequested();
            var o = opts[j] ?? throw new MarketDataException("risk_monte_carlo_portfolio", "Option entry cannot be null.");
            if ((uint)o.BookIndex >= (uint)bookCount)
                throw new MarketDataException("risk_monte_carlo_portfolio", $"Option {j} BookIndex {o.BookIndex} is out of range.");
            if ((uint)o.SinkPointIndex >= (uint)F || (uint)o.SourcePointIndex >= (uint)F)
                throw new MarketDataException("risk_monte_carlo_portfolio", $"Option {j} sink/source curve point index is out of range [0, {F}).");
            DeterministicBinary64.RequireFinite(o.Quantity, "option quantity");
            if (o.Sign != 1.0 && o.Sign != -1.0)
                throw new MarketDataException("option_inputs", "Option spread sign must be explicitly +1 or -1.");
            if (!Enum.IsDefined(o.Model))
                throw new MarketDataException("unsupported_option_model", $"Unsupported option model '{o.Model}'.");
            if (o.Model == LowRankOptionModel.Bachelier)
            {
                if (o.ShortVolatility != 0.0 || o.Correlation != 0.0)
                    throw new MarketDataException("option_inputs", "Bachelier FTR options require zero ShortVolatility and zero Correlation.");
                bachelierCount++;
            }
            else
            {
                if (o.Right != OptionRight.Call || o.Sign != 1.0)
                    throw new MarketDataException("unsupported_option_model",
                        "Kirk spread option pricing supports Call options with Sign == +1 only.");
                kirkCount++;
            }

            perBookCounts[o.BookIndex]++;
            if (idioVols[o.SinkPointIndex] > 0.0) touchedIdioSet.Add(o.SinkPointIndex);
            if (idioVols[o.SourcePointIndex] > 0.0) touchedIdioSet.Add(o.SourcePointIndex);
        }

        optIdioNodes = [.. touchedIdioSet];
        Array.Sort(optIdioNodes);
        nodeToOptIdioSlot = new Dictionary<int, int>(optIdioNodes.Length);
        for (var m = 0; m < optIdioNodes.Length; m++) nodeToOptIdioSlot[optIdioNodes[m]] = m;

        bookOptOffsets = new int[bookCount + 1];
        for (var b = 0; b < bookCount; b++) bookOptOffsets[b + 1] = bookOptOffsets[b] + perBookCounts[b];

        var compiled = new CompiledOption[opts.Length];
        var bookCursor = new int[bookCount];
        Array.Copy(bookOptOffsets, bookCursor, bookCount);

        bachelierLoadings = bachelierCount == 0 ? [] : new double[checked(bachelierCount * K)];
        kirkSinkLoadings = kirkCount == 0 ? [] : new double[checked(kirkCount * K)];
        kirkSrcLoadings = kirkCount == 0 ? [] : new double[checked(kirkCount * K)];
        var bachRow = 0;
        var kirkRow = 0;

        var bookBaseLists = new List<double>[bookCount];
        for (var b = 0; b < bookCount; b++) bookBaseLists[b] = new List<double>(perBookCounts[b]);

        for (var j = 0; j < opts.Length; j++)
        {
            ct.ThrowIfCancellationRequested();
            var o = opts[j];
            var sinkBase = o.SinkPointIndex * K;
            var srcBase = o.SourcePointIndex * K;
            var sinkDrift = drifts is null ? 0.0 : drifts[o.SinkPointIndex];
            var srcDrift = drifts is null ? 0.0 : drifts[o.SourcePointIndex];
            var sinkIdioVol = idioVols[o.SinkPointIndex];
            var srcIdioVol = idioVols[o.SourcePointIndex];
            var sinkSlot = sinkIdioVol > 0.0 ? nodeToOptIdioSlot[o.SinkPointIndex] : -1;
            var srcSlot = srcIdioVol > 0.0 ? nodeToOptIdioSlot[o.SourcePointIndex] : -1;

            double baseUnit;
            CompiledOption item;
            if (o.Model == LowRankOptionModel.Bachelier)
            {
                var baseSpread = DeterministicBinary64.RequireFinite(o.Sign * (o.BaseSinkPrice - o.BaseSourcePrice), "base spread");
                baseUnit = DeterministicBinary64.BachelierOptionPrice(
                    o.Right, baseSpread, o.Strike, o.Volatility, o.YearsToExpiry, o.DiscountFactor);
                var spreadDrift = DeterministicBinary64.RequireFinite(o.Sign * (sinkDrift - srcDrift), "spread drift");
                var stdDev = DeterministicBinary64.RequireFinite(o.Volatility * Math.Sqrt(o.YearsToExpiry), "Bachelier stdDev");
                var rowOffset = bachRow * K;
                for (var k = 0; k < K; k++)
                    bachelierLoadings[rowOffset + k] = DeterministicBinary64.RequireFinite(
                        o.Sign * (loadings[sinkBase + k] - loadings[srcBase + k]), "spread factor loading");
                bachRow++;

                item = new CompiledOption(
                    LowRankOptionModel.Bachelier, o.Right, o.Sign, o.Quantity, baseUnit,
                    DeterministicBinary64.RequireFinite(baseSpread + spreadDrift, "drifted base spread"),
                    0.0, o.Strike, stdDev, 0.0, 0.0, o.YearsToExpiry, o.DiscountFactor,
                    rowOffset, sinkSlot, srcSlot, sinkIdioVol, srcIdioVol);
            }
            else
            {
                baseUnit = DeterministicBinary64.KirkSpreadCallPrice(
                    o.BaseSinkPrice, o.BaseSourcePrice, o.Strike,
                    o.Volatility, o.ShortVolatility, o.Correlation, o.YearsToExpiry, o.DiscountFactor);
                var rowOffset = kirkRow * K;
                Array.Copy(loadings, sinkBase, kirkSinkLoadings, rowOffset, K);
                Array.Copy(loadings, srcBase, kirkSrcLoadings, rowOffset, K);
                kirkRow++;

                item = new CompiledOption(
                    LowRankOptionModel.Kirk, o.Right, 1.0, o.Quantity, baseUnit,
                    DeterministicBinary64.RequireFinite(o.BaseSinkPrice + sinkDrift, "drifted Kirk long price"),
                    DeterministicBinary64.RequireFinite(o.BaseSourcePrice + srcDrift, "drifted Kirk short price"),
                    o.Strike, o.Volatility, o.ShortVolatility, o.Correlation, o.YearsToExpiry, o.DiscountFactor,
                    rowOffset, sinkSlot, srcSlot, sinkIdioVol, srcIdioVol);
            }

            compiled[bookCursor[o.BookIndex]++] = item;
            bookBaseLists[o.BookIndex].Add(NormalizeZero(DeterministicBinary64.RequireFinite(o.Quantity * baseUnit, "base option PV")));
        }

        bookBaseOptionPv = new double[bookCount];
        for (var b = 0; b < bookCount; b++)
            bookBaseOptionPv[b] = NormalizeZero(DeterministicBinary64.CanonicalSum(CollectionsMarshal.AsSpan(bookBaseLists[b])));
        portfolioBaseOptionPv = NormalizeZero(DeterministicBinary64.CanonicalSum(bookBaseOptionPv));
        return compiled;
    }

    private readonly struct SparseLinearTerm : IComparable<SparseLinearTerm>
    {
        public readonly int Point;
        public readonly int Book;
        public readonly int Order;
        public readonly double Weight;

        public SparseLinearTerm(int point, int book, int order, double weight)
        {
            Point = point;
            Book = book;
            Order = order;
            Weight = weight;
        }

        public int CompareTo(SparseLinearTerm other)
        {
            var cmp = Point.CompareTo(other.Point);
            if (cmp != 0) return cmp;
            cmp = Book.CompareTo(other.Book);
            return cmp != 0 ? cmp : Order.CompareTo(other.Order);
        }
    }

    private static (
        int ActivePointCount,
        double[] LinearFactorLoadings,
        double[] LinearDrifts,
        double[] ResidualCov,
        BookOptIdioWeight[][] BookOptNodeLinearIdio) CompileLinearProjections(
        LowRankFactorModel model,
        LowRankMcPortfolio portfolio,
        int B,
        Dictionary<int, int> nodeToOptIdioSlot,
        int maxDeg,
        CancellationToken ct)
    {
        var F = model.CurvePointCount;
        var K = model.FactorCount;
        var loadings = model.LoadingsBuffer;
        var idioVols = model.IdiosyncraticVolsBuffer;
        var drifts = model.DriftsBuffer;
        var obs = portfolio.LinearObligations;

        var linearFactorLoadings = new double[B * K];
        var linearDrifts = new double[B];
        var residualCov = new double[B * B];
        var emptyOptNodeIdio = new BookOptIdioWeight[B][];
        for (var b = 0; b < B; b++) emptyOptNodeIdio[b] = [];

        if (obs.IsEmpty)
            return (0, linearFactorLoadings, linearDrifts, residualCov, emptyOptNodeIdio);

        // Expand obligations to flat (Point, Book, Order, Weight) list and sort canonically.
        var rawCount = 0;
        for (var i = 0; i < obs.Length; i++)
        {
            var ob = obs[i] ?? throw new MarketDataException("risk_monte_carlo_portfolio", "Linear obligation cannot be null.");
            if ((uint)ob.BookIndex >= (uint)B)
                throw new MarketDataException("risk_monte_carlo_portfolio", $"Obligation {i} BookIndex {ob.BookIndex} is out of range.");
            if ((uint)ob.SinkPointIndex >= (uint)F)
                throw new MarketDataException("risk_monte_carlo_portfolio", $"Obligation {i} SinkPointIndex {ob.SinkPointIndex} is out of range [0, {F}).");
            if (ob.SourcePointIndex < -1 || ob.SourcePointIndex >= F)
                throw new MarketDataException("risk_monte_carlo_portfolio", $"Obligation {i} SourcePointIndex {ob.SourcePointIndex} is out of range [-1, {F}).");
            DeterministicBinary64.RequireFinite(ob.DiscountedQuantity, "obligation discounted quantity");
            if (ob.DiscountedQuantity == 0.0 || ob.SinkPointIndex == ob.SourcePointIndex) continue;
            rawCount += ob.SourcePointIndex >= 0 ? 2 : 1;
        }

        if (rawCount == 0)
            return (0, linearFactorLoadings, linearDrifts, residualCov, emptyOptNodeIdio);

        var terms = new SparseLinearTerm[rawCount];
        var cursor = 0;
        var order = 0;
        for (var i = 0; i < obs.Length; i++)
        {
            var ob = obs[i];
            if (ob.DiscountedQuantity == 0.0 || ob.SinkPointIndex == ob.SourcePointIndex) continue;
            terms[cursor++] = new SparseLinearTerm(ob.SinkPointIndex, ob.BookIndex, order++, ob.DiscountedQuantity);
            if (ob.SourcePointIndex >= 0)
                terms[cursor++] = new SparseLinearTerm(ob.SourcePointIndex, ob.BookIndex, order++, -ob.DiscountedQuantity);
        }

        Array.Sort(terms);

        // Collapse colliding (Point, Book) terms via CanonicalSum into CSR per active curve point.
        var activePoints = new List<int>(Math.Min(rawCount, F));
        var pointOffsets = new List<int>(Math.Min(rawCount, F) + 1) { 0 };
        var entryBooks = new List<int>(rawCount);
        var entryWeights = new List<double>(rawCount);
        var bookOptIdioLists = nodeToOptIdioSlot.Count > 0 ? new List<BookOptIdioWeight>[B] : null;
        if (bookOptIdioLists is not null)
            for (var b = 0; b < B; b++) bookOptIdioLists[b] = [];

        var hasAnyResidualIdioPoint = false;
        var collideBuf = new List<double>(8);
        var idx = 0;
        while (idx < terms.Length)
        {
            ct.ThrowIfCancellationRequested();
            var pt = terms[idx].Point;
            var startEntries = entryBooks.Count;
            var hasOptIdio = nodeToOptIdioSlot.TryGetValue(pt, out var optSlot);
            var idio = idioVols[pt];

            while (idx < terms.Length && terms[idx].Point == pt)
            {
                var book = terms[idx].Book;
                var runStart = idx;
                while (idx < terms.Length && terms[idx].Point == pt && terms[idx].Book == book) idx++;

                double netWeight;
                if (idx - runStart == 1)
                {
                    netWeight = terms[runStart].Weight;
                }
                else
                {
                    collideBuf.Clear();
                    for (var r = runStart; r < idx; r++) collideBuf.Add(terms[r].Weight);
                    netWeight = DeterministicBinary64.CanonicalSum(CollectionsMarshal.AsSpan(collideBuf));
                }

                if (netWeight != 0.0)
                {
                    entryBooks.Add(book);
                    entryWeights.Add(netWeight);
                    if (hasOptIdio)
                        bookOptIdioLists![book].Add(new BookOptIdioWeight(optSlot,
                            DeterministicBinary64.RequireFinite(netWeight * idio, "option-node linear idio weight")));
                }
            }

            if (entryBooks.Count > startEntries)
            {
                activePoints.Add(pt);
                pointOffsets.Add(entryBooks.Count);
                if (!hasOptIdio && idio > 0.0) hasAnyResidualIdioPoint = true;
            }
        }

        var activePointCount = activePoints.Count;
        if (activePointCount == 0)
            return (0, linearFactorLoadings, linearDrifts, residualCov, emptyOptNodeIdio);

        // Fixed power-of-2 blocks over activePoints so parallel reduction is bit-for-bit identical across thread counts.
        var activePtsArr = CollectionsMarshal.AsSpan(activePoints).ToArray();
        var offsetsArr = CollectionsMarshal.AsSpan(pointOffsets).ToArray();
        var booksArr = CollectionsMarshal.AsSpan(entryBooks).ToArray();
        var weightsArr = CollectionsMarshal.AsSpan(entryWeights).ToArray();

        var blockCount = (activePointCount + PrecomputeBlockSize - 1) / PrecomputeBlockSize;
        var triCount = (B * (B + 1)) / 2;
        var blockLoadings = new double[blockCount][];
        var blockDrifts = drifts is null ? null : new double[blockCount][];
        var blockCov = hasAnyResidualIdioPoint ? new double[blockCount][] : null;

        // PrecomputeBlockSize == 1024 has max binary-counter depth 10; depth 12 keeps compact worker-local banks.
        const int PrecomputeStackDepth = 12;
        DeterministicBinary64.RunParallelDeterministic(
            blockCount,
            maxDeg,
            ct,
            localInit: () => new PrecomputeWorkerScratch(
                B * K,
                hasAnyResidualIdioPoint ? triCount : 0,
                drifts is not null ? B : 0,
                PrecomputeStackDepth),
            body: (blk, scratch) =>
            {
                scratch.Reset();
                var start = blk * PrecomputeBlockSize;
                var end = Math.Min(activePointCount, start + PrecomputeBlockSize);
                var hasDrifts = drifts is not null;

                for (var ai = start; ai < end; ai++)
                {
                    var pt = activePtsArr[ai];
                    var eStart = offsetsArr[ai];
                    var eEnd = offsetsArr[ai + 1];
                    var bRow = pt * K;

                    for (var e = eStart; e < eEnd; e++)
                    {
                        var b = booksArr[e];
                        var w = weightsArr[e];
                        var bkBase = b * K;
                        for (var k = 0; k < K; k++)
                            scratch.BkStacks.Push(bkBase + k, DeterministicBinary64.RequireFinite(w * loadings[bRow + k], "linear factor projection"));
                        if (hasDrifts)
                            scratch.DriftStacks.Push(b, DeterministicBinary64.RequireFinite(w * drifts![pt], "linear drift projection"));
                    }

                    if (hasAnyResidualIdioPoint)
                    {
                        var sigma = idioVols[pt];
                        if (sigma > 0.0 && !nodeToOptIdioSlot.ContainsKey(pt))
                        {
                            for (var e1 = eStart; e1 < eEnd; e1++)
                            {
                                var b1 = booksArr[e1];
                                var ws1 = DeterministicBinary64.RequireFinite(weightsArr[e1] * sigma, "linear idiosyncratic scaled weight");
                                var rowTri = b1 * B - (b1 * (b1 - 1)) / 2;
                                for (var e2 = e1; e2 < eEnd; e2++)
                                {
                                    var b2 = booksArr[e2];
                                    var ws2 = e2 == e1
                                        ? ws1
                                        : DeterministicBinary64.RequireFinite(weightsArr[e2] * sigma, "linear idiosyncratic scaled weight");
                                    var triIdx = rowTri + (b2 - b1);
                                    scratch.CovStacks.Push(triIdx, DeterministicBinary64.RequireFinite(ws1 * ws2, "linear idiosyncratic covariance"));
                                }
                            }
                        }
                    }
                }

                blockLoadings[blk] = scratch.BkStacks.FinishAll();
                if (hasAnyResidualIdioPoint) blockCov![blk] = scratch.CovStacks.FinishAll();
                if (hasDrifts) blockDrifts![blk] = scratch.DriftStacks.FinishAll();
            });

        var tmp = new double[blockCount];
        for (var i = 0; i < B * K; i++)
        {
            for (var blk = 0; blk < blockCount; blk++) tmp[blk] = blockLoadings[blk][i];
            linearFactorLoadings[i] = DeterministicBinary64.CanonicalSum(tmp);
        }
        if (blockDrifts is not null)
        {
            for (var b = 0; b < B; b++)
            {
                for (var blk = 0; blk < blockCount; blk++) tmp[blk] = blockDrifts[blk][b];
                linearDrifts[b] = DeterministicBinary64.CanonicalSum(tmp);
            }
        }
        if (blockCov is not null)
        {
            var triCursor = 0;
            for (var a = 0; a < B; a++)
            {
                for (var b = a; b < B; b++)
                {
                    for (var blk = 0; blk < blockCount; blk++) tmp[blk] = blockCov[blk][triCursor];
                    var val = DeterministicBinary64.CanonicalSum(tmp);
                    residualCov[a * B + b] = val;
                    residualCov[b * B + a] = val;
                    triCursor++;
                }
            }
        }

        if (bookOptIdioLists is not null)
        {
            for (var b = 0; b < B; b++)
                emptyOptNodeIdio[b] = [.. bookOptIdioLists[b]];
        }

        return (activePointCount, linearFactorLoadings, linearDrifts, residualCov, emptyOptNodeIdio);
    }

    // Complete-pivoted B x B PSD Cholesky factorization L * L^T = C for multi-book idiosyncratic covariance.
    // Row i corresponds to original book i; columns 0..rank-1 correspond to descending Schur pivots.
    // Preserves exact +/-pivot off-diagonal identities (eliminating 1-ULP sqrt(2) cancellation error),
    // never drops a positive pivot that carries real off-diagonal covariance, and verifies per-entry
    // reconstruction scaled by sqrt(C_ii) * sqrt(C_jj) without any fixed 1.0 floor.
    private static (double[] Factor, int Rank) ComputeBookIdiosyncraticCholesky(double[] cov, int B)
    {
        var L = new double[B * B];
        var maxDiag = 0.0;
        var remDiag = new double[B];
        var perm = new int[B];
        for (var i = 0; i < B; i++)
        {
            var d = cov[i * B + i];
            if (!double.IsFinite(d) || d < 0.0)
                throw new MarketDataException("risk_monte_carlo_covariance",
                    "Multi-book idiosyncratic covariance diagonal must be finite and nonnegative.");
            remDiag[i] = d;
            perm[i] = i;
            if (d > maxDiag) maxDiag = d;
        }
        if (maxDiag == 0.0) return (L, 0);

        var rank = 0;
        for (var step = 0; step < B; step++)
        {
            var bestPos = step;
            var bestIdx = perm[step];
            var bestVal = remDiag[bestIdx];
            for (var pos = step + 1; pos < B; pos++)
            {
                var idx = perm[pos];
                var val = remDiag[idx];
                if (val > bestVal || (val == bestVal && idx < bestIdx))
                {
                    bestPos = pos;
                    bestIdx = idx;
                    bestVal = val;
                }
            }
            if (bestPos != step)
                (perm[step], perm[bestPos]) = (perm[bestPos], perm[step]);

            var pivBook = perm[step];
            var diagCov = cov[pivBook * B + pivBook];
            double sumSq = 0.0;
            for (var k = 0; k < rank; k++)
            {
                var v = L[pivBook * B + k];
                sumSq += v * v;
            }
            var pivot = diagCov - sumSq;
            var negTol = 64.0 * MachineEpsilon * Math.Max(diagCov, sumSq) * B;
            if (!double.IsFinite(pivot) || pivot < -negTol)
                throw new MarketDataException("risk_monte_carlo_covariance",
                    "Multi-book idiosyncratic covariance matrix is not positive semidefinite.");

            var zeroTol = 2.0 * MachineEpsilon * diagCov;
            if (pivot <= zeroTol)
            {
                var canZero = true;
                var sqrtDiagCov = Math.Sqrt(diagCov);
                for (var pos = step + 1; pos < B; pos++)
                {
                    var other = perm[pos];
                    double cross = 0.0;
                    for (var k = 0; k < rank; k++) cross += L[other * B + k] * L[pivBook * B + k];
                    var res = Math.Abs(cov[other * B + pivBook] - cross);
                    var entryScale = Math.Sqrt(cov[other * B + other]) * sqrtDiagCov;
                    if (res > 8.0 * MachineEpsilon * entryScale * B)
                    {
                        canZero = false;
                        break;
                    }
                }
                if (pivot <= 0.0)
                {
                    if (!canZero)
                        throw new MarketDataException("risk_monte_carlo_covariance",
                            "Nonpositive idiosyncratic Cholesky pivot has a non-negligible off-diagonal covariance residual.");
                    remDiag[pivBook] = 0.0;
                    continue;
                }
                if (canZero)
                {
                    remDiag[pivBook] = 0.0;
                    continue;
                }
            }

            var diag = Math.Sqrt(pivot);
            var col = rank++;
            L[pivBook * B + col] = diag;
            remDiag[pivBook] = 0.0;

            for (var pos = step + 1; pos < B; pos++)
            {
                var other = perm[pos];
                double cross = 0.0;
                for (var k = 0; k < col; k++) cross += L[other * B + k] * L[pivBook * B + k];
                var residual = cov[other * B + pivBook] - cross;
                // Exact +/-pivot preservation guarantees bit-for-bit opposite rows (e.g. w1 = -w0)
                // even when sqrt(pivot) is irrational in binary64.
                var entry = residual == pivot ? diag : residual == -pivot ? -diag : residual / diag;
                if (!double.IsFinite(entry))
                    throw new MarketDataException("risk_monte_carlo_covariance",
                        "Multi-book idiosyncratic Cholesky factor overflowed binary64 bounds.");
                L[other * B + col] = entry;

                double updatedSumSq = 0.0;
                for (var k = 0; k <= col; k++)
                {
                    var v = L[other * B + k];
                    updatedSumSq += v * v;
                }
                remDiag[other] = cov[other * B + other] - updatedSumSq;
            }
        }

        // Verify full Cholesky reconstruction per entry scaled by sqrt(C_ii) * sqrt(C_jj)
        // (avoids overflow/underflow and avoids masking errors on small-scale portfolios).
        for (var i = 0; i < B; i++)
        {
            var sqrtCii = Math.Sqrt(cov[i * B + i]);
            for (var j = 0; j <= i; j++)
            {
                double reconstructed = 0.0;
                for (var k = 0; k < rank; k++) reconstructed += L[i * B + k] * L[j * B + k];
                var entryScale = sqrtCii * Math.Sqrt(cov[j * B + j]);
                var entryTol = 1e-10 * entryScale * B;
                if (!double.IsFinite(reconstructed) || Math.Abs(reconstructed - cov[i * B + j]) > entryTol)
                    throw new MarketDataException("risk_monte_carlo_covariance",
                        "Multi-book idiosyncratic Cholesky factor failed covariance reconstruction verification.");
            }
        }

        return (L, rank);
    }

    private sealed class PrecomputeWorkerScratch
    {
        public readonly CanonicalStackBank BkStacks;
        public readonly CanonicalStackBank CovStacks;
        public readonly CanonicalStackBank DriftStacks;

        public PrecomputeWorkerScratch(int bkChannels, int covChannels, int driftChannels, int maxDepth)
        {
            BkStacks = new CanonicalStackBank(bkChannels, maxDepth);
            CovStacks = covChannels > 0 ? new CanonicalStackBank(covChannels, maxDepth) : default;
            DriftStacks = driftChannels > 0 ? new CanonicalStackBank(driftChannels, maxDepth) : default;
        }

        public void Reset()
        {
            BkStacks.Reset();
            CovStacks.Reset();
            DriftStacks.Reset();
        }
    }

    private sealed class SimulationWorkerScratch
    {
        public readonly double[]? EtaBuf;
        public readonly double[]? EpsBuf;

        public SimulationWorkerScratch(int idioRank, int optIdioCount)
        {
            EtaBuf = idioRank > 16 ? new double[idioRank * PathBlockSize] : null;
            EpsBuf = optIdioCount > 0 ? new double[optIdioCount * PathBlockSize] : null;
        }
    }

    private static void SimulatePathBlock(
        int blockIdx,
        int totalPaths,
        int K,
        int B,
        ulong seed,
        double[] linearFactorLoadings,
        double[] linearDrifts,
        double[] idioCholesky,
        int idioRank,
        int[] optIdioNodes,
        BookOptIdioWeight[][] bookOptNodeLinearIdio,
        CompiledOption[] options,
        int[] bookOptOffsets,
        double[] bachelierLoadings,
        double[] kirkSinkLoadings,
        double[] kirkSrcLoadings,
        double[][] bookPathPnls,
        double[] portfolioPathPnls,
        SimulationWorkerScratch workerScratch,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var p0 = blockIdx * PathBlockSize;
        var lanes = Math.Min(PathBlockSize, totalPaths - p0);

        // 1. Generate K x 8 factor shock matrix Z[k * 8 + lane] (lanes..7 zero-padded for branchless SIMD).
        Span<double> zMat = stackalloc double[K * PathBlockSize];
        if (lanes < PathBlockSize) zMat.Clear();
        var kPairs = K >> 1;
        var oddK = (K & 1) != 0;
        for (var l = 0; l < lanes; l++)
        {
            var path = p0 + l;
            for (var pair = 0; pair < kPairs; pair++)
            {
                var (z0, z1) = DeterministicCounterRng.NextStandardNormalPair(seed, FactorStream, path, pair);
                zMat[(pair << 1) * PathBlockSize + l] = z0;
                zMat[((pair << 1) | 1) * PathBlockSize + l] = z1;
            }
            if (oddK)
            {
                var (zLast, _) = DeterministicCounterRng.NextStandardNormalPair(seed, FactorStream, path, kPairs);
                zMat[(K - 1) * PathBlockSize + l] = zLast;
            }
        }

        // 2. Generate residual book idiosyncratic standard normals eta[r * 8 + lane] for r in [0, idioRank).
        Span<double> etaMat = idioRank > 0
            ? (workerScratch.EtaBuf is not null ? workerScratch.EtaBuf.AsSpan(0, idioRank * PathBlockSize) : stackalloc double[idioRank * PathBlockSize])
            : Span<double>.Empty;
        if (idioRank > 0)
        {
            if (lanes < PathBlockSize) etaMat.Clear();
            var rPairs = idioRank >> 1;
            var oddR = (idioRank & 1) != 0;
            for (var l = 0; l < lanes; l++)
            {
                var path = p0 + l;
                for (var pair = 0; pair < rPairs; pair++)
                {
                    var (e0, e1) = DeterministicCounterRng.NextStandardNormalPair(seed, LinearIdioStream, path, pair);
                    etaMat[(pair << 1) * PathBlockSize + l] = e0;
                    etaMat[((pair << 1) | 1) * PathBlockSize + l] = e1;
                }
                if (oddR)
                {
                    var (eLast, _) = DeterministicCounterRng.NextStandardNormalPair(seed, LinearIdioStream, path, rPairs);
                    etaMat[(idioRank - 1) * PathBlockSize + l] = eLast;
                }
            }
        }

        // 3. Generate shared option-touched nodal idiosyncratic standard normals eps[m * 8 + lane] if any.
        var M = optIdioNodes.Length;
        var epsArr = workerScratch.EpsBuf;
        if (M > 0)
        {
            var epsSpan = epsArr.AsSpan(0, M * PathBlockSize);
            for (var m = 0; m < M; m++)
            {
                var nodeIdx = optIdioNodes[m];
                var mBase = m * PathBlockSize;
                for (var l = 0; l < lanes; l++)
                    epsSpan[mBase + l] = DeterministicCounterRng.NextStandardNormal(seed, OptionIdioStream, p0 + l, nodeIdx);
            }
        }

        // 4. Evaluate each book's linear P&L + nonlinear option P&L across the 8-path block.
        Span<double> linPnl = stackalloc double[PathBlockSize];
        Span<double> shift0 = stackalloc double[PathBlockSize];
        Span<double> shift1 = stackalloc double[PathBlockSize];
        Span<double> shift2 = stackalloc double[PathBlockSize];
        Span<double> shift3 = stackalloc double[PathBlockSize];
        // SoA canonical binary-counter stacks: level `bit` holds all 8 path lanes contiguously at [bit * 8 .. bit * 8 + 7].
        Span<double> optStacks = stackalloc double[32 * PathBlockSize];
        Span<double> linIdioStack = stackalloc double[32];

        ref var zRef = ref MemoryMarshal.GetReference(zMat);
        ref var linLoadRef = ref MemoryMarshal.GetArrayDataReference(linearFactorLoadings);
        ref var bachLoadRef = ref MemoryMarshal.GetArrayDataReference(bachelierLoadings);
        ref var kirkSinkRef = ref MemoryMarshal.GetArrayDataReference(kirkSinkLoadings);
        ref var kirkSrcRef = ref MemoryMarshal.GetArrayDataReference(kirkSrcLoadings);

        for (var b = 0; b < B; b++)
        {
            // 4a. Linear systematic P&L: a_b^T * Z (exact k=0..K-1 IEEE-754 FMA)
            Dot1Option8Paths(ref Unsafe.Add(ref linLoadRef, b * K), ref zRef, K, ref MemoryMarshal.GetReference(linPnl));
            var driftB = linearDrifts[b];
            if (driftB != 0.0)
                for (var l = 0; l < lanes; l++) linPnl[l] += driftB;

            // 4b. Linear residual idiosyncratic P&L: (L_idio * eta)[b, l] across complete-pivoted rank columns 0..idioRank-1
            if (idioRank > 0)
            {
                var lRow = b * B;
                for (var l = 0; l < lanes; l++)
                {
                    var idioAcc = 0.0;
                    for (var r = 0; r < idioRank; r++)
                    {
                        var lbr = idioCholesky[lRow + r];
                        if (lbr != 0.0)
                            idioAcc = Math.FusedMultiplyAdd(lbr, etaMat[r * PathBlockSize + l], idioAcc);
                    }
                    linPnl[l] += idioAcc;
                }
            }

            // 4c. Linear option-touched node idiosyncratic P&L via canonical pairwise binary-counter reduction
            var optLinList = bookOptNodeLinearIdio[b];
            if (optLinList.Length > 0)
            {
                var epsSpan = epsArr.AsSpan(0, M * PathBlockSize);
                for (var l = 0; l < lanes; l++)
                {
                    ulong linIdioCount = 0;
                    for (var t = 0; t < optLinList.Length; t++)
                    {
                        var item = optLinList[t];
                        var term = DeterministicBinary64.RequireFinite(
                            item.WeightedVol * epsSpan[item.OptIdioSlot * PathBlockSize + l],
                            "option-node linear idiosyncratic PnL");
                        var c = linIdioCount;
                        var bit = 0;
                        while ((c & 1UL) != 0)
                        {
                            term = linIdioStack[bit] + term;
                            c >>= 1;
                            bit++;
                        }
                        linIdioStack[bit] = term;
                        linIdioCount++;
                    }
                    var lowBit = BitOperations.TrailingZeroCount(linIdioCount);
                    var optIdioTotal = linIdioStack[lowBit];
                    var rem = linIdioCount & ~(1UL << lowBit);
                    while (rem != 0)
                    {
                        var bit = BitOperations.TrailingZeroCount(rem);
                        optIdioTotal = linIdioStack[bit] + optIdioTotal;
                        rem &= rem - 1;
                    }
                    linPnl[l] += optIdioTotal;
                }
            }

            // 4d. Nonlinear options in book b's canonical original order
            var oStart = bookOptOffsets[b];
            var oEnd = bookOptOffsets[b + 1];
            var dest = bookPathPnls[b];

            if (oStart == oEnd)
            {
                for (var l = 0; l < lanes; l++)
                    dest[p0 + l] = DeterministicBinary64.RequireFinite(linPnl[l], "book path PnL");
                continue;
            }

            ulong optCount = 0;
            var oi = oStart;
            while (oi < oEnd)
            {
                // Process runs of 4 consecutive Bachelier options simultaneously to saturate dual AVX2/AVX-512 FMA pipes
                if (oi + 4 <= oEnd &&
                    options[oi].Model == LowRankOptionModel.Bachelier &&
                    options[oi + 1].Model == LowRankOptionModel.Bachelier &&
                    options[oi + 2].Model == LowRankOptionModel.Bachelier &&
                    options[oi + 3].Model == LowRankOptionModel.Bachelier)
                {
                    ref readonly var c0 = ref options[oi];
                    ref readonly var c1 = ref options[oi + 1];
                    ref readonly var c2 = ref options[oi + 2];
                    ref readonly var c3 = ref options[oi + 3];

                    Dot4Options8Paths(
                        ref Unsafe.Add(ref bachLoadRef, c0.LoadingRowOffset),
                        ref Unsafe.Add(ref bachLoadRef, c1.LoadingRowOffset),
                        ref Unsafe.Add(ref bachLoadRef, c2.LoadingRowOffset),
                        ref Unsafe.Add(ref bachLoadRef, c3.LoadingRowOffset),
                        ref zRef, K,
                        ref MemoryMarshal.GetReference(shift0),
                        ref MemoryMarshal.GetReference(shift1),
                        ref MemoryMarshal.GetReference(shift2),
                        ref MemoryMarshal.GetReference(shift3));

                    AccumulateBachelierOption(in c0, shift0, epsArr, lanes, optStacks, ref optCount);
                    AccumulateBachelierOption(in c1, shift1, epsArr, lanes, optStacks, ref optCount);
                    AccumulateBachelierOption(in c2, shift2, epsArr, lanes, optStacks, ref optCount);
                    AccumulateBachelierOption(in c3, shift3, epsArr, lanes, optStacks, ref optCount);
                    oi += 4;
                }
                else if (options[oi].Model == LowRankOptionModel.Bachelier)
                {
                    ref readonly var c0 = ref options[oi];
                    Dot1Option8Paths(
                        ref Unsafe.Add(ref bachLoadRef, c0.LoadingRowOffset),
                        ref zRef, K,
                        ref MemoryMarshal.GetReference(shift0));
                    AccumulateBachelierOption(in c0, shift0, epsArr, lanes, optStacks, ref optCount);
                    oi++;
                }
                else if (oi + 2 <= oEnd && options[oi + 1].Model == LowRankOptionModel.Kirk)
                {
                    // 2 Kirk options = 4 dot products (sink0, src0, sink1, src1) -> saturates 4-option SIMD FMA kernel!
                    ref readonly var c0 = ref options[oi];
                    ref readonly var c1 = ref options[oi + 1];
                    Dot4Options8Paths(
                        ref Unsafe.Add(ref kirkSinkRef, c0.LoadingRowOffset),
                        ref Unsafe.Add(ref kirkSrcRef, c0.LoadingRowOffset),
                        ref Unsafe.Add(ref kirkSinkRef, c1.LoadingRowOffset),
                        ref Unsafe.Add(ref kirkSrcRef, c1.LoadingRowOffset),
                        ref zRef, K,
                        ref MemoryMarshal.GetReference(shift0),
                        ref MemoryMarshal.GetReference(shift1),
                        ref MemoryMarshal.GetReference(shift2),
                        ref MemoryMarshal.GetReference(shift3));
                    AccumulateKirkOption(in c0, shift0, shift1, epsArr, lanes, optStacks, ref optCount);
                    AccumulateKirkOption(in c1, shift2, shift3, epsArr, lanes, optStacks, ref optCount);
                    oi += 2;
                }
                else
                {
                    ref readonly var c0 = ref options[oi];
                    Dot2Options8Paths(
                        ref Unsafe.Add(ref kirkSinkRef, c0.LoadingRowOffset),
                        ref Unsafe.Add(ref kirkSrcRef, c0.LoadingRowOffset),
                        ref zRef, K,
                        ref MemoryMarshal.GetReference(shift0),
                        ref MemoryMarshal.GetReference(shift1));
                    AccumulateKirkOption(in c0, shift0, shift1, epsArr, lanes, optStacks, ref optCount);
                    oi++;
                }
            }

            for (var l = 0; l < lanes; l++)
            {
                var optTotal = FinishLaneStackSoA(optStacks, optCount, l);
                dest[p0 + l] = DeterministicBinary64.RequireFinite(linPnl[l] + optTotal, "book path PnL");
            }
        }

        // 5. Canonical book -> portfolio reduction per path
        Span<double> perBook = stackalloc double[B];
        for (var l = 0; l < lanes; l++)
        {
            var path = p0 + l;
            for (var b = 0; b < B; b++) perBook[b] = bookPathPnls[b][path];
            portfolioPathPnls[path] = DeterministicBinary64.CanonicalSum(perBook);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateBachelierOption(
        in CompiledOption c,
        ReadOnlySpan<double> sysShifts,
        double[]? epsArr,
        int lanes,
        Span<double> optStacks,
        ref ulong optCount)
    {
        var hasIdio = c.SinkIdioSlot >= 0 || c.SrcIdioSlot >= 0;
        if (lanes == PathBlockSize && Avx2.IsSupported)
        {
            try
            {
                ref var shiftRef = ref MemoryMarshal.GetReference(sysShifts);
                var baseVec = Vector256.Create(c.BaseSinkOrSpread);
                var sLo = baseVec + Vector256.LoadUnsafe(ref shiftRef);
                var sHi = baseVec + Vector256.LoadUnsafe(ref shiftRef, 4);
                if (hasIdio)
                {
                    ref var epsRef = ref MemoryMarshal.GetArrayDataReference(epsArr!);
                    var idioSinkLo = c.SinkIdioSlot >= 0
                        ? Vector256.Create(c.SinkIdioVol) * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SinkIdioSlot * PathBlockSize))
                        : Vector256<double>.Zero;
                    var idioSinkHi = c.SinkIdioSlot >= 0
                        ? Vector256.Create(c.SinkIdioVol) * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SinkIdioSlot * PathBlockSize + 4))
                        : Vector256<double>.Zero;
                    var idioSrcLo = c.SrcIdioSlot >= 0
                        ? Vector256.Create(c.SrcIdioVol) * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SrcIdioSlot * PathBlockSize))
                        : Vector256<double>.Zero;
                    var idioSrcHi = c.SrcIdioSlot >= 0
                        ? Vector256.Create(c.SrcIdioVol) * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SrcIdioSlot * PathBlockSize + 4))
                        : Vector256<double>.Zero;
                    var signVec = Vector256.Create(c.Sign);
                    sLo += signVec * (idioSinkLo - idioSrcLo);
                    sHi += signVec * (idioSinkHi - idioSrcHi);
                }
                DeterministicBinary64.BachelierOptionPrice8(c.Right, sLo, sHi, c.Strike, c.VolOrStdDev, c.Discount, out var pLo, out var pHi);
                var qtyVec = Vector256.Create(c.Quantity);
                var bpVec = Vector256.Create(c.BasePrice);
                var pnlLo = qtyVec * (pLo - bpVec);
                var pnlHi = qtyVec * (pHi - bpVec);
                if (Avx.MoveMask(Vector256.Equals(pnlLo - pnlLo, Vector256<double>.Zero)) == 0xF &&
                    Avx.MoveMask(Vector256.Equals(pnlHi - pnlHi, Vector256<double>.Zero)) == 0xF)
                {
                    PushLaneStack8(optStacks, ref optCount, pnlLo, pnlHi);
                    return;
                }
            }
            catch (MarketDataException)
            {
                // Fall through to canonical ascending-lane scalar loop so dual-fault blocks
                // always report the exact lowest-lane failure identically to scalar execution.
            }
        }

        Span<double> lanePnls = stackalloc double[PathBlockSize];
        var sinkBase = c.SinkIdioSlot * PathBlockSize;
        var srcBase = c.SrcIdioSlot * PathBlockSize;
        for (var l = 0; l < lanes; l++)
        {
            var spread = c.BaseSinkOrSpread + sysShifts[l];
            if (hasIdio)
            {
                var idioSink = c.SinkIdioSlot >= 0 ? c.SinkIdioVol * epsArr![sinkBase + l] : 0.0;
                var idioSrc = c.SrcIdioSlot >= 0 ? c.SrcIdioVol * epsArr![srcBase + l] : 0.0;
                spread += c.Sign * (idioSink - idioSrc);
            }
            var simPrice = DeterministicBinary64.BachelierOptionPricePrecomputed(
                c.Right, spread, c.Strike, c.VolOrStdDev, c.Discount);
            lanePnls[l] = DeterministicBinary64.RequireFinite(c.Quantity * (simPrice - c.BasePrice), "Bachelier option path PnL");
        }
        PushLaneStackScalarSoA(optStacks, ref optCount, lanePnls, lanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateKirkOption(
        in CompiledOption c,
        ReadOnlySpan<double> sinkShifts,
        ReadOnlySpan<double> srcShifts,
        double[]? epsArr,
        int lanes,
        Span<double> optStacks,
        ref ulong optCount)
    {
        if (lanes == PathBlockSize && Avx2.IsSupported)
        {
            try
            {
                ref var sinkRef = ref MemoryMarshal.GetReference(sinkShifts);
                ref var srcRef = ref MemoryMarshal.GetReference(srcShifts);
                var baseLong = Vector256.Create(c.BaseSinkOrSpread);
                var baseShort = Vector256.Create(c.BaseSource);
                var longLo = baseLong + Vector256.LoadUnsafe(ref sinkRef);
                var longHi = baseLong + Vector256.LoadUnsafe(ref sinkRef, 4);
                var shortLo = baseShort + Vector256.LoadUnsafe(ref srcRef);
                var shortHi = baseShort + Vector256.LoadUnsafe(ref srcRef, 4);
                if (c.SinkIdioSlot >= 0)
                {
                    ref var epsRef = ref MemoryMarshal.GetArrayDataReference(epsArr!);
                    var volVec = Vector256.Create(c.SinkIdioVol);
                    longLo += volVec * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SinkIdioSlot * PathBlockSize));
                    longHi += volVec * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SinkIdioSlot * PathBlockSize + 4));
                }
                if (c.SrcIdioSlot >= 0)
                {
                    ref var epsRef = ref MemoryMarshal.GetArrayDataReference(epsArr!);
                    var volVec = Vector256.Create(c.SrcIdioVol);
                    shortLo += volVec * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SrcIdioSlot * PathBlockSize));
                    shortHi += volVec * Vector256.LoadUnsafe(ref epsRef, (nuint)(c.SrcIdioSlot * PathBlockSize + 4));
                }
                DeterministicBinary64.KirkSpreadCallPrice8(
                    longLo, longHi, shortLo, shortHi, c.Strike, c.VolOrStdDev, c.ShortVol, c.Correlation, c.Years, c.Discount,
                    out var pLo, out var pHi);
                var qtyVec = Vector256.Create(c.Quantity);
                var bpVec = Vector256.Create(c.BasePrice);
                var pnlLo = qtyVec * (pLo - bpVec);
                var pnlHi = qtyVec * (pHi - bpVec);
                if (Avx.MoveMask(Vector256.Equals(pnlLo - pnlLo, Vector256<double>.Zero)) == 0xF &&
                    Avx.MoveMask(Vector256.Equals(pnlHi - pnlHi, Vector256<double>.Zero)) == 0xF)
                {
                    PushLaneStack8(optStacks, ref optCount, pnlLo, pnlHi);
                    return;
                }
            }
            catch (MarketDataException)
            {
                // Fall through to canonical ascending-lane scalar loop for exact lowest-lane precedence.
            }
        }

        Span<double> lanePnls = stackalloc double[PathBlockSize];
        var sinkBase = c.SinkIdioSlot * PathBlockSize;
        var srcBase = c.SrcIdioSlot * PathBlockSize;
        for (var l = 0; l < lanes; l++)
        {
            var longP = c.BaseSinkOrSpread + sinkShifts[l];
            var shortP = c.BaseSource + srcShifts[l];
            if (c.SinkIdioSlot >= 0) longP += c.SinkIdioVol * epsArr![sinkBase + l];
            if (c.SrcIdioSlot >= 0) shortP += c.SrcIdioVol * epsArr![srcBase + l];
            var simPrice = DeterministicBinary64.KirkSpreadCallPrice(
                longP, shortP, c.Strike, c.VolOrStdDev, c.ShortVol, c.Correlation, c.Years, c.Discount);
            lanePnls[l] = DeterministicBinary64.RequireFinite(c.Quantity * (simPrice - c.BasePrice), "Kirk option path PnL");
        }
        PushLaneStackScalarSoA(optStacks, ref optCount, lanePnls, lanes);
    }

    // Exact IEEE-754 single-rounding FMA 1-row x 8-path dot product: out[l] = sum_{k=0..K-1} fma(row[k], Z[k,l], acc[l]).
    // Bit-identical across AVX-512, AVX2+FMA, ARM64 AdvSimd, and scalar Math.FusedMultiplyAdd.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot1Option8Paths(ref double l0, ref double z, int K, ref double o0)
    {
        if (Avx512F.IsSupported)
        {
            var a0 = Vector512<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zv = Vector512.LoadUnsafe(ref z, (nuint)(k << 3));
                a0 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l0, k)), zv, a0);
            }
            a0.StoreUnsafe(ref o0);
            return;
        }
        if (Fma.IsSupported && Avx2.IsSupported)
        {
            var a0Lo = Vector256<double>.Zero;
            var a0Hi = Vector256<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zOff = (nuint)(k << 3);
                var zLo = Vector256.LoadUnsafe(ref z, zOff);
                var zHi = Vector256.LoadUnsafe(ref z, zOff + 4);
                var v0 = Vector256.Create(Unsafe.Add(ref l0, k));
                a0Lo = Fma.MultiplyAdd(v0, zLo, a0Lo);
                a0Hi = Fma.MultiplyAdd(v0, zHi, a0Hi);
            }
            a0Lo.StoreUnsafe(ref o0);
            a0Hi.StoreUnsafe(ref o0, 4);
            return;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            var a0 = Vector128<double>.Zero;
            var a1 = Vector128<double>.Zero;
            var a2 = Vector128<double>.Zero;
            var a3 = Vector128<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zOff = (nuint)(k << 3);
                var v = Vector128.Create(Unsafe.Add(ref l0, k));
                a0 = AdvSimd.Arm64.FusedMultiplyAdd(a0, v, Vector128.LoadUnsafe(ref z, zOff));
                a1 = AdvSimd.Arm64.FusedMultiplyAdd(a1, v, Vector128.LoadUnsafe(ref z, zOff + 2));
                a2 = AdvSimd.Arm64.FusedMultiplyAdd(a2, v, Vector128.LoadUnsafe(ref z, zOff + 4));
                a3 = AdvSimd.Arm64.FusedMultiplyAdd(a3, v, Vector128.LoadUnsafe(ref z, zOff + 6));
            }
            a0.StoreUnsafe(ref o0);
            a1.StoreUnsafe(ref o0, 2);
            a2.StoreUnsafe(ref o0, 4);
            a3.StoreUnsafe(ref o0, 6);
            return;
        }
        for (var l = 0; l < PathBlockSize; l++) Unsafe.Add(ref o0, l) = 0.0;
        for (var k = 0; k < K; k++)
        {
            var w = Unsafe.Add(ref l0, k);
            var zBase = k << 3;
            for (var l = 0; l < PathBlockSize; l++)
                Unsafe.Add(ref o0, l) = Math.FusedMultiplyAdd(w, Unsafe.Add(ref z, zBase + l), Unsafe.Add(ref o0, l));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot2Options8Paths(ref double l0, ref double l1, ref double z, int K, ref double o0, ref double o1)
    {
        if (Avx512F.IsSupported)
        {
            var a0 = Vector512<double>.Zero;
            var a1 = Vector512<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zv = Vector512.LoadUnsafe(ref z, (nuint)(k << 3));
                a0 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l0, k)), zv, a0);
                a1 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l1, k)), zv, a1);
            }
            a0.StoreUnsafe(ref o0);
            a1.StoreUnsafe(ref o1);
            return;
        }
        if (Fma.IsSupported && Avx2.IsSupported)
        {
            var a0Lo = Vector256<double>.Zero;
            var a0Hi = Vector256<double>.Zero;
            var a1Lo = Vector256<double>.Zero;
            var a1Hi = Vector256<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zOff = (nuint)(k << 3);
                var zLo = Vector256.LoadUnsafe(ref z, zOff);
                var zHi = Vector256.LoadUnsafe(ref z, zOff + 4);
                var v0 = Vector256.Create(Unsafe.Add(ref l0, k));
                var v1 = Vector256.Create(Unsafe.Add(ref l1, k));
                a0Lo = Fma.MultiplyAdd(v0, zLo, a0Lo);
                a0Hi = Fma.MultiplyAdd(v0, zHi, a0Hi);
                a1Lo = Fma.MultiplyAdd(v1, zLo, a1Lo);
                a1Hi = Fma.MultiplyAdd(v1, zHi, a1Hi);
            }
            a0Lo.StoreUnsafe(ref o0);
            a0Hi.StoreUnsafe(ref o0, 4);
            a1Lo.StoreUnsafe(ref o1);
            a1Hi.StoreUnsafe(ref o1, 4);
            return;
        }
        Dot1Option8Paths(ref l0, ref z, K, ref o0);
        Dot1Option8Paths(ref l1, ref z, K, ref o1);
    }

    // 4-option x 8-path SIMD FMA kernel: 8 independent YMM (or 4 ZMM) accumulator chains saturate
    // dual FMA execution ports while preserving exact k=0..K-1 IEEE-754 single-rounding order.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot4Options8Paths(
        ref double l0, ref double l1, ref double l2, ref double l3,
        ref double z, int K,
        ref double o0, ref double o1, ref double o2, ref double o3)
    {
        if (Avx512F.IsSupported)
        {
            var a0 = Vector512<double>.Zero;
            var a1 = Vector512<double>.Zero;
            var a2 = Vector512<double>.Zero;
            var a3 = Vector512<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zv = Vector512.LoadUnsafe(ref z, (nuint)(k << 3));
                a0 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l0, k)), zv, a0);
                a1 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l1, k)), zv, a1);
                a2 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l2, k)), zv, a2);
                a3 = Avx512F.FusedMultiplyAdd(Vector512.Create(Unsafe.Add(ref l3, k)), zv, a3);
            }
            a0.StoreUnsafe(ref o0);
            a1.StoreUnsafe(ref o1);
            a2.StoreUnsafe(ref o2);
            a3.StoreUnsafe(ref o3);
            return;
        }
        if (Fma.IsSupported && Avx2.IsSupported)
        {
            var a0Lo = Vector256<double>.Zero;
            var a0Hi = Vector256<double>.Zero;
            var a1Lo = Vector256<double>.Zero;
            var a1Hi = Vector256<double>.Zero;
            var a2Lo = Vector256<double>.Zero;
            var a2Hi = Vector256<double>.Zero;
            var a3Lo = Vector256<double>.Zero;
            var a3Hi = Vector256<double>.Zero;
            for (var k = 0; k < K; k++)
            {
                var zOff = (nuint)(k << 3);
                var zLo = Vector256.LoadUnsafe(ref z, zOff);
                var zHi = Vector256.LoadUnsafe(ref z, zOff + 4);
                var v0 = Vector256.Create(Unsafe.Add(ref l0, k));
                var v1 = Vector256.Create(Unsafe.Add(ref l1, k));
                var v2 = Vector256.Create(Unsafe.Add(ref l2, k));
                var v3 = Vector256.Create(Unsafe.Add(ref l3, k));
                a0Lo = Fma.MultiplyAdd(v0, zLo, a0Lo);
                a0Hi = Fma.MultiplyAdd(v0, zHi, a0Hi);
                a1Lo = Fma.MultiplyAdd(v1, zLo, a1Lo);
                a1Hi = Fma.MultiplyAdd(v1, zHi, a1Hi);
                a2Lo = Fma.MultiplyAdd(v2, zLo, a2Lo);
                a2Hi = Fma.MultiplyAdd(v2, zHi, a2Hi);
                a3Lo = Fma.MultiplyAdd(v3, zLo, a3Lo);
                a3Hi = Fma.MultiplyAdd(v3, zHi, a3Hi);
            }
            a0Lo.StoreUnsafe(ref o0);
            a0Hi.StoreUnsafe(ref o0, 4);
            a1Lo.StoreUnsafe(ref o1);
            a1Hi.StoreUnsafe(ref o1, 4);
            a2Lo.StoreUnsafe(ref o2);
            a2Hi.StoreUnsafe(ref o2, 4);
            a3Lo.StoreUnsafe(ref o3);
            a3Hi.StoreUnsafe(ref o3, 4);
            return;
        }
        Dot1Option8Paths(ref l0, ref z, K, ref o0);
        Dot1Option8Paths(ref l1, ref z, K, ref o1);
        Dot1Option8Paths(ref l2, ref z, K, ref o2);
        Dot1Option8Paths(ref l3, ref z, K, ref o3);
    }

    // Inline streaming SoA binary-counter pairwise tree reduction over 8 path lanes simultaneously,
    // bit-for-bit identical to DeterministicBinary64.CanonicalSum on every lane.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushLaneStack8(Span<double> stacks, ref ulong count, Vector256<double> lo, Vector256<double> hi)
    {
        ref var stackRef = ref MemoryMarshal.GetReference(stacks);
        var c = count;
        var bit = 0;
        while ((c & 1UL) != 0)
        {
            var off = (nuint)(bit << 3);
            lo = Vector256.LoadUnsafe(ref stackRef, off) + lo;
            hi = Vector256.LoadUnsafe(ref stackRef, off + 4) + hi;
            c >>= 1;
            bit++;
        }
        var dstOff = (nuint)(bit << 3);
        lo.StoreUnsafe(ref stackRef, dstOff);
        hi.StoreUnsafe(ref stackRef, dstOff + 4);
        count++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushLaneStackScalarSoA(Span<double> stacks, ref ulong count, ReadOnlySpan<double> values, int lanes)
    {
        var c = count;
        var bit = 0;
        Span<double> acc = stackalloc double[PathBlockSize];
        for (var l = 0; l < lanes; l++) acc[l] = values[l];
        while ((c & 1UL) != 0)
        {
            var baseOff = bit << 3;
            for (var l = 0; l < lanes; l++) acc[l] = stacks[baseOff + l] + acc[l];
            c >>= 1;
            bit++;
        }
        var dstBase = bit << 3;
        for (var l = 0; l < lanes; l++) stacks[dstBase + l] = acc[l];
        count++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FinishLaneStackSoA(ReadOnlySpan<double> stacks, ulong count, int lane)
    {
        if (count == 0) return 0.0;
        var lowBit = BitOperations.TrailingZeroCount(count);
        var total = stacks[(lowBit << 3) + lane];
        var remaining = count & ~(1UL << lowBit);
        while (remaining != 0)
        {
            var bit = BitOperations.TrailingZeroCount(remaining);
            total = stacks[(bit << 3) + lane] + total;
            remaining &= remaining - 1;
        }
        return total;
    }

    private readonly struct CanonicalStackBank
    {
        private readonly double[]? stacks;
        private readonly ulong[]? counts;
        private readonly int channels;
        private readonly int maxDepth;

        public CanonicalStackBank(int channels, int maxDepth = 32)
        {
            this.channels = channels;
            this.maxDepth = maxDepth;
            stacks = channels > 0 ? new double[checked(channels * maxDepth)] : null;
            counts = channels > 0 ? new ulong[channels] : null;
        }

        public void Reset()
        {
            if (counts is not null) Array.Clear(counts);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(int channel, double value)
        {
            var baseIdx = channel * maxDepth;
            var acc = value;
            var c = counts![channel];
            var bit = 0;
            while ((c & 1UL) != 0)
            {
                acc = stacks![baseIdx + bit] + acc;
                c >>= 1;
                bit++;
            }
            stacks![baseIdx + bit] = acc;
            counts[channel]++;
        }

        public double[] FinishAll()
        {
            var result = new double[channels];
            for (var ch = 0; ch < channels; ch++)
            {
                var count = counts![ch];
                if (count == 0) continue;
                var baseIdx = ch * maxDepth;
                var lowBit = BitOperations.TrailingZeroCount(count);
                var total = stacks![baseIdx + lowBit];
                var remaining = count & ~(1UL << lowBit);
                while (remaining != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(remaining);
                    total = stacks[baseIdx + bit] + total;
                    remaining &= remaining - 1;
                }
                result[ch] = DeterministicBinary64.RequireFinite(total, "canonical bank sum");
            }
            return result;
        }
    }

    private static (LowRankBookMcResult Result, double[] VarWeights, double[] EsWeights) ReducePortfolioSeries(
        Guid bookId,
        double baseOptionPv,
        double[] pnls,
        double confidence,
        int maxDeg,
        bool retainPaths,
        CancellationToken ct)
    {
        var n = pnls.Length;
        var (mean, std, minPnl, maxPnl, varVal, esVal, varWeights, esWeights) =
            ComputeRiskStatistics(pnls, confidence, maxDeg, computeWeights: true, ct);
        var retained = retainPaths ? ImmutableCollectionsMarshal.AsImmutableArray(pnls) : ImmutableArray<double>.Empty;
        var result = new LowRankBookMcResult(
            bookId, baseOptionPv, mean, std, varVal, esVal, varVal, esVal, minPnl, maxPnl, retained);
        return (result, varWeights!, esWeights!);
    }

    private static LowRankBookMcResult ReduceBookSeries(
        Guid bookId,
        double baseOptionPv,
        double[] pnls,
        double confidence,
        double[] portfolioVarWeights,
        double[] portfolioEsWeights,
        int maxDeg,
        bool retainPaths,
        CancellationToken ct)
    {
        var n = pnls.Length;
        var (mean, std, minPnl, maxPnl, varVal, esVal, _, _) =
            ComputeRiskStatistics(pnls, confidence, maxDeg, computeWeights: false, ct);

        // Component VaR & ES via canonical path-order reduction (bit-identical across thread counts)
        var compVarTerms = new double[n];
        var compEsTerms = new double[n];
        for (var i = 0; i < n; i++)
        {
            var loss = pnls[i] == 0.0 ? 0.0 : -pnls[i];
            compVarTerms[i] = portfolioVarWeights[i] == 0.0 ? 0.0 : loss * portfolioVarWeights[i];
            compEsTerms[i] = portfolioEsWeights[i] == 0.0 ? 0.0 : loss * portfolioEsWeights[i];
        }
        var compVar = NormalizeZero(DeterministicBinary64.CanonicalSumParallel(compVarTerms, maxDeg, ct));
        var compEs = NormalizeZero(DeterministicBinary64.CanonicalSumParallel(compEsTerms, maxDeg, ct));
        var retained = retainPaths ? ImmutableCollectionsMarshal.AsImmutableArray(pnls) : ImmutableArray<double>.Empty;

        return new LowRankBookMcResult(
            bookId, baseOptionPv, mean, std, varVal, esVal, compVar, compEs, minPnl, maxPnl, retained);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double NormalizeZero(double value) => value == 0.0 ? 0.0 : value;

    private static (
        double Mean,
        double StdDev,
        double MinPnl,
        double MaxPnl,
        double ValueAtRisk,
        double ExpectedShortfall,
        double[]? VarWeights,
        double[]? EsWeights) ComputeRiskStatistics(
        double[] pnls,
        double confidence,
        int maxDeg,
        bool computeWeights,
        CancellationToken ct)
    {
        var n = pnls.Length;
        var mean = NormalizeZero(DeterministicBinary64.CanonicalSumParallel(pnls, maxDeg, ct) / n);

        var sortedLosses = new double[n];
        var minPnl = pnls[0];
        var maxPnl = pnls[0];
        var maxAbsDev = 0.0;
        for (var i = 0; i < n; i++)
        {
            var v = pnls[i];
            if (v < minPnl) minPnl = v;
            if (v > maxPnl) maxPnl = v;
            var absDev = Math.Abs(v - mean);
            if (absDev > maxAbsDev) maxAbsDev = absDev;
            sortedLosses[i] = v == 0.0 ? 0.0 : -v;
        }

        // Scale-safe sample standard deviation: scaling deviations by maxAbsDev prevents
        // spurious d*d overflow (> 1e154) or underflow (< 1e-154) while preserving canonical order.
        double stdDev;
        if (maxAbsDev == 0.0)
        {
            stdDev = 0.0;
        }
        else
        {
            var sqDevs = new double[n];
            for (var i = 0; i < n; i++)
            {
                var scaled = (pnls[i] - mean) / maxAbsDev;
                sqDevs[i] = scaled * scaled;
            }
            var scaledVar = DeterministicBinary64.CanonicalSumParallel(sqDevs, maxDeg, ct) / (n - 1);
            stdDev = NormalizeZero(DeterministicBinary64.RequireFinite(
                maxAbsDev * Math.Sqrt(Math.Max(0.0, scaledVar)), "StdDevPnL"));
        }

        Array.Sort(sortedLosses);
        var rank = Math.Clamp((int)Math.Ceiling((decimal)confidence * n), 1, n);
        var varVal = NormalizeZero(sortedLosses[rank - 1]);
        var tailMass = (double)((decimal)n * (1m - (decimal)confidence));
        if (tailMass <= 0.0) tailMass = n * (1.0 - confidence);

        var above = 0;
        var ties = 0;
        for (var i = 0; i < n; i++)
        {
            var loss = sortedLosses[i];
            if (loss > varVal) above++;
            else if (loss == varVal) ties++;
        }
        var remaining = Math.Clamp(tailMass - above, 0.0, ties);
        var tieVarWeight = 1.0 / ties;
        var aboveEsWeight = 1.0 / tailMass;
        var tieEsWeight = (remaining / ties) / tailMass;

        double[]? varWeights = computeWeights ? new double[n] : null;
        double[]? esWeights = computeWeights ? new double[n] : null;
        var esTerms = new double[n];
        for (var i = 0; i < n; i++)
        {
            var loss = pnls[i] == 0.0 ? 0.0 : -pnls[i];
            double esW;
            if (loss > varVal)
            {
                esW = aboveEsWeight;
            }
            else if (loss == varVal)
            {
                esW = tieEsWeight;
                if (varWeights is not null) varWeights[i] = tieVarWeight;
            }
            else
            {
                esW = 0.0;
            }
            if (esWeights is not null) esWeights[i] = esW;
            esTerms[i] = esW == 0.0 ? 0.0 : loss * esW;
        }

        var esVal = NormalizeZero(DeterministicBinary64.CanonicalSumParallel(esTerms, maxDeg, ct));
        return (mean, stdDev, NormalizeZero(minPnl), NormalizeZero(maxPnl), varVal, esVal, varWeights, esWeights);
    }
}
