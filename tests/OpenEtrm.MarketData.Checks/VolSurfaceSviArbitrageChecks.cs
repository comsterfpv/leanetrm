using System.Collections.Immutable;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;

internal static class VolSurfaceSviArbitrageChecks
{
    private static LatticeDecimal L(string text) => LatticeDecimal.Parse(text);
    private static ExactDecimal D(string text) => ExactDecimal.Parse(text);
    private static double ToDouble(LatticeDecimal v) => double.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture);

    public static void Run()
    {
        Check("Raw SVI fits exact synthetic skewed smiles deterministically and matches independent oracle", SviExactRecoveryAndEvaluation);
        Check("Raw SVI enforces strike coverage, year-fraction and parameter domain constraints", SviDomainAndGapRefusals);
        Check("Raw SVI supports sticky-moneyness transport, 5 model-parameter shifts, ATM resolution and Quick-Delta projection", SviTransportAxesAndAtm);
        Check("Surface definition validation requires explicit arbitragePolicy for Raw SVI and keeps it optional for quadratic", ArbitragePolicyValidation);
        Check("Discrete call/put monotonicity and butterfly checks catch non-convexity on uniform/non-uniform grids and European OTM parity without false American parity", DiscreteButterflyChecks);
        Check("Continuous Gatheral density g(k) >= 0 and Roger Lee wing checks catch European static butterfly violations and skip American style", ContinuousButterflyChecks);
        Check("Same-underlying calendar checks catch inverted serial/weekly slices while permitting seasonal vol drops across delivery months", SameUnderlyingCalendarChecks);
        Check("Refuse arbitrage policy enforces clean receipts on fit and pricing reads", RefusePolicyEnforcement);
        Console.WriteLine("8 vol-surface SVI and arbitrage domain checks passed.");
    }

    // Independent double-precision Raw SVI oracle: w(k) = a + b*(rho*(k-m) + sqrt((k-m)^2 + sigma^2)), vol = sqrt(w(k)/T).
    private static double OracleSviW(double a, double b, double rho, double m, double sigma, double k)
    {
        var u = k - m;
        return a + b * (rho * u + Math.Sqrt(u * u + sigma * sigma));
    }

    private static double OracleSviVol(double a, double b, double rho, double m, double sigma, double t, double k) =>
        Math.Sqrt(OracleSviW(a, b, rho, m, sigma, k) / t);

    // Independent Gatheral continuous butterfly density oracle g(k).
    private static double OracleGatheralG(double a, double b, double rho, double m, double sigma, double k)
    {
        var u = k - m;
        var r = Math.Sqrt(u * u + sigma * sigma);
        var w = a + b * (rho * u + r);
        var w1 = b * (rho + u / r);
        var w2 = b * sigma * sigma / (r * r * r);
        var term1 = 1.0 - k * w1 / (2.0 * w);
        return term1 * term1 - (w1 * w1 / 4.0) * (1.0 / w + 0.25) + w2 / 2.0;
    }

    private static void SviExactRecoveryAndEvaluation()
    {
        var model = VolModels.Require(VolModels.SviRaw);
        Require(model.Id == VolModels.SviRaw && model.RequiresYearFraction, "SVI model identity and year-fraction requirement");
        Require(model.Parameters.Select(p => p.Name).SequenceEqual(["a", "b", "rho", "m", "sigma"]), "SVI declares exact 5 shockable parameters");
        Require(model.Parameters.All(p => p.CollinearWithBasis is null), "SVI total-variance parameters are not collinear with parallel absolute volatility");

        double a = 0.04, b = 0.14, rho = -0.35, m = 0.02, sigma = 0.18, t = 0.5;
        var ks = new[] { -0.30, -0.20, -0.12, -0.05, 0.0, 0.05, 0.12, 0.20, 0.30 };
        var points = ks.Select(k =>
        {
            var vol = OracleSviVol(a, b, rho, m, sigma, t, k);
            return new SmilePoint(L(k.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture)),
                L(vol.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture)));
        }).ToImmutableArray();

        var fit1 = model.Fit(points, L("0.5"));
        var fit2 = model.Fit(points, L("0.5"));
        Require(fit1 is FittedSmile fitted1 && fit2 is FittedSmile fitted2, "exact SVI synthetic smile must fit");
        var f1 = (FittedSmile)fit1;
        var f2 = (FittedSmile)fit2;
        Require(f1.Parameters == f2.Parameters && f1.RmsResidual == f2.RmsResidual, "SVI fit must be bit-for-bit deterministic");
        Require(f1.Parameters.C is null && f1.Parameters.Rho is not null && f1.Parameters.M is not null && f1.Parameters.Sigma is not null,
            "SVI parameters serialize {a,b,rho,m,sigma} without dummy quadratic c");
        Require(ToDouble(f1.RmsResidual) < 1e-6 && ToDouble(f1.MaxAbsResidual) < 1e-6,
            $"SVI recovery residual too large: RMS={f1.RmsResidual}, Max={f1.MaxAbsResidual}");

        // Check off-grid evaluation against independent oracle.
        foreach (var probeK in new[] { -0.25, -0.08, 0.0, 0.09, 0.25 })
        {
            var kDec = L(probeK.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
            var eval = ToDouble(model.Evaluate(f1.Parameters, kDec, L("0.5")));
            var expected = OracleSviVol(a, b, rho, m, sigma, t, probeK);
            Require(Math.Abs(eval - expected) < 1e-5, $"SVI evaluate mismatch at k={probeK}: {eval} vs {expected}");
        }
        var atm = model.AtTheMoneyVolatility(f1.Parameters, L("0.5"));
        Require(atm == model.Evaluate(f1.Parameters, L("0"), L("0.5")), "AtTheMoneyVolatility must equal Evaluate(0, T)");
    }

    private static void SviDomainAndGapRefusals()
    {
        var model = VolModels.Require(VolModels.SviRaw);
        // Too few strikes or one-sided strikes -> SmileGap("vol_fit_insufficient_strikes")
        var tooFew = ImmutableArray.Create(
            new SmilePoint(L("-0.1"), L("0.35")), new SmilePoint(L("-0.05"), L("0.32")),
            new SmilePoint(L("0.0"), L("0.30")), new SmilePoint(L("0.05"), L("0.31")));
        Require(model.Fit(tooFew, L("0.5")) is SmileGap { Code: "vol_fit_insufficient_strikes" }, "4 strikes must gap");

        var oneSided = ImmutableArray.Create(
            new SmilePoint(L("0.01"), L("0.30")), new SmilePoint(L("0.05"), L("0.31")),
            new SmilePoint(L("0.10"), L("0.33")), new SmilePoint(L("0.15"), L("0.35")),
            new SmilePoint(L("0.20"), L("0.37")));
        Require(model.Fit(oneSided, L("0.5")) is SmileGap { Code: "vol_fit_insufficient_strikes" }, "one-sided strikes must gap");

        // Missing or non-positive yearFraction refused on Fit and Evaluate.
        var validPts = ImmutableArray.Create(
            new SmilePoint(L("-0.2"), L("0.40")), new SmilePoint(L("-0.1"), L("0.35")),
            new SmilePoint(L("0.0"), L("0.32")), new SmilePoint(L("0.1"), L("0.34")),
            new SmilePoint(L("0.2"), L("0.39")));
        Refused("vol_surface_input", () => model.Fit(validPts, null));
        Refused("vol_surface_input", () => model.Fit(validPts, L("0")));

        var p = SmileParameters.Svi(L("0.04"), L("0.12"), L("-0.3"), L("0.01"), L("0.15"));
        Require(model.HasValidParameters(p), "valid SVI parameter tuple accepted");
        Require(!model.HasValidParameters(new SmileParameters(L("0.4"), L("-0.1"), L("0.2"))), "quadratic parameter tuple rejected by SVI");
        Require(!VolModels.Require(VolModels.QuadraticLogMoneyness).HasValidParameters(p), "SVI parameter tuple rejected by quadratic");

        Refused("vol_model_param", () => model.ShiftParameter(p, "c", L("0.01")));
        Refused("scenario_volatility", () => model.ShiftParameter(p, "b", L("-0.20")));
        Refused("scenario_volatility", () => model.ShiftParameter(p, "rho", L("-0.75")));
        Refused("scenario_volatility", () => model.ShiftParameter(p, "sigma", L("-0.15")));
        Refused("scenario_volatility", () => model.ShiftParameter(p, "a", L("-0.10")));
    }

    private static void SviTransportAxesAndAtm()
    {
        var model = VolModels.Require(VolModels.SviRaw);
        var expiryAt = new DateTimeOffset(2027, 6, 25, 19, 30, 0, TimeSpan.Zero);
        var valuationAt = expiryAt.AddTicks(-(long)(0.5 * 365 * TimeSpan.TicksPerDay));
        var t = L("0.5");
        var forward = L("3.00");
        var discount = L("0.98");
        var trueParams = SmileParameters.Svi(L("0.04"), L("0.12"), L("-0.30"), L("0.01"), L("0.20"));
        var strikes = new[] { "2.20", "2.40", "2.60", "2.80", "3.00", "3.20", "3.40", "3.60", "3.80" };
        var numerical = OptionNumericalPolicies.Require(OptionNumericalPolicies.Black76);
        var series = new List<SurfaceSeries>();
        foreach (var kStr in strikes)
        {
            var strike = D(kStr);
            var k = (LatticeDecimal.From(strike) / forward).Ln();
            var vol = model.Evaluate(trueParams, k, t);
            var callPrice = EuropeanFuturesOptionModel.UnitPrice(
                new FuturesOptionTerms(OptionRight.Call, strike, expiryAt, FuturesOptionTerms.European, "exercise_into_future"),
                forward, vol, discount, valuationAt, numerical);
            var putPrice = EuropeanFuturesOptionModel.UnitPrice(
                new FuturesOptionTerms(OptionRight.Put, strike, expiryAt, FuturesOptionTerms.European, "exercise_into_future"),
                forward, vol, discount, valuationAt, numerical);
            series.Add(new($"opt_c_{kStr}", OptionRight.Call, strike, expiryAt, "ng_n27", callPrice.ToExact(), FuturesOptionPricing.SolvedMode, vol));
            series.Add(new($"opt_p_{kStr}", OptionRight.Put, strike, expiryAt, "ng_n27", putPrice.ToExact(), FuturesOptionPricing.SolvedMode, vol));
        }

        var expiryInput = new SurfaceExpiryInput(expiryAt, "ng_n27", forward)
        {
            YearFraction = t,
            DaysToExpiry = D("182.5"),
            DiscountToExpiry = discount
        };
        var surface = VolSurfaces.Build(model, [expiryInput], [.. series], D("0.20"), OptionNumericalPolicies.Black76, VolArbitragePolicies.Refuse) with
        {
            PlotInputs = new("USD/MMBtu", OptionNumericalPolicies.Black76, SurfaceAxes.NumericalPolicy, NormalDistribution.ImplementationId)
        };
        Require(surface.Expiries[0].Status == "fitted", "SVI expiry fitted");
        Require(surface.Expiries[0].AtTheMoneyVolatility is not null, "SVI expiry populates backend AtTheMoneyVolatility");
        Require(surface.Arbitrage is { Policy: VolArbitragePolicies.Refuse, Status: "clean", ViolationCount: 0, ContinuousButterflyChecked: true, DiscreteButterflyChecked: true },
            $"Clean SVI surface must pass all arbitrage checks; got {surface.Arbitrage}");

        // SurfaceAxes projection including QuickDelta round-trip.
        var axes = SurfaceAxes.Declare(surface);
        Require(axes.Length == 3, "SVI surface declares all 3 standard axes");
        foreach (var axis in axes)
        {
            var projected = SurfaceAxes.Project(surface, new(axis.Id, [.. axis.Preset.Points.Select(p => p.Value.ToString())]));
            var nodes = projected.Expiries[0].Nodes;
            Require(nodes.Length == axis.Preset.Points.Length, $"projected node count for {axis.Id}");
            if (axis.Id == SurfaceAxes.QuickDelta)
                Require(nodes.Count(n => n.Covered) >= 3, "SVI QuickDelta preset covers interior delta points");
        }

        // Sticky-moneyness transport & all 5 model-parameter shifts.
        var fittedParams = surface.Expiries[0].Parameters!;
        var fitKs = surface.Series.Where(s => s.FitPoint).Select(s => s.LogMoneyness!.Value).ToArray();
        var rev = new DefinitionRevision(Guid.NewGuid(), Guid.NewGuid());
        var underlyingReq = new CurveRequest(new CurveKey(rev, "ng_fut"), new ContractKey(rev, Guid.NewGuid()));
        var transport = new SurfaceSliceTransport(underlyingReq, forward, D("3.20"), VolModels.SviRaw, "fitted", fittedParams,
            fitKs.Min(), fitKs.Max(), VolTransportWingRules.ModelContinuation)
        {
            Slice = new SurfaceSliceKey(expiryAt, "ng_n27"),
            YearFraction = t
        };
        var fUp = L("3.15");
        var slide = VolSurfaceTransport.SmileSlide(transport, fUp);
        var expectedSlide = model.Evaluate(fittedParams, (L("3.20") / fUp).Ln(), t) - model.Evaluate(fittedParams, (L("3.20") / forward).Ln(), t);
        Require(slide == expectedSlide, "SVI sticky-moneyness SmileSlide matches exact model evaluation");

        foreach (var paramName in new[] { "a", "b", "rho", "m", "sigma" })
        {
            var step = D("0.005");
            var delta = VolSurfaceTransport.ModelParameterDelta(transport, null, paramName, step, null, out var shifted);
            var k0 = (L("3.20") / forward).Ln();
            var expectedDelta = model.Evaluate(shifted, k0, t) - model.Evaluate(fittedParams, k0, t);
            Require(OpenEtrm.Shared.Numerics.SignedRatio.TryParse(expectedDelta.ToString(), out var expectedRatio) &&
                delta == expectedRatio,
                $"SVI ModelParameterDelta for '{paramName}' matches exact evaluation difference");
        }

        // ATM resolution for curve-to-surface binding.
        var bound = new BoundVolSurface(new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid()), "on", VolModels.SviRaw,
            OptionNumericalPolicies.Black76, valuationAt, surface, ImmutableHashSet<Guid>.Empty, false)
        {
            TransportWingRule = VolTransportWingRules.ModelContinuation,
            ArbitragePolicy = VolArbitragePolicies.Refuse
        };
        var (atmVal, atmTransport) = CurveVolatilityTermStructures.ResolveAtmVolatility(bound, new(expiryAt, "ng_n27"));
        Require(atmTransport.YearFraction == t && atmVal == model.Evaluate(fittedParams, L("0"), t).ToString(),
            "ATM resolution on SVI surface evaluates exact k = 0 volatility with YearFraction");
    }

    private static void ArbitragePolicyValidation()
    {
        // SVI requires explicit arbitragePolicy.
        Refused("vol_arbitrage_policy_required", () => VolSurfaceDefinitions.Validate(
            new("svi_def", "SVI Def", "on", VolModels.SviRaw, OptionNumericalPolicies.Black76, VolTransportWingRules.ModelContinuation, null),
            FuturesOptionTerms.European));
        var sviValid = VolSurfaceDefinitions.Validate(
            new("svi_def", "SVI Def", "on", VolModels.SviRaw, OptionNumericalPolicies.Black76, VolTransportWingRules.ModelContinuation, VolArbitragePolicies.Refuse),
            FuturesOptionTerms.European);
        Require(sviValid.ArbitragePolicy == VolArbitragePolicies.Refuse, "SVI accepts explicit refuse policy");

        // Quadratic keeps arbitragePolicy optional (null, report, refuse).
        var quadNull = VolSurfaceDefinitions.Validate(
            new("quad_def", "Quad Def", "on", VolModels.QuadraticLogMoneyness, OptionNumericalPolicies.CoxRossRubinstein, null, null),
            FuturesOptionTerms.American);
        Require(quadNull.ArbitragePolicy is null, "Quadratic permits null arbitragePolicy");
        var quadReport = VolSurfaceDefinitions.Validate(
            new("quad_def", "Quad Def", "on", VolModels.QuadraticLogMoneyness, OptionNumericalPolicies.CoxRossRubinstein, null, VolArbitragePolicies.Report),
            FuturesOptionTerms.American);
        Require(quadReport.ArbitragePolicy == VolArbitragePolicies.Report, "Quadratic accepts explicit report policy");

        Refused("vol_surface_definition", () => VolSurfaceDefinitions.Validate(
            new("svi_def", "SVI Def", "on", VolModels.SviRaw, OptionNumericalPolicies.Black76, null, "invalid_policy"),
            FuturesOptionTerms.European));
    }

    private static void DiscreteButterflyChecks()
    {
        var expiryAt = new DateTimeOffset(2027, 6, 25, 19, 30, 0, TimeSpan.Zero);
        var forward = L("100");
        var discount = L("0.98");
        var t = L("0.5");
        var quad = VolModels.Require(VolModels.QuadraticLogMoneyness);

        // 1. Non-uniform strikes with a non-convex call triple: K=90 (12.0), K=95 (9.5), K=105 (4.0) -> linear interp at 95 is (10/15)*12 + (5/15)*4 = 9.3333 < 9.5 -> butterfly = -0.1667!
        var badCalls = ImmutableArray.Create(
            new SurfaceSeries("c90", OptionRight.Call, D("90"), expiryAt, "f1", D("12.0"), FuturesOptionPricing.SolvedMode, L("0.30")),
            new SurfaceSeries("c95", OptionRight.Call, D("95"), expiryAt, "f1", D("9.5"), FuturesOptionPricing.SolvedMode, L("0.32")),
            new SurfaceSeries("c105", OptionRight.Call, D("105"), expiryAt, "f1", D("4.0"), FuturesOptionPricing.SolvedMode, L("0.28")));
        var input = new SurfaceExpiryInput(expiryAt, "f1", forward) { YearFraction = t, DiscountToExpiry = discount };
        var resBadCalls = VolSurfaces.Build(quad, [input], badCalls, D("5"), OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(resBadCalls.Arbitrage is { Status: "violations_reported" } &&
            resBadCalls.Arbitrage.Violations.Any(v => v.Kind == "discrete_call_butterfly" && v.MetricValue.CompareTo(L("0")) < 0),
            "Non-uniform call butterfly violation must be reported with negative metric");

        // 2. Non-monotone call spread: C(100) = 5.0 < C(105) = 5.5
        var badMono = ImmutableArray.Create(
            new SurfaceSeries("c100", OptionRight.Call, D("100"), expiryAt, "f1", D("5.0"), FuturesOptionPricing.SolvedMode, L("0.30")),
            new SurfaceSeries("c105", OptionRight.Call, D("105"), expiryAt, "f1", D("5.5"), FuturesOptionPricing.SolvedMode, L("0.35")));
        var resBadMono = VolSurfaces.Build(quad, [input], badMono, D("5"), OptionNumericalPolicies.CoxRossRubinstein, VolArbitragePolicies.Report);
        Require(resBadMono.Arbitrage is { Status: "violations_reported" } &&
            resBadMono.Arbitrage.Violations.Any(v => v.Kind == "discrete_call_monotonicity"),
            "Non-monotone call spread must be reported on American style too");

        // 3. European OTM-only strip (puts below F=100, calls at/above F=100) with butterfly violation straddling F:
        //    P(95)=3.0 => C_eq(95) = 3.0 + 0.98*5 = 7.90; C(100) = 6.50; C(105) = 3.00 => avg(7.90, 3.00)=5.45 < 6.50!
        var otmStraddle = ImmutableArray.Create(
            new SurfaceSeries("p95", OptionRight.Put, D("95"), expiryAt, "f1", D("3.0"), FuturesOptionPricing.SolvedMode, L("0.30")),
            new SurfaceSeries("c100", OptionRight.Call, D("100"), expiryAt, "f1", D("6.5"), FuturesOptionPricing.SolvedMode, L("0.35")),
            new SurfaceSeries("c105", OptionRight.Call, D("105"), expiryAt, "f1", D("3.0"), FuturesOptionPricing.SolvedMode, L("0.30")));
        var resEurOtm = VolSurfaces.Build(quad, [input], otmStraddle, D("5"), OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(resEurOtm.Arbitrage is { Status: "violations_reported" } &&
            resEurOtm.Arbitrage.Violations.Any(v => v.Kind == "discrete_european_otm_butterfly"),
            "European OTM straddle butterfly must be caught via exact put-call parity");

        // 4. Same prices under American CRR must NOT emit false European OTM put-call parity violations.
        var resAmOtm = VolSurfaces.Build(quad, [input], otmStraddle, D("5"), OptionNumericalPolicies.CoxRossRubinstein, VolArbitragePolicies.Report);
        Require(resAmOtm.Arbitrage is not null && !resAmOtm.Arbitrage.Violations.Any(v => v.Kind == "discrete_european_otm_butterfly"),
            "American solver must never apply European put-call parity equality");
    }

    private static void ContinuousButterflyChecks()
    {
        var expiryAt = new DateTimeOffset(2027, 6, 25, 19, 30, 0, TimeSpan.Zero);
        var t = L("1");
        var forward = L("100");
        var discount = L("1");
        var svi = VolModels.Require(VolModels.SviRaw);

        // Gatheral & Jacquier (2014) Example 3.1: w(k) > 0 everywhere and b*(1+|rho|) < 2, yet g(k) < 0 near k ~ 0.18!
        var badParams = SmileParameters.Svi(L("-0.0410"), L("0.1331"), L("0.3060"), L("0.3586"), L("0.4153"));
        var oracleMinG = Enumerable.Range(-100, 201).Select(i => OracleGatheralG(-0.0410, 0.1331, 0.3060, 0.3586, 0.4153, i * 0.01)).Min();
        Require(oracleMinG < -0.01, $"Gatheral counterexample oracle must have negative density: min g(k)={oracleMinG}");

        var grid = new[] { D("60"), D("80"), D("100"), D("120"), D("150") }
            .Select(s => { var k = (LatticeDecimal.From(s) / forward).Ln(); return new SurfaceGridPoint(s, k, svi.Evaluate(badParams, k, t)); })
            .ToImmutableArray();
        var exp = new SurfaceExpiry(expiryAt, "f1", forward, "fitted", badParams, 5, L("0"), L("0"), grid, D("100"))
        { YearFraction = t, DiscountToExpiry = discount, AtTheMoneyVolatility = svi.AtTheMoneyVolatility(badParams, t) };
        var synthetic = new VolSurfaceResult(VolModels.SviRaw, [.. grid.Select(g => g.Strike)], [exp], []);

        var eurReport = VolSurfaceArbitrage.Check(synthetic, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(eurReport.ContinuousButterflyChecked && eurReport.Status == "violations_reported" &&
            eurReport.Violations.Any(v => v.Kind == "continuous_butterfly_density" && v.MetricValue.CompareTo(L("0")) < 0),
            "Gatheral butterfly counterexample must fail continuous g(k) >= 0 check on European");

        // American solver skips continuous European density check explicitly.
        var amReport = VolSurfaceArbitrage.Check(synthetic, svi, OptionNumericalPolicies.CoxRossRubinstein, VolArbitragePolicies.Report);
        Require(!amReport.ContinuousButterflyChecked && !amReport.Violations.Any(v => v.Kind == "continuous_butterfly_density"),
            "Continuous European density check must not run for American solver");

        // Roger Lee wing violation: b = 1.5, rho = 0.5 => b*(1 + |rho|) = 2.25 > 2.
        var wildWings = SmileParameters.Svi(L("0.05"), L("1.5"), L("0.5"), L("0"), L("0.2"));
        var wildExp = exp with { Parameters = wildWings };
        var wildReport = VolSurfaceArbitrage.Check(synthetic with { Expiries = [wildExp] }, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(wildReport.Violations.Any(v => v.Kind == "continuous_svi_wing_bound"), "b*(1+|rho|) > 2 must trigger continuous_svi_wing_bound");
    }

    private static void SameUnderlyingCalendarChecks()
    {
        var svi = VolModels.Require(VolModels.SviRaw);
        var forward = L("50");
        var discount = L("0.99");
        var e1At = new DateTimeOffset(2027, 2, 10, 19, 30, 0, TimeSpan.Zero);
        var e2At = new DateTimeOffset(2027, 2, 24, 19, 30, 0, TimeSpan.Zero);
        var t1 = L("0.25");
        var t2 = L("0.50");
        var strikes = new[] { D("40"), D("45"), D("50"), D("55"), D("60") };

        SurfaceExpiry MakeExpiry(DateTimeOffset at, string und, LatticeDecimal t, SmileParameters p)
        {
            var grid = strikes.Select(s => { var k = (LatticeDecimal.From(s) / forward).Ln(); return new SurfaceGridPoint(s, k, svi.Evaluate(p, k, t)); }).ToImmutableArray();
            return new SurfaceExpiry(at, und, forward, "fitted", p, 5, L("0"), L("0"), grid, D("50"))
            { YearFraction = t, DiscountToExpiry = discount, AtTheMoneyVolatility = svi.AtTheMoneyVolatility(p, t) };
        }

        // Same underlying: e1 has higher total variance (a=0.10) than e2 (a=0.05) -> calendar violation!
        var highW = SmileParameters.Svi(L("0.10"), L("0.08"), L("-0.2"), L("0"), L("0.2"));
        var lowW = SmileParameters.Svi(L("0.05"), L("0.08"), L("-0.2"), L("0"), L("0.2"));
        var sameUndBad = new VolSurfaceResult(VolModels.SviRaw, [.. strikes],
            [MakeExpiry(e1At, "ng_g27", t1, highW), MakeExpiry(e2At, "ng_g27", t2, lowW)], []);
        var calBad = VolSurfaceArbitrage.Check(sameUndBad, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(calBad.SameUnderlyingCalendarPairsChecked == 1 && calBad.Violations.Any(v => v.Kind == "continuous_calendar"),
            "Inverted total variance on same underlying future must trigger continuous_calendar violation");

        // Same underlying, clean increasing total variance -> clean!
        var sameUndClean = new VolSurfaceResult(VolModels.SviRaw, [.. strikes],
            [MakeExpiry(e1At, "ng_g27", t1, lowW), MakeExpiry(e2At, "ng_g27", t2, highW)], []);
        var calClean = VolSurfaceArbitrage.Check(sameUndClean, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(calClean.SameUnderlyingCalendarPairsChecked == 1 && calClean.Status == "clean",
            "Increasing total variance on same underlying future must be clean");

        // Different underlyings (winter Feb ng_g27 high vol vs shoulder Apr ng_j27 lower vol): ZERO calendar violations!
        var seasonal = new VolSurfaceResult(VolModels.SviRaw, [.. strikes],
            [MakeExpiry(e1At, "ng_g27", t1, highW), MakeExpiry(e2At, "ng_j27", t2, lowW)], []);
        var calSeasonal = VolSurfaceArbitrage.Check(seasonal, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(calSeasonal.SameUnderlyingCalendarPairsChecked == 0 && !calSeasonal.Violations.Any(v => v.Kind.Contains("calendar")),
            "Seasonal total-variance drop across distinct underlying delivery months is NOT calendar arbitrage");

        // Crossing SVI wings on same underlying (b2*(1+rho2) < b1*(1+rho1)) -> continuous_svi_calendar_wing.
        var steepEarlier = SmileParameters.Svi(L("0.04"), L("0.25"), L("0.2"), L("0"), L("0.2"));
        var flatLater = SmileParameters.Svi(L("0.08"), L("0.10"), L("0.0"), L("0"), L("0.2"));
        var wingCross = new VolSurfaceResult(VolModels.SviRaw, [.. strikes],
            [MakeExpiry(e1At, "ng_g27", t1, steepEarlier), MakeExpiry(e2At, "ng_g27", t2, flatLater)], []);
        var wingReport = VolSurfaceArbitrage.Check(wingCross, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Report);
        Require(wingReport.Violations.Any(v => v.Kind == "continuous_svi_calendar_wing"),
            "Crossing SVI wings on the same underlying future must trigger continuous_svi_calendar_wing");

        // Finding #4: 3-expiry same-underlying chain with an intermediate GAP expiry (T1 fitted -> T2 gap -> T3 fitted)
        // AND intermediate missing strike (discrete_calendar T1 -> missing T2 -> T3) must catch BOTH inversions!
        var eMidAt = new DateTimeOffset(2027, 2, 17, 19, 30, 0, TimeSpan.Zero);
        var gapMid = new SurfaceExpiry(eMidAt, "ng_g27", forward, "vol_fit_insufficient_strikes", null, 0, null, null, [], null)
        { YearFraction = L("0.375"), DiscountToExpiry = discount };
        var sEarly = new SurfaceSeriesResult(new SurfaceSeries("c1", OptionRight.Call, D("50"), e1At, "ng_g27", D("5.00"), FuturesOptionPricing.SolvedMode, L("0.40")), L("0"), L("0.40"), L("0"), true, false);
        var sLate = new SurfaceSeriesResult(new SurfaceSeries("c3", OptionRight.Call, D("50"), e2At, "ng_g27", D("4.20"), FuturesOptionPricing.SolvedMode, L("0.30")), L("0"), L("0.30"), L("0"), true, false);
        var gapSpanSurface = new VolSurfaceResult(VolModels.SviRaw, [.. strikes],
            [MakeExpiry(e1At, "ng_g27", t1, highW), gapMid, MakeExpiry(e2At, "ng_g27", t2, lowW)],
            [sEarly, sLate]);
        var gapSpanReport = VolSurfaceArbitrage.Check(gapSpanSurface, svi, OptionNumericalPolicies.CoxRossRubinstein, VolArbitragePolicies.Report);
        Require(gapSpanReport.Violations.Any(v => v.Kind == "continuous_calendar") &&
            gapSpanReport.Violations.Any(v => v.Kind == "discrete_calendar"),
            "Same-underlying calendar check must span intermediate gap expiries and missing strikes for both continuous and discrete checks");
        // Finding #9: Calendar violation detail strings must not bake raw yyyy-MM-dd UTC dates.
        Require(gapSpanReport.Violations.All(v => !v.Detail.Contains("2027-02-", StringComparison.Ordinal)),
            "Calendar violation Detail text must not bake hardcoded UTC yyyy-MM-dd dates");
    }

    private static void RefusePolicyEnforcement()
    {
        var svi = VolModels.Require(VolModels.SviRaw);
        var expiryAt = new DateTimeOffset(2027, 6, 25, 19, 30, 0, TimeSpan.Zero);
        var t = L("1");
        var forward = L("100");
        var badParams = SmileParameters.Svi(L("-0.0410"), L("0.1331"), L("0.3060"), L("0.3586"), L("0.4153"));
        var grid = new[] { D("60"), D("80"), D("100"), D("120"), D("150") }
            .Select(s => { var k = (LatticeDecimal.From(s) / forward).Ln(); return new SurfaceGridPoint(s, k, svi.Evaluate(badParams, k, t)); })
            .ToImmutableArray();
        var exp = new SurfaceExpiry(expiryAt, "f1", forward, "fitted", badParams, 5, L("0"), L("0"), grid, D("100"))
        { YearFraction = t, DiscountToExpiry = L("1"), AtTheMoneyVolatility = svi.AtTheMoneyVolatility(badParams, t) };
        var synthetic = new VolSurfaceResult(VolModels.SviRaw, [.. grid.Select(g => g.Strike)], [exp], []);
        var refusedReport = VolSurfaceArbitrage.Check(synthetic, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Refuse);
        Require(refusedReport.Status == "violations_refused" && refusedReport.ViolationCount > 0,
            "Refuse policy marks violated report as violations_refused");

        var violatedBound = new BoundVolSurface(new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid()), "on", VolModels.SviRaw,
            OptionNumericalPolicies.Black76, expiryAt.AddDays(-180), synthetic with { Arbitrage = refusedReport }, ImmutableHashSet<Guid>.Empty, false)
        { ArbitragePolicy = VolArbitragePolicies.Refuse };
        Refused("vol_surface_arbitrage_refused", () => VolSurfaceArbitrage.RequirePricingPolicy(violatedBound));

        // Finding #1: Crafted receipt claiming status="clean", violationCount=0 while holding non-empty Violations must be refused!
        var forgedClean = refusedReport with { Status = VolSurfaceArbitrage.CleanStatus, ViolationCount = 0 };
        Refused("vol_surface_arbitrage_refused", () => VolSurfaceArbitrage.RequirePricingPolicy(violatedBound with { Result = synthetic with { Arbitrage = forgedClean } }));

        // Missing arbitrage report on a refuse-policy bound surface is also refused!
        var uncheckedBound = violatedBound with { Result = synthetic };
        Refused("vol_surface_arbitrage_refused", () => VolSurfaceArbitrage.RequirePricingPolicy(uncheckedBound));

        // Report-policy bound surface with reported violations IS permitted for pricing reads.
        var reportBound = violatedBound with
        {
            ArbitragePolicy = VolArbitragePolicies.Report,
            Result = synthetic with { Arbitrage = refusedReport with { Policy = VolArbitragePolicies.Report, Status = "violations_reported" } }
        };
        VolSurfaceArbitrage.RequirePricingPolicy(reportBound);

        // Finding #2 & #8: Edge-case SVI fits (flat smile, near-linear skew, extreme skew rho=-0.95, exact 5 strikes, non-uniform grid).
        var flatPts = new[] { "-0.3", "-0.15", "0", "0.15", "0.3" }.Select(k => new SmilePoint(L(k), L("0.35"))).ToImmutableArray();
        var flatFit1 = svi.Fit(flatPts, L("0.5"));
        var flatFit2 = svi.Fit(flatPts, L("0.5"));
        Require(flatFit1 is FittedSmile ff1 && flatFit2 is FittedSmile ff2 && ff1.Parameters == ff2.Parameters && ff1.RmsResidual.CompareTo(L("0.000001")) < 0,
            "Flat Raw SVI fit must be deterministic across ties and achieve near-zero RMS");

        var linearSkewPts = new[] { "-0.4", "-0.2", "0", "0.2", "0.4" }
            .Select(ks => { var k = L(ks); return new SmilePoint(k, (L("0.09") - L("0.05") * k).Sqrt() / L("0.5").Sqrt()); })
            .ToImmutableArray();
        var linFit = svi.Fit(linearSkewPts, L("0.5"));
        Require(linFit is FittedSmile lf && svi.HasValidParameters(lf.Parameters),
            "Near-linear skew (zero curvature) must fit cleanly without numeric_range overflow");

        var extremeTrue = SmileParameters.Svi(L("0.03"), L("0.15"), L("-0.95"), L("0.05"), L("0.08"));
        var nonUniformKs = new[] { "-0.45", "-0.18", "-0.02", "0.11", "0.37" };
        var extPts = nonUniformKs.Select(ks => { var k = L(ks); return new SmilePoint(k, svi.Evaluate(extremeTrue, k, L("0.5"))); }).ToImmutableArray();
        var extFit = svi.Fit(extPts, L("0.5"));
        Require(extFit is FittedSmile ef && ef.MaxAbsResidual.CompareTo(L("0.005")) < 0,
            "Extreme skew (rho=-0.95) on 5 non-uniform strikes must fit cleanly");

        // Finding #3: European OTM straddling monotonicity (both counterexamples with convex butterflies).
        SurfaceExpiry EuroExpiry(ExactDecimal[] ks) => new(expiryAt, "f1", L("100"), "vol_fit_insufficient_strikes", null, 0, null, null, [], D("100"))
        { YearFraction = L("1"), DiscountToExpiry = L("0.98") };
        var negSlopeOtm = new VolSurfaceResult(VolModels.SviRaw, [D("90"), D("95"), D("105")], [EuroExpiry([D("90"), D("95"), D("105")])],
        [
            new(new("p90", OptionRight.Put, D("90"), expiryAt, "f1", D("0.20"), FuturesOptionPricing.SolvedMode, L("0.30")), L("-0.1"), null, null, false, false),
            new(new("p95", OptionRight.Put, D("95"), expiryAt, "f1", D("0.50"), FuturesOptionPricing.SolvedMode, L("0.30")), L("-0.05"), null, null, false, false),
            new(new("c105", OptionRight.Call, D("105"), expiryAt, "f1", D("6.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("0.05"), null, null, false, false),
        ]);
        var negSlopeRep = VolSurfaceArbitrage.Check(negSlopeOtm, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Refuse);
        Require(negSlopeRep.Violations.Any(v => v.Kind == "discrete_european_otm_monotonicity"),
            "European OTM parity strip with negative slope across forward must emit discrete_european_otm_monotonicity");

        var steepSlopeOtm = new VolSurfaceResult(VolModels.SviRaw, [D("95"), D("100"), D("105")], [EuroExpiry([D("95"), D("100"), D("105")])],
        [
            new(new("p95", OptionRight.Put, D("95"), expiryAt, "f1", D("10.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("-0.05"), null, null, false, false),
            new(new("c100", OptionRight.Call, D("100"), expiryAt, "f1", D("9.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("0"), null, null, false, false),
            new(new("c105", OptionRight.Call, D("105"), expiryAt, "f1", D("5.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("0.05"), null, null, false, false),
        ]);
        var steepSlopeRep = VolSurfaceArbitrage.Check(steepSlopeOtm, svi, OptionNumericalPolicies.Black76, VolArbitragePolicies.Refuse);
        Require(steepSlopeRep.Violations.Any(v => v.Kind == "discrete_european_otm_monotonicity"),
            "European OTM parity strip with slope > D(T) across forward must emit discrete_european_otm_monotonicity");

        // Discrete put monotonicity, slope-cap > 1 (American), and discrete put butterfly.
        var badPutStrip = new VolSurfaceResult(VolModels.SviRaw, [D("90"), D("95"), D("100")], [EuroExpiry([D("90"), D("95"), D("100")])],
        [
            new(new("p90", OptionRight.Put, D("90"), expiryAt, "f1", D("1.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("-0.1"), null, null, false, false),
            new(new("p95", OptionRight.Put, D("95"), expiryAt, "f1", D("7.00"), FuturesOptionPricing.SolvedMode, L("0.30")), L("-0.05"), null, null, false, false),
            new(new("p100", OptionRight.Put, D("100"), expiryAt, "f1", D("6.50"), FuturesOptionPricing.SolvedMode, L("0.30")), L("0"), null, null, false, false),
        ]);
        var putRep = VolSurfaceArbitrage.Check(badPutStrip, svi, OptionNumericalPolicies.CoxRossRubinstein, VolArbitragePolicies.Refuse);
        Require(putRep.Violations.Any(v => v.Kind == "discrete_put_monotonicity") && putRep.Violations.Any(v => v.Kind == "discrete_put_butterfly"),
            "Discrete put strip must catch slope > 1, negative slope, and concave put butterfly");

        // Finding #5: Non-monotonic sharp-vertex SVI smile yields multiple Quick-Delta roots -> explicit vol_axis_ambiguous_root gap!
        var sharpSvi = SmileParameters.Svi(L("0.01"), L("1.0"), L("0.9"), L("0.3"), L("0.005"));
        var sharpStrikes = new[] { D("75"), D("90"), D("100"), D("120"), D("135"), D("150"), D("180") };
        var sharpGrid = sharpStrikes.Select(s => { var k = (LatticeDecimal.From(s) / L("100")).Ln(); return new SurfaceGridPoint(s, k, svi.Evaluate(sharpSvi, k, L("1"))); }).ToImmutableArray();
        var sharpExp = new SurfaceExpiry(expiryAt, "f1", L("100"), "fitted", sharpSvi, 7, L("0"), L("0"), sharpGrid, D("100"))
        { YearFraction = L("1"), DaysToExpiry = D("365"), TimeLabel = "1y", DiscountToExpiry = L("1"), AtTheMoneyVolatility = svi.AtTheMoneyVolatility(sharpSvi, L("1")) };
        var sharpSurface = new VolSurfaceResult(VolModels.SviRaw, [.. sharpStrikes], [sharpExp], [])
        { PlotInputs = new("USD", OptionNumericalPolicies.Black76, SurfaceAxes.NumericalPolicy, NormalDistribution.ImplementationId) };
        var projSharp = SurfaceAxes.Project(sharpSurface, new(SurfaceAxes.QuickDelta, ["0.05", "0.10", "0.15", "0.20", "0.25", "0.30", "0.35"]));
        Require(projSharp.Expiries[0].Nodes.Any(n => !n.Covered && n.Reason?.Code == "vol_axis_ambiguous_root"),
            "Non-monotonic SVI smile with multiple Quick-Delta roots must report explicit vol_axis_ambiguous_root gap instead of silently picking a branch");
    }

    private static void Check(string name, Action body)
    {
        body();
        Console.WriteLine("PASS " + name);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Refused(string expectedCode, Action body)
    {
        try { body(); }
        catch (MarketDataException ex) when (ex.Code == expectedCode) { return; }
        throw new InvalidOperationException($"Expected MarketDataException '{expectedCode}'.");
    }
}
