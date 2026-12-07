using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Options;

public enum OptionRight { Call = 1, Put }

// The listed option terms the models support: American or European exercise into
// the underlying future. Anything else is rejected rather than priced as something
// it is not. The stated style selects the model (FuturesOptionModels).
public sealed record FuturesOptionTerms(OptionRight Right, ExactDecimal Strike, DateTimeOffset ExpiryAt, string ExerciseStyle, string SettlementMethod)
{
    public const string American = "american";
    public const string European = "european";
    public OptionRight Right { get; } = Enum.IsDefined(Right) ? Right
        : throw new MarketDataException("option_terms", $"Unsupported option right {(int)Right}.");
    public string ExerciseStyle { get; } = ExerciseStyle is American or European ? ExerciseStyle
        : throw new MarketDataException("option_terms", $"Unsupported exercise style '{ExerciseStyle}'; only {American} and {European} are supported.");
    public string SettlementMethod { get; } = SettlementMethod == "exercise_into_future" ? SettlementMethod
        : throw new MarketDataException("option_terms", $"Unsupported settlement method '{SettlementMethod}'; only exercise_into_future is supported.");

    // What exercise at this futures price pays per unit of quote, undiscounted.
    public LatticeDecimal Intrinsic(LatticeDecimal futures)
    {
        var strike = LatticeDecimal.From(Strike);
        return LatticeDecimal.Max(Right == OptionRight.Call ? futures - strike : strike - futures, default);
    }
}

// How a tree is laid out against the futures price and the strike, or that the policy's model has none.
public enum OptionLattice
{
    // Cox-Ross-Rubinstein: levels a constant factor apart around the futures price. The tree is rebuilt around each
    // scenario price, so a level crosses the strike once per price step and the value bends there.
    RebuiltAroundFutures = 1,
    // Leisen-Reimer: an odd number of steps whose two middle terminal nodes lie either side of the strike at every
    // futures price, so no level crosses it.
    CentredOnStrike,
    // No tree: a formula in closed form, smooth in the futures price.
    ClosedForm,
}

// Lattice, Steps and DayCount drive the tree; the volatility bracket and MaxIterations
// are the implied-volatility solver's limits. PriceTolerance (price units per unit
// of quote) is the step-count stability tolerance: on the convergence cases the
// pinned tree agrees with a tree of four times the steps within it. It is neither
// an accuracy bound (see AmericanFuturesOptionModel) nor the calibration round-trip
// bound, which is half the series' clearing increment. A formula has no steps and
// no step tolerance.
public sealed record OptionNumericalPolicy(
    string Id, OptionLattice Lattice, int Steps, string DayCount, LatticeDecimal VolatilityMin, LatticeDecimal VolatilityMax,
    LatticeDecimal PriceTolerance, int MaxIterations)
{
    // How far below the selected curve's discount factor the one a settlement implies may lie. Stated by a policy whose
    // zero-volatility value is discounted; a tree's is undiscounted intrinsic and states none.
    public LatticeDecimal? DiscountTolerance { get; init; }
}

public static class OptionNumericalPolicies
{
    public const string ActualOver365FixedInstant = "act_365_fixed_instant_v1";
    public const string CoxRossRubinstein = "american_futures_option_crr_v1";
    public const string LeisenReimer = "american_futures_option_leisen_reimer_v1";
    public const string Black76 = "european_futures_option_black76_v1";

    // Chosen from convergence evidence over the Black-76 oracle cases:
    // - 400 steps bound |tree - Black-76| by F*sigma*sqrt(T)/3200. Observed errors
    //   are at most 0.00019 at gas-level, 0.003 at crude-level and 0.05 at the
    //   high-corner cases (F*sigma*sqrt(T) up to 400). Doubling the steps halves the
    //   bound at four times the cost.
    // - PriceTolerance 0.005 is half the NYMEX CL clearing increment (0.01 USD/bbl);
    //   |V(400) - V(1600)| is at most 0.0031 on the convergence cases.
    // - The bracket [0.01, 3] reaches high short-dated energy volatilities; its top
    //   is limited by the tree's range, which at 400 steps needs
    //   ln F + 20*sigma*sqrt(T) <= 55.26.
    // - 30 bisection halvings narrow the bracket to 2.8e-9, so a vega below 100 per
    //   unit volatility leaves a residual under 3e-7.
    // - Instrument PVs round the 30-digit unit price once, half-even, to the 18-digit
    //   working scale before applying the contract multiplier (FuturesOptionInstrument.PV).
    private static readonly OptionNumericalPolicy CrrV1 = new(
        CoxRossRubinstein, OptionLattice.RebuiltAroundFutures, 400, ActualOver365FixedInstant,
        LatticeDecimal.Parse("0.01"), LatticeDecimal.Parse("3"), LatticeDecimal.Parse("0.005"), 30);

