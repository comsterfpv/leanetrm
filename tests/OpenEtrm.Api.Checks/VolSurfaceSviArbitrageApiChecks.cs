using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenEtrm.Api;
using OpenEtrm.MarketData;
using OpenEtrm.MarketData.Calculation;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

// D512 Increment 6 (D559) API-layer contract checks without a database:
// - VolSurfaceDefinitionStore.NormalizeSave enforces explicit arbitragePolicy on Raw SVI while omitting null on quadratic,
// - VolSurfaceBindingStore and VolSurfaceStore map vol_arbitrage_policy_required and vol_surface_arbitrage_refused,
// - VolSurfaceStore.Encode / DecodeContent / ProjectContent round-trip Raw SVI ({a,b,rho,m,sigma}, atTheMoneyVolatility, arbitrage)
//   and still reject quadratic JSON missing 'c' with vol_axis_inputs_missing,
// - PortfolioValuation.Calculate evaluates all 5 SVI parameter vegas + parallel absolute without false collinearity and rejects 'c' / out-of-range bumps.
internal static class VolSurfaceSviArbitrageApiChecks
{
    private static readonly Guid RefCatalog = Guid.Parse("00000000-0000-0000-0000-00000000d558");
    private static readonly Guid RefRevision = Guid.Parse("00000000-0000-0000-0000-00000000d556");
    private static readonly DateTimeOffset Expiry1 = DateTimeOffset.Parse("2027-06-25T19:30:00Z", CultureInfo.InvariantCulture);

    internal static void Run()
    {
        DefinitionNormalizationAndRefusals();
        SurfaceCodecAndProjectionRoundTrip();
        PortfolioSviModelParameterVegas();
        Console.WriteLine("Vol surface SVI and arbitrage API checks passed.");
    }

    private static void DefinitionNormalizationAndRefusals()
    {
        var product = new VolSurfaceProductRef(RefCatalog, RefRevision, "nymex_on");
        var reqId = Guid.NewGuid();

        // Raw SVI without arbitragePolicy -> vol_arbitrage_policy_required.
        Refused("vol_arbitrage_policy_required", () => VolSurfaceDefinitionStore.NormalizeSave(
            new(reqId, new("svi_on", "SVI ON", product, VolModels.SviRaw, OptionNumericalPolicies.Black76, VolTransportWingRules.ModelContinuation, null))));

        // Invalid arbitragePolicy -> vol_surface_definition.
        Refused("vol_surface_definition", () => VolSurfaceDefinitionStore.NormalizeSave(
            new(reqId, new("svi_on", "SVI ON", product, VolModels.SviRaw, OptionNumericalPolicies.Black76, null, "warn"))));

        // Valid Raw SVI with refuse policy preserves exact arbitragePolicy in JSON.
        var sviNorm = VolSurfaceDefinitionStore.NormalizeSave(
            new(reqId, new("svi_on", "SVI ON", product, VolModels.SviRaw, OptionNumericalPolicies.Black76, VolTransportWingRules.ModelContinuation, VolArbitragePolicies.Refuse)));
        var sviJson = JsonSerializer.Serialize(sviNorm, VolSurfaceDefinitionStore.Json);
        Require(sviNorm.Definition.ArbitragePolicy == VolArbitragePolicies.Refuse && sviJson.Contains("\"arbitragePolicy\":\"refuse\"", StringComparison.Ordinal),
            $"Raw SVI normalized save must include arbitragePolicy: {sviJson}");

        // Quadratic without arbitragePolicy omits arbitragePolicy key to preserve pre-0525 JSON byte identity.
        var quadNorm = VolSurfaceDefinitionStore.NormalizeSave(
            new(reqId, new("quad_on", "Quad ON", product, VolModels.QuadraticLogMoneyness, OptionNumericalPolicies.CoxRossRubinstein, null, null)));
        var quadJson = JsonSerializer.Serialize(quadNorm, VolSurfaceDefinitionStore.Json);
        Require(quadNorm.Definition.ArbitragePolicy is null && !quadJson.Contains("arbitragePolicy", StringComparison.Ordinal),
            $"Quadratic save with null arbitragePolicy must omit key: {quadJson}");

        foreach (var code in new[] { "vol_arbitrage_policy_required", "vol_surface_arbitrage_refused" })
        {
            Require(VolSurfaceBindingStore.RefusalCode(code) && !string.IsNullOrWhiteSpace(VolSurfaceBindingStore.Refusal(code)),
                $"VolSurfaceBindingStore missing refusal mapping for {code}");
            Require(!string.IsNullOrWhiteSpace(VolSurfaceDefinitionStore.Refusal(code)),
                $"VolSurfaceDefinitionStore missing refusal mapping for {code}");
            Require(VolSurfaceStore.Refusal(code),
                $"VolSurfaceStore.Refusal missing deterministic failure code {code}");
        }
        Console.WriteLine("PASS VolSurfaceDefinitionStore/BindingStore/Store enforce and map SVI arbitrage policies and refusals");
    }

