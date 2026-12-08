using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace OpenEtrm.MarketData.Options;

/// <summary>Explicit arbitrage check policy on a volatility surface definition (D512 Increment 6).</summary>
public static class VolArbitragePolicies
{
    public const string Report = "report";
    public const string Refuse = "refuse";
    public static readonly ImmutableArray<string> Supported = [Report, Refuse];

    public static string? ValidateOptional(string? policy)
    {
        if (policy is null) return null;
        if (policy is Report or Refuse) return policy;
        throw new MarketDataException("vol_surface_definition",
            $"Unsupported arbitrage check policy '{policy}'; choose '{Report}' or '{Refuse}'.");
    }

    /// <summary>
    /// Validates the definition's arbitrage check policy for the selected model.
    /// Raw SVI requires an explicit choice ('report' or 'refuse'); pre-existing quadratic definitions may leave it null.
    /// </summary>
    public static string? ValidateForModel(string modelId, string? policy)
    {
        var validated = ValidateOptional(policy);
        if (modelId == VolModels.SviRaw && validated is null)
            throw new MarketDataException("vol_arbitrage_policy_required",
                $"Raw SVI requires an explicit arbitrage check policy ('{Report}' or '{Refuse}').");
        return validated;
    }
}

/// <summary>One structured static-arbitrage violation detected on a volatility surface (D512 Increment 6).</summary>
public sealed record SurfaceArbitrageViolation
{
    public string Kind { get; init; }
    public string UnderlyingCode { get; init; }
    public DateTimeOffset ExpiryAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LaterExpiryAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OptionRight? Right { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<ExactDecimal>? Strikes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LatticeDecimal? LogMoneyness { get; init; }
    public LatticeDecimal MetricValue { get; init; }
    public LatticeDecimal BoundValue { get; init; }
    public string Detail { get; init; }

    public SurfaceArbitrageViolation(
        string kind,
        string underlyingCode,
        DateTimeOffset expiryAt,
        DateTimeOffset? laterExpiryAt,
        OptionRight? right,
        ImmutableArray<ExactDecimal>? strikes,
        LatticeDecimal? logMoneyness,
        LatticeDecimal metricValue,
        LatticeDecimal boundValue,
        string detail)
    {
        Kind = kind;
        UnderlyingCode = underlyingCode;
        ExpiryAt = expiryAt;
        LaterExpiryAt = laterExpiryAt;
        Right = right;
        Strikes = strikes;
        LogMoneyness = logMoneyness;
        MetricValue = metricValue;
        BoundValue = boundValue;
        Detail = detail;
    }

    [JsonConstructor]
    public SurfaceArbitrageViolation(
        string kind,
        string underlyingCode,
        DateTimeOffset expiryAt,
        LatticeDecimal metricValue,
        LatticeDecimal boundValue,
        string detail,
        DateTimeOffset? laterExpiryAt = null,
        OptionRight? right = null,
        ImmutableArray<ExactDecimal>? strikes = null,
        LatticeDecimal? logMoneyness = null)
        : this(kind, underlyingCode, expiryAt, laterExpiryAt, right, strikes, logMoneyness, metricValue, boundValue, detail)
    {
    }
}

/// <summary>Structured arbitrage check receipt retained on a fitted volatility surface revision (D512 Increment 6).</summary>
public sealed record SurfaceArbitrageReport(
    string Policy,
    string Status,
    bool DiscreteButterflyChecked,
    bool ContinuousButterflyChecked,
    int SameUnderlyingCalendarPairsChecked,
    int ViolationCount,
    ImmutableArray<SurfaceArbitrageViolation> Violations);

/// <summary>
/// Deterministic static-arbitrage diagnostics and refusal enforcement for volatility surfaces (D512 Increment 6):
/// 1. Discrete call/put spread monotonicity and butterfly convexity across listed strikes (any exercise style, any grid),
///    plus European put-call parity OTM call-strip monotonicity and convexity straddling the forward when solver policy is Black-76.
/// 2. Continuous Gatheral butterfly density g(k) >= 0 and Raw SVI Roger Lee wing bound b*(1+|rho|) <= 2
///    for smooth European parameterizations.
/// 3. Calendar monotonicity checks ONLY between slices sharing one exact underlying future (serial / weekly options),
///    spanning intermediate gap expiries or missing strikes; seasonal volatility differences across distinct delivery months
///    are never treated as calendar arbitrage.
/// </summary>
public static class VolSurfaceArbitrage
{
    public const string CleanStatus = "clean";
    public const string ViolationsReportedStatus = "violations_reported";
    public const string ViolationsRefusedStatus = "violations_refused";