    // The strike-centred tree keeps the day count, the bracket and the iteration limit. From the same oracle cases:
    // - 401 steps bound |tree - Black-76| at a unit discount by 0.025*F*sigma*sqrt(T)/401^2, a two-thousandth of the
    //   rebuilt tree's bound. The step count is odd: the strike lies between the two middle terminal nodes.
    // - PriceTolerance 0.01 is one NYMEX CL clearing increment; |V(401) - V(1605)| is 0.0060 for one put far in the
    //   money under a discount of 0.9 and under 0.001 on the other convergence cases.
    // - The bracket's top is limited by the tree's range, which has no closed form here (ImpliedVolatility).
    private static readonly OptionNumericalPolicy LeisenReimerV1 = new(
        LeisenReimer, OptionLattice.CentredOnStrike, 401, ActualOver365FixedInstant,
        LatticeDecimal.Parse("0.01"), LatticeDecimal.Parse("3"), LatticeDecimal.Parse("0.01"), 30);

    // The Black-76 formula (EuropeanFuturesOptionModel) keeps the day count, the bracket and the iteration limit. It has
    // no lattice, so no steps, no step tolerance and no range that lowers the bracket's top.
    // - DiscountTolerance 0.005: a settlement is struck with the market's discounting, not the selected curve's, so far
    //   in the money it can lie below the curve's discount times intrinsic. 0.005 admits a rate 0.5% a year above the
    //   curve's for a year, or 2% for a quarter (EuropeanFuturesOptionChecks).
    private static readonly OptionNumericalPolicy Black76V1 = new(
        Black76, OptionLattice.ClosedForm, 0, ActualOver365FixedInstant,
        LatticeDecimal.Parse("0.01"), LatticeDecimal.Parse("3"), LatticeDecimal.Parse("0"), 30) { DiscountTolerance = LatticeDecimal.Parse("0.005") };

    public static OptionNumericalPolicy Require(string id) => id switch
    {
        CoxRossRubinstein => CrrV1,
        LeisenReimer => LeisenReimerV1,
        Black76 => Black76V1,
        _ => throw new MarketDataException("option_numerical_policy", $"Unknown option numerical policy '{id}'."),
    };
}

internal enum FuturesOptionState { Alive, Exercised }

// Per-calibration-pass cache of immutable rebuilt futures lattices. A Cox-Ross-Rubinstein
// tree depends only on (futures, volatility, years, discountToExpiry, steps) — never on strike
// or option right — so calibrating many strikes on one underlying expiry reuses identical
// lattices (including shared bisection trial volatilities) with bit-for-bit identical results.
// Scoped strictly to one calibration pass; never retained globally across calls or snapshots.
public sealed class OptionLatticeCache
{
    private readonly ConcurrentDictionary<(LatticeDecimal Futures, LatticeDecimal Volatility, LatticeDecimal Years, LatticeDecimal DiscountToExpiry, int Steps), Lazy<ILattice>> entries = new();

    internal ILattice GetOrAdd(LatticeDecimal futures, LatticeDecimal volatility, LatticeDecimal years, LatticeDecimal discountToExpiry, int steps, Func<ILattice> factory)
    {
        var key = (futures, volatility, years, discountToExpiry, steps);
        var lazy = entries.GetOrAdd(key, _ => new Lazy<ILattice>(factory, LazyThreadSafetyMode.ExecutionAndPublication));
        try { return lazy.Value; }
        catch
        {
            entries.TryRemove(new KeyValuePair<(LatticeDecimal, LatticeDecimal, LatticeDecimal, LatticeDecimal, int), Lazy<ILattice>>(key, lazy));
            throw;
        }
    }

    internal int Count => entries.Count;
}

internal interface IBinomialLattice : ILattice
{
    LatticeDecimal Up { get; }
    LatticeDecimal Down { get; }
    LatticeDecimal StepDiscount { get; }
}