    private static void SurfaceCodecAndProjectionRoundTrip()
    {
        var svi = VolModels.Require(VolModels.SviRaw);
        var valuationAt = Expiry1.AddTicks(-(long)(0.5 * 365 * TimeSpan.TicksPerDay));
        var t = LatticeDecimal.Parse("0.5");
        var forward = LatticeDecimal.Parse("3.00");
        var discount = LatticeDecimal.Parse("0.98");
        var trueParams = SmileParameters.Svi(LatticeDecimal.Parse("0.04"), LatticeDecimal.Parse("0.12"),
            LatticeDecimal.Parse("-0.30"), LatticeDecimal.Parse("0.01"), LatticeDecimal.Parse("0.20"));
        var numerical = OptionNumericalPolicies.Require(OptionNumericalPolicies.Black76);
        var series = new List<SurfaceSeries>();
        foreach (var sStr in new[] { "2.20", "2.40", "2.60", "2.80", "3.00", "3.20", "3.40", "3.60", "3.80" })
        {
            var strike = ExactDecimal.Parse(sStr);
            var k = (LatticeDecimal.From(strike) / forward).Ln();
            var vol = svi.Evaluate(trueParams, k, t);
            var callP = EuropeanFuturesOptionModel.UnitPrice(new(OptionRight.Call, strike, Expiry1, FuturesOptionTerms.European, "exercise_into_future"), forward, vol, discount, valuationAt, numerical);
            var putP = EuropeanFuturesOptionModel.UnitPrice(new(OptionRight.Put, strike, Expiry1, FuturesOptionTerms.European, "exercise_into_future"), forward, vol, discount, valuationAt, numerical);
            series.Add(new($"c_{sStr}", OptionRight.Call, strike, Expiry1, "ng_n27", callP.ToExact(), FuturesOptionPricing.SolvedMode, vol));
            series.Add(new($"p_{sStr}", OptionRight.Put, strike, Expiry1, "ng_n27", putP.ToExact(), FuturesOptionPricing.SolvedMode, vol));
        }

        var expiryInput = new SurfaceExpiryInput(Expiry1, "ng_n27", forward) { YearFraction = t, DaysToExpiry = ExactDecimal.Parse("182.5"), DiscountToExpiry = discount };
        var built = VolSurfaces.Build(svi, [expiryInput], [.. series], ExactDecimal.Parse("0.20"), OptionNumericalPolicies.Black76, VolArbitragePolicies.Refuse) with
        {
            PlotInputs = new("USD/MMBtu", OptionNumericalPolicies.Black76, SurfaceAxes.NumericalPolicy, NormalDistribution.ImplementationId),
            SurfaceDefinition = new(Guid.NewGuid(), 1, "svi_def", "SVI Def", VolTransportWingRules.ModelContinuation, VolArbitragePolicies.Refuse)
        };

        var encoded = VolSurfaceStore.Encode(built);
        Require(!encoded.Contains("\"c\":", StringComparison.Ordinal), "Encoded SVI surface must omit quadratic parameter 'c'");
        Require(encoded.Contains("\"atTheMoneyVolatility\":", StringComparison.Ordinal) && encoded.Contains("\"arbitrage\":", StringComparison.Ordinal),
            "Encoded SVI surface must contain backend atTheMoneyVolatility and arbitrage receipt");

        var node = JsonNode.Parse(encoded)!;
        var decoded = VolSurfaceStore.DecodeContent(node);
        Require(decoded.ModelId == VolModels.SviRaw && decoded.Arbitrage is { Policy: "refuse", Status: "clean", ViolationCount: 0 } &&
            decoded.Expiries[0].AtTheMoneyVolatility is not null && decoded.Expiries[0].Parameters is { C: null, Rho: not null, M: not null, Sigma: not null },
            "Decoded SVI surface retains exact parameters, ATM vol and clean arbitrage report");

        var projected = VolSurfaceStore.ProjectContent(node, new(SurfaceAxes.QuickDelta, ["0.75", "0.5", "0.25"]));
        Require(projected["projection"]?["x"]?["id"]?.GetValue<string>() == SurfaceAxes.QuickDelta,
            "ProjectContent projects stored SVI surface onto QuickDelta axis cleanly");

        // Pre-0525 quadratic JSON continuity: omits atTheMoneyVolatility & arbitrage, and removing 'c' still triggers vol_axis_inputs_missing!
        var quad = VolModels.Require(VolModels.QuadraticLogMoneyness);
        var quadBuilt = VolSurfaces.Build(quad, [expiryInput], [.. series], ExactDecimal.Parse("0.20")) with
        {
            PlotInputs = new("USD/MMBtu", OptionNumericalPolicies.Black76, SurfaceAxes.NumericalPolicy, NormalDistribution.ImplementationId)
        };
        var quadJson = VolSurfaceStore.Encode(quadBuilt);
        Require(!quadJson.Contains("atTheMoneyVolatility", StringComparison.Ordinal) && !quadJson.Contains("arbitrage", StringComparison.Ordinal),
            "Quadratic surface without arbitragePolicy omits atTheMoneyVolatility and arbitrage to preserve pre-0525 digests");
        var stripped = JsonNode.Parse(quadJson)!;
        stripped["expiries"]![0]!["parameters"]!.AsObject().Remove("c");
        Refused("vol_axis_inputs_missing", () => VolSurfaceStore.ProjectContent(stripped, new(SurfaceAxes.LogMoneyness, ["0"])));
        Refused("vol_surface_stale", () => VolSurfaceStore.DecodeContent(stripped));

        var badSvi = JsonNode.Parse(encoded)!;
        badSvi["expiries"]![0]!["parameters"]!.AsObject().Remove("rho");
        Refused("vol_surface_stale", () => VolSurfaceStore.DecodeContent(badSvi));

        var inconsistentArb = JsonNode.Parse(encoded)!;
        inconsistentArb["arbitrage"]!["violationCount"] = 1;
        Refused("vol_surface_stale", () => VolSurfaceStore.DecodeContent(inconsistentArb));

        // Report-policy surface with violations (null optional violation fields omitted by WhenWritingNull)
        // must round-trip cleanly through both DecodeContent and ProjectContent (RespectRequiredConstructorParameters).
        var violatedReport = new SurfaceArbitrageReport(
            VolArbitragePolicies.Report,
            VolSurfaceArbitrage.ViolationsReportedStatus,
            true,
            true,
            0,
            2,
            [
                new SurfaceArbitrageViolation(
                    "discrete_call_butterfly", "ng_n27", Expiry1, null, OptionRight.Call,
                    [ExactDecimal.Parse("2.80"), ExactDecimal.Parse("3.00"), ExactDecimal.Parse("3.20")],
                    null, LatticeDecimal.Parse("-0.005"), LatticeDecimal.Parse("0"),
                    "Discrete call butterfly convexity violated."),
                new SurfaceArbitrageViolation(
                    "continuous_butterfly_density", "ng_n27", Expiry1, null, null, null,
                    LatticeDecimal.Parse("-0.15"), LatticeDecimal.Parse("-0.02"), LatticeDecimal.Parse("0"),
                    "Continuous Gatheral density negative.")
            ]);
        var violatedBuilt = built with
        {
            Arbitrage = violatedReport,
            SurfaceDefinition = new(Guid.NewGuid(), 1, "svi_report_def", "SVI Report Def", VolTransportWingRules.ModelContinuation, VolArbitragePolicies.Report)
        };
        var violatedNode = JsonNode.Parse(VolSurfaceStore.Encode(violatedBuilt))!;
        var violatedDecoded = VolSurfaceStore.DecodeContent(violatedNode);
        Require(violatedDecoded.Arbitrage is { Policy: "report", Status: "violations_reported", ViolationCount: 2 } &&
            violatedDecoded.Arbitrage.Violations.Length == 2 &&
            violatedDecoded.Arbitrage.Violations[0].LaterExpiryAt is null &&
            violatedDecoded.Arbitrage.Violations[0].Strikes is { Length: 3 } &&
            violatedDecoded.Arbitrage.Violations[1].LogMoneyness is not null &&
            violatedDecoded.Arbitrage.Violations[1].Right is null,
            "DecodeContent round-trips report-policy surface with non-empty violations and omitted nullable fields");
        var violatedProjected = VolSurfaceStore.ProjectContent(violatedNode, new(SurfaceAxes.LogMoneyness, ["0"]));
        Require(violatedProjected["projection"]?["x"]?["id"]?.GetValue<string>() == SurfaceAxes.LogMoneyness,
            "ProjectContent projects report-policy surface carrying non-empty arbitrage violations");

        Console.WriteLine("PASS VolSurfaceStore encodes, decodes and projects Raw SVI surfaces while keeping pre-0525 quadratic checks intact");
    }