    private static readonly LatticeDecimal Zero = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal One = LatticeDecimal.Parse("1");
    private static readonly LatticeDecimal Two = LatticeDecimal.Parse("2");
    private static readonly LatticeDecimal Four = LatticeDecimal.Parse("4");
    private static readonly LatticeDecimal Quarter = LatticeDecimal.Parse("0.25");

    /// <summary>Evaluates all applicable static-arbitrage checks for a fitted volatility surface.</summary>
    public static SurfaceArbitrageReport Check(
        VolSurfaceResult surface, IVolModel model, string solverPolicy, string arbitragePolicy)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(model);
        var policy = VolArbitragePolicies.ValidateOptional(arbitragePolicy)
            ?? throw new MarketDataException("vol_arbitrage_policy_required", "Select an explicit arbitrage check policy ('report' or 'refuse').");
        var isEuropean = solverPolicy == OptionNumericalPolicies.Black76;
        if (!isEuropean && solverPolicy != OptionNumericalPolicies.CoxRossRubinstein)
            throw new MarketDataException("vol_surface_solver_policy", $"Unsupported option solver policy '{solverPolicy}'.");

        var violations = ImmutableArray.CreateBuilder<SurfaceArbitrageViolation>();
        var liveExpiries = surface.Expiries
            .Where(e => e.Status != "option_expired")
            .OrderBy(e => e.ExpiryAt)
            .ThenBy(e => e.UnderlyingCode, StringComparer.Ordinal)
            .ToArray();

        var seriesByExpiry = surface.Series
            .GroupBy(s => (s.Series.ExpiryAt.ToUniversalTime(), s.Series.UnderlyingCode))
            .ToDictionary(g => g.Key, g => g.ToArray());

        var discreteChecked = false;
        var continuousChecked = false;