// A binomial tree on the futures price with zero drift, valued by backward induction
// with an early-exercise decision at every node. The numerical policy names the tree.
// Rebuilt around the futures price (Cox-Ross-Rubinstein): at a unit discount,
// |value - Black-76| <= 0.125 * F * sigma * sqrt(T) / Steps over the oracle cases
// (largest observed ratio 0.0996, at the money, which is CRR's leading error term
// 1/(4*sqrt(2*pi))). Centred on the strike (Leisen-Reimer): see StrikeCentredLattice.
public static class AmericanFuturesOptionModel
{
    private static readonly LatticeDecimal Zero = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal One = LatticeDecimal.Parse("1");
    private static readonly LatticeDecimal TicksPerYear = Integer(365 * TimeSpan.TicksPerDay);

    // Exact elapsed time between the two instants (100 ns resolution) over a
    // 365-day year, rounded once to 30 digits.
    public static LatticeDecimal YearFraction(DateTimeOffset valuationAt, DateTimeOffset expiryAt, OptionNumericalPolicy policy)
    {
        if (policy.DayCount != OptionNumericalPolicies.ActualOver365FixedInstant)
            throw new MarketDataException("option_numerical_policy", $"Unsupported day count '{policy.DayCount}'.");
        if (valuationAt >= expiryAt)
            throw new MarketDataException("option_expired", $"Valuation at {valuationAt:O} is not before expiry at {expiryAt:O}.");
        return Integer((expiryAt - valuationAt).Ticks) / TicksPerYear;
    }

    // Value per unit of quote, before the contract multiplier.
    public static LatticeDecimal UnitPrice(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal volatility,
        LatticeDecimal discountToExpiry, DateTimeOffset valuationAt, OptionNumericalPolicy policy, CancellationToken ct) =>
        UnitPrice(terms, futures, volatility, discountToExpiry, valuationAt, policy, ct, latticeCache: null);

    internal static LatticeDecimal UnitPrice(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal volatility,
        LatticeDecimal discountToExpiry, DateTimeOffset valuationAt, OptionNumericalPolicy policy, CancellationToken ct,
        OptionLatticeCache? latticeCache) =>
        Solve(terms, futures, volatility, discountToExpiry, valuationAt, policy, recordDecisions: false, ct, latticeCache).Root;

    internal static InductionResult<FuturesOptionState> Solve(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal volatility,
        LatticeDecimal discountToExpiry, DateTimeOffset valuationAt, OptionNumericalPolicy policy, bool recordDecisions, CancellationToken ct,
        OptionLatticeCache? latticeCache = null)
    {
        var lattice = CreateLattice(terms, futures, volatility, discountToExpiry, valuationAt, policy, latticeCache);
        if (!recordDecisions && lattice is IBinomialLattice binomial &&
            binomial.Up.CompareTo(Zero) >= 0 && binomial.Down.CompareTo(Zero) >= 0 &&
            binomial.Up + binomial.Down == One && binomial.StepDiscount.CompareTo(Zero) >= 0 &&
            binomial.StepDiscount.CompareTo(One) <= 0)
            return new(SolveFast(terms, binomial, ct), null);
        return SolveReference(terms, lattice, recordDecisions, ct);
    }

    private const ulong Base15 = 1_000_000_000_000_000UL;
    private static readonly UInt128 Scale128 = (UInt128)Base15 * Base15;
    private static readonly UInt128 HalfScale128 = Scale128 >> 1;
    // Maximum scaled price admitted to the stack UInt128 fast path (10^7 at 30 fractional digits = 10^37).
    // Even for a <= 2 * SmallBound, aHi * b0 + a0 * b1 + c1 < 2 * SmallBound + 10^30 + 10^15 < 2.01e37 << UInt128.MaxValue (3.40e38).
    private static readonly UInt128 SmallBound = (UInt128)10_000_000UL * Scale128;

    // Exact bit-for-bit half-to-even rounding of (a * b) / 10^30 for 0 <= a <= 2 * SmallBound and 0 <= b <= 10^30,
    // where b = b1 * 10^15 + b0.
    internal static UInt128 MultiplyUnit(UInt128 a, UInt128 b1, UInt128 b0)
    {
        if (a == 0) return 0;
        if (b1 == Base15 && b0 == 0) return a;
        var (aHi, a0) = UInt128.DivRem(a, Base15);
        var (c1, r0) = UInt128.DivRem(a0 * b0, Base15);
        var (c2, r1) = UInt128.DivRem(aHi * b0 + a0 * b1 + c1, Base15);
        var quotient = aHi * b1 + c2;
        var remainder = r1 * Base15 + r0;
        if (remainder > HalfScale128 || (remainder == HalfScale128 && (quotient & 1) != 0))
            quotient++;
        return quotient;
    }

