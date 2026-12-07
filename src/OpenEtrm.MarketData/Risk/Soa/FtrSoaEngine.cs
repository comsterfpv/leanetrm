using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using OpenEtrm.MarketData.Options;

namespace OpenEtrm.MarketData.Risk.Soa;

/// <summary>
/// Deterministic work counters reported by <see cref="FtrSoaEngine"/> (Proposal P48D §5).
/// </summary>
public readonly record struct SoaWorkCounters(
    long CurveEvals,
    long SideEvals,
    long UnitEvals,
    long SkippedCancellations)
{
    public static SoaWorkCounters operator +(SoaWorkCounters a, SoaWorkCounters b) => new(
        a.CurveEvals + b.CurveEvals,
        a.SideEvals + b.SideEvals,
        a.UnitEvals + b.UnitEvals,
        a.SkippedCancellations + b.SkippedCancellations);
}

/// <summary>
/// Explicit finite-difference diagnostic attached to an evaluated <c>(factor, book)</c> pair.
/// When <paramref name="IsOptionOnlySubBook"/> is <c>true</c>, <paramref name="Diagnostic"/> reflects
/// finite differences over the nonlinear option sub-book only (linear legs were evaluated analytically
/// via the sparse incidence adjoint accelerator).
/// </summary>
public sealed record SoaFactorBookDiagnostic(
    int FactorSlot,
    int PointIndex,
    int BookIndex,
    Guid BookId,
    FiniteDifferenceDiagnostic Diagnostic,
    bool IsOptionOnlySubBook = false);

/// <summary>
/// Deterministic base present-value output from <see cref="FtrSoaEngine.EvaluateBase"/>.
/// </summary>
public sealed record FtrSoaBaseValuationResult(
    ImmutableArray<Guid> BookIds,
    ImmutableArray<double> BookBasePv,
    DeterministicBinary64Receipt Receipt,
    SoaWorkCounters Work);

/// <summary>
/// Deterministic sensitivity ladder output from <see cref="FtrSoaEngine"/> stored in compact
/// sparse CSR layout by factor slot (with dense materialization helpers).
/// </summary>
public sealed class FtrSoaLadderResult
{
    private readonly int[] factorEntryOffsets;
    private readonly int[] entryBookIndices;
    private readonly double[] entryDeltas;
    private readonly double[] entryGammas;

    internal FtrSoaLadderResult(
        ImmutableArray<Guid> bookIds,
        ImmutableArray<double> bookBasePv,
        ImmutableArray<int> shockedPoints,
        double bumpSize,
        bool usedLinearAccelerator,
        bool cancellationSkippingEnabled,
        DeterministicBinary64Receipt receipt,
        SoaWorkCounters work,
        int cancellationWarningCount,
        ImmutableArray<SoaFactorBookDiagnostic> diagnostics,
        int[] factorEntryOffsets,
        int[] entryBookIndices,
        double[] entryDeltas,
        double[] entryGammas)
    {
        BookIds = bookIds;
        BookBasePv = bookBasePv;
        ShockedPoints = shockedPoints;
        BumpSize = bumpSize;
        UsedLinearAccelerator = usedLinearAccelerator;
        CancellationSkippingEnabled = cancellationSkippingEnabled;
        Receipt = receipt;
        Work = work;
        CancellationWarningCount = cancellationWarningCount;
        Diagnostics = diagnostics;
        this.factorEntryOffsets = factorEntryOffsets;
        this.entryBookIndices = entryBookIndices;
        this.entryDeltas = entryDeltas;
        this.entryGammas = entryGammas;
    }

    public ImmutableArray<Guid> BookIds { get; }
    public ImmutableArray<double> BookBasePv { get; }
    public ImmutableArray<int> ShockedPoints { get; }
    public double BumpSize { get; }
    public bool UsedLinearAccelerator { get; }
    public bool CancellationSkippingEnabled { get; }
    public DeterministicBinary64Receipt Receipt { get; }
    public SoaWorkCounters Work { get; }
    public int CancellationWarningCount { get; }
    public ImmutableArray<SoaFactorBookDiagnostic> Diagnostics { get; }

    public ReadOnlySpan<int> FactorEntryOffsets => factorEntryOffsets;
    public ReadOnlySpan<int> EntryBookIndices => entryBookIndices;
    public ReadOnlySpan<double> EntryDeltas => entryDeltas;
    public ReadOnlySpan<double> EntryGammas => entryGammas;
    public int NonZeroEntryCount => entryBookIndices.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindEntryIndex(int factorSlot, int bookIndex)
    {
        if ((uint)factorSlot >= (uint)ShockedPoints.Length)
            throw new ArgumentOutOfRangeException(nameof(factorSlot));
        if ((uint)bookIndex >= (uint)BookIds.Length)
            throw new ArgumentOutOfRangeException(nameof(bookIndex));

        int lo = factorEntryOffsets[factorSlot];
        int hi = factorEntryOffsets[factorSlot + 1] - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int midBook = entryBookIndices[mid];
            if (midBook == bookIndex) return mid;
            if (midBook < bookIndex) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    public double GetDelta(int factorSlot, int bookIndex)
    {
        int idx = FindEntryIndex(factorSlot, bookIndex);
        return idx >= 0 ? entryDeltas[idx] : 0.0;
    }

    public double GetGamma(int factorSlot, int bookIndex)
    {
        int idx = FindEntryIndex(factorSlot, bookIndex);
        return idx >= 0 ? entryGammas[idx] : 0.0;
    }

    public SoaFactorBookDiagnostic? TryGetDiagnosticEntry(int factorSlot, int bookIndex)
    {
        if ((uint)factorSlot >= (uint)ShockedPoints.Length)
            throw new ArgumentOutOfRangeException(nameof(factorSlot));
        if ((uint)bookIndex >= (uint)BookIds.Length)
            throw new ArgumentOutOfRangeException(nameof(bookIndex));

        // Diagnostics are ordered by (FactorSlot, BookIndex) ascending.
        int lo = 0;
        int hi = Diagnostics.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var d = Diagnostics[mid];
            int cmp = d.FactorSlot != factorSlot ? d.FactorSlot.CompareTo(factorSlot) : d.BookIndex.CompareTo(bookIndex);
            if (cmp == 0) return d;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return null;
    }

    public FiniteDifferenceDiagnostic? TryGetDiagnostic(int factorSlot, int bookIndex) =>
        TryGetDiagnosticEntry(factorSlot, bookIndex)?.Diagnostic;

    public double[] ToDenseDeltas()
    {
        int fCount = ShockedPoints.Length;
        int bCount = BookIds.Length;
        var dense = new double[checked(fCount * bCount)];
        for (int f = 0; f < fCount; f++)
        {
            int rowBase = f * bCount;
            int start = factorEntryOffsets[f];
            int end = factorEntryOffsets[f + 1];
            for (int e = start; e < end; e++)
                dense[rowBase + entryBookIndices[e]] = entryDeltas[e];
        }
        return dense;
    }

    public double[] ToDenseGammas()
    {
        int fCount = ShockedPoints.Length;
        int bCount = BookIds.Length;
        var dense = new double[checked(fCount * bCount)];
        for (int f = 0; f < fCount; f++)
        {
            int rowBase = f * bCount;
            int start = factorEntryOffsets[f];
            int end = factorEntryOffsets[f + 1];
            for (int e = start; e < end; e++)
                dense[rowBase + entryBookIndices[e]] = entryGammas[e];
        }
        return dense;
    }
}

/// <summary>
/// Verification report comparing <see cref="FtrSoaEngine.CalculateLinearAcceleratedLadder"/>
/// against generic black-box repricing (<see cref="FtrSoaEngine.CalculateBlackBoxLadder"/>).
/// </summary>
public sealed record SoaAcceleratorVerificationReport(
    bool Passed,
    int FactorsCompared,
    long BookFactorPairsCompared,
    double MaxBasePvDiff,
    double MaxAbsDeltaDiff,
    double MaxRelDeltaDiff,
    double MaxAbsGammaDiff,
    double MaxRelGammaDiff,
    string? FailureDetail);

/// <summary>
/// Stateless Proposal P48D Structure-of-Arrays FTR compute kernel under explicit
/// <see cref="DeterministicBinary64.PolicyId"/> (<c>deterministic_binary64_v1</c>).
/// Implements:
/// <list type="bullet">
///   <item>Canonical parallel base PV evaluation (<see cref="EvaluateBase"/>).</item>
///   <item>Generic black-box sparse CSR finite-difference ladder with qualified zero-shift cancellation skipping (<see cref="CalculateBlackBoxLadder"/>).</item>
///   <item>Qualified sparse linear incidence + reverse-topological DAG adjoint accelerator (<see cref="CalculateLinearAcceleratedLadder"/>) with built-in black-box verification (<see cref="VerifyAcceleratorAgainstBlackBox"/>).</item>
/// </list>
/// </summary>
public static class FtrSoaEngine
{
    private const double InvLn10 = 0.43429448190325182765112891891661;
    private const int BaseLegChunkSize = 1024;
    private const int ShockChunkSize = 128;

    private readonly record struct BookSensitivityEntry(int BookIndex, double Delta, double Gamma);

    private struct ShockSlotOutput
    {
        public int EntryCount;
        public BookSensitivityEntry FirstEntry;
        public BookSensitivityEntry[]? Entries;
        public SoaFactorBookDiagnostic[]? Diagnostics;
        public int WarningCount;
        public SoaWorkCounters Work;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly BookSensitivityEntry GetEntry(int index) =>
            Entries is not null ? Entries[index] : FirstEntry;
    }

    private sealed class BlackBoxWorkerScratch
    {
        public readonly CurveDagShockScratch DagScratch;
        public readonly int[] PointEpoch;
        public readonly double[] PointDelta;
        public readonly int[] LegEpoch;
        public int CurrentPointEpoch;
        public int CurrentLegEpoch;
        public int[] CandidateLegs;
        public double[] UpDeltas;
        public double[] DownDeltas;
        public BookSensitivityEntry[] BookEntries;
        public SoaFactorBookDiagnostic[]? BookDiagnostics;