        foreach (var expiry in liveExpiries)
        {
            var key = (expiry.ExpiryAt.ToUniversalTime(), expiry.UnderlyingCode);
            var members = seriesByExpiry.GetValueOrDefault(key) ?? [];

            // 1. Discrete monotonicity and butterfly convexity across listed strikes (any exercise style, any grid).
            if (members.Length > 0)
            {
                discreteChecked = true;
                var discount = expiry.DiscountToExpiry;
                var slopeCap = isEuropean
                    ? (discount is { } d && d.CompareTo(Zero) > 0 ? d : (LatticeDecimal?)null)
                    : (discount is { } dAm && dAm.CompareTo(One) > 0 ? dAm : One);

                var calls = members
                    .Where(m => m.Series.Right == OptionRight.Call && m.Series.Settlement is not null)
                    .OrderBy(m => m.Series.Strike)
                    .Select(m => (m.Series.Strike, Price: LatticeDecimal.From(m.Series.Settlement!.Value)))
                    .ToArray();
                CheckDiscreteStrip(calls, OptionRight.Call, isCall: true, expiry, slopeCap, "discrete_call_monotonicity", "discrete_call_butterfly", violations);

                var puts = members
                    .Where(m => m.Series.Right == OptionRight.Put && m.Series.Settlement is not null)
                    .OrderBy(m => m.Series.Strike)
                    .Select(m => (m.Series.Strike, Price: LatticeDecimal.From(m.Series.Settlement!.Value)))
                    .ToArray();
                CheckDiscreteStrip(puts, OptionRight.Put, isCall: false, expiry, slopeCap, "discrete_put_monotonicity", "discrete_put_butterfly", violations);

                // For European options only: exact put-call parity converts OTM puts (K < F) into synthetic calls
                // so a chain settling OTM puts below F and OTM calls at/above F catches straddling monotonicity and butterflies.
                if (isEuropean && expiry.Futures is { } forward && forward.CompareTo(Zero) > 0 &&
                    discount is { } disc && disc.CompareTo(Zero) > 0)
                {
                    var otmCalls = members
                        .Where(m => m.Series.Settlement is not null)
                        .Where(m => LatticeDecimal.From(m.Series.Strike).CompareTo(forward) < 0
                            ? m.Series.Right == OptionRight.Put
                            : m.Series.Right == OptionRight.Call)
                        .OrderBy(m => m.Series.Strike)
                        .Select(m =>
                        {
                            var kVal = LatticeDecimal.From(m.Series.Strike);
                            var pVal = LatticeDecimal.From(m.Series.Settlement!.Value);
                            var cEq = m.Series.Right == OptionRight.Call ? pVal : pVal + disc * (forward - kVal);
                            return (m.Series.Strike, Price: cEq);
                        })
                        .ToArray();
                    CheckDiscreteEuropeanOtmStraddle(otmCalls, forward, disc, expiry, violations);
                }
            }

            // 2. Continuous Gatheral butterfly density g(k) >= 0 for smooth European parameterizations.
            if (isEuropean && expiry.Status == "fitted" && expiry.Parameters is { } parameters &&
                expiry.YearFraction is { } t && t.CompareTo(Zero) > 0)
            {
                continuousChecked = true;
                CheckContinuousEuropeanDensity(expiry, parameters, t, model, violations);
            }
        }

        // 3. Same-underlying calendar arbitrage checks ONLY (never across distinct delivery-month underlyings).
        //    Pairs consecutive settled strikes (discrete) and consecutive fitted slices (continuous) so intermediate
        //    gap expiries or missing intermediate strikes cannot mask a calendar inversion.
        var calendarPairsChecked = 0;
        foreach (var group in liveExpiries
            .GroupBy(e => e.UnderlyingCode, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var slices = group.OrderBy(e => e.ExpiryAt).ToArray();
            if (slices.Length < 2) continue;
            calendarPairsChecked += CheckSameUnderlyingGroup(slices, seriesByExpiry, model, isEuropean, violations);
        }

        var list = violations.ToImmutable();
        var status = list.IsEmpty
            ? CleanStatus
            : policy == VolArbitragePolicies.Refuse
                ? ViolationsRefusedStatus
                : ViolationsReportedStatus;

        return new SurfaceArbitrageReport(policy, status, discreteChecked, continuousChecked, calendarPairsChecked, list.Length, list);
    }

    /// <summary>
    /// Enforces the bound surface definition's arbitrage policy on every pricing read.
    /// When the definition declares 'refuse', the stored surface must retain a clean arbitrage receipt with zero violations.
    /// </summary>
    public static void RequirePricingPolicy(BoundVolSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (surface.ArbitragePolicy != VolArbitragePolicies.Refuse) return;
        if (surface.Result.Arbitrage is { Policy: VolArbitragePolicies.Refuse, Status: CleanStatus, ViolationCount: 0, Violations: { IsDefault: false, IsEmpty: true } })
            return;
        throw new MarketDataException("vol_surface_arbitrage_refused",
            $"Bound volatility surface for '{surface.ProductCode}' requires a clean arbitrage check under its refuse policy.");
    }