    // Exact bit-for-bit equivalent of BackwardInduction.Solve(lattice, AmericanOption, ct, recordDecisions: false).
    // Because the Exercised state is identically zero everywhere, only Alive values are rolled back in-place.
    private static LatticeDecimal SolveFast(FuturesOptionTerms terms, IBinomialLattice lattice, CancellationToken ct)
    {
        var steps = lattice.Steps;
        var strike = LatticeDecimal.From(terms.Strike);
        var isCall = terms.Right == OptionRight.Call;
        if (lattice is FuturesLattice rebuilt && TrySolveSmallRebuilt(rebuilt, strike, isCall, ct, out var smallRoot))
            return smallRoot;
        var values = new LatticeDecimal[steps + 1];
        for (var node = 0; node <= steps; node++)
        {
            var underlying = lattice.Underlying(steps, node);
            var intrinsic = isCall ? underlying - strike : strike - underlying;
            values[node] = intrinsic.CompareTo(Zero) > 0 ? intrinsic : Zero;
        }
        var up = lattice.Up;
        var down = lattice.Down;
        var discount = lattice.StepDiscount;
        for (var step = steps - 1; step >= 0; step--)
        {
            ct.ThrowIfCancellationRequested();
            for (var node = 0; node <= step; node++)
            {
                var v0 = values[node];
                var v1 = values[node + 1];
                var continuation = v0.ScaledInteger.IsZero && v1.ScaledInteger.IsZero
                    ? Zero
                    : discount * (up * v0 + down * v1);
                var underlying = lattice.Underlying(step, node);
                var intrinsic = isCall ? underlying - strike : strike - underlying;
                if (intrinsic.CompareTo(Zero) < 0) intrinsic = Zero;
                values[node] = intrinsic.CompareTo(continuation) > 0 ? intrinsic : continuation;
            }
        }
        return values[0];
    }

    private static bool TrySolveSmallRebuilt(FuturesLattice lattice, LatticeDecimal strike, bool isCall, CancellationToken ct, out LatticeDecimal root)
    {
        root = default;
        if (strike.ScaledInteger.Sign < 0 || strike.ScaledInteger > SmallBound) return false;
        if (lattice.SmallLevels is not { } levels) return false;
        if (isCall && !lattice.AllLevelsSmall) return false;
        var strikeScaled = (UInt128)strike.ScaledInteger;
        var steps = lattice.Steps;
        var values = new UInt128[steps + 1];
        for (var node = 0; node <= steps; node++)
        {
            var u = levels[2 * (steps - node)];
            values[node] = isCall ? (u > strikeScaled ? u - strikeScaled : 0) : (strikeScaled > u ? strikeScaled - u : 0);
        }
        var (up1, up0, down1, down0, disc1, disc0) = lattice.SmallWeights;
        for (var step = steps - 1; step >= 0; step--)
        {
            ct.ThrowIfCancellationRequested();
            var levelBase = step + steps;
            for (var node = 0; node <= step; node++)
            {
                var v0 = values[node];
                var v1 = values[node + 1];
                UInt128 continuation;
                if (v0 == 0 && v1 == 0)
                {
                    continuation = 0;
                }
                else
                {
                    var expected = MultiplyUnit(v0, up1, up0) + MultiplyUnit(v1, down1, down0);
                    continuation = MultiplyUnit(expected, disc1, disc0);
                }
                var u = levels[levelBase - 2 * node];
                var intrinsic = isCall ? (u > strikeScaled ? u - strikeScaled : 0) : (strikeScaled > u ? strikeScaled - u : 0);
                values[node] = intrinsic > continuation ? intrinsic : continuation;
            }
        }
        root = LatticeDecimal.FromScaledInteger(values[0]);
        return true;
    }