    private static void PortfolioSviModelParameterVegas()
    {
        static JsonElement SetField(JsonElement row, string name, string value)
        {
            var obj = JsonNode.Parse(row.GetRawText())!.AsObject();
            obj[name] = value;
            return JsonSerializer.SerializeToElement(obj);
        }

        var fixture = PreviewDataChecks.Fixture(1);
        fixture.References["units"] = [JsonSerializer.SerializeToElement(new { code = "mwh", symbol = "MWh" })];
        fixture.Definitions["curves"] = [.. fixture.Definitions["curves"].Select(r => SetField(r, "name", "Synthetic " + r.Text("code")))];
        var data = new PreviewData(fixture.Manifest, fixture.Definitions, fixture.References, fixture.Observations);
        var ctxId = Guid.NewGuid();
        var snap = data.Snapshot(fixture.Frame).WithKnowledge(ctxId, fixture.Frame.At);
        var resolved = new ResolvedCalculationContext(ctxId, "synthetic-svi-api", snap.ValuationAt, snap.Knowledge!.KnownAt, snap.ValuationAt, snap.MarketCutoff);

        var req = new CurveRequest(new(data.DefinitionRevision, "future"), data.Contracts[0].Key);
        var exp = data.Model.Compile(snap, [req], false, resolved);
        var pt = exp.Points[(req, InputUse.Variable)];
        var plan = ConnectedCurves.Compile(exp.Definitions, [pt], resolved, new Visible());
        var basePrice = ConnectedScenario.Base(plan).Price(pt).ToUnitPriceExact().Value;

        var surfaceId = Guid.NewGuid();
        var slice = new SurfaceSliceKey(Expiry1, "ng_n27");
        var sviParams = SmileParameters.Svi(LatticeDecimal.Parse("0.04"), LatticeDecimal.Parse("0.12"),
            LatticeDecimal.Parse("-0.30"), LatticeDecimal.Parse("0.01"), LatticeDecimal.Parse("0.20"));
        var t = LatticeDecimal.Parse("0.5");
        var strike = ExactDecimal.Parse("110");
        var baseVol = VolModels.Require(VolModels.SviRaw).Evaluate(sviParams, (LatticeDecimal.From(strike) / LatticeDecimal.From(basePrice)).Ln(), t);
        var volInput = new VolatilityInput(Guid.NewGuid(), baseVol.ToString(), VolatilityInput.Annualized)
        {
            SurfaceId = surfaceId,
            Transport = new SurfaceSliceTransport(req, LatticeDecimal.From(basePrice), strike,
                VolModels.SviRaw, "fitted", sviParams, LatticeDecimal.Parse("-0.5"), LatticeDecimal.Parse("0.5"), VolTransportWingRules.ModelContinuation)
            {
                Slice = slice,
                YearFraction = t
            }
        };

        var bookId = Guid.NewGuid();
        var inst = new VolProbeInstrument(req, plan.Points[pt].Unit, volInput, ExactDecimal.Parse("100"));
        var portfolio = ValuationPortfolio.FromTrades(
            [new(Guid.NewGuid(), bookId, [new(Guid.NewGuid(), inst, new(ExactDecimal.Parse("1"), inst.UnitQuantity.Specification))])],
            new(ValuationMeasure.PresentValue, ImmutableDictionary<Guid, FuturesMarketBinding>.Empty, null));

        var connected = RiskEngine.PrepareConnected(
            ConnectedValuation.Prepare(ConnectedScenario.Base(plan, volatilityDynamics: VolSurfaceDynamics.StickyMoneynessModel), snap),
            ImmutableDictionary<CurveRequest, CurvePointKey>.Empty.Add(req, pt),
            [portfolio]);

        var policy = PortfolioRiskPreview.AccountingPricingPolicy with { FuturesOptions = FuturesOptionValuationPolicy.SurfaceBound };
        var part = new PortfolioValuation.MarketPartition(data, fixture.Frame, snap, connected, [PortfolioValuation.SwapMeasure],
            new(data.DefinitionRevision.RevisionId, plan.ManifestId, FuturesMarketBinding.Implementation, [], []), new(1, 1));
        var prepared = new PortfolioValuation.Prepared(fixture.Frame.Id, new("2040-01-10", null, fixture.Frame.At.ToString("O"), ctxId),
            policy, [part], [], [], []);

        var product = new VolSurfaceProductRef(RefCatalog, RefRevision, "nymex_on");
        var target = new PortfolioVolSurfaceTarget(data.DefinitionRevision.RevisionId, product, surfaceId,
            Guid.NewGuid(), 1, Guid.NewGuid(), 1, VolModels.SviRaw, OptionNumericalPolicies.Black76);

        // Combining parallel absolute + all 5 SVI params (including SVI 'a') must succeed without false collinearity!
        var bumps = ImmutableArray.Create(
            new PortfolioVolSurfaceBump(target, VolSurfaceShockDefault.Absolute, ExactDecimal.Parse("0.01"), ConnectedVolatilityBump.AbsoluteConvention),
            new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.005"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "a" },
            new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.005"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "b" },
            new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.01"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "rho" },
            new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.01"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "m" },
            new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.01"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "sigma" });
        var result = PortfolioValuation.Calculate(prepared, [], [], bumps, [], RiskDetail.Holdings, default);
        Require(result.VolatilityRisk.Length == 6, $"All 6 SVI volatility factors (parallel + 5 SVI params) computed, got {result.VolatilityRisk.Length}");
        foreach (var row in result.VolatilityRisk)
            Require(row.Sensitivity.Value.Numerator != "0", $"SVI factor {row.Factor} must have nonzero sensitivity");

        // Unknown quadratic parameter 'c' on SVI -> vol_model_param!
        Refused("vol_model_param", () => PortfolioValuation.Calculate(prepared, [], [],
            [new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse("0.01"), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = "c" }],
            [], RiskDetail.Books, default));

        // Out-of-bounds SVI bump size (a >= 1, rho >= 1, b >= 2, m >= 5, sigma >= 5) -> risk_bump!
        foreach (var (param, size) in new[] { ("a", "1"), ("rho", "1"), ("b", "2"), ("m", "5"), ("sigma", "5") })
        {
            Refused("risk_bump", () => PortfolioValuation.Calculate(prepared, [], [],
                [new PortfolioVolSurfaceBump(target, ConnectedVolatilityBump.ModelParameterBasis, ExactDecimal.Parse(size), ConnectedVolatilityBump.ModelParameterConvention) { Parameter = param }],
                [], RiskDetail.Books, default));
        }

        Console.WriteLine("PASS PortfolioValuation.Calculate computes all 5 SVI model-parameter vegas without false collinearity and enforces SVI bounds");
    }