        public BlackBoxWorkerScratch(int pointCount, int legCount, int bookCount, bool captureDiagnostics)
        {
            DagScratch = new CurveDagShockScratch(256);
            PointEpoch = new int[pointCount];
            PointDelta = new double[pointCount];
            LegEpoch = new int[legCount];
            CandidateLegs = new int[Math.Min(Math.Max(64, legCount), 1024)];
            UpDeltas = new double[256];
            DownDeltas = new double[256];
            BookEntries = new BookSensitivityEntry[Math.Max(1, bookCount)];
            BookDiagnostics = captureDiagnostics ? new SoaFactorBookDiagnostic[Math.Max(1, bookCount)] : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int NextPointEpoch()
        {
            if (CurrentPointEpoch == int.MaxValue)
            {
                Array.Clear(PointEpoch);
                CurrentPointEpoch = 1;
            }
            else
            {
                CurrentPointEpoch++;
            }
            return CurrentPointEpoch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int NextLegEpoch()
        {
            if (CurrentLegEpoch == int.MaxValue)
            {
                Array.Clear(LegEpoch);
                CurrentLegEpoch = 1;
            }
            else
            {
                CurrentLegEpoch++;
            }
            return CurrentLegEpoch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureCandidateCapacity(int required)
        {
            if (required <= CandidateLegs.Length) return;
            int next = CandidateLegs.Length;
            while (next < required) next = checked(next * 2);
            Array.Resize(ref CandidateLegs, next);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureDeltaCapacity(int required)
        {
            if (required <= UpDeltas.Length) return;
            int next = UpDeltas.Length;
            while (next < required) next = checked(next * 2);
            Array.Resize(ref UpDeltas, next);
            Array.Resize(ref DownDeltas, next);
        }
    }

    private readonly record struct IncidenceTerm(int Point, int LegIdx, double Coeff);
    private readonly record struct ActiveEdge(int ParentRank, int ParentPoint, int ChildPoint);
    private readonly record struct SparseLinearPointDelta(int PointIndex, double Delta);

    private sealed class AdjointWorkerScratch
    {
        public readonly int[] ActiveEpoch;
        public readonly double[] Values;
        public int CurrentEpoch;
        public double[] TermBuffer = new double[64];
        public readonly List<IncidenceTerm> Terms = new(4096);
        public readonly List<SparseLinearPointDelta> Touched = new(4096);
        public readonly List<int> ActivePoints = new(4096);
        public readonly List<ActiveEdge> Edges = new(4096);
        public readonly List<SparseLinearPointDelta> Results = new(4096);

        public AdjointWorkerScratch(int pointCount)
        {
            ActiveEpoch = new int[pointCount];
            Values = new double[pointCount];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int NextEpoch()
        {
            if (CurrentEpoch == int.MaxValue)
            {
                Array.Clear(ActiveEpoch);
                CurrentEpoch = 1;
            }
            else
            {
                CurrentEpoch++;
            }
            return CurrentEpoch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureTermCapacity(int required)
        {
            if (required <= TermBuffer.Length) return;
            int next = TermBuffer.Length;
            while (next < required) next = checked(next * 2);
            Array.Resize(ref TermBuffer, next);
        }
    }

    public static FtrSoaBaseValuationResult EvaluateBase(
        MarketSlabView market,
        PortfolioSoa portfolio,
        string numericalPolicy,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellation = default)
    {
        var receipt = ValidateCommonInputs(market, portfolio, numericalPolicy, maxDegreeOfParallelism, cancellation);
        var (_, bookBasePv, baseWork) = EvaluateBaseInternal(market, portfolio, maxDegreeOfParallelism, cancellation, computeOptionBookBase: false, out _);
        return new FtrSoaBaseValuationResult(
            portfolio.BookIds,
            ImmutableCollectionsMarshal.AsImmutableArray(bookBasePv),
            receipt,
            baseWork);
    }

    public static FtrSoaLadderResult CalculateBlackBoxLadder(
        MarketSlabView market,
        PortfolioSoa portfolio,
        ReadOnlySpan<int> shockedPoints,
        double bumpSize,
        string numericalPolicy,
        bool enableCancellationSkipping = true,
        int maxDegreeOfParallelism = 1,
        bool captureDiagnostics = true,
        CancellationToken cancellation = default)
    {
        var receipt = ValidateCommonInputs(market, portfolio, numericalPolicy, maxDegreeOfParallelism, cancellation);
        var shocks = ValidateShockInputs(market, shockedPoints, bumpSize);

        var (legBasePvs, bookBasePv, baseWork) = EvaluateBaseInternal(market, portfolio, maxDegreeOfParallelism, cancellation, computeOptionBookBase: false, out _);
        if (shocks.Length == 0 || portfolio.LegCount == 0)
        {
            return BuildEmptyLadder(portfolio, bookBasePv, shocks, bumpSize, usedLinearAccelerator: false, enableCancellationSkipping, receipt, baseWork);
        }

        var slotOutputs = new ShockSlotOutput[shocks.Length];
        int shockChunk = shocks.Length > 256 ? ShockChunkSize : 1;
        RunParallelChunksWithScratch(
            shocks.Length,
            shockChunk,
            maxDegreeOfParallelism,
            cancellation,
            () => new BlackBoxWorkerScratch(market.PointCount, portfolio.LegCount, portfolio.BookCount, captureDiagnostics),
            (slot, scratch) =>
            {
                slotOutputs[slot] = EvaluateBlackBoxShock(
                    slot,
                    shocks[slot],
                    bumpSize,
                    market,
                    portfolio,
                    portfolio.PointLegOffsetsArray,
                    portfolio.PointLegsArray,
                    legBasePvs,
                    bookBasePv,
                    enableCancellationSkipping,
                    captureDiagnostics,
                    isOptionOnlySubBook: false,
                    scratch);
            });

        return AssembleBlackBoxLadder(
            portfolio,
            bookBasePv,
            shocks,
            bumpSize,
            usedLinearAccelerator: false,
            enableCancellationSkipping,
            receipt,
            baseWork,
            slotOutputs,
            captureDiagnostics);
    }

    /// <summary>
    /// Evaluates the full grid sensitivity ladder across all <c>PointCount</c> curve points using the
    /// qualified sparse linear incidence + reverse-topological DAG adjoint accelerator for linear legs
    /// and exact generic black-box sparse CSR repricing for nonlinear option legs.
    /// When <paramref name="captureDiagnostics"/> is <c>true</c>, captures finite-difference diagnostics
    /// for nonlinear option evaluations (linear legs are computed analytically without finite differences).
    /// </summary>
    public static FtrSoaLadderResult CalculateFullLinearAcceleratedLadder(
        MarketSlabView market,
        PortfolioSoa portfolio,
        double bumpSize,
        string numericalPolicy,
        bool enableCancellationSkipping = true,
        int maxDegreeOfParallelism = 1,
        bool captureDiagnostics = false,
        CancellationToken cancellation = default)
    {
        var receipt = ValidateCommonInputs(market, portfolio, numericalPolicy, maxDegreeOfParallelism, cancellation);
        ValidateBumpSize(bumpSize);

        int pointCount = market.PointCount;
        var validMask = market.EvaluatedValidMask;
        int fullBytes = pointCount >> 3;
        for (int b = 0; b < fullBytes; b++)
        {
            if (validMask[b] != 0xFF)
            {
                int firstMissing = (b << 3) + BitOperations.TrailingZeroCount((uint)(byte)~validMask[b]);
                market.RequirePointValid(firstMissing);
            }
        }
        int tailStart = fullBytes << 3;
        for (int p = tailStart; p < pointCount; p++)
            market.RequirePointValid(p);

        var allPoints = new int[pointCount];
        for (int p = 0; p < pointCount; p++)
            allPoints[p] = p;

        return CalculateLinearAcceleratedCore(
            market,
            portfolio,
            allPoints,
            isFullIdentityGrid: true,
            bumpSize,
            receipt,
            enableCancellationSkipping,
            maxDegreeOfParallelism,
            captureDiagnostics,
            cancellation);
    }

    /// <summary>
    /// Evaluates the sensitivity ladder across explicit <paramref name="shockedPoints"/> using the
    /// qualified sparse linear incidence + reverse-topological DAG adjoint accelerator for linear legs
    /// and exact generic black-box sparse CSR repricing for nonlinear option legs.
    /// When <paramref name="captureDiagnostics"/> is <c>true</c>, captures finite-difference diagnostics
    /// for nonlinear option evaluations (linear legs are computed analytically without finite differences).
    /// </summary>
    public static FtrSoaLadderResult CalculateLinearAcceleratedLadder(
        MarketSlabView market,
        PortfolioSoa portfolio,
        ReadOnlySpan<int> shockedPoints,
        double bumpSize,
        string numericalPolicy,
        bool enableCancellationSkipping = true,
        int maxDegreeOfParallelism = 1,
        bool captureDiagnostics = false,
        CancellationToken cancellation = default)
    {
        var receipt = ValidateCommonInputs(market, portfolio, numericalPolicy, maxDegreeOfParallelism, cancellation);
        var shocks = ValidateShockInputs(market, shockedPoints, bumpSize);

        return CalculateLinearAcceleratedCore(
            market,
            portfolio,
            shocks,
            isFullIdentityGrid: false,
            bumpSize,
            receipt,
            enableCancellationSkipping,
            maxDegreeOfParallelism,
            captureDiagnostics,
            cancellation);
    }

    public static SoaAcceleratorVerificationReport VerifyAcceleratorAgainstBlackBox(
        MarketSlabView market,
        PortfolioSoa portfolio,
        ReadOnlySpan<int> shockedPoints,
        double bumpSize,
        string numericalPolicy,
        double deltaAbsTol = 1e-8,
        double deltaRelTol = 1e-9,
        double gammaAbsTol = 1e-6,
        double gammaRelTol = 1e-7,
        bool enableCancellationSkipping = true,
        int maxDegreeOfParallelism = 1,
        bool throwOnMismatch = true,
        CancellationToken cancellation = default)
    {
        DeterministicBinary64.RequireFinite(deltaAbsTol, nameof(deltaAbsTol));
        DeterministicBinary64.RequireFinite(deltaRelTol, nameof(deltaRelTol));
        DeterministicBinary64.RequireFinite(gammaAbsTol, nameof(gammaAbsTol));
        DeterministicBinary64.RequireFinite(gammaRelTol, nameof(gammaRelTol));
        if (deltaAbsTol < 0.0 || deltaRelTol < 0.0 || gammaAbsTol < 0.0 || gammaRelTol < 0.0)
            throw new MarketDataException("risk_policy", "Verification tolerances must be nonnegative.");

        var blackBox = CalculateBlackBoxLadder(
            market, portfolio, shockedPoints, bumpSize, numericalPolicy,
            enableCancellationSkipping, maxDegreeOfParallelism, captureDiagnostics: false, cancellation);
        var accelerated = CalculateLinearAcceleratedLadder(
            market, portfolio, shockedPoints, bumpSize, numericalPolicy,
            enableCancellationSkipping, maxDegreeOfParallelism, captureDiagnostics: false, cancellation);

        double maxBaseDiff = 0.0;
        double maxAbsDeltaDiff = 0.0;
        double maxRelDeltaDiff = 0.0;
        double maxAbsGammaDiff = 0.0;
        double maxRelGammaDiff = 0.0;
        string? failure = null;

        for (int b = 0; b < portfolio.BookCount; b++)
        {
            double diff = Math.Abs(accelerated.BookBasePv[b] - blackBox.BookBasePv[b]);
            if (diff > maxBaseDiff) maxBaseDiff = diff;
            if (BitConverter.DoubleToInt64Bits(accelerated.BookBasePv[b]) != BitConverter.DoubleToInt64Bits(blackBox.BookBasePv[b]) && failure is null)
                failure = $"Base PV mismatch on book {b} ({portfolio.BookIds[b]}): accel={accelerated.BookBasePv[b]:R} vs blackBox={blackBox.BookBasePv[b]:R}.";
        }

        int fCount = blackBox.ShockedPoints.Length;
        int bCount = portfolio.BookCount;
        for (int f = 0; f < fCount; f++)
        {
            for (int b = 0; b < bCount; b++)
            {
                double bbDelta = blackBox.GetDelta(f, b);
                double acDelta = accelerated.GetDelta(f, b);
                double dDiff = Math.Abs(acDelta - bbDelta);
                double dScale = Math.Max(Math.Abs(bbDelta), 1.0);
                double dRel = dDiff / dScale;
                if (dDiff > maxAbsDeltaDiff) maxAbsDeltaDiff = dDiff;
                if (dRel > maxRelDeltaDiff) maxRelDeltaDiff = dRel;
                if (dDiff > deltaAbsTol && dDiff > deltaRelTol * dScale && failure is null)
                    failure = $"Delta mismatch at factor slot {f} (point {blackBox.ShockedPoints[f]}), book {b}: accel={acDelta:R} vs blackBox={bbDelta:R} (diff={dDiff:E3}, rel={dRel:E3}).";

                double bbGamma = blackBox.GetGamma(f, b);
                double acGamma = accelerated.GetGamma(f, b);
                double gDiff = Math.Abs(acGamma - bbGamma);
                double gScale = Math.Max(Math.Abs(bbGamma), 1.0);
                double gRel = gDiff / gScale;
                if (gDiff > maxAbsGammaDiff) maxAbsGammaDiff = gDiff;
                if (gRel > maxRelGammaDiff) maxRelGammaDiff = gRel;
                if (gDiff > gammaAbsTol && gDiff > gammaRelTol * gScale && failure is null)
                    failure = $"Gamma mismatch at factor slot {f} (point {blackBox.ShockedPoints[f]}), book {b}: accel={acGamma:R} vs blackBox={bbGamma:R} (diff={gDiff:E3}, rel={gRel:E3}).";
            }
        }

        var report = new SoaAcceleratorVerificationReport(
            failure is null,
            fCount,
            (long)fCount * bCount,
            maxBaseDiff,
            maxAbsDeltaDiff,
            maxRelDeltaDiff,
            maxAbsGammaDiff,
            maxRelGammaDiff,
            failure);

        if (!report.Passed && throwOnMismatch)
            throw new MarketDataException("accelerator_verification_failed", report.FailureDetail!);

        return report;
    }

    private static FtrSoaLadderResult CalculateLinearAcceleratedCore(
        MarketSlabView market,
        PortfolioSoa portfolio,
        int[] shocks,
        bool isFullIdentityGrid,
        double bumpSize,
        DeterministicBinary64Receipt receipt,
        bool enableCancellationSkipping,
        int maxDegreeOfParallelism,
        bool captureDiagnostics,
        CancellationToken cancellation)
    {
        bool hasOptions = portfolio.OptionLegCount > 0;
        var (legBasePvs, bookBasePv, baseWork) = EvaluateBaseInternal(
            market, portfolio, maxDegreeOfParallelism, cancellation,
            computeOptionBookBase: hasOptions, out var optionBookBasePv);

        if (shocks.Length == 0 || portfolio.LegCount == 0)
        {
            return BuildEmptyLadder(portfolio, bookBasePv, shocks, bumpSize, usedLinearAccelerator: true, enableCancellationSkipping, receipt, baseWork);
        }

        int pointCount = market.PointCount;
        int bookCount = portfolio.BookCount;
        int fCount = shocks.Length;

        // Step 1: Sparse Linear Incidence + Reverse-Topological DAG Adjoint pass (per book in parallel).
        var bookLinearDeltas = new SparseLinearPointDelta[bookCount][];
        var bookAdjointCurveEvals = new long[bookCount];
        if (portfolio.LinearLegCount > 0)
        {
            RunParallelChunksWithScratch(
                bookCount,
                chunkSize: 1,
                maxDegreeOfParallelism,
                cancellation,
                () => new AdjointWorkerScratch(pointCount),
                (bookIdx, scratch) =>
                {
                    bookLinearDeltas[bookIdx] = ComputeBookLinearAdjoint(
                        bookIdx, market, portfolio, scratch, out bookAdjointCurveEvals[bookIdx]);
                });
        }
        else
        {
            for (int b = 0; b < bookCount; b++)
                bookLinearDeltas[b] = [];
        }

        long totalAdjointCurveEvals = 0;
        for (int b = 0; b < bookCount; b++)
            totalAdjointCurveEvals += bookAdjointCurveEvals[b];

        // Step 2: Route nonlinear option legs through the exact generic black-box sparse CSR path
        // ONLY for shocked points that are ancestors (including self) of at least one option leg endpoint.
        int[]? activeOptionSlots = null;
        ShockSlotOutput[]? optionOutputs = null;
        if (hasOptions)
        {
            var pointHasOption = BuildOptionAncestorMask(market.Dag, portfolio);
            var activeSlotsList = new List<int>(Math.Min(fCount, portfolio.OptionLegCount * 3));
            for (int f = 0; f < fCount; f++)
            {
                int pt = shocks[f];
                if ((pointHasOption[pt >> 3] & (1 << (pt & 7))) != 0)
                    activeSlotsList.Add(f);
            }

            if (activeSlotsList.Count > 0)
            {
                activeOptionSlots = CollectionsMarshal.AsSpan(activeSlotsList).ToArray();
                optionOutputs = new ShockSlotOutput[activeOptionSlots.Length];
                int optChunk = activeOptionSlots.Length > 256 ? ShockChunkSize : 1;
                RunParallelChunksWithScratch(
                    activeOptionSlots.Length,
                    optChunk,
                    maxDegreeOfParallelism,
                    cancellation,
                    () => new BlackBoxWorkerScratch(pointCount, portfolio.LegCount, bookCount, captureDiagnostics),
                    (idx, scratch) =>
                    {
                        int slot = activeOptionSlots[idx];
                        optionOutputs[idx] = EvaluateBlackBoxShock(
                            slot,
                            shocks[slot],
                            bumpSize,
                            market,
                            portfolio,
                            portfolio.OptionPointLegOffsetsArray,
                            portfolio.OptionPointLegsArray,
                            legBasePvs,
                            optionBookBasePv!,
                            enableCancellationSkipping,
                            captureDiagnostics,
                            isOptionOnlySubBook: true,
                            scratch);
                    });
            }
        }

        // Step 3: Map each book's sparse linear adjoint entries to requested shock slots and merge deterministically with option results.
        int[]? pointToSlot = null;
        if (!isFullIdentityGrid)
        {
            pointToSlot = new int[pointCount];
            Array.Fill(pointToSlot, -1);
            for (int f = 0; f < fCount; f++)
                pointToSlot[shocks[f]] = f;
        }

        // Build per-slot CSR of linear book deltas in place (books scanned 0..B-1 ascending -> sorted by bookIndex per slot).
        var linOffsets = new int[fCount + 1];
        int totalLinEntries = 0;
        for (int b = 0; b < bookCount; b++)
        {
            var list = bookLinearDeltas[b];
            for (int i = 0; i < list.Length; i++)
            {
                int slot = isFullIdentityGrid ? list[i].PointIndex : pointToSlot![list[i].PointIndex];
                if (slot >= 0)
                {
                    linOffsets[slot + 1]++;
                    totalLinEntries = checked(totalLinEntries + 1);
                }
            }
        }

        for (int f = 0; f < fCount; f++)
            linOffsets[f + 1] = checked(linOffsets[f + 1] + linOffsets[f]);

        var linBooks = new int[totalLinEntries];
        var linDeltas = new double[totalLinEntries];
        var linCursor = new int[fCount];
        Array.Copy(linOffsets, linCursor, fCount);
        for (int b = 0; b < bookCount; b++)
        {
            var list = bookLinearDeltas[b];
            for (int i = 0; i < list.Length; i++)
            {
                int slot = isFullIdentityGrid ? list[i].PointIndex : pointToSlot![list[i].PointIndex];
                if (slot >= 0)
                {
                    int dest = linCursor[slot]++;
                    linBooks[dest] = b;
                    linDeltas[dest] = list[i].Delta;
                }
            }
        }

        var totalWork = baseWork + new SoaWorkCounters(totalAdjointCurveEvals, 0, 0, 0);

        // Pure linear fast path (no active option slots): linear CSR is already final with exact 0.0 gammas.
        if (optionOutputs is null)
        {
            return new FtrSoaLadderResult(
                portfolio.BookIds,
                ImmutableCollectionsMarshal.AsImmutableArray(bookBasePv),
                ImmutableCollectionsMarshal.AsImmutableArray(shocks),
                bumpSize,
                usedLinearAccelerator: true,
                enableCancellationSkipping,
                receipt,
                totalWork,
                cancellationWarningCount: 0,
                ImmutableArray<SoaFactorBookDiagnostic>.Empty,
                linOffsets,
                linBooks,
                linDeltas,
                new double[totalLinEntries]);
        }

        // Aggregate work counters, diagnostics, and merged CSR counts in factor slot order 0..F-1.
        int warningCount = 0;
        int totalDiagCount = 0;
        var factorOffsets = new int[fCount + 1];
        int optCursor = 0;
        int optTotal = activeOptionSlots!.Length;

        for (int f = 0; f < fCount; f++)
        {
            int lStart = linOffsets[f];
            int lEnd = linOffsets[f + 1];
            bool hasOptSlot = optCursor < optTotal && activeOptionSlots[optCursor] == f;

            if (!hasOptSlot)
            {
                factorOffsets[f + 1] = checked(factorOffsets[f] + (lEnd - lStart));
                continue;
            }

            ref readonly var optOut = ref optionOutputs[optCursor++];
            totalWork += optOut.Work;
            warningCount += optOut.WarningCount;
            if (captureDiagnostics && optOut.Diagnostics is not null)
                totalDiagCount = checked(totalDiagCount + optOut.Diagnostics.Length);

            int optCount = optOut.EntryCount;
            if (optCount == 0)
            {
                factorOffsets[f + 1] = checked(factorOffsets[f] + (lEnd - lStart));
            }
            else if (lStart == lEnd)
            {
                factorOffsets[f + 1] = checked(factorOffsets[f] + optCount);
            }
            else
            {
                // Two-pointer union count over sorted ascending book indices.
                int li = lStart;
                int oi = 0;
                int count = 0;
                while (li < lEnd && oi < optCount)
                {
                    int lb = linBooks[li];
                    var oEntry = optOut.GetEntry(oi);
                    int ob = oEntry.BookIndex;
                    if (lb < ob) { count++; li++; }
                    else if (ob < lb) { count++; oi++; }
                    else
                    {
                        double combinedDelta = DeterministicBinary64.RequireFinite(linDeltas[li] + oEntry.Delta, "combined accelerated delta");
                        if (combinedDelta != 0.0 || oEntry.Gamma != 0.0) count++;
                        li++;
                        oi++;
                    }
                }
                count += (lEnd - li) + (optCount - oi);
                factorOffsets[f + 1] = checked(factorOffsets[f] + count);
            }
        }

        int totalMergedEntries = factorOffsets[fCount];
        var entryBooks = new int[totalMergedEntries];
        var entryDeltas = new double[totalMergedEntries];
        var entryGammas = new double[totalMergedEntries];
        var diagnostics = captureDiagnostics && totalDiagCount > 0 ? new SoaFactorBookDiagnostic[totalDiagCount] : [];
        int diagPos = 0;
        optCursor = 0;

        for (int f = 0; f < fCount; f++)
        {
            int dst = factorOffsets[f];
            int lStart = linOffsets[f];
            int lEnd = linOffsets[f + 1];
            bool hasOptSlot = optCursor < optTotal && activeOptionSlots[optCursor] == f;

            if (!hasOptSlot)
            {
                for (int li = lStart; li < lEnd; li++)
                {
                    entryBooks[dst] = linBooks[li];
                    entryDeltas[dst] = linDeltas[li];
                    entryGammas[dst] = 0.0;
                    dst++;
                }
                continue;
            }

            ref readonly var optOut = ref optionOutputs[optCursor++];
            if (captureDiagnostics && optOut.Diagnostics is { Length: > 0 } diags)
            {
                Array.Copy(diags, 0, diagnostics, diagPos, diags.Length);
                diagPos += diags.Length;
            }

            int optCount = optOut.EntryCount;
            if (optCount == 0)
            {
                for (int li = lStart; li < lEnd; li++)
                {
                    entryBooks[dst] = linBooks[li];
                    entryDeltas[dst] = linDeltas[li];
                    entryGammas[dst] = 0.0;
                    dst++;
                }
            }
            else if (lStart == lEnd)
            {
                for (int oi = 0; oi < optCount; oi++)
                {
                    var oEntry = optOut.GetEntry(oi);
                    entryBooks[dst] = oEntry.BookIndex;
                    entryDeltas[dst] = oEntry.Delta;
                    entryGammas[dst] = oEntry.Gamma;
                    dst++;
                }
            }
            else
            {
                int li = lStart;
                int oi = 0;
                while (li < lEnd && oi < optCount)
                {
                    int lb = linBooks[li];
                    var oEntry = optOut.GetEntry(oi);
                    int ob = oEntry.BookIndex;
                    if (lb < ob)
                    {
                        entryBooks[dst] = lb;
                        entryDeltas[dst] = linDeltas[li];
                        entryGammas[dst] = 0.0;
                        dst++;
                        li++;
                    }
                    else if (ob < lb)
                    {
                        entryBooks[dst] = ob;
                        entryDeltas[dst] = oEntry.Delta;
                        entryGammas[dst] = oEntry.Gamma;
                        dst++;
                        oi++;
                    }
                    else
                    {
                        double combinedDelta = DeterministicBinary64.RequireFinite(linDeltas[li] + oEntry.Delta, "combined accelerated delta");
                        double gamma = oEntry.Gamma;
                        if (combinedDelta != 0.0 || gamma != 0.0)
                        {
                            entryBooks[dst] = lb;
                            entryDeltas[dst] = combinedDelta;
                            entryGammas[dst] = gamma;
                            dst++;
                        }
                        li++;
                        oi++;
                    }
                }
                while (li < lEnd)
                {
                    entryBooks[dst] = linBooks[li];
                    entryDeltas[dst] = linDeltas[li];
                    entryGammas[dst] = 0.0;
                    dst++;
                    li++;
                }
                while (oi < optCount)
                {
                    var oEntry = optOut.GetEntry(oi);
                    entryBooks[dst] = oEntry.BookIndex;
                    entryDeltas[dst] = oEntry.Delta;
                    entryGammas[dst] = oEntry.Gamma;
                    dst++;
                    oi++;
                }
            }
        }

        return new FtrSoaLadderResult(
            portfolio.BookIds,
            ImmutableCollectionsMarshal.AsImmutableArray(bookBasePv),
            ImmutableCollectionsMarshal.AsImmutableArray(shocks),
            bumpSize,
            usedLinearAccelerator: true,
            enableCancellationSkipping,
            receipt,
            totalWork,
            warningCount,
            ImmutableCollectionsMarshal.AsImmutableArray(diagnostics),
            factorOffsets,
            entryBooks,
            entryDeltas,
            entryGammas);
    }

    // Sparse active-ancestor reverse-topological DAG adjoint pass for one book.
    // Exact O(A log A) in the number of active curve points + ancestors touched by book b's linear legs,
    // using CanonicalSum at every direct incidence point and every parent aggregation point for
    // bit-for-bit thread and leg-permutation determinism.
    private static SparseLinearPointDelta[] ComputeBookLinearAdjoint(
        int bookIndex,
        MarketSlabView market,
        PortfolioSoa portfolio,
        AdjointWorkerScratch scratch,
        out long activePointsEvaluated)
    {
        int legStart = portfolio.BookLegOffsetsArray[bookIndex];
        int legEnd = portfolio.BookLegOffsetsArray[bookIndex + 1];
        var kinds = portfolio.LegKindArray;
        var sinks = portfolio.LegSinkPointArray;
        var srcs = portfolio.LegSourcePointArray;
        var tenors = portfolio.LegTenorIndexArray;
        var scales = portfolio.LegScaleArray;
        var signs = portfolio.LegSignArray;
        var dfs = market.DiscountFactorsArray;

        var terms = scratch.Terms;
        terms.Clear();
        for (int l = legStart; l < legEnd; l++)
        {
            if (kinds[l] != FtrLegKind.LinearObligation) continue;
            int sink = sinks[l];
            int src = srcs[l];
            if (sink == src) continue; // Self-spread has exact zero exposure at every curve point.

            double signedScale = signs[l] > 0 ? scales[l] : -scales[l];
            double coeff = DeterministicBinary64.RequireFinite(signedScale * dfs[tenors[l]], "linear incidence weight");
            if (coeff == 0.0) continue;

            terms.Add(new IncidenceTerm(sink, l, coeff));
            if (src >= 0)
                terms.Add(new IncidenceTerm(src, l, -coeff));
        }

        if (terms.Count == 0)
        {
            activePointsEvaluated = 0;
            return [];
        }

        // Sort by (Point ascending, LegIdx ascending) to guarantee canonical leg reduction order.
        var termSpan = CollectionsMarshal.AsSpan(terms);
        termSpan.Sort(static (a, b) =>
        {
            int cmp = a.Point.CompareTo(b.Point);
            return cmp != 0 ? cmp : a.LegIdx.CompareTo(b.LegIdx);
        });

        var touched = scratch.Touched;
        touched.Clear();
        int idx = 0;
        while (idx < termSpan.Length)
        {
            int pt = termSpan[idx].Point;
            int runStart = idx;
            idx++;
            while (idx < termSpan.Length && termSpan[idx].Point == pt) idx++;

            int runLen = idx - runStart;
            double weight;
            if (runLen == 1)
            {
                weight = termSpan[runStart].Coeff;
            }
            else
            {
                scratch.EnsureTermCapacity(runLen);
                for (int j = 0; j < runLen; j++)
                    scratch.TermBuffer[j] = termSpan[runStart + j].Coeff;
                weight = DeterministicBinary64.CanonicalSum(scratch.TermBuffer.AsSpan(0, runLen));
            }
            if (weight != 0.0)
                touched.Add(new SparseLinearPointDelta(pt, weight));
        }

        if (touched.Count == 0)
        {
            activePointsEvaluated = 0;
            return [];
        }

        var dag = market.Dag;
        var parents = dag.ParentPointIndexArray;
        var opCodes = dag.OpCodeArray;
        var scaleFactors = dag.ScaleFactorArray;
        var topoRanks = dag.PointTopoRankArray;
        var activeEpoch = scratch.ActiveEpoch;
        var values = scratch.Values;
        int epoch = scratch.NextEpoch();

        // Collect all active points (touched points + all ancestors up to roots) without clobbering direct weights.
        var activePoints = scratch.ActivePoints;
        activePoints.Clear();
        for (int i = 0; i < touched.Count; i++)
        {
            int cur = touched[i].PointIndex;
            while (cur >= 0)
            {
                if (activeEpoch[cur] == epoch) break;
                activeEpoch[cur] = epoch;
                values[cur] = 0.0;
                activePoints.Add(cur);
                cur = parents[cur];
            }
        }
        for (int i = 0; i < touched.Count; i++)
            values[touched[i].PointIndex] = touched[i].Delta;

        // Sort active points by descending PointTopoRank (children strictly before parents).
        var activeSpan = CollectionsMarshal.AsSpan(activePoints);
        activeSpan.Sort((a, b) => topoRanks[b].CompareTo(topoRanks[a]));

        // Build active (parent -> child) edge list sorted by (ParentRank descending, ChildPoint ascending).
        var edges = scratch.Edges;
        edges.Clear();
        for (int i = 0; i < activeSpan.Length; i++)
        {
            int child = activeSpan[i];
            int parent = parents[child];
            if (parent >= 0)
                edges.Add(new ActiveEdge(topoRanks[parent], parent, child));
        }
        var edgeSpan = CollectionsMarshal.AsSpan(edges);
        edgeSpan.Sort(static (a, b) =>
        {
            int cmp = b.ParentRank.CompareTo(a.ParentRank);
            return cmp != 0 ? cmp : a.ChildPoint.CompareTo(b.ChildPoint);
        });

        // Reverse-topological sweep: values[u] holds direct weight before visiting u and finalized adjoint after visiting u.
        int edgeCursor = 0;
        var results = scratch.Results;
        results.Clear();
        for (int i = 0; i < activeSpan.Length; i++)
        {
            int u = activeSpan[i];
            int edgeStart = edgeCursor;
            while (edgeCursor < edgeSpan.Length && edgeSpan[edgeCursor].ParentPoint == u)
                edgeCursor++;

            double directW = values[u];
            int childCount = edgeCursor - edgeStart;
            double adj;
            if (childCount == 0)
            {
                adj = directW;
            }
            else
            {
                scratch.EnsureTermCapacity(childCount + 1);
                int tCount = 0;
                if (directW != 0.0)
                    scratch.TermBuffer[tCount++] = directW;
                for (int e = edgeStart; e < edgeCursor; e++)
                {
                    int child = edgeSpan[e].ChildPoint;
                    double cAdj = values[child];
                    if (cAdj == 0.0) continue;
                    double contrib = opCodes[child] == CurveDagOpCode.MultiplyScale
                        ? DeterministicBinary64.RequireFinite(scaleFactors[child] * cAdj, "adjoint MultiplyScale")
                        : cAdj;
                    if (contrib != 0.0)
                        scratch.TermBuffer[tCount++] = contrib;
                }
                adj = tCount == 0
                    ? 0.0
                    : tCount == 1
                        ? scratch.TermBuffer[0]
                        : DeterministicBinary64.CanonicalSum(scratch.TermBuffer.AsSpan(0, tCount));
            }

            values[u] = adj;
            if (adj != 0.0)
                results.Add(new SparseLinearPointDelta(u, adj));
        }

        activePointsEvaluated = activeSpan.Length;
        var resultArray = results.ToArray();
        Array.Sort(resultArray, static (a, b) => a.PointIndex.CompareTo(b.PointIndex));
        return resultArray;
    }

    private static byte[] BuildOptionAncestorMask(CurveDagSoa dag, PortfolioSoa portfolio)
    {
        var mask = new byte[(dag.PointCount + 7) / 8];
        var parents = dag.ParentPointIndexArray;
        var kinds = portfolio.LegKindArray;
        var sinks = portfolio.LegSinkPointArray;
        var srcs = portfolio.LegSourcePointArray;

        for (int l = 0; l < portfolio.LegCount; l++)
        {
            if (kinds[l] == FtrLegKind.LinearObligation) continue;
            MarkAncestors(sinks[l], parents, mask);
            int src = srcs[l];
            if (src >= 0 && src != sinks[l])
                MarkAncestors(src, parents, mask);
        }
        return mask;

        static void MarkAncestors(int pt, int[] parents, byte[] mask)
        {
            int cur = pt;
            while (cur >= 0)
            {
                int byteIdx = cur >> 3;
                byte bit = (byte)(1 << (cur & 7));
                if ((mask[byteIdx] & bit) != 0) break;
                mask[byteIdx] |= bit;
                cur = parents[cur];
            }
        }
    }

    private static ShockSlotOutput EvaluateBlackBoxShock(
        int factorSlot,
        int shockedPoint,
        double bumpSize,
        MarketSlabView market,
        PortfolioSoa portfolio,
        int[] csrOffsets,
        int[] csrLegs,
        double[] legBasePvs,
        double[] bookBasePv,
        bool enableCancellationSkipping,
        bool captureDiagnostics,
        bool isOptionOnlySubBook,
        BlackBoxWorkerScratch scratch)
    {
        var dag = market.Dag;
        var affected = dag.CollectAffectedPoints(shockedPoint, bumpSize, scratch.DagScratch);
        long curveEvals = affected.Length;

        if (affected.Length == 1)
        {
            // Fast path for leaf shocks (~97.5% of points): single CSR slice is ALREADY deduplicated & sorted ascending!
            int start = csrOffsets[shockedPoint];
            int end = csrOffsets[shockedPoint + 1];
            if (start == end)
                return new ShockSlotOutput { Work = new SoaWorkCounters(curveEvals, 0, 0, 0) };

            return EvaluateCandidateLegs(
                factorSlot,
                shockedPoint,
                bumpSize,
                market,
                portfolio,
                csrLegs.AsSpan(start, end - start),
                legBasePvs,
                bookBasePv,
                enableCancellationSkipping,
                captureDiagnostics,
                isOptionOnlySubBook,
                isSinglePointShock: true,
                singleShockedPoint: shockedPoint,
                singleShockDelta: affected[0].Delta,
                pointEpoch: 0,
                curveEvals,
                scratch);
        }

        // General multi-point shock (Hub / Zone / intermediate node).
        int ptEpoch = scratch.NextPointEpoch();
        int lgEpoch = scratch.NextLegEpoch();
        var ptEpochArr = scratch.PointEpoch;
        var ptDeltaArr = scratch.PointDelta;
        var lgEpochArr = scratch.LegEpoch;
        int candidateCount = 0;

        for (int i = 0; i < affected.Length; i++)
        {
            int pt = affected[i].PointIndex;
            ptEpochArr[pt] = ptEpoch;
            ptDeltaArr[pt] = affected[i].Delta;

            int start = csrOffsets[pt];
            int end = csrOffsets[pt + 1];
            if (start == end) continue;

            scratch.EnsureCandidateCapacity(candidateCount + (end - start));
            var candArr = scratch.CandidateLegs;
            for (int e = start; e < end; e++)
            {
                int leg = csrLegs[e];
                if (lgEpochArr[leg] != lgEpoch)
                {
                    lgEpochArr[leg] = lgEpoch;
                    candArr[candidateCount++] = leg;
                }
            }
        }

        if (candidateCount == 0)
            return new ShockSlotOutput { Work = new SoaWorkCounters(curveEvals, 0, 0, 0) };

        // Sort candidate leg indices ascending -> contiguous by bookIndex AND canonical ascending LegId within each book!
        var candidates = scratch.CandidateLegs.AsSpan(0, candidateCount);
        candidates.Sort();

        return EvaluateCandidateLegs(
            factorSlot,
            shockedPoint,
            bumpSize,
            market,
            portfolio,
            candidates,
            legBasePvs,
            bookBasePv,
            enableCancellationSkipping,
            captureDiagnostics,
            isOptionOnlySubBook,
            isSinglePointShock: false,
            singleShockedPoint: -1,
            singleShockDelta: 0.0,
            pointEpoch: ptEpoch,
            curveEvals,
            scratch);
    }

    private static ShockSlotOutput EvaluateCandidateLegs(
        int factorSlot,
        int shockedPoint,
        double bumpSize,
        MarketSlabView market,
        PortfolioSoa portfolio,
        ReadOnlySpan<int> candidates,
        double[] legBasePvs,
        double[] bookBasePv,
        bool enableCancellationSkipping,
        bool captureDiagnostics,
        bool isOptionOnlySubBook,
        bool isSinglePointShock,
        int singleShockedPoint,
        double singleShockDelta,
        int pointEpoch,
        long curveEvals,
        BlackBoxWorkerScratch scratch)
    {
        var legBooks = portfolio.LegBookIndexArray;
        var legSinks = portfolio.LegSinkPointArray;
        var legSrcs = portfolio.LegSourcePointArray;
        var legTenors = portfolio.LegTenorIndexArray;
        var legScales = portfolio.LegScaleArray;
        var legSigns = portfolio.LegSignArray;
        var legKinds = portfolio.LegKindArray;
        var legOptIdxs = portfolio.LegOptionParamIndexArray;
        var prices = market.EvaluatedPricesArray;
        var dfs = market.DiscountFactorsArray;
        var spreadVols = market.SpreadVolsArray;
        var taus = market.TausArray;
        var strikes = market.StrikesArray;
        var rights = market.OptionRightsArray;
        var kirkLongVols = market.KirkLongVolsArray;
        var kirkShortVols = market.KirkShortVolsArray;
        var kirkCorrs = market.KirkCorrelationsArray;
        var ptEpochArr = scratch.PointEpoch;
        var ptDeltaArr = scratch.PointDelta;

        long sideEvals = 0;
        long unitEvals = 0;
        long skippedCancellations = 0;
        int entryCount = 0;
        int diagCount = 0;
        int warningCount = 0;

        int i = 0;
        while (i < candidates.Length)
        {
            int currentBook = legBooks[candidates[i]];
            int upCount = 0;
            int downCount = 0;
            bool bookInputsChanged = false;

            while (i < candidates.Length && legBooks[candidates[i]] == currentBook)
            {
                int l = candidates[i++];
                int sink = legSinks[l];
                int src = legSrcs[l];
                double dSink;
                double dSrc;
                if (isSinglePointShock)
                {
                    dSink = sink == singleShockedPoint ? singleShockDelta : 0.0;
                    dSrc = src == singleShockedPoint ? singleShockDelta : 0.0;
                }
                else
                {
                    dSink = ptEpochArr[sink] == pointEpoch ? ptDeltaArr[sink] : 0.0;
                    dSrc = (src >= 0 && ptEpochArr[src] == pointEpoch) ? ptDeltaArr[src] : 0.0;
                }

                var kind = legKinds[l];
                // Qualified intra-hub/intra-zone cancellation skipping:
                // LinearObligation and BachelierSpreadOption depend ONLY on (P_sink - P_src) when vol/tau/df are fixed,
                // so genuinely non-zero identical shifts (dSink != 0.0 && dSink == dSrc) leave leg PV bit-for-bit unchanged.
                // Underflowed zero shifts (0.0 - 0.0) are NOT cancellations and must flow through normal FD cancellation checks.
                // KirkSpreadOption is lognormal and NOT shift-invariant: it MUST NEVER skip!
                bool canSkipZeroShift = src >= 0 && (kind == FtrLegKind.LinearObligation || kind == FtrLegKind.BachelierSpreadOption);
                bool isTrueCancellation = canSkipZeroShift && dSink != 0.0 && dSink == dSrc;

                if (isTrueCancellation)
                {
                    // Validate that shocked endpoints remain finite in both directions consistently with outright/Kirk legs.
                    double pSink = prices[sink];
                    double pSrc = prices[src];
                    DeterministicBinary64.RequireFinite(pSink + dSink, "shocked sink curve price");
                    DeterministicBinary64.RequireFinite(pSink - dSink, "shocked sink curve price");
                    DeterministicBinary64.RequireFinite(pSrc + dSrc, "shocked source curve price");
                    DeterministicBinary64.RequireFinite(pSrc - dSrc, "shocked source curve price");

                    if (enableCancellationSkipping)
                    {
                        skippedCancellations++;
                        continue;
                    }

                    // Even with skipping disabled, re-evaluate to prove bit-for-bit identity against skipping enabled.
                    unitEvals += 2;
                    sideEvals += kind == FtrLegKind.LinearObligation ? 4 : 2;
                    double basePvNoSkip = legBasePvs[l];
                    double upPvNoSkip = EvaluateLegShocked(
                        kind, sink, src, legTenors[l], legScales[l], legSigns[l], legOptIdxs[l],
                        dSink, dSrc, +1.0, prices, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs);
                    double downPvNoSkip = EvaluateLegShocked(
                        kind, sink, src, legTenors[l], legScales[l], legSigns[l], legOptIdxs[l],
                        dSink, dSrc, -1.0, prices, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs);
                    double upDiffNoSkip = upPvNoSkip - basePvNoSkip;
                    double downDiffNoSkip = downPvNoSkip - basePvNoSkip;
                    if (upDiffNoSkip != 0.0)
                    {
                        scratch.EnsureDeltaCapacity(upCount + 1);
                        scratch.UpDeltas[upCount++] = upDiffNoSkip;
                    }
                    if (downDiffNoSkip != 0.0)
                    {
                        scratch.EnsureDeltaCapacity(downCount + 1);
                        scratch.DownDeltas[downCount++] = downDiffNoSkip;
                    }
                    continue;
                }

                if (legScales[l] != 0.0)
                    bookInputsChanged = true;
                unitEvals += 2;
                sideEvals += kind == FtrLegKind.LinearObligation ? (src >= 0 ? 4 : 2) : 2;

                double basePv = legBasePvs[l];
                double upPv = EvaluateLegShocked(
                    kind, sink, src, legTenors[l], legScales[l], legSigns[l], legOptIdxs[l],
                    dSink, dSrc, +1.0, prices, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs);
                double downPv = EvaluateLegShocked(
                    kind, sink, src, legTenors[l], legScales[l], legSigns[l], legOptIdxs[l],
                    dSink, dSrc, -1.0, prices, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs);

                double upDiff = DeterministicBinary64.RequireFinite(upPv - basePv, "leg up P&L");
                double downDiff = DeterministicBinary64.RequireFinite(downPv - basePv, "leg down P&L");
                if (upDiff != 0.0)
                {
                    scratch.EnsureDeltaCapacity(upCount + 1);
                    scratch.UpDeltas[upCount++] = upDiff;
                }
                if (downDiff != 0.0)
                {
                    scratch.EnsureDeltaCapacity(downCount + 1);
                    scratch.DownDeltas[downCount++] = downDiff;
                }
            }

            if (!bookInputsChanged && upCount == 0 && downCount == 0)
                continue;

            double upSum = upCount == 0
                ? 0.0
                : upCount == 1
                    ? scratch.UpDeltas[0]
                    : DeterministicBinary64.CanonicalSum(scratch.UpDeltas.AsSpan(0, upCount));
            double downSum = downCount == 0
                ? 0.0
                : downCount == 1
                    ? scratch.DownDeltas[0]
                    : DeterministicBinary64.CanonicalSum(scratch.DownDeltas.AsSpan(0, downCount));

            double baseBook = bookBasePv[currentBook];
            double upBook = DeterministicBinary64.RequireFinite(baseBook + upSum, "book up PV");
            double downBook = DeterministicBinary64.RequireFinite(baseBook + downSum, "book down PV");

            if (captureDiagnostics)
            {
                var diag = DeterministicBinary64.FiniteDifferenceCheck(baseBook, upBook, downBook, bumpSize, inputsChanged: bookInputsChanged);
                if (diag.CancellationWarning)
                    warningCount++;
                if (diag.Delta != 0.0 || diag.Gamma != 0.0)
                    scratch.BookEntries[entryCount++] = new BookSensitivityEntry(currentBook, diag.Delta, diag.Gamma);
                scratch.BookDiagnostics![diagCount++] = new SoaFactorBookDiagnostic(
                    factorSlot, shockedPoint, currentBook, portfolio.BookIds[currentBook], diag, isOptionOnlySubBook);
            }
            else
            {
                var (delta, gamma, warning) = EvaluateFiniteDifferenceFast(baseBook, upBook, downBook, bumpSize, bookInputsChanged);
                if (warning)
                    warningCount++;
                if (delta != 0.0 || gamma != 0.0)
                    scratch.BookEntries[entryCount++] = new BookSensitivityEntry(currentBook, delta, gamma);
            }
        }

        BookSensitivityEntry firstEntry = default;
        BookSensitivityEntry[]? entriesOut = null;
        if (entryCount == 1)
        {
            firstEntry = scratch.BookEntries[0];
        }
        else if (entryCount > 1)
        {
            entriesOut = new BookSensitivityEntry[entryCount];
            Array.Copy(scratch.BookEntries, entriesOut, entryCount);
        }

        SoaFactorBookDiagnostic[]? diagsOut = null;
        if (captureDiagnostics && diagCount > 0)
        {
            diagsOut = new SoaFactorBookDiagnostic[diagCount];
            Array.Copy(scratch.BookDiagnostics!, diagsOut, diagCount);
        }

        return new ShockSlotOutput
        {
            EntryCount = entryCount,
            FirstEntry = firstEntry,
            Entries = entriesOut,
            Diagnostics = diagsOut,
            WarningCount = warningCount,
            Work = new SoaWorkCounters(curveEvals, sideEvals, unitEvals, skippedCancellations)
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double Delta, double Gamma, bool Warning) EvaluateFiniteDifferenceFast(
        double baseVal,
        double upVal,
        double downVal,
        double bumpSize,
        bool inputsChanged)
    {
        double upPnl = DeterministicBinary64.RequireFinite(upVal - baseVal, "upPnl");
        double downPnl = DeterministicBinary64.RequireFinite(downVal - baseVal, "downPnl");
        double firstDiff = DeterministicBinary64.RequireFinite(upVal - downVal, "firstDiff");
        double secondDiff = DeterministicBinary64.RequireFinite(upPnl + downPnl, "secondDiff");
        double delta = DeterministicBinary64.RequireFinite(firstDiff / (2.0 * bumpSize), "delta");
        double gamma = DeterministicBinary64.RequireFinite(secondDiff / (bumpSize * bumpSize), "gamma");

        double magnitude = Math.Max(Math.Abs(baseVal), Math.Max(Math.Abs(upVal), Math.Abs(downVal)));
        double absFirst = Math.Abs(firstDiff);
        double absSecond = Math.Abs(secondDiff);
        if (inputsChanged && magnitude > 0.0 && upVal == baseVal && downVal == baseVal)
            return (delta, gamma, true);

        bool symmetricMove = absFirst == 0.0 && (upVal != baseVal || downVal != baseVal);
        double absRef = symmetricMove ? absSecond : absFirst;
        bool warning = false;
        if (magnitude > 0.0 && absRef > 0.0)
        {
            double scaledRef = absRef * 5e7;
            if (!double.IsFinite(scaledRef) || magnitude >= scaledRef)
            {
                double digitsLost = Math.Max(0.0, (DeterministicBinary64.Log(magnitude) - DeterministicBinary64.Log(absRef)) * InvLn10);
                warning = digitsLost > DeterministicBinary64.CancellationWarningDigitsThreshold;
            }
        }
        return (delta, gamma, warning);
    }

    private static (double[] LegBasePvs, double[] BookBasePv, SoaWorkCounters BaseWork) EvaluateBaseInternal(
        MarketSlabView market,
        PortfolioSoa portfolio,
        int maxDegreeOfParallelism,
        CancellationToken cancellation,
        bool computeOptionBookBase,
        out double[]? optionBookBasePv)
    {
        int legCount = portfolio.LegCount;
        int bookCount = portfolio.BookCount;
        if (legCount == 0)
        {
            optionBookBasePv = computeOptionBookBase ? [] : null;
            return ([], [], default);
        }

        var legSinks = portfolio.LegSinkPointArray;
        var legSrcs = portfolio.LegSourcePointArray;
        var legTenors = portfolio.LegTenorIndexArray;
        var legScales = portfolio.LegScaleArray;
        var legSigns = portfolio.LegSignArray;
        var legKinds = portfolio.LegKindArray;
        var legOptIdxs = portfolio.LegOptionParamIndexArray;
        var prices = market.EvaluatedPricesArray;
        var validMask = market.EvaluatedValidMaskArray;
        var dfs = market.DiscountFactorsArray;
        var spreadVols = market.SpreadVolsArray;
        var taus = market.TausArray;
        var strikes = market.StrikesArray;
        var rights = market.OptionRightsArray;
        var kirkLongVols = market.KirkLongVolsArray;
        var kirkShortVols = market.KirkShortVolsArray;
        var kirkCorrs = market.KirkCorrelationsArray;
        int optParamCount = market.OptionParamCount;
        bool hasBachelier = market.HasBachelierParameters;
        bool hasKirk = market.HasKirkParameters;

        var legBasePvs = new double[legCount];
        int chunkCount = (legCount + BaseLegChunkSize - 1) / BaseLegChunkSize;

        if (maxDegreeOfParallelism == 1 || chunkCount == 1)
        {
            for (int c = 0; c < chunkCount; c++)
            {
                cancellation.ThrowIfCancellationRequested();
                int start = c * BaseLegChunkSize;
                int end = Math.Min(start + BaseLegChunkSize, legCount);
                EvaluateBaseLegChunk(
                    start, end, market, legSinks, legSrcs, legTenors, legScales, legSigns, legKinds, legOptIdxs,
                    prices, validMask, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs,
                    optParamCount, hasBachelier, hasKirk, legBasePvs);
            }
        }
        else
        {
            int firstFailedLeg = int.MaxValue;
            Exception? firstFailure = null;
            object failureLock = new();
            try
            {
                Parallel.For(
                    0,
                    chunkCount,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = cancellation },
                    c =>
                    {
                        int start = c * BaseLegChunkSize;
                        if (start >= Volatile.Read(ref firstFailedLeg)) return;
                        int end = Math.Min(start + BaseLegChunkSize, legCount);
                        int currentLeg = start;
                        try
                        {
                            for (int l = start; l < end; l++)
                            {
                                currentLeg = l;
                                EvaluateSingleBaseLeg(
                                    l, market, legSinks, legSrcs, legTenors, legScales, legSigns, legKinds, legOptIdxs,
                                    prices, validMask, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs,
                                    optParamCount, hasBachelier, hasKirk, legBasePvs);
                            }
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                        {
                            cancellation.ThrowIfCancellationRequested();
                        }
                        catch (Exception ex)
                        {
                            lock (failureLock)
                            {
                                if (currentLeg < firstFailedLeg)
                                {
                                    firstFailure = ex;
                                    Volatile.Write(ref firstFailedLeg, currentLeg);
                                }
                            }
                        }
                    });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                cancellation.ThrowIfCancellationRequested();
            }

            cancellation.ThrowIfCancellationRequested();
            if (firstFailure is not null)
                ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }

        var bookOffsets = portfolio.BookLegOffsetsArray;
        var bookBasePv = new double[bookCount];
        var optBookBase = computeOptionBookBase ? new double[bookCount] : null;

        if (bookCount == 1)
        {
            int start = bookOffsets[0];
            int count = bookOffsets[1] - start;
            bookBasePv[0] = count == 0
                ? 0.0
                : DeterministicBinary64.CanonicalSumParallel(legBasePvs.AsMemory(start, count), maxDegreeOfParallelism, cancellation);
            if (computeOptionBookBase)
                optBookBase![0] = ReduceOptionBookBase(0, bookOffsets, legKinds, legBasePvs, bookBasePv, maxDegreeOfParallelism, cancellation);
        }
        else if (maxDegreeOfParallelism == 1)
        {
            for (int b = 0; b < bookCount; b++)
            {
                int start = bookOffsets[b];
                int count = bookOffsets[b + 1] - start;
                bookBasePv[b] = count == 0 ? 0.0 : DeterministicBinary64.CanonicalSum(legBasePvs.AsSpan(start, count));
                if (computeOptionBookBase)
                    optBookBase![b] = ReduceOptionBookBase(b, bookOffsets, legKinds, legBasePvs, bookBasePv, 1, cancellation);
            }
        }
        else
        {
            RunParallelChunksWithScratch(
                bookCount,
                chunkSize: 1,
                maxDegreeOfParallelism,
                cancellation,
                static () => 0,
                (b, _) =>
                {
                    int start = bookOffsets[b];
                    int count = bookOffsets[b + 1] - start;
                    bookBasePv[b] = count == 0 ? 0.0 : DeterministicBinary64.CanonicalSum(legBasePvs.AsSpan(start, count));
                    if (computeOptionBookBase)
                        optBookBase![b] = ReduceOptionBookBase(b, bookOffsets, legKinds, legBasePvs, bookBasePv, 1, cancellation);
                });
        }

        optionBookBasePv = optBookBase;
        return (legBasePvs, bookBasePv, new SoaWorkCounters(0, portfolio.BaseSideEvalCount, legCount, 0));
    }

    private static void EvaluateBaseLegChunk(
        int start,
        int end,
        MarketSlabView market,
        int[] legSinks,
        int[] legSrcs,
        int[] legTenors,
        double[] legScales,
        sbyte[] legSigns,
        FtrLegKind[] legKinds,
        int[] legOptIdxs,
        double[] prices,
        byte[] validMask,
        double[] dfs,
        double[] spreadVols,
        double[] taus,
        double[] strikes,
        OptionRight[] rights,
        double[] kirkLongVols,
        double[] kirkShortVols,
        double[] kirkCorrs,
        int optParamCount,
        bool hasBachelier,
        bool hasKirk,
        double[] legBasePvs)
    {
        for (int l = start; l < end; l++)
        {
            EvaluateSingleBaseLeg(
                l, market, legSinks, legSrcs, legTenors, legScales, legSigns, legKinds, legOptIdxs,
                prices, validMask, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs,
                optParamCount, hasBachelier, hasKirk, legBasePvs);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvaluateSingleBaseLeg(
        int l,
        MarketSlabView market,
        int[] legSinks,
        int[] legSrcs,
        int[] legTenors,
        double[] legScales,
        sbyte[] legSigns,
        FtrLegKind[] legKinds,
        int[] legOptIdxs,
        double[] prices,
        byte[] validMask,
        double[] dfs,
        double[] spreadVols,
        double[] taus,
        double[] strikes,
        OptionRight[] rights,
        double[] kirkLongVols,
        double[] kirkShortVols,
        double[] kirkCorrs,
        int optParamCount,
        bool hasBachelier,
        bool hasKirk,
        double[] legBasePvs)
    {
        int sink = legSinks[l];
        int src = legSrcs[l];
        if ((validMask[sink >> 3] & (1 << (sink & 7))) == 0)
            market.RequirePointValid(sink);
        if (src >= 0 && (validMask[src >> 3] & (1 << (src & 7))) == 0)
            market.RequirePointValid(src);

        var kind = legKinds[l];
        int optIdx = legOptIdxs[l];
        if (kind != FtrLegKind.LinearObligation)
        {
            if ((uint)optIdx >= (uint)optParamCount)
                throw new MarketDataException("option_inputs",
                    $"Option leg {l} OptionParamIndex {optIdx} is outside [0, {optParamCount}).");
            if (kind == FtrLegKind.BachelierSpreadOption && !hasBachelier)
                throw new MarketDataException("option_inputs",
                    $"BachelierSpreadOption leg {l} requires explicit SpreadVols in MarketSlabView.");
            if (kind == FtrLegKind.KirkSpreadOption)
            {
                if (!hasKirk)
                    throw new MarketDataException("spread_option_inputs",
                        $"KirkSpreadOption leg {l} requires explicit Kirk volatility and correlation arrays in MarketSlabView.");
                if (rights[optIdx] != OptionRight.Call)
                    throw new MarketDataException("unsupported_option_right",
                        $"KirkSpreadOption leg {l} supports OptionRight.Call only, got {rights[optIdx]}.");
            }
        }

        legBasePvs[l] = EvaluateLegBase(
            kind, sink, src, legTenors[l], legScales[l], legSigns[l], optIdx,
            prices, dfs, spreadVols, taus, strikes, rights, kirkLongVols, kirkShortVols, kirkCorrs);
    }

    private static double ReduceOptionBookBase(
        int b,
        int[] bookOffsets,
        FtrLegKind[] legKinds,
        double[] legBasePvs,
        double[] bookBasePv,
        int maxDegreeOfParallelism,
        CancellationToken cancellation)
    {
        int start = bookOffsets[b];
        int end = bookOffsets[b + 1];
        int optCount = 0;
        for (int l = start; l < end; l++)
            if (legKinds[l] != FtrLegKind.LinearObligation) optCount++;

        if (optCount == 0) return 0.0;
        if (optCount == end - start) return bookBasePv[b];

        var optVals = new double[optCount];
        int k = 0;
        for (int l = start; l < end; l++)
            if (legKinds[l] != FtrLegKind.LinearObligation) optVals[k++] = legBasePvs[l];
        return maxDegreeOfParallelism == 1
            ? DeterministicBinary64.CanonicalSum(optVals)
            : DeterministicBinary64.CanonicalSumParallel(optVals, maxDegreeOfParallelism, cancellation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double EvaluateLegBase(
        FtrLegKind kind,
        int sink,
        int src,
        int tenor,
        double scale,
        sbyte sign,
        int optIdx,
        double[] prices,
        double[] dfs,
        double[] spreadVols,
        double[] taus,
        double[] strikes,
        OptionRight[] rights,
        double[] kirkLongVols,
        double[] kirkShortVols,
        double[] kirkCorrs)
    {
        double pSink = prices[sink];
        double df = dfs[tenor];

        if (kind == FtrLegKind.LinearObligation)
        {
            double rawSpread = src >= 0 ? pSink - prices[src] : pSink;
            double signedSpread = sign > 0 ? rawSpread : -rawSpread;
            return DeterministicBinary64.RequireFinite(signedSpread * scale * df, "linear FTR leg PV");
        }

        if (kind == FtrLegKind.BachelierSpreadOption)
        {
            double rawSpread = src >= 0 ? pSink - prices[src] : pSink;
            double signedSpread = sign > 0 ? rawSpread : -rawSpread;
            double prem = DeterministicBinary64.BachelierOptionPrice(
                rights[optIdx], signedSpread, strikes[optIdx], spreadVols[optIdx], taus[optIdx], df);
            return DeterministicBinary64.RequireFinite(prem * scale, "Bachelier spread option PV");
        }

        // KirkSpreadOption
        double pSrc = prices[src];
        double longP = sign > 0 ? pSink : pSrc;
        double shortP = sign > 0 ? pSrc : pSink;
        double kirkPrem = DeterministicBinary64.KirkSpreadCallPrice(
            longP, shortP, strikes[optIdx], kirkLongVols[optIdx], kirkShortVols[optIdx], kirkCorrs[optIdx], taus[optIdx], df);
        return DeterministicBinary64.RequireFinite(kirkPrem * scale, "Kirk spread option PV");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double EvaluateLegShocked(
        FtrLegKind kind,
        int sink,
        int src,
        int tenor,
        double scale,
        sbyte sign,
        int optIdx,
        double dSink,
        double dSrc,
        double direction,
        double[] prices,
        double[] dfs,
        double[] spreadVols,
        double[] taus,
        double[] strikes,
        OptionRight[] rights,
        double[] kirkLongVols,
        double[] kirkShortVols,
        double[] kirkCorrs)
    {
        double pSink = prices[sink];
        double df = dfs[tenor];

        if (kind == FtrLegKind.LinearObligation)
        {
            if (dSink != 0.0)
                DeterministicBinary64.RequireFinite(pSink + direction * dSink, "shocked sink curve price");
            double rawSpread;
            double netRawShift;
            if (src >= 0)
            {
                double srcPrice = prices[src];
                if (dSrc != 0.0)
                    DeterministicBinary64.RequireFinite(srcPrice + direction * dSrc, "shocked source curve price");
                rawSpread = pSink - srcPrice;
                netRawShift = dSink - dSrc;
            }
            else
            {
                rawSpread = pSink;
                netRawShift = dSink;
            }
            double shiftedRaw = netRawShift == 0.0 ? rawSpread : rawSpread + direction * netRawShift;
            double signedSpread = sign > 0 ? shiftedRaw : -shiftedRaw;
            return DeterministicBinary64.RequireFinite(signedSpread * scale * df, "shocked linear FTR leg PV");
        }

        if (kind == FtrLegKind.BachelierSpreadOption)
        {
            if (dSink != 0.0)
                DeterministicBinary64.RequireFinite(pSink + direction * dSink, "shocked sink curve price");
            double rawSpread;
            double netRawShift;
            if (src >= 0)
            {
                double srcPrice = prices[src];
                if (dSrc != 0.0)
                    DeterministicBinary64.RequireFinite(srcPrice + direction * dSrc, "shocked source curve price");
                rawSpread = pSink - srcPrice;
                netRawShift = dSink - dSrc;
            }
            else
            {
                rawSpread = pSink;
                netRawShift = dSink;
            }
            double shiftedRaw = netRawShift == 0.0 ? rawSpread : rawSpread + direction * netRawShift;
            double signedSpread = sign > 0 ? shiftedRaw : -shiftedRaw;
            double prem = DeterministicBinary64.BachelierOptionPrice(
                rights[optIdx], signedSpread, strikes[optIdx], spreadVols[optIdx], taus[optIdx], df);
            return DeterministicBinary64.RequireFinite(prem * scale, "shocked Bachelier spread option PV");
        }

        // KirkSpreadOption depends on individual long and short price levels (not just their difference).
        double pSrc = prices[src];
        double longP = sign > 0 ? pSink + direction * dSink : pSrc + direction * dSrc;
        double shortP = sign > 0 ? pSrc + direction * dSrc : pSink + direction * dSink;
        double kirkPrem = DeterministicBinary64.KirkSpreadCallPrice(
            longP, shortP, strikes[optIdx], kirkLongVols[optIdx], kirkShortVols[optIdx], kirkCorrs[optIdx], taus[optIdx], df);
        return DeterministicBinary64.RequireFinite(kirkPrem * scale, "shocked Kirk spread option PV");
    }

    private static FtrSoaLadderResult AssembleBlackBoxLadder(
        PortfolioSoa portfolio,
        double[] bookBasePv,
        int[] shocks,
        double bumpSize,
        bool usedLinearAccelerator,
        bool enableCancellationSkipping,
        DeterministicBinary64Receipt receipt,
        SoaWorkCounters baseWork,
        ShockSlotOutput[] slotOutputs,
        bool captureDiagnostics)
    {
        int fCount = shocks.Length;
        var factorOffsets = new int[fCount + 1];
        int totalEntries = 0;
        int totalDiags = 0;
        int warningCount = 0;
        var totalWork = baseWork;

        for (int f = 0; f < fCount; f++)
        {
            ref readonly var s = ref slotOutputs[f];
            totalWork += s.Work;
            warningCount += s.WarningCount;
            totalEntries = checked(totalEntries + s.EntryCount);
            factorOffsets[f + 1] = totalEntries;
            if (captureDiagnostics && s.Diagnostics is not null)
                totalDiags = checked(totalDiags + s.Diagnostics.Length);
        }

        var entryBooks = new int[totalEntries];
        var entryDeltas = new double[totalEntries];
        var entryGammas = new double[totalEntries];
        var diagnostics = captureDiagnostics && totalDiags > 0 ? new SoaFactorBookDiagnostic[totalDiags] : [];
        int ePos = 0;
        int dPos = 0;

        for (int f = 0; f < fCount; f++)
        {
            ref readonly var s = ref slotOutputs[f];
            int count = s.EntryCount;
            for (int i = 0; i < count; i++)
            {
                var entry = s.GetEntry(i);
                entryBooks[ePos] = entry.BookIndex;
                entryDeltas[ePos] = entry.Delta;
                entryGammas[ePos] = entry.Gamma;
                ePos++;
            }
            if (captureDiagnostics && s.Diagnostics is { Length: > 0 } diags)
            {
                Array.Copy(diags, 0, diagnostics, dPos, diags.Length);
                dPos += diags.Length;
            }
        }

        return new FtrSoaLadderResult(
            portfolio.BookIds,
            ImmutableCollectionsMarshal.AsImmutableArray(bookBasePv),
            ImmutableCollectionsMarshal.AsImmutableArray(shocks),
            bumpSize,
            usedLinearAccelerator,
            enableCancellationSkipping,
            receipt,
            totalWork,
            warningCount,
            ImmutableCollectionsMarshal.AsImmutableArray(diagnostics),
            factorOffsets,
            entryBooks,
            entryDeltas,
            entryGammas);
    }

    private static FtrSoaLadderResult BuildEmptyLadder(
        PortfolioSoa portfolio,
        double[] bookBasePv,
        int[] shocks,
        double bumpSize,
        bool usedLinearAccelerator,
        bool enableCancellationSkipping,
        DeterministicBinary64Receipt receipt,
        SoaWorkCounters baseWork)
    {
        return new FtrSoaLadderResult(
            portfolio.BookIds,
            ImmutableCollectionsMarshal.AsImmutableArray(bookBasePv),
            ImmutableCollectionsMarshal.AsImmutableArray(shocks),
            bumpSize,
            usedLinearAccelerator,
            enableCancellationSkipping,
            receipt,
            baseWork,
            cancellationWarningCount: 0,
            ImmutableArray<SoaFactorBookDiagnostic>.Empty,
            new int[shocks.Length + 1],
            [],
            [],
            []);
    }

    private static DeterministicBinary64Receipt ValidateCommonInputs(
        MarketSlabView market,
        PortfolioSoa portfolio,
        string numericalPolicy,
        int maxDegreeOfParallelism,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (numericalPolicy != DeterministicBinary64.PolicyId)
            throw new MarketDataException("unsupported_numerical_policy",
                $"Unsupported numerical policy '{numericalPolicy ?? string.Empty}'. Specify '{DeterministicBinary64.PolicyId}' explicitly for SoA binary64 FTR calculation.");
        if (maxDegreeOfParallelism < 1)
            throw new MarketDataException("risk_policy", "Parallelism degree must be at least 1.");
        if (market is null)
            throw new MarketDataException("curve_grid_slab", "Supply a valid MarketSlabView.");
        if (portfolio is null)
            throw new MarketDataException("portfolio_context", "Supply a valid PortfolioSoa.");
        if (portfolio.NodeCount != market.NodeCount || portfolio.TenorCount != market.TenorCount)
            throw new MarketDataException("portfolio_grid_mismatch",
                $"PortfolioSoa grid ({portfolio.NodeCount} x {portfolio.TenorCount}) does not match MarketSlabView ({market.NodeCount} x {market.TenorCount}).");

        return new DeterministicBinary64Receipt(
            DeterministicBinary64.PolicyId,
            DeterministicBinary64.ReductionPolicyId,
            DeterministicBinary64.TranscendentalPolicyId,
            DeterministicBinary64.CancellationWarningDigitsThreshold,
            maxDegreeOfParallelism);
    }

    private static void ValidateBumpSize(double bumpSize)
    {
        DeterministicBinary64.RequireFinite(bumpSize, nameof(bumpSize));
        if (bumpSize <= 0.0)
            throw new MarketDataException("numeric_division", "Bump size must be strictly positive.");
        double twoH = 2.0 * bumpSize;
        double hSquared = bumpSize * bumpSize;
        if (!double.IsFinite(twoH) || !double.IsFinite(hSquared) || hSquared <= 0.0)
            throw new MarketDataException("risk_bump",
                $"Bump size {bumpSize:R} overflows or underflows finite-difference denominators (2*h={twoH:R}, h^2={hSquared:R}).");
    }

    private static int[] ValidateShockInputs(MarketSlabView market, ReadOnlySpan<int> shockedPoints, double bumpSize)
    {
        ValidateBumpSize(bumpSize);
        if (shockedPoints.IsEmpty) return [];

        int pointCount = market.PointCount;
        var seen = new byte[(pointCount + 7) / 8];
        var copy = new int[shockedPoints.Length];
        for (int i = 0; i < shockedPoints.Length; i++)
        {
            int pt = shockedPoints[i];
            market.RequirePointValid(pt);
            int byteIdx = pt >> 3;
            byte bit = (byte)(1 << (pt & 7));
            if ((seen[byteIdx] & bit) != 0)
                throw new MarketDataException("duplicate_shock_point",
                    $"Curve grid point {pt} appears more than once in shockedPoints.");
            seen[byteIdx] |= bit;
            copy[i] = pt;
        }
        return copy;
    }

    // Chunked Parallel.For with reusable per-worker scratch buffers, cancellation checks, and zero-allocation
    // deterministic lowest-index exception propagation (never wrapped in AggregateException).
    private static void RunParallelChunksWithScratch<TScratch>(
        int count,
        int chunkSize,
        int maxDegreeOfParallelism,
        CancellationToken cancellation,
        Func<TScratch> createScratch,
        Action<int, TScratch> body)
    {
        cancellation.ThrowIfCancellationRequested();
        if (count <= 0) return;
        int effectiveChunk = Math.Max(1, chunkSize);
        if (maxDegreeOfParallelism == 1 || count <= effectiveChunk)
        {
            var scratch = createScratch();
            for (int i = 0; i < count; i++)
            {
                if ((i & 127) == 0)
                    cancellation.ThrowIfCancellationRequested();
                body(i, scratch);
            }
            return;
        }

        int chunkCount = (count + effectiveChunk - 1) / effectiveChunk;
        int firstFailedIndex = int.MaxValue;
        Exception? firstFailure = null;
        object failureLock = new();
        try
        {
            Parallel.For(
                0,
                chunkCount,
                new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = cancellation },
                createScratch,
                (c, _, scratch) =>
                {
                    int start = c * effectiveChunk;
                    if (start >= Volatile.Read(ref firstFailedIndex)) return scratch;
                    int end = Math.Min(start + effectiveChunk, count);
                    int current = start;
                    try
                    {
                        for (int i = start; i < end; i++)
                        {
                            if (i >= Volatile.Read(ref firstFailedIndex)) break;
                            current = i;
                            body(i, scratch);
                        }
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        cancellation.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex)
                    {
                        lock (failureLock)
                        {
                            if (current < firstFailedIndex)
                            {
                                firstFailure = ex;
                                Volatile.Write(ref firstFailedIndex, current);
                            }
                        }
                    }
                    return scratch;
                },
                static _ => { });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            cancellation.ThrowIfCancellationRequested();
        }

        cancellation.ThrowIfCancellationRequested();
        if (firstFailure is not null)
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }
}