    // Composite contracts retain this exact selected reference process and its
    // stopping decisions rather than recreating a second approximation.
    internal static ILattice CreateLattice(FuturesOptionTerms terms,LatticeDecimal futures,LatticeDecimal volatility,
        LatticeDecimal discountToExpiry,DateTimeOffset valuationAt,OptionNumericalPolicy policy,OptionLatticeCache? latticeCache=null)
    {
        var years = ValidateInputs(terms, futures, discountToExpiry, valuationAt, policy);
        RequirePositive(volatility, "volatility");
        var strike = LatticeDecimal.From(terms.Strike);
        if (policy.Lattice == OptionLattice.CentredOnStrike)
            return new StrikeCentredLattice(futures, strike, volatility, years, discountToExpiry, policy.Steps);
        return latticeCache is null
            ? new FuturesLattice(futures, volatility, years, discountToExpiry, policy.Steps)
            : latticeCache.GetOrAdd(futures, volatility, years, discountToExpiry, policy.Steps,
                () => new FuturesLattice(futures, volatility, years, discountToExpiry, policy.Steps));
    }
    internal static InductionResult<FuturesOptionState> SolveReference(FuturesOptionTerms terms,ILattice lattice,bool recordDecisions,CancellationToken ct)=>
        BackwardInduction.Solve(lattice,new AmericanOption(terms.Right,LatticeDecimal.From(terms.Strike)),ct,recordDecisions);

    // The checks on everything but volatility, shared with the implied-volatility
    // solver so that both reject the same inputs with the same codes. Returns the
    // year fraction to expiry.
    internal static LatticeDecimal ValidateInputs(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal discountToExpiry,
        DateTimeOffset valuationAt, OptionNumericalPolicy policy)
    {
        if (terms.ExerciseStyle != FuturesOptionTerms.American)
            throw new MarketDataException("option_terms", $"The tree prices American exercise only; the series states '{terms.ExerciseStyle}'.");
        RequireMarketInputs(terms, futures, discountToExpiry);
        RequireSteps(policy);
        return YearFraction(valuationAt, terms.ExpiryAt, policy);
    }

    // The prices and the discount factor every option model needs, whatever its style.
    internal static void RequireMarketInputs(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal discountToExpiry)
    {
        RequirePositive(futures, "futures price");
        RequirePositive(LatticeDecimal.From(terms.Strike), "strike");
        RequirePositive(discountToExpiry, "discount factor");
        if (discountToExpiry.CompareTo(One) > 0)
            throw new MarketDataException("option_input", $"The discount factor {discountToExpiry} must not exceed 1.");
    }

    internal static void RequirePositive(LatticeDecimal value, string name)
    {
        if (value.CompareTo(Zero) <= 0)
            throw new MarketDataException("option_input", $"The {name} must be positive; got {value}.");
    }

    internal static LatticeDecimal Integer(long value) => LatticeDecimal.Parse(value.ToString(CultureInfo.InvariantCulture));

    // The lattice's log step: sigma * sqrt(T / Steps).
    private static LatticeDecimal Spread(LatticeDecimal volatility, LatticeDecimal years, int steps) =>
        volatility * (years / Integer(steps)).Sqrt();

    // The move of the futures price across which the tree's value repeats its pattern, at this futures price, or null
    // where it has none. A second difference of the value is meaningful only across whole steps of this size.
    //
    // A tree rebuilt around the futures price has levels a factor exp(2 * spread) apart, so its value is piecewise
    // linear in the futures price. It bends where a level crosses the strike, once per such factor, and, under
    // discounting, at far smaller bends where an exercise decision changes.
    //
    // A tree centred on the strike has no strike crossing. At a unit discount nothing is exercised early, its value is
    // smooth in the futures price and it has no step. Under discounting the exercise boundary crosses its levels as the
    // price moves, which leaves an oscillation of about one level spacing, a factor u/d: a twentieth to a fiftieth of
    // the rebuilt tree's on the options measured, and enough to spoil a second difference inside one spacing for an
    // option in the money.
    public static LatticeDecimal? PriceStep(FuturesOptionTerms terms, LatticeDecimal futures, LatticeDecimal volatility,
        LatticeDecimal discountToExpiry, DateTimeOffset valuationAt, OptionNumericalPolicy policy)
    {
        var years = ValidateInputs(terms, futures, discountToExpiry, valuationAt, policy);
        RequirePositive(volatility, "volatility");
        if (policy.Lattice == OptionLattice.CentredOnStrike)
            return discountToExpiry == One ? null
                : StrikeCentredLattice.LevelSpacing(futures, LatticeDecimal.From(terms.Strike), volatility, years, policy.Steps);
        var spread = Spread(volatility, years, policy.Steps);
        return futures * ((spread + spread).Exp() - One);
    }