    private static void CheckDiscreteStrip(
        (ExactDecimal Strike, LatticeDecimal Price)[] strip,
        OptionRight right,
        bool isCall,
        SurfaceExpiry expiry,
        LatticeDecimal? slopeCap,
        string monoKind,
        string butterflyKind,
        ImmutableArray<SurfaceArbitrageViolation>.Builder violations)
    {
        for (var i = 0; i + 1 < strip.Length; i++)
        {
            var (k1, p1) = strip[i];
            var (k2, p2) = strip[i + 1];
            var dk = LatticeDecimal.From(k2 - k1);
            if (dk.CompareTo(Zero) <= 0) continue;
            var slope = isCall ? (p1 - p2) / dk : (p2 - p1) / dk;
            if (slope.CompareTo(Zero) < 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    monoKind, expiry.UnderlyingCode, expiry.ExpiryAt, null, right, [k1, k2], null, slope, Zero,
                    $"{right} spread slope between strikes {k1} and {k2} is negative ({slope.ToExact()})."));
            }
            else if (slopeCap is { } cap && slope.CompareTo(cap) > 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    monoKind, expiry.UnderlyingCode, expiry.ExpiryAt, null, right, [k1, k2], null, slope, cap,
                    $"{right} spread slope between strikes {k1} and {k2} ({slope.ToExact()}) exceeds the upper bound ({cap.ToExact()})."));
            }
        }

        for (var i = 0; i + 2 < strip.Length; i++)
        {
            var (k1, p1) = strip[i];
            var (k2, p2) = strip[i + 1];
            var (k3, p3) = strip[i + 2];
            var d13 = LatticeDecimal.From(k3 - k1);
            var d23 = LatticeDecimal.From(k3 - k2);
            var d12 = LatticeDecimal.From(k2 - k1);
            if (d13.CompareTo(Zero) <= 0 || d23.CompareTo(Zero) <= 0 || d12.CompareTo(Zero) <= 0) continue;
            // Normalized butterfly value: w1*P(K1) + w3*P(K3) - P(K2) >= 0 for any exercise style & strike spacing.
            var butterfly = (d23 * p1 + d12 * p3) / d13 - p2;
            if (butterfly.CompareTo(Zero) < 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    butterflyKind, expiry.UnderlyingCode, expiry.ExpiryAt, null, right, [k1, k2, k3], null, butterfly, Zero,
                    $"{right} butterfly across strikes {k1}, {k2}, {k3} is negative ({butterfly.ToExact()})."));
            }
        }
    }

    private static void CheckDiscreteEuropeanOtmStraddle(
        (ExactDecimal Strike, LatticeDecimal Price)[] otmCalls,
        LatticeDecimal forward,
        LatticeDecimal disc,
        SurfaceExpiry expiry,
        ImmutableArray<SurfaceArbitrageViolation>.Builder violations)
    {
        // Straddling call-equivalent monotonicity across K_i < F <= K_{i+1}: 0 <= (C_eq(K1) - C_eq(K2)) / (K2 - K1) <= D(T).
        for (var i = 0; i + 1 < otmCalls.Length; i++)
        {
            var (k1, c1) = otmCalls[i];
            var (k2, c2) = otmCalls[i + 1];
            if (LatticeDecimal.From(k1).CompareTo(forward) >= 0 || LatticeDecimal.From(k2).CompareTo(forward) < 0)
                continue;
            var dk = LatticeDecimal.From(k2 - k1);
            if (dk.CompareTo(Zero) <= 0) continue;
            var slope = (c1 - c2) / dk;
            if (slope.CompareTo(Zero) < 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    "discrete_european_otm_monotonicity", expiry.UnderlyingCode, expiry.ExpiryAt, null, null, [k1, k2], null, slope, Zero,
                    $"European put-call-parity OTM call spread slope across strikes {k1} and {k2} is negative ({slope.ToExact()})."));
            }
            else if (slope.CompareTo(disc) > 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    "discrete_european_otm_monotonicity", expiry.UnderlyingCode, expiry.ExpiryAt, null, null, [k1, k2], null, slope, disc,
                    $"European put-call-parity OTM call spread slope across strikes {k1} and {k2} ({slope.ToExact()}) exceeds the discount factor ({disc.ToExact()})."));
            }
        }

        for (var i = 0; i + 2 < otmCalls.Length; i++)
        {
            var (k1, c1) = otmCalls[i];
            var (k2, c2) = otmCalls[i + 1];
            var (k3, c3) = otmCalls[i + 2];
            // Only report straddling triples (K1 < F <= K3) so pure-call / pure-put violations are not duplicated.
            if (LatticeDecimal.From(k1).CompareTo(forward) >= 0 || LatticeDecimal.From(k3).CompareTo(forward) < 0)
                continue;
            var d13 = LatticeDecimal.From(k3 - k1);
            var d23 = LatticeDecimal.From(k3 - k2);
            var d12 = LatticeDecimal.From(k2 - k1);
            if (d13.CompareTo(Zero) <= 0 || d23.CompareTo(Zero) <= 0 || d12.CompareTo(Zero) <= 0) continue;
            var butterfly = (d23 * c1 + d12 * c3) / d13 - c2;
            if (butterfly.CompareTo(Zero) < 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    "discrete_european_otm_butterfly", expiry.UnderlyingCode, expiry.ExpiryAt, null, null, [k1, k2, k3], null, butterfly, Zero,
                    $"European put-call-parity OTM call butterfly straddling forward across strikes {k1}, {k2}, {k3} is negative ({butterfly.ToExact()})."));
            }
        }
    }

    private static void CheckContinuousEuropeanDensity(
        SurfaceExpiry expiry,
        SmileParameters parameters,
        LatticeDecimal t,
        IVolModel model,
        ImmutableArray<SurfaceArbitrageViolation>.Builder violations)
    {
        // Roger Lee asymptotic wing condition for Raw SVI: b * (1 + |rho|) <= 2.
        if (model.Id == VolModels.SviRaw)
        {
            var wingSlope = parameters.B * (One + VolLinearAlgebra.Abs(parameters.Rho!.Value));
            if (wingSlope.CompareTo(Two) > 0)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    "continuous_svi_wing_bound", expiry.UnderlyingCode, expiry.ExpiryAt, null, null, null, null, wingSlope, Two,
                    $"Raw SVI asymptotic wing slope b*(1+|rho|) = {wingSlope.ToExact()} exceeds Roger Lee bound 2."));
            }
        }

        if (expiry.Grid.IsDefaultOrEmpty) return;
        var kMin = expiry.Grid[0].LogMoneyness;
        var kMax = expiry.Grid[^1].LogMoneyness;
        var span = LatticeDecimal.Max(kMax - kMin, LatticeDecimal.Parse("0.2"));
        var lo = model.Id == VolModels.SviRaw ? kMin - span : kMin;
        var hi = model.Id == VolModels.SviRaw ? kMax + span : kMax;

        // Deterministic dense probe grid: 101 uniform points across [lo, hi], plus 0 and SVI vertex / m if applicable.
        var probes = new SortedSet<LatticeDecimal>();
        const int steps = 100;
        var dk = (hi - lo) / LatticeDecimal.Parse(steps.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i <= steps; i++)
            probes.Add(lo + dk * LatticeDecimal.Parse(i.ToString(CultureInfo.InvariantCulture)));
        foreach (var g in expiry.Grid) probes.Add(g.LogMoneyness);
        if (Zero.CompareTo(lo) >= 0 && Zero.CompareTo(hi) <= 0) probes.Add(Zero);
        if (model.Id == VolModels.SviRaw && parameters.M is { } mVal && parameters.Rho is { } rhoVal && parameters.Sigma is { } sigVal)
        {
            probes.Add(mVal);
            var vertex = mVal - rhoVal * sigVal / (One - rhoVal * rhoVal).Sqrt();
            probes.Add(vertex);
        }

        LatticeDecimal? worstG = null;
        LatticeDecimal? worstK = null;
        foreach (var k in probes)
        {
            var (w, w1, w2) = model.EvaluateTotalVarianceDerivatives(parameters, k, t);
            if (w.CompareTo(Zero) <= 0)
            {
                worstG = w;
                worstK = k;
                break;
            }
            var term1 = One - k * w1 / (Two * w);
            var g = term1 * term1 - (w1 * w1 / Four) * (One / w + Quarter) + w2 / Two;
            if (g.CompareTo(Zero) < 0 && (worstG is null || g.CompareTo(worstG.Value) < 0))
            {
                worstG = g;
                worstK = k;
            }
        }

        if (worstG is { } minG && worstK is { } atK)
        {
            violations.Add(new SurfaceArbitrageViolation(
                "continuous_butterfly_density", expiry.UnderlyingCode, expiry.ExpiryAt, null, null, null, atK, minG, Zero,
                $"Continuous butterfly density g(k) is negative ({minG.ToExact()}) at log-moneyness {atK.ToExact()}."));
        }
    }

    private static int CheckSameUnderlyingGroup(
        SurfaceExpiry[] slices,
        Dictionary<(DateTimeOffset, string), SurfaceSeriesResult[]> seriesByExpiry,
        IVolModel model,
        bool isEuropean,
        ImmutableArray<SurfaceArbitrageViolation>.Builder violations)
    {
        var checkedPairs = new HashSet<(DateTimeOffset, DateTimeOffset)>();

        // 1. Discrete calendar check across consecutive settled expiries per (strike, right) on the same underlying future.
        var settledByStrikeRight = new Dictionary<(ExactDecimal Strike, OptionRight Right), List<(SurfaceExpiry Expiry, LatticeDecimal Price)>>();
        foreach (var slice in slices)
        {
            var members = seriesByExpiry.GetValueOrDefault((slice.ExpiryAt.ToUniversalTime(), slice.UnderlyingCode)) ?? [];
            foreach (var row in members.Where(s => s.Series.Settlement is not null))
            {
                var key = (row.Series.Strike, row.Series.Right);
                if (!settledByStrikeRight.TryGetValue(key, out var list))
                {
                    list = [];
                    settledByStrikeRight[key] = list;
                }
                list.Add((slice, LatticeDecimal.From(row.Series.Settlement!.Value)));
            }
        }

        foreach (var ((strike, right), entries) in settledByStrikeRight
            .OrderBy(kv => kv.Key.Strike)
            .ThenBy(kv => kv.Key.Right))
        {
            for (var i = 0; i + 1 < entries.Count; i++)
            {
                var (earlier, pEarlier) = entries[i];
                var (later, pLater) = entries[i + 1];
                if (later.ExpiryAt <= earlier.ExpiryAt) continue;
                LatticeDecimal diff;
                if (isEuropean)
                {
                    if (earlier.DiscountToExpiry is not { } d1 || later.DiscountToExpiry is not { } d2 ||
                        d1.CompareTo(Zero) <= 0 || d2.CompareTo(Zero) <= 0)
                        continue;
                    // Undiscounted European futures option price must be non-decreasing in expiry T on the same underlying future.
                    diff = pLater / d2 - pEarlier / d1;
                }
                else
                {
                    // American futures option value must be non-decreasing in expiry T on the same underlying future.
                    diff = pLater - pEarlier;
                }
                checkedPairs.Add((earlier.ExpiryAt.ToUniversalTime(), later.ExpiryAt.ToUniversalTime()));
                if (diff.CompareTo(Zero) < 0)
                {
                    violations.Add(new SurfaceArbitrageViolation(
                        "discrete_calendar", earlier.UnderlyingCode, earlier.ExpiryAt, later.ExpiryAt, right,
                        [strike], null, diff, Zero,
                        $"Same-underlying {right} at strike {strike} drops across consecutive expiries ({diff.ToExact()})."));
                }
            }
        }

        // 2. Continuous model total-variance calendar check across consecutive FITTED slices on the same underlying future.
        var fittedSlices = slices
            .Where(s => s.Status == "fitted" && s.Parameters is not null && s.YearFraction is { } yf && yf.CompareTo(Zero) > 0)
            .ToArray();
        for (var i = 0; i + 1 < fittedSlices.Length; i++)
        {
            var earlier = fittedSlices[i];
            var later = fittedSlices[i + 1];
            if (later.ExpiryAt <= earlier.ExpiryAt) continue;
            var p1 = earlier.Parameters!;
            var p2 = later.Parameters!;
            var t1 = earlier.YearFraction!.Value;
            var t2 = later.YearFraction!.Value;
            if (t2.CompareTo(t1) <= 0) continue;
            checkedPairs.Add((earlier.ExpiryAt.ToUniversalTime(), later.ExpiryAt.ToUniversalTime()));

            if (model.Id == VolModels.SviRaw)
            {
                var right1 = p1.B * (One + p1.Rho!.Value);
                var right2 = p2.B * (One + p2.Rho!.Value);
                if (right2.CompareTo(right1) < 0)
                {
                    violations.Add(new SurfaceArbitrageViolation(
                        "continuous_svi_calendar_wing", earlier.UnderlyingCode, earlier.ExpiryAt, later.ExpiryAt, null, null, null, right2 - right1, Zero,
                        $"Same-underlying SVI right-wing slope decreases across consecutive fitted expiries ({right1.ToExact()} to {right2.ToExact()})."));
                }
                var left1 = p1.B * (One - p1.Rho!.Value);
                var left2 = p2.B * (One - p2.Rho!.Value);
                if (left2.CompareTo(left1) < 0)
                {
                    violations.Add(new SurfaceArbitrageViolation(
                        "continuous_svi_calendar_wing", earlier.UnderlyingCode, earlier.ExpiryAt, later.ExpiryAt, null, null, null, left2 - left1, Zero,
                        $"Same-underlying SVI left-wing slope decreases across consecutive fitted expiries ({left1.ToExact()} to {left2.ToExact()})."));
                }
            }

            if (earlier.Grid.IsDefaultOrEmpty || later.Grid.IsDefaultOrEmpty) continue;
            var kLo = LatticeDecimal.Max(earlier.Grid[0].LogMoneyness, later.Grid[0].LogMoneyness);
            var kHi = VolLinearAlgebra.Min(earlier.Grid[^1].LogMoneyness, later.Grid[^1].LogMoneyness);
            if (kLo.CompareTo(kHi) > 0) continue;

            var probes = new SortedSet<LatticeDecimal>();
            const int steps = 40;
            var dk = (kHi - kLo) / LatticeDecimal.Parse(steps.ToString(CultureInfo.InvariantCulture));
            for (var sIdx = 0; sIdx <= steps; sIdx++)
                probes.Add(kLo + dk * LatticeDecimal.Parse(sIdx.ToString(CultureInfo.InvariantCulture)));
            foreach (var g in earlier.Grid.Concat(later.Grid))
                if (g.LogMoneyness.CompareTo(kLo) >= 0 && g.LogMoneyness.CompareTo(kHi) <= 0)
                    probes.Add(g.LogMoneyness);

            LatticeDecimal? worstDiff = null;
            LatticeDecimal? worstK = null;
            foreach (var k in probes)
            {
                var w1 = model.EvaluateTotalVariance(p1, k, t1);
                var w2 = model.EvaluateTotalVariance(p2, k, t2);
                var diff = w2 - w1;
                if (diff.CompareTo(Zero) < 0 && (worstDiff is null || diff.CompareTo(worstDiff.Value) < 0))
                {
                    worstDiff = diff;
                    worstK = k;
                }
            }

            if (worstDiff is { } minDiff && worstK is { } atK)
            {
                violations.Add(new SurfaceArbitrageViolation(
                    "continuous_calendar", earlier.UnderlyingCode, earlier.ExpiryAt, later.ExpiryAt, null, null, atK, minDiff, Zero,
                    $"Same-underlying total implied variance drops across consecutive fitted expiries by {minDiff.ToExact()} at log-moneyness {atK.ToExact()}."));
            }
        }

        // Count adjacent slice pairs even if neither discrete strikes nor continuous fits overlapped.
        if (checkedPairs.Count == 0)
        {
            for (var i = 0; i + 1 < slices.Length; i++)
                if (slices[i + 1].ExpiryAt > slices[i].ExpiryAt)
                    checkedPairs.Add((slices[i].ExpiryAt.ToUniversalTime(), slices[i + 1].ExpiryAt.ToUniversalTime()));
        }
        return checkedPairs.Count;
    }
}