    private sealed record VolProbeInstrument : ApiSidedProbe
    {
        public override bool SupportsQuantityScaling => true;
        private readonly CurveRequest dependency;
        private readonly VolatilityInput volatility;
        public override ReferenceKey Currency { get; }
        public override Quantity UnitQuantity { get; }
        public VolProbeInstrument(CurveRequest dependency, PriceUnit unit, VolatilityInput volatility, ExactDecimal weight)
            : base(Guid.NewGuid(), unit.Currency, unit.Quantity, [dependency],
                context =>
                {
                    var r = context.Inputs.Volatility(volatility.Id);
                    return ExactMoney.Parse($"{r.Numerator.ToString(CultureInfo.InvariantCulture)}/{r.Denominator.ToString(CultureInfo.InvariantCulture)}", unit.Currency).Scale(weight);
                },
                "synthetic_svi_vol_probe_v1")
        {
            this.dependency = dependency;
            this.volatility = volatility;
            Currency = unit.Currency;
            UnitQuantity = new(ExactDecimal.Parse("1"), unit.Quantity);
        }
        public override UnitPricingContract Declare(UnitValuationContext context) =>
            new(Id, "synthetic_svi_vol_probe_v1", [dependency], UnitQuantity.Specification, Currency)
            {
                Time = ValuationTimeDependency.Independent,
                Volatility = [volatility],
            };
    }

    private sealed class Visible : ICurveBindingResolver
    {
        public CurveKey Resolve(LogicalCurveKey key, ResolvedCalculationContext context) => throw new NotSupportedException();
        public void RequireVisible(CurveKey key, ResolvedCalculationContext context) { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Refused(string code, Action action)
    {
        try { action(); }
        catch (MarketDataException ex) when (ex.Code == code) { return; }
        throw new Exception($"Expected MarketDataException '{code}'.");
    }
}