    private static void RequireSteps(OptionNumericalPolicy policy)
    {
        if (!Enum.IsDefined(policy.Lattice))
            throw new MarketDataException("option_numerical_policy", $"Unsupported lattice {(int)policy.Lattice}.");
        if (policy.Lattice == OptionLattice.ClosedForm)
            throw new MarketDataException("option_numerical_policy", $"Policy '{policy.Id}' names a formula; the tree needs a lattice.");
        if (policy.Steps < 1)
            throw new MarketDataException("option_numerical_policy", $"The policy needs at least one step; got {policy.Steps}.");
        if (policy.Lattice == OptionLattice.CentredOnStrike && policy.Steps % 2 == 0)
            throw new MarketDataException("option_numerical_policy", $"A tree centred on the strike needs an odd number of steps; got {policy.Steps}.");
    }

    // Recombining tree: node i at step k has had i down moves, so its futures price
    // is F*exp((k-2i)*s) with s = sigma*sqrt(T/n). The 2n+1 distinct levels are
    // each one Exp of a scaled log rather than a power of u, so a level's error is
    // F*exp(j*s) * |j| * e(s) plus 2 units of the 30th digit, where e(s) is the
    // absolute error of s (about 0.25e-30*sigma/sqrt(dt) + 1e-30); no error builds
    // up across steps. p = (1-d)/(u-d) and the down probability 1-p is formed by
    // subtraction, so successors sum to exactly 1. The tree needs
    // ln F + n*s <= 55.26 (the Exp range); wider trees raise numeric_range.
    private sealed class FuturesLattice : IBinomialLattice
    {
        private readonly LatticeDecimal[] levels;
        private readonly UInt128[]? smallLevels;
        private readonly bool allLevelsSmall;
        private readonly (UInt128 Up1, UInt128 Up0, UInt128 Down1, UInt128 Down0, UInt128 Disc1, UInt128 Disc0) smallWeights;
        private (int Node,LatticeDecimal Probability)[][]? successors;
        private readonly LatticeDecimal up, down, discount;

        public FuturesLattice(LatticeDecimal futures, LatticeDecimal volatility, LatticeDecimal years, LatticeDecimal discountToExpiry, int steps)
        {
            Steps = steps;
            var spread = Spread(volatility, years, steps);
            var u = spread.Exp();
            var d = One / u;
            up = (One - d) / (u - d);
            down = One - up;
            discount = (discountToExpiry.Ln() / Integer(steps)).Exp();
            levels = new LatticeDecimal[2 * steps + 1];
            var fitsSmall = up.CompareTo(Zero) >= 0 && down.CompareTo(Zero) >= 0 &&
                up + down == One && discount.CompareTo(Zero) >= 0 && discount.CompareTo(One) <= 0;
            var candidateSmall = fitsSmall ? new UInt128[2 * steps + 1] : null;
            var allSmall = fitsSmall;
            void RecordLevel(int idx, LatticeDecimal level)
            {
                levels[idx] = level;
                if (candidateSmall is not null)
                {
                    var s = level.ScaledInteger;
                    if (s.Sign < 0)
                    {
                        candidateSmall = null;
                        allSmall = false;
                    }
                    else if (s > SmallBound)
                    {
                        // Puts with strike <= SmallBound always have zero intrinsic above SmallBound;
                        // clamping to SmallBound + 1 preserves exact put payoffs while calls check AllLevelsSmall.
                        candidateSmall[idx] = SmallBound + 1;
                        allSmall = false;
                    }
                    else
                    {
                        candidateSmall[idx] = (UInt128)s;
                    }
                }
            }
            var useBinary = steps <= 10_000 && LatticeDecimal.CanUseExpBinary(spread);
            if (useBinary)
            {
                var stepNeg = LatticeDecimal.ExpBinary(Zero - spread);
                var curNeg = stepNeg;
                for (var j = 1; j <= steps; j++)
                {
                    if (j > 1) curNeg = LatticeDecimal.MultiplyBinary(curNeg, stepNeg);
                    var arg = LatticeDecimal.FromScaledInteger(-j * spread.ScaledInteger);
                    var expVal = LatticeDecimal.TryExpFromBinary(curNeg, arg, out var fast) ? fast : arg.Exp();
                    RecordLevel(steps - j, futures * expVal);
                }
                RecordLevel(steps, futures);
                var stepPos = LatticeDecimal.ExpBinary(spread);
                var curPos = stepPos;
                for (var j = 1; j <= steps; j++)
                {
                    if (j > 1) curPos = LatticeDecimal.MultiplyBinary(curPos, stepPos);
                    var arg = LatticeDecimal.FromScaledInteger(j * spread.ScaledInteger);
                    var expVal = LatticeDecimal.TryExpFromBinary(curPos, arg, out var fast) ? fast : arg.Exp();
                    RecordLevel(steps + j, futures * expVal);
                }
            }
            else
            {
                for (var j = -steps; j <= steps; j++)
                {
                    var level = j == 0 ? futures : futures * (Integer(j) * spread).Exp();
                    RecordLevel(j + steps, level);
                }
            }
            if (candidateSmall is not null)
            {
                smallLevels = candidateSmall;
                allLevelsSmall = allSmall;
                var (up1, up0) = UInt128.DivRem((UInt128)up.ScaledInteger, Base15);
                var (down1, down0) = UInt128.DivRem((UInt128)down.ScaledInteger, Base15);
                var (disc1, disc0) = UInt128.DivRem((UInt128)discount.ScaledInteger, Base15);
                smallWeights = (up1, up0, down1, down0, disc1, disc0);
            }
        }

        public int Steps { get; }
        public LatticeDecimal Up => up;
        public LatticeDecimal Down => down;
        public LatticeDecimal StepDiscount => discount;
        public UInt128[]? SmallLevels => smallLevels;
        public bool AllLevelsSmall => allLevelsSmall;
        public (UInt128 Up1, UInt128 Up0, UInt128 Down1, UInt128 Down0, UInt128 Disc1, UInt128 Disc0) SmallWeights => smallWeights;
        public int Nodes(int step) => step + 1;
        public LatticeDecimal Underlying(int step, int node) => levels[step - 2 * node + Steps];
        public (int Node, LatticeDecimal Probability)[] Next(int step, int node)
        {
            var existing = Volatile.Read(ref successors);
            if (existing is null)
            {
                var built = new (int Node, LatticeDecimal Probability)[Steps][];
                for (var i = 0; i < Steps; i++) built[i] = [(i, up), (i + 1, down)];
                existing = Interlocked.CompareExchange(ref successors, built, null) ?? built;
            }
            return existing[node];
        }
        public LatticeDecimal Discount(int step) => discount;
    }

    // Holding is declared before exercising, so a tie keeps the option alive.
    // Exercising pays intrinsic value and leaves nothing behind.
    private sealed class AmericanOption(OptionRight right, LatticeDecimal strike) : IInductionContract<FuturesOptionState>
    {
        private static readonly ImmutableArray<InductionDecision<FuturesOptionState>> Spent = [new("hold", Zero, FuturesOptionState.Exercised)];
        private static readonly InductionDecision<FuturesOptionState> Hold = new("hold", Zero, FuturesOptionState.Alive);
        private static readonly ImmutableArray<InductionDecision<FuturesOptionState>> ZeroIntrinsic = [Hold,new("exercise",Zero,FuturesOptionState.Exercised)];

        public ImmutableArray<FuturesOptionState> States { get; } = [FuturesOptionState.Alive, FuturesOptionState.Exercised];

        public LatticeDecimal Terminal(LatticeDecimal underlying, FuturesOptionState state) =>
            state == FuturesOptionState.Alive ? Intrinsic(underlying) : Zero;

        public ImmutableArray<InductionDecision<FuturesOptionState>> Decisions(int step, LatticeDecimal underlying, FuturesOptionState state)
        {
            if(state==FuturesOptionState.Exercised)return Spent;
            var intrinsic=Intrinsic(underlying);
            return intrinsic==Zero?ZeroIntrinsic:[Hold,new("exercise",intrinsic,FuturesOptionState.Exercised)];
        }

        private LatticeDecimal Intrinsic(LatticeDecimal underlying) =>
            LatticeDecimal.Max(right == OptionRight.Call ? underlying - strike : strike - underlying, Zero);
    }
}
